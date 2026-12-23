using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace MigrationStudio
{
    // The dry-run report: what Check found, as an Excel workbook someone can review and sign off.
    public static class Report
    {
        public static string ResultText(string result) =>
            result == "Create" ? "New record" : result == "Update" ? "Update existing" : result == "No change" ? "No change"
            : result == "Lookup only" ? "Used for lookups" : "Problem";

        public static string Changes(RowResult r) =>
            r.Result == "Update" ? string.Join(";  ", r.Item.Diff.Select(d => d[0] + ": " + d[1] + " → " + d[2]))
            : r.Result == "Create" ? r.Item.Values.Count + (r.Item.Values.Count == 1 ? " field" : " fields") + " set" : "";

        public static string DuplicateCheck(RowResult r) =>
            r.Item.MatchedBy == "" ? (r.Result == "Problem" ? "" : "Not checked")
            : (r.Result == "Create" ? "Not found: " : r.Result == "Problem" ? "" : "Found: ") + r.Item.MatchedBy;

        public static void Write(string path, Plan plan, string environment, string project)
        {
            var rows = plan.Rows;
            var labels = new HashSet<string>(rows.Select(r => r.Label));
            Func<string, bool> general = e => { int at = e.IndexOf(" • ", StringComparison.Ordinal); return at < 0 || !labels.Contains(e.Substring(0, at)); };
            int created = rows.Count(r => r.Result == "Create"), updated = rows.Count(r => r.Result == "Update"),
                unchanged = rows.Count(r => r.Result == "No change"), problems = rows.Count(r => r.Result == "Problem");
            var summary = new List<string[]>
            {
                new[] { "Environment", environment },
                new[] { "Project", project ?? "Not saved" },
                new[] { "Checked on", DateTime.Now.ToString("yyyy-MM-dd HH:mm") },
                new[] { "Files", string.Join(", ", rows.Select(r => Path.GetFileName(r.Source.Path)).Distinct()) },
                new[] { "Rows checked", rows.Count.ToString() },
                new[] { "New records", created.ToString() },
                new[] { "Updates to existing records", updated.ToString() },
                new[] { "Rows that already match (skipped)", unchanged.ToString() },
                new[] { "Links set after all records exist", plan.Changes.Count(c => c.Deferred).ToString() },
                new[] { "Files and N:N links", plan.Changes.Count(c => c.Extra != null).ToString() },
                new[] { "Problems", (problems + plan.Errors.Count(general)).ToString() },
                new[] { "", "" },
                new[] { "Reviewed by", "" },
                new[] { "Approved on", "" },
                new[] { "Signature", "" }
            };
            var detail = rows.Select(r => new[]
            {
                Path.GetFileName(r.Source.Path), r.Row.Number.ToString(), r.Source.Table, ResultText(r.Result), DuplicateCheck(r),
                r.Result == "Update" || r.Result == "No change" ? r.Item.Id.ToString() : "", Changes(r), r.LastChanged, r.Details
            }).ToList();
            foreach (var e in plan.Errors.Where(general))
                detail.Insert(0, new[] { "", "", "", "Problem", "", "", "", "", e });
            int step = 0;
            var order = plan.Steps.Select(s =>
            {
                step++;
                var first = s[0];
                var what = first.Extra != null ? "Files and N:N links" : first.Deferred ? "Set links after all records exist" : "Create or update";
                return new[] { step.ToString(), first.Extra != null ? "" : first.Item.Source.Table, what,
                    s.Count(c => c.Create).ToString(), s.Count(c => !c.Create && !c.Deferred && c.Extra == null).ToString(), s.Count(c => c.Deferred || c.Extra != null).ToString() };
            }).ToList();
            var sheets = new List<Output.Sheet>
            {
                new Output.Sheet { Name = "Summary", Headers = new[] { "Item", "Value" }, Rows = summary },
                new Output.Sheet { Name = "Rows", Headers = new[] { "File", "Row", "Table", "Result", "Duplicate check", "Dataverse record", "Changes", "Last changed in Dataverse", "Details" }, Rows = detail }
            };
            if (order.Count > 0) sheets.Add(new Output.Sheet { Name = "Order of writes", Headers = new[] { "Step", "Table", "What", "Create", "Update", "Links and files" }, Rows = order });
            if (plan.Warnings.Count > 0) sheets.Add(new Output.Sheet { Name = "Notes", Headers = new[] { "Note" }, Rows = plan.Warnings.Select(w => new[] { w }).ToList() });
            Output.WriteBook(path, sheets);
        }
    }
}
