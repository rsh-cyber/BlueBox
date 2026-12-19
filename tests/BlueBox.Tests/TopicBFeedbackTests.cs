using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows.Controls;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static class TopicBFeedbackTests
{
    private const string Endpoint = "https://feedback.example.invalid/v1/events";
    private sealed class LocalReceiver : HttpMessageHandler
    {
        internal string? Received;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/health")
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"githubConfigured":true,"issueEvidenceVersion":2,"supportedKinds":["issue-proposal"]}""") };
            Require(request.RequestUri?.AbsoluteUri == Endpoint && request.Method == HttpMethod.Post, "Wrong endpoint");
            Received = await request.Content!.ReadAsStringAsync(token).ConfigureAwait(false);
            return new(HttpStatusCode.Accepted) { Content = new StringContent("""{"ok":true,"status":"created","issueNumber":72}""") };
        }
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        var work = Directory.CreateDirectory(Path.Combine(root, "topic-b-feedback")).FullName;
        var game = new GameCandidate { Root = work, EngineId = "kirikiri", Title = "Test" };
        static PackageCoverage DirectoryStop(string source, int count) => new()
        {
            Source = source, Format = "XP3", DirectoryReadable = true, RejectedEntries = count,
            Warning = "private-warning", Xp3Protection = new(count - 1, new Dictionary<string, int>(),
                "profile-unverified", null, 0, 0, 0, null, [])
        };
        var focus = DirectoryStop("private-a/evimage.xp3", 106);
        var store = new IssueProposalStore(work);
        static JsonElement Report(PackageCoverage[] rows) => JsonSerializer.SerializeToElement(new
        {
            schemaVersion = 1, command = "extract", data = new { assets = 262, packages = new { coverage = rows } }
        }, DataJson.LineOptions);

        test("Topic B outer XP3 directory accepted with pre-entry rejections is a directory failure", () =>
        {
            Require(DesktopTelemetry.IsIncompleteArchive(focus), "A pre-entry XP3 failure was skipped.");
            var failure = DesktopTelemetry.ArchiveFailure(game, focus);
            Require(failure.ErrorStage == TelemetryErrorStage.Directory && failure.RejectedEntries == 106,
                "Directory rejections were attributed to entry extraction.");
            var ok = DirectoryStop("untested.xp3", 6);
            ok.RejectedEntries = 0;
            Require(!DesktopTelemetry.IsIncompleteArchive(ok), "Untested profile alone is not an extraction failure.");
        });
        test("Topic B package target survives noisy archive failures and 64-fact budget", () =>
        {
            var noisy = Enumerable.Range(0, 12).Select(i => new PackageCoverage { Source = $"private-{i}.zip",
                Format = "ZIP", DirectoryReadable = true, Attempted = true, DirectoryEntries = 2000, RejectedEntries = 2000 });
            var evidence = store.Prepare(Report([.. noisy, focus]), true);
            Require(evidence.Facts.Any(f => f.Name == "source1.rejectedEntries" && f.Value == "106") &&
                evidence.Facts.Any(f => f.Name == "source1.attempted" && f.Value == "false") &&
                evidence.Facts.Length <= 64 && evidence.Missing.Contains("additionalFacts"),
                "Periphery or high-volume rows displaced the unattempted target.");
            var draft = IssueProposalRouting.DraftFor(evidence);
            Require(draft.Actual.Contains("未开始") && !draft.Actual.Contains("成员被拒绝，旧记录") &&
                !JsonSerializer.Serialize(evidence).Contains("private-"), "Draft blamed entry extraction or exposed the source.");
        });

        // Reconstruct the reported counts only, without game files or private paths.
        var smaller = DirectoryStop("private-b/evimage.xp3", 106);
        smaller.Warning = "Hxv4 未找到通过结构校验的索引配置 private-evidence";
        var larger = DirectoryStop("private-c/evimage.xp3", 118);
        larger.Warning = smaller.Warning;
        var zip = new PackageCoverage { Source = "private-patch.zip", Format = "ZIP", PeripheralKind = "patch",
            DirectoryReadable = true, DirectoryEntries = 800, RejectedEntries = 800, Attempted = true };
        var payload = new PackageCoverage { Source = "private-a/data.xp3", Format = "XP3", DirectoryReadable = true,
            DirectoryEntries = 12, Attempted = true };
        var report = Report([zip, larger, smaller, payload]);
        var selectedId = IssueProposalRouting.PackageId(smaller.Source)!;
        test("Topic B automated selection picks distinct critical failures and redacts the package name", () =>
        {
            var failures = DesktopTelemetry.SelectFailures(game, [zip, smaller, larger, payload]).ToArray();
            Require(failures.Length == 2 && failures[0].RejectedEntries == 118 &&
                failures[0].Target?.SelectionReason == "name-index" && failures[1].TotalEntries == 12 &&
                failures[1].ErrorStage == TelemetryErrorStage.Entry, "Duplicate or peripheral failure displaced a distinct critical fault.");
            var targeted = TelemetrySanitizer.CreateExtractFailure(DesktopTelemetry.ArchiveFailure(game, smaller));
            byte[] bytes = TelemetrySanitizer.ValidateAndSerialize(targeted);
            var safe = TelemetrySanitizer.ReadValidated(bytes).Payload;
            Require(safe.GetProperty("target").GetProperty("relativeNameSha256").GetString() == selectedId &&
                !safe.GetProperty("target").GetProperty("attempted").GetBoolean() && !safe.TryGetProperty("diagnostics", out _) &&
                !safe.GetRawText().Contains("private-") && !safe.GetRawText().Contains("evimage"), "Unredacted target or inferred entry diagnostics.");
            File.WriteAllBytes(Path.Combine(work, "targeted-automatic.json"), bytes);
            var unknown = store.Prepare(Report([payload]));
            var actual = IssueProposalRouting.DraftFor(unknown).Actual;
            Require(actual.Contains("具体原因未记录") && actual.Contains("12") && !actual.Contains("保护") && !actual.Contains("加密"),
                "Twelve entries with no exports do not prove protection.");
        });
        test("Topic B exact relative names, CLI and MCP select the same package across subdirectories", () =>
        {
            var executable = Task032WorkspaceTests.CopyCli(Path.Combine(work, "cli"));
            string input = Path.Combine(work, "rebuilt-history.json");
            DataJson.Save(input, report);
            var result = InvokeFrom(executable, "issue-proposal", "prepare", input, "--target-package", smaller.Source, "--quiet");
            Expect(result, 0, "issue-proposal prepare");
            var local = store.PrepareFile(input, smaller.Source);
            using var mcp = new Task031McpClient(work, executable: executable);
            mcp.Initialize();
            var prepared = mcp.Call("bluebox_issue_proposal_prepare", new { report, targetPackage = smaller.Source.Replace('/', '\\') }).GetProperty("data");
            Require(prepared.GetProperty("evidenceId").GetString() == local.EvidenceId &&
                result.Data.GetProperty("evidenceId").GetString() == local.EvidenceId &&
                IssueProposalRouting.TargetId(local) == selectedId && result.Data.GetProperty("template").GetProperty("actual").GetString()!.Contains("106"),
                "Manual target identity diverged between report, CLI and MCP.");
            foreach (string invalid in new[] { "evimage.xp3", "../private-b/evimage.xp3", "missing.xp3", @"C:\private\evimage.xp3" })
            {
                try { store.Prepare(report, targetPackage: invalid); throw new InvalidOperationException("Invalid or ambiguous selector accepted."); }
                catch (ArgumentException) { }
            }
        });
        test("Topic B desktop switch refreshes facts before creating a draft", () =>
        {
            var original = store.Prepare(report, observed: true);
            var editor = new IssueProposalWindow(store, original, input: report);
            try
            {
                var picker = (ComboBox)editor.FindName("TargetPackage");
                var facts = (TextBox)editor.FindName("Facts");
                Require(((IssuePackageChoice)picker.SelectedItem).Source == larger.Source, "Wrong default package.");
                picker.SelectedItem = picker.Items.Cast<IssuePackageChoice>().Single(c => c.Source == smaller.Source);
                Require(facts.Text.Contains(selectedId) && facts.Text.Contains("source1.rejectedEntries = 106") &&
                    ((TextBlock)editor.FindName("TargetDetail")).Text.Contains("手动选包") && !facts.Text.Contains("private-"),
                    "Picker changed without updating facts, or leaked the source.");
            }
            finally { editor.Close(); }
        });
        test("Topic B preview, offline export and simulated delivery retain the selected index failure", () =>
        {
            var evidence = store.Prepare(report, targetPackage: smaller.Source);
            var draft = IssueProposalRouting.DraftFor(evidence);
            Require(draft.Actual.Contains("名称索引") && draft.Actual.Contains("106") && !draft.Actual.Contains("118 项") &&
                !draft.Actual.Contains("配置不匹配"), "Wrong target or unsupported conclusion.");
            var proposal = store.Submit(draft);
            var receiver = new LocalReceiver();
            using var client = new IssueProposalDelivery(work, receiver);
            var preview = client.PreviewApproval(proposal.ProposalId, proposal.Revision, Endpoint);
            Require(receiver.Received == null && client.Get(proposal.ProposalId) == null &&
                preview.Json.Contains(selectedId) && !preview.Json.Contains("private-") && !preview.Json.Contains("evimage"), "Preview leaked data or sent early.");
            var queued = client.ApproveAndEnqueue(preview, Endpoint);
            var export = Path.Combine(work, "targeted-offline.md");
            store.Export(proposal.ProposalId, proposal.Revision, export);
            var delivered = client.SendAsync(queued, Endpoint).GetAwaiter().GetResult();
            Require(delivered.IssueNumber == 72 && receiver.Received == preview.Json &&
                File.ReadAllText(export).Contains(selectedId), "Reviewed bytes changed or offline evidence lost the target.");
            File.WriteAllText(Path.Combine(work, "targeted-manual.json"), preview.Json);
        });
    }
}
