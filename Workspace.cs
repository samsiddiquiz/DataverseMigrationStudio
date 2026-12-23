using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using IOrganizationService = Microsoft.Xrm.Sdk.IOrganizationService;
using McTools.Xrm.Connection;
using XrmToolBox.Extensibility;

namespace MigrationStudio
{
    static class Pages
    {
        public const string Files = "Files", Mapping = "Field mapping", Relations = "Lookups", Check = "Check",
            Run = "Run", History = "History", Browse = "Browse records", Download = "Download table", Copy = "Copy environment";
    }

    class HistoryEntry
    {
        public DateTime Time;
        public string File, Table, Action, Record, Id, Result, Details;
        public int Row;
        public bool Ok;
    }

    class RecordSet
    {
        public string Table;
        public string[] Fields, Headers;
        public List<string[]> Rows;
        public string Error;
        public string Key => Table + "|" + string.Join(",", Fields);
    }

    public partial class Workspace
    {
        internal static readonly Color Accent = Color.FromArgb(0, 95, 184), AccentDark = Color.FromArgb(0, 78, 152),
            AccentSoft = Color.FromArgb(230, 240, 251), Surface = Color.FromArgb(246, 247, 249), Hover = Color.FromArgb(236, 238, 242),
            Line = Color.FromArgb(222, 226, 231), Ink = Color.FromArgb(32, 36, 41), Muted = Color.FromArgb(98, 106, 115),
            Good = Color.FromArgb(14, 122, 62), Bad = Color.FromArgb(186, 38, 26), Caution = Color.FromArgb(166, 98, 0);


        internal IUi ui;
        readonly Panel main = new Panel { Dock = DockStyle.Fill };
        readonly Panel page = new Panel { Dock = DockStyle.Fill, Padding = new Padding(22, 14, 22, 12), BackColor = Color.White };
        readonly FlowLayoutPanel nav = new FlowLayoutPanel
        {
            Dock = DockStyle.Left, Width = 200, FlowDirection = FlowDirection.TopDown, WrapContents = false,
            AutoScroll = true, BackColor = Surface, Padding = new Padding(8, 14, 8, 8)
        };
        readonly Label status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12, 0, 0, 0), AutoEllipsis = true };
        readonly Label projectName = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(16, 0, 0, 0), AutoEllipsis = true };
        readonly Label connectionDot = new Label { AutoSize = true, Text = "●", Margin = new Padding(14, 8, 2, 0) };
        readonly Label connectionText = new Label { AutoSize = true, Margin = new Padding(0, 8, 8, 0), ForeColor = Muted };
        readonly FlowLayoutPanel runControls = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, Padding = new Padding(0, 1, 8, 0), Visible = false };
        readonly ToolTip tips = new ToolTip { InitialDelay = 400 };
        readonly ManualResetEventSlim gate = new ManualResetEventSlim(true);
        readonly List<NavItem> navItems = new List<NavItem>();
        readonly List<HistoryEntry> history = new List<HistoryEntry>();
        Button connectButton, saveButton, pauseButton;
        CancellationTokenSource token;
        Project project = new Project();
        Dictionary<Source, SheetData> files = new Dictionary<Source, SheetData>();
        Source active;
        Dataverse db;
        TableInfo[] tables;
        Plan plan;
        string section = Pages.Files, path;
        bool dirty, busy, rendering, showRecords;
        int connection, operation;
        RecordSet records;
        string recordsRequested;

        public Workspace()
        {
            ui = new WindowsUi(this);
            Font = new Font("Segoe UI", 9f);
            BackColor = Color.White;
            ForeColor = Ink;

            var header = new Panel { Dock = DockStyle.Top, Height = 52, BackColor = Color.White };
            header.Paint += (s, e) => e.Graphics.DrawLine(LinePen, 0, header.Height - 1, header.Width, header.Height - 1);
            projectName.Font = new Font(Font.FontFamily, 11f, FontStyle.Bold);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Padding = new Padding(0, 11, 14, 0) };
            saveButton = Btn("Save project", Save);
            connectButton = Btn("Connect", Connect, true);
            actions.Controls.AddRange(new Control[] { Btn("Open project…", Open), saveButton, connectionDot, connectionText, connectButton });
            Tip(saveButton, "Save file paths and mappings to a .dms.xml file. No data or credentials are stored.");
            Image logo;
            using (var stream = new MemoryStream(Convert.FromBase64String(LogoBase64))) logo = new Bitmap(Image.FromStream(stream));
            projectName.Padding = new Padding(50, 0, 0, 0);
            projectName.Paint += (s, e) =>
            {
                e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                e.Graphics.DrawImage(logo, new Rectangle(16, (projectName.Height - 24) / 2, 24, 24));
            };
            Disposed += (s, e) => logo.Dispose();
            header.Controls.Add(projectName);
            header.Controls.Add(actions);

            nav.Paint += (s, e) => e.Graphics.DrawLine(LinePen, nav.Width - 1, 0, nav.Width - 1, nav.Height);
            NavHeading("IMPORT");
            foreach (var key in new[] { Pages.Files, Pages.Mapping, Pages.Relations, Pages.Check, Pages.Run, Pages.History }) NavEntry(key);
            NavHeading("DATA");
            NavEntry(Pages.Browse);
            NavEntry(Pages.Download);
            NavEntry(Pages.Copy);

            var footer = new Panel { Dock = DockStyle.Bottom, Height = 32, BackColor = Surface };
            footer.Paint += (s, e) => e.Graphics.DrawLine(LinePen, 0, 0, footer.Width, 0);
            pauseButton = Btn("Pause", () =>
            {
                if (gate.IsSet) { gate.Reset(); pauseButton.Text = "Resume"; status.Text = "Paused. Writes stop after the current batch."; }
                else { gate.Set(); pauseButton.Text = "Pause"; }
            });
            var stop = Btn("Stop", () => { token?.Cancel(); status.Text = "Stopping…"; });
            foreach (var b in new[] { pauseButton, stop }) { b.MinimumSize = new Size(0, 24); b.Height = 24; b.Margin = new Padding(4, 3, 0, 0); }
            runControls.Controls.AddRange(new Control[] { pauseButton, stop });
            footer.Controls.Add(status);
            footer.Controls.Add(runControls);

            main.Controls.Add(page);
            main.Controls.Add(nav);
            Controls.Add(main);
            Controls.Add(header);
            Controls.Add(footer);
            Disposed += (s, e) => { token?.Cancel(); tips.Dispose(); };
            ShowPage(section);
            status.Text = "Start by adding an Excel or CSV file, or connect to load your tables.";
        }

        static readonly Pen LinePen = new Pen(Line);

        // ---------- small building blocks ----------

        internal Button Btn(string text, Action action, bool primary = false)
        {
            var b = new Button
            {
                Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, MinimumSize = new Size(0, 30),
                FlatStyle = FlatStyle.Flat, Padding = new Padding(8, 0, 8, 0), Margin = new Padding(0, 0, 6, 0),
                Cursor = Cursors.Hand, UseVisualStyleBackColor = false, Tag = primary ? "primary" : null
            };
            Style(b);
            b.EnabledChanged += (s, e) => Style(b);
            b.Click += (s, e) => Safe(action);
            return b;
        }

        static void Style(Button b)
        {
            bool primary = (b.Tag as string) == "primary";
            if (!b.Enabled)
            {
                b.BackColor = Surface; b.ForeColor = Color.FromArgb(150, 156, 163);
                b.FlatAppearance.BorderColor = Line;
                return;
            }
            b.BackColor = primary ? Accent : Color.White;
            b.ForeColor = primary ? Color.White : Ink;
            b.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(196, 202, 209);
            b.FlatAppearance.MouseOverBackColor = primary ? AccentDark : Surface;
            b.FlatAppearance.MouseDownBackColor = primary ? AccentDark : Hover;
        }

        void Tip(Control c, string text) => tips.SetToolTip(c, text);

        static Label Lbl(string s, Color? color = null, float size = 0, bool bold = false)
        {
            var l = new Label { Text = s, AutoSize = true, ForeColor = color ?? Ink, Margin = new Padding(0, 7, 10, 0) };
            if (size > 0 || bold) l.Font = new Font("Segoe UI", size > 0 ? size : 9f, bold ? FontStyle.Bold : FontStyle.Regular);
            return l;
        }

        static FlowLayoutPanel Toolbar() => new FlowLayoutPanel
        {
            // Wraps onto a second line when the XrmToolBox window is narrow, so no button is cut off.
            Dock = DockStyle.Top, Height = 42, WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, AutoScroll = false, Padding = new Padding(0, 4, 0, 4)
        };

        static TextBox SearchBox(string cue, int width = 220)
        {
            var box = new TextBox { Width = width, Margin = new Padding(0, 4, 6, 0) };
            Native.Cue(box, cue);
            return box;
        }

        // Runs apply a moment after the user stops typing.
        static void OnSearch(TextBox box, Action<string> apply)
        {
            var timer = new System.Windows.Forms.Timer { Interval = 220 };
            timer.Tick += (s, e) => { timer.Stop(); if (!box.IsDisposed) apply(box.Text.Trim()); };
            box.TextChanged += (s, e) => { timer.Stop(); timer.Start(); };
            box.KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape && box.Text != "") { box.Clear(); e.SuppressKeyPress = true; } };
            box.Disposed += (s, e) => timer.Dispose();
        }

        static bool Matches(string text, string filter) =>
            filter.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).All(w => (text ?? "").IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);

        internal static DataGridView Grid(params string[] names) => Grid(DataGridViewColumnSortMode.NotSortable, names);

        internal static DataGridView Grid(DataGridViewColumnSortMode sort, params string[] names)
        {
            var g = new DataGridView
            {
                Dock = DockStyle.Fill, BackgroundColor = Color.White, BorderStyle = BorderStyle.None, GridColor = Line,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                RowHeadersVisible = false, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                EnableHeadersVisualStyles = false, ColumnHeadersHeight = 32, ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing,
                ReadOnly = true, AllowUserToResizeRows = false, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single, StandardTab = true
            };
            g.ColumnHeadersDefaultCellStyle.BackColor = Surface;
            g.ColumnHeadersDefaultCellStyle.ForeColor = Muted;
            g.ColumnHeadersDefaultCellStyle.SelectionBackColor = Surface;
            g.ColumnHeadersDefaultCellStyle.Padding = new Padding(4, 0, 0, 0);
            g.DefaultCellStyle.Padding = new Padding(4, 0, 0, 0);
            g.DefaultCellStyle.SelectionBackColor = AccentSoft;
            g.DefaultCellStyle.SelectionForeColor = Ink;
            g.RowTemplate.Height = 28;
            // Wide lists scroll sideways with fixed widths; narrow ones fill the space with only a vertical scroll bar.
            // All columns are added in one go, because adding them one by one re-measures the grid each time.
            bool wide = names.Length > 12;
            if (wide) g.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            else g.ScrollBars = ScrollBars.Vertical;
            g.Columns.AddRange(names.Select(n => (DataGridViewColumn)new DataGridViewTextBoxColumn
            {
                HeaderText = n, MinimumWidth = wide ? 60 : 70, SortMode = sort,
                Width = wide ? Math.Max(80, Math.Min(220, n.Length * 7 + 30)) : 100
            }).ToArray());
            return g;
        }

        // Rows behind a virtual list. Each row is the visible cells followed by an optional payload object.
        internal class GridRows
        {
            public List<object[]> All, Shown;
            public object[] Row(int i) => i >= 0 && i < Shown.Count ? Shown[i] : null;
        }

        static Font bold;

        // A list that stays fast with tens of thousands of rows: cells are produced only when they are drawn.
        internal DataGridView ListGrid(string[] headers, List<object[]> rows, Action<object[], int, DataGridViewCellStyle> style = null, bool sortable = false, float[] weights = null)
        {
            // Columns are complete before any row exists: changing a column of a filled grid re-measures every row.
            var g = Grid(sortable ? DataGridViewColumnSortMode.Programmatic : DataGridViewColumnSortMode.NotSortable, headers);
            var view = new GridRows { All = rows, Shown = rows };
            g.Tag = view;
            g.VirtualMode = true;
            if (weights != null) for (int i = 0; i < weights.Length && i < g.Columns.Count; i++) g.Columns[i].FillWeight = weights[i];
            g.CellValueNeeded += (s, e) => { var r = view.Row(e.RowIndex); if (r != null && e.ColumnIndex < headers.Length && e.ColumnIndex < r.Length) e.Value = r[e.ColumnIndex]; };
            if (style != null) g.CellFormatting += (s, e) => { var r = view.Row(e.RowIndex); if (r != null) style(r, e.ColumnIndex, e.CellStyle); };
            g.CellToolTipTextNeeded += (s, e) =>
            {
                var r = view.Row(e.RowIndex);
                if (r != null && e.ColumnIndex >= 0 && e.ColumnIndex < headers.Length && r[e.ColumnIndex] is string v && v.Length > 30) e.ToolTipText = v;
            };
            if (sortable)
            {
                g.ColumnHeaderMouseClick += (s, e) =>
                {
                    var column = g.Columns[e.ColumnIndex];
                    bool down = column.HeaderCell.SortGlyphDirection == SortOrder.Ascending;
                    foreach (DataGridViewColumn c in g.Columns) c.HeaderCell.SortGlyphDirection = SortOrder.None;
                    column.HeaderCell.SortGlyphDirection = down ? SortOrder.Descending : SortOrder.Ascending;
                    Func<object[], string> key = r => Convert.ToString(r[e.ColumnIndex]);
                    var comparer = new NaturalOrder();
                    view.All = (down ? view.All.OrderByDescending(key, comparer) : view.All.OrderBy(key, comparer)).ToList();
                    view.Shown = view.Shown.Count == view.All.Count ? view.All : (down ? view.Shown.OrderByDescending(key, comparer) : view.Shown.OrderBy(key, comparer)).ToList();
                    g.Invalidate();
                };
            }
            // Row count goes last, once columns and handlers are in place. Callers that change columns afterwards should set widths only.
            g.RowCount = rows.Count;
            return g;
        }

        // Sorts numbers by value and everything else as text.
        class NaturalOrder : IComparer<string>
        {
            public int Compare(string x, string y)
            {
                decimal a, b;
                if (decimal.TryParse(x, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.CurrentCulture, out a)
                    && decimal.TryParse(y, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.CurrentCulture, out b)) return a.CompareTo(b);
                return string.Compare(x, y, StringComparison.CurrentCultureIgnoreCase);
            }
        }

        static void FilterList(DataGridView g, string text)
        {
            var view = (GridRows)g.Tag;
            view.Shown = text == "" ? view.All : view.All.Where(r => Matches(string.Join(" ", r.Take(g.ColumnCount)), text)).ToList();
            g.RowCount = 0;
            g.RowCount = view.Shown.Count;
            g.Invalidate();
        }

        static object[] Selected(DataGridView g) => g.CurrentCell == null ? null : ((GridRows)g.Tag).Row(g.CurrentCell.RowIndex);
        static object Payload(DataGridView g) { var r = Selected(g); return r == null ? null : r[r.Length - 1]; }
        Font Bold => bold ?? (bold = new Font(Font, FontStyle.Bold));

        static void Filter(DataGridView g, string text)
        {
            g.CurrentCell = null;
            foreach (DataGridViewRow r in g.Rows)
                r.Visible = text == "" || Matches(string.Join(" ", r.Cells.Cast<DataGridViewCell>().Select(c => c.Value?.ToString())), text);
        }

        // A one-pixel light border around a control.
        internal static Panel Frame(Control inner)
        {
            var p = new Panel { Dock = DockStyle.Fill, Padding = new Padding(1), BackColor = Line, Margin = new Padding(0) };
            inner.Dock = DockStyle.Fill;
            p.Controls.Add(inner);
            return p;
        }

        // Adds the fill control first and the top controls after it, so they dock top to bottom in the given order.
        void Place(Control fill, params Control[] tops)
        {
            if (fill != null) page.Controls.Add(fill);
            for (int i = tops.Length - 1; i >= 0; i--) if (tops[i] != null) page.Controls.Add(tops[i]);
        }

        Control PageTitle(string title, string subtitle)
        {
            var p = new Panel { Dock = DockStyle.Top, Height = subtitle == null ? 38 : 58 };
            var t = new Label { Text = title, Dock = DockStyle.Top, Height = 32, Font = new Font("Segoe UI", 14f), ForeColor = Ink };
            p.Controls.Add(new Label { Text = subtitle, Dock = DockStyle.Fill, ForeColor = Muted, AutoEllipsis = true });
            p.Controls.Add(t);
            return p;
        }

        Control EmptyState(string title, string text, params Button[] buttons)
        {
            var box = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 3 };
            box.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            box.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 440));
            box.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            box.RowStyles.Add(new RowStyle(SizeType.Percent, 35));
            box.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            box.RowStyles.Add(new RowStyle(SizeType.Percent, 65));
            var inner = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
            inner.Controls.Add(Lbl(title, Ink, 12f));
            var body = new Label { Text = text, ForeColor = Muted, MaximumSize = new Size(430, 0), AutoSize = true, Margin = new Padding(0, 6, 0, 12) };
            inner.Controls.Add(body);
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            row.Controls.AddRange(buttons);
            inner.Controls.Add(row);
            box.Controls.Add(inner, 1, 1);
            return box;
        }

        void NavHeading(string text)
        {
            nav.Controls.Add(new Label
            {
                Text = text, ForeColor = Muted, Font = new Font("Segoe UI", 7.5f, FontStyle.Bold), AutoSize = false,
                Width = 182, Height = 24, TextAlign = ContentAlignment.BottomLeft, Padding = new Padding(8, 0, 0, 3), Margin = new Padding(0, 4, 0, 2)
            });
        }

        void NavEntry(string key)
        {
            var item = new NavItem { Key = key, Caption = key, Width = 182 };
            item.Click += (s, e) => Safe(() => ShowPage(key));
            navItems.Add(item);
            nav.Controls.Add(item);
        }

        void Safe(Action a)
        {
            try { a(); }
            catch (Exception ex) { Error(ex); }
        }

        void Error(Exception e)
        {
            var message = e.Message;
            var root = e.GetBaseException();
            if (root != e && !message.Contains(root.Message)) message += Environment.NewLine + Environment.NewLine + root.Message;
            status.Text = e.Message;
            ui.Warn(message);
        }

        void Later(Action a)
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke((Action)(() => { if (!IsDisposed) Safe(a); }));
        }

        // ---------- shared state ----------

        string Org => ConnectionDetail?.OrganizationFriendlyName ?? "the connected environment";
        string FileLabel(Source s) => Path.GetFileName(s.Path) + (s.Path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? "" : "  ›  " + s.Sheet);
        string TableLabel(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            var t = tables?.FirstOrDefault(x => x.Name == name);
            return t == null || t.Display == name ? name : t.Display + " (" + name + ")";
        }

        void Changed()
        {
            dirty = true;
            plan = null;
            UpdateChrome();
        }

        void UpdateChrome()
        {
            projectName.Text = (path == null ? "Untitled migration" : Path.GetFileName(path)) + (dirty ? "  •" : "");
            tips.SetToolTip(projectName, path ?? "Not saved yet");
            saveButton.Enabled = project.Sources.Count > 0;

            bool connected = Service != null;
            connectionDot.ForeColor = db != null ? Good : connected ? Caution : Color.FromArgb(160, 166, 173);
            connectionText.Text = db != null ? Org + "  ·  " + tables.Length + " tables" : connected ? Org + "  ·  tables not loaded" : "Not connected";
            connectButton.Text = !connected ? "Connect" : db == null ? "Load tables" : "Reload tables";
            Tip(connectButton, !connected ? "Choose a Dataverse connection in XrmToolBox." : "Read the table list and field definitions again.");

            int columns = project.Sources.Sum(s => files.ContainsKey(s) ? files[s].Headers.Length : 0),
                mapped = project.Sources.Sum(s => files.ContainsKey(s) ? files[s].Headers.Count(h => s.Columns.Any(c => c.Header == h && c.Field != "")) : 0);
            int lookups = project.Sources.Sum(s => s.Columns.Count(c => c.Target != "" && !Planner.IsSpecial(c.Field)));
            foreach (var n in navItems)
            {
                n.Selected = n.Key == section;
                n.BadgeColor = Muted;
                switch (n.Key)
                {
                    case Pages.Files: n.Badge = project.Sources.Count == 0 ? "" : project.Sources.Count.ToString(); break;
                    case Pages.Mapping: n.Badge = columns == 0 ? "" : mapped + "/" + columns; break;
                    case Pages.Relations: n.Badge = lookups == 0 ? "" : lookups.ToString(); break;
                    case Pages.Check:
                        n.Badge = plan == null ? "" : plan.Errors.Count > 0 ? plan.Errors.Count + (plan.Errors.Count == 1 ? " issue" : " issues") : "Ready";
                        n.BadgeColor = plan == null ? Muted : plan.Errors.Count > 0 ? Bad : Good; break;
                    case Pages.Run: n.Badge = plan != null && plan.Errors.Count == 0 ? plan.Changes.Count().ToString() : ""; break;
                    case Pages.History: lock (history) n.Badge = history.Count == 0 ? "" : history.Count.ToString(); break;
                    default: n.Badge = ""; break;
                }
                n.Invalidate();
            }
        }

        public override void UpdateConnection(IOrganizationService service, ConnectionDetail detail, string name, object parameter)
        {
            base.UpdateConnection(service, detail, name, parameter);
            connection++;
            token?.Cancel();
            db = null; tables = null; plan = null; records = null;
            if (!busy) ShowPage(section);
            status.Text = service == null ? "Disconnected." : "Connected to " + Org + ". Loading tables…";
            UpdateChrome();
            if (service != null) Later(() => { if (!busy && db == null && Service != null) LoadTables(); });
        }

        public override void ClosingPlugin(PluginCloseInfo info)
        {
            if (busy && !ui.Confirm("A task is still running. Stop it and close?")) { info.Cancel = true; return; }
            if (!busy && dirty && project.Sources.Count > 0 && !ui.Confirm("Your mapping changes are not saved. Close anyway?")) { info.Cancel = true; return; }
            token?.Cancel();
            base.ClosingPlugin(info);
        }

        // Runs work off the UI thread. finish runs on the UI thread only if the connection did not change meanwhile.
        async void Work(Action<CancellationToken, Action<string>> run, Action finish, bool pausable = false)
        {
            if (busy) { status.Text = "Please wait for the current task to finish."; return; }
            busy = true;
            int version = connection, op = ++operation;
            main.Enabled = false;
            gate.Set();
            pauseButton.Text = "Pause";
            pauseButton.Visible = pausable;
            runControls.Visible = true;
            token = new CancellationTokenSource();
            var cancel = token.Token;
            IProgress<string> log = new Progress<string>(s => { if (!IsDisposed && busy && op == operation && connection == version) status.Text = s; });
            bool ok = false;
            var previous = status.Text;
            try
            {
                status.Text = "Working…";
                await Task.Run(() => run(cancel, s => { gate.Wait(cancel); log.Report(s); }), cancel);
                cancel.ThrowIfCancellationRequested();
                ok = !IsDisposed && version == connection;
            }
            catch (OperationCanceledException) { if (!IsDisposed) status.Text = "Stopped."; }
            catch (Exception ex) { if (!IsDisposed) Error(ex); }
            finally
            {
                token.Dispose(); token = null; busy = false; operation++;
                if (!IsDisposed)
                {
                    main.Enabled = true;
                    runControls.Visible = false;
                    if (connection != version) { db = null; tables = null; plan = null; records = null; ShowPage(section); }
                }
            }
            if (ok)
            {
                // Put back the message from before; finish replaces it when it has news of its own.
                status.Text = previous;
                Safe(finish);
                UpdateChrome();
            }
        }

        // ---------- connection ----------

        void Connect()
        {
            if (Service == null) { status.Text = "Choose a connection in the XrmToolBox window."; ExecuteMethod(LoadTables); }
            else LoadTables();
        }

        void LoadTables()
        {
            if (Service == null) { ui.Warn("Connect to a Dataverse environment first."); return; }
            var store = new Dataverse(Service);
            var needed = project.Sources.Select(s => s.Table).Where(t => !string.IsNullOrEmpty(t)).Distinct().ToList();
            TableInfo[] list = null;
            db = null; tables = null; plan = null; records = null;
            UpdateChrome();
            Work((ct, p) =>
            {
                try
                {
                    p("Reading the table list from " + Org + "…");
                    list = store.Tables();
                    if (list == null || list.Length == 0) throw new Exception("The environment returned no tables. Check that your user can read table definitions.");
                    foreach (var t in needed)
                    {
                        ct.ThrowIfCancellationRequested();
                        p("Reading fields for " + t + "…");
                        store.Schema(t);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { throw new Exception("Could not load tables from " + Org + ".", ex); }
            }, () =>
            {
                db = store; tables = list;
                ShowPage(section);
                status.Text = list.Length + " tables loaded from " + Org + "." +
                    (project.Sources.Any(s => s.Table == "") ? " Choose a table for each file on the Files page." : "");
            });
        }

        // ---------- project ----------

        void Save()
        {
            var file = ui.SaveFile("Migration project|*.dms.xml", path != null ? Path.GetFileName(path) : "Migration.dms.xml", "Save project");
            if (file == null) return;
            project.Save(file);
            path = file; dirty = false;
            Remember(file);
            UpdateChrome();
            status.Text = "Saved " + file;
        }

        void Open() => Open(null);

        void Open(string file)
        {
            if (dirty && project.Sources.Count > 0 && !ui.Confirm("Your current mapping is not saved. Open another project anyway?")) return;
            file = file ?? ui.OpenFile("Migration project|*.dms.xml;*.xml", "Open project");
            if (file == null) return;
            var loaded = Project.Load(file);
            foreach (var s in loaded.Sources)
            {
                if (!Path.IsPathRooted(s.Path)) s.Path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file), s.Path));
                if (new Uri(s.Path).IsUnc) throw new Exception("This project points to a network path. Copy the files locally and update the project.");
                if (s.Table == null) s.Table = "";
            }
            var missing = loaded.Sources.Where(s => !File.Exists(s.Path)).Select(s => s.Path).ToList();
            if (missing.Count > 0) throw new Exception("These files were not found:\n" + string.Join("\n", missing));
            if (!ui.Confirm("The project reads these files:\n\n" + string.Join("\n", loaded.Sources.Select(s => s.Path).Distinct()) + "\n\nContinue?")) return;
            Dictionary<Source, SheetData> data = null;
            var store = db;
            Work((ct, p) =>
            {
                data = new Dictionary<Source, SheetData>();
                foreach (var s in loaded.Sources)
                {
                    ct.ThrowIfCancellationRequested();
                    p("Reading " + Path.GetFileName(s.Path) + "…");
                    data[s] = Input.Load(s);
                    s.ApplyEdits(data[s]);
                    if (store != null && s.Table != "") store.Schema(s.Table);
                }
            }, () =>
            {
                files = data; project = loaded; active = loaded.Sources.FirstOrDefault();
                path = file; dirty = false; plan = null; records = null;
                Remember(file);
                ShowPage(Pages.Files);
                status.Text = "Opened " + Path.GetFileName(file) + ": " + data.Count + " files, " + data.Values.Sum(d => d.Rows.Count) + " rows.";
            });
        }

        // ---------- navigation ----------

        void ShowPage(string key)
        {
            if (rendering || IsDisposed) return;
            rendering = true;
            section = key;
            page.SuspendLayout();
            try
            {
                while (page.Controls.Count > 0) page.Controls[0].Dispose();
                switch (key)
                {
                    case Pages.Files: FilesPage(); break;
                    case Pages.Mapping: MappingPage(); break;
                    case Pages.Relations: LookupsPage(); break;
                    case Pages.Check: CheckPage(); break;
                    case Pages.Run: RunPage(); break;
                    case Pages.History: HistoryPage(); break;
                    case Pages.Download: DownloadPage(); break;
                    case Pages.Browse: BrowsePage(); break;
                    case Pages.Copy: CopyPage(); break;
                }
            }
            finally
            {
                page.ResumeLayout(true);
                rendering = false;
            }
            UpdateChrome();
        }

        // Explains what is missing before the mapping pages can be used, or returns null.
        Control Blocked(string title, string subtitle)
        {
            if (project.Sources.Count == 0)
                return Wrap(title, subtitle, EmptyState("No files yet", "Add an Excel workbook or CSV file on the Files page first.", Btn("Go to Files", () => ShowPage(Pages.Files), true)));
            if (db == null)
                return Wrap(title, subtitle, EmptyState(Service == null ? "Not connected" : "Tables not loaded",
                    "Field names and types come from Dataverse. Connect and load tables to continue.", Btn(Service == null ? "Connect" : "Load tables", Connect, true)));
            var open = project.Sources.FirstOrDefault(s => s.Table == "");
            if (open != null)
                return Wrap(title, subtitle, EmptyState("Choose a table for " + Path.GetFileName(open.Path),
                    "Every file needs a destination table before its columns can be mapped.", Btn("Choose table…", () => { active = open; ChooseTable(open); }, true)));
            return null;
        }

        Control Wrap(string title, string subtitle, Control body)
        {
            var p = new Panel { Dock = DockStyle.Fill };
            p.Controls.Add(body);
            p.Controls.Add(PageTitle(title, subtitle));
            return p;
        }

        // ---------- Files page ----------

        void FilesPage()
        {
            var title = PageTitle("Files", "Each worksheet or CSV file is one source. Pick the Dataverse table it should go to.");
            var add = Btn("Add Excel or CSV…", AddFile, true);
            if (project.Sources.Count == 0)
            {
                var recent = RecentProjects();
                var empty = EmptyState("Add your first file",
                    "Choose an .xlsx workbook or a UTF-8 .csv file. The first row must hold the column names. Nothing is written to Dataverse until you confirm on the Run page.",
                    add, Btn("Open project…", Open));
                if (recent.Count > 0)
                {
                    var inner = (FlowLayoutPanel)((TableLayoutPanel)empty).GetControlFromPosition(1, 1);
                    var heading = Lbl("Recent projects", Muted, 8.5f, true); heading.Margin = new Padding(0, 22, 0, 4);
                    inner.Controls.Add(heading);
                    foreach (var r in recent)
                    {
                        var file = r;
                        var link = new LinkLabel { Text = Path.GetFileName(file), AutoSize = true, LinkColor = Accent, ActiveLinkColor = AccentDark, Margin = new Padding(0, 3, 0, 3) };
                        link.LinkClicked += (o, e) => Safe(() => Open(file));
                        Tip(link, file);
                        inner.Controls.Add(link);
                    }
                }
                Place(empty, title);
                return;
            }
            if (active == null || !project.Sources.Contains(active)) active = project.Sources[0];
            int index = project.Sources.IndexOf(active);

            var bar = Toolbar();
            var table = Btn(active.Table == "" ? "Choose table…" : "Change table…", () => ChooseTable(active));
            table.Enabled = tables != null;
            Tip(table, tables == null ? "Connect and load tables first." : "Pick the Dataverse table for the selected file.");
            var replace = Btn("Replace file…", Replace);
            Tip(replace, "Point this source at another file with the same column headers.");
            var reload = Btn("Reload", Reload);
            Tip(reload, "Read all files again after editing them in Excel.");
            var up = Btn("Move up", () => MoveSource(-1)); up.Enabled = index > 0;
            var down = Btn("Move down", () => MoveSource(1)); down.Enabled = index < project.Sources.Count - 1;
            Tip(up, "Order decides which file is written first when there is no lookup dependency.");
            var remove = Btn("Remove", Remove);
            var edits = Btn("Edits (" + active.Edits.Count + ")…", () =>
            {
                if (!ui.Confirm(active.Edits.Count + " values in " + FileLabel(active) + " were changed by hand. Remove these edits and read the file again?")) return;
                active.Edits.Clear(); dirty = true; plan = null;
                Reload();
            });
            edits.Visible = active.Edits.Count > 0;
            Tip(edits, "Values changed by hand are shown in orange. They are kept in the project and applied each time the file is read.");
            var again = Btn("Reload and check", () => Reload(ValidateAll));
            again.Enabled = db != null && project.Sources.All(x => x.Table != "");
            Tip(again, "Read every file again and run Check. Use it when you get new versions of the same files.");
            bar.Controls.AddRange(new Control[] { add, table, replace, reload, again, up, down, remove, edits });

            var list = Grid("File", "Worksheet", "Dataverse table", "Rows", "Columns", "Mapped");
            list.Columns[3].FillWeight = 40; list.Columns[4].FillWeight = 45; list.Columns[5].FillWeight = 50;
            foreach (var s in project.Sources)
            {
                int i = list.Rows.Add(Path.GetFileName(s.Path), s.Path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? "—" : s.Sheet,
                    s.Table == "" ? "Not chosen" : TableLabel(s.Table), files[s].Rows.Count.ToString("N0"), files[s].Headers.Length,
                    files[s].Headers.Count(h => s.Columns.Any(c => c.Header == h && c.Field != "")) + " of " + files[s].Headers.Length);
                list.Rows[i].Tag = s;
                list[0, i].ToolTipText = s.Path;
                if (s.Table == "") list[2, i].Style.ForeColor = Caution;
            }
            list.CurrentCell = list[0, index];
            list.SelectionChanged += (o, e) =>
            {
                var picked = list.CurrentRow?.Tag as Source;
                if (rendering || picked == null || picked == active) return;
                active = picked; records = null;
                Later(() => ShowPage(Pages.Files));
            };
            list.CellDoubleClick += (o, e) => { if (e.RowIndex >= 0) Later(() => ShowPage(Pages.Mapping)); };
            int listHeight = Math.Min(6, project.Sources.Count) * 28 + 36;

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(0) };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, listHeight + 2));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 14));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.Controls.Add(Frame(list), 0, 0);
            layout.Controls.Add(Preview(active), 0, 2);
            Place(layout, title, bar);
        }

        Control Preview(Source s)
        {
            var data = files[s];
            var box = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0) };

            var head = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 34, WrapContents = false };
            head.Controls.Add(Lbl(FileLabel(s), Ink, 10.5f, true));
            head.Controls.Add(Lbl(data.Rows.Count.ToString("N0") + (data.Rows.Count == 1 ? " row" : " rows") + "  ·  " + data.Headers.Length + " columns", Muted));
            head.Controls.Add(Lbl(s.Table == "" ? "No table chosen yet" : "→  " + TableLabel(s.Table), s.Table == "" ? Caution : Muted));

            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 36, WrapContents = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink };
            var search = SearchBox("Filter rows", 240);
            var toggle = Btn(showRecords ? "Hide current records" : "Show current records", () =>
            {
                showRecords = !showRecords;
                recordsRequested = null;
                ShowPage(Pages.Files);
            });
            toggle.Enabled = db != null && s.Table != "";
            Tip(toggle, toggle.Enabled ? "Show the first 50 records that already exist in " + s.Table + ", next to your file."
                : "Connect and choose a table to see the records that already exist.");
            var note = Lbl("", Muted);
            bar.Controls.AddRange(new Control[] { Lbl("Search", Muted), search, toggle, note, Lbl("Double-click a row to edit it.", Muted) });

            var rowsList = data.Rows.Select(r => new object[] { r.Number }.Concat(data.Headers.Select(h => (object)r.Values[h])).Concat(new object[] { r }).ToArray()).ToList();
            var edited = new HashSet<string>(s.Edits.Select(e => e.Row + "|" + e.Header));
            var grid = ListGrid(new[] { "Row" }.Concat(data.Headers).ToArray(), rowsList, (r, column, style) =>
            {
                if (column == 0) style.ForeColor = Muted;
                else if (edited.Count > 0 && edited.Contains(r[0] + "|" + data.Headers[column - 1])) { style.ForeColor = style.SelectionForeColor = Caution; style.Font = Bold; }
            }, true, new[] { 30f });
            grid.CellDoubleClick += (o, e) =>
            {
                if (e.RowIndex < 0 || !(Payload(grid) is Row picked)) return;
                var others = ((GridRows)grid.Tag).Shown.Select(x => (Row)x[x.Length - 1]).Where(x => x != picked).ToList();
                Safe(() => EditRows(s, picked, others));
            };
            OnSearch(search, text =>
            {
                FilterList(grid, text);
                note.Text = text == "" ? "" : ((GridRows)grid.Tag).Shown.Count.ToString("N0") + " of " + data.Rows.Count.ToString("N0") + " rows match";
            });
            var gridBox = Frame(grid);

            if (!(showRecords && toggle.Enabled))
            {
                box.Controls.Add(gridBox); box.Controls.Add(bar); box.Controls.Add(head);
                return box;
            }

            var split = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 3, ColumnCount = 1 };
            split.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            split.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            split.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            split.Controls.Add(gridBox, 0, 0);
            var fields = RecordFields(s);
            var wanted = new RecordSet { Table = s.Table, Fields = fields };
            var caption = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0) };
            caption.Controls.Add(Lbl("Already in Dataverse", Ink, 0, true));
            var captionText = Lbl(records != null && records.Key == wanted.Key
                ? (records.Error != null ? "Could not read records from " + s.Table : records.Rows.Count == 0 ? "No records in " + s.Table
                    : "First " + records.Rows.Count + " records in " + s.Table + (s.Columns.Any(c => c.Field != "") ? ", with the fields you mapped" : ", common fields until you map columns"))
                : "Loading…", Muted);
            if (records != null && records.Key == wanted.Key)
            {
                var refresh = Btn("Refresh", () => { records = null; recordsRequested = null; ShowPage(Pages.Files); });
                var full = Btn("View all records…", () => OpenBrowse(s.Table, wanted.Fields));
                Tip(full, "Open Browse records: every record, any column, and the files attached to them.");
                foreach (var b in new[] { refresh, full }) { b.MinimumSize = new Size(0, 24); b.Margin = new Padding(0, 3, 6, 0); }
                caption.Controls.Add(refresh);
                caption.Controls.Add(full);
                Tip(captionText, captionText.Text);
            }
            caption.Controls.Add(captionText);
            split.Controls.Add(caption, 0, 1);
            var current = new Panel { Dock = DockStyle.Fill, BackColor = Color.White };
            if (records != null && records.Key == wanted.Key && records.Error != null)
            {
                var message = new Label { Dock = DockStyle.Fill, Text = records.Error, ForeColor = Bad, Padding = new Padding(8) };
                current.Controls.Add(message);
            }
            else if (records != null && records.Key == wanted.Key)
            {
                var g = Grid(records.Headers);
                foreach (var r in records.Rows) g.Rows.Add(r);
                current.Controls.Add(g);
            }
            else if (recordsRequested != wanted.Key) { recordsRequested = wanted.Key; Later(() => LoadRecords(wanted)); }
            split.Controls.Add(Frame(current), 0, 2);
            box.Controls.Add(split); box.Controls.Add(bar); box.Controls.Add(head);
            return box;
        }

        string[] RecordFields(Source s)
        {
            var t = db.Cached(s.Table) ?? db.Schema(s.Table);
            var mapped = s.Columns.Where(c => c.Field != "" && t.Fields.ContainsKey(c.Field)).Select(c => c.Field);
            var chosen = new[] { t.Id }.Concat(mapped).Distinct().ToList();
            if (chosen.Count == 1)
                chosen.AddRange(t.Fields.Values.Where(f => f.Name != t.Id).OrderBy(f => !f.Required).ThenBy(f => f.Display).Take(8).Select(f => f.Name));
            return chosen.ToArray();
        }

        void LoadRecords(RecordSet wanted)
        {
            var store = db;
            if (store == null || !showRecords) return;
            List<string[]> rows = null;
            string failure = null;
            Work((ct, p) =>
            {
                p("Reading current records from " + wanted.Table + "…");
                try { rows = store.Records(wanted.Table, wanted.Fields, 50, ct, p); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { failure = ex.GetBaseException().Message; }
            }, () =>
            {
                var t = store.Schema(wanted.Table);
                wanted.Headers = wanted.Fields.Select(f => f == t.Id ? "ID" : t.Fields[f].Display).ToArray();
                wanted.Rows = rows ?? new List<string[]>();
                wanted.Error = failure;
                records = wanted;
                if (section == Pages.Files) ShowPage(Pages.Files);
                if (failure != null) status.Text = "Could not read records from " + wanted.Table + ".";
            });
        }

        void AddFile()
        {
            var file = ui.OpenFile("Excel or CSV|*.xlsx;*.csv|Excel workbook|*.xlsx|CSV file|*.csv", "Add an Excel or CSV file");
            if (file == null) return;
            var sheets = Input.Names(file);
            if (sheets.Length == 0) throw new Exception(Path.GetFileName(file) + " has no visible worksheets.");
            var sheet = sheets.Length == 1 ? sheets[0]
                : ui.Pick("Choose a worksheet from " + Path.GetFileName(file), new[] { "Worksheet" }, sheets.Select(n => new PickItem(n, n)).ToList(), null);
            if (sheet == null) return;
            if (project.Sources.Any(x => string.Equals(x.Path, file, StringComparison.OrdinalIgnoreCase) && x.Sheet == sheet)
                && !ui.Confirm(Path.GetFileName(file) + " › " + sheet + " is already in this project. Add it again?")) return;
            var source = new Source { Path = file, Sheet = sheet, Table = "" };
            SheetData data = null;
            Work((ct, p) => { p("Reading " + Path.GetFileName(file) + "…"); data = Input.Load(source); }, () =>
            {
                source.Columns = data.Headers.Select(h => new Column { Header = h }).ToList();
                project.Sources.Add(source);
                files[source] = data;
                active = source; records = null;
                Changed();
                ShowPage(Pages.Files);
                status.Text = FileLabel(source) + ": " + data.Rows.Count.ToString("N0") + " rows, " + data.Headers.Length + " columns." +
                    (tables == null ? " Connect to choose its table." : "");
                if (tables != null) Later(() => ChooseTable(source));
            });
        }

        string Guess(Source s)
        {
            Func<string, string> norm = x => new string((x ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            foreach (var name in new[] { s.Sheet, Path.GetFileNameWithoutExtension(s.Path) })
            {
                var n = norm(name);
                if (n == "" || n == "csv" || n.StartsWith("sheet")) continue;
                var hit = tables.FirstOrDefault(t => norm(t.Name) == n) ?? tables.FirstOrDefault(t => norm(t.Label) == n)
                    ?? tables.FirstOrDefault(t => norm(t.Name) + "s" == n || norm(t.Label) + "s" == n || norm(t.Name) + "es" == n);
                if (hit != null) return hit.Name;
            }
            return null;
        }

        void ChooseTable(Source s)
        {
            if (s == null) return;
            if (tables == null) { ui.Info("Connect and load tables first."); return; }
            var pick = ui.Pick("Dataverse table for " + FileLabel(s), new[] { "Display name", "Logical name" },
                tables.Select(t => new PickItem(t.Name, t.Display, t.Name)).ToList(), s.Table != "" ? s.Table : Guess(s));
            if (pick == null || pick == s.Table) return;
            if (s.Columns.Any(c => c.Field != "") && !ui.Confirm("Changing the table clears the field mapping for " + FileLabel(s) + ". Continue?")) return;
            var store = db;
            var headers = s.Columns.Select(c => Norm(c.Header)).ToList();
            Work((ct, p) =>
            {
                p("Reading fields for " + pick + "…");
                var t = store.Schema(pick);
                // Also read the related tables of lookups the headers name, so Auto map can fill in how they match.
                foreach (var f in t.Fields.Values.Where(f => f.Targets.Length == 1 && (headers.Contains(Norm(f.Name)) || headers.Contains(Norm(f.Label)))).Take(20))
                {
                    ct.ThrowIfCancellationRequested();
                    store.Schema(f.Targets[0]);
                }
            }, () =>
            {
                s.Table = pick;
                s.Columns = s.Columns.GroupBy(c => c.Header).Select(g => g.First()).ToList();
                foreach (var c in s.Columns) { c.Field = c.Target = c.Match = ""; c.Key = c.Later = false; c.Missing = "Use source"; }
                int count = AutoMap(s);
                var key = SuggestKey(s);
                active = s; records = null;
                Changed();
                ShowPage(section == Pages.Download ? Pages.Files : section);
                status.Text = FileLabel(s) + " → " + pick + ". " + count + " of " + s.Columns.Count + " columns matched by name." +
                    (key != null ? " Duplicates are found by " + key.Header + "." : "") + " Review them on Field mapping.";
            });
        }

        // Maps columns whose header equals a field's logical or display name. Returns how many were mapped.
        int AutoMap(Source s)
        {
            if (db == null || s.Table == "") return 0;
            Func<string, string> norm = x => new string((x ?? "").Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            var t = db.Schema(s.Table);
            int count = 0;
            foreach (var c in s.Columns.Where(c => c.Field == ""))
            {
                var hits = t.Fields.Values.Where(f => norm(f.Name) == norm(c.Header) || norm(f.Label) == norm(c.Header)).ToList();
                if (hits.Count != 1 || s.Columns.Any(x => x.Field == hits[0].Name)) continue;
                c.Field = hits[0].Name; count++;
                if (hits[0].Name == t.Id) c.Key = true;
                if (hits[0].Targets.Length == 1)
                {
                    c.Target = hits[0].Targets[0];
                    var related = db.Cached(c.Target);
                    if (related != null) c.Match = related.Id;
                }
            }
            return count;
        }

        void MoveSource(int dir)
        {
            int i = project.Sources.IndexOf(active);
            if (i < 0 || i + dir < 0 || i + dir >= project.Sources.Count) return;
            project.Sources.RemoveAt(i);
            project.Sources.Insert(i + dir, active);
            Changed();
            ShowPage(Pages.Files);
        }

        void Remove()
        {
            if (active == null || !ui.Confirm("Remove " + FileLabel(active) + " and its mapping from this project? The file itself is not deleted.")) return;
            files.Remove(active);
            project.Sources.Remove(active);
            active = project.Sources.FirstOrDefault(); records = null;
            Changed();
            ShowPage(Pages.Files);
        }

        void Reload() => Reload(null);

        void Reload(Action after)
        {
            var sources = project.Sources.ToList();
            Dictionary<Source, SheetData> fresh = null;
            Work((ct, p) =>
            {
                fresh = new Dictionary<Source, SheetData>();
                foreach (var s in sources) { ct.ThrowIfCancellationRequested(); p("Reading " + Path.GetFileName(s.Path) + "…"); fresh[s] = Input.Load(s); s.ApplyEdits(fresh[s]); }
            }, () =>
            {
                var changed = sources.Where(s => !fresh[s].Headers.SequenceEqual(files[s].Headers)).ToList();
                if (changed.Count > 0)
                    throw new Exception("Column headers changed in " + string.Join(", ", changed.Select(FileLabel)) +
                        ". Remove that file and add it again so the mapping matches the new columns.");
                files = fresh; plan = null;
                ShowPage(section);
                status.Text = "Reloaded " + sources.Count + " files: " + fresh.Values.Sum(d => d.Rows.Count).ToString("N0") + " rows. Run Check again.";
                if (after != null) Later(after);
            });
        }

        void Replace()
        {
            if (active == null) return;
            var file = ui.OpenFile("Excel or CSV|*.xlsx;*.csv", "Replace " + Path.GetFileName(active.Path));
            if (file == null) return;
            var sheets = Input.Names(file);
            var sheet = sheets.Length == 1 ? sheets[0]
                : ui.Pick("Choose a worksheet", new[] { "Worksheet" }, sheets.Select(n => new PickItem(n, n)).ToList(), active.Sheet);
            if (sheet == null) return;
            var data = Input.Load(new Source { Path = file, Sheet = sheet });
            if (!data.Headers.SequenceEqual(files[active].Headers))
                throw new Exception("The new file has different column headers. Add it as a new file instead.");
            active.Path = file; active.Sheet = sheet; files[active] = data;
            active.Edits.Clear();
            Changed();
            ShowPage(Pages.Files);
            status.Text = "Replaced with " + FileLabel(active) + ": " + data.Rows.Count.ToString("N0") + " rows.";
        }
    }

    // A left navigation entry: caption, a small count on the right, and a highlight for the current page.
    class NavItem : Control
    {
        public string Key, Caption, Badge = "";
        public bool Selected;
        public Color BadgeColor = Workspace.Muted;
        bool hover;

        public NavItem()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Height = 34; Margin = new Padding(0, 1, 0, 1); Cursor = Cursors.Hand; TabStop = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var back = Selected ? Workspace.AccentSoft : hover ? Workspace.Hover : Parent?.BackColor ?? Workspace.Surface;
            using (var b = new SolidBrush(back)) g.FillRectangle(b, ClientRectangle);
            if (Selected) using (var b = new SolidBrush(Workspace.Accent)) g.FillRectangle(b, 0, 6, 3, Height - 12);
            var font = Selected ? new Font(Font, FontStyle.Bold) : Font;
            var color = Selected ? Workspace.Accent : Workspace.Ink;
            TextRenderer.DrawText(g, Caption, font, new Rectangle(14, 0, Width - 70, Height), color, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            if (!string.IsNullOrEmpty(Badge))
                TextRenderer.DrawText(g, Badge, Font, new Rectangle(Width - 92, 0, 84, Height), BadgeColor, TextFormatFlags.VerticalCenter | TextFormatFlags.Right);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, new Rectangle(2, 2, Width - 4, Height - 4));
            if (Selected) font.Dispose();
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override void OnMouseDown(MouseEventArgs e) { Focus(); base.OnMouseDown(e); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) { OnClick(EventArgs.Empty); e.Handled = true; }
            base.OnKeyDown(e);
        }
    }
}
