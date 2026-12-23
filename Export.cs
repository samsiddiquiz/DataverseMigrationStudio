using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace MigrationStudio
{
    public partial class Workspace
    {
        string exportTable, exportSearch = "", lastExport, lastExportTable;
        readonly HashSet<string> exportFields = new HashSet<string>();
        bool exportWithRecords = true, exportPreview;
        int exportLimit = 500, lastExportRows;
        RecordSet exportShown;
        string exportRequested;

        void DownloadPage()
        {
            var title = PageTitle(Pages.Download, "Get any table as an Excel workbook, edit it, and add it back on the Files page to update those records.");
            if (db == null)
            {
                Place(EmptyState(Service == null ? "Not connected" : "Tables not loaded", "Connect to an environment to choose a table to download.",
                    Btn(Service == null ? "Connect" : "Load tables", Connect, true)), title);
                return;
            }
            if (exportTable == null || db.Cached(exportTable) == null)
            {
                Place(EmptyState("Choose a table", "Download just the column headers as a template, or include the records that are already there so you can review and change them in Excel.",
                    Btn("Choose table…", ChooseExportTable, true)), title);
                return;
            }
            var t = db.Cached(exportTable);
            exportFields.Add(t.Id);

            var bar = Toolbar();
            bar.Controls.AddRange(new Control[] { Lbl(t.Display, Ink, 10.5f, true), Lbl(t.Name, Muted), Btn("Change table…", ChooseExportTable) });

            // Left: column list with search and tick boxes.
            var left = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 14, 0) };
            var count = Lbl("", Muted);
            var tools = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
            var search = SearchBox("Find a column", 150);
            search.Text = exportSearch;
            var grid = Grid("", "Column", "Logical name", "Type");
            grid.ReadOnly = false;
            grid.Columns.RemoveAt(0);
            grid.Columns.Insert(0, new DataGridViewCheckBoxColumn { HeaderText = "", Width = 34, MinimumWidth = 34, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, SortMode = DataGridViewColumnSortMode.NotSortable });
            for (int i = 1; i < 4; i++) grid.Columns[i].ReadOnly = true;
            var ordered = t.Fields.Values.OrderBy(f => f.Name == t.Id ? 0 : 1).ThenBy(f => f.Display, StringComparer.CurrentCultureIgnoreCase).ToList();
            foreach (var f in ordered)
            {
                int i = grid.Rows.Add(exportFields.Contains(f.Name), f.Name == t.Id ? "Record ID" : f.Display, f.Name, f.KindText);
                grid.Rows[i].Tag = f.Name;
                if (f.Name == t.Id)
                {
                    grid.Rows[i].ReadOnly = true;
                    grid.Rows[i].DefaultCellStyle.ForeColor = Muted;
                    grid[0, i].ToolTipText = "Always included. It tells the import which record each row updates.";
                }
                else if (f.Required) grid[3, i].Value = f.KindText + "  ·  required";
            }
            Action counted = () =>
            {
                count.Text = exportFields.Count + " of " + t.Fields.Count + " columns selected";
            };
            counted();
            grid.CurrentCellDirtyStateChanged += (s, e) => { if (grid.IsCurrentCellDirty) grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            grid.CellValueChanged += (s, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex != 0) return;
                var name = (string)grid.Rows[e.RowIndex].Tag;
                if (name == t.Id) return;
                if ((bool)(grid[0, e.RowIndex].Value ?? false)) exportFields.Add(name); else exportFields.Remove(name);
                counted();
            };
            Action<bool?> mark = value =>
            {
                foreach (DataGridViewRow r in grid.Rows)
                {
                    var name = (string)r.Tag;
                    if (!r.Visible || name == t.Id) continue;
                    bool on = value ?? t.Fields[name].Required;
                    r.Cells[0].Value = on;
                    if (on) exportFields.Add(name); else exportFields.Remove(name);
                }
                counted();
            };
            OnSearch(search, text => { exportSearch = text; Filter(grid, text); });
            if (exportSearch != "") Filter(grid, exportSearch);
            var all = Btn("All", () => mark(true));
            Tip(all, "Tick every column in the list. If you searched, only the columns shown are ticked.");
            var none = Btn("None", () => mark(false));
            Tip(none, "Untick every column in the list except Record ID.");
            var required = Btn("Required only", () => { exportSearch = ""; search.Text = ""; Filter(grid, ""); mark(null); });
            foreach (var b in new[] { all, none, required }) { b.MinimumSize = new Size(0, 26); b.Margin = new Padding(0, 3, 4, 0); }
            tools.Controls.AddRange(new Control[] { search, all, none, required });
            var listHead = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 28, WrapContents = false };
            listHead.Controls.AddRange(new Control[] { Lbl("Columns", Ink, 0, true), count });
            var gridBox = Frame(grid);
            left.Controls.Add(gridBox); left.Controls.Add(tools); left.Controls.Add(listHead);

            // Right: what to include, the download button and an optional look at current records.
            var right = new Panel { Dock = DockStyle.Fill };
            var options = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 150, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            options.Controls.Add(Lbl("Rows", Ink, 0, true));
            var withRows = new RadioButton { Text = "Current records, up to", AutoSize = true, Checked = exportWithRecords, Margin = new Padding(0, 4, 0, 0) };
            var limit = new NumericUpDown { Minimum = 1, Maximum = 100000, Value = exportLimit, Width = 90, ThousandsSeparator = true, Margin = new Padding(6, 3, 0, 0), Enabled = exportWithRecords };
            var limitRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            limitRow.Controls.AddRange(new Control[] { withRows, limit });
            var template = new RadioButton { Text = "Headers only (empty template)", AutoSize = true, Checked = !exportWithRecords, Margin = new Padding(0, 4, 0, 8) };
            // The two options sit in different panels, so keep them exclusive by hand.
            withRows.CheckedChanged += (s, e) => { exportWithRecords = withRows.Checked; limit.Enabled = withRows.Checked; template.Checked = !withRows.Checked; };
            template.CheckedChanged += (s, e) => withRows.Checked = !template.Checked;
            limit.ValueChanged += (s, e) => exportLimit = (int)limit.Value;
            var download = Btn("Download Excel…", () => Download(t), true);
            Tip(download, "Choose where to save the workbook.");
            var peek = Btn(exportPreview ? "Hide current records" : "Show current records", () => { exportPreview = !exportPreview; exportRequested = null; ShowPage(Pages.Download); });
            Tip(peek, "Look at the first 50 records with the columns you selected, without downloading.");
            var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            buttons.Controls.AddRange(new Control[] { download, peek });
            options.Controls.AddRange(new Control[] { limitRow, template, buttons });

            var help = new Label
            {
                Dock = DockStyle.Top, Height = 54, ForeColor = Muted,
                Text = "Keep the Record ID column as it is: it tells the import which record each row updates. Choices are written as their labels and lookups as the related record's ID. Rows you delete in Excel are skipped, and rows you add with an empty ID are created as new records."
            };

            right.Controls.Add(PreviewArea(t));
            if (lastExport != null && lastExportTable == t.Name) right.Controls.Add(SavedBanner());
            right.Controls.Add(help);
            right.Controls.Add(options);

            var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
            split.Controls.Add(left, 0, 0);
            split.Controls.Add(right, 1, 0);
            Place(split, title, bar);
        }

        Control SavedBanner()
        {
            var banner = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 42, WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, BackColor = Color.FromArgb(232, 245, 236), Padding = new Padding(10, 5, 6, 4), Margin = new Padding(0, 0, 0, 8) };
            var exists = File.Exists(lastExport);
            banner.Controls.Add(Lbl((exists ? "Saved " : "Not found: ") + lastExportRows.ToString("N0") + (lastExportRows == 1 ? " record to " : " records to ") + Path.GetFileName(lastExport), exists ? Good : Bad));
            var open = Btn("Open in Excel", () => ui.Open(lastExport)); open.Enabled = exists;
            var add = Btn("Add to Files", AddExported); add.Enabled = exists && lastExportRows > 0;
            Tip(add, lastExportRows > 0 ? "Add this workbook as a source that updates these records. Edit it first, or edit it later and use Reload." : "A template has no records to update. Fill it in and add it with Add Excel or CSV.");
            foreach (var b in new[] { open, add }) { b.MinimumSize = new Size(0, 26); b.Margin = new Padding(6, 1, 0, 0); }
            banner.Controls.AddRange(new Control[] { open, add });
            return banner;
        }

        Control PreviewArea(Table t)
        {
            var box = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 6, 0, 0) };
            if (!exportPreview) return box;
            var fields = new[] { t.Id }.Concat(exportFields.Where(f => f != t.Id && t.Fields.ContainsKey(f)).OrderBy(f => t.Fields[f].Display)).ToArray();
            var wanted = new RecordSet { Table = t.Name, Fields = fields };
            var head = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 30, WrapContents = false };
            head.Controls.Add(Lbl("Current records", Ink, 0, true));
            var frame = new Panel { Dock = DockStyle.Fill, BackColor = Color.White };
            if (exportShown != null && exportShown.Key == wanted.Key)
            {
                head.Controls.Add(Lbl(exportShown.Error != null ? "Could not read records" : exportShown.Rows.Count == 0 ? "This table has no records" : "First " + exportShown.Rows.Count + " records", exportShown.Error != null ? Bad : Muted));
                var again = Btn("Refresh", () => { exportShown = null; exportRequested = null; ShowPage(Pages.Download); });
                again.MinimumSize = new Size(0, 24); again.Margin = new Padding(0, 3, 0, 0);
                head.Controls.Add(again);
                if (exportShown.Error != null) frame.Controls.Add(new Label { Dock = DockStyle.Fill, Text = exportShown.Error, ForeColor = Bad, Padding = new Padding(8) });
                else
                {
                    var g = Grid(exportShown.Headers);
                    foreach (var r in exportShown.Rows) g.Rows.Add(r);
                    frame.Controls.Add(g);
                }
            }
            else if (exportRequested == wanted.Key) head.Controls.Add(Lbl("Loading…", Muted));
            else
            {
                head.Controls.Add(Lbl("Loading…", Muted));
                exportRequested = wanted.Key;
                var store = db;
                List<string[]> rows = null; string failure = null;
                Later(() => Work((ct, p) =>
                {
                    p("Reading current records from " + t.Name + "…");
                    try { rows = store.Records(t.Name, fields, 50, ct, p); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { failure = ex.GetBaseException().Message; }
                }, () =>
                {
                    wanted.Headers = fields.Select(f => f == t.Id ? "Record ID" : t.Fields[f].Display).ToArray();
                    wanted.Rows = rows ?? new List<string[]>();
                    wanted.Error = failure;
                    exportShown = wanted;
                    if (section == Pages.Download) ShowPage(Pages.Download);
                }));
            }
            box.Controls.Add(Frame(frame));
            box.Controls.Add(head);
            return box;
        }

        void ChooseExportTable()
        {
            if (tables == null) { Connect(); return; }
            var pick = ui.Pick("Table to download", new[] { "Display name", "Logical name" }, tables.Select(x => new PickItem(x.Name, x.Display, x.Name)).ToList(),
                exportTable ?? (active != null && active.Table != "" ? active.Table : null));
            if (pick == null) return;
            var store = db;
            Work((ct, p) => { p("Reading fields for " + pick + "…"); store.Schema(pick); }, () =>
            {
                var t = store.Schema(pick);
                if (pick != exportTable)
                {
                    exportTable = pick;
                    exportFields.Clear();
                    exportFields.Add(t.Id);
                    foreach (var f in t.Fields.Values.Where(f => f.Required || f.Name == "name" || f.Name.EndsWith("_name")))
                        exportFields.Add(f.Name);
                    exportSearch = ""; exportShown = null; exportRequested = null;
                }
                ShowPage(Pages.Download);
                status.Text = t.Display + ": " + t.Fields.Count + " columns available. " + exportFields.Count + " selected.";
            });
        }

        void Download(Table t)
        {
            var fields = new[] { t.Id }.Concat(exportFields.Where(f => f != t.Id && t.Fields.ContainsKey(f)).OrderBy(f => t.Fields[f].Display, StringComparer.CurrentCultureIgnoreCase)).ToArray();
            var safe = new string(t.Display.Where(c => Array.IndexOf(Path.GetInvalidFileNameChars(), c) < 0).ToArray()).Trim();
            var file = ui.SaveFile("Excel workbook|*.xlsx", (safe == "" ? t.Name : safe) + ".xlsx", "Download " + t.Display);
            if (file == null) return;
            var store = db;
            bool withRows = exportWithRecords;
            int max = exportLimit;
            List<string[]> rows = null;
            Work((ct, p) =>
            {
                rows = withRows ? store.Records(t.Name, fields, max, ct, p) : new List<string[]>();
                p("Saving " + Path.GetFileName(file) + "…");
                Output.Write(file, t.Name, fields, rows);
            }, () =>
            {
                lastExport = file; lastExportTable = t.Name; lastExportRows = rows.Count;
                ShowPage(Pages.Download);
                status.Text = "Saved " + rows.Count.ToString("N0") + " records and " + fields.Length + " columns to " + file +
                    (withRows && rows.Count == max ? ". The limit was reached; raise it to include more records." : ".");
            });
        }

        void AddExported()
        {
            var file = lastExport;
            var tableName = lastExportTable;
            if (file == null || !File.Exists(file)) throw new Exception("The downloaded file was moved or deleted.");
            if (project.Sources.Any(s => string.Equals(s.Path, file, StringComparison.OrdinalIgnoreCase))
                && !ui.Confirm(Path.GetFileName(file) + " is already in this project. Add it again?")) return;
            var store = db;
            var source = new Source { Path = file, Table = tableName, Mode = "Upsert" };
            SheetData data = null;
            Work((ct, p) =>
            {
                source.Sheet = Input.Names(file).First();
                p("Reading " + Path.GetFileName(file) + "…");
                data = Input.Load(source);
                var t = store.Schema(tableName);
                foreach (var h in data.Headers)
                {
                    Field f;
                    if (t.Fields.TryGetValue(h, out f) && f.Targets.Length == 1) store.Schema(f.Targets[0]);
                }
            }, () =>
            {
                var t = store.Schema(tableName);
                source.Columns = data.Headers.Select(h => new Column { Header = h }).ToList();
                foreach (var c in source.Columns)
                {
                    Field f;
                    if (!t.Fields.TryGetValue(c.Header, out f)) continue;
                    if (f.Name == t.Id) { c.Field = f.Name; c.Key = true; continue; }
                    if (!f.Update || f.Targets.Length > 1) continue;
                    c.Field = f.Name;
                    if (f.Targets.Length == 1) { c.Target = f.Targets[0]; c.Match = store.Schema(c.Target).Id; c.Missing = "Existing only"; }
                }
                project.Sources.Add(source);
                files[source] = data;
                active = source; records = null;
                Changed();
                ShowPage(Pages.Files);
                int skipped = source.Columns.Count(c => c.Field == "");
                status.Text = "Added " + Path.GetFileName(file) + " to update " + data.Rows.Count.ToString("N0") + " " + t.Display + " records." +
                    (skipped > 0 ? " " + skipped + " read-only columns are not imported." : "") + " After editing in Excel, use Reload.";
            });
        }
    }
}
