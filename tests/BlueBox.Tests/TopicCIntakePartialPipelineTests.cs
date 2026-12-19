using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeTests
{
    private static void PartialPipelineTests(string root, Action<string, Action> test)
    {
        foreach (string outcome in new[] { "verified", "partial", "mac-mismatch", "io-error", "no-good-input" })
            test("TASK-090 pipeline rejects only authenticated bad members / " + outcome,
                () => PartialPipeline(Path.Combine(root, "pipeline-" + outcome), outcome));
        test("TASK-091 orphan patches stay rejected while a valid base lets script audit finish",
            () => PartialPipeline(Path.Combine(root, "pipeline-orphans"), "orphans"));
        foreach (string outcome in new[] { "partial", "mac-mismatch", "io-error", "no-good-input" })
            test("TASK-097 standalone edition propagates authenticated rejection / " + outcome,
                () => PartialPipeline(Path.Combine(root, "edition-" + outcome), outcome, standalone: true));
    }

    private static void PartialPipeline(string root, string outcome, bool standalone = false)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
        string component = Path.Combine(source, "holder.exe");
        File.WriteAllText(component, "offline fixture only");
        File.WriteAllBytes(Path.Combine(stage, "drip_program.json"), TopicCDripTests.CreateJson());
        var paths = new Dictionary<string, string> { ["data"] = Path.Combine(source, "data.xp3") };
        Task067Xp3ModernTests.WriteCoHx(paths["data"], Task024ProjectTests.Picture(37), 0,
            outcome switch { "mac-mismatch" => "tag", "verified" or "orphans" => "valid-0", _ => "damaged-member" },
            protectedStartup: true);
        if (outcome != "no-good-input")
        {
            paths.Add("story", Path.Combine(source, "scn.xp3"));
            Task067Xp3ModernTests.WriteCoPackedPlain(paths["story"],
                ("story.ks", "[speaker name=案内][voice storage=track]台詞[p]\n旁白[p]"u8.ToArray()),
                ("event.pimg", TopicCComposePlanTests.Fixture("csv-stack")),
                (outcome == "orphans" ? "unrelated.csv" : "imagediffmap.csv",
                    "e,event,seton,detail:face:base\na,event,seton,off:base"u8.ToArray()),
                ("compiled.psb", PsbScenarioTests.ScenarioFixture(2)));
        }
        var binding = new CoTaskBinding("scan", Guid.NewGuid().ToString("N"), "", Path.Combine(root, "output"),
            source, 0, "task090", "", stage, paths, Tools, new(TimeSpan.FromMinutes(4), 32, 64L << 20, 64, 2))
        {
            Components = new() { [CoHxPlan.Component] = component },
            HxPlan = new(new string('A', 32), new string('B', 64), SafeFiles.HashFile(component), [.. paths.Keys])
        };
        int attempts = 0;
        using var worker = new CoWorkerHost(Worker, stage)
        {
            ExtractionLimits = new(Available: () => standalone && outcome == "io-error" && ++attempts == 3
                ? throw new IOException() : long.MaxValue),
            CompositionLimits = new(Writing: () => { if (outcome == "io-error") throw new IOException(); })
        };
        using var task = new CoTaskPolicy(binding, worker);
        Require(task.Decide(true, [.. paths.Keys], Tools, CoWritePolicy.StageOnly, false, [CoHxPlan.Component]),
            "Synthetic pipeline grant rejected.");
        worker.SetProfileConsent(true);
        if (standalone)
        {
            var response = Send(task, new("invoke", task.TaskId, "edition", ToolId: CoHxPlan.Extract, Scope: "edition"));
            var sent = JsonSerializer.Deserialize<CoTaskReply>(JsonSerializer.Serialize(response, CoTaskWire.Json),
                CoTaskWire.Json)!.Step!.HxExtract!;
            string expected = outcome == "no-good-input" ? "adler-mismatch" : outcome;
            Require(worker.ActualProcessStartCount == 0 && sent.Status == expected &&
                response.Ok == (expected == "partial"), $"Outcome {outcome}, code {response.Code}, status {sent.Status}");
            if (response.Ok)
            {
                Require(response.Code == "partial" && sent is { ExtractedCount: 4, FailedCount: 1,
                    RejectedChecksumCount: 1, PartialPackages: ["data.xp3"], FailedMembersTruncated: false,
                    FailedMembers: [{ Archive: "data.xp3", OuterIndex: 1, Status: "adler-mismatch" }] } &&
                    task.Snapshot().FilesLeft == 60, "Incomplete standalone rejection or wrong quota");
                var rejected = File.ReadLines(Path.Combine(stage, sent.Manifest))
                    .Select(line => JsonSerializer.Deserialize<CoHxReceipt>(line, CoTaskWire.Json)!)
                    .Single(row => row.Identity.Archive == "data.xp3");
                Require(rejected is { RelativePath: "", Bytes: 0, Status: "adler-mismatch" }, "Rejected member escaped");
            }
            else Require(sent.PartialPackages.Length == 0, "Fatal failure downgraded");
            DataJson.Save(Path.Combine(root, "outcome.json"), new { response.Ok, sent.Status, sent.ExtractedCount,
                sent.RejectedChecksumCount, sent.PartialPackages, sent.FailedMembers });
            return;
        }
        var reply = Send(task, new("invoke", task.TaskId, "pipe", ToolId: CoHxPlan.Pipeline, MaxImages: 1));
        string detail = JsonSerializer.Serialize(reply.Step, CoTaskWire.Json);
        var step = JsonSerializer.Deserialize<CoTaskReply>(JsonSerializer.Serialize(reply, CoTaskWire.Json),
            CoTaskWire.Json)!.Step;
        var pipeline = step?.HxPipeline ?? throw new Exception("Missing pipeline receipt " + reply.Code);
        Require(worker.ActualProcessStartCount == 0 && !Directory.EnumerateFiles(stage, "*.part",
            SearchOption.AllDirectories).Any(), "Unexpected process or temporary file.");
        if (outcome == "mac-mismatch")
        {
            Require(!reply.Ok && pipeline is { Status: "mac-mismatch", CompletedStages.Length: 0,
                    PartialPackages.Length: 0, FailedMembers.Length: 0 } &&
                step is { HxExtract.Packages.Count: 1, HxCompose: null, HxScriptVoice: null }, detail);
            return;
        }
        var member = File.ReadLines(Path.Combine(stage, "co-extract-manifest.jsonl"))
            .Select(line => JsonSerializer.Deserialize<CoHxReceipt>(line, CoTaskWire.Json)!)
            .Single(row => row.Identity.Archive == "data.xp3");
        Require(member.Identity is { OuterIndex: 1, StoredName: "startup.tjs", FilterFlag: 0, ArchiveSlot: 0 }, detail);
        if (outcome == "orphans")
        {
            Require(reply.Ok && reply.Code == "partial" && pipeline is { Status: "partial", FailedCount: 0,
                    CompletedStages: [CoHxPlan.Extract, CoHxPlan.Compose, CoHxPlan.Audit] } &&
                step is { HxCompose: { Status: "partial", ComposedCount: 1, UncomposableCount: 3, DecodeFailed: 0 },
                    HxScriptVoice: { MainDialogueCount: 5, NamedLineCount: > 0, SpeakerCount: > 0 } }, detail);
            var replay = Send(task, new("invoke", task.TaskId, "resume", ToolId: CoHxPlan.Compose,
                Scope: "staged", MaxImages: 1));
            Require(replay.Ok && replay.Code == "partial" && replay.Step?.HxCompose is
                { SkippedExistingCount: 1, UncomposableCount: 3, ComposedCount: 0, BytesWritten: 0 }, replay.Code);
            return;
        }
        if (outcome == "verified")
        {
            Require(reply.Ok && pipeline is { Status: "verified", FailedCount: 0, FilesWritten: 6 } &&
                member.Status == "verified" && member.ActualAdler32 == member.Identity.ExpectedAdler32, detail);
            return;
        }
        Require(member is { Status: "adler-mismatch", RelativePath: "", Bytes: 0 } &&
            pipeline is { FailedCount: 1, PartialPackages: ["data.xp3"], FailedMembersTruncated: false,
                FailedMembers: [{ Archive: "data.xp3", OuterIndex: 1, Status: "adler-mismatch" }] } &&
            pipeline.FailedMembers[0].ExpectedAdler32 != pipeline.FailedMembers[0].ActualAdler32 &&
            step?.HxExtract is { FailedCount: 1, Status: "adler-mismatch" } &&
            step.HxExtract.Packages.Single(p => p.Archive == "data.xp3") is
                { AuthenticatedRecords: 1, ExtractedCount: 0, FailedCount: 1 }, detail);
        if (outcome == "no-good-input")
            Require(!reply.Ok && pipeline is { Status: "adler-mismatch", CompletedStages.Length: 0, FilesWritten: 0 }
                && step is { HxCompose: null, HxScriptVoice: null }, detail);
        else if (outcome == "io-error")
            Require(!reply.Ok && pipeline is { Status: "io-error", CompletedStages: [CoHxPlan.Extract] }
                && step is { HxScriptVoice: null }, detail);
        else
            Require(reply.Ok && reply.Code == "partial" && pipeline is { Status: "partial", FilesWritten: 5,
                    CompletedStages: [CoHxPlan.Extract, CoHxPlan.Compose, CoHxPlan.Audit] } &&
                step is { HxExtract.ExtractedCount: 4, HxCompose.ComposedCount: 1, HxScriptVoice.MainDialogueCount: 5 } &&
                task.Snapshot().FilesLeft == 59, detail);
    }
}
