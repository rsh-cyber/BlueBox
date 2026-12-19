using System.Diagnostics;
using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeTests
{
    private static void VoiceScope(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
        string portable = Directory.CreateDirectory(Path.Combine(root, "portable")).FullName;
        string component = Path.Combine(source, "inert.exe");
        File.WriteAllText(component, "offline fixture");
        File.WriteAllBytes(Path.Combine(stage, "drip_program.json"), TopicCDripTests.CreateJson());
        var paths = new Dictionary<string, string>
        {
            ["story"] = Path.Combine(source, "scn.xp3"), ["tracks"] = Path.Combine(source, "voice.xp3"),
            ["data"] = Path.Combine(source, "data.xp3")
        };
        Task067Xp3ModernTests.WriteCoHx(paths["data"], Task024ProjectTests.Picture(37), 0, "damaged-member",
            protectedStartup: true, ledgerFixture: true);
        Task067Xp3ModernTests.WriteCoPackedPlain(paths["story"],
            ("story.ks", "[speaker name=案内][voice storage=first]台詞[p]\n[speaker name=案内][voice storage=second]続き[p]"u8.ToArray()),
            ("readme.txt", "synthetic"u8.ToArray()));
        byte[] wav = Task030PatchTests.Wave();
        Task067Xp3ModernTests.WriteCoPackedPlain(paths["tracks"], ("voice/extras.wav", wav), ("voice/first.wav", wav),
            ("voice/first.wav.sli", "#2.00"u8.ToArray()), ("voice/second.wav", wav), ("voice/spare.wav", wav));
        var binding = new CoTaskBinding("scan", Guid.NewGuid().ToString("N"), "", Path.Combine(root, "project"),
            source, 0, "task100", "", stage, paths, Tools, new(TimeSpan.FromMinutes(4), 24, 64 << 20, 256, 1))
        {
            Components = new() { [CoHxPlan.Component] = component },
            HxPlan = new(new string('A', 32), new string('B', 64), SafeFiles.HashFile(component), [.. paths.Keys]),
            CommitBridge = new(portable)
        };
        using var worker = new CoWorkerHost(Worker, stage);
        using var task = new CoTaskPolicy(binding, worker);
        Require(task.Decide(true, [.. paths.Keys], Tools, CoWritePolicy.CreateProject, false, [CoHxPlan.Component]),
            "Scope fixture denied.");
        worker.SetProfileConsent(true);
        CoTaskCommand Request(string call, string? scope, int? count = null) =>
            new("invoke", task.TaskId, call, "tracks", CoHxPlan.Extract, Scope: "package", VoiceScope: scope,
                MaxVoices: scope == "targeted" ? count : null, MaxMembers: scope == "full" ? count : null);
        CoHxExtractSummary Extract(string call, string? scope, int? count = null)
        {
            var reply = Send(task, Request(call, scope, count));
            Require(reply.Ok, $"Voice scope {call}: {reply.Code}");
            return reply.Step!.HxExtract!;
        }
        Require(Send(task, Request("empty", "targeted")).Step?.HxExtract is
            { Status: "no-verified-script", ExtractedCount: 0 }, "Targeted request fell through to full.");
        var pipeline = Send(task, new("invoke", task.TaskId, "prepare", ToolId: CoHxPlan.Pipeline));
        Require(pipeline.Ok && pipeline.Step?.HxPipeline?.FailedMembers is [{ OuterIndex: 1, Status: "adler-mismatch" }],
            "Expected protected rejection in pipeline, got " + pipeline.Code);
        var first = Extract("v1", "targeted", 1);
        var second = Extract("v2", "targeted", 1);
        Require(first is { RequestedScope: "package", EffectiveScope: "targeted-voices", PackageTargetCount: 5,
            ReferencedStemCount: 2, ExtractedCount: 1, UnselectedMemberCount: 3, HasMoreVoices: true } &&
            second is { ExtractedCount: 1, SkippedExistingCount: 1, HasMoreVoices: false, UnselectedMemberCount: 3 } &&
            second.Guidance.Contains("voiceScope=\"full\""), "Targeted coverage or guidance drifted.");
        Require(Send(task, Request("v2", "full")).Code == "call-id-conflict", "Scope not bound to callId.");
        var remaining = task.Snapshot();
        string journal = Path.Combine(stage, second.Manifest);
        string before = SafeFiles.HashFile(journal);
        var watch = Stopwatch.StartNew();
        var fast = Extract("v3", "targeted", 1);
        watch.Stop();
        var legacy = Extract("legacy", null);
        Require(fast is { FastReturn: true, SkippedExistingCount: 2, BytesWritten: 0, ExtractedCount: 0,
            HasMoreVoices: false, UnselectedMemberCount: 3 } && legacy.FastReturn &&
            before == SafeFiles.HashFile(journal) && task.Snapshot().BytesLeft == remaining.BytesLeft &&
            task.Snapshot().FilesLeft == remaining.FilesLeft && watch.Elapsed < TimeSpan.FromSeconds(5),
            "Complete targeted replay repeated extraction or checkpoint IO.");
        var staged = Path.Combine(stage, "extract", "voice", "first.wav");
        File.SetLastWriteTimeUtc(staged, File.GetLastWriteTimeUtc(staged).AddMinutes(-1));
        var refreshed = Extract("changed", "targeted", 2);
        Require(!refreshed.FastReturn && refreshed.SkippedExistingCount == 2, "Changed metadata reused stale completion.");
        var time = File.GetLastWriteTimeUtc(staged);
        var page = Extract("all1", "full", 1);
        var tail = Extract("all2", "full", 2);
        Require(page is { EffectiveScope: "full-package", PackageTargetCount: 5, ReferencedStemCount: 2,
            ExtractedCount: 1, SkippedExistingCount: 2, RemainingMembers: 2, HasMoreMembers: true } &&
            tail is { ExtractedCount: 2, SkippedExistingCount: 3, RemainingMembers: 0,
                HasMoreMembers: false, UnselectedMemberCount: 0 } && time == File.GetLastWriteTimeUtc(staged) &&
            page.BytesWritten + tail.BytesWritten == 2L * wav.Length + 5 &&
            task.Snapshot().FilesLeft == remaining.FilesLeft - 3, "Full scope spent new quota on existing voices.");
        var finish = Send(task, new("finish", task.TaskId));
        var receipt = finish.Task?.HxCommit;
        Require(finish.Ok && receipt is { Written: true, SkippedExecutableAssets: 1, NamedLines: 2, Speakers: 1,
            VoiceLinks: 2 } && worker.ActualProcessStartCount == 0, "Voice ledger finish failed: " + finish.Code);
        var ledger = receipt!.PackageLedger;
        var project = ProjectRepository.Open(binding.PlannedOutputRoot);
        var saved = project.Document.CoExtraction?.HostEvidence?.PackageLedger;
        Require(ledger.Length == 3 && ledger.Single(p => p.Archive == "data.xp3") is
            { TargetCount: 187, VerifiedCount: 186, RejectedCount: 1, ExcludedExecutableCount: 1, AdmittedCount: 185,
                UnselectedCount: 0, Details: [{ OuterIndex: 1, Reason: "adler-mismatch" },
                    { OuterIndex: 187, Reason: "executable-or-shortcut" }] } &&
            ledger.Single(p => p.Archive == "voice.xp3") is { TargetCount: 5, VerifiedCount: 5, UnselectedCount: 0 } &&
            JsonSerializer.Serialize(saved) == JsonSerializer.Serialize(ledger), "Published ledger differed from terminal receipt.");
        DataJson.Save(Path.Combine(root, "voice-scope.json"), new
        {
            fixture = "synthetic", first, second, fast, fastMilliseconds = watch.ElapsedMilliseconds, legacy.FastReturn,
            refreshedAfterMetadataChange = !refreshed.FastReturn, page, tail, ledger, receipt.NamedLines, receipt.Speakers,
            receipt.VoiceLinks, worker.ActualProcessStartCount
        });
    }

    private static void VoiceBudget(string root)
    {
        Directory.CreateDirectory(root);
        string source = Path.Combine(root, "voice.xp3");
        byte[] bytes = Task030PatchTests.Wave();
        Task067Xp3ModernTests.WriteCoPackedPlain(source, ("voice/a.wav", bytes), ("a.wav", bytes), ("voice/b.wav", bytes));
        var target = new CoHxTarget("tracks", source, SafeFiles.HashFile(source), "voice.xp3");
        CoHxExtractSummary Page(string scope, int files, long budget) =>
            new Xp3Hxv4Extractor(Path.Combine(root, "stage"), "fixture", new("invoke", "task", scope, "tracks",
                CoHxPlan.Extract, Scope: "package", VoiceScope: scope), budget, files,
                () => throw new InvalidOperationException(), default, voiceStems: scope == "targeted" ? ["a"] : null)
                .Run([target]);
        var group = Page("targeted", 1, 8 << 20);
        var quota = Page("full", 3, bytes.Length);
        var resume = Page("full", 2, 2L * bytes.Length);
        Require(group is { Status: "budget-exceeded", HasMoreVoices: true, BytesWritten: 0 } &&
            quota is { Status: "budget-exceeded", ExtractedCount: 1, RemainingMembers: 2 } &&
            resume is { Status: "verified", SkippedExistingCount: 1, ExtractedCount: 2, HasMoreMembers: false } &&
            !Directory.EnumerateFiles(root, "*.part", SearchOption.AllDirectories).Any(), "Voice budget not enforced.");
        DataJson.Save(Path.Combine(root, "budget.json"), new { group, quota, resume });
    }
}
