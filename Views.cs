using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace MigrationStudio
{
    public partial class Workspace
    {
        static readonly string[] Modes = { "Upsert", "Create", "Update", "Lookup only" };
        static readonly string[] ModeNames = { "Create or update", "Create new only", "Update existing only", "Match only, no writes" };
        static readonly string[] Transforms = { "Trim", "Keep", "Upper", "Lower" };
        static readonly string[] TransformNames = { "Trim spaces", "Keep exactly as is", "UPPER CASE", "lower case" };
        static readonly string[] Missing = { "Use source", "Existing only" };
        static readonly string[] MissingNames = { "Create it from another file in this project", "Block the row" };

        Column focusColumn;

        static ComboBox Choice(string[] names, int selected, int width)
        {
            var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = width, MaxDropDownItems = 16, Margin = new Padding(0, 4, 12, 0) };
            box.Items.AddRange(names);
            box.SelectedIndex = Math.Max(0, selected);
            return box;
        }

        static string Norm(string x) => new string((x ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

        // ---------- Field mapping ----------

        void MappingPage()
        {
            const string subtitle = "Connect each column in your file to a Dataverse field. Columns you leave unmapped are not imported.";
            var blocked = Blocked(Pages.Mapping, subtitle);
            if (blocked != null) { page.Controls.Add(blocked); return; }
            if (active == null || !project.Sources.Contains(active)) active = project.Sources[0];
            var source = active;
            var t = db.Schema(source.Table);
            var data = files[source];

            var bar = Toolbar();
            var picker = Choice(project.Sources.Select((s, i) => (i + 1) + ". " + FileLabel(s)).ToArray(), project.Sources.IndexOf(source), 230);
            picker.SelectedIndexChanged += (s, e) => { active = project.Sources[picker.SelectedIndex]; focusColumn = null; Later(() => ShowPage(Pages.Mapping)); };
            var table = Btn(TableLabel(source.Table), () => ChooseTable(source));
            Tip(table, "Change the destination table. This clears the mapping for this file.");
            var mode = Choice(ModeNames, Array.IndexOf(Modes, source.Mode), 170);
            Tip(mode, "Create or update: find by key, update if found, create if not.\nCreate new only: block rows that already exist.\nUpdate existing only: block rows that are not found.\nMatch only: use this file only to resolve lookups for other files.");
            mode.SelectedIndexChanged += (s, e) => { source.Mode = Modes[mode.SelectedIndex]; Changed(); };
            var auto = Btn("Auto map", () =>
            {
                int count = AutoMap(source);
                Changed();
                ShowPage(Pages.Mapping);
                status.Text = count == 0 ? "No more columns match a field name exactly." : count + " more columns mapped by name. Check them before you run.";
            });
            auto.Enabled = source.Columns.Any(c => c.Field == "");
            Tip(auto, "Map unmapped columns whose header equals a field's display or logical name.");
            var search = SearchBox("Find a column or field", 200);
            bar.Controls.AddRange(new Control[] { Lbl("File", Muted), picker, Lbl("To", Muted), table, Lbl("Action", Muted), mode, auto, search });

            var summary = new Label { Dock = DockStyle.Top, Height = 26, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true };
            Action updateSummary = () =>
            {
                int mapped = data.Headers.Count(h => source.Columns.Any(c => c.Header == h && c.Field != ""));
                var keys = source.Columns.Where(c => c.Key && c.Field != "").ToList();
                summary.ForeColor = keys.Count == 0 ? Caution : Muted;
                summary.Text = mapped + " of " + data.Headers.Length + " columns mapped  ·  " + data.Rows.Count.ToString("N0") + " rows  ·  " +
                    (keys.Count == 0 ? "Duplicates are not checked yet. Tick \"Match existing records by this column\" on a unique column, or Check will pick one."
                        : "Duplicates are found by " + string.Join(" + ", keys.Select(k => k.Header)) + ": a match updates that record, no match creates a new one.");
            };
            updateSummary();

            var grid = Grid("Column in file", "Sample value", "Dataverse field", "Type", "Key");
            grid.Columns[4].FillWeight = 35; grid.Columns[3].FillWeight = 70;
            Action<int> refresh = i =>
            {
                var c = source.Columns[i];
                var f = FieldOf(t, c);
                var r = grid.Rows[i];
                r.Cells[2].Value = f == null ? "Not imported" : f.Name == t.Id ? "Record ID" : f.Display;
                r.Cells[2].Style.ForeColor = f == null ? Muted : Ink;
                r.Cells[2].ToolTipText = f?.Name ?? "";
                r.Cells[3].Value = f == null ? "" : f.KindText + (f.Lookup && c.Match == "" ? "  (set match)" : "");
                r.Cells[3].Style.ForeColor = f != null && f.Lookup && c.Match == "" ? Caution : Ink;
                r.Cells[4].Value = c.Key ? "Key" : "";
            };
            foreach (var c in source.Columns)
            {
                var sample = data.Rows.Select(r => Cell(r, c)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
                bool copy = source.Columns.IndexOf(c) != source.Columns.FindIndex(x => x.Header == c.Header);
                int i = grid.Rows.Add(copy ? "    + " + c.Header : c.Header, sample);
                if (copy) grid[0, i].Style.ForeColor = Muted;
                refresh(i);
            }
            OnSearch(search, text =>
            {
                grid.CurrentCell = null;
                for (int i = 0; i < source.Columns.Count; i++)
                {
                    var c = source.Columns[i];
                    Field f; t.Fields.TryGetValue(c.Field ?? "", out f);
                    grid.Rows[i].Visible = text == "" || Matches(c.Header + " " + c.Field + " " + f?.Label, text);
                }
            });

            var side = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(16, 6, 8, 8), BackColor = Color.White };
            var sideBox = new Panel { Dock = DockStyle.Fill, BackColor = Color.White };
            sideBox.Paint += (s, e) => e.Graphics.DrawLine(LinePen, 0, 0, 0, sideBox.Height);
            sideBox.Controls.Add(side);

            Action<int> inspect = null;
            Action<int> touched = i => { Changed(); refresh(i); updateSummary(); };
            inspect = i =>
            {
                if (i < 0 || i >= source.Columns.Count || side.IsDisposed) return;
                side.SuspendLayout();
                while (side.Controls.Count > 0) side.Controls[0].Dispose();
                Inspector(side, source, t, data, source.Columns[i], () => touched(i), () => Later(() => { touched(i); inspect(i); }));
                side.ResumeLayout(true);
            };
            grid.SelectionChanged += (s, e) => { if (grid.CurrentRow != null) inspect(grid.CurrentRow.Index); };

            var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 350));
            var gridBox = Frame(grid);
            split.Controls.Add(gridBox, 0, 0);
            split.Controls.Add(sideBox, 1, 0);
            var tools = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 38, WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(0, 0, 0, 4) };
            var combine = Btn("Add combined column…", () => AddCombined(source));
            Tip(combine, "Build a value from other columns, such as first and last name, or take part of a column.");
            tools.Controls.Add(combine);
            if (t.Keys.Count > 0)
            {
                var alt = Btn("Use alternate key…", () => UseAlternateKey(source, t));
                Tip(alt, "Match existing records by a key defined in Dataverse: " + string.Join(", ", t.Keys.Select(k => k.Label)) + ".");
                tools.Controls.Add(alt);
            }
            var defaults = Btn("Add fixed value…", () => AddFixedValue(source, t));
            Tip(defaults, "Write the same value into a field for every row, such as an owner team or a status, without a column in the file.");
            tools.Controls.Add(defaults);
            if (source.Columns.Any(x => x.Field == t.Id))
            {
                var keep = new CheckBox { Text = "Keep record IDs from the file", Checked = source.KeepIds, AutoSize = true, Margin = new Padding(8, 7, 0, 0) };
                keep.CheckedChanged += (s, e) => { source.KeepIds = keep.Checked; Changed(); };
                Tip(keep, "Create missing records with the ID in the file instead of a new one. Use it to copy data between environments so lookups keep working.");
                tools.Controls.Add(keep);
            }
            Place(split, PageTitle(Pages.Mapping, subtitle), bar, tools, summary);
            var fixedPanel = FixedValuesPanel(source, t);
            if (fixedPanel != null) { page.Controls.Add(fixedPanel); fixedPanel.SendToBack(); }

            int start = focusColumn != null && source.Columns.Contains(focusColumn) ? source.Columns.IndexOf(focusColumn) : 0;
            focusColumn = null;
            if (source.Columns.Count > 0)
            {
                grid.CurrentCell = grid[0, start];
                inspect(start);
            }
        }

        void Inspector(FlowLayoutPanel side, Source source, Table t, SheetData data, Column c, Action changed, Action rebuild)
        {
            const int W = 300;
            var f = FieldOf(t, c);
            Func<string, Label> heading = s => { var l = Lbl(s, Muted, 7.5f, true); l.Margin = new Padding(0, 16, 0, 4); return l; };
            Func<string, Label> help = s => new Label { Text = s, ForeColor = Muted, MaximumSize = new Size(W, 0), AutoSize = true, Margin = new Padding(0, 2, 0, 4) };

            var name = Lbl(c.Header, Ink, 11f, true); name.Margin = new Padding(0, 4, 0, 2); name.MaximumSize = new Size(W, 0);
            var values = data.Rows.Select(r => Cell(r, c)).ToList();
            int empty = values.Count(string.IsNullOrWhiteSpace);
            var samples = values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().Take(3).ToList();
            side.Controls.Add(name);
            side.Controls.Add(help((samples.Count == 0 ? "All values are empty" : "e.g. " + string.Join(",  ", samples.Select(v => v.Length > 30 ? v.Substring(0, 30) + "…" : v))) +
                (empty > 0 && samples.Count > 0 ? "\n" + empty + " of " + values.Count + " rows are empty. Empty cells never clear existing values." : "")));

            side.Controls.Add(heading("DATAVERSE FIELD"));
            var choose = Btn(f == null ? "Choose a field…" : (f.Name == t.Id ? "Record ID" : f.Display) + "  (" + f.Name + ")", () => PickField(source, t, c, rebuild), f == null);
            choose.AutoSize = false; choose.Width = W; choose.Height = 32; choose.TextAlign = ContentAlignment.MiddleLeft; choose.AutoEllipsis = true;
            Tip(choose, "Search the fields of " + t.Name + " by name or type.");
            side.Controls.Add(choose);
            if (c.Formula != "")
            {
                side.Controls.Add(help("Built from other columns:  " + c.Formula));
                var editFormula = Btn("Edit formula…", () => EditFormula(source, c, rebuild));
                var dropFormula = Btn("Remove combined column", () => { source.Columns.Remove(c); Changed(); ShowPage(Pages.Mapping); });
                var row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, MaximumSize = new Size(W + 6, 0), Margin = new Padding(0) };
                editFormula.Margin = dropFormula.Margin = new Padding(0, 0, 6, 6);
                row.Controls.AddRange(new Control[] { editFormula, dropFormula });
                side.Controls.Add(row);
            }
            if (f == null) { side.Controls.Add(help("This column is not imported.")); return; }
            bool isCopy = source.Columns.IndexOf(c) != source.Columns.FindIndex(x => x.Header == c.Header);
            if (Planner.IsSpecial(f.Name))
            {
                side.Controls.Add(help(f.Name.StartsWith("@nn:")
                    ? "Each cell lists related records separated by a semicolon, for example \"P-100; P-200\". They are linked after all records exist. Links that already exist are left alone."
                    : "Each cell holds a file path, full or relative to the folder of the Excel file. The file is added after the record exists. A note with the same file name is not added twice."));
                var drop = Btn(isCopy ? "Remove this extra field" : "Don't import this column", () =>
                {
                    if (isCopy) { source.Columns.Remove(c); Changed(); ShowPage(Pages.Mapping); return; }
                    c.Field = c.Target = c.Match = ""; c.Key = c.Later = false; rebuild();
                });
                side.Controls.Add(drop);
                if (!f.Name.StartsWith("@nn:")) return;
                c.Target = f.Targets[0];
                side.Controls.Add(heading("RELATED RECORDS"));
                side.Controls.Add(help("Each value is looked up in " + TableLabel(c.Target) + " by"));
                var relatedNn = db.Cached(c.Target);
                var nnField = relatedNn != null && relatedNn.Fields.ContainsKey(c.Match) ? relatedNn.Fields[c.Match] : null;
                var nnMatch = Btn(c.Match == "" ? "Choose a field…" : nnField != null ? nnField.Display + "  (" + c.Match + ")" : c.Match, () => PickMatch(c, rebuild), c.Match == "");
                nnMatch.AutoSize = false; nnMatch.Width = W; nnMatch.Height = 32; nnMatch.TextAlign = ContentAlignment.MiddleLeft; nnMatch.AutoEllipsis = true;
                side.Controls.Add(nnMatch);
                side.Controls.Add(help("If a related record does not exist yet"));
                var nnMissing = Choice(MissingNames, Array.IndexOf(Missing, c.Missing), W);
                nnMissing.SelectedIndexChanged += (s, e) => { c.Missing = Missing[nnMissing.SelectedIndex]; changed(); };
                side.Controls.Add(nnMissing);
                return;
            }
            side.Controls.Add(help(f.KindText + (f.Required ? "  ·  Required when creating" : "") + (!f.Update ? "  ·  Set on create only" : "") +
                (f.Choices.Length > 0 ? "\nValues: " + string.Join(", ", f.Choices.Take(12)) + (f.Choices.Length > 12 ? ", …" : "") : "")));
            var clear = Btn(isCopy ? "Remove this extra field" : "Don't import this column", () =>
            {
                if (isCopy) { source.Columns.Remove(c); Changed(); ShowPage(Pages.Mapping); return; }
                c.Field = c.Target = c.Match = ""; c.Key = c.Later = false; rebuild();
            });
            var also = Btn("Also send to another field…", () => AlsoMap(source, t, c));
            Tip(also, "Write the same value from \"" + c.Header + "\" into a second Dataverse field, for example Account Name and a registered name.");
            var pair = new FlowLayoutPanel { AutoSize = true, WrapContents = true, MaximumSize = new Size(W + 6, 0), Margin = new Padding(0) };
            also.Margin = clear.Margin = new Padding(0, 0, 6, 6);
            pair.Controls.AddRange(new Control[] { also, clear });
            side.Controls.Add(pair);
            var siblings = source.Columns.Where(x => x != c && x.Header == c.Header && x.Field != "" && t.Fields.ContainsKey(x.Field)).Select(x => t.Fields[x.Field].Display).ToList();
            if (siblings.Count > 0) side.Controls.Add(help("This column also goes to " + string.Join(", ", siblings) + "."));

            side.Controls.Add(heading("VALUES"));
            var transform = Choice(TransformNames, Array.IndexOf(Transforms, c.Transform), W);
            transform.SelectedIndexChanged += (s, e) => { c.Transform = Transforms[transform.SelectedIndex]; changed(); };
            side.Controls.Add(transform);
            if (f.Kind == "DateTime")
            {
                side.Controls.Add(help("Dates in the file are written as"));
                var format = Choice(DateFormatNames, Math.Max(0, Array.IndexOf(DateFormats, c.DateFormat ?? "")), W);
                format.SelectedIndexChanged += (s, e) => { c.DateFormat = DateFormats[format.SelectedIndex]; changed(); };
                side.Controls.Add(format);
            }
            int translations = (c.Map ?? "").Split('\n').Count(x => x.Contains("="));
            var translate = Btn(translations == 0 ? "Translate values…" : "Edit translations (" + translations + ")…", () => EditMap(c, f, data, rebuild));
            translate.Margin = new Padding(0, 8, 0, 0);
            Tip(translate, "Turn codes into the values Dataverse expects, for example Y = Yes or KHI = Karachi.");
            side.Controls.Add(translate);

            if (f.CanMatch)
            {
                var key = new CheckBox { Text = "Match existing records by this column", Checked = c.Key, AutoSize = true, Margin = new Padding(0, 10, 0, 0) };
                key.CheckedChanged += (s, e) => { c.Key = key.Checked; changed(); };
                side.Controls.Add(key);
                side.Controls.Add(help("A row whose value is already in Dataverse updates that record instead of creating a duplicate. No match, or an empty cell, creates a new record. Use something unique, such as an account number or email."));
            }

            if (!f.Lookup) return;
            side.Controls.Add(heading("LOOKUP"));
            if (string.IsNullOrEmpty(c.Target) || !f.Targets.Contains(c.Target)) { c.Target = f.Targets[0]; c.Match = ""; }
            if (f.Targets.Length > 1)
            {
                side.Controls.Add(help("Related table"));
                var target = Choice(f.Targets, Array.IndexOf(f.Targets, c.Target), W);
                target.SelectedIndexChanged += (s, e) => { c.Target = f.Targets[target.SelectedIndex]; c.Match = ""; rebuild(); };
                side.Controls.Add(target);
            }
            else side.Controls.Add(help("Points to " + TableLabel(c.Target)));
            side.Controls.Add(help("Find the related record by"));
            var related = db.Cached(c.Target);
            var matchField = related != null && related.Fields.ContainsKey(c.Match) ? related.Fields[c.Match] : null;
            var match = Btn(c.Match == "" ? "Choose a field…" : matchField != null ? matchField.Display + "  (" + c.Match + ")" : c.Match, () => PickMatch(c, rebuild), c.Match == "");
            match.AutoSize = false; match.Width = W; match.Height = 32; match.TextAlign = ContentAlignment.MiddleLeft; match.AutoEllipsis = true;
            side.Controls.Add(match);
            side.Controls.Add(help("Your cell value is compared with this field, for example an email or account number."));

            side.Controls.Add(help("If the related record does not exist yet"));
            var missing = Choice(MissingNames, Array.IndexOf(Missing, c.Missing), W);
            missing.SelectedIndexChanged += (s, e) => { c.Missing = Missing[missing.SelectedIndex]; changed(); };
            side.Controls.Add(missing);

            var later = new CheckBox { Text = "Set this link after all records exist", Checked = c.Later, AutoSize = true, Margin = new Padding(0, 10, 0, 0) };
            later.CheckedChanged += (s, e) => { c.Later = later.Checked; changed(); };
            side.Controls.Add(later);
            side.Controls.Add(help("Use this when two files point at each other, such as an account's primary contact and the contact's parent account."));
        }

        void PickField(Source source, Table t, Column c, Action done)
        {
            var owners = source.Columns.Where(x => x != c && x.Field != "").ToDictionary(x => x.Field, x => x.Header);
            var items = new List<PickItem> { new PickItem("", "(Don't import this column)", "", "", "") };
            items.AddRange(SpecialItems(t));
            items.AddRange(t.Fields.Values.OrderBy(f => f.Name == t.Id ? "" : f.Display, StringComparer.CurrentCultureIgnoreCase).Select(f => new PickItem(f.Name, f.Name == t.Id ? "Record ID" : f.Display, f.Name, f.KindText,
                owners.ContainsKey(f.Name) ? "Used by " + owners[f.Name] : f.Required ? "Required" : f.Name == t.Id ? "Record ID" : "")));
            var guess = c.Field != "" ? c.Field : t.Fields.Values.FirstOrDefault(f => Norm(f.Name) == Norm(c.Header) || Norm(f.Label) == Norm(c.Header))?.Name;
            var pick = ui.Pick("Field for column \"" + c.Header + "\"", new[] { "Display name", "Logical name", "Type", "Notes" }, items, guess ?? "");
            if (pick == null || pick == c.Field) return;
            if (pick != "" && owners.ContainsKey(pick))
            {
                if (!ui.Confirm(FieldOf(t, new Column { Field = pick }).Display + " is already mapped from \"" + owners[pick] + "\". Move it to \"" + c.Header + "\"?")) return;
                var other = source.Columns.First(x => x != c && x.Field == pick);
                other.Field = other.Target = other.Match = ""; other.Key = other.Later = false;
            }
            c.Field = pick; c.Target = c.Match = ""; c.Key = pick != "" && pick == t.Id; c.Later = false;
            if (c.Key) foreach (var other in source.Columns.Where(x => x != c)) other.Key = false;
            var picked = pick == "" ? null : FieldOf(t, c);
            if (picked != null && picked.Targets.Length > 0)
            {
                c.Target = picked.Targets[0];
                var related = db.Cached(c.Target);
                if (related != null && Norm(c.Header).EndsWith("id")) c.Match = related.Id;
            }
            done();
        }

        void AlsoMap(Source source, Table t, Column c)
        {
            var used = new HashSet<string>(source.Columns.Where(x => x.Field != "").Select(x => x.Field));
            var items = t.Fields.Values.Where(f => !used.Contains(f.Name) && f.Name != t.Id).OrderBy(f => f.Display, StringComparer.CurrentCultureIgnoreCase)
                .Select(f => new PickItem(f.Name, f.Display, f.Name, f.KindText, f.Required ? "Required" : "")).ToList();
            var pick = ui.Pick("Also send \"" + c.Header + "\" to", new[] { "Display name", "Logical name", "Type", "Notes" }, items, null);
            if (pick == null) return;
            var copy = new Column { Header = c.Header, Field = pick, Transform = c.Transform };
            var f = t.Fields[pick];
            if (f.Targets.Length > 0) { copy.Target = f.Targets[0]; copy.Match = c.Target == copy.Target ? c.Match : ""; }
            int at = source.Columns.FindLastIndex(x => x.Header == c.Header) + 1;
            source.Columns.Insert(at, copy);
            focusColumn = copy;
            Changed();
            ShowPage(Pages.Mapping);
            status.Text = "\"" + c.Header + "\" now also goes to " + f.Display + ".";
        }

        // The order the run will follow, worked out from the mapping alone, so it can be shown before Check succeeds.
        List<string> WriteOrder()
        {
            var lines = new List<string>();
            var writers = project.Sources.Where(s => s.Table != "" && s.Mode != "Lookup only").ToList();
            Func<Source, string, string> name = (s, field) => { var t = db?.Cached(s.Table); Field f; return t != null && t.Fields.TryGetValue(field, out f) ? f.Display : field; };
            Func<Source, IEnumerable<Column>> lookups = s => s.Columns.Where(c => c.Field != "" && c.Target != "" && !Planner.IsSpecial(c.Field));
            Func<Source, IEnumerable<Source>> needs = s => lookups(s).Where(c => !c.Later && c.Missing != "Existing only")
                .SelectMany(c => writers.Where(o => o != s && o.Table == c.Target)).Distinct();
            var placed = new List<Source>();
            while (placed.Count < writers.Count)
            {
                var next = writers.Where(s => !placed.Contains(s) && needs(s).All(placed.Contains)).ToList();
                if (next.Count == 0)
                {
                    var loop = writers.Where(s => !placed.Contains(s)).ToList();
                    lines.Add("Loop: " + string.Join(" and ", loop.Select(s => Path.GetFileName(s.Path))) + " need each other first. On one lookup tick \"Set this link after all records exist\" (or use Fix the loop on Check).");
                    break;
                }
                foreach (var s in next)
                {
                    var now = lookups(s).Where(c => !c.Later).Select(c => name(s, c.Field)).ToList();
                    lines.Add((lines.Count + 1) + ".  " + Path.GetFileName(s.Path) + "  →  " + TableLabel(s.Table) + ": " + (s.Mode == "Create" ? "create" : s.Mode == "Update" ? "update" : "create or update") +
                        (now.Count > 0 ? ", with " + string.Join(", ", now) : ""));
                    placed.Add(s);
                }
            }
            foreach (var s in writers.Where(s => lookups(s).Any(c => c.Later)))
                lines.Add((lines.Count + 1) + ".  " + Path.GetFileName(s.Path) + "  →  set " + string.Join(", ", lookups(s).Where(c => c.Later).Select(c => name(s, c.Field))) + " on " + TableLabel(s.Table) + ", after all records exist");
            var extraFiles = writers.Where(s => s.Columns.Any(c => Planner.IsSpecial(c.Field))).Select(s => Path.GetFileName(s.Path)).ToList();
            if (extraFiles.Count > 0) lines.Add((lines.Count + 1) + ".  Attach files and add N:N links from " + string.Join(", ", extraFiles) + ", last");
            return lines;
        }

        Control OrderPanel()
        {
            var lines = WriteOrder();
            if (lines.Count == 0) return null;
            var box = new Panel { Dock = DockStyle.Bottom, Height = lines.Count * 19 + 34, BackColor = Surface, Padding = new Padding(10, 6, 10, 6), Margin = new Padding(0, 8, 0, 0) };
            var text = new Label { Dock = DockStyle.Fill, Text = string.Join("\n", lines), ForeColor = Ink };
            box.Controls.Add(text);
            box.Controls.Add(new Label { Dock = DockStyle.Top, Height = 20, Text = "Order of writes", Font = new Font("Segoe UI", 8.5f, FontStyle.Bold), ForeColor = Muted });
            return box;
        }

        void PickMatch(Column c, Action done)
        {
            var target = c.Target;
            var store = db;
            Action pick = () =>
            {
                var related = store.Schema(target);
                var items = related.Fields.Values.Where(f => f.CanMatch).OrderBy(f => f.Name == related.Id ? 0 : 1).ThenBy(f => f.Display, StringComparer.CurrentCultureIgnoreCase)
                    .Select(f => new PickItem(f.Name, f.Name == related.Id ? "Record ID" : f.Display, f.Name, f.KindText)).ToList();
                var value = ui.Pick("Find " + related.Display + " by", new[] { "Display name", "Logical name", "Type" }, items, c.Match);
                if (value == null || value == c.Match) return;
                c.Match = value;
                done();
            };
            if (store.Cached(target) != null) pick();
            else Work((ct, p) => { p("Reading fields for " + target + "…"); store.Schema(target); }, () => Later(pick));
        }

        // ---------- Lookups ----------

        void LookupsPage()
        {
            const string subtitle = "Every lookup column in the project, and how its related record is found.";
            var blocked = Blocked(Pages.Relations, subtitle);
            if (blocked != null) { page.Controls.Add(blocked); return; }
            var g = Grid("File", "Column", "Lookup field", "Related table", "Found by", "If not found", "When");
            foreach (var s in project.Sources)
            {
                var t = db.Schema(s.Table);
                foreach (var c in s.Columns.Where(c => c.Field != "" && t.Fields.ContainsKey(c.Field) && t.Fields[c.Field].Lookup))
                {
                    int i = g.Rows.Add(FileLabel(s), c.Header, t.Fields[c.Field].Display, c.Target, c.Match == "" ? "Not set" : c.Match,
                        c.Missing == "Existing only" ? "Block the row" : "Create from file", c.Later ? "After all records" : "With the record");
                    g.Rows[i].Tag = Tuple.Create(s, c);
                    if (c.Match == "") g[4, i].Style.ForeColor = Caution;
                }
            }
            if (g.Rows.Count == 0)
            {
                g.Dispose();
                Place(EmptyState("No lookups mapped", "Map a column to a lookup field, such as Primary Contact or Parent Account, on the Field mapping page.",
                    Btn("Go to Field mapping", () => ShowPage(Pages.Mapping), true)), PageTitle(Pages.Relations, subtitle));
                return;
            }
            var bar = Toolbar();
            var edit = Btn("Edit selected", () =>
            {
                if (!(g.CurrentRow?.Tag is Tuple<Source, Column> pair)) return;
                active = pair.Item1; focusColumn = pair.Item2;
                ShowPage(Pages.Mapping);
            }, true);
            g.CellDoubleClick += (s, e) => { if (e.RowIndex >= 0) edit.PerformClick(); };
            bar.Controls.AddRange(new Control[] { edit, Lbl("Double-click a row to change it.", Muted) });
            Place(Frame(g), PageTitle(Pages.Relations, subtitle), bar);
            var order = OrderPanel();
            if (order != null) { page.Controls.Add(order); order.SendToBack(); }
        }

        // ---------- Check ----------

        string checkFilter = "All";

        static string ResultText(string result) => Report.ResultText(result);

        void ExportReport()
        {
            var file = ui.SaveFile("Excel workbook|*.xlsx", "Check report " + DateTime.Now.ToString("yyyy-MM-dd HHmm") + ".xlsx", "Save the check report");
            if (file == null) return;
            var url = ConnectionDetail?.GetType().GetProperty("WebApplicationUrl")?.GetValue(ConnectionDetail) as string;
            Report.Write(file, plan, Org + (string.IsNullOrEmpty(url) ? "" : " (" + url + ")"), path);
            status.Text = "Saved the check report to " + file;
            ui.Open(file);
        }

        void CheckPage()
        {
            string subtitle = "Finds duplicates and existing records in Dataverse, row by row. Nothing is written.";
            var blocked = Blocked(Pages.Check, subtitle);
            if (blocked != null) { page.Controls.Add(blocked); return; }
            var title = PageTitle(Pages.Check, subtitle);
            var run = Btn(plan == null ? "Run check" : "Check again", ValidateAll, true);
            if (plan == null)
            {
                Place(EmptyState("Not checked yet", "Check looks up every row in " + Org + ". Rows that match an existing record are updated, the rest are created as new. You see the result for each row before anything is written.", run), title);
                return;
            }
            var rows = plan.Rows;
            int created = rows.Count(r => r.Result == "Create"), updated = rows.Count(r => r.Result == "Update"),
                problems = rows.Count(r => r.Result == "Problem"), lookupOnly = rows.Count(r => r.Result == "Lookup only");
            var labels = new HashSet<string>(rows.Select(r => r.Label));
            var general = plan.Errors.Where(e => { int at = e.IndexOf(" • ", StringComparison.Ordinal); return at < 0 || !labels.Contains(e.Substring(0, at)); }).ToList();

            var bar = Toolbar();
            bar.Controls.Add(run);
            var next = Btn("Continue to Run", () => ShowPage(Pages.Run));
            next.Enabled = plan.Errors.Count == 0 && plan.Changes.Any() && !planStale;
            Tip(next, planStale ? "You changed values. Check again first." : plan.Errors.Count > 0 ? "Fix the problems first." : "Review the writes and run them.");
            bar.Controls.Add(next);
            var edit = Btn("Edit row…", () => { });
            Tip(edit, "Change values of the selected row by hand: choices from a list, lookups from Dataverse records. You can apply the same change to every row shown.");
            bar.Controls.Add(edit);
            if (plan.SuggestedDeferrals.Count > 0)
            {
                var candidate = plan.SuggestedDeferrals[0];
                var fix = Btn("Fix the loop…", () =>
                {
                    if (!ui.Confirm("Two files point at each other. Set \"" + candidate.Header + "\" (" + candidate.Field + ") after all records exist, then check again?")) return;
                    candidate.Later = true; Changed(); ValidateAll();
                });
                Tip(fix, "Moves one lookup to a final pass so both records can be created first.");
                bar.Controls.Add(fix);
            }
            var report = Btn("Export report…", ExportReport);
            Tip(report, "Save an Excel workbook with a summary, every row's result and changes, and the order of writes, for review and sign-off.");
            bar.Controls.Add(report);

            // One toggle per outcome. The selected one filters the grid.
            var filters = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40, WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(0, 2, 0, 4) };
            var options = new List<Tuple<string, string, int, Color>>
            {
                Tuple.Create("All", "All rows", rows.Count, Ink),
                Tuple.Create("Create", "New records", created, Good),
                Tuple.Create("Update", "Updates to existing", updated, Accent),
                Tuple.Create("No change", "No change", rows.Count(r => r.Result == "No change"), Muted),
                Tuple.Create("Problem", "Problems", problems + general.Count, Bad)
            };
            if (lookupOnly > 0) options.Add(Tuple.Create("Lookup only", "Used for lookups", lookupOnly, Muted));
            if (!options.Any(o => o.Item1 == checkFilter)) checkFilter = "All";
            var search = SearchBox("Filter rows", 200);
            var list = new List<object[]>();
            if (checkFilter == "All" || checkFilter == "Problem")
                foreach (var e in general) list.Add(new object[] { "", "", "Problem", "", "", "", "", e, null });
            foreach (var r in rows.Where(x => checkFilter == "All" || x.Result == checkFilter))
                list.Add(new object[] { Path.GetFileName(r.Source.Path), r.Row.Number, ResultText(r.Result), Report.DuplicateCheck(r), Report.Changes(r), r.LastChanged,
                    r.Result == "Update" || r.Result == "No change" || r.Result == "Lookup only" && r.Item.Id != Guid.Empty ? r.Item.Id.ToString() : r.Result == "Create" ? (r.Item.PresetId ? r.Item.Id + " (kept)" : "Created on run") : "",
                    r.Details, r });
            var grid = ListGrid(new[] { "File", "Row", "Result", "Duplicate check", "Changes", "Last changed in Dataverse", "Dataverse record", "Details" }, list, (r, column, style) =>
            {
                if (column != 2) return;
                var result = (string)r[2];
                style.ForeColor = style.SelectionForeColor = result == "New record" ? Good : result == "Update existing" ? Accent : result == "Problem" ? Bad : Muted;
                style.Font = Bold;
            }, true, new[] { 75f, 26, 66, 150, 170, 120, 100, 160 });
            foreach (var o in options)
            {
                var option = o;
                var b = Btn(option.Item2 + "   " + option.Item3, () => { checkFilter = option.Item1; ShowPage(Pages.Check); });
                b.Margin = new Padding(0, 0, 8, 0);
                if (option.Item1 == checkFilter) { b.BackColor = AccentSoft; b.FlatAppearance.BorderColor = Accent; b.Font = Bold; }
                if (option.Item1 != "All") b.ForeColor = option.Item3 == 0 ? Muted : option.Item4;
                filters.Controls.Add(b);
            }
            filters.Controls.Add(search);
            OnSearch(search, text => FilterList(grid, text));
            Action editSelected = () =>
            {
                var picked = Payload(grid) as RowResult;
                if (picked == null) return;
                var others = ((GridRows)grid.Tag).Shown.Select(x => x[x.Length - 1] as RowResult)
                    .Where(x => x != null && x != picked && x.Source == picked.Source).Select(x => x.Row).ToList();
                EditRows(picked.Source, picked.Row, others);
            };
            edit.Click += (o, e) => Safe(editSelected);
            grid.CellDoubleClick += (o, e) => { if (e.RowIndex >= 0) Safe(editSelected); };


            var headline = new Label { Dock = DockStyle.Top, Height = 28, TextAlign = ContentAlignment.MiddleLeft, Font = new Font("Segoe UI", 10f) };
            headline.ForeColor = plan.Errors.Count > 0 ? Bad : Good;
            headline.Text = plan.Errors.Count > 0
                ? plan.Errors.Count + (plan.Errors.Count == 1 ? " problem needs" : " problems need") + " fixing before anything is written."
                : created + updated == 0 && !plan.Changes.Any() ? "Nothing to write. Every row already matches Dataverse."
                : created + " new " + (created == 1 ? "record" : "records") + " will be created and " + updated + " existing " + (updated == 1 ? "record" : "records") + " updated. No duplicates will be created." +
                  (rows.Count(r => r.Result == "No change") > 0 ? " " + rows.Count(r => r.Result == "No change") + " unchanged rows are skipped." : "");
            Control notes = null;
            var warnings = (planStale ? new[] { "You changed values by hand since this check. Check again to see the result before running." } : new string[0]).Concat(plan.Warnings).ToList();
            if (warnings.Count > 0)
            {
                var text = new Label { Text = string.Join("\n", warnings), AutoSize = true, MaximumSize = new Size(1100, 0), ForeColor = Caution, Padding = new Padding(10, 6, 10, 6) };
                var box = new Panel { Dock = DockStyle.Top, Height = warnings.Count * 18 + 14, BackColor = Color.FromArgb(253, 246, 232) };
                box.Controls.Add(text);
                notes = box;
            }
            var detail = new Label { Dock = DockStyle.Bottom, Height = 52, ForeColor = Ink, Padding = new Padding(4, 6, 4, 0), Text = "Select a row to read the full details." };
            grid.SelectionChanged += (o, e) =>
            {
                var row = Selected(grid);
                if (row == null) return;
                var text = row[7] as string ?? "";
                var picked = row[8] as RowResult;
                var changes = picked?.Item.Diff.Select(d => d[0] + ": " + d[1] + " → " + d[2]).ToList() ?? new List<string>();
                if (changes.Count > 0) text = "Changes:  " + string.Join(";  ", changes) + (text == "" ? "" : "\n" + text);
                if (picked != null && picked.LastChanged != "") text += (text == "" ? "" : "\n") + "Last changed in Dataverse: " + picked.LastChanged + ".";
                detail.ForeColor = (string)row[2] == "Problem" ? Bad : Ink;
                detail.Text = text == "" ? (string)row[2] + "." : text +
                    (text.Contains("Required field missing") ? "  Tip: one Excel column can feed several fields: select the column on Field mapping and use \"Also send to another field\"." : "");
            };
            Place(Frame(grid), title, bar, headline, notes, filters);
            // Bottom panels must dock before the grid fills the rest.
            page.Controls.Add(detail); detail.SendToBack();
            var order = OrderPanel();
            if (order != null) { page.Controls.Add(order); order.SendToBack(); }
            if (grid.Rows.Count > 0) grid.CurrentCell = grid[0, 0];
        }

        // Picks a column that identifies a record when none is chosen: the record ID, then numbers, codes and emails,
        // then names. Only columns whose filled values are unique in the file qualify.
        Column SuggestKey(Source s)
        {
            if (db == null || s.Table == "" || s.Columns.Any(c => c.Key && c.Field != "") || s.Mode == "Create") return null;
            var t = db.Cached(s.Table);
            if (t == null) return null;
            var other = project.Sources.FirstOrDefault(o => o != s && o.Table == s.Table && o.Keys().Any(k => k.Field != ""));
            if (other != null)
            {
                var mine = other.Keys().Select(k => s.Columns.FirstOrDefault(c => c.Field == k.Field)).ToList();
                if (mine.Any(c => c == null)) return null;
                foreach (var c in mine) c.Key = true;
                return mine[0];
            }
            var data = files[s];
            Func<Field, int> rank = f =>
            {
                var n = f.Name.ToLowerInvariant();
                if (n == t.Id) return 0;
                if (n.Contains("number") || n.Contains("code") || n.EndsWith("num")) return 1;
                if (n.StartsWith("email")) return 2;
                if (n == "name" || n == "fullname" || n.EndsWith("_name") || n == "subject" || n == "title") return 3;
                return 4;
            };
            var best = s.Columns
                .Where(c => c.Field != "" && t.Fields.ContainsKey(c.Field) && t.Fields[c.Field].CanMatch && !t.Fields[c.Field].Lookup)
                .Select(c =>
                {
                    var values = data.Rows.Select(r => (r.Values[c.Header] ?? "").Trim()).ToList();
                    var filled = values.Where(v => v != "").ToList();
                    bool unique = filled.Count > 0 && filled.Distinct(StringComparer.OrdinalIgnoreCase).Count() == filled.Count;
                    int score = rank(t.Fields[c.Field]);
                    bool enough = score == 4 ? filled.Count == values.Count : filled.Count * 5 >= values.Count * 4;
                    return new { c, score, ok = unique && enough };
                })
                .Where(x => x.ok).OrderBy(x => x.score).FirstOrDefault();
            if (best == null) return null;
            best.c.Key = true;
            return best.c;
        }

        void ValidateAll()
        {
            if (db == null) { Connect(); return; }
            var picked = new List<string>();
            foreach (var s in project.Sources.Where(x => x.Table != ""))
            {
                var c = SuggestKey(s);
                if (c != null) picked.Add(Path.GetFileName(s.Path) + ": duplicates are found by " + c.Header + " (chosen automatically because its values are unique). You can change this on Field mapping.");
            }
            if (picked.Count > 0) Changed();
            var store = db;
            plan = null;
            Plan result = null;
            Work((ct, p) =>
            {
                try { result = new Planner(store).Build(project, files, ct, p); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { result = new Plan(); result.Errors.Add(ex.Message); }
            }, () =>
            {
                result.Warnings.InsertRange(0, picked);
                plan = result;
                planStale = false;
                checkFilter = plan.Errors.Count > 0 ? "Problem" : "All";
                ShowPage(Pages.Check);
                status.Text = plan.Rows.Count + " rows checked: " + plan.Rows.Count(r => r.Result == "Create") + " new, " + plan.Rows.Count(r => r.Result == "Update") + " updates, " +
                    plan.Errors.Count + (plan.Errors.Count == 1 ? " problem." : " problems.");
            });
        }

        // ---------- Run ----------

        void RunPage()
        {
            const string subtitle = "Review every change, then write them to Dataverse.";
            var blocked = Blocked(Pages.Run, subtitle);
            if (blocked != null) { page.Controls.Add(blocked); return; }
            var title = PageTitle(Pages.Run, subtitle);
            if (plan == null || plan.Errors.Count > 0 || !plan.Changes.Any() || planStale)
            {
                Place(EmptyState(plan == null ? "Check first" : planStale ? "Check again" : plan.Errors.Count > 0 ? "Problems to fix" : "Nothing to change",
                    plan == null ? "Run Check. It lists every create and update here before anything is written."
                    : planStale ? "You changed values by hand after the last check. Check again so the run writes the new values."
                    : plan.Errors.Count > 0 ? "Fix the problems listed on the Check page, then check again." : "Every row already matches Dataverse.",
                    Btn("Go to Check", () => ShowPage(Pages.Check), true), Btn("Schedule…", Schedule)), title);
                return;
            }
            var changes = plan.Changes.ToList();
            var bar = Toolbar();
            var write = Btn("Write " + changes.Count + " changes…", Run, true);
            Tip(write, "Writes to " + Org + ". You confirm once more before anything is sent.");
            var search = SearchBox("Filter changes", 220);
            var parallel = new NumericUpDown { Minimum = 1, Maximum = 4, Value = runParallel, Width = 48, Margin = new Padding(0, 5, 10, 0) };
            parallel.ValueChanged += (s, e) => runParallel = (int)parallel.Value;
            Tip(parallel, "Send up to 4 batches of 50 at the same time. Faster for big files. Dataverse may slow the run down if it is busy; the tool waits and retries.");
            var schedule = Btn("Schedule…", Schedule);
            Tip(schedule, "Save a script that runs this project without XrmToolBox, for Windows Task Scheduler.");
            bar.Controls.AddRange(new Control[] { write, Lbl("Parallel batches", Muted), parallel, schedule, search, Lbl("Target: " + Org, Muted) });
            var list = new List<object[]>();
            int step = 0;
            var tableNames = new Dictionary<string, string>();
            foreach (var group in plan.Steps)
            {
                step++;
                foreach (var c in group)
                {
                    string table;
                    if (!tableNames.TryGetValue(c.Item.Source.Table, out table)) tableNames[c.Item.Source.Table] = table = TableLabel(c.Item.Source.Table);
                    var action = c.Extra != null ? (c.Extra.Kind == "Associate" ? "Add N:N links" : "Attach file") : c.Deferred ? "Set links" : c.Create ? "New record" : "Update existing";
                    var what = c.Extra != null ? c.Extra.Label
                        : !c.Create && !c.Deferred && c.Item.Diff.Count > 0 ? string.Join(";  ", c.Item.Diff.Select(d => d[0] + ": " + d[1] + " → " + d[2]))
                        : string.Join(";  ", c.Values.Select(x => FieldName(c.Item.Source.Table, x.Key) + " = " + (x.Value is Link l ? (l.Pending != null ? "new " + l.Pending.Label : l.Id.ToString()) : Display(x.Value))));
                    list.Add(new object[] { step, table, c.Item.Row.Number, action, c.Item.New && !c.Item.PresetId ? "New" : c.Item.Id.ToString(), what, c });
                }
            }
            var g = ListGrid(new[] { "Step", "Table", "File row", "Action", "Record", "Values" }, list, (r, column, style) =>
            {
                if (column != 3) return;
                var action = (string)r[3];
                style.ForeColor = style.SelectionForeColor = action == "New record" ? Good : action == "Update existing" ? Accent : Muted;
            }, true, new[] { 28f, 100, 40, 55, 100, 260 });
            OnSearch(search, text => FilterList(g, text));
            var box = Frame(g);
            var note = new Label
            {
                Dock = DockStyle.Bottom, Height = 28, ForeColor = Muted, TextAlign = ContentAlignment.MiddleLeft,
                Text = "Writes go in batches of 50. If a batch fails, earlier batches stay written. Try it on a sandbox first."
            };
            Place(box, title, bar);
            page.Controls.Add(note); note.SendToBack();
        }

        string FieldName(string table, string field)
        {
            var t = db?.Cached(table);
            Field f;
            return t != null && t.Fields.TryGetValue(field, out f) ? f.Display : field;
        }

        static string Display(object v)
        {
            if (v == null) return "";
            var money = v.GetType().GetProperty("Value");
            if (v.GetType().Name == "Money" || v.GetType().Name == "OptionSetValue") return Convert.ToString(money?.GetValue(v), System.Globalization.CultureInfo.InvariantCulture);
            return Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
        }

        string Fingerprint(Plan p) => string.Join("\n", p.Changes.Select(c => c.Item.Label + c.Item.Source.Sheet + c.Action + c.Item.Id + string.Join(",", c.Values.Values.OfType<Link>().Select(l => l.Table + l.Value + l.Pending?.Label))));

        void Run()
        {
            var current = plan;
            var store = db;
            int count = current.Changes.Count();
            if (!ui.Confirm("Write " + count + " changes to " + Org + (ConnectionDetail?.OrganizationUrlName != null ? " (" + ConnectionDetail.OrganizationUrlName + ")" : "") +
                "?\n\nPlug-ins and flows in that environment may run. Written records are not rolled back automatically.")) return;
            Work((ct, p) =>
            {
                p("Checking that nothing changed since the last check…");
                var fresh = new Planner(store).Build(project, files, ct, p);
                if (fresh.Errors.Count > 0 || Fingerprint(fresh) != Fingerprint(current)) throw new Exception("Dataverse changed since the last check. Run Check again before writing.");
                try { fresh.Run(store, ct, p, gate, runParallel); }
                finally
                {
                    var time = DateTime.Now;
                    var entries = fresh.Changes.Select(c => Entry(store, c, time)).ToList();
                    lock (history) history.AddRange(entries);
                    RememberRun(fresh, store);
                }
            }, () =>
            {
                plan = null;
                historyFilter = "All";
                ShowPage(Pages.History);
                status.Text = "Finished writing " + count + " changes. Run Check again to confirm nothing is left.";
            }, true);
        }

        // ---------- History ----------

        string historyFilter = "All";

        string RecordName(Dataverse store, Item item)
        {
            var t = store.Cached(item.Source.Table);
            object v;
            if (t?.PrimaryName != null && item.Values.TryGetValue(t.PrimaryName, out v) && v != null) return v.ToString();
            var parts = new[] { "firstname", "lastname" }.Where(f => item.Values.ContainsKey(f)).Select(f => item.Values[f]?.ToString()).ToList();
            if (parts.Count > 0) return string.Join(" ", parts);
            if (item.MatchedBy != "") return item.MatchedBy.Substring(item.MatchedBy.IndexOf(" = ", StringComparison.Ordinal) + 3);
            return item.Values.Values.OfType<string>().FirstOrDefault() ?? "";
        }

        HistoryEntry Entry(Dataverse store, Change c, DateTime time)
        {
            var links = c.Values.Where(v => v.Value is Link).Select(v =>
            {
                var l = (Link)v.Value;
                return FieldName(c.Item.Source.Table, v.Key) + " → " + (l.Pending != null ? RecordName(store, l.Pending) + " (" + l.Pending.Label + ")" : "existing " + TableLabel(l.Table));
            }).ToList();
            var fields = c.Values.Count(v => !(v.Value is Link));
            string result, details;
            bool ok = c.State == "Written";
            if (ok && c.Extra != null) { result = "Done"; details = c.Extra.Kind == "Associate" ? c.Extra.Label : c.Extra.Label + (c.Extra.Kind == "Note" ? " as a note" : " into " + c.Extra.Field); }
            else if (ok)
            {
                result = c.LinksChecked ? "Done, links checked" : "Done";
                var parts = new List<string>();
                if (fields > 0) parts.Add(fields + (fields == 1 ? " field" : " fields") + " written");
                parts.AddRange(links);
                details = string.Join(";  ", parts);
            }
            else if (c.State == "Pending" || c.State == "Not executed") { result = "Not run"; details = "Stopped before this change was sent."; }
            else if (c.State == "Outcome unknown") { result = "Unknown"; details = "The connection broke while this batch was sent. Look the record up in Dataverse before running again."; }
            else { result = "Failed"; details = c.State; }
            return new HistoryEntry
            {
                Time = time, File = Path.GetFileName(c.Item.Source.Path), Row = c.Item.Row.Number, Table = c.Item.Source.Table,
                Action = c.Extra != null ? (c.Extra.Kind == "Associate" ? "N:N linked" : "File attached") : c.Deferred ? "Link set" : c.Create ? "Created" : "Updated", Record = RecordName(store, c.Item),
                Id = c.Item.Id == Guid.Empty ? "" : c.Item.Id.ToString(), Result = result, Details = details, Ok = ok
            };
        }

        string RecordUrl(string table, string id)
        {
            var root = ConnectionDetail?.GetType().GetProperty("WebApplicationUrl")?.GetValue(ConnectionDetail) as string;
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(id)) return null;
            return root.TrimEnd('/') + "/main.aspx?etn=" + Uri.EscapeDataString(table) + "&id=" + id + "&pagetype=entityrecord";
        }

        void HistoryPage()
        {
            const string subtitle = "Everything written in this session. The list clears when XrmToolBox closes, so export it if you need a record.";
            HistoryEntry[] all;
            lock (history) all = history.ToArray();
            var title = PageTitle(Pages.History, subtitle);
            if (all.Length == 0)
            {
                Place(EmptyState("Nothing written yet", "Every record created, updated or linked appears here after a run, with a button to open it in Dynamics.", Btn("Go to Run", () => ShowPage(Pages.Run))), title);
                return;
            }
            int created = all.Count(h => h.Ok && h.Action == "Created"), updated = all.Count(h => h.Ok && h.Action == "Updated"),
                linked = all.Count(h => h.Ok && h.Action == "Link set"), failed = all.Count(h => !h.Ok);

            var headline = new Label { Dock = DockStyle.Top, Height = 28, TextAlign = ContentAlignment.MiddleLeft, Font = new Font("Segoe UI", 10f), ForeColor = failed > 0 ? Bad : Good };
            headline.Text = created + (created == 1 ? " record" : " records") + " created, " + updated + " updated, " + linked + (linked == 1 ? " link" : " links") + " set afterwards" +
                (failed > 0 ? ".  " + failed + " did not go through." : ". Everything went through.");

            var filters = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40, WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(0, 2, 0, 4) };
            var options = new[]
            {
                Tuple.Create("All", "All", all.Length, Ink), Tuple.Create("Created", "Created", created, Good),
                Tuple.Create("Updated", "Updated", updated, Accent), Tuple.Create("Link set", "Links set", linked, Accent),
                Tuple.Create("Failed", "Did not go through", failed, Bad)
            };
            foreach (var o in options)
            {
                var option = o;
                var b = Btn(option.Item2 + "   " + option.Item3, () => { historyFilter = option.Item1; ShowPage(Pages.History); });
                b.Margin = new Padding(0, 0, 8, 0);
                if (option.Item1 == historyFilter) { b.BackColor = AccentSoft; b.FlatAppearance.BorderColor = Accent; b.Font = new Font(Font, FontStyle.Bold); }
                if (option.Item1 != "All") b.ForeColor = option.Item3 == 0 ? Muted : option.Item4;
                filters.Controls.Add(b);
            }
            var search = SearchBox("Filter", 200);
            filters.Controls.Add(search);

            var names = (tables ?? new TableInfo[0]).ToDictionary(x => x.Name, x => x.Display);
            var list = all.Where(x => historyFilter == "All" || (historyFilter == "Failed" ? !x.Ok : x.Ok && x.Action == historyFilter))
                .Select(h => new object[] { h.Time.ToString("HH:mm:ss"), h.Row > 0 ? h.File + " row " + h.Row : h.File, names.ContainsKey(h.Table) ? names[h.Table] : h.Table, h.Action, h.Record, h.Result, h.Details, h })
                .ToList();
            var g = ListGrid(new[] { "Time", "File row", "Table", "Action", "Record", "Result", "Details" }, list, (r, column, style) =>
            {
                var h = (HistoryEntry)r[7];
                if (column == 3) style.ForeColor = style.SelectionForeColor = h.Action == "Created" ? Good : h.Action.StartsWith("Undone") ? Caution : Accent;
                if (column == 5) style.ForeColor = style.SelectionForeColor = h.Ok ? Good : Bad;
            }, true, new[] { 45f, 80, 55, 55, 110, 85, 220 });
            OnSearch(search, text => FilterList(g, text));

            var bar = Toolbar();
            var open = Btn("Open record", () =>
            {
                var h = Payload(g) as HistoryEntry;
                var url = h == null ? null : RecordUrl(h.Table, h.Id);
                if (url != null) ui.Open(url);
            }, true);
            Action sync = () =>
            {
                var h = Payload(g) as HistoryEntry;
                open.Enabled = h != null && RecordUrl(h.Table, h.Id) != null;
            };
            g.SelectionChanged += (o, e) => sync();
            g.CellDoubleClick += (o, e) => { if (e.RowIndex >= 0 && open.Enabled) open.PerformClick(); };
            Tip(open, "Open the selected record in Dynamics in your browser. Double-clicking a row does the same.");
            var export = Btn("Export log…", () => Export(all.Select(h => new[] { h.Time.ToString("yyyy-MM-dd HH:mm:ss"), h.File, h.Row.ToString(), h.Table, h.Action, h.Record, h.Id, h.Result, h.Details }),
                new[] { "Time", "File", "Row", "Table", "Action", "Record", "Record ID", "Result", "Details" }, "Migration log.csv"));
            var undo = Btn("Undo last run…", Undo);
            undo.Enabled = lastRun != null && lastRun.Count > 0;
            Tip(undo, "Put back the old values of updated records and delete the records the last run created.");
            bar.Controls.AddRange(new Control[] { open, export, undo });
            if (lastRunStopped && lastRun != null)
            {
                var resume = Btn("Continue where it stopped", Resume, true);
                Tip(resume, "Check again. Rows already written now match Dataverse and are skipped, so only what is left gets written.");
                bar.Controls.Add(resume);
            }
            Place(Frame(g), title, bar, headline, filters);
            if (g.Rows.Count > 0) g.CurrentCell = g[0, 0];
            sync();
        }

        static string Csv(string s)
        {
            s = s ?? "";
            if (s.Length > 0 && "=+-@".IndexOf(s.TrimStart().FirstOrDefault()) >= 0) s = "'" + s;
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        void Export(IEnumerable<string[]> rows, string[] header, string name)
        {
            var file = ui.SaveFile("CSV file|*.csv", name, "Export");
            if (file == null) return;
            File.WriteAllLines(file, new[] { header }.Concat(rows).Select(r => string.Join(",", r.Select(Csv))), new UTF8Encoding(true));
            status.Text = "Saved " + file;
        }
    }
}
