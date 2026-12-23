using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace MigrationStudio
{
    class UndoStep
    {
        public string Table, Label, Record;
        public Guid Id;
        public bool Created;
        public Dictionary<string, object> Before = new Dictionary<string, object>();
    }

    public partial class Workspace
    {
        static readonly string[] DateFormats = { "", "excel", "dd/MM/yyyy", "MM/dd/yyyy", "dd-MM-yyyy", "dd.MM.yyyy", "d/M/yyyy", "M/d/yyyy", "dd/MM/yyyy HH:mm", "MM/dd/yyyy HH:mm", "yyyy/MM/dd" };
        static readonly string[] DateFormatNames = { "ISO, as 2026-12-31 (default)", "Excel date numbers, as 46022", "31/12/2026", "12/31/2026", "31-12-2026", "31.12.2026", "1/2/2026 (day first, no zeros)", "2/1/2026 (month first, no zeros)", "31/12/2026 14:30", "12/31/2026 14:30", "2026/12/31" };

        List<UndoStep> lastRun;
        bool planStale;
        readonly Dictionary<string, List<Tuple<PickItem, string, string>>> recordCache = new Dictionary<string, List<Tuple<PickItem, string, string>>>();
        bool lastRunStopped;
        int runParallel = 1;

        // ---------- special mappings and transforms ----------

        static string Cell(Row r, Column c) { try { return r.Get(c); } catch (Exception) { return ""; } }

        // The field a column writes to, including the special targets for files and N:N links.
        Field FieldOf(Table t, Column c)
        {
            Field f;
            if (t.Fields.TryGetValue(c.Field ?? "", out f)) return f;
            if (c.Field == "@note") return new Field { Name = "@note", Label = "Note attachment", Kind = "File path" };
            if ((c.Field ?? "").StartsWith("@file:"))
            {
                var column = t.Files.FirstOrDefault(x => x.Name == c.Field.Substring(6));
                return new Field { Name = c.Field, Label = "File column: " + (column?.Display ?? c.Field.Substring(6)), Kind = "File path" };
            }
            if ((c.Field ?? "").StartsWith("@nn:"))
            {
                var rel = t.ManyToMany.FirstOrDefault(x => x.Name == c.Field.Substring(4));
                return new Field { Name = c.Field, Label = "N:N with " + (rel == null ? "?" : TableLabel(rel.Other)), Kind = "N:N links", Targets = rel == null ? new string[0] : new[] { rel.Other } };
            }
            return null;
        }

        IEnumerable<PickItem> SpecialItems(Table t)
        {
            yield return new PickItem("@note", "Attach the file as a note", "", "File path", "Cell holds a file path");
            foreach (var f in t.Files.Where(x => x.Kind == "File"))
                yield return new PickItem("@file:" + f.Name, "Upload into file column " + f.Display, f.Name, "File path", "Cell holds a file path");
            foreach (var r in t.ManyToMany)
                yield return new PickItem("@nn:" + r.Name, "Link through N:N with " + TableLabel(r.Other), r.Name, "N:N links", "Values separated by ;");
        }

        void EditMap(Column c, Field f, SheetData data, Action done)
        {
            var current = c.Map ?? "";
            if (current == "")
            {
                var raw = c.Map; c.Map = "";
                var distinct = data.Rows.Select(r => Cell(r, c)).Where(v => v != "").Distinct(StringComparer.OrdinalIgnoreCase).Take(40).ToList();
                c.Map = raw;
                current = string.Join(Environment.NewLine, distinct.Select(v => v + " = " + (f.Choices.FirstOrDefault(x => string.Equals(x, v, StringComparison.OrdinalIgnoreCase)) ?? "")));
            }
            var prompt = "One translation per line, as  value in file = value for Dataverse. Lines without a value after = are ignored, and values not listed are kept as they are." +
                (f.Choices.Length > 0 ? "\nAllowed values: " + string.Join(", ", f.Choices.Take(20)) + (f.Choices.Length > 20 ? ", …" : "") : "");
            var text = ui.AskText("Translate values of \"" + c.Header + "\"", prompt, current.Replace("\n", Environment.NewLine), true);
            if (text == null) return;
            c.Map = string.Join("\n", text.Replace("\r", "").Split('\n').Where(l => l.Contains("=") && l.Substring(l.IndexOf('=') + 1).Trim() != "").Select(l => l.Trim()));
            done();
            status.Text = c.Map == "" ? "No translations for " + c.Header + "." : c.Map.Split('\n').Length + " translations set for " + c.Header + ".";
        }

        string FormulaHelp(SheetData data) =>
            "Use column names in braces. Examples:\n" +
            "  {FirstName} {LastName}  joins two columns\n" +
            "  {FullName|word:1}  first word,  {FullName|word:2+}  the rest,  {FullName|word:last}  last word\n" +
            "  {Address|part:2:,}  second part when split by a comma\n" +
            "Columns: " + string.Join(", ", data.Headers.Take(15)) + (data.Headers.Length > 15 ? ", …" : "");

        void AddCombined(Source source)
        {
            var data = files[source];
            var start = data.Headers.Length > 1 ? "{" + data.Headers[0] + "} {" + data.Headers[1] + "}" : "{" + data.Headers[0] + "}";
            var formula = AskFormula(data, start);
            if (formula == null) return;
            var name = formula.Length > 40 ? formula.Substring(0, 40) + "…" : formula;
            var c = new Column { Header = "Combined: " + name, Formula = formula };
            for (int i = 2; source.Columns.Any(x => x.Header == c.Header); i++) c.Header = "Combined " + i + ": " + name;
            source.Columns.Add(c);
            focusColumn = c;
            Changed();
            ShowPage(Pages.Mapping);
            status.Text = "Added " + c.Header + ". First row gives \"" + Cell(data.Rows.First(), c) + "\". Now choose its Dataverse field.";
        }

        string AskFormula(SheetData data, string start)
        {
            var formula = ui.AskText("Combined column", FormulaHelp(data), start, false);
            if (formula == null || formula.Trim() == "") return null;
            formula = formula.Trim();
            data.Rows.FirstOrDefault()?.Evaluate(formula);
            return formula;
        }

        void EditFormula(Source source, Column c, Action done)
        {
            var formula = AskFormula(files[source], c.Formula);
            if (formula == null) return;
            c.Formula = formula;
            done();
        }

        void UseAlternateKey(Source source, Table t)
        {
            var key = ui.Pick("Alternate key for " + t.Display, new[] { "Key", "Columns" },
                t.Keys.Select(k => new PickItem(k.Name, k.Label, string.Join(" + ", k.Fields.Select(f => t.Fields.ContainsKey(f) ? t.Fields[f].Display : f)))).ToList(), null);
            if (key == null) return;
            var chosen = t.Keys.First(k => k.Name == key);
            var missing = chosen.Fields.Where(f => !source.Columns.Any(c => c.Field == f)).Select(f => t.Fields.ContainsKey(f) ? t.Fields[f].Display : f).ToList();
            if (missing.Count > 0) throw new Exception("Map a column to " + string.Join(" and ", missing) + " first, then use this key.");
            foreach (var c in source.Columns) c.Key = chosen.Fields.Contains(c.Field);
            Changed();
            ShowPage(Pages.Mapping);
            status.Text = "Existing records are now found with the alternate key " + chosen.Label + ".";
        }

        // ---------- fixed values ----------

        Control FixedValuesPanel(Source source, Table t)
        {
            if (source.Defaults.Count == 0) return null;
            var box = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = Surface, Padding = new Padding(10, 6, 10, 6), Height = Math.Min(150, 30 + source.Defaults.Count * 30) };
            box.Controls.Add(Lbl("Fixed values", Muted, 8.5f, true));
            foreach (var d in source.Defaults.ToList())
            {
                Field f; t.Fields.TryGetValue(d.Field, out f);
                var line = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
                var text = (f?.Display ?? d.Field) + "  =  " + (string.IsNullOrEmpty(d.Label) ? d.Value : d.Label) + (f != null && f.Lookup ? "  (" + TableLabel(d.Target) + ")" : "") + (d.CreateOnly ? "   ·  new records only" : "   ·  new and updated records");
                line.Controls.Add(Lbl(text, Ink));
                var remove = Btn("Remove", () => { source.Defaults.Remove(d); Changed(); ShowPage(Pages.Mapping); });
                remove.MinimumSize = new Size(0, 24); remove.Margin = new Padding(0, 2, 0, 0);
                line.Controls.Add(remove);
                box.Controls.Add(line);
            }
            return box;
        }

        void AddFixedValue(Source source, Table t)
        {
            var items = t.Fields.Values.Where(f => f.Name != t.Id && (f.Create || f.Update) && f.Kind != "Customer" || f.Kind == "Owner")
                .OrderBy(f => f.Display, StringComparer.CurrentCultureIgnoreCase)
                .Select(f => new PickItem(f.Name, f.Display, f.Name, f.KindText, source.Defaults.Any(d => d.Field == f.Name) ? "Has a fixed value" : f.Required ? "Required" : "")).ToList();
            var field = ui.Pick("Field that gets a fixed value", new[] { "Display name", "Logical name", "Type", "Notes" }, items, null);
            if (field == null) return;
            var f = t.Fields[field];
            var d = new FixedValue { Field = field };
            Action<string> finish = value =>
            {
                if (value == null) return;
                d.Value = value.Trim();
                if (!f.Lookup) f.Convert(d.Value);
                d.CreateOnly = ui.Confirm("Use \"" + (string.IsNullOrEmpty(d.Label) ? d.Value : d.Label) + "\" for " + f.Display + " only on new records?\n\nYes: only records this import creates.\nNo: records it updates get it too.");
                source.Defaults.RemoveAll(x => x.Field == field);
                source.Defaults.Add(d);
                Changed();
                ShowPage(Pages.Mapping);
                status.Text = f.Display + " will be set to " + (string.IsNullOrEmpty(d.Label) ? d.Value : d.Label) + (d.CreateOnly ? " on new records." : " on every record this file writes.");
            };
            if (!f.Lookup)
            {
                finish(f.Choices.Length > 0
                    ? ui.Pick("Value for " + f.Display, new[] { "Value" }, f.Choices.Select(x => new PickItem(x, x)).ToList(), null)
                    : ui.AskText("Fixed value", "Value for " + f.Display + " (" + f.KindText + ")." + (f.Kind == "DateTime" ? " Write dates as 2026-12-31." : ""), "", false));
                return;
            }
            // Pick the actual user, team or record, from every table the lookup can point to.
            PickRecord("Value for " + f.Display, f.Targets, null, (table, value, name) =>
            {
                d.Target = table;
                d.Match = db.Schema(table).Id;
                d.Label = name;
                finish(value);
            });
        }

        // ---------- records from Dataverse, for lookups ----------

        // Records of one table as picker rows: name, table, and the value of the match field. Cached for the session.
        List<Tuple<PickItem, string, string>> RecordItems(Dataverse store, string table, string match, Action<string> progress)
        {
            List<Tuple<PickItem, string, string>> known;
            var cacheKey = table + "|" + match;
            lock (recordCache) if (recordCache.TryGetValue(cacheKey, out known)) return known;
            var t = store.Schema(table);
            var m = match != null && t.Fields.ContainsKey(match) ? match : t.Id;
            var name = t.PrimaryName != null && t.Readable.Any(x => x.Name == t.PrimaryName) ? t.PrimaryName : t.Id;
            var fields = new[] { name, m }.Where(x => x != t.Id).Distinct().ToArray();
            var list = new List<Tuple<PickItem, string, string>>();
            string cookie = null;
            for (int number = 1; number <= 4; number++)
            {
                progress?.Invoke("Reading " + t.Display + " records…");
                var page = store.Page(table, fields, 5000, number, cookie);
                for (int i = 0; i < page.Rows.Count; i++)
                {
                    var id = page.Ids[i].ToString();
                    var shown = name == t.Id ? id : page.Rows[i][Array.IndexOf(fields, name)];
                    var value = m == t.Id ? id : page.Rows[i][Array.IndexOf(fields, m)];
                    list.Add(Tuple.Create(new PickItem(table + "|" + id, shown, t.Display, m == t.Id ? "" : value), value, shown));
                }
                if (!page.More) break;
                cookie = page.Cookie;
            }
            lock (recordCache) recordCache[cacheKey] = list;
            return list;
        }

        // Lets the user choose existing records from one or more tables. done gets the table, the match value and the name.
        void PickRecord(string title, IList<string> from, string match, Action<string, string, string> done)
        {
            var store = db;
            var all = new List<Tuple<PickItem, string, string>>();
            Work((ct, p) => { foreach (var table in from) { ct.ThrowIfCancellationRequested(); store.Schema(table); all.AddRange(RecordItems(store, table, match, p)); } }, () => Later(() =>
            {
                var chosen = PickFrom(title, all);
                if (chosen != null) done(chosen.Item1.Key.Split('|')[0], chosen.Item2, chosen.Item3);
            }));
        }

        Tuple<PickItem, string, string> PickFrom(string title, List<Tuple<PickItem, string, string>> all)
        {
            var items = all.OrderBy(x => x.Item1.Cells[0], StringComparer.CurrentCultureIgnoreCase).Select(x => x.Item1).ToList();
            var key = ui.Pick(title + (items.Count >= 20000 ? " (first 20,000 per table)" : ""), new[] { "Name", "Table", "Value" }, items, null);
            return key == null ? null : all.First(x => x.Item1.Key == key);
        }

        // ---------- editing values by hand ----------

        // Opens one row of a file for editing. The changes can also go to the other rows given.
        void EditRows(Source source, Row focus, List<Row> others)
        {
            var t = db?.Cached(source.Table);
            var fields = new List<EditField>();
            var headers = files[source].Headers;
            foreach (var header in headers)
            {
                var c = source.Columns.FirstOrDefault(x => x.Header == header && x.Field != "") ?? source.Columns.FirstOrDefault(x => x.Header == header);
                var f = t == null || c == null || c.Field == "" ? null : FieldOf(t, c);
                var field = new EditField { Key = header, Label = header + (f == null ? "" : "  →  " + f.Display), Value = focus.Values[header] };
                if (f != null)
                {
                    field.Hint = f.KindText + (c.Key ? ", key" : "") + (!string.IsNullOrEmpty(c.Map) ? ", translated on import" : "") + (!string.IsNullOrEmpty(c.DateFormat) ? ", date as " + c.DateFormat : "");
                    if (f.Choices.Length > 0 && string.IsNullOrEmpty(c.Map)) field.Choices = f.Choices;
                    if (f.Lookup && c.Target != "" && c.Match != "" && db != null)
                    {
                        var column = c;
                        field.Lookup = () =>
                        {
                            Cursor = Cursors.WaitCursor;
                            try
                            {
                                var related = db.Schema(column.Target);
                                var all = RecordItems(db, column.Target, column.Match, null);
                                var chosen = PickFrom("Choose " + related.Display, all);
                                return chosen?.Item2;
                            }
                            finally { Cursor = Cursors.Default; }
                        };
                        field.Hint += ", choose from Dataverse";
                    }
                }
                fields.Add(field);
            }
            fields = fields.OrderBy(x => x.Hint == null ? 1 : 0).ToList();
            var result = ui.EditRow("Edit " + Path.GetFileName(source.Path) + ", row " + focus.Number, fields, others.Count);
            if (result == null || result.Changes.Count == 0) return;
            var rows = new[] { focus }.Concat(result.ApplyToAll ? others : new List<Row>()).ToList();
            foreach (var change in result.Changes) source.Edit(rows, change.Key, change.Value);
            dirty = true;
            if (plan != null) planStale = true;
            records = null;
            ShowPage(section);
            status.Text = "Changed " + result.Changes.Count + (result.Changes.Count == 1 ? " value" : " values") + " in " + rows.Count + (rows.Count == 1 ? " row" : " rows") +
                ". Edits are kept in the project. " + (plan != null ? "Check again to see the effect." : "");
        }

        // ---------- undo and resume ----------

        void RememberRun(Plan fresh, Dataverse store)
        {
            lastRun = fresh.Changes.Where(c => c.State == "Written" && c.Extra == null).Select(c => new UndoStep
            {
                Table = c.Item.Source.Table, Id = c.Item.Id, Created = c.Create, Label = c.Item.Label, Record = RecordName(store, c.Item),
                Before = c.Create ? new Dictionary<string, object>() : c.Values.Keys.Where(k => c.Item.Before.ContainsKey(k)).ToDictionary(k => k, k => c.Item.Before[k])
            }).ToList();
            lastRunStopped = fresh.Changes.Any(c => c.State != "Written");
        }

        void Undo()
        {
            if (lastRun == null || lastRun.Count == 0) return;
            var created = lastRun.Where(u => u.Created).ToList();
            var restored = lastRun.Where(u => !u.Created && u.Before.Count > 0).ToList();
            if (!ui.Confirm("Undo the last run in " + Org + "?\n\n" +
                restored.Count + " updates get their old values back, then " + created.Count + " records the run created are deleted.\n\n" +
                "Deleting a record also deletes or unlinks records that depend on it, as set up in Dataverse. Notes and files that were attached stay. Changes made by others since the run are overwritten.")) return;
            var store = db;
            var entries = new List<HistoryEntry>();
            Work((ct, p) =>
            {
                var time = DateTime.Now;
                // Put old values back first, so no existing record still points at something about to be deleted.
                foreach (var u in restored.AsEnumerable().Reverse())
                {
                    ct.ThrowIfCancellationRequested();
                    p("Restoring " + u.Label + "…");
                    var error = store.Restore(u.Table, u.Id, u.Before);
                    entries.Add(new HistoryEntry { Time = time, File = u.Label, Table = u.Table, Action = "Undone: restored", Record = u.Record, Id = u.Id.ToString(), Ok = error == null, Result = error == null ? "Done" : "Failed", Details = error ?? string.Join(", ", u.Before.Keys) + " put back" });
                }
                foreach (var u in created.AsEnumerable().Reverse())
                {
                    ct.ThrowIfCancellationRequested();
                    p("Deleting " + u.Record + "…");
                    var error = store.Delete(u.Table, u.Id);
                    entries.Add(new HistoryEntry { Time = time, File = u.Label, Table = u.Table, Action = "Undone: deleted", Record = u.Record, Id = u.Id.ToString(), Ok = error == null, Result = error == null ? "Done" : "Failed", Details = error ?? "Record created by the last run was deleted" });
                }
            }, () =>
            {
                lock (history) history.AddRange(entries);
                lastRun = null; plan = null;
                historyFilter = "All";
                ShowPage(Pages.History);
                status.Text = "Undo finished: " + entries.Count(e => e.Ok) + " of " + entries.Count + " steps done.";
            });
        }

        void Resume()
        {
            if (project.Sources.Any(s => !s.Keys().Any()) && !ui.Confirm("Some files have no key column, so rows that were already created would be created again. Continue anyway?")) return;
            status.Text = "Checking what is left to write…";
            ValidateAll();
        }

        // ---------- recent projects and scheduling ----------

        static string Recent => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Dataverse Migration Studio", "recent.txt");

        static List<string> RecentProjects()
        {
            try { return File.Exists(Recent) ? File.ReadAllLines(Recent).Where(File.Exists).Take(6).ToList() : new List<string>(); }
            catch (IOException) { return new List<string>(); }
            catch (UnauthorizedAccessException) { return new List<string>(); }
        }

        static void Remember(string file)
        {
            try
            {
                var list = new[] { file }.Concat(RecentProjects().Where(x => !string.Equals(x, file, StringComparison.OrdinalIgnoreCase))).Take(6).ToArray();
                Directory.CreateDirectory(Path.GetDirectoryName(Recent));
                File.WriteAllLines(Recent, list);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        void Schedule()
        {
            if (path == null) { ui.Info("Save the project first. The scheduled run reads the saved project and the files it points to."); Save(); if (path == null) return; }
            else if (dirty) Save();
            var script = ui.SaveFile("Command script|*.cmd", Path.GetFileNameWithoutExtension(path).Replace(".dms", "") + " - scheduled run.cmd", "Save the run script");
            if (script == null) return;
            var reports = Path.Combine(Path.GetDirectoryName(path), "Reports");
            File.WriteAllText(script,
                "@echo off\r\n" +
                "rem Runs \"" + Path.GetFileName(path) + "\" without XrmToolBox.\r\n" +
                "rem Set DMS_RUNNER to the folder of DmsRunner.exe (see README, \"Scheduled runs\"), and DMS_CONNECTION\r\n" +
                "rem to a Dataverse connection string for a user or application user. Keep secrets out of this file.\r\n" +
                "if \"%DMS_RUNNER%\"==\"\" set DMS_RUNNER=%~dp0\r\n" +
                "\"%DMS_RUNNER%\\DmsRunner.exe\" run \"" + path + "\" --report \"" + reports + "\" --parallel " + runParallel + "\r\n" +
                "exit /b %ERRORLEVEL%\r\n");
            status.Text = "Saved " + script;
            ui.Info("Saved " + Path.GetFileName(script) + ".\n\nTo run it every week:\n1. Build Runner\\Runner.csproj once (see README) and set DMS_RUNNER and DMS_CONNECTION.\n2. Open Task Scheduler, choose Create Basic Task, pick a schedule and Start a program, and select this script.\n\nEach run reloads the files, checks them, writes only what changed, and saves a report in the Reports folder. It stops without writing if Check finds a problem.");
        }

        // ---------- copy between environments ----------

        List<string> copyTables = new List<string>();
        int copyLimit = 50000;
        string lastPackage;

        void CopyPage()
        {
            var title = PageTitle(Pages.Copy, "Copy records from this environment to another one, keeping their IDs, so lookups between them keep working.");
            if (db == null)
            {
                Place(EmptyState(Service == null ? "Not connected" : "Tables not loaded", "Connect to the environment you copy from.", Btn(Service == null ? "Connect" : "Load tables", Connect, true)), title);
                return;
            }
            var bar = Toolbar();
            var choose = Btn(copyTables.Count == 0 ? "Choose tables…" : "Tables (" + copyTables.Count + ")…", ChooseCopyTables, copyTables.Count == 0);
            var limit = new NumericUpDown { Minimum = 1, Maximum = 1000000, Value = copyLimit, Width = 100, ThousandsSeparator = true, Margin = new Padding(0, 5, 8, 0) };
            limit.ValueChanged += (s, e) => copyLimit = (int)limit.Value;
            var make = Btn("Create copy package…", CreatePackage, copyTables.Count > 0);
            make.Enabled = copyTables.Count > 0;
            bar.Controls.AddRange(new Control[] { choose, Lbl("Records per table, up to", Muted), limit, make });

            var steps = new Label
            {
                Dock = DockStyle.Top, Height = 104, ForeColor = Ink, Padding = new Padding(0, 6, 0, 0),
                Text = "1.  Connect to the environment you copy from, choose the tables, and create the package. It is a folder with one workbook per table and a project file.\n" +
                       "2.  In XrmToolBox, change the connection to the environment you copy to.\n" +
                       "3.  Open the package here, run Check, and read what will be created or updated. Then Run.\n" +
                       "Records keep their IDs. Lookups between the copied tables are set after all records exist. Lookups to tables you did not copy, such as owner or currency, are left out because their IDs usually differ between environments."
            };
            var list = Grid("Table", "Logical name", "Columns copied", "Lookups between copied tables");
            foreach (var name in copyTables)
            {
                var t = db.Cached(name);
                if (t == null) continue;
                var fields = CopyFields(t);
                list.Rows.Add(t.Display, t.Name, fields.Count, string.Join(", ", fields.Where(f => f.Lookup).Select(f => f.Display)));
            }
            Control banner = null;
            if (lastPackage != null && File.Exists(lastPackage))
            {
                var b = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 42, WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.FromArgb(232, 245, 236), Padding = new Padding(10, 5, 6, 4) };
                b.Controls.Add(Lbl("Package saved: " + lastPackage, Good));
                var openFolder = Btn("Open folder", () => ui.Open(Path.GetDirectoryName(lastPackage)));
                var openPackage = Btn("Open package", () => Open(lastPackage), true);
                Tip(openPackage, "Open the package as a project. Change the XrmToolBox connection to the target environment first.");
                foreach (var x in new[] { openFolder, openPackage }) { x.MinimumSize = new Size(0, 26); x.Margin = new Padding(6, 1, 0, 0); }
                b.Controls.AddRange(new Control[] { openFolder, openPackage });
                banner = b;
            }
            Place(copyTables.Count == 0 ? EmptyState("Choose the tables to copy", "Pick one or more tables, including custom ones. Choose parent tables too, such as accounts for contacts, so their lookups come along.", Btn("Choose tables…", ChooseCopyTables, true)) : (Control)Frame(list), title, bar, banner, steps);
        }

        List<Field> CopyFields(Table t) =>
            t.Fields.Values.Where(f => f.Name != t.Id && f.Create && (!f.Lookup || f.Targets.Length == 1 && copyTables.Contains(f.Targets[0]))).OrderBy(f => f.Display).ToList();

        void ChooseCopyTables()
        {
            if (tables == null) { Connect(); return; }
            var picked = ui.ChooseColumns("Tables to copy", tables.Select(x => new PickItem(x.Name, x.Display, x.Name)).ToList(), copyTables, new string[0]);
            if (picked == null) return;
            var store = db;
            Work((ct, p) => { foreach (var x in picked) { ct.ThrowIfCancellationRequested(); p("Reading fields for " + x + "…"); store.Schema(x); } }, () =>
            {
                copyTables = picked;
                ShowPage(Pages.Copy);
            });
        }

        void CreatePackage()
        {
            var folder = ui.PickFolder("Folder for the copy package (an empty folder is best)");
            if (folder == null) return;
            var store = db;
            var names = copyTables.ToList();
            int max = copyLimit;
            var package = new Project();
            int total = 0;
            var source = Org;
            Work((ct, p) =>
            {
                foreach (var name in names)
                {
                    ct.ThrowIfCancellationRequested();
                    var t = store.Schema(name);
                    var fields = CopyFields(t);
                    var columns = new[] { t.Id }.Concat(fields.Select(f => f.Name)).ToArray();
                    p("Reading " + t.Display + " records…");
                    var rows = store.Records(name, columns, max, ct, p);
                    total += rows.Count;
                    var file = Path.Combine(folder, CleanName(t.Display) + ".xlsx");
                    Output.Write(file, name, columns, rows);
                    var s = new Source { Path = file, Sheet = Output.SheetName(name), Table = name, Mode = "Upsert", KeepIds = true };
                    s.Columns.Add(new Column { Header = t.Id, Field = t.Id, Key = true, Transform = "Keep" });
                    foreach (var f in fields)
                    {
                        var c = new Column { Header = f.Name, Field = f.Name, Transform = "Keep" };
                        if (f.Lookup) { c.Target = f.Targets[0]; c.Match = store.Schema(f.Targets[0]).Id; c.Later = !f.Required && f.Update; }
                        s.Columns.Add(c);
                    }
                    package.Sources.Add(s);
                }
                p("Saving the project…");
                package.Save(Path.Combine(folder, "Copy package.dms.xml"));
                File.WriteAllText(Path.Combine(folder, "Read me.txt"),
                    "Copy package from " + source + ", made " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + ".\r\n" +
                    "Tables: " + string.Join(", ", names) + ". Records: " + total + ".\r\n\r\n" +
                    "Connect XrmToolBox to the target environment, open \"Copy package.dms.xml\" in Dataverse Migration Studio, run Check, then Run.\r\n");
            }, () =>
            {
                lastPackage = Path.Combine(folder, "Copy package.dms.xml");
                Remember(lastPackage);
                ShowPage(Pages.Copy);
                status.Text = "Saved " + total.ToString("N0") + " records from " + names.Count + " tables. Change the connection to the target environment, then Open package.";
            });
        }
    }
}
