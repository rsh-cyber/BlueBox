using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicCExtractPolicyTests
{
    private const string Tool = CoHxPlan.Extract;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    // Model a rename completed before cancel/stop reached the next streaming chunk.
    private sealed class Writer : ICoTaskExecutor, ICoHxExecutor
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<(string[] Packages, long Bytes, int Files)> Calls = [];

        public Task<CoTaskOutput> ExecuteAsync(CoTaskCommand command, CancellationToken token) =>
            throw new InvalidOperationException("Extraction entered a generic executor.");

        public Task<CoTaskOutput> ExecuteHxAsync(string callId, CoHxPlan plan, string source, string target,
            string targetSha256, CancellationToken token) =>
            throw new InvalidOperationException("Extraction entered a single-member probe.");

        public async Task<CoTaskOutput> ExecuteExtractAsync(CoTaskCommand command, CoHxPlan plan, string source,
            CoHxTarget[] targets, long bytesLeft, int filesLeft, CancellationToken token)
        {
            Calls.Add((targets.Select(t => t.PackageId).ToArray(), bytesLeft, filesLeft));
            var summary = new CoHxExtractSummary();
            switch (command.CallId)
            {
                case "observe":
                    command.ReportProgress?.Invoke(new(Tool, targets[1].PackageId, 2, targets.Length, 7));
                    Started.TrySetResult();
                    await Release.Task.WaitAsync(Timeout).ConfigureAwait(false);
                    break;
                case "hold":
                    summary.Count("verified", 7, "anonymous", "PSB");
                    using (var linked = CancellationTokenSource.CreateLinkedTokenSource(token))
                    using (linked.Token.Register(() => Cancelled.TrySetResult()))
                    {
                        Started.TrySetResult();
                        await Release.Task.WaitAsync(Timeout).ConfigureAwait(false);
                        if (!linked.IsCancellationRequested) throw new InvalidOperationException("Writer still active.");
                    }
                    if (!token.IsCancellationRequested) throw new InvalidOperationException("Token not cancelled.");
                    summary.Status = "cancelled";
                    break;
                case "more":
                    summary.Count("verified", 3, "outer-plain", "PNG");
                    summary.Count("budget-exceeded");
                    summary.Status = "budget-exceeded";
                    break;
                default:
                    summary.Count("skipped-existing", 7, "anonymous", "PSB");
                    break;
            }
            return new(summary.Status == "verified", summary.BytesWritten, summary.ExtractedCount,
                FailureCode: summary.Status == "verified" ? null : summary.Status) { HxExtract = summary };
        }
    }

    private static CoTaskPolicy Fixture(string root, Writer writer)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var packages = new Dictionary<string, string>();
        foreach (var id in new[] { "hx", "plain", "other" })
        {
            string path = Path.Combine(source, id + ".xp3");
            File.WriteAllText(path, id);
            packages.Add(id, path);
        }
        string component = Path.Combine(source, "source.txt");
        File.WriteAllText(component, "synthetic input identity only");
        var binding = new CoTaskBinding("scan", "task084-test", "", "", source, 0, "local", "",
            Path.Combine(root, "stage"), packages, [Tool], new(TimeSpan.FromMinutes(1), 8, 10, 2, 2))
        {
            HxPlan = new("edition", "bootstrap", SafeFiles.HashFile(component), ["plain", "hx"]),
            Components = new() { [CoHxPlan.Component] = component }
        };
        var task = new CoTaskPolicy(binding, writer);
        bool Approve(string[] ids) => task.Decide(true, ids, [Tool], CoWritePolicy.StageOnly, false, [CoHxPlan.Component]);
        Require(task.Snapshot().HxPackages == null && !Approve(["hx", "other"]) &&
            !task.Decide(true, ["hx"], [Tool], CoWritePolicy.StageOnly, false) &&
            !task.Decide(true, ["hx"], [Tool], CoWritePolicy.StageOnly, true, [CoHxPlan.Component]) &&
            Approve(["plain", "hx"]), "Invalid extraction approval or leaked package map.");
        return task;
    }

    private static CoTaskReply Wait(Task<CoTaskReply> call) => call.WaitAsync(Timeout).GetAwaiter().GetResult();

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-092 status and result report package progress and queue without consuming steps", () =>
        {
            var writer = new Writer();
            using var task = Fixture(Path.Combine(root, "progress"), writer);
            var step = new CoTaskCommand("invoke", task.TaskId, "observe", ToolId: Tool, Scope: "edition");
            var running = task.HandleAsync(step);
            Task<CoTaskReply> waiting;
            try
            {
                writer.Started.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
                waiting = task.HandleAsync(step with { CallId = "next" });
                var snapshot = Wait(task.HandleAsync(new("status", task.TaskId))).Task!;
                var queued = Wait(task.HandleAsync(new("result", task.TaskId, "next"))).Step!;
                Require(snapshot.Steps is [{ State: CoStepState.Running, Progress: { Stage: Tool, PackageIndex: 2,
                        PackageCount: 2, ProcessedMembers: 7 } }, { State: CoStepState.Queued, Progress.QueuePosition: 1 }] &&
                    snapshot.Steps[0].Progress!.CurrentPackageId == writer.Calls.Single().Packages[1] &&
                    queued.Progress == snapshot.Steps[1].Progress && snapshot.AttemptsLeft == 6,
                    "Missing progress or queue position.");
                DataJson.Save(Path.Combine(root, "co-progress.json"), snapshot.Steps);
            }
            finally { writer.Release.TrySetResult(); }
            Require(Wait(running).Ok && Wait(waiting).Ok && task.Snapshot().Steps.All(s => s.Progress == null),
                "A completed step still shows running progress.");
        });
        test("TASK-084 extraction scope, selectors, name bounds and immutable replay digest", () =>
        {
            var writer = new Writer();
            using var task = Fixture(Path.Combine(root, "policy-wire"), writer);
            var edition = new CoTaskCommand("invoke", task.TaskId, "all", ToolId: Tool, Scope: "edition",
                CandidateNames: ["startup.tjs", "data/cglist.csv"]);
            var member = edition with { Scope = "member", MemberIndex = 1, PackageId = "hx" };
            CoTaskCommand[] invalid =
            [
                edition with { Scope = null }, edition with { Limit = 1 }, edition with { PackageId = "hx" },
                edition with { Scope = "package" }, edition with { MemberIndex = 0 }, edition with { MaxMembers = 0 },
                edition with { CandidateNames = ["../x"] }, edition with { CandidateNames = ["C:/test"] },
                edition with { CandidateNames = ["NUL.tjs"] }, edition with { CandidateNames = [null!] },
                edition with { CandidateNames = [new string('y', 241), new string('z', 241)] },
                edition with { CandidateNames = Enumerable.Repeat("x", 17).ToArray() },
                member with { FileHash = new string('B', 64) }, member with { MemberIndex = -1 },
                member with { MemberIndex = null }, member with { MemberIndex = null, FileHash = new string('G', 64) },
                member with { MemberIndex = null, StoredName = "/foreign" }, member with { MaxMembers = 10 },
                member with { ToolId = CoHxPlan.Action }, new("status", task.TaskId, UseHxNames: false)
            ];
            foreach (var item in invalid)
                Require(Wait(task.HandleAsync(item)).Code == "invalid-request", "Invalid scope or option accepted.");
            Require((member with { MemberIndex = null, StoredName = "倁" }).ValidExtractionOptions() &&
                (member with { MemberIndex = null, FileHash = new string('F', 64) }).ValidExtractionOptions() &&
                Wait(task.HandleAsync(member with { PackageId = "other", CallId = "denied" })).Code == "out-of-scope" &&
                writer.Calls.Count == 0, "Selector validation or package scope failure.");
            var reply = Wait(task.HandleAsync(edition));
            Require(reply.Ok && reply.Task!.HxPackages!["plain"] == "plain.xp3" &&
                writer.Calls.Single().Packages is ["plain", "hx"] && Wait(task.HandleAsync(edition)).Ok &&
                Wait(task.HandleAsync(edition with { MaxMembers = 1 })).Code == "call-id-conflict" &&
                Wait(task.HandleAsync(edition with { CandidateNames = ["new.tjs"] })).Code == "call-id-conflict" &&
                writer.Calls.Count == 1, "Replay widened or changed authorized package scope.");
            string json = JsonSerializer.Serialize(reply, CoTaskWire.Json);
            var condensed = CoTaskWire.BoundHistory(reply, JsonSerializer.SerializeToUtf8Bytes(reply, CoTaskWire.Json).Length);
            Require(condensed.Task is { HasCondensedHistory: true } && condensed.Task.Steps.Last().HxExtract == null &&
                condensed.Step?.HxExtract?.SkippedExistingCount == 1 &&
                Wait(task.HandleAsync(new("result", task.TaskId, "all"))).Step?.HxExtract?.SkippedExistingCount == 1,
                "Wire history condensation lost a host receipt.");
            Require(!json.Contains("source.txt") && !json.Contains(":\\\\") &&
                JsonSerializer.Serialize(JsonSerializer.Deserialize<CoTaskReply>(json, CoTaskWire.Json), CoTaskWire.Json) == json,
                "Round-trip changed signed summary or disclosed host paths.");
            try
            {
                JsonSerializer.Deserialize<CoTaskCommand>("""{"action":"invoke","output":"x"}""", CoTaskWire.Json);
                throw new InvalidOperationException("Unmapped wire field accepted.");
            }
            catch (JsonException) { }
        });

        foreach (bool stop in new[] { false, true })
            test($"TASK-084 {(stop ? "stop" : "step cancellation")} charges verified checkpoints exactly once", () =>
            {
                var writer = new Writer();
                using var task = Fixture(Path.Combine(root, stop ? "policy-stop" : "policy-cancel"), writer);
                var step = new CoTaskCommand("invoke", task.TaskId, "hold", "hx", Tool, Scope: "package");
                var next = step with { CallId = "more", PackageId = "plain" };
                var first = task.HandleAsync(step);
                Task<CoTaskReply>? queued = null;
                try
                {
                    writer.Started.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
                    if (stop) task.Stop();
                    else Require(task.CancelStep("hold"), "Step cancellation denied.");
                    Require(writer.Cancelled.Task.IsCompletedSuccessfully,
                        "Cancellation acknowledged before reaching the streaming writer.");
                    if (!stop)
                    {
                        Require(Wait(task.HandleAsync(new("finish", task.TaskId))).Code == "task-busy", "Premature finish.");
                        queued = task.HandleAsync(next);
                        Require(writer.Calls.Count == 1 && !queued.IsCompleted, "Concurrent writer entered before settlement.");
                    }
                }
                finally { writer.Release.TrySetResult(); }
                Require(Wait(first).Step is { State: CoStepState.Cancelled, HxExtract.ExtractedCount: 1 },
                    "Cancelled receipt did not retain committed checkpoints.");
                if (stop)
                {
                    Require(!Wait(task.HandleAsync(next)).Ok && task.Snapshot() is
                        { State: CoTaskState.Stopped, FilesLeft: 1, BytesLeft: 3 }, "Stop lost charges or admitted another write.");
                    return;
                }
                var limited = Wait(queued!);
                var remaining = writer.Calls[1];
                Require(remaining is { Bytes: 3, Files: 1, Packages: ["plain"] } && limited.Code == "budget-exceeded" &&
                    limited.Task is { FilesLeft: 0, BytesLeft: 0 }, "Budget not settled before next package.");
                var resume = Wait(task.HandleAsync(next with { CallId = "resume" }));
                Require(resume.Ok && resume.Step?.HxExtract?.SkippedExistingCount == 1 &&
                    resume.Task is { FilesLeft: 0, BytesLeft: 0, Counters: { UserDecisionCount: 1, ExtraConsentPromptCount: 0 } } &&
                    Wait(task.HandleAsync(new("finish", task.TaskId))).Ok, "Zero-budget checkpoint recheck failed.");
            });
    }
}
