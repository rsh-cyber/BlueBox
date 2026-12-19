using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static class ArchiveFeedbackTests
{
    internal static void Run(string work, Action<string, Action> test)
    {
        test("1.1.3 ordinary XP3 extraction retains 105 originals and both feedback paths identify the nested index failure", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(work, "feedback-game")).FullName;
            byte[] data = new byte[64];
            "PSB\0"u8.CopyTo(data);
            data[4] = 6;
            Xp3MappedTests.WriteMappedPackage(Path.Combine(folder, "data.xp3"), Enumerable.Range(0, 105)
                .Select(i => ($"private-folder/private-member-{i}.pimg", data, data)).ToArray());
            var game = new GameScanner().Scan(folder).Candidates.Single(g => g.EngineId == "kirikiri");
            var session = new ExtractionService().Extract(game, Path.Combine(work, "feedback-project"));
            var row = ProjectRepository.Open(session.Root).Document.PackageCoverage.Single(r => r.Format == "XP3");
            Require(row.DirectoryEntries == 105 && row.Exported == 105 && row.RejectedEntries == 105,
                $"Fixture produced {row.DirectoryEntries}/{row.Exported}/{row.RejectedEntries}");
            CheckPaths(game, row, "psb-index", "unsupported-version", "105", work);
        });
        test("1.1.3 counts only this run's affected parents and child output and rejects private diagnostic strings", () =>
        {
            AssetRecord Asset(string id,string name,string? parent=null) => new() { Id=id, Name=name, ParentResource=parent };
            var raw = new[] { Asset("a", "a.pimg"), Asset("b", "unrelated.pimg") };
            var result = ArchiveDiagnostic.Measure([new("a/layer1",false,"psb-layer","layer-decode-failed","a.pimg"),
                new("a/layer2",false,"psb-layer","layer-decode-failed","a.pimg")], raw,
                [..raw, Asset("c","ok.png","a.pimg"), Asset("d","old.png","a.pimg"), Asset("e","ok.png","unrelated.pimg")],
                new HashSet<string> { "a", "b", "c", "e" }, false)!.Single();
            Require(result is { Count: 2, RetainedOriginals: 1, DerivedOutputs: 1, Extension: ".pimg" }, "Affected parent accounting drifted");
            var store = new IssueProposalStore(Path.Combine(work, "invalid-diagnostics"));
            var row = new { attempted=true, directoryReadable=true, exported=105, unexported=0, rejectedEntries=105,
                diagnostics=new[]{new { stage="psb-index",reason="private-arbitrary-message",count=105,extension=".privateextension" }},
                warning="private-warning", rejectedSample=new { names=new[]{"private-filename"},byExtension=new Dictionary<string,int>{{".pimg",105}} }};
            var evidence = store.Prepare(JsonSerializer.SerializeToElement(new { command="extract", data=new { packages=new{coverage=new[]{row}} }}));
            string json=JsonSerializer.Serialize(evidence);
            Require(!json.Contains("private-") && !json.Contains("privateextension") && json.Contains("reason-unrecorded") &&
                json.Contains(".pimg") && !json.Contains("derived-output"), "Unknown historical output or private data became a fact");
        });
        test("1.1.3 zero export distinguishes missing reader evidence and XP3 profile observations", () =>
        {
            var game = new GameCandidate { Root = work, EngineId = "kirikiri", Title = "Feedback test" };
            var row = new PackageCoverage { Source = "private-folder/private-file.xp3", Format = "XP3",
                DirectoryReadable = true, DirectoryEntries = 12, Attempted = true };
            CheckPaths(game, row, "entry-output", "no-entry-produced", "12", work);
            row.Xp3Protection = new(12, new Dictionary<string, int>(), "profile-unverified", null, 4, 0, 0, null, []);
            CheckPaths(game, row, "xp3-profile", "profile-unverified", "12", work);
        });
    }

    private static void CheckPaths(GameCandidate game, PackageCoverage row, string stage, string reason, string count, string work)
    {
        var report = JsonSerializer.SerializeToElement(new { schemaVersion = 1, command = "extract", data = new {
            assets = row.Exported, packages = new { coverage = new[] { row } } } }, DataJson.LineOptions);
        var store = new IssueProposalStore(Path.Combine(work, "feedback-preview"));
        var evidence = store.Prepare(report, true);
        Require(evidence.Facts.Any(f => f.Value == reason) && evidence.Facts.Any(f => f.Value == stage),
            "Manual feedback missed " + stage + " / " + reason);
        var automatic = TelemetrySanitizer.CreateExtractFailure(DesktopTelemetry.ArchiveFailure(game, row));
        var detail = automatic.Payload.GetProperty("diagnostics")[0];
        Require(detail.GetProperty("stage").GetString() == stage && detail.GetProperty("reason").GetString() == reason &&
            detail.GetProperty("count").GetInt64().ToString() == count, "Automatic feedback missed the observed reason or count");
        if (stage == "psb-index")
            Require(detail.GetProperty("extension").GetString() == ".pimg" && detail.GetProperty("retainedOriginals").GetInt32() == 105 &&
                detail.GetProperty("derivedOutputs").GetInt32() == 0, "Nested outputs lost their parent scope");
        var draft = IssueProposalRouting.DraftFor(evidence);
        var proposal = store.Submit(draft);
        using var delivery = new IssueProposalDelivery(Path.Combine(work, "feedback-preview"));
        var preview = delivery.PreviewApproval(proposal.ProposalId, proposal.Revision, "https://feedback.example.invalid/v1/events");
        Require(preview.Json.Contains(reason) && !preview.Json.Contains("private-") && draft.Actual.Contains("目录"),
            "The one-submit preview lost evidence or required manual completion");
        File.WriteAllText(Path.Combine(work, stage + "-manual.json"), preview.Json);
        File.WriteAllBytes(Path.Combine(work, stage + "-automatic.json"), TelemetrySanitizer.ValidateAndSerialize(automatic));
        if (stage == "psb-index") Require(draft.Actual.Contains("保留 105 个") && draft.Actual.Contains("产出 0 个"),
            "Default draft did not explain original and derivative output");
        if (stage == "xp3-profile") Require(automatic.Payload.GetProperty("xp3").GetProperty("voteSamples").GetInt32() == 4,
            "Profile vote evidence missing");
        Require(!JsonSerializer.Serialize(evidence).Contains("private-") && !automatic.Payload.GetRawText().Contains("private-"),
            "A source or member name escaped the report");
    }
}
