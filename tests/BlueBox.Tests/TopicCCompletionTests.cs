using System.IO;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class TopicCDesktopTests
{
    internal static void CheckDetailedProgress()
    {
        var progress = new CoStepProgress(CoHxPlan.Compose)
        {
            CompletedItems = 7, TotalItems = 12, NewlyProduced = 3, ReusedItems = 4,
            WrittenBytes = 5L << 20, LastProgressAtUtc = DateTimeOffset.UtcNow
        };
        var step = new CoStepSnapshot("sample", "", CoHxPlan.Pipeline, CoStepState.Running, null)
            { Progress = progress };
        string image = MainWindow.DescribeLiveProgress(step);
        Check(image.Contains("差分合成 7/12") && image.Contains("新增 3 张") && image.Contains("复用 4 张") &&
            image.Contains("MiB") && image.Contains("更新于"), image);
        string audio = MainWindow.DescribeLiveProgress(step with { Progress = progress with { Stage = "audio-verify" } });
        Check(audio.Contains("核验音轨 7/12") && !audio.Contains("新增") && audio.Contains("更新于"), audio);
        string fallback = MainWindow.DescribeFinalizingProgress(progress with { Stage = "audio-verify" });
        Check(fallback.Contains("核验音轨") && fallback.Contains("7/12") && !fallback.Contains("已写入"), fallback);
        string[] stages = ["disk-check", "bundle-prepare", "ingest-copy", "organize", "atomic-publish", "reopen-verify", "register"];
        var updates = stages.Select(s => MainWindow.DescribeFinalizingProgress(progress with { Stage = s })).ToArray();
        Check(updates.Distinct().Count() == stages.Length && updates.All(s => s.Contains("正在整理并保存项目") &&
            !HasInternalLabels(s) && s.Contains("已写入 7/12 项") &&
            s.Contains("MiB") && s.Contains("更新于")), "Finalization progress was incomplete.");
        var receipt = new CoHxCommitSummary("disk-space-low", "", 0, 0, 0, null, false, false)
        {
            FailedStage = "disk-check", ErrorCategory = "disk-space-low",
            VerifiedMembers = 79, VerifiedImages = 32, VerifiedScripts = 12,
            Volumes = [new("prepare", 2L << 30, 1L << 30, 512L << 20, 0),
                new("project", 2L << 30, 3L << 30, 512L << 20, 1536L << 20)]
        };
        var failed = new CoTaskSnapshot("task", CoTaskState.Active, [], 0, 0, 0, 0, [], [CoHxPlan.Extract], [],
            new(1, 1, 0, 0, 0, 0, 0), CoWritePolicy.CreateProject, true, null) { HxCommit = receipt };
        string banner = MainWindow.DescribeCoFailure(failed);
        Check(banner.Contains("79") && banner.Contains("32") && banner.Contains("12") &&
            banner.Contains("空间") && banner.Contains("项目") && banner.Contains("缓存") &&
            banner.Contains($"{1.5:N2} GiB") && banner.Contains("请勿清理") && !banner.Contains("disk-space-low"), banner);
        Check(MainWindow.DescribeCoFailure(failed with { State = CoTaskState.Finalizing }) == "" &&
            MainWindow.DescribeCoFailure(failed with { HxCommit = receipt with { Written = true, FailedStage = "register" } })
                .Contains("请勿重复建库"), "A registration retry was presented as unpublished.");
    }

    internal static void CheckProgress()
    {
        var snapshot = new CoTaskSnapshot("task", CoTaskState.Active, [], 5, 16L << 30, 8, 122,
            [], [], [], new(1, 1, 0, 0, 0, 0, 0), CoWritePolicy.StageOnly, false, null);
        string budget = MainWindow.DescribeCoTaskBudget(snapshot);
        Check(budget.Contains("剩余时间 2 分 02 秒") && budget.Contains("GiB") &&
            !budget.Contains("字节") && !budget.Contains("保存剩余时间") && !HasInternalLabels(budget) &&
            MainWindow.DescribeCoTaskBudget(snapshot with { BytesLeft = 65L << 20 }).Contains("MiB"), budget);
        var closing = MainWindow.DescribeCoTaskBudget(snapshot with { State = CoTaskState.Finalizing, HostSecondsLeft = 90 });
        Check(closing.Contains("保存剩余时间 1 分 30 秒") && !HasInternalLabels(closing), closing);
        var active = new CoStepSnapshot("call", "", CoHxPlan.Pipeline, CoStepState.Running, null)
            { Progress = new(CoHxPlan.Extract, "pkg3", 2, 6, 7) };
        var live = MainWindow.DescribeLiveProgress(active);
        Check(MainWindow.CoStepLabel(active) == "运行中" && live.Contains("2/6") && !HasInternalLabels(live) &&
            live.Contains("已处理 7 项"), live);
        var queued = active with { State = CoStepState.Queued, Progress = new("queued", QueuePosition: 2) };
        Check(MainWindow.CoStepLabel(queued) == "排队" && MainWindow.DescribeLiveProgress(queued).Contains("第 2 位") &&
            MainWindow.CoStepLabel(active with { State = CoStepState.Verifying }) == "验收中" &&
            MainWindow.CoStepLabel(active with { State = CoStepState.Completed }) == "已完成" &&
            MainWindow.CoStepLabel(active with { State = CoStepState.Completed, Reason = "partial" }) == "局部待核" &&
            MainWindow.CoStepLabel(active with { State = CoStepState.Cancelled }) == "已取消" &&
            MainWindow.CoStepLabel(active with { State = CoStepState.Failed }) == "失败", "Unexpected task wording.");
    }

    internal static void CheckPublishedProject(string root, bool register)
    {
        string work = Path.Combine(root, register ? "published-registration" : "published-local");
        string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(work, "Data", "co-tasks", Guid.NewGuid().ToString("N"))).FullName;
        string settings = Path.Combine(work, "Data", "settings.json");
        string target = Path.Combine(work, "result");
        string component = Path.Combine(source, "inert.exe");
        File.WriteAllText(component, "inert");
        File.WriteAllBytes(Path.Combine(stage, "drip_program.json"), TopicCDripTests.CreateJson());
        string archive = Path.Combine(source, "scn.xp3");
        Task067Xp3ModernTests.WriteCoPackedPlain(archive, ("story.ks", "[speaker name=案内]台詞[p]"u8.ToArray()),
            ("readme.txt", "fixture"u8.ToArray()));
        string[] tools = [CoHxPlan.Extract, CoHxPlan.Compose, CoHxPlan.Audit, CoHxPlan.Pipeline];
        var binding = new CoTaskBinding("scan", "scan-card", "", target, source, 0, "synthetic", "", stage,
            new() { ["story"] = archive }, tools, new(TimeSpan.FromMinutes(30), 8, 1 << 20, 32, 1))
        {
            Components = new() { [CoHxPlan.Component] = component },
            CheckpointRoot = register ? work : null,
            HxPlan = new(new string('A', 32), new string('B', 64), SafeFiles.HashFile(component), ["story"]),
            CommitBridge = new(work, p => new UserSettingsStore(settings).Register(p))
        };
        using var worker = new CoWorkerHost(Environment.GetEnvironmentVariable("BLUEBOX_COWORKER_DIR")
            ?? Path.Combine(AppContext.BaseDirectory, "tools", "co-worker"), stage);
        using var task = new CoTaskPolicy(binding, worker);
        var window = new MainWindow(false, settings);
        try
        {
            window.Show();
            Pump(window.ScanFolderAsync(source));
            Pump(window.ShowCoExtractionAsync());
            window.AttachCoTaskCard("合成样本", ["scn.xp3"], false, binding, task, worker);
            Check(!window.CoTaskOpenProject.IsVisible && window.CoTaskLimits.Text.Contains("MiB"), "Premature open.");
            Check(task.Decide(true, ["story"], tools, CoWritePolicy.CreateProject, register, [CoHxPlan.Component]), "Grant failed.");
            worker.SetProfileConsent(true);
            window.RenderCoTask();
            Check(!window.CoTaskOpenProject.IsVisible, "Active task allowed opening.");
            var step = task.HandleAsync(new("invoke", task.TaskId, "offline", "story", CoHxPlan.Pipeline)).GetAwaiter().GetResult();
            Check(step.Ok, step.Code);
            var done = task.HandleAsync(new("finish", task.TaskId)).GetAwaiter().GetResult();
            Check(done.Ok && done.Task?.HxCommit is { Written: true } && worker.ActualProcessStartCount == 0, done.Code);
            string id = done.Task!.HxCommit!.ProjectId;
            window.RenderCoTask();
            Pump(window.CoStageOperation);
            CheckSimpleView(window);
            window.CoTaskEventsExpander.IsExpanded = true;
            window.UpdateLayout();
            string events = string.Join("\n", VisibleLabels(window.CoTaskEvents));
            Check(window.CoTaskEvents.IsVisible && events.Length > 0 &&
                !HasInternalLabels(events) && !events.Contains("offline"),
                "Step history is missing or exposes a raw call or tool ID.");
            window.CoTaskEventsExpander.IsExpanded = false;
            var registered = new UserSettingsStore(settings).Read().Recent.SingleOrDefault(r => r.ProjectId == id);
            Check(register ? registered is { LastOpenedUtc: var last } && last == default &&
                registered.RegisteredUtc != default : registered == null, "Registration claimed a user open.");
            Check(window.CoTaskOpenProject.IsVisible && window.CoTaskOpenProject.IsEnabled &&
                ReferenceEquals(window.CoTaskOpenProject.Style, window.FindResource("Primary")) &&
                window.CurrentSession == null && window.RecentItems.Items.OfType<RecentProject>().Any(r => r.ProjectId == id) == register,
                "Published action, automatic registration refresh or explicit-only opening failed.");
            string header = Path.Combine(target, "bluebox.project.json");
            byte[] original = File.ReadAllBytes(header);
            File.Delete(header);
            Click(window.CoTaskOpenProject);
            Check(window.CoTaskNotice.Text.Contains("找不到") && window.CurrentSession == null, "Missing project was opened.");
            DataJson.Save(header, new ProjectDocument { ProjectId = "replacement" });
            Click(window.CoTaskOpenProject);
            Pump(window.CoTaskOpenOperation);
            Check(window.CurrentSession == null && window.CurrentPage == WorkspacePage.CoExtract,
                "Replaced project bypassed host receipt ID.");
            File.WriteAllBytes(header, original);
            bool prompted = false;
            window.PortraitNameBox.Text = "未保存的立绘";
            window.ConfirmCoDraftDiscard = () => { prompted = true; return false; };
            Click(window.CoTaskOpenProject);
            Check(prompted && window.PortraitNameBox.Text == "未保存的立绘" && window.CurrentSession == null,
                "Opening discarded the draft despite cancellation.");
            Check(!new UserSettingsStore(settings).Read().Recent.Any(r => r.ProjectId == id && r.LastOpenedUtc != default),
                "Failed and cancelled open attempts changed the library time.");
            window.ConfirmCoDraftDiscard = () => true;
            Click(window.CoTaskOpenProject);
            Pump(window.CoTaskOpenOperation);
            Check(window.CurrentSession?.Document.ProjectId == id && window.CurrentPage == WorkspacePage.Results &&
                new UserSettingsStore(settings).Read().Recent.Any(r => r.ProjectId == id) == register,
                "Wrong project or silent registration. " + window.StatusText.Text);
            if (register)
            {
                var opened = new UserSettingsStore(settings).Read().Recent.Single(r => r.ProjectId == id);
                Check(opened.RegisteredUtc == registered!.RegisteredUtc && opened.LastOpenedUtc >= opened.RegisteredUtc,
                    "Opening a registered project changed its registration or missed lastOpenedUtc.");
            }
            VerifyPublicationHistory(work, register, task.TaskId, window.CurrentCoTaskBroker!.PairingCode, id);
        }
        finally { window.Close(); }
    }
}
