using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace MigrationStudio
{
    public class Field
    {
        public string Name, Label, Kind;
        public string[] Targets = new string[0];
        public bool Required, Create = true, Update = true;
        // Labels of a choice, yes/no or status column, for picking fixed values.
        public string[] Choices = new string[0];
        public Func<string, object> Convert = s => s;
        public Func<object, string> Text = o => o == null ? "" : System.Convert.ToString(o, CultureInfo.InvariantCulture);
        public bool Lookup => Targets.Length > 0;
        public bool CanMatch => new[] { "String", "Uniqueidentifier", "Integer", "BigInt" }.Contains(Kind);
        public string Display => string.IsNullOrEmpty(Label) ? Name : Label;
        public string KindText
        {
            get
            {
                switch (Kind)
                {
                    case "String": return "Text";
                    case "Memo": return "Multiple lines of text";
                    case "Integer": return "Whole number";
                    case "BigInt": return "Big integer";
                    case "Decimal": return "Decimal";
                    case "Double": return "Floating point";
                    case "Money": return "Currency";
                    case "Boolean": return "Yes/No";
                    case "DateTime": return "Date and time";
                    case "Picklist": return "Choice";
                    case "Lookup": return "Lookup";
                    case "Customer": return "Customer";
                    case "Owner": return "Owner";
                    case "Uniqueidentifier": return "Unique identifier";
                    case "State": return "Status";
                    case "Status": return "Status reason";
                    case "EntityName": return "Table name";
                    case "MultiSelect": return "Choices";
                    case "File": return "File";
                    case "Image": return "Image";
                    default: return Kind ?? "";
                }
            }
        }
    }
    // A file stored on a record: a note attachment, or the content of a file or image column.
    public class Attachment
    {
        public string Kind, Key, Name, Type, From, Table;
        public Guid RecordId;
        public long Size;
        public DateTime? Created;
    }
    public class RecordPage
    {
        public List<string[]> Rows = new List<string[]>();
        public List<Guid> Ids = new List<Guid>();
        public bool More;
        public string Cookie;
    }
    public class TableInfo
    {
        public string Name, Label;
        public string Display => string.IsNullOrEmpty(Label) ? Name : Label;
    }
    public class Table
    {
        public string Name, Id, Label, PrimaryName;
        public string Display => string.IsNullOrEmpty(Label) ? Name : Label;
        // Every readable column, including read-only ones such as Created On, for browsing.
        public List<Field> Readable = new List<Field>();
        // File and image columns, which hold attachments rather than values.
        public List<Field> Files = new List<Field>();
        public Dictionary<string, Field> Fields = new Dictionary<string, Field>();
        public List<AlternateKey> Keys = new List<AlternateKey>();
        public List<Relation> ManyToMany = new List<Relation>();
        public Field Get(string n) { Field f; if (!Fields.TryGetValue(n ?? "", out f)) throw new Exception(Name + " has no field '" + n + "'"); return f; }
    }
    public class AlternateKey { public string Name, Label; public string[] Fields; }
    public class Relation { public string Name, Other, Label; }
    // Current values of one record: raw values for comparing, and display names of lookups.
    public class Snapshot
    {
        public Dictionary<string, object> Values = new Dictionary<string, object>();
        public Dictionary<string, string> Names = new Dictionary<string, string>();
    }
    // Work done after the records exist: a note attachment, a file column upload, or N:N links.
    public class Extra
    {
        public string Kind, Path, Field, Label;
        public List<Link> Links = new List<Link>();
    }
    public interface IStore
    {
        Table Schema(string table);
        List<Guid> Find(string table, Dictionary<string, object> keys);
        // Finds records for many values of one field. Keys of the result are Planner.Canon(value).
        Dictionary<string, List<Guid>> FindMany(string table, string field, IList<object> values);
        Dictionary<Guid, Snapshot> ReadMany(string table, IList<Guid> ids, IList<string> fields);
        string[] Write(List<Change> batch);
        string Verify(Change change);
        string Extra(Change change);
        // A store for another thread. May return itself when the connection is safe to share.
        IStore Fork();
    }
    public class Link
    {
        public string Table; public Guid Id; public Item Pending;
        public Guid Value => Pending == null ? Id : Pending.Id;
    }
    public class Item
    {
        public Source Source; public Row Row; public Guid Id; public bool New, ReadOnly, PresetId;
        public string MatchedBy = "", Note = "";
        // Field label, value before, value after, for each field an update changes.
        public List<string[]> Diff = new List<string[]>();
        // Values the record had before the run, for Undo.
        public Dictionary<string, object> Before = new Dictionary<string, object>();
        public List<Extra> Extras = new List<Extra>();
        internal List<Tuple<Column, string>> Pairs = new List<Tuple<Column, string>>();
        public Dictionary<string, object> Values = new Dictionary<string, object>(), Later = new Dictionary<string, object>();
        public string Label => System.IO.Path.GetFileName(Source.Path) + " row " + Row.Number;
    }
    public class Change
    {
        public Item Item; public bool Deferred; public Extra Extra;
        public bool Create => Item.New && !Deferred && Extra == null;
        public string Action => Extra != null ? (Extra.Kind == "Associate" ? "Associate" : "Attach") : Deferred ? "Link" : Create ? "Create" : "Update";
        static readonly Dictionary<string, object> None = new Dictionary<string, object>();
        public Dictionary<string, object> Values => Extra != null ? None : Deferred ? Item.Later : Item.Values;
        public string State = "Pending";
        public bool LinksChecked;
    }
    // What Check decided for one row of a file.
    public class RowResult
    {
        public Source Source; public Row Row; public Item Item;
        public string Result = "Problem", Details = "";
        // When and by whom the existing record was last changed in Dataverse, for updates.
        public string LastChanged = "";
        public string Label => System.IO.Path.GetFileName(Source.Path) + " row " + Row.Number;
    }
    public class Plan
    {
        public List<Column> SuggestedDeferrals = new List<Column>();
        public List<string> Errors = new List<string>();
        public List<string> Warnings = new List<string>();
        public List<RowResult> Rows = new List<RowResult>();
        public List<Item> Items = new List<Item>();
        public List<List<Change>> Steps = new List<List<Change>>();
        public IEnumerable<Change> Changes => Steps.SelectMany(s => s);
        public void Run(IStore store, CancellationToken stop, Action<string> progress, ManualResetEventSlim gate, int parallel = 1)
        {
            if (Errors.Count > 0 || Changes.Any(c => c.State != "Pending")) throw new Exception("Revalidate before running.");
            int total = Changes.Count(), done = 0;
            var forks = new ThreadLocal<IStore>(() => store.Fork());
            foreach (var group in Steps)
            {
                if (group[0].Extra != null)
                {
                    foreach (var c in group)
                    {
                        gate.Wait(stop);
                        progress((c.Extra.Kind == "Associate" ? "Linking " : "Attaching ") + c.Extra.Label + " (" + (++done) + " / " + total + ")");
                        c.State = "Outcome unknown";
                        c.State = store.Extra(c) ?? "Written";
                    }
                    if (group.Any(c => c.State != "Written")) throw new Exception("Some files or links could not be added. See History.");
                    continue;
                }
                var batches = new List<List<Change>>();
                for (int i = 0; i < group.Count; i += 50) batches.Add(group.Skip(i).Take(50).ToList());
                int failed = 0;
                Action<List<Change>, IStore> send = (batch, target) =>
                {
                    gate.Wait(stop);
                    if (Volatile.Read(ref failed) != 0) return;
                    if (batch.Any(c => c.Values.Values.OfType<Link>().Any(l => l.Value == Guid.Empty))) throw new Exception("Unresolved lookup. Revalidate.");
                    foreach (var c in batch) c.State = "Outcome unknown";
                    var errors = target.Write(batch);
                    for (int j = 0; j < batch.Count; j++) batch[j].State = errors[j] ?? "Written";
                    progress("Writing " + Interlocked.Add(ref done, batch.Count) + " / " + total);
                    if (errors.Any(x => x != null)) Interlocked.Exchange(ref failed, 1);
                };
                if (parallel <= 1 || batches.Count == 1)
                    foreach (var batch in batches) { send(batch, store); if (failed != 0) break; }
                else
                    Parallel.ForEach(batches, new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = stop }, batch => send(batch, forks.Value));
                if (failed != 0) throw new Exception("Batch contained errors. Earlier writes may have succeeded. See History and revalidate.");
            }
            foreach (var c in Changes.Where(c => c.Values.Values.OfType<Link>().Any()))
            {
                gate.Wait(stop); progress("Checking " + c.Item.Label);
                var problem = store.Verify(c);
                if (problem == null) c.LinksChecked = true; else c.State = problem;
            }
            progress("Finished " + total + " changes");
        }
    }
    public class Planner
    {
        readonly IStore db;
        readonly Dictionary<string, List<Guid>> cache = new Dictionary<string, List<Guid>>();
        readonly Dictionary<string, List<Item>> index = new Dictionary<string, List<Item>>(StringComparer.OrdinalIgnoreCase);
        // Rows that failed their own checks, so a lookup that needs one of them can say what it is waiting for.
        readonly Dictionary<string, Item> failed = new Dictionary<string, Item>(StringComparer.OrdinalIgnoreCase);
        readonly Plan plan = new Plan();
        readonly Dictionary<Item, RowResult> rowOf = new Dictionary<Item, RowResult>();
        // Existing records that a file updates, by table and ID.
        readonly Dictionary<string, Item> updating = new Dictionary<string, Item>();
        public Planner(IStore store) { db = store; }
        static string Token(string table, string field, object v) => table + "." + field + "=" + v;
        static string FindKey(string table, Dictionary<string, object> keys) => table + string.Concat(keys.Select(k => "/" + k.Key + ":" + k.Value.ToString().Length + ":" + k.Value));
        static Dictionary<string, object> One(string field, object v) => new Dictionary<string, object> { { field, v } };
        // Dataverse compares text without case, so lookups do too.
        public static string Canon(object v) => v is string s ? s.Trim().ToLowerInvariant() : Convert.ToString(v, CultureInfo.InvariantCulture);
        public static bool IsSpecial(string field) => field != null && field.StartsWith("@");

        List<Guid> Find(string table, Dictionary<string, object> keys)
        {
            string key = FindKey(table, keys);
            List<Guid> ids; if (!cache.TryGetValue(key, out ids)) cache[key] = ids = db.Find(table, keys);
            return ids;
        }

        // Looks many values up at once and fills the cache, so a big file needs a few queries instead of one per row.
        void Prefetch(string table, string field, IEnumerable<object> values)
        {
            var list = values.Where(v => v != null && !(v is string x && x == "")).GroupBy(Canon).Select(g => g.First())
                .Where(v => !cache.ContainsKey(FindKey(table, One(field, v)))).ToList();
            if (list.Count == 0) return;
            var found = db.FindMany(table, field, list);
            foreach (var v in list)
            {
                List<Guid> ids;
                cache[FindKey(table, One(field, v))] = found.TryGetValue(Canon(v), out ids) ? ids : new List<Guid>();
            }
        }

        static object TryConvert(Field f, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            try { return f.Convert(text); } catch (Exception) { return null; }
        }

        Link Resolve(Item item, Column c, Field field, string val)
        {
            if (!field.Targets.Contains(c.Target)) throw new Exception("Select a valid related table.");
            var target = db.Schema(c.Target); var match = target.Get(c.Match);
            if (!match.CanMatch) throw new Exception("Use a text, integer or GUID match column.");
            var v = match.Convert(val);
            var ids = Find(target.Name, new Dictionary<string, object> { { match.Name, v } });
            if (ids.Count > 1) throw new Exception("More than one related record matches this value. Choose a match field that is unique.");
            List<Item> rows;
            index.TryGetValue(Token(target.Name, match.Name, v), out rows);
            if (rows != null && rows.Count > 1) throw new Exception("Multiple source matches. Resolve duplicates.");
            var other = rows?.FirstOrDefault();
            if (ids.Count == 1)
            {
                if (other != null && other.Id != ids[0]) throw new Exception("Source and Dataverse identify different records.");
                Item updated; updating.TryGetValue(target.Name + "/" + ids[0], out updated);
                if (updated != null && updated.Values.ContainsKey(match.Name) && !string.Equals(updated.Values[match.Name].ToString(), v.ToString(), StringComparison.OrdinalIgnoreCase)) throw new Exception("Match value will change.");
                return new Link { Table = target.Name, Id = ids[0] };
            }
            var described = (target.Label ?? target.Name) + " with " + (match.Name == target.Id ? "Record ID" : match.Display) + " = " + val;
            Item broken;
            if (other == null && c.Missing != "Existing only" && failed.TryGetValue(Token(target.Name, match.Name, v), out broken))
                throw new Exception("Waits for " + broken.Label + ", which would create the " + described + " but has a problem of its own. Fix that row and this one is solved too.");
            if (other == null || other.ReadOnly || c.Missing == "Existing only")
                throw new Exception("No match: no " + described + " exists in Dataverse" + (c.Missing == "Existing only" ? "." : " or in your files."));
            return new Link { Table = target.Name, Pending = other };
        }

        void Fail(Item item, string message)
        {
            plan.Errors.Add(item.Label + " • " + message);
            RowResult row;
            if (!rowOf.TryGetValue(item, out row)) return;
            row.Details = row.Result == "Problem" ? row.Details + "  " + message.Replace(" • ", ": ") : message.Replace(" • ", ": ");
            row.Result = "Problem";
        }

        static bool Same(Field f, string before, string after)
        {
            if (f.Kind == "String" || f.Kind == "Memo") return string.Equals(before ?? "", after ?? "", StringComparison.Ordinal);
            decimal x, y;
            if (decimal.TryParse(before, NumberStyles.Float, CultureInfo.InvariantCulture, out x) && decimal.TryParse(after, NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return x == y;
            return string.Equals(before ?? "", after ?? "", StringComparison.OrdinalIgnoreCase);
        }

        // Drops values that Dataverse already has, and records before / after for the rest.
        void Compare(Item item, Dictionary<string, object> values, Snapshot snap, Table t)
        {
            foreach (var key in values.Keys.ToList())
            {
                var f = t.Get(key);
                object old; snap.Values.TryGetValue(key, out old);
                var now = values[key];
                var link = now as Link;
                string before = old == null ? "" : f.Text(old);
                string after = link != null ? (link.Pending != null ? null : link.Id.ToString()) : f.Text(now);
                if (after != null && Same(f, before, after)) { values.Remove(key); continue; }
                item.Before[key] = old;
                string shownBefore; if (!snap.Names.TryGetValue(key, out shownBefore)) shownBefore = before;
                string shownAfter = link == null ? after : link.Pending != null ? "new record from " + link.Pending.Label : link.Id.ToString();
                item.Diff.Add(new[] { f.Display, shownBefore == "" ? "(empty)" : shownBefore, shownAfter == "" ? "(empty)" : shownAfter });
            }
        }

        public Plan Build(Project project, Dictionary<Source, SheetData> files, CancellationToken stop, Action<string> progress)
        {
            if (project.Sources.Count == 0) throw new Exception("Add a file first.");
            var untargeted = project.Sources.FirstOrDefault(s => string.IsNullOrWhiteSpace(s.Table));
            if (untargeted != null) throw new Exception(System.IO.Path.GetFileName(untargeted.Path) + " / " + untargeted.Sheet + ": choose a Dataverse table first.");
            foreach (var group in project.Sources.GroupBy(s => s.Table))
            {
                var keyed = group.Where(s => s.Keys().Any()).ToList();
                if (keyed.Select(s => string.Join(",", s.Keys().Select(c => c.Field).OrderBy(x => x))).Distinct().Count() > 1)
                    throw new Exception(group.Key + ": every file for this table must use the same key columns, so a record is recognised the same way in each file.");
            }
            var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var ids = new Dictionary<string, string>();
            foreach (var src in project.Sources)
            {
                var t = db.Schema(src.Table);
                var cols = src.Columns.Where(c => !string.IsNullOrWhiteSpace(c.Field) && !IsSpecial(c.Field)).ToList();
                var specials = src.Columns.Where(c => IsSpecial(c.Field)).ToList();
                var file = System.IO.Path.GetFileName(src.Path);
                var folder = System.IO.Path.GetDirectoryName(src.Path) ?? "";
                var rows = files[src].Rows;
                if (!new[] { "Create", "Update", "Upsert", "Lookup only" }.Contains(src.Mode)) throw new Exception("Invalid operation.");
                var keyCols = src.Keys().Where(c => c.Field != "" && !IsSpecial(c.Field)).ToList();
                if (keyCols.Any(k => !t.Get(k.Field).CanMatch)) throw new Exception(file + ": a key column must be text, a whole number or an ID. Lookups and choices cannot be keys.");
                if (keyCols.Count == 0 && (src.Mode == "Update" || src.Mode == "Lookup only"))
                    throw new Exception(file + ": choose a key column on Field mapping so existing records can be found.");
                if (keyCols.Count == 0 && src.Mode == "Upsert")
                    plan.Warnings.Add(file + ": no key column, so duplicates are not checked and all " + rows.Count + " rows will be created as new records.");
                if (cols.GroupBy(c => c.Field).Any(g => g.Count() > 1)) throw new Exception(file + ": two columns are mapped to the same field.");
                foreach (var d in src.Defaults.Where(d => d.Field != ""))
                {
                    if (!t.Fields.ContainsKey(d.Field)) throw new Exception(file + ": the fixed value field " + d.Field + " does not exist in " + t.Name + ".");
                    if (cols.Any(c => c.Field == d.Field)) plan.Warnings.Add(file + ": " + t.Fields[d.Field].Display + " has a column and a fixed value. The fixed value is used only where the column is empty.");
                }

                // Read existing records and related records for the whole file in a few queries.
                if (keyCols.Count == 1)
                {
                    var kf = t.Get(keyCols[0].Field);
                    progress("Looking up existing " + t.Name + " records…");
                    Prefetch(t.Name, kf.Name, rows.Select(r => TryConvert(kf, Safe(r, keyCols[0]))));
                }
                foreach (var c in cols.Where(c => t.Get(c.Field).Lookup && c.Target != "" && c.Match != "")
                    .Concat(specials.Where(c => c.Field.StartsWith("@nn:") && c.Target != "" && c.Match != "")))
                {
                    stop.ThrowIfCancellationRequested();
                    Table related; Field m;
                    try { related = db.Schema(c.Target); } catch (Exception) { continue; }
                    if (!related.Fields.TryGetValue(c.Match, out m) || !m.CanMatch) continue;
                    progress("Looking up related " + related.Name + " records…");
                    Prefetch(related.Name, m.Name, rows.SelectMany(r => Safe(r, c).Split(';')).Select(v => TryConvert(m, v.Trim())));
                }

                foreach (var row in rows)
                {
                    stop.ThrowIfCancellationRequested();
                    var item = new Item { Source = src, Row = row, ReadOnly = src.Mode == "Lookup only" };
                    var result = new RowResult { Source = src, Row = row, Item = item };
                    plan.Rows.Add(result);
                    rowOf[item] = result;
                    if (row.Number % 200 == 0) progress("Checking " + item.Label);
                    try
                    {
                        var keys = new Dictionary<string, object>();
                        foreach (var c in cols)
                        {
                            var f = t.Get(c.Field); string s = row.Get(c);
                            if (s == "" || f.Lookup) continue;
                            object v; try { v = f.Convert(s); } catch (Exception ex) { throw new Exception(c.Header + ": " + ex.Message); }
                            if (c.Key) keys.Add(f.Name, v);
                            if (f.Name != t.Id) item.Values.Add(f.Name, v);
                            else if (!c.Key) throw new Exception("The record ID column must be the key.");
                        }
                        var found = new List<Guid>();
                        if (keyCols.Count > 0 && keys.Count < keyCols.Count)
                        {
                            // A row without its key value cannot be matched, so it can only be a new record.
                            if (src.Mode == "Update" || item.ReadOnly) throw new Exception(string.Join(", ", keyCols.Where(k => !keys.ContainsKey(k.Field)).Select(k => k.Header)) + " is empty, so the existing record cannot be found.");
                            item.Note = string.Join(", ", keyCols.Where(k => !keys.ContainsKey(k.Field)).Select(k => k.Header)) + " is empty, so this row is created as a new record.";
                            keys.Clear();
                        }
                        else if (keys.Count > 0)
                        {
                            item.MatchedBy = string.Join(" + ", keys.Select(k => (k.Key == t.Id ? "Record ID" : t.Get(k.Key).Display) + " = " + k.Value));
                            var signature = t.Name + string.Concat(keys.OrderBy(k => k.Key).Select(k => "/" + k.Key + ":" + Canon(k.Value)));
                            string first;
                            if (seen.TryGetValue(signature, out first)) throw new Exception("Duplicate in your files: " + item.MatchedBy + " is also on " + first + ". Keep one of the rows.");
                            seen[signature] = item.Label;
                            found = Find(t.Name, keys);
                            if (found.Count > 1) throw new Exception(found.Count + " Dataverse records have " + item.MatchedBy + ". Use a key that is unique, or clean up the duplicates in Dataverse first.");
                        }
                        item.New = found.Count == 0;
                        if (item.New && (src.Mode == "Update" || item.ReadOnly)) throw new Exception("No existing record has " + item.MatchedBy + ".");
                        if (!item.New && src.Mode == "Create") throw new Exception("Already in Dataverse (" + item.MatchedBy + "). The file is set to create new records only.");
                        if (item.New && keys.ContainsKey(t.Id))
                        {
                            if (!src.KeepIds) throw new Exception("No record with this ID exists in the connected environment. Clear the ID to create it as a new record, or turn on \"Keep record IDs\" for this file.");
                            item.Id = (Guid)keys[t.Id]; item.PresetId = true;
                        }
                        if (!item.New)
                        {
                            item.Id = found[0];
                            string other;
                            if (ids.TryGetValue(t.Name + item.Id, out other)) throw new Exception("Updates the same Dataverse record as " + other + ". Keep one of the rows.");
                            ids[t.Name + item.Id] = item.Label;
                        }
                        if (!item.ReadOnly)
                        {
                            foreach (var d in src.Defaults.Where(d => d.Field != "" && (!d.CreateOnly || item.New)))
                            {
                                var f = t.Get(d.Field);
                                if (f.Lookup || item.Values.ContainsKey(f.Name) || cols.Any(c => c.Field == f.Name && row.Get(c) != "")) continue;
                                try { item.Values[f.Name] = f.Convert(d.Value); }
                                catch (Exception ex) { throw new Exception("Fixed value for " + f.Display + ": " + ex.Message); }
                            }
                            foreach (var f in t.Fields.Values.Where(f => item.New && f.Required && f.Create))
                                if (!cols.Any(c => c.Field == f.Name && row.Get(c) != "") && !item.Values.ContainsKey(f.Name) && !src.Defaults.Any(d => d.Field == f.Name))
                                    throw new Exception("Required field missing: " + f.Display + " (" + f.Name + "). New records need a value. Map a column or add a fixed value on Field mapping.");
                            // A field Dataverse accepts only on create (or only on update) is left out of the other kind of write.
                            var skipped = new List<string>();
                            foreach (var c in cols.Where(c => c.Field != t.Id && row.Get(c) != ""))
                            {
                                var f = t.Get(c.Field);
                                if (item.New ? f.Create : f.Update) continue;
                                item.Values.Remove(f.Name);
                                if (!skipped.Contains(f.Display)) skipped.Add(f.Display);
                            }
                            if (skipped.Count > 0)
                                item.Note = (item.Note == "" ? "" : item.Note + "  ") + "Not written: " + string.Join(", ", skipped) + (item.New ? " (can only be changed on existing records)." : " (can only be set when a record is created).");
                            foreach (var c in specials)
                            {
                                var val = row.Get(c);
                                if (val == "") continue;
                                if (c.Field.StartsWith("@nn:")) { item.Pairs.Add(Tuple.Create(c, val)); continue; }
                                var path = System.IO.Path.IsPathRooted(val) ? val : System.IO.Path.Combine(folder, val);
                                if (!System.IO.File.Exists(path)) throw new Exception(c.Header + ": file not found: " + path);
                                var column = c.Field.StartsWith("@file:") ? c.Field.Substring(6) : null;
                                if (column != null && !t.Files.Any(x => x.Name == column)) throw new Exception(t.Name + " has no file column " + column + ".");
                                item.Extras.Add(new Extra { Kind = column == null ? "Note" : "File", Path = path, Field = column, Label = System.IO.Path.GetFileName(path) });
                            }
                        }
                        plan.Items.Add(item);
                        if (!item.New && !item.ReadOnly) updating[t.Name + "/" + item.Id] = item;
                        result.Result = item.ReadOnly ? "Lookup only" : item.New ? "Create" : "Update";
                        result.Details = item.Note;
                        foreach (var pair in item.Values.Where(p => t.Get(p.Key).CanMatch))
                        {
                            string token = Token(t.Name, pair.Key, pair.Value);
                            if (!index.ContainsKey(token)) index[token] = new List<Item>();
                            index[token].Add(item);
                        }
                        if (item.PresetId || keys.ContainsKey(t.Id))
                        {
                            var token = Token(t.Name, t.Id, keys.ContainsKey(t.Id) ? keys[t.Id] : item.Id);
                            if (!index.ContainsKey(token)) index[token] = new List<Item>();
                            index[token].Add(item);
                        }
                    }
                    catch (Exception e)
                    {
                        plan.Errors.Add(item.Label + " • " + e.Message); result.Details = e.Message;
                        foreach (var pair in item.Values.Where(p => t.Get(p.Key).CanMatch)) failed[Token(t.Name, pair.Key, pair.Value)] = item;
                    }
                }
            }

            int resolved = 0;
            foreach (var item in plan.Items.Where(i => !i.ReadOnly))
            {
                if (++resolved % 500 == 0) progress("Resolving lookups, row " + resolved + " of " + plan.Items.Count + "…");
                var t = db.Schema(item.Source.Table);
                var row = rowOf[item];
                foreach (var c in item.Source.Columns.Where(c => c.Field != "" && !IsSpecial(c.Field) && t.Get(c.Field).Lookup))
                {
                    stop.ThrowIfCancellationRequested();
                    try
                    {
                        var f = t.Get(c.Field); var val = item.Row.Get(c);
                        if (val == "" || (item.New ? !f.Create : !f.Update)) continue;
                        var l = Resolve(item, c, f, val);
                        if (c.Later)
                        {
                            if ((f.Required && item.New) || !f.Update) throw new Exception("Cannot defer this lookup.");
                            item.Later.Add(f.Name, l);
                        }
                        else item.Values.Add(f.Name, l);
                        row.Details = (row.Details == "" ? "" : row.Details + "  ") + f.Display + ": " + (l.Pending != null ? "new record from " + l.Pending.Label : "existing record") + (c.Later ? ", set afterwards." : ".");
                    }
                    catch (Exception e) { Fail(item, c.Header + " • " + e.Message); }
                }
                foreach (var d in item.Source.Defaults.Where(d => d.Field != "" && (!d.CreateOnly || item.New)))
                {
                    var f = t.Get(d.Field);
                    if (!f.Lookup || item.Values.ContainsKey(f.Name) || item.Later.ContainsKey(f.Name)) continue;
                    try
                    {
                        var col = new Column { Header = "Fixed value", Target = d.Target != "" ? d.Target : f.Targets[0], Match = d.Match, Missing = "Existing only" };
                        item.Values[f.Name] = Resolve(item, col, f, d.Value);
                    }
                    catch (Exception e) { Fail(item, "Fixed value for " + f.Display + " • " + e.Message); }
                }
                foreach (var pair in item.Pairs)
                {
                    var c = pair.Item1;
                    try
                    {
                        var rel = t.ManyToMany.FirstOrDefault(r => r.Name == c.Field.Substring(4));
                        if (rel == null) throw new Exception("The N:N relationship " + c.Field.Substring(4) + " was not found.");
                        var field = new Field { Name = c.Field, Targets = new[] { rel.Other } };
                        var col = new Column { Header = c.Header, Target = rel.Other, Match = c.Match, Missing = c.Missing };
                        var links = pair.Item2.Split(';').Select(v => v.Trim()).Where(v => v != "").Select(v => Resolve(item, col, field, v)).ToList();
                        item.Extras.Add(new Extra { Kind = "Associate", Field = rel.Name, Links = links, Label = links.Count + " " + rel.Label + " links for " + item.Label });
                        row.Details = (row.Details == "" ? "" : row.Details + "  ") + rel.Label + ": " + links.Count + (links.Count == 1 ? " link." : " links.");
                    }
                    catch (Exception e) { Fail(item, c.Header + " • " + e.Message); }
                }
                foreach (var x in item.Extras.Where(x => x.Kind != "Associate"))
                    row.Details = (row.Details == "" ? "" : row.Details + "  ") + (x.Kind == "Note" ? "Attach " + x.Label + " as a note." : "Upload " + x.Label + " to " + x.Field + ".");
            }

            // Compare with what Dataverse has now, so unchanged values are not written again.
            foreach (var group in plan.Items.Where(i => !i.New && !i.ReadOnly).GroupBy(i => i.Source.Table))
            {
                stop.ThrowIfCancellationRequested();
                var t = db.Schema(group.Key);
                var fields = group.SelectMany(i => i.Values.Keys.Concat(i.Later.Keys)).Distinct().ToList();
                if (fields.Count == 0) continue;
                var audit = new[] { "modifiedon", "modifiedby" }.Where(f => t.Readable.Any(r => r.Name == f) && !fields.Contains(f)).ToList();
                fields.AddRange(audit);
                progress("Reading current values of " + group.Count() + " " + t.Name + " records…");
                var snaps = db.ReadMany(t.Name, group.Select(i => i.Id).Distinct().ToList(), fields);
                progress("Comparing " + group.Count() + " " + t.Name + " records with your file…");
                foreach (var item in group)
                {
                    Snapshot snap;
                    if (!snaps.TryGetValue(item.Id, out snap)) continue;
                    Compare(item, item.Values, snap, t);
                    Compare(item, item.Later, snap, t);
                    var row = rowOf[item];
                    object when, who; string whoName;
                    snap.Values.TryGetValue("modifiedon", out when);
                    if (!snap.Names.TryGetValue("modifiedby", out whoName)) { snap.Values.TryGetValue("modifiedby", out who); whoName = who == null ? "" : who.ToString(); }
                    if (when is DateTime changed) row.LastChanged = changed.ToLocalTime().ToString("yyyy-MM-dd HH:mm") + (string.IsNullOrEmpty(whoName) ? "" : " by " + whoName);
                    else if (!string.IsNullOrEmpty(whoName)) row.LastChanged = "by " + whoName;
                    if (row.Result == "Update" && item.Values.Count == 0 && item.Later.Count == 0 && item.Extras.Count == 0)
                    {
                        row.Result = "No change";
                        row.Details = "Already matches Dataverse. Nothing is written for this row.";
                    }
                }
            }

            if (plan.Errors.Count != 0) return plan;
            var remaining = plan.Items.Where(i => !i.ReadOnly && (i.New || i.Values.Count > 0)).ToList();
            var completed = new HashSet<Item>(plan.Items.Where(i => !i.New));
            while (remaining.Count > 0)
            {
                var ready = remaining.Where(i => i.Values.Values.OfType<Link>().All(l => l.Pending == null || completed.Contains(l.Pending))).ToList();
                if (ready.Count == 0)
                {
                    // Follow unresolved prerequisites until a row repeats. Suggest a move only on the cycle itself.
                    var path = new List<Item>(); var node = remaining[0];
                    while (!path.Contains(node))
                    {
                        path.Add(node); node = node.Values.Values.OfType<Link>().First(l => l.Pending != null && !completed.Contains(l.Pending)).Pending;
                    }
                    var cycle = path.Skip(path.IndexOf(node)).ToList();
                    foreach (var member in cycle)
                    {
                        foreach (var pair in member.Values.Where(k => k.Value is Link edge && cycle.Contains(edge.Pending)))
                        {
                            var f = db.Schema(member.Source.Table).Get(pair.Key);
                            if (f.Update && !f.Required)
                            {
                                plan.SuggestedDeferrals.Add(member.Source.Columns.First(c => c.Field == pair.Key)); break;
                            }
                        }
                        if (plan.SuggestedDeferrals.Count > 0) break;
                    }
                    var stuck = node; Fail(stuck, "Dependency cycle: two files point at each other. Use Fix the loop, or tick \"Set this link after all records exist\" on one of the lookups."); break;
                }
                var first = ready[0].Source;
                var group = ready.Where(i => i.Source == first).ToList();
                plan.Steps.Add(group.Select(i => new Change { Item = i }).ToList());
                completed.UnionWith(group); remaining.RemoveAll(i => completed.Contains(i));
            }
            foreach (var g in plan.Items.Where(i => i.Later.Count > 0).GroupBy(i => i.Source)) plan.Steps.Add(g.Select(i => new Change { Item = i, Deferred = true }).ToList());
            var extras = plan.Items.SelectMany(i => i.Extras.Select(x => new Change { Item = i, Extra = x })).ToList();
            if (extras.Count > 0) plan.Steps.Add(extras);
            return plan;
        }

        static string Safe(Row r, Column c) { try { return r.Get(c); } catch (Exception) { return ""; } }
    }
}
