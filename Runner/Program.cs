using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.Xrm.Tooling.Connector;

[assembly: System.Reflection.AssemblyVersion("1.2026.12.3")]
[assembly: System.Reflection.AssemblyTitle("Dataverse Migration Studio runner")]

namespace MigrationStudio
{
    // Runs a saved project without XrmToolBox: reload the files, check, write only what changed, save a report.
    // Exit codes: 0 done, 2 Check found problems (nothing written), 3 some writes failed, 1 could not start.
    static class Program
    {
        const string Usage =
            "DmsRunner run <project.dms.xml> [--check-only] [--report <folder>] [--parallel 1-4] [--connection-env NAME]\n\n" +
            "The connection string is read from the environment variable DMS_CONNECTION (or NAME), for example:\n" +
            "  AuthType=ClientSecret;Url=https://contoso.crm.dynamics.com;ClientId=...;ClientSecret=...\n";

        static int Main(string[] args)
        {
            if (args.Length < 2 || args[0] != "run") { Console.Error.WriteLine(Usage); return 1; }
            var projectPath = Path.GetFullPath(args[1]);
            bool checkOnly = args.Contains("--check-only");
            string Option(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
            var reports = Option("--report") ?? Path.Combine(Path.GetDirectoryName(projectPath), "Reports");
            int parallel = Math.Max(1, Math.Min(4, int.TryParse(Option("--parallel"), out var n) ? n : 1));
            var connection = Environment.GetEnvironmentVariable(Option("--connection-env") ?? "DMS_CONNECTION");
            if (string.IsNullOrWhiteSpace(connection)) { Console.Error.WriteLine("No connection string. " + Usage); return 1; }

            try
            {
                var client = new CrmServiceClient(connection);
                if (!client.IsReady) { Console.Error.WriteLine("Could not connect: " + client.LastCrmError); return 1; }
                Log("Connected to " + client.ConnectedOrgFriendlyName);

                var project = Project.Load(projectPath);
                foreach (var s in project.Sources)
                    if (!Path.IsPathRooted(s.Path)) s.Path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(projectPath), s.Path));
                var files = project.Sources.ToDictionary(s => s, s => { Log("Reading " + s.Path); return Input.Load(s); });

                var store = new Dataverse(client);
                int shown = 0;
                var plan = new Planner(store).Build(project, files, CancellationToken.None, m => { if (shown++ % 50 == 0) Log(m); });
                Directory.CreateDirectory(reports);
                var stamp = DateTime.Now.ToString("yyyy-MM-dd HHmm");
                var reportFile = Path.Combine(reports, "Check report " + stamp + ".xlsx");
                Report.Write(reportFile, plan, client.ConnectedOrgFriendlyName, projectPath);
                Log("Report: " + reportFile);
                Log(plan.Rows.Count(r => r.Result == "Create") + " new, " + plan.Rows.Count(r => r.Result == "Update") + " updates, " +
                    plan.Rows.Count(r => r.Result == "No change") + " unchanged, " + plan.Errors.Count + " problems.");
                foreach (var w in plan.Warnings) Log("Note: " + w);
                if (plan.Errors.Count > 0)
                {
                    foreach (var e in plan.Errors.Take(20)) Console.Error.WriteLine("Problem: " + e);
                    Log("Nothing was written because Check found problems.");
                    return 2;
                }
                if (checkOnly || !plan.Changes.Any()) { Log(checkOnly ? "Check only: nothing written." : "Nothing to write."); return 0; }

                var log = Path.Combine(reports, "Run log " + stamp + ".csv");
                try { plan.Run(store, CancellationToken.None, Log, new ManualResetEventSlim(true), parallel); }
                finally
                {
                    File.WriteAllLines(log, new[] { "File row,Table,Action,Record ID,Result" }.Concat(plan.Changes.Select(c =>
                        string.Join(",", new[] { c.Item.Label, c.Item.Source.Table, c.Action, c.Item.Id == Guid.Empty ? "" : c.Item.Id.ToString(), c.State }.Select(Csv)))), new UTF8Encoding(true));
                    Log("Log: " + log);
                }
                return plan.Changes.All(c => c.State == "Written") ? 0 : 3;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.GetBaseException().Message);
                return 1;
            }
        }

        static void Log(string message) => Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + "  " + message);
        static string Csv(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
    }
}
