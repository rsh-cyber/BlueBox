using System.IO;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCExtractTests
{
    private static string Worker => Environment.GetEnvironmentVariable("BLUEBOX_COWORKER_DIR")
        ?? Path.Combine(AppContext.BaseDirectory, "tools", "co-worker");

    internal static void Run(string root, Action<string, Action> test)
    {
        Directory.CreateDirectory(root);
        var before = TopicCCompatTests.LibraryState();
        TopicCExtractStreamTests.Run(root, test);
        TopicCExtractNamesTests.Run(root, test);
        TopicCExtractPolicyTests.Run(root, test);
        TopicCExtractResumeTests.Run(root, test);
        foreach (string reason in new[] { "disk-space-low", "cancelled", "stopped" })
            test("TASK-084 interrupt a live stream, keep only durable members and charge them once: " + reason,
                () => Interrupted(root, reason));
        RunControlled(root, test);
        test("TASK-084 profiles and engine library unchanged", () =>
            Require(before.SequenceEqual(TopicCCompatTests.LibraryState()), "Library or profile modified."));
    }

    private static CoTaskBinding Binding(string source, string stage, Dictionary<string, string> paths) =>
        new("scan", Guid.NewGuid().ToString("N"), "", "", source, 0, "task084", "", stage,
            paths, [CoHxPlan.Extract], new(TimeSpan.FromMinutes(20), 12, 2L << 30, 1000, 2));

    private static CoTaskReply Invoke(CoTaskPolicy task, string call, string? package = null, int? limit = null) =>
        task.HandleAsync(new("invoke", task.TaskId, call, package, CoHxPlan.Extract,
            Scope: package == null ? "edition" : "package", MaxMembers: limit)).GetAwaiter().GetResult();

    private static void Interrupted(string root, string reason)
    {
        string folder = Path.Combine(root, "interrupt-" + reason);
        string source = Directory.CreateDirectory(Path.Combine(folder, "source")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(folder, "stage")).FullName;
        string component = Path.Combine(source, "fixture.exe");
        string file = Path.Combine(source, "first.xp3");
        string second = Path.Combine(source, "second.xp3");
        File.WriteAllText(component, "inert");
        Task067Xp3ModernTests.WriteCoHx(file, Task024ProjectTests.Picture(37), 0, "valid-0");
        Task067Xp3ModernTests.WriteCoPackedPlain(second);
        File.WriteAllBytes(Path.Combine(stage, "drip_program.json"), TopicCDripTests.CreateJson());
        var binding = Binding(source, stage, new() { ["first"] = file, ["second"] = second }) with
        {
            Components = new() { [CoHxPlan.Component] = component },
            HxPlan = new(new string('B', 32), new string('C', 64), SafeFiles.HashFile(component), ["first", "second"])
        };
        int checks = 0;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var worker = new CoWorkerHost(Worker, stage)
        {
            ExtractionLimits = new(Available: () => ++checks == 2 && reason == "disk-space-low" ? 256L << 20 : long.MaxValue,
                Progress: _ =>
                {
                    if (checks != 2 || reason == "disk-space-low") return;
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
                })
        };
        using var task = new CoTaskPolicy(binding, worker);
        Require(task.Decide(true, ["first", "second"], [CoHxPlan.Extract], CoWritePolicy.StageOnly, false,
            [CoHxPlan.Component]), "Approval failed.");
        Require(Invoke(task, "off", "first").Code == "profile-consent-required" && worker.ActualProcessStartCount == 0,
            "Profile setting bypassed.");
        worker.SetProfileConsent(true);
        var running = Task.Run(() => Invoke(task, "first-call", "first"));
        if (reason != "disk-space-low")
        {
            try
            {
                Require(entered.Wait(TimeSpan.FromSeconds(12)), "Second member did not start.");
                var response = task.HandleAsync(new("cancel", task.TaskId, reason == "stopped" ? null : "first-call"))
                    .GetAwaiter().GetResult();
                Require(response.Ok, "Cancel/stop failed.");
            }
            finally { release.Set(); }
        }
        var reply = running.GetAwaiter().GetResult();
        var step = reply.Step?.HxExtract;
        Require(!reply.Ok && step is { ExtractedCount: 1, BytesWritten: 6 } &&
            step.Status == (reason == "stopped" ? "cancelled" : reason) &&
            task.Snapshot().FilesLeft == 999 && task.Snapshot().BytesLeft == binding.Budget.MaxBytes - 6 &&
            !Directory.EnumerateFiles(stage, "*.part", SearchOption.AllDirectories).Any() &&
            Directory.GetFiles(Path.Combine(stage, "extract"), "*", SearchOption.AllDirectories).Length == 1,
            $"Partial debit/cleanup mismatch: {reply.Code} {step?.Status} {step?.ExtractedCount}.");
        if (reason == "stopped")
            Require(!Invoke(task, "too-late", "second").Ok, "Stopped task resumed.");
        else
        {
            var rest = Invoke(task, "other", "second");
            var resume = Invoke(task, "resume", "first");
            var again = Invoke(task, "recheck");
            Require(rest.Ok && resume.Ok && resume.Step?.HxExtract is { ExtractedCount: 1, SkippedExistingCount: 1 } &&
                again.Ok && again.Step?.HxExtract is { ExtractedCount: 0, BytesWritten: 0, SkippedExistingCount: 4 } &&
                task.Snapshot().FilesLeft == 996, "Unable to continue another package or resume after interruption.");
        }
        Require(worker.ProfileInitializations == 1 && worker.ActualProcessStartCount == 0, "Duplicate profile setup.");
    }

    static partial void RunControlled(string root, Action<string, Action> test);
}
