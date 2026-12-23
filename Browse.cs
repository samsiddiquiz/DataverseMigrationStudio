using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MigrationStudio
{
    public partial class Workspace
    {
        const int BrowsePageSize = 250;
        string browseTable, browseCookie, browseSearch = "";
        List<string> browseFields;
        readonly List<string[]> browseRows = new List<string[]>();
        readonly List<Guid> browseIds = new List<Guid>();
        int browsePage;
        bool browseMore;
        Guid browseSelected;
        int filesVersion;
        readonly Dictionary<Guid, List<Attachment>> fileCache = new Dictionary<Guid, List<Attachment>>();

        void BrowsePage()
        {
            var title = PageTitle(Pages.Browse, "Every record and column in a table, with the files attached to each record. Nothing here changes data.");
            if (db == null)
            {
                Place(EmptyState(Service == null ? "Not connected" : "Tables not loaded", "Connect to an environment to browse its records.",
                    Btn(Service == null ? "Connect" : "Load tables", Connect, true)), title);
                return;
            }
            var t = browseTable == null ? null : db.Cached(browseTable);
            if (t == null)
            {
                Place(EmptyState("Choose a table", "Pick any table, including custom ones. You choose which columns to show, and you can open or download the files attached to each record.",
                    Btn("Choose table…", () => OpenBrowse(null, null), true)), title);
                return;
            }

            var bar = Toolbar();
            var tableButton = Btn(t.Display + "  (" + t.Name + ")", () => OpenBrowse(null, null));
            Tip(tableButton, "Choose another table.");
            var columns = Btn("Columns (" + browseFields.Count + ")…", () => ChooseBrowseColumns(t));
            Tip(columns, "Choose which columns to show and in what order.");
            var search = SearchBox("Filter loaded records", 200);
            search.Text = browseSearch;
            var more = Btn("Load more", () => LoadBrowse(false, false));
            more.Enabled = browseMore;
            var all = Btn("Load all", () => LoadBrowse(false, true));
            all.Enabled = browseMore;
            Tip(all, "Keep reading pages until every record is loaded. Stop at the bottom cancels.");
            var refresh = Btn("Refresh", () => LoadBrowse(true, false));
            var excel = Btn("Download to Excel…", () =>
            {
                exportTable = t.Name;
                exportFields.Clear();
                foreach (var f in browseFields.Where(f => t.Fields.ContainsKey(f))) exportFields.Add(f);
                exportFields.Add(t.Id);
                exportShown = null; exportRequested = null; exportSearch = "";
                ShowPage(Pages.Download);
                status.Text = "Columns copied from Browse records. Read-only columns such as Created On are left out because they cannot be imported back.";
            });
            Tip(excel, "Open Download table with the same table and the columns that can be imported back.");
            bar.Controls.AddRange(new Control[] { tableButton, columns, search, more, all, refresh, excel });

            var countText = Lbl(browseRows.Count.ToString("N0") + (browseRows.Count == 1 ? " record loaded" : " records loaded") + (browseMore ? ", more available" : browseRows.Count > 0 ? ", that is all of them" : ""), Muted);
            var info = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 28, WrapContents = false };
            info.Controls.Add(countText);

            var headers = browseFields.Select(f => f == t.Id ? "Record ID" : t.Readable.Concat(t.Files).FirstOrDefault(x => x.Name == f)?.Display ?? f).ToArray();
            var list = new List<object[]>(browseRows.Count);
            for (int i = 0; i < browseRows.Count; i++) list.Add(browseRows[i].Cast<object>().Concat(new object[] { browseIds[i] }).ToArray());
            var grid = ListGrid(headers, list, null, true);
            grid.AllowUserToResizeColumns = true;
            if (browseSearch != "") FilterList(grid, browseSearch);
            OnSearch(search, text => { browseSearch = text; FilterList(grid, text); });

            // Files attached to the selected record.
            var side = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Padding = new Padding(14, 0, 0, 0) };
            var sideTitle = new Label { Dock = DockStyle.Top, Height = 26, Text = "Files on this record", Font = new Font("Segoe UI", 9.5f, FontStyle.Bold) };
            var sideNote = new Label { Dock = DockStyle.Top, Height = 48, ForeColor = Muted, Text = "Select a record to see its note attachments and file columns." };
            var files = Grid("File", "Size", "From");
            files.Columns[1].FillWeight = 40;
            var fileButtons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, WrapContents = false, Padding = new Padding(0, 6, 0, 0) };
            var open = Btn("Open", () => SaveAttachments(SelectedFiles(files), null, true), true);
            var save = Btn("Download…", () => SaveAttachments(SelectedFiles(files), null, false));
            open.Enabled = save.Enabled = false;
            files.SelectionChanged += (o, e) => open.Enabled = save.Enabled = files.CurrentRow?.Tag is Attachment;
            files.CellDoubleClick += (o, e) => { if (e.RowIndex >= 0 && open.Enabled) open.PerformClick(); };
            fileButtons.Controls.AddRange(new Control[] { open, save });
            var bulk = Btn("Download all files…", () => DownloadAllFiles(t));
            bulk.Enabled = browseRows.Count > 0;
            Tip(bulk, "Save the files of every loaded record into a folder, one subfolder per record.");
            var bulkRow = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, WrapContents = false, Padding = new Padding(0, 4, 0, 0) };
            bulkRow.Controls.Add(bulk);
            side.Controls.Add(Frame(files));
            side.Controls.Add(fileButtons);
            side.Controls.Add(bulkRow);
            side.Controls.Add(sideNote);
            side.Controls.Add(sideTitle);
            fileButtons.SendToBack(); bulkRow.SendToBack();

            Action<Guid> showFiles = id =>
            {
                browseSelected = id;
                int version = ++filesVersion;
                files.Rows.Clear();
                open.Enabled = save.Enabled = false;
                List<Attachment> known;
                if (fileCache.TryGetValue(id, out known)) { FillFiles(files, sideNote, known); return; }
                sideNote.Text = "Looking for files…";
                var store = db; var table = t.Name;
                Task.Run(() => store.Attachments(table, id)).ContinueWith(task =>
                {
                    if (IsDisposed || version != filesVersion || files.IsDisposed) return;
                    if (task.IsFaulted) { sideNote.ForeColor = Bad; sideNote.Text = "Could not read files: " + task.Exception.GetBaseException().Message; return; }
                    fileCache[id] = task.Result;
                    FillFiles(files, sideNote, task.Result);
                }, TaskScheduler.FromCurrentSynchronizationContext());
            };
            grid.SelectionChanged += (o, e) => { if (Payload(grid) is Guid id && id != browseSelected) showFiles(id); };

            var split = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            split.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 340));
            if (browseRows.Count == 0)
                split.Controls.Add(EmptyState(browseMore ? "Loading…" : "No records", browseMore ? "" : "This table has no records you can see.", new Button[0]), 0, 0);
            else split.Controls.Add(Frame(grid), 0, 0);
            split.Controls.Add(side, 1, 0);
            Place(split, title, bar, info);

            browseSelected = Guid.Empty;
            if (grid.Rows.Count > 0)
            {
                grid.CurrentCell = grid[0, 0];
                if (Payload(grid) is Guid first) showFiles(first);
            }
        }

        static void FillFiles(DataGridView files, Label note, List<Attachment> list)
        {
            files.Rows.Clear();
            note.ForeColor = Muted;
            note.Text = list.Count == 0 ? "No files on this record. Looked in notes, email and activity attachments, file and image columns, and SharePoint documents."
                : list.Count + (list.Count == 1 ? " file. " : " files. ") + "Double-click to open.";
            foreach (var a in list)
            {
                int i = files.Rows.Add(a.Name, SizeText(a.Size), a.From);
                files.Rows[i].Tag = a;
                files[0, i].ToolTipText = a.Name + (a.Created.HasValue ? "\nAdded " + a.Created.Value.ToLocalTime().ToString("g") : "");
            }
            if (files.Rows.Count > 0) files.CurrentCell = files[0, 0];
        }

        static string SizeText(long bytes) =>
            bytes <= 0 ? "" : bytes < 1024 ? bytes + " B" : bytes < 1024 * 1024 ? (bytes / 1024.0).ToString("0.#") + " KB" : (bytes / 1024.0 / 1024.0).ToString("0.#") + " MB";

        static List<Attachment> SelectedFiles(DataGridView files) =>
            files.SelectedRows.Cast<DataGridViewRow>().Select(r => r.Tag).OfType<Attachment>().DefaultIfEmpty(files.CurrentRow?.Tag as Attachment).Where(a => a != null).ToList();

        // Opens the browse page on a table, asking for one when table is null. fields picks the starting columns.
        void OpenBrowse(string table, IList<string> fields)
        {
            if (tables == null) { Connect(); return; }
            var pick = table ?? ui.Pick("Table to browse", new[] { "Display name", "Logical name" }, tables.Select(x => new PickItem(x.Name, x.Display, x.Name)).ToList(),
                browseTable ?? (active != null && active.Table != "" ? active.Table : null));
            if (pick == null) return;
            var store = db;
            Work((ct, p) => { p("Reading columns for " + pick + "…"); store.Schema(pick); }, () =>
            {
                var t = store.Schema(pick);
                if (pick != browseTable || fields != null)
                {
                    browseTable = pick;
                    browseFields = (fields != null && fields.Count > 0 ? fields.Where(f => t.Readable.Any(r => r.Name == f)) : DefaultColumns(t)).ToList();
                    if (!browseFields.Contains(t.Id)) browseFields.Insert(0, t.Id);
                    browseSearch = "";
                }
                Later(() => LoadBrowse(true, false));
            });
        }

        static IEnumerable<string> DefaultColumns(Table t)
        {
            var preferred = new[] { t.PrimaryName, "fullname", "firstname", "lastname", "emailaddress1", "accountnumber", "telephone1", "parentcustomerid", "primarycontactid", "statecode", "ownerid", "createdon", "modifiedon" };
            var names = new HashSet<string>(t.Readable.Select(f => f.Name));
            var chosen = preferred.Where(n => n != null && names.Contains(n)).Distinct().ToList();
            if (chosen.Count < 4) chosen.AddRange(t.Readable.Where(f => f.Name != t.Id && !chosen.Contains(f.Name)).Take(8 - chosen.Count).Select(f => f.Name));
            return new[] { t.Id }.Concat(chosen);
        }

        void ChooseBrowseColumns(Table t)
        {
            var items = t.Readable.Concat(t.Files).Select(f => new PickItem(f.Name, f.Name == t.Id ? "Record ID" : f.Display, f.Name, f.KindText + (f.Update || f.Create || f.Name == t.Id ? "" : ", read-only"))).ToList();
            var result = ui.ChooseColumns("Columns for " + t.Display, items, browseFields, new[] { t.Id });
            if (result == null || result.SequenceEqual(browseFields)) return;
            browseFields = result;
            LoadBrowse(true, false);
        }

        void LoadBrowse(bool restart, bool everything)
        {
            var store = db;
            var table = browseTable;
            var fields = browseFields.Where(f => !store.Schema(table).Files.Any(x => x.Name == f)).ToArray();
            var fileColumns = browseFields.Where(f => store.Schema(table).Files.Any(x => x.Name == f)).ToList();
            if (restart) { browseRows.Clear(); browseIds.Clear(); browseCookie = null; browsePage = 0; browseMore = true; fileCache.Clear(); }
            var rows = new List<string[]>(); var ids = new List<Guid>();
            string cookie = browseCookie; int number = browsePage; bool more = browseMore;
            Work((ct, p) =>
            {
                do
                {
                    ct.ThrowIfCancellationRequested();
                    var page = store.Page(table, fields, BrowsePageSize, ++number, cookie);
                    rows.AddRange(page.Rows.Select(r => browseFields.Select(f => fileColumns.Contains(f) ? "" : r[Array.IndexOf(fields, f)]).ToArray()));
                    ids.AddRange(page.Ids);
                    cookie = page.Cookie; more = page.More;
                    p("Loaded " + (browseRows.Count + rows.Count).ToString("N0") + " records from " + table + (more ? "…" : "."));
                } while (everything && more && browseRows.Count + rows.Count < 200000);
            }, () =>
            {
                browseRows.AddRange(rows); browseIds.AddRange(ids);
                browseCookie = cookie; browsePage = number; browseMore = more;
                ShowPage(Pages.Browse);
                status.Text = browseRows.Count.ToString("N0") + " records loaded from " + table + (more ? ". Use Load more or Load all for the rest." : ".");
            });
        }

        // Saves attachments into folder (asks when null). open saves to a temporary folder and opens the first file.
        void SaveAttachments(List<Attachment> list, string folder, bool open)
        {
            var web = list.Where(a => a.Kind == "SharePoint").ToList();
            foreach (var a in web) ui.Open(a.Key);
            list = list.Where(a => a.Kind != "SharePoint").ToList();
            if (list.Count == 0) { if (web.Count > 0) status.Text = "Opened " + web.Count + " SharePoint " + (web.Count == 1 ? "file" : "files") + " in the browser."; return; }
            string single = null;
            if (open) folder = Path.Combine(Path.GetTempPath(), "Dataverse Migration Studio", list[0].RecordId.ToString("N"));
            else if (list.Count == 1)
            {
                single = ui.SaveFile("All files|*.*", CleanName(list[0].Name), "Download " + list[0].Name);
                if (single == null) return;
            }
            else
            {
                folder = ui.PickFolder("Folder for " + list.Count + " files");
                if (folder == null) return;
            }
            var store = db;
            var saved = new List<string>();
            Work((ct, p) =>
            {
                foreach (var a in list)
                {
                    ct.ThrowIfCancellationRequested();
                    p("Downloading " + a.Name + "…");
                    var bytes = store.Download(a, ct);
                    var target = single ?? Unique(Path.Combine(folder, CleanName(a.Name)));
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    File.WriteAllBytes(target, bytes);
                    saved.Add(target);
                }
            }, () =>
            {
                status.Text = saved.Count == 1 ? "Saved " + saved[0] : "Saved " + saved.Count + " files to " + folder;
                if (open) ui.Open(saved[0]);
                fileCache.Remove(list[0].RecordId);
            });
        }

        void DownloadAllFiles(Table t)
        {
            var folder = ui.PickFolder("Folder for the files of " + browseRows.Count.ToString("N0") + " " + t.Display + " records");
            if (folder == null) return;
            var store = db;
            var ids = browseIds.ToList();
            int nameAt = t.PrimaryName == null ? -1 : browseFields.IndexOf(t.PrimaryName);
            var names = browseRows.Select(r => nameAt >= 0 ? r[nameAt] : "").ToList();
            int saved = 0, records = 0;
            Work((ct, p) =>
            {
                for (int i = 0; i < ids.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    p("Checking record " + (i + 1) + " of " + ids.Count + " for files…");
                    var list = store.Attachments(t.Name, ids[i]);
                    if (list.Count == 0) continue;
                    records++;
                    var sub = Path.Combine(folder, CleanName((names[i] == "" ? "" : names[i] + " ") + "(" + ids[i].ToString("N").Substring(0, 8) + ")"));
                    Directory.CreateDirectory(sub);
                    foreach (var a in list)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (a.Kind == "SharePoint") { File.WriteAllText(Unique(Path.Combine(sub, CleanName(a.Name) + ".url")), "[InternetShortcut]\r\nURL=" + a.Key + "\r\n"); saved++; continue; }
                        p("Downloading " + a.Name + " (" + (saved + 1) + ")…");
                        File.WriteAllBytes(Unique(Path.Combine(sub, CleanName(a.Name))), store.Download(a, ct));
                        saved++;
                    }
                }
            }, () =>
            {
                status.Text = saved == 0 ? "None of the " + ids.Count + " loaded records has files." : "Saved " + saved + " files from " + records + " records to " + folder;
                if (saved > 0) ui.Open(folder);
            });
        }

        static string CleanName(string name)
        {
            var clean = new string((name ?? "").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
            if (clean.Length > 120) clean = clean.Substring(0, 120);
            return clean == "" ? "file" : clean;
        }

        static string Unique(string path)
        {
            if (!File.Exists(path)) return path;
            var dir = Path.GetDirectoryName(path); var stem = Path.GetFileNameWithoutExtension(path); var ext = Path.GetExtension(path);
            for (int i = 2; ; i++) { var next = Path.Combine(dir, stem + " (" + i + ")" + ext); if (!File.Exists(next)) return next; }
        }
    }
}
