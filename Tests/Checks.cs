using MigrationStudio;
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
class Fake : IStore
{
    public Dictionary<string, Table> tables = new Dictionary<string, Table>();
    public Dictionary<string, List<Guid>> known = new Dictionary<string, List<Guid>>();
    public int writes, verified; public bool fail;
    public Fake(Project p)
    {
        foreach (var s in p.Sources)
        {
            var t = new Table { Name = s.Table, Id = s.Table + "id" }; tables.Add(t.Name, t);
            foreach (var c in s.Columns) t.Fields.Add(c.Field, new Field { Name = c.Field, Kind = c.Target == "" ? "String" : "Lookup", Targets = c.Target == "" ? new string[0] : new[] { c.Target }, Required = c.Field == "lastname" });
        }
    }
    public Table Schema(string name) => tables[name];
    public List<Guid> Find(string table, Dictionary<string, object> keys) => known.GetValueOrDefault(keys.First().Value.ToString()) ?? new List<Guid>();
    public string[] Write(List<Change> batch)
    {
        writes++;
        if (fail) return batch.Select(c => "Rejected").ToArray();
        foreach (var c in batch)
        {
            if (c.Create) c.Item.Id = Guid.NewGuid();
            if (c.Item.Id == Guid.Empty) throw new Exception("Missing ID");
            if (c.Values.Values.OfType<Link>().Any(l => l.Value == Guid.Empty)) throw new Exception("Missing target");
        }
        return new string[batch.Count];
    }
    public string Verify(Change change) { verified++; return null; }
    public Dictionary<Guid, Snapshot> current = new Dictionary<Guid, Snapshot>();
    public int finds;
    public Dictionary<string, List<Guid>> FindMany(string table, string field, IList<object> values)
    {
        finds++;
        return values.Where(v => known.ContainsKey(v.ToString())).ToDictionary(v => Planner.Canon(v), v => known[v.ToString()]);
    }
    public Dictionary<Guid, Snapshot> ReadMany(string table, IList<Guid> ids, IList<string> fields) => ids.Where(current.ContainsKey).ToDictionary(i => i, i => current[i]);
    public List<Change> extras = new List<Change>();
    public string Extra(Change change) { extras.Add(change); return null; }
    public IStore Fork() => this;
}
class Checks
{
    static int count;
    static void Check(bool ok, string text) { if (!ok) throw new Exception(text); Console.WriteLine("PASS " + text); count++; }
    static void Main()
    {
        Directory.SetCurrentDirectory("Samples");
        var p = Project.Load("Demo.dms.xml");
        var fake = new Fake(p); var files = p.Sources.ToDictionary(s => s, Input.Load);
        var a = p.Sources[0]; var c = p.Sources[1]; var row = files[c].Rows[0];
        Plan Build() => new Planner(fake).Build(p, files, CancellationToken.None, _ => { });
        void Run(Plan plan) => plan.Run(fake, CancellationToken.None, _ => { }, new ManualResetEventSlim(true));
        var plan = Build();
        Check(plan.Errors.Count == 0 && plan.Items.Count == 4 && fake.writes == 0, "two Excel files and write-free preflight");
        Check(plan.Rows.Count == 4 && plan.Rows.All(r => r.Result == "Create"), "every row reports a result");
        Check(plan.Steps.Count == 3 && plan.Steps[0][0].Item.Source == c && plan.Steps[1][0].Item.Source == a && plan.Steps[2].All(x => x.Deferred), "dependency order");
        Run(plan);
        Check(fake.writes == 3 && fake.verified == 4, "three batches and four link checks");
        for (int i = 0; i < 2; i++)
        {
            var acc = plan.Steps[1][i].Item; var contact = plan.Steps[0][i].Item;
            Check(((Link)acc.Values["primarycontactid"]).Value == contact.Id && ((Link)contact.Later["parentcustomerid"]).Value == acc.Id, "bidirectional link " + i);
        }
        c.Columns.Last().Later = false; Check(Build().Errors.Any(x => x.Contains("cycle")), "cycle blocked"); var suggestion = Build().SuggestedDeferrals.Single(); suggestion.Later = true;
        Check(Build().Errors.Count == 0, "suggested cycle fix resolves plan"); suggestion.Later = false; c.Columns.Last().Later = true;
        fake.Schema("contact").Get("parentcustomerid").Required = true;
        Check(Build().Errors.Any(x => x.Contains("defer")), "required lookup cannot be deferred"); fake.Schema("contact").Get("parentcustomerid").Required = false;
        var key = row.Values["Email"]; fake.known[key] = new List<Guid> { Guid.NewGuid(), Guid.NewGuid() };
        Check(Build().Errors.Any(x => x.Contains("More than one")), "ambiguous remote match");
        fake.known[key].RemoveAt(0); Check(Build().Changes.Any(x => !x.Create && x.Item.Id == fake.known[key][0]), "existing key update");
        Check(Build().Rows.Any(r => r.Result == "Update" && r.Item.MatchedBy == "emailaddress1 = " + key), "update row says which value matched");
        c.Mode = "Create"; Check(Build().Errors.Any(x => x.Contains("Already in Dataverse")), "create conflict"); fake.known.Clear(); c.Mode = "Update";
        Check(Build().Errors.Any(x => x.Contains("No existing record has")), "missing update target"); c.Mode = "Upsert";
        row.Values["Email"] = "AHMED@example.test"; Check(Build().Errors.Any(x => x.Contains("Duplicate")), "source duplicate");
        row.Values["Email"] = "other@example.test"; Check(Build().Errors.Any(x => x.Contains("No match")), "missing contact");
        row.Values["Email"] = key; row.Values["LastName"] = ""; Check(Build().Errors.Any(x => x.Contains("Required field")), "required field");
        row.Values["LastName"] = "Khan";
        var accountName = files[a].Rows[0].Values["ClientName"]; files[a].Rows[0].Values["ClientName"] = "";
        fake.Schema("account").Get("name").Required = true;
        var waiting = Build().Rows.First(r => r.Row == row);
        Check(waiting.Result == "Problem" && waiting.Details.Contains("Waits for Accounts.xlsx row 2"), "a lookup to a failed row says which row it waits for");
        files[a].Rows[0].Values["ClientName"] = accountName; fake.Schema("account").Get("name").Required = false;
        fake.Schema("account").Fields["description"] = new Field { Name = "description", Kind = "String" };
        var extra = new Column { Header = "ClientName", Field = "description" };
        a.Columns.Add(extra);
        Check(Build().Items.First(i => i.Source == a).Values["description"].Equals(files[a].Rows[0].Values["ClientName"]), "one column can feed two fields");
        a.Columns.Remove(extra);
        foreach (var col in c.Columns) col.Key = false;
        plan = Build();
        Check(plan.Errors.Count == 0 && plan.Warnings.Any(w => w.Contains("created as new")) && plan.Rows.Where(r => r.Source == c).All(r => r.Result == "Create"), "file without a key creates every row and says so");
        c.Columns.First(x => x.Header == "Email").Key = true;
        row.Values["Email"] = "";
        var blank = Build().Rows.First(r => r.Row == row);
        Check(blank.Result == "Create" && blank.Details.Contains("empty"), "row with an empty key becomes a new record");
        c.Mode = "Update"; Check(Build().Rows.First(r => r.Row == row).Result == "Problem", "empty key blocks an update-only file"); c.Mode = "Upsert";
        row.Values["Email"] = key;
        // Before / after: an existing contact whose values already match writes nothing for them.
        var existingId = Guid.NewGuid(); fake.known[key] = new List<Guid> { existingId };
        fake.current[existingId] = new Snapshot { Values = { { "emailaddress1", key }, { "lastname", "Khan" } } };
        var compared = Build();
        var same = compared.Items.First(i => i.Row == row);
        Check(!same.Values.ContainsKey("lastname") && !same.Diff.Any(d => d[0] == "lastname") && same.Diff.Any(d => d[0] == "parentcustomerid" && d[2].StartsWith("new record from")), "unchanged values are not written again; the new link still is");
        fake.current[existingId].Values["lastname"] = "Old";
        same = Build().Items.First(i => i.Row == row);
        Check(same.Diff.Any(d => d[0] == "lastname" && d[1] == "Old" && d[2] == "Khan") && same.Before["lastname"].Equals("Old"), "changed values show before and after, and keep the old value for undo");
        Check(fake.finds > 0, "existing records are looked up in batches");
        fake.known.Clear(); fake.current.Clear();

        // A create-only field does not block updates of existing records.
        var createOnlyId = Guid.NewGuid(); fake.known[key] = new List<Guid> { createOnlyId };
        fake.Schema("contact").Get("lastname").Update = false;
        var skipRow = Build().Rows.First(x => x.Row == row);
        Check(skipRow.Result != "Problem" && skipRow.Details.Contains("Not written: lastname") && !skipRow.Item.Values.ContainsKey("lastname"), "a create-only field is skipped on an update instead of blocking it");
        {
            var es = new Source { Path = "e.csv", Table = "contact" };
            var ed = new SheetData { Headers = new[] { "a" }, Rows = new List<Row> { new Row { Number = 2, Values = new Dictionary<string, string> { { "a", "x" } } }, new Row { Number = 3, Values = new Dictionary<string, string> { { "a", "y" } } } } };
            es.Edit(ed.Rows, "a", "z"); es.Edit(ed.Rows[0], "a", "w");
            var fresh = new SheetData { Headers = ed.Headers, Rows = new List<Row> { new Row { Number = 2, Values = new Dictionary<string, string> { { "a", "x" } } }, new Row { Number = 3, Values = new Dictionary<string, string> { { "a", "y" } } } } };
            es.ApplyEdits(fresh);
            Check(es.Edits.Count == 2 && fresh.Rows[0].Values["a"] == "w" && fresh.Rows[1].Values["a"] == "z", "hand edits replace earlier edits of the same cell and come back after a reload");
        }
        fake.Schema("contact").Get("lastname").Update = true; fake.known.Clear();

        // Formulas, value maps and date formats.
        var r = new Row { Number = 9 };
        r.Values["First"] = "Ali"; r.Values["Last"] = " Khan "; r.Values["Full"] = "Sara Ahmed Malik"; r.Values["Code"] = "y"; r.Values["When"] = "31/12/2026"; r.Values["Serial"] = "46022";
        Check(r.Get(new Column { Header = "Name", Formula = "{First} {Last}" }) == "Ali Khan", "two columns combine into one");
        Check(r.Get(new Column { Header = "x", Formula = "{Full|word:1}" }) == "Sara" && r.Get(new Column { Header = "x", Formula = "{Full|word:2+}" }) == "Ahmed Malik"
            && r.Get(new Column { Header = "x", Formula = "{Full|word:last}" }) == "Malik", "a column splits into words");
        Check(r.Get(new Column { Header = "Code", Map = "Y = Yes\nN = No" }) == "Yes", "value map translates codes");
        Check(r.Get(new Column { Header = "When", DateFormat = "dd/MM/yyyy" }) == "2026-12-31" && r.Get(new Column { Header = "Serial", DateFormat = "excel" }) == "2025-12-31", "dates in other formats and Excel numbers are read");

        // Fixed values.
        fake.Schema("contact").Fields["description"] = new Field { Name = "description", Kind = "String" };
        c.Defaults.Add(new FixedValue { Field = "description", Value = "Imported", CreateOnly = true });
        Check(Build().Items.Where(i => i.Source == c).All(i => (string)i.Values["description"] == "Imported"), "a fixed value goes to every new row");
        c.Defaults.Clear();

        // Note attachments from a file path in a column.
        var attachment = Path.Combine(Path.GetTempPath(), "dms-note.txt"); File.WriteAllText(attachment, "hello");
        foreach (var x in files[c].Rows) x.Values["Doc"] = attachment;
        c.Columns.Add(new Column { Header = "Doc", Field = "@note" });
        var withNotes = Build();
        Check(withNotes.Errors.Count == 0 && withNotes.Steps.Last().All(x => x.Extra != null && x.Extra.Kind == "Note") && withNotes.Steps.Last().Count == 2, "file paths become note attachments after the records exist");
        files[c].Rows[0].Values["Doc"] = "missing.txt";
        Check(Build().Errors.Any(x => x.Contains("file not found")), "a missing attachment is reported on Check");
        c.Columns.RemoveAt(c.Columns.Count - 1); File.Delete(attachment);

        // Keeping record IDs, for copies between environments.
        fake.Schema("account").Fields["accountid"] = new Field { Name = "accountid", Kind = "Uniqueidentifier", Convert = x => Guid.Parse(x) };
        var fixedId = Guid.NewGuid();
        files[a].Rows[0].Values["Id"] = fixedId.ToString(); files[a].Rows[1].Values["Id"] = Guid.NewGuid().ToString();
        var idCol = new Column { Header = "Id", Field = "accountid", Key = true };
        a.Columns.ForEach(x => x.Key = false); a.Columns.Add(idCol);
        Check(Build().Errors.Any(x => x.Contains("Keep record IDs")), "an unknown ID is blocked unless IDs are kept");
        a.KeepIds = true;
        var kept = Build();
        Check(kept.Errors.Count == 0 && kept.Items.Any(i => i.PresetId && i.Id == fixedId && i.New), "with Keep record IDs the record is created with the ID from the file");
        a.KeepIds = false; a.Columns.Remove(idCol); a.Columns.First(x => x.Header == "AccountCode").Key = true;

        // Parallel batches.
        var many = Build(); var writesBefore = fake.writes;
        many.Run(fake, CancellationToken.None, _ => { }, new ManualResetEventSlim(true), 4);
        Check(many.Changes.All(x => x.State == "Written"), "parallel run writes every change");

        fake.fail = true; var before = fake.writes;
        try { Run(Build()); } catch (Exception) { }
        Check(fake.writes == before + 1, "stop after failed batch");
        string file = Path.GetTempFileName(); try
        {
            File.WriteAllText(file, "Title,Code\r\n\"a,b\",001\r\n\"two\nlines\",002");
            File.Move(file, file + ".csv"); file += ".csv";
            var rows = Input.Load(new Source { Path = file }).Rows;
            Check(rows.Count == 2 && rows[0].Values["Title"] == "a,b" && rows[1].Values["Code"] == "002", "quoted CSV and leading zeros");
            p.Save(file); Check(Project.Load(file).Sources[1].Columns[2].Later, "project round trip");
        }
        finally { File.Delete(file); }
        var book = Path.GetTempFileName() + ".xlsx";
        try
        {
            Output.Write(book, "account", new[] { "accountid", "name", "code" }, new List<string[]> { new[] { "6f1c0a52-1d5e-4a0e-9d55-2f1a7d1e8c01", "A & B <Ltd> \"quoted\"", "007" }, new[] { "", " padded ", "" } });
            var read = Input.Load(new Source { Path = book, Sheet = Input.Names(book).Single() });
            Check(Input.Names(book)[0] == "account" && read.Rows.Count == 2 && read.Rows[0].Values["name"] == "A & B <Ltd> \"quoted\"" && read.Rows[0].Values["code"] == "007" && read.Rows[1].Values["name"] == " padded ", "Excel download reads back unchanged");
        }
        finally { File.Delete(book); }
        Console.WriteLine(count + " checks passed");
    }
}
