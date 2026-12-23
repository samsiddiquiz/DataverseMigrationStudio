using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
namespace MigrationStudio
{
    public class Dataverse : IStore
    {
        readonly IOrganizationService api;
        readonly Dictionary<string, Table> schemas;
        public Dataverse(IOrganizationService svc) : this(svc, new Dictionary<string, Table>()) { }
        Dataverse(IOrganizationService svc, Dictionary<string, Table> shared) { api = svc; schemas = shared; }

        // Another connection for a parallel thread. The XrmToolBox clients offer Clone(); without it the same one is shared.
        public IStore Fork()
        {
            var clone = api.GetType().GetMethod("Clone", Type.EmptyTypes);
            var copy = clone?.Invoke(api, null) as IOrganizationService;
            return copy == null ? this : new Dataverse(copy, schemas);
        }

        static bool Throttled(Exception ex)
        {
            var m = ex.ToString();
            return m.Contains("Number of requests exceeded") || m.Contains("Combined execution time") || m.Contains("concurrent requests")
                || m.Contains("-2147015902") || m.Contains("-2147015903") || m.Contains("-2147015898") || m.Contains("TooManyRequests");
        }

        // Waits and tries again when Dataverse asks the client to slow down (service protection limits).
        static T Retry<T>(Func<T> call)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return call(); }
                catch (Exception ex) when (attempt < 5 && Throttled(ex)) { Thread.Sleep(TimeSpan.FromSeconds(5 * Math.Pow(2, attempt))); }
            }
        }
        public TableInfo[] Tables()
        {
            var response = (RetrieveAllEntitiesResponse)api.Execute(new RetrieveAllEntitiesRequest { EntityFilters = EntityFilters.Entity });
            return response.EntityMetadata
                .Where(e => !e.IsIntersect.GetValueOrDefault() && e.PrimaryIdAttribute != null)
                .Select(e => new TableInfo { Name = e.LogicalName, Label = e.DisplayName?.UserLocalizedLabel?.Label })
                .OrderBy(t => t.Display, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }
        public Table Cached(string table) { Table t; lock (schemas) schemas.TryGetValue(table ?? "", out t); return t; }
        public Table Schema(string table)
        {
            var known = Cached(table); if (known != null) return known;
            var m = ((RetrieveEntityResponse)api.Execute(new RetrieveEntityRequest { LogicalName = table, EntityFilters = EntityFilters.All })).EntityMetadata;
            var t = new Table { Name = m.LogicalName, Id = m.PrimaryIdAttribute, PrimaryName = m.PrimaryNameAttribute, Label = m.DisplayName?.UserLocalizedLabel?.Label };
            foreach (var a in m.Attributes.Where(x => x.AttributeOf == null && x.IsValidForRead == true))
            {
                var typeName = a.AttributeTypeName?.Value;
                if (typeName == "FileType" || typeName == "ImageType")
                {
                    t.Files.Add(new Field { Name = a.LogicalName, Label = a.DisplayName?.UserLocalizedLabel?.Label ?? a.LogicalName, Kind = typeName == "FileType" ? "File" : "Image", Create = false, Update = false });
                    continue;
                }
                var kind = typeName == "MultiSelectPicklistType" ? "MultiSelect" : a.AttributeType?.ToString();
                if (kind != "Virtual" && kind != "ManagedProperty" && kind != "CalendarRules" && kind != "PartyList")
                    t.Readable.Add(new Field { Name = a.LogicalName, Label = a.DisplayName?.UserLocalizedLabel?.Label ?? a.LogicalName, Kind = kind, Create = false, Update = false });
                if (a.LogicalName != t.Id && a.IsValidForUpdate != true && a.IsValidForCreate != true) continue;
                var f = new Field { Name = a.LogicalName, Label = a.DisplayName?.UserLocalizedLabel?.Label ?? a.LogicalName, Kind = typeName == "MultiSelectPicklistType" ? "MultiSelect" : a.AttributeType.ToString(), Create = a.IsValidForCreate == true, Update = a.IsValidForUpdate == true, Required = a.RequiredLevel?.Value == AttributeRequiredLevel.ApplicationRequired };
                if (a is LookupAttributeMetadata lookup) f.Targets = lookup.Targets ?? new string[0];
                if (a is EnumAttributeMetadata choice && choice.OptionSet != null)
                    f.Choices = choice.OptionSet.Options.Select(o => o.Label?.UserLocalizedLabel?.Label ?? o.Value.ToString()).ToArray();
                if (a is BooleanAttributeMetadata) f.Choices = new[] { "Yes", "No" };
                f.Convert = s => Parse(a, s);
                f.Text = o => Format(a, o);
                t.Fields.Add(f.Name, f);
            }
            t.Keys = (m.Keys ?? new EntityKeyMetadata[0]).Where(k => k.EntityKeyIndexStatus == EntityKeyIndexStatus.Active)
                .Select(k => new AlternateKey { Name = k.LogicalName, Label = k.DisplayName?.UserLocalizedLabel?.Label ?? k.LogicalName, Fields = k.KeyAttributes }).ToList();
            t.ManyToMany = (m.ManyToManyRelationships ?? new ManyToManyRelationshipMetadata[0])
                .Select(r => new Relation { Name = r.SchemaName, Other = r.Entity1LogicalName == table ? r.Entity2LogicalName : r.Entity1LogicalName, Label = r.SchemaName })
                .OrderBy(r => r.Name).ToList();
            t.Readable = t.Readable.Select(f => t.Fields.ContainsKey(f.Name) ? t.Fields[f.Name] : f).OrderBy(f => f.Name == t.Id ? "" : f.Display, StringComparer.CurrentCultureIgnoreCase).ToList();
            lock (schemas) schemas[table] = t;
            return t;
        }
        static object Parse(AttributeMetadata a, string v)
        {
            var inv = CultureInfo.InvariantCulture;
            if (a is StringAttributeMetadata str)
            {
                if (v.Length > str.MaxLength) throw new Exception("Maximum length " + str.MaxLength);
                if (str.Format == StringFormat.Email && new System.Net.Mail.MailAddress(v).Address != v) throw new Exception("Invalid email.");
                return v;
            }
            if (a is MemoAttributeMetadata memo) { if (v.Length > memo.MaxLength) throw new Exception("Text too long."); return v; }
            if (a is BooleanAttributeMetadata) { switch (v.ToLowerInvariant()) { case "yes": case "true": case "1": return true; case "no": case "false": case "0": return false; default: throw new Exception("Use yes/no."); } }
            if (a is IntegerAttributeMetadata n) { var x = int.Parse(v, inv); if (x < n.MinValue || x > n.MaxValue) throw new Exception("Outside integer range."); return x; }
            if (a is BigIntAttributeMetadata) return long.Parse(v, inv);
            if (a is DecimalAttributeMetadata d) { var x = decimal.Parse(v, NumberStyles.Float, inv); if (x < d.MinValue || x > d.MaxValue) throw new Exception("Outside decimal range."); return x; }
            if (a is MoneyAttributeMetadata) return new Money(decimal.Parse(v, NumberStyles.Float, inv));
            if (a is DoubleAttributeMetadata) return double.Parse(v, NumberStyles.Float, inv);
            if (a is DateTimeAttributeMetadata dt)
            {
                var formats = new[] { "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-ddTHH:mm" };
                DateTime parsed;
                if (dt.DateTimeBehavior?.Value == "UserLocal")
                {
                    // A trailing Z means UTC. Without it the time is read as this computer's local time.
                    if (v.EndsWith("Z")) return DateTime.ParseExact(v, "yyyy-MM-ddTHH:mm:ssZ", inv, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
                    if (!DateTime.TryParseExact(v, formats, inv, DateTimeStyles.AssumeLocal, out parsed)) throw new Exception("Use a date like 2026-12-31 or 2026-12-31T14:30:00, or set a date format on the column.");
                    return parsed.ToUniversalTime();
                }
                if (!DateTime.TryParseExact(v.TrimEnd('Z'), formats, inv, DateTimeStyles.None, out parsed)) throw new Exception("Use a date like 2026-12-31, or set a date format on the column.");
                return parsed;
            }
            if (a is MultiSelectPicklistAttributeMetadata many)
            {
                var chosen = new OptionSetValueCollection();
                foreach (var part in v.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x != ""))
                {
                    var hit = many.OptionSet.Options.Where(o => o.Value.ToString() == part || string.Equals(o.Label.UserLocalizedLabel?.Label, part, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (hit.Count != 1) throw new Exception("Unknown or ambiguous choice \"" + part + "\".");
                    chosen.Add(new OptionSetValue(hit[0].Value.Value));
                }
                return chosen;
            }
            if (a is EnumAttributeMetadata p)
            {
                var matches = p.OptionSet.Options.Where(o => o.Value.ToString() == v || string.Equals(o.Label.UserLocalizedLabel?.Label, v, StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count != 1) throw new Exception("Unknown or ambiguous choice.");
                return new OptionSetValue(matches[0].Value.Value);
            }
            if (a.AttributeType == AttributeTypeCode.Uniqueidentifier) return Guid.Parse(v);
            throw new Exception("Unsupported field type " + a.AttributeTypeName?.Value);
        }
        // Turns a stored value back into the text Parse accepts, so an exported workbook can be imported unchanged.
        static string Format(AttributeMetadata a, object v)
        {
            var inv = CultureInfo.InvariantCulture;
            switch (v)
            {
                case null: return "";
                case EntityReference r: return r.Id.ToString();
                case Money m: return m.Value.ToString(inv);
                case bool b: return b ? "Yes" : "No";
                case Guid g: return g.ToString();
                case OptionSetValueCollection many:
                    var labels = (a as EnumAttributeMetadata)?.OptionSet?.Options;
                    return string.Join("; ", many.Select(x => labels?.FirstOrDefault(opt => opt.Value == x.Value)?.Label?.UserLocalizedLabel?.Label ?? x.Value.ToString(inv)));
                case OptionSetValue o:
                    var choices = (a as EnumAttributeMetadata)?.OptionSet?.Options;
                    if (choices != null)
                    {
                        var label = choices.FirstOrDefault(opt => opt.Value == o.Value)?.Label?.UserLocalizedLabel?.Label;
                        if (!string.IsNullOrEmpty(label) && choices.Count(opt => string.Equals(opt.Label?.UserLocalizedLabel?.Label, label, StringComparison.OrdinalIgnoreCase)) == 1) return label;
                    }
                    return o.Value.ToString(inv);
                case DateTime d:
                    var behavior = (a as DateTimeAttributeMetadata)?.DateTimeBehavior?.Value;
                    if (behavior == "UserLocal") return d.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", inv);
                    if (behavior == "DateOnly") return d.ToString("yyyy-MM-dd", inv);
                    return d.ToString("yyyy-MM-ddTHH:mm:ss", inv);
                case double dbl: return dbl.ToString("R", inv);
                case IFormattable fmt: return fmt.ToString(null, inv);
                default: return v.ToString();
            }
        }
        // Reads up to max rows. Values come back as the text the importer understands.
        public List<string[]> Records(string table, string[] fields, int max, CancellationToken stop, Action<string> progress)
        {
            var t = Schema(table);
            var q = new QueryExpression(table)
            {
                ColumnSet = new ColumnSet(fields.Where(f => f != t.Id).ToArray()),
                PageInfo = new PagingInfo { Count = Math.Max(1, Math.Min(5000, max)), PageNumber = 1 }
            };
            q.AddOrder(t.Id, OrderType.Ascending);
            var rows = new List<string[]>();
            while (rows.Count < max)
            {
                stop.ThrowIfCancellationRequested();
                var page = api.RetrieveMultiple(q);
                foreach (var e in page.Entities.Take(max - rows.Count))
                    rows.Add(fields.Select(f => f == t.Id ? e.Id.ToString() : e.Contains(f) ? t.Fields[f].Text(e[f]) : "").ToArray());
                progress?.Invoke("Read " + rows.Count + " records from " + table);
                if (!page.MoreRecords) break;
                q.PageInfo.PageNumber++;
                q.PageInfo.PagingCookie = page.PagingCookie;
            }
            return rows;
        }
        // One page of records for viewing: values as Dynamics shows them (names for lookups, labels for choices).
        public RecordPage Page(string table, string[] fields, int size, int number, string cookie)
        {
            var t = Schema(table);
            var q = new QueryExpression(table)
            {
                ColumnSet = new ColumnSet(fields.Where(f => f != t.Id).ToArray()),
                PageInfo = new PagingInfo { Count = size, PageNumber = number, PagingCookie = cookie }
            };
            q.AddOrder(t.Id, OrderType.Ascending);
            var result = api.RetrieveMultiple(q);
            var page = new RecordPage { More = result.MoreRecords, Cookie = result.PagingCookie };
            foreach (var e in result.Entities)
            {
                page.Ids.Add(e.Id);
                page.Rows.Add(fields.Select(f =>
                {
                    if (f == t.Id) return e.Id.ToString();
                    if (e.FormattedValues.ContainsKey(f)) return e.FormattedValues[f];
                    if (!e.Contains(f) || e[f] == null) return "";
                    var value = e[f];
                    if (value is EntityReference r) return r.Name ?? r.Id.ToString();
                    Field known;
                    return t.Fields.TryGetValue(f, out known) ? known.Text(value) : Convert.ToString(value, CultureInfo.InvariantCulture);
                }).ToArray());
            }
            return page;
        }

        public List<Attachment> Attachments(string table, Guid id)
        {
            var t = Schema(table);
            var list = new List<Attachment>();
            // Notes with a file. Notes made by portals and integrations do not always set isdocument, so the file name decides.
            var q = new QueryExpression("annotation") { ColumnSet = new ColumnSet("filename", "filesize", "mimetype", "subject", "createdon") };
            q.Criteria.AddCondition("objectid", ConditionOperator.Equal, id);
            q.Criteria.AddCondition("filename", ConditionOperator.NotNull);
            q.AddOrder("createdon", OrderType.Descending);
            foreach (var n in api.RetrieveMultiple(q).Entities)
                list.Add(new Attachment
                {
                    Kind = "Note", Key = n.Id.ToString(), Table = table, RecordId = id,
                    Name = n.GetAttributeValue<string>("filename") ?? "attachment", Size = n.GetAttributeValue<int>("filesize"),
                    Type = n.GetAttributeValue<string>("mimetype"), From = "Note: " + (n.GetAttributeValue<string>("subject") ?? "(no title)"),
                    Created = n.GetAttributeValue<DateTime?>("createdon")
                });
            if (t.Files.Count > 0)
            {
                Entity e;
                try { e = api.Retrieve(table, id, new ColumnSet(t.Files.Select(f => f.Name).Concat(t.Files.Where(f => f.Kind == "File").Select(f => f.Name + "_name")).ToArray())); }
                catch (Exception) { e = api.Retrieve(table, id, new ColumnSet(t.Files.Select(f => f.Name).ToArray())); }
                foreach (var f in t.Files.Where(f => e.Contains(f.Name) && e[f.Name] != null))
                    list.Add(new Attachment
                    {
                        Kind = f.Kind, Key = f.Name, Table = table, RecordId = id, From = f.Kind + " column: " + f.Display,
                        Name = (f.Kind == "File" && e.Contains(f.Name + "_name") ? e.GetAttributeValue<string>(f.Name + "_name") : null) ?? f.Display
                    });
            }
            // Attachments of emails and other activities about the record.
            try
            {
                var mail = new QueryExpression("activitymimeattachment") { ColumnSet = new ColumnSet("filename", "filesize", "mimetype"), PageInfo = new PagingInfo { Count = 500, PageNumber = 1 } };
                mail.Criteria.AddCondition("filename", ConditionOperator.NotNull);
                var activity = mail.AddLink("activitypointer", "objectid", "activityid", JoinOperator.Inner);
                activity.EntityAlias = "activity";
                activity.Columns = new ColumnSet("subject", "createdon");
                activity.LinkCriteria.AddCondition("regardingobjectid", ConditionOperator.Equal, id);
                foreach (var a in api.RetrieveMultiple(mail).Entities)
                {
                    var subject = (a.GetAttributeValue<AliasedValue>("activity.subject")?.Value as string) ?? "(no subject)";
                    list.Add(new Attachment
                    {
                        Kind = "Activity", Key = a.Id.ToString(), Table = table, RecordId = id, Name = a.GetAttributeValue<string>("filename") ?? "attachment",
                        Size = a.GetAttributeValue<int>("filesize"), Type = a.GetAttributeValue<string>("mimetype"), From = "Email or activity: " + subject,
                        Created = a.GetAttributeValue<AliasedValue>("activity.createdon")?.Value as DateTime?
                    });
                }
            }
            catch (Exception) { }
            // Documents in SharePoint, as on the record's Documents tab. Skipped when SharePoint is not set up.
            try
            {
                var fetch = "<fetch><entity name='sharepointdocument'><attribute name='documentid'/><attribute name='fullname'/><attribute name='absoluteurl'/><attribute name='filesize'/>" +
                    "<attribute name='relativelocation'/><attribute name='fsobjtype'/><attribute name='modified'/><filter><condition attribute='isrecursivefetch' operator='eq' value='1'/></filter>" +
                    "<link-entity name='" + table + "' from='" + t.Id + "' to='regardingobjectid' alias='record'><filter><condition attribute='" + t.Id + "' operator='eq' value='" + id + "'/></filter></link-entity></entity></fetch>";
                foreach (var d in api.RetrieveMultiple(new FetchExpression(fetch)).Entities)
                {
                    var url = d.GetAttributeValue<string>("absoluteurl");
                    if (string.IsNullOrEmpty(url) || d.GetAttributeValue<int>("fsobjtype") == 1) continue;
                    long size = 0;
                    var rawSize = d.Contains("filesize") ? d["filesize"] : null;
                    if (rawSize != null) long.TryParse(Convert.ToString(rawSize, CultureInfo.InvariantCulture), out size);
                    var folderName = System.IO.Path.GetDirectoryName((d.GetAttributeValue<string>("relativelocation") ?? "").Replace('/', '\\')) ?? "";
                    list.Add(new Attachment
                    {
                        Kind = "SharePoint", Key = url, Table = table, RecordId = id, Name = d.GetAttributeValue<string>("fullname") ?? System.IO.Path.GetFileName(url),
                        Size = size, From = "SharePoint" + (folderName == "" ? "" : ": " + folderName), Created = d.GetAttributeValue<DateTime?>("modified")
                    });
                }
            }
            catch (Exception) { }
            return list;
        }

        // Note attachments come from the note body. File and image columns are read in 4 MB blocks.
        public byte[] Download(Attachment a, CancellationToken stop)
        {
            if (a.Kind == "SharePoint") throw new Exception(a.Name + " is in SharePoint. Use Open to view it in the browser.");
            if (a.Kind == "Activity")
            {
                var file = api.Retrieve("activitymimeattachment", Guid.Parse(a.Key), new ColumnSet("body"));
                return Convert.FromBase64String(file.GetAttributeValue<string>("body") ?? "");
            }
            if (a.Kind == "Note")
            {
                var note = api.Retrieve("annotation", Guid.Parse(a.Key), new ColumnSet("documentbody"));
                return Convert.FromBase64String(note.GetAttributeValue<string>("documentbody") ?? "");
            }
            var start = new OrganizationRequest("InitializeFileBlocksDownload");
            start["Target"] = new EntityReference(a.Table, a.RecordId);
            start["FileAttributeName"] = a.Key;
            var info = api.Execute(start).Results;
            var token = (string)info["FileContinuationToken"];
            long size = Convert.ToInt64(info["FileSizeInBytes"], CultureInfo.InvariantCulture);
            if (info.ContainsKey("FileName") && !string.IsNullOrEmpty(info["FileName"] as string)) a.Name = (string)info["FileName"];
            using (var buffer = new System.IO.MemoryStream())
            {
                while (buffer.Length < size)
                {
                    stop.ThrowIfCancellationRequested();
                    var block = new OrganizationRequest("DownloadBlock");
                    block["FileContinuationToken"] = token;
                    block["Offset"] = buffer.Length;
                    block["BlockLength"] = Math.Min(4L * 1024 * 1024, size - buffer.Length);
                    var data = (byte[])api.Execute(block).Results["Data"];
                    if (data == null || data.Length == 0) break;
                    buffer.Write(data, 0, data.Length);
                }
                a.Size = buffer.Length;
                return buffer.ToArray();
            }
        }

        public Dictionary<string, List<Guid>> FindMany(string table, string field, IList<object> values)
        {
            var t = Schema(table);
            var result = new Dictionary<string, List<Guid>>();
            foreach (var chunk in Chunks(values, 200))
            {
                var q = new QueryExpression(table) { ColumnSet = new ColumnSet(field == t.Id ? new string[0] : new[] { field }), PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 } };
                q.Criteria.AddCondition(field, ConditionOperator.In, chunk.ToArray());
                while (true)
                {
                    var page = Retry(() => api.RetrieveMultiple(q));
                    foreach (var e in page.Entities)
                    {
                        var key = Planner.Canon(field == t.Id ? (object)e.Id : e.Contains(field) ? e[field] : null);
                        List<Guid> list;
                        if (!result.TryGetValue(key, out list)) result[key] = list = new List<Guid>();
                        list.Add(e.Id);
                    }
                    if (!page.MoreRecords) break;
                    q.PageInfo.PageNumber++; q.PageInfo.PagingCookie = page.PagingCookie;
                }
            }
            return result;
        }

        public Dictionary<Guid, Snapshot> ReadMany(string table, IList<Guid> ids, IList<string> fields)
        {
            var t = Schema(table);
            var result = new Dictionary<Guid, Snapshot>();
            foreach (var chunk in Chunks(ids.Cast<object>().ToList(), 200))
            {
                var q = new QueryExpression(table) { ColumnSet = new ColumnSet(fields.Where(f => f != t.Id).ToArray()), PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 } };
                q.Criteria.AddCondition(t.Id, ConditionOperator.In, chunk.ToArray());
                while (true)
                {
                    var page = Retry(() => api.RetrieveMultiple(q));
                    foreach (var e in page.Entities)
                    {
                        var snap = new Snapshot();
                        foreach (var f in fields.Where(f => e.Contains(f)))
                        {
                            snap.Values[f] = e[f];
                            if (e[f] is EntityReference r) snap.Names[f] = e.FormattedValues.ContainsKey(f) ? e.FormattedValues[f] : r.Name ?? r.Id.ToString();
                        }
                        result[e.Id] = snap;
                    }
                    if (!page.MoreRecords) break;
                    q.PageInfo.PageNumber++; q.PageInfo.PagingCookie = page.PagingCookie;
                }
            }
            return result;
        }

        static IEnumerable<List<object>> Chunks(IList<object> values, int size)
        {
            for (int i = 0; i < values.Count; i += size) yield return values.Skip(i).Take(size).ToList();
        }

        static string Mime(string name)
        {
            switch (System.IO.Path.GetExtension(name).ToLowerInvariant())
            {
                case ".pdf": return "application/pdf";
                case ".png": return "image/png";
                case ".jpg": case ".jpeg": return "image/jpeg";
                case ".gif": return "image/gif";
                case ".txt": return "text/plain";
                case ".csv": return "text/csv";
                case ".docx": return "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
                case ".xlsx": return "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                case ".pptx": return "application/vnd.openxmlformats-officedocument.presentationml.presentation";
                case ".zip": return "application/zip";
                default: return "application/octet-stream";
            }
        }

        // Notes, file columns and N:N links, added once the record exists. A note with the same file name is not added twice.
        public string Extra(Change change)
        {
            var x = change.Extra;
            var target = new EntityReference(change.Item.Source.Table, change.Item.Id);
            try
            {
                if (x.Kind == "Note")
                {
                    var name = System.IO.Path.GetFileName(x.Path);
                    var q = new QueryExpression("annotation") { ColumnSet = new ColumnSet(false), TopCount = 1 };
                    q.Criteria.AddCondition("objectid", ConditionOperator.Equal, change.Item.Id);
                    q.Criteria.AddCondition("filename", ConditionOperator.Equal, name);
                    if (Retry(() => api.RetrieveMultiple(q)).Entities.Count > 0) return null;
                    var note = new Entity("annotation");
                    note["objectid"] = target;
                    note["subject"] = name;
                    note["filename"] = name;
                    note["mimetype"] = Mime(name);
                    note["documentbody"] = Convert.ToBase64String(System.IO.File.ReadAllBytes(x.Path));
                    Retry(() => api.Execute(new CreateRequest { Target = note }));
                    return null;
                }
                if (x.Kind == "File")
                {
                    var name = System.IO.Path.GetFileName(x.Path);
                    var start = new OrganizationRequest("InitializeFileBlocksUpload");
                    start["Target"] = target; start["FileAttributeName"] = x.Field; start["FileName"] = name;
                    var token = (string)Retry(() => api.Execute(start)).Results["FileContinuationToken"];
                    var bytes = System.IO.File.ReadAllBytes(x.Path);
                    var blocks = new List<string>();
                    for (int offset = 0; offset < bytes.Length || blocks.Count == 0; offset += 4 * 1024 * 1024)
                    {
                        var id = Convert.ToBase64String(Guid.NewGuid().ToByteArray());
                        var up = new OrganizationRequest("UploadBlock");
                        up["BlockId"] = id; up["FileContinuationToken"] = token;
                        up["BlockData"] = bytes.Skip(offset).Take(4 * 1024 * 1024).ToArray();
                        Retry(() => api.Execute(up));
                        blocks.Add(id);
                    }
                    var commit = new OrganizationRequest("CommitFileBlocksUpload");
                    commit["FileContinuationToken"] = token; commit["FileName"] = name; commit["MimeType"] = Mime(name); commit["BlockList"] = blocks.ToArray();
                    Retry(() => api.Execute(commit));
                    return null;
                }
                foreach (var link in x.Links)
                {
                    var relationship = new Relationship(x.Field);
                    if (link.Table == change.Item.Source.Table) relationship.PrimaryEntityRole = EntityRole.Referencing;
                    try
                    {
                        Retry(() => api.Execute(new AssociateRequest
                        {
                            Target = target, Relationship = relationship,
                            RelatedEntities = new EntityReferenceCollection { new EntityReference(link.Table, link.Value) }
                        }));
                    }
                    catch (Exception ex) when (ex.Message.IndexOf("duplicate", StringComparison.OrdinalIgnoreCase) >= 0) { }
                }
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        // Used by Undo: removes a record that the last run created.
        public string Delete(string table, Guid id)
        {
            try { Retry(() => api.Execute(new DeleteRequest { Target = new EntityReference(table, id) })); return null; }
            catch (Exception ex) { return ex.Message.IndexOf("does not exist", StringComparison.OrdinalIgnoreCase) >= 0 ? null : ex.Message; }
        }

        // Used by Undo: puts back the values a record had before the last run.
        public string Restore(string table, Guid id, Dictionary<string, object> values)
        {
            try
            {
                var e = new Entity(table) { Id = id };
                foreach (var pair in values) e[pair.Key] = pair.Value;
                Retry(() => api.Execute(new UpdateRequest { Target = e }));
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }

        public List<Guid> Find(string table, Dictionary<string, object> keys)
        {
            var q = new QueryExpression(table) { TopCount = 2, ColumnSet = new ColumnSet(false) };
            foreach (var pair in keys) q.Criteria.AddCondition(pair.Key, ConditionOperator.Equal, pair.Value);
            return api.RetrieveMultiple(q).Entities.Select(x => x.Id).ToList();
        }
        public string[] Write(List<Change> batch)
        {
            var req = new ExecuteMultipleRequest { Settings = new ExecuteMultipleSettings { ContinueOnError = false, ReturnResponses = true }, Requests = new OrganizationRequestCollection() };
            foreach (var c in batch)
            {
                var e = new Entity(c.Item.Source.Table) { Id = c.Create && !c.Item.PresetId ? Guid.Empty : c.Item.Id };
                foreach (var pair in c.Values) e[pair.Key] = pair.Value is Link l ? new EntityReference(l.Table, l.Value) : pair.Value;
                OrganizationRequest op = c.Create ? (OrganizationRequest)new CreateRequest { Target = e } : new UpdateRequest { Target = e };
                op["SuppressDuplicateDetection"] = false;
                req.Requests.Add(op);
            }
            var result = (ExecuteMultipleResponse)Retry(() => api.Execute(req));
            var errors = Enumerable.Repeat("Not executed", batch.Count).ToArray();
            foreach (var response in result.Responses)
            {
                var i = response.RequestIndex; errors[i] = response.Fault?.Message;
                if (response.Response is CreateResponse created && !batch[i].Item.PresetId) batch[i].Item.Id = created.id;
            }
            return errors;
        }
        public string Verify(Change c)
        {
            var links = c.Values.Where(p => p.Value is Link).ToArray();
            var e = api.Retrieve(c.Item.Source.Table, c.Item.Id, new ColumnSet(links.Select(p => p.Key).ToArray()));
            foreach (var p in links)
            {
                var expected = (Link)p.Value; var got = e.GetAttributeValue<EntityReference>(p.Key);
                if (got?.Id != expected.Value || got.LogicalName != expected.Table) return "Check failed: " + p.Key;
            }
            return null;
        }
    }
}
