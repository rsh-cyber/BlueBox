using System.IO;
using System.Text.Json;
using BlueBox.Cli;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class TopicCConsentTests
{
    private static readonly string[] Tools = ["mock-inspect", "mock-verify"];
    private sealed class CountProbe : ICoTaskExecutor
    {
        public Task<CoTaskOutput> ExecuteAsync(CoTaskCommand command, CancellationToken token) =>
            Task.FromResult(new CoTaskOutput(command.CallId != "step0", ArtifactIdentity: command.CallId!));
    }

    public static void Run(string root, Action<string, Action> test)
    {
        var counters = new Dictionary<string, CoTaskCounters>();
        void Record(string name, CoTaskSnapshot snapshot) => counters.Add(name, snapshot.Counters);
        TopicCPolicyTests.Run(root, test, Record);
        test("TASK-091 task-scoped source verification resists metadata and content changes", () => TopicCPerformanceTests.Sources(root));
        test("TASK-091 staging rejects aliases, links, changed previews and project overlap", () => TopicCStageTests.Guards(root));
        test("C-01 Named Pipe 并发申请、拒绝、重启、身份及共享预算", () =>
            Task.Run(() => CheckPipe(Path.Combine(root, "c1-pipe"), Record)).WaitAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult());
        test("C-01 MCP 跨进程配对、调用、取消、幂等收尾", () => Task031McpTests.CheckCoTask(root));
        TopicCBootstrapSelectionTests.Run(root, test);
        RunDesktop(root, test);
        File.WriteAllBytes(Path.Combine(root, "consent-counters.json"), JsonSerializer.SerializeToUtf8Bytes(counters, CoTaskWire.Json));
    }

    internal static void RunDesktop(string root, Action<string, Action> test)
    {
        test("TASK-112 WPF only counts persisted registrations and retries locked settings", () => TopicCDesktopTests.CheckPendingLibrary(root));
        test("TASK-112 WPF restart and quit respect pending maintenance and closing writers", () => TopicCDesktopTests.CheckCoShutdown(root));
        test("TASK-113 archive browsing and both exports preserve overlapping editions", () => TopicCDesktopTests.CheckStorySources(root));
        test("TASK-114 WPF historical stages survive restart and reject changed projects, live leases and junctions", () => TopicCDesktopTests.CheckStageHistory(root));
        TopicCDesktopTests.RunIssueChecks(root, test);
        test("TASK-091 WPF cleanup requires a settled task and an explicit click", () => TopicCDesktopTests.CheckStorage(root));
        test("TASK-092 desktop distinguishes queue, progress, partial results and host budget", TopicCDesktopTests.CheckProgress);
        test("TASK-092 WPF opens only the published project by ID and refreshes the library",
            () => TopicCDesktopTests.CheckPublishedProject(root, true));
        test("TASK-092 WPF opening a local task preserves drafts and never grants registration",
            () => TopicCDesktopTests.CheckPublishedProject(root, false));
        test("TASK-100 WPF project CG banner, tag filter, pause and automatic browse refresh",
            () => TopicCDesktopTests.CheckCgResume(root));
        test("C-01 桌面卡、普通模式、导航与关闭", () => TopicCDesktopTests.Run(root));
        test("TASK-102 WPF routes plain, blocked and mixed games, copies the regular prompt and returns to extraction",
            () => TopicCDesktopTests.CheckLaunchRoutes(root));
        test("TASK-103 WPF requires blocked Hxv4 and a verified x86 bootstrap before recommending sandbox",
            () => TopicCDesktopTests.CheckSandboxQualification(root));
        test("TASK-105 WPF ignores a PE companion in historical XP3 coverage",
            () => TopicCDesktopTests.CheckPeHistory(root));
        test("TASK-106 WPF recommends sandbox and explains skipped damage without duplicating equivalent hosts",
            () => TopicCDesktopTests.CheckSourceChoice(root, multiple: false));
        test("TASK-106 WPF early pairing preserves the user's second-source approval and freezes both hashes",
            () => TopicCDesktopTests.CheckSourceChoice(root, multiple: true));
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_SABBAT_STEAM") is { Length: > 0 } sabbat)
            test("TASK-105 Steam Sabbat WPF recommends sandbox and binds 15 Hxv4 archives to the original program",
                () => TopicCDesktopTests.CheckSabbat(root, sabbat));
        test("TASK-101 WPF project patch choice, registration preference and explicit sandbox consent",
            () => TopicCDesktopTests.CheckPatchConsent(root));
        test("TASK-095 桌面授权 · 显式 32 GiB 字节预算和容量提醒", () => TopicCDesktopTests.CheckHxCard(root, 32));
        test("TASK-095 桌面授权 · 显式 64 GiB 字节预算和容量提醒", () => TopicCDesktopTests.CheckHxCard(root, 64));
        TopicCDesktopTests.RunBudgetChecks(root, test);
        test("TASK-095 逐图、逐音轨与收尾阶段进度及唯一成果失败卡", TopicCDesktopTests.CheckDetailedProgress);
        test("TASK-090 情况 A · 15 来源联动、逐项提示、仅授权 13 包且不重弹", () => TopicCDesktopTests.CheckHxCard(root));
        test("TASK-098 registration, actual opens and bounded credential-free desktop history stay separate",
            () => TopicCDesktopTests.CheckHistory(root));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task CheckPipe(string root, Action<string, CoTaskSnapshot> record)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "input")).FullName;
        var packages = Enumerable.Range(0, 13).ToDictionary(i => $"p{i}", i => Path.Combine(source, $"pkg{i}.dat"));
        foreach (string file in packages.Values) File.WriteAllText(file, "mock");
        CoTaskPolicy Create() => new(new CoTaskBinding("new", "project", "", Path.Combine(root, "planned"), source,
            0, "test", "round1", Path.Combine(root, Guid.NewGuid().ToString("N")), packages, Tools,
            new(TimeSpan.FromMinutes(2), 20, 1000, 100, 2)), new CountProbe());
        var client = new CoTaskClient(root);
        var request = new CoTaskCommand("request");
        Require((await client.SendAsync(request)).Code == "desktop-offline", "offline");
        using var first = Create();
        string discovery = CoTaskWire.Discovery(root);
        string history;
        using (var broker = new CoTaskBroker(root, first))
        {
            history = File.ReadAllText(discovery);
            Require(!history.Contains(broker.PairingCode) && !history.Contains(first.TaskId), "discovery secret");
            var replies = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => client.SendAsync(request, broker.PairingCode)));
            Require(replies.All(r => r.Code == "pending-decision" && r.Task?.TaskId == first.TaskId),
                string.Join(",", replies.Select(r => r.Code)));
            Require(first.Decide(false, [], [], CoWritePolicy.StageOnly, false), "reject");
            Require((await client.SendAsync(request)).Code == "rejected", "poll");
            Require((await client.SendAsync(request with { TaskId = "foreign" })).Code == "out-of-scope", "foreign");
            Require(first.Snapshot().Counters == new CoTaskCounters(1, 1, 0, 0, 0, 0, 0), "denied counters");
            record("pipe-denied", first.Snapshot());
        }
        Require(!File.Exists(discovery), "discovery cleanup");
        File.WriteAllText(discovery, history);
        Require((await client.SendAsync(request)).Code == "desktop-offline", "stale");
        using var task = Create();
        using var host = new CoTaskBroker(root, task);
        string id = task.TaskId;
        Require((await client.SendAsync(request)).Code == "session-denied", "restart");
        Require((await client.SendAsync(request, new string('0', 32))).Code == "session-denied" && !host.IsPaired, "wrong proof");
        Require(task.Decide(true, packages.Keys.ToArray(), Tools, CoWritePolicy.StageOnly, false), "approve");
        Require((await client.SendAsync(request, host.PairingCode)).Ok, "pair");
        var other = new CoTaskClient(root);
        Require((await other.SendAsync(new("status", id))).Code == "session-denied" &&
            (await other.SendAsync(request, host.PairingCode)).Code == "session-denied", "takeover");
        Require((await client.SendAsync(new("status", first.TaskId))).Code == "out-of-scope", "old task");
        for (int i = 0; i < 20; i++)
        {
            int index = Math.Max(0, i - 1);
            var command = new CoTaskCommand("invoke", id, $"step{i}", $"p{index % 13}", Tools[index % 2]);
            var reply = await client.SendAsync(command);
            Require(reply.Task?.AttemptsLeft == 19 - i && reply.Code == (i == 0 ? "execution-failed" : "completed"), $"{i} {reply.Code}");
            if (i != 1) continue;
            var replay = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => client.SendAsync(command with { Limit = 1 })));
            Require(replay.All(r => r.Ok && r.Task?.Counters.ExecutorStartCount == 2), "replay");
            Require((await client.SendAsync(command with { Limit = 2 })).Code == "call-id-conflict", "conflict");
        }
        Require((await client.SendAsync(new("result", id, "step1"))).Step?.State == CoStepState.Completed, "receipt");
        var done = await client.SendAsync(new("finish", id));
        Require(done.Ok && done.Task?.Steps.Length == 20 && done.Task.Counters == new CoTaskCounters(1, 1, 0, 20, 20, 0, 0), "finish");
        record("pipe-twenty", task.Snapshot());
    }
}
