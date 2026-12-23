using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MigrationStudio
{
    // One value in the Edit row dialog.
    public class EditField
    {
        public string Key, Label, Hint, Value;
        public string[] Choices = new string[0];
        // Opens a list of Dataverse records and returns the value to use, or null.
        public Func<string> Lookup;
    }

    public class EditResult
    {
        public Dictionary<string, string> Changes = new Dictionary<string, string>();
        public bool ApplyToAll;
    }

    public class PickItem
    {
        public string Key;
        public string[] Cells;
        public PickItem(string key, params string[] cells) { Key = key; Cells = cells; }
    }

    // Every dialog the workspace opens goes through this interface.
    public interface IUi
    {
        string OpenFile(string filter, string title);
        string SaveFile(string filter, string fileName, string title);
        bool Confirm(string text);
        void Info(string text);
        void Warn(string text);
        string Pick(string title, string[] columns, IList<PickItem> items, string selected);
        void Open(string path);
        string PickFolder(string title);
        // Asks for a line or a block of text. Returns null when cancelled.
        string AskText(string title, string prompt, string initial, bool multiline);
        // Returns the chosen keys in display order, or null when cancelled.
        List<string> ChooseColumns(string title, IList<PickItem> items, IList<string> shown, IList<string> locked);
        // Edits the values of one row. others is how many more rows the change can also be applied to.
        EditResult EditRow(string title, IList<EditField> fields, int others);
    }

    class WindowsUi : IUi
    {
        const string Title = "Dataverse Migration Studio";
        readonly Control owner;
        public WindowsUi(Control owner) { this.owner = owner; }

        public string OpenFile(string filter, string title)
        {
            using (var d = new OpenFileDialog { Filter = filter, Title = title, RestoreDirectory = true })
                return d.ShowDialog(owner) == DialogResult.OK ? d.FileName : null;
        }
        public string SaveFile(string filter, string fileName, string title)
        {
            using (var d = new SaveFileDialog { Filter = filter, FileName = fileName, Title = title, OverwritePrompt = true, RestoreDirectory = true })
                return d.ShowDialog(owner) == DialogResult.OK ? d.FileName : null;
        }
        public bool Confirm(string text) =>
            MessageBox.Show(owner, text, Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        public void Info(string text) => MessageBox.Show(owner, text, Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
        public void Warn(string text) => MessageBox.Show(owner, text, Title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        public string Pick(string title, string[] columns, IList<PickItem> items, string selected)
        {
            using (var d = new PickerDialog(title, columns, items, selected) { Font = owner.Font })
                return d.ShowDialog(owner) == DialogResult.OK ? d.Result : null;
        }
        public void Open(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        public EditResult EditRow(string title, IList<EditField> fields, int others)
        {
            using (var form = new Form
            {
                Text = title, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(640, Math.Min(620, 130 + fields.Count * 54)),
                MinimizeBox = false, MaximizeBox = true, ShowIcon = false, ShowInTaskbar = false, BackColor = Color.White, Font = owner.Font, MinimumSize = new Size(520, 260)
            })
            {
                var table = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, Padding = new Padding(14, 10, 14, 6) };
                table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
                table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                var editors = new Dictionary<string, Control>();
                foreach (var f in fields)
                {
                    var label = new Label { Text = f.Label + (string.IsNullOrEmpty(f.Hint) ? "" : "\n" + f.Hint), AutoSize = true, MaximumSize = new Size(220, 0), Margin = new Padding(0, 6, 8, 8), ForeColor = Workspace.Ink };
                    Control editor;
                    if (f.Lookup != null)
                    {
                        var box = new TextBox { Text = f.Value ?? "", Width = 270, Anchor = AnchorStyles.Left | AnchorStyles.Right };
                        var pick = new Button { Text = "Choose…", Width = 84, Height = 26, Margin = new Padding(6, 0, 0, 0) };
                        var field = f;
                        pick.Click += (o, e) => { var value = field.Lookup(); if (value != null) box.Text = value; };
                        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 3, 0, 6) };
                        row.Controls.AddRange(new Control[] { box, pick });
                        editors[f.Key] = box;
                        editor = row;
                    }
                    else if (f.Choices.Length > 0)
                    {
                        var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Width = 360, Margin = new Padding(0, 3, 0, 6), AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems };
                        combo.Items.Add("");
                        combo.Items.AddRange(f.Choices);
                        combo.Text = f.Value ?? "";
                        editors[f.Key] = combo;
                        editor = combo;
                    }
                    else
                    {
                        var box = new TextBox { Text = f.Value ?? "", Width = 360, Margin = new Padding(0, 3, 0, 6) };
                        editors[f.Key] = box;
                        editor = box;
                    }
                    table.Controls.Add(label);
                    table.Controls.Add(editor);
                    label.Tag = editor;
                }
                var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
                scroll.Controls.Add(table);
                var find = new TextBox { Width = 300, Margin = new Padding(0, 2, 0, 0) };
                Native.Cue(find, "Find a column");
                find.TextChanged += (o, e) =>
                {
                    var words = find.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    table.SuspendLayout();
                    foreach (var label in table.Controls.OfType<Label>())
                    {
                        var show = words.All(w => label.Text.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
                        label.Visible = show; ((Control)label.Tag).Visible = show;
                    }
                    table.ResumeLayout();
                };
                var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(14, 8, 14, 0), Visible = fields.Count > 8 };
                top.Controls.Add(find);
                var all = new CheckBox { Text = "Also apply the changed values to the other " + others.ToString("N0") + (others == 1 ? " row" : " rows") + " in the list", AutoSize = true, Visible = others > 0, Margin = new Padding(0, 8, 0, 0) };
                var ok = new Button { Text = "Save", DialogResult = DialogResult.OK, Width = 92, Height = 30 };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 92, Height = 30 };
                var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 52, ColumnCount = 3, Padding = new Padding(14, 8, 12, 10) };
                bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                bottom.Controls.Add(all, 0, 0); bottom.Controls.Add(ok, 1, 0); bottom.Controls.Add(cancel, 2, 0);
                form.Controls.Add(scroll); form.Controls.Add(top); form.Controls.Add(bottom);
                form.AcceptButton = ok; form.CancelButton = cancel;
                if (form.ShowDialog(owner) != DialogResult.OK) return null;
                var result = new EditResult { ApplyToAll = all.Checked };
                foreach (var f in fields)
                {
                    var now = editors[f.Key].Text;
                    if (now != (f.Value ?? "")) result.Changes[f.Key] = now;
                }
                return result;
            }
        }

        public string AskText(string title, string prompt, string initial, bool multiline)
        {
            using (var form = new Form
            {
                Text = title, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(520, multiline ? 360 : 170),
                MinimizeBox = false, MaximizeBox = false, ShowIcon = false, ShowInTaskbar = false, BackColor = Color.White, Font = owner.Font,
                FormBorderStyle = multiline ? FormBorderStyle.Sizable : FormBorderStyle.FixedDialog, MinimumSize = new Size(420, 180)
            })
            {
                var label = new Label { Text = prompt, Dock = DockStyle.Top, AutoSize = false, Height = multiline ? 74 : 56, Padding = new Padding(14, 12, 14, 0), ForeColor = Workspace.Ink };
                var box = new TextBox { Text = initial ?? "", Multiline = multiline, ScrollBars = multiline ? ScrollBars.Vertical : ScrollBars.None, AcceptsReturn = multiline, Dock = DockStyle.Fill };
                var middle = new Panel { Dock = DockStyle.Fill, Padding = new Padding(14, 4, 14, 4) };
                middle.Controls.Add(box);
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Width = 92, Height = 30 };
                var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 92, Height = 30 };
                var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 50, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(12, 8, 12, 8) };
                bottom.Controls.AddRange(new Control[] { cancel, ok });
                form.Controls.Add(middle); form.Controls.Add(label); form.Controls.Add(bottom);
                form.CancelButton = cancel;
                if (!multiline) form.AcceptButton = ok;
                form.Shown += (s, e) => { box.Focus(); box.SelectAll(); };
                return form.ShowDialog(owner) == DialogResult.OK ? box.Text : null;
            }
        }

        public string PickFolder(string title)
        {
            using (var d = new FolderBrowserDialog { Description = title, ShowNewFolderButton = true })
                return d.ShowDialog(owner) == DialogResult.OK ? d.SelectedPath : null;
        }
        public List<string> ChooseColumns(string title, IList<PickItem> items, IList<string> shown, IList<string> locked)
        {
            using (var d = new ColumnsDialog(title, items, shown, locked) { Font = owner.Font })
                return d.ShowDialog(owner) == DialogResult.OK ? d.Result : null;
        }
    }

    // Two lists, like "Edit columns" in Dynamics: available columns on the left, shown columns in order on the right.
    public class ColumnsDialog : Form
    {
        readonly IList<PickItem> items;
        readonly HashSet<string> locked;
        readonly List<string> shown;
        readonly TextBox search = new TextBox { Dock = DockStyle.Fill };
        readonly ListView available = NewList(), chosen = NewList();
        readonly Label count = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Workspace.Muted };
        public List<string> Result => shown.ToList();
        public TextBox SearchBox => search;
        public ListView Available => available;
        public ListView Chosen => chosen;

        static ListView NewList() => new ListView
        {
            Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable, BorderStyle = BorderStyle.FixedSingle
        };

        static Button Small(string text) => new Button { Text = text, Width = 96, Height = 30, Margin = new Padding(0, 0, 0, 6) };

        public ColumnsDialog(string title, IList<PickItem> items, IList<string> shown, IList<string> locked)
        {
            this.items = items;
            this.shown = shown.Where(k => items.Any(i => i.Key == k)).ToList();
            this.locked = new HashSet<string>(locked ?? new string[0]);
            Text = title;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(860, 540);
            MinimumSize = new Size(700, 420);
            MinimizeBox = false; MaximizeBox = true; ShowIcon = false; ShowInTaskbar = false; BackColor = Color.White;

            available.Columns.Add("Column", 175); available.Columns.Add("Logical name", 125); available.Columns.Add("Type", 85);
            chosen.Columns.Add("Shown columns, in order", 175); chosen.Columns.Add("Logical name", 120);

            var add = Small("Add  →"); var remove = Small("←  Remove"); var up = Small("Move up"); var down = Small("Move down");
            var middle = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, Dock = DockStyle.Fill, Padding = new Padding(8, 60, 8, 0), WrapContents = false };
            middle.Controls.AddRange(new Control[] { add, remove, new Label { Height = 18 }, up, down });

            var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2, Padding = new Padding(12, 8, 12, 0) };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 116));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var searchRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = new Padding(0) };
            searchRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            searchRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            searchRow.Controls.Add(new Label { Text = "Search", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 0) }, 0, 0);
            searchRow.Controls.Add(search, 1, 0);
            Native.Cue(search, "Type part of a column name or type");
            grid.Controls.Add(searchRow, 0, 0);
            grid.Controls.Add(new Label { Text = "Double-click to add or remove. Move up and Move down change the order.", Dock = DockStyle.Fill, ForeColor = Workspace.Muted, TextAlign = ContentAlignment.MiddleLeft }, 2, 0);
            grid.Controls.Add(available, 0, 1);
            grid.Controls.Add(middle, 1, 1);
            grid.Controls.Add(chosen, 2, 1);

            var ok = new Button { Text = "Apply", DialogResult = DialogResult.OK, Width = 92, Height = 30 };
            var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 92, Height = 30 };
            var reset = new Button { Text = "Clear all", Width = 92, Height = 30 };
            var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 52, ColumnCount = 4, Padding = new Padding(12, 8, 12, 10) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 3; i++) bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.Controls.Add(count, 0, 0); bottom.Controls.Add(reset, 1, 0); bottom.Controls.Add(ok, 2, 0); bottom.Controls.Add(cancel, 3, 0);
            Controls.Add(grid);
            Controls.Add(bottom);
            AcceptButton = ok; CancelButton = cancel;

            search.TextChanged += (s, e) => Fill();
            add.Click += (s, e) => Add();
            remove.Click += (s, e) => Remove();
            up.Click += (s, e) => Shift(-1);
            down.Click += (s, e) => Shift(1);
            reset.Click += (s, e) => { this.shown.RemoveAll(k => !this.locked.Contains(k)); Fill(); };
            available.DoubleClick += (s, e) => Add();
            chosen.DoubleClick += (s, e) => Remove();
            search.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter && available.Items.Count > 0) { available.Items[0].Selected = true; Add(); e.SuppressKeyPress = true; } };
            Fill();
            Shown += (s, e) => search.Focus();
        }

        PickItem Item(string key) => items.First(i => i.Key == key);

        public void Fill()
        {
            var words = search.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            available.BeginUpdate(); chosen.BeginUpdate();
            try
            {
                available.Items.Clear();
                foreach (var i in items.Where(i => !shown.Contains(i.Key) && words.All(w => i.Cells.Any(c => c != null && c.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0))))
                    available.Items.Add(new ListViewItem(i.Cells) { Tag = i.Key });
                var selected = new HashSet<string>(chosen.SelectedItems.Cast<ListViewItem>().Select(x => (string)x.Tag));
                chosen.Items.Clear();
                foreach (var key in shown)
                {
                    var i = Item(key);
                    var row = new ListViewItem(new[] { i.Cells[0] + (locked.Contains(key) ? "  (always shown)" : ""), i.Cells.Length > 1 ? i.Cells[1] : "" }) { Tag = key };
                    if (locked.Contains(key)) row.ForeColor = Workspace.Muted;
                    row.Selected = selected.Contains(key);
                    chosen.Items.Add(row);
                }
            }
            finally { available.EndUpdate(); chosen.EndUpdate(); }
            count.Text = shown.Count + " of " + items.Count + " columns shown";
        }

        public void Add()
        {
            var keys = available.SelectedItems.Cast<ListViewItem>().Select(x => (string)x.Tag).ToList();
            if (keys.Count == 0) return;
            shown.AddRange(keys);
            Fill();
            foreach (ListViewItem row in chosen.Items) row.Selected = keys.Contains((string)row.Tag);
        }

        public void Remove()
        {
            var keys = chosen.SelectedItems.Cast<ListViewItem>().Select(x => (string)x.Tag).Where(k => !locked.Contains(k)).ToList();
            shown.RemoveAll(keys.Contains);
            Fill();
        }

        public void Shift(int step)
        {
            var keys = chosen.SelectedItems.Cast<ListViewItem>().Select(x => (string)x.Tag).ToList();
            if (keys.Count != 1) return;
            int i = shown.IndexOf(keys[0]), j = i + step;
            if (j < 0 || j >= shown.Count || locked.Contains(shown[j]) || locked.Contains(keys[0])) return;
            shown.RemoveAt(i); shown.Insert(j, keys[0]);
            Fill();
        }
    }

    static class Native
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        // Grey hint text inside an empty text box. Silently skipped where the call is not available.
        public static void Cue(TextBox box, string text)
        {
            EventHandler apply = (s, e) =>
            {
                try { SendMessage(box.Handle, 0x1501, (IntPtr)1, text); }
                catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException) { }
            };
            if (box.IsHandleCreated) apply(box, EventArgs.Empty); else box.HandleCreated += apply;
        }
    }

    public class PickerDialog : Form
    {
        readonly IList<PickItem> items;
        readonly TextBox search = new TextBox { Dock = DockStyle.Fill };
        readonly ListView list = new ListView
        {
            Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false,
            MultiSelect = false, HeaderStyle = ColumnHeaderStyle.Nonclickable, BorderStyle = BorderStyle.FixedSingle
        };
        readonly Label count = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Workspace.Muted };
        readonly Button ok = new Button { Text = "Select", DialogResult = DialogResult.OK, Width = 92, Height = 30 };
        readonly Button cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Width = 92, Height = 30 };

        public string Result => list.SelectedItems.Count == 0 ? null : (string)list.SelectedItems[0].Tag;
        public TextBox SearchBox => search;
        public ListView List => list;

        public PickerDialog(string title, string[] columns, IList<PickItem> items, string selected)
        {
            this.items = items;
            Text = title;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(Math.Max(460, Math.Min(760, columns.Length * 200 + 60)), 470);
            MinimumSize = new Size(420, 320);
            MinimizeBox = false; MaximizeBox = false; ShowIcon = false; ShowInTaskbar = false;
            BackColor = Color.White;

            for (int i = 0; i < columns.Length; i++)
                list.Columns.Add(columns[i], i == 0 ? 240 : i == 1 ? 200 : 130);

            var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = 46, ColumnCount = 2, Padding = new Padding(12, 12, 12, 4) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            top.Controls.Add(new Label { Text = "Search", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 8, 0) }, 0, 0);
            top.Controls.Add(search, 1, 0);
            Native.Cue(search, "Type part of a name");

            var middle = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 4, 12, 4) };
            middle.Controls.Add(list);

            var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 50, ColumnCount = 3, Padding = new Padding(12, 6, 12, 10) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.Controls.Add(count, 0, 0);
            bottom.Controls.Add(ok, 1, 0);
            bottom.Controls.Add(cancel, 2, 0);

            Controls.Add(middle);
            Controls.Add(top);
            Controls.Add(bottom);
            AcceptButton = ok;
            CancelButton = cancel;

            search.TextChanged += (s, e) => Filter(null);
            search.KeyDown += (s, e) => Step(e);
            list.DoubleClick += (s, e) => { if (list.SelectedItems.Count > 0) DialogResult = DialogResult.OK; };
            list.KeyPress += (s, e) =>
            {
                if (char.IsControl(e.KeyChar)) return;
                search.Focus(); search.AppendText(e.KeyChar.ToString()); e.Handled = true;
            };
            list.Resize += (s, e) => FitLastColumn();
            Filter(selected);
            Shown += (s, e) => { search.Focus(); FitLastColumn(); };
        }

        void FitLastColumn()
        {
            if (list.Columns.Count == 0) return;
            int used = list.Columns.Cast<ColumnHeader>().Take(list.Columns.Count - 1).Sum(c => c.Width);
            list.Columns[list.Columns.Count - 1].Width = Math.Max(90, list.ClientSize.Width - used - 4);
        }

        void Step(KeyEventArgs e)
        {
            int step = e.KeyCode == Keys.Down ? 1 : e.KeyCode == Keys.Up ? -1 : e.KeyCode == Keys.PageDown ? 10 : e.KeyCode == Keys.PageUp ? -10 : 0;
            if (step == 0 || list.Items.Count == 0) return;
            int current = list.SelectedIndices.Count > 0 ? list.SelectedIndices[0] : -1;
            Highlight(Math.Max(0, Math.Min(list.Items.Count - 1, current + step)));
            e.Handled = true; e.SuppressKeyPress = true;
        }

        void Highlight(int index)
        {
            list.SelectedIndices.Clear();
            list.Items[index].Selected = true;
            list.Items[index].Focused = true;
            list.EnsureVisible(index);
        }

        void Filter(string keep)
        {
            var words = search.Text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                foreach (var item in items)
                    if (words.All(w => item.Cells.Any(c => c != null && c.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0)))
                        list.Items.Add(new ListViewItem(item.Cells.Select(c => c ?? "").ToArray()) { Tag = item.Key });
            }
            finally { list.EndUpdate(); }
            count.Text = list.Items.Count == items.Count ? items.Count + (items.Count == 1 ? " item" : " items")
                : list.Items.Count + " of " + items.Count + " match";
            ok.Enabled = list.Items.Count > 0;
            if (list.Items.Count == 0) return;
            int index = 0;
            if (keep != null)
                for (int i = 0; i < list.Items.Count; i++)
                    if ((string)list.Items[i].Tag == keep) { index = i; break; }
            Highlight(index);
        }
    }
}
