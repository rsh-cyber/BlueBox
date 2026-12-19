using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class RoundTests
{
    internal static void Run(Action<string, Action> test, string root)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "rounds [試] ' " + Guid.NewGuid().ToString("N")[..6])).FullName;
        string package = Path.Combine(work, "kit");
        string cli = Task032WorkspaceTests.CopyCli(package);
        string sentinel = "old-private-" + Guid.NewGuid().ToString("N");
        string legacy = package + "-运行";
        foreach (var leaf in new[] { "work", "evidence", "state", "project", "staging" })
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(legacy, leaf)).FullName, sentinel), leaf);

        test("Round / ordinary CLI keeps default state, optional receipts and closed blind controls", () =>
        {
            var ordinary = InvokeFrom(cli, "workspace", "--quiet");
            Expect(ordinary, 0);
            Require(ordinary.Data.GetProperty("blindWorkspace").ValueKind == JsonValueKind.Null, "Normal build bound a blind round.");
            Expect(InvokeFrom(cli, "workspace", "--new-round", "--quiet"), 1);
            Expect(InvokeFrom(cli, "--receipts", Path.Combine(work, "normal-receipts"), "workspace", "--quiet"), 0);
        });
        File.WriteAllText(Path.Combine(package, BlindTestMode.MarkerFileName), BlindTestMode.MarkerValue);
        static string PathOf(JsonElement r, string property) => r.GetProperty(property).GetString()!;
        JsonElement Create()
        {
            var first = InvokeFrom(cli, "workspace", "--new-round", "--quiet");
            Expect(first, 0, "workspace");
            Require(!first.Json.ToString().Contains(sentinel), "Old filenames were exposed.");
            var round = first.Data.GetProperty("blindWorkspace");
            Require(round.GetProperty("writeVerified").GetBoolean() &&
                PathOf(round, "isolation").Contains("宿主未隔离"), "Write preflight or boundary absent.");
            foreach (var leaf in new[] { "work", "evidence", "state", "projects", "staging" })
                Require(!Directory.EnumerateFileSystemEntries(PathOf(round, leaf)).Any(), "New round leaked old or preflight files.");
            return round;
        }
        test("Round / three clean starts, explicit resume, parallel rounds, no legacy paths or silent fallbacks", () =>
        {
            var a = Create();
            var b = Create();
            var c = Create();
            var jobs = new[] { Task.Run(Create), Task.Run(Create) };
            var rounds = new[] { a, b, c, jobs[0].Result, jobs[1].Result };
            Require(rounds.Select(r => PathOf(r, "roundId")).Distinct().Count() == 5, "Round IDs reused.");
            File.WriteAllText(Path.Combine(PathOf(a,"work"), sentinel), "a");
            string id = PathOf(a,"roundId");
            var resume = InvokeFrom(cli, "--round", id, "workspace", "--quiet");
            Expect(resume, 0);
            Require(PathOf(resume.Data.GetProperty("blindWorkspace"), "root") == PathOf(a, "root"), "Resume switched roots.");
            Require(!InvokeFrom(cli,"workspace","--quiet").Json.ToString().Contains(id), "A last-used round was shared.");
            Require(InvokeFrom(cli, "--round", id, "workspace", "--settings-path", PathOf(b,"settings"), "--quiet").ExitCode != 0,
                "Cross-round settings accepted.");
            Require(InvokeFrom(cli, "--round", id, "inspect", PathOf(b,"work"), "--quiet").ExitCode != 0, "Cross-round input accepted.");
            Require(InvokeFrom(cli, "--round", id, "inspect", legacy, "--quiet").ExitCode != 0, "Legacy input accepted.");
            Require(InvokeFrom(cli, "--round", Guid.NewGuid().ToString("N"), "workspace", "--quiet").ExitCode != 0,
                "Missing round was recreated.");
            Require(InvokeFrom(cli, "decode", cli, "--output", Path.Combine(work, "unexpected"), "--quiet").ExitCode != 0 &&
                !Directory.Exists(Path.Combine(work, "unexpected")), "Unbound mutator created output.");
            foreach (string file in Directory.EnumerateFiles(legacy, "*", SearchOption.AllDirectories))
                Require(Path.GetFileName(file) == sentinel && File.ReadAllText(file) == Directory.GetParent(file)!.Name, "Old evidence changed.");
        });
        test("Round / issue preparation writes only to the explicitly leased state, never to another round", () =>
        {
            var a = Create();
            var b = Create();
            string[] prefix = ["--round", PathOf(a, "roundId")];
            string report = Path.Combine(PathOf(a, "evidence"), "issue.json");
            string foreign = Path.Combine(PathOf(b, "evidence"), "other.json");
            var payload = new { command = "extract", exitCode = 2, data = new { outcome = "partial" } };
            DataJson.Save(report, payload);
            DataJson.Save(foreign, payload);
            string[] prepare = ["issue-proposal", "prepare", report, "--quiet"];
            string outsider = Path.Combine(work, "unbound-write");
            Expect(InvokeFrom(cli, [..prepare, "--portable-root", outsider]), 1);
            using (var client = new Task031McpClient(work, executable: cli))
            {
                client.Initialize();
                client.Call("bluebox_issue_proposal_prepare", new { report = payload }, exitCode: 1);
                client.End();
            }
            Require(!Directory.Exists(outsider) && !Directory.Exists(Path.Combine(package + "-轮次", "未绑定")),
                "An unbound request wrote into a workspace.");
            Expect(InvokeFrom(cli, [..prefix, ..prepare, "--portable-root", PathOf(b, "state")]), 1);
            foreach (var operation in new[] { "prepare", "submit", "revise" })
            {
                string[] revision = operation == "revise" ? ["--id", new string('a',32), "--revision", "1"] : [];
                var reply = InvokeFrom(cli, [..prefix, "issue-proposal", operation, foreign, ..revision, "--quiet"]);
                Expect(reply, 1);
                Require(reply.Json.GetProperty("error").GetProperty("message").GetString()!.Contains("其他轮次"),
                    "An out-of-round path reached the feedback reader.");
            }
            string lease = Path.Combine(PathOf(a, "root"), ".writer");
            using (File.Open(lease, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                Expect(InvokeFrom(cli, [..prefix, ..prepare]), 1);
            File.Delete(lease);
            Require(!Directory.EnumerateFileSystemEntries(PathOf(a, "state")).Any(), "Preparation wrote despite an active lease.");
            Expect(InvokeFrom(cli, [..prefix, ..prepare]), 0);
            Require(Directory.EnumerateFiles(PathOf(a, "state"), "*", SearchOption.AllDirectories).Any() &&
                !Directory.EnumerateFileSystemEntries(PathOf(b, "state")).Any(), "Evidence was stored outside its bound state.");
        });
        test("Round / desktop scan refuses to overwrite the game, software, existing evidence or another round", () =>
        {
            var round = new BlindRoundPaths(package);
            string sample = Directory.CreateDirectory(Path.Combine(work, "sample")).FullName;
            string existing = Path.Combine(work, "keep.json");
            File.WriteAllText(existing, sentinel);
            foreach (var rejected in new[] { "", "relative.json", existing, Path.Combine(package, "out.json"),
                         Path.Combine(legacy, "out.json"), Path.Combine(sample, "out.json"), Path.Combine(round.Evidence, "out.json") })
            {
                bool refused = false;
                try { _ = round.NewScanReport(sample, rejected); }
                catch (Exception error) when (error is ArgumentException or IOException) { refused = true; }
                Require(refused, "Accepted invalid scan report " + rejected);
            }
            string target = Path.Combine(work, "fresh-report.json");
            Require(round.NewScanReport(sample, target) == target && !File.Exists(target), "Preflight wrote a report.");
            File.WriteAllText(target, sentinel);
            bool protectedExisting = false;
            try { round.SaveScanReport(sample, target, new { filesVisited = 0 }); }
            catch (Exception error) when (error is ArgumentException or IOException) { protectedExisting = true; }
            Require(protectedExisting && File.ReadAllText(target) == sentinel && File.ReadAllText(existing) == sentinel,
                "A newly occupied destination was overwritten.");
            string fresh = Path.Combine(work, "safe-report.json");
            round.SaveScanReport(sample, fresh, new { filesVisited = 3 });
            Require(DataJson.Load<JsonElement>(fresh).GetProperty("filesVisited").GetInt32() == 3, "No independent scan report.");
        });
        test("Round / immutable raw CLI and MCP receipts, explicit replay, interrupted receipt is never replaced", () =>
        {
            var round = Create();
            string id = PathOf(round, "roundId");
            string receipts = Path.Combine(PathOf(round, "evidence"), "receipts");
            string[] prefix = ["--round", id, "--receipts", receipts];
            var response = InvokeFrom(cli, [..prefix, "workspace", "--quiet"]);
            Expect(response, 0);
            var first = Directory.GetFiles(receipts, "*.raw.json").Single();
            Require(File.ReadAllBytes(first).SequenceEqual(response.Stdout), "Raw CLI response differs.");
            string summary = Directory.GetFiles(receipts, "*.summary.json").Single();
            string prior = JsonDocument.Parse(File.ReadAllBytes(summary)).RootElement.GetProperty("receiptId").GetString()!;
            Require(response.Json.GetProperty("receiptId").GetString() == prior, "Missing trace link in CLI response.");
            File.Delete(summary);
            var replay = InvokeFrom(cli, [..prefix, "--recheck", prior, "workspace", "--quiet"]);
            Expect(replay, 0);
            Require(!File.Exists(summary) && File.ReadAllBytes(first).SequenceEqual(response.Stdout) &&
                File.ReadAllText(Directory.GetFiles(receipts, "*.summary.json").Single()).Contains(prior), "First evidence overwritten.");
            var invalid = InvokeFrom(cli, [..prefix, "workspace", "--portable-root", work, "--quiet"]);
            Expect(invalid, 1);
            using var mcp = new Task031McpClient(work, executable: cli, prefix: prefix);
            mcp.Initialize();
            var data = mcp.Call("bluebox_workspace", new { }).GetProperty("data");
            Require(PathOf(data.GetProperty("blindWorkspace"), "roundId") == id, "MCP resolved a different round.");
            Require(Directory.GetFiles(receipts, "*.raw.json").Length == 4, "Tool call or error receipt missing.");
            var blocked = Path.Combine(PathOf(round, "work"), "bad-receipts");
            Require(InvokeFrom(cli, "--round", id, "--receipts", blocked, "workspace", "--quiet").ExitCode != 0 &&
                !Directory.Exists(blocked), "Unscoped evidence path accepted.");
            string script = Path.Combine(PathOf(round, "work"), "external.json");
            DataJson.Save(script, new { scriptSha256 = new string('1',64), status = "cancelled", elapsedMs = 3250 });
            var record = InvokeFrom(cli, [..prefix, "workspace", "--record-external", script, "--quiet"]);
            Expect(record, 0);
            Require(record.Data.GetProperty("authority").GetString() == "self-reported" &&
                record.Data.GetProperty("status").GetString() == "unknown" &&
                !record.Data.GetProperty("independentlyVerified").GetBoolean(), "Unconfirmed cancellation asserted as fact.");
            DataJson.Save(script, new { scriptSha256 = new string('2',64), status = "completed", elapsedMs = 1200, hostExitCode = 0 });
            var finished = InvokeFrom(cli, [..prefix, "workspace", "--record-external", script, "--quiet"]);
            Expect(finished, 0);
            Require(finished.Data.GetProperty("status").GetString() == "completed", "Explicit external status lost.");
            DataJson.Save(script, new { scriptSha256 = new string('1',64), status = "completed", elapsedMs = 1, scriptBody = sentinel });
            var rejected = InvokeFrom(cli, [..prefix, "workspace", "--record-external", script, "--quiet"]);
            Require(rejected.ExitCode != 0 && !rejected.Json.ToString().Contains(sentinel), "Raw script content was accepted.");
            Require(InvokeFrom(cli, [..prefix, "workspace", "--record-external", first, "--quiet"]).ExitCode != 0,
                "External statement from outside work was accepted.");
        });
        test("Round / fail closed on changed binding, lost directory and write-preflight errors", () =>
        {
            var broken = Create();
            string marker = Path.Combine(PathOf(broken,"root"), "round.json");
            File.WriteAllText(marker, "{}");
            Require(InvokeFrom(cli,"--round",PathOf(broken,"roundId"),"workspace","--quiet").ExitCode != 0, "Invalid binding accepted.");
            var missing = Create();
            Directory.Delete(PathOf(missing, "work"));
            Require(InvokeFrom(cli,"--round",PathOf(missing,"roundId"),"workspace","--quiet").ExitCode != 0 &&
                !Directory.Exists(PathOf(missing,"work")), "Missing directory recreated.");
            string target = Path.Combine(work, "file-not-directory");
            File.WriteAllText(target, sentinel);
            try { BlindRoundPaths.VerifyWritable(target); throw new InvalidDataException("False positive write probe."); }
            catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { }
            Require(File.ReadAllText(target) == sentinel, "Failed preflight changed unrelated file.");
        });
        test("Round / repeated stale progress cannot postpone cooperative cancellation", () =>
        {
            using var watch = new ExplorationBudget(CancellationToken.None, null,
                TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(10));
            var stalled = new WorkProgress { Stage = "sample", Current = 1, Total = 4 };
            for (int i = 0; i < 100 && !watch.Token.IsCancellationRequested; i++)
            {
                watch.Report(stalled);
                Thread.Sleep(10);
            }
            Require(watch.Token.IsCancellationRequested, "Stale reports kept a stalled probe alive.");
        });
    }
}
