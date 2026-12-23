using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class TopicCDesktopTests
{
    private static void CheckSimpleView(MainWindow window)
    {
        // A missing installation may have opened the connection instructions. Verify the
        // player view with those deliberately closed, never log visible text or the pairing code.
        window.CoConnectionDetails.IsExpanded = false;
        window.UpdateLayout();
        Check(!window.CoTaskPackagesExpander.IsExpanded && !window.CoTaskTechDetails.IsExpanded &&
            !window.CoTaskEventsExpander.IsExpanded && !window.CoWorkbenchAdvanced.IsExpanded &&
            !window.CoExtractReadiness.IsVisible && !window.CoExtractHistory.IsVisible &&
            !window.CoTaskLocation.IsVisible && !window.CoTaskLimits.IsVisible && !window.CoTaskPackages.IsVisible &&
            !window.CoTaskEvents.IsVisible && !window.CoTaskInspect.IsVisible && !window.CoTaskVerify.IsVisible &&
            !window.CoTaskEcho.IsVisible, "Workbench details opened without an explicit request.");
        var visible = string.Join("\n", VisibleLabels(window.CoExtractWorkbench));
        Check(visible.Length > 0 && !HasInternalLabels(visible), "Internal names are visible in the player workbench.");
        if (window.CurrentCoTaskBroker?.PairingCode is { Length: > 0 } code)
            Check(!visible.Contains(code) && !window.CoTaskTechnicalText.Text.Contains(code) &&
                !window.CoTaskTechnicalReceipt.Text.Contains(code), "Pairing code was repeated outside the dedicated field.");
    }

    private static bool HasInternalLabels(string value) => Regex.IsMatch(value,
        @"SHA-256|[0-9a-f]{64}|pkg\d+|hx-(derive|extract|compose|audit|pipeline|bootstrap)|bootstrap\.dll|" +
        @"AppContainer|Job Object|Hxv4|mock-inspect|mock-verify|\becho\b|co-tasks|bluebox_co_finish|bluebox-cli\.exe|" +
        @"skill[\\/]SKILL\.md|multilingual-e5-small-int8|compose-pimg|audit-scripts-voices|run-pipeline|simulation-only|宿主收尾|sandbox-io-trace|trace-only|trace-target|appcontainer-zero-cap",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static IEnumerable<string> VisibleLabels(DependencyObject parent)
    {
        if (parent is UIElement { IsVisible: false }) yield break;
        if (parent is TextBlock text) yield return text.Text;
        if (parent is AccessText access) yield return access.Text;
        if (parent is ContentControl { Content: string label }) yield return label;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in VisibleLabels(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }

    private static void OpenDiagnostics(MainWindow window)
    {
        window.CoTaskTechDetails.IsExpanded = true;
        window.CoTaskDiagnostics.IsExpanded = true;
        window.UpdateLayout();
        Check(window.CoTaskInspect.IsVisible && window.CoTaskVerify.IsVisible && window.CoTaskEcho.IsVisible,
            "The developer connection tests could not be opened on the pending task.");
    }

    private static string ExpectedGuide => Path.Combine(AppContext.BaseDirectory, "skill", "SKILL.md");

    private static void CheckBrief(MainWindow window, bool sandbox = false, bool unsupported = false)
    {
        window.UpdateLayout();
        var copy = window.CoExtractCopyBrief;
        var primary = window.FindResource("Primary");
        string expectedSandboxLabel = sandbox ? "启动加密沙箱共解" : unsupported ? "手动打开加密沙箱" : "加密沙箱共解";
        Check(copy.IsVisible && copy.IsEnabled && !window.CoWorkbenchAdvanced.IsExpanded &&
            Equals(copy.Content, "复制给 AI（常规共解）") &&
            ReferenceEquals(copy.Style, primary) == !sandbox &&
            window.CoTaskBegin.IsVisible && window.CoTaskBegin.IsEnabled &&
            Equals(window.CoTaskBegin.Content, expectedSandboxLabel) &&
            ReferenceEquals(window.CoTaskBegin.Style, primary) == sandbox &&
            ReferenceEquals(window.CoLaunchActions.Children[0], sandbox ? window.CoTaskBegin : copy),
            "Wrong primary or peer action on the current target.");
        string brief = window.CurrentProjectBrief;
        bool correct = false;
        int copies = 0;
        window.WriteCoTaskClipboard = text =>
        {
            copies++;
            if (brief.Length == 0 || !text.EndsWith(brief, StringComparison.Ordinal)) return;
            string heading = text[..^brief.Length];
            correct = heading.Contains("蓝匣") && heading.Contains("BlueBox") && heading.Contains("常规 AI 共解") &&
                heading.Contains("无需配对码") && heading.Contains(ExpectedGuide) &&
                heading.Contains("MCP") && heading.Contains("CLI") &&
                (heading.Contains("切换「加密沙箱共解」") || heading.Contains("启动「只读沙箱探测」") || heading.Contains("结合沙箱探测进一步核查")) &&
                heading.Contains("自主组合") &&
                heading.Contains("个别异常封包不要中断整作") && heading.Contains("如实汇总") &&
                !heading.Contains("bluebox_co_request");
        };
        Click(copy);
        Check(correct && copies == 1 && brief == window.CurrentProjectBrief &&
            window.StatusText.Text == "已复制常规共解指令，直接发给 AI 即可开始。" &&
            window.CoTaskController == null && window.CurrentCoTaskBroker == null,
            "Regular prompt omitted the guide, mutated the brief or started a desktop task.");
        window.WriteCoTaskClipboard = _ => throw new System.Runtime.InteropServices.COMException("clipboard locked");
        Click(copy);
        Check(window.StatusText.Text.Contains("剪贴板不可用") && window.CurrentProjectBrief == brief &&
            window.CoTaskController == null, "A busy clipboard lost the brief or started a task.");
    }

    internal static void CheckLaunchRoutes(string root)
    {
        string work = Path.Combine(root, "task102-routes");
        string settings = Path.Combine(work, "Data", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        DataJson.Save(settings, new { autoCompose = false, recent = Array.Empty<object>() });
        string plain = Directory.CreateDirectory(Path.Combine(work, "plain")).FullName;
        string blocked = Directory.CreateDirectory(Path.Combine(work, "天使☆騒々 RE-BOOT！")).FullName;
        byte[] script = [239, 187, 191, .. "*start\n[speaker name=A]\nSynthetic scenario text for a verified XP3 archive.\n[p]\n;"u8];
        var readable = Xp3Tests.MakeOrdinary(("story.ks", script, false));
        File.WriteAllBytes(Path.Combine(plain, "data.xp3"), readable);
        Task067Xp3ModernTests.WriteInventoryHx(blocked);
        var window = new MainWindow(false, settings);
        try
        {
            window.Show();
            void Scan(string folder, bool protectedGame)
            {
                var job = window.ScanFolderAsync(folder);
                Pump(job);
                var scan = job.Result ?? throw new InvalidOperationException("Fixture scan failed.");
                var game = scan.Candidates.Single(c => c.EngineId == "kirikiri");
                var primary = window.FindResource("Primary");
                Check(window.ScanCoExtractButton.IsVisible == protectedGame &&
                    ReferenceEquals(window.ScanCoExtractButton.Style, primary) == protectedGame &&
                    ReferenceEquals(window.ExtractButton.Style, primary) == !protectedGame &&
                    (!protectedGame || !game.CanExtract || Equals(window.ExtractButton.Content, "仅提取可读部分")),
                    "Extraction page did not prioritize the AI co-extraction shortcut for protected archives.");
                Pump(window.ShowCoExtractionAsync());
                CheckSimpleView(window);
                var original = AgentWorkspaceBrief.FromScan(AppContext.BaseDirectory, scan, game, window.PlannedOutputFolder);
                // Each independently planned native baseline directory includes the current second.
                // Only normalize that timestamp here. CheckBrief also compares the copied suffix byte for byte.
                static string Stable(string text) => Regex.Replace(text, @"_[0-9]{8}_[0-9]{6}\b", "_TIME");
                Check(Stable(original.Text) == Stable(window.CurrentProjectBrief) &&
                    original.Text.Contains("editionId") == protectedGame && original.Text.Contains("name-index") == protectedGame,
                    "Desktop routing changed the scan brief or lost the edition evidence.");
                CheckBrief(window, unsupported: protectedGame);
                Check(window.CoGoRegularExtract.IsVisible == !protectedGame &&
                    window.CurrentProjectBrief.Contains(folder), "A stale or hidden target shortcut remained after scanning.");
                if (protectedGame) CheckUnsupported(window, "missing-bootstrap", "name-index");
            }
            Scan(plain, false);
            Check(Equals(window.CoGoRegularExtract.Content, "去「提取资源」") &&
                VisibleLabels(window.CoExtractWorkbench).Any(s => s.Contains("推荐使用常规 AI 共解")),
                "A readable game did not offer the regular recommendation and extraction shortcut.");
            Click(window.CoGoRegularExtract);
            Check(window.ExtractionView.IsVisible && window.ExtractButton.IsEnabled && !window.CoExtractView.IsVisible &&
                window.CurrentCoTaskBroker == null, "Extraction shortcut did not navigate back with the same usable game.");
            Scan(blocked, true);
            // A plain sibling makes CanExtract true, but does not resolve the blocked package.
            File.WriteAllBytes(Path.Combine(blocked, "unencrypted.xp3"), readable);
            Scan(blocked, true);
            string incomplete = Directory.CreateDirectory(Path.Combine(work, "damaged")).FullName;
            File.WriteAllBytes(Path.Combine(incomplete, "data.xp3"), readable);
            File.WriteAllBytes(Path.Combine(incomplete, "broken.xp3"), new byte[256]);
            Pump(window.ScanFolderAsync(incomplete));
            Pump(window.ShowCoExtractionAsync());
            CheckBrief(window, unsupported: true);
            Check(!window.CoGoRegularExtract.IsVisible && window.CoRouteHint.Text.Contains("尚未完全确认") &&
                window.CoRouteHint.Text.Contains("常规 AI 共解") &&
                window.CoExtractTechnicalTarget.Text.Contains("incomplete-or-ambiguous") &&
                window.CoExtractTechnicalTarget.Text.Contains("broken.xp3"),
                "An incomplete inventory should offer diagnosis without promising direct extraction or sandbox priority.");
            Scan(plain, false);
            foreach (bool protectedGame in new[] { true, false })
            {
                string id = protectedGame ? "protected-project" : "regular-project";
                string project = Directory.CreateDirectory(Path.Combine(work, id)).FullName;
                DataJson.Save(Path.Combine(project, "bluebox.project.json"), new ProjectDocument
                {
                    ProjectId = id, Title = "同名项目", Engine = "Kirikiri",
                    SourceRoot = protectedGame ? blocked : plain, Status = "已完成"
                });
                File.WriteAllText(Path.Combine(project, "assets.jsonl"), "");
                Pump(window.OpenProjectAsync(project));
                Pump(window.ShowCoExtractionAsync(preferProject: true));
                CheckBrief(window, unsupported: protectedGame);
                if (protectedGame) CheckUnsupported(window, "missing-bootstrap", "name-index");
                else Check(!window.CoRouteHint.Text.Contains("没有内置沙箱方案"), "The previous protection hint leaked to a plain project.");
                Check(!window.CoGoRegularExtract.IsVisible && window.CurrentProjectBrief.Contains("bluebox_diagnose") &&
                    window.CurrentProjectBrief.Contains(project),
                    "Project completion inherited the scan-only shortcut or a stale project brief.");
            }
        }
        finally { window.Close(); }
    }

    private static void CheckUnsupported(MainWindow window, string reason, string stage)
    {
        string details = window.CoExtractTechnicalTarget.Text;
        Check(window.CoTaskBegin.IsVisible && window.CoTaskBegin.IsEnabled &&
            !ReferenceEquals(window.CoTaskBegin.Style, window.FindResource("Primary")) &&
            Equals(window.CoTaskBegin.Content, "手动打开加密沙箱") && !window.CoGoRegularExtract.IsVisible &&
            window.CoRouteHint.Text.Contains("没有内置沙箱方案") && window.CoRouteHint.Text.Contains("静态排查") &&
            !window.CoExtractTechnicalTarget.IsVisible && details.Contains("co-extract-candidate") &&
            details.Contains(reason) && details.Contains(stage), "Unsupported protection lost its route or technical evidence: " + reason);
    }

    internal static void CheckSandboxQualification(string root)
    {
        string work = Path.Combine(root, "task103-routes");
        string settings = Path.Combine(work, "Data", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        DataJson.Save(settings, new { autoCompose = false, recent = Array.Empty<object>() });
        var window = new MainWindow(false, settings);
        try
        {
            window.Show();
            void Preview(string game, bool sandbox, bool unsupported = false)
            {
                Pump(window.ScanFolderAsync(game));
                Pump(window.ShowCoExtractionAsync());
                CheckSimpleView(window);
                CheckBrief(window, sandbox, unsupported);
            }

            string yuz = Directory.CreateDirectory(Path.Combine(work, "RIDDLE JOKER")).FullName;
            Task067Xp3ModernTests.WriteInventoryPayload(yuz, damaged: true);
            Preview(yuz, false, unsupported: true);
            CheckUnsupported(window, "no-blocked-hxv4", "profile-unverified");

            foreach (bool x86 in new[] { true, false })
            {
                string game = Directory.CreateDirectory(Path.Combine(work, x86 ? "x86" : "x64")).FullName;
                Task067Xp3ModernTests.WriteInventoryHx(game);
                if (x86) CatSystemArchiveTests.WritePe(game, "Game.exe", null, includeKey: false);
                else File.WriteAllBytes(Path.Combine(game, "Game.exe"), Task062InspectAndProbeTests.MakeInspectPeImage());
                Preview(game, false, unsupported: true);
                CheckUnsupported(window, x86 ? "bres-" : "missing-bootstrap", "name-index");
            }

            if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_RIDDLE_JOKER") is { Length: > 0 } riddle)
            {
                Preview(riddle, false);
                Check(window.CoGoRegularExtract.IsVisible && window.CoGoRegularExtract.IsEnabled &&
                    window.CoRouteHint.Text.Contains("推荐使用常规 AI 共解") &&
                    !window.CoRouteHint.Text.Contains("抽验范围") &&
                    window.CoExtractTechnicalTarget.Text.Contains("video.xp3") &&
                    window.CoExtractTechnicalTarget.Text.Contains("profile-unverified") &&
                    window.CoExtractTechnicalTarget.Text.Contains("超出抽验预算"),
                    "Budget-deferred video incorrectly blocked normal extraction or lost its pending verification.");
            }

            if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_C03_ANGELS_JP") is { Length: > 0 } angels)
            {
                Preview(angels, true);
                Check(window.CoTaskBegin.IsEnabled && Equals(window.CoTaskBegin.Content, "启动加密沙箱共解") &&
                    ReferenceEquals(window.CoTaskBegin.Style, window.FindResource("Primary")) &&
                    VisibleLabels(window.CoExtractWorkbench).Any(s => s.Contains("检测到特殊加密封包")) &&
                    window.CoExtractTechnicalTarget.Text.Contains("bootstrap-layout-verified") &&
                    !window.CoGoRegularExtract.IsVisible,
                    "Statically verified x86 Hxv4 did not select the sandbox route.");
            }
        }
        finally { window.Close(); }
    }

    internal static void CheckPeHistory(string root)
    {
        string work = Path.Combine(root, "task105-history");
        string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        string project = Directory.CreateDirectory(Path.Combine(work, "project")).FullName;
        string settings = Path.Combine(Directory.CreateDirectory(Path.Combine(work, "Data")).FullName, "settings.json");
        DataJson.Save(settings, new { autoCompose = false, recent = Array.Empty<object>() });
        TopicCEditionInventoryTests.WriteXp3Program(source, "patch4.xp3");
        File.WriteAllBytes(Path.Combine(source, "story.xp3"),
            Xp3Tests.MakeOrdinary(("story.ks", "Visible text in the regular package."u8.ToArray(), false)));
        DataJson.Save(Path.Combine(project, "bluebox.project.json"), new ProjectDocument
        {
            ProjectId = "task105-history", Title = "旧项目", Engine = "Kirikiri", SourceRoot = source, Status = "已完成",
            PackageCoverage = [new() { Source = "story.xp3", Format = "XP3" }, new() { Source = "patch4.xp3", Format = "XP3?" }]
        });
        File.WriteAllText(Path.Combine(project, "assets.jsonl"), "");
        var window = new MainWindow(false, settings);
        try
        {
            window.Show();
            Pump(window.OpenProjectAsync(project));
            Pump(window.ShowCoExtractionAsync(preferProject: true));
            Pump(window.PrepareCoTaskAsync());
            Check(window.CoTaskController?.Snapshot().State == CoTaskState.PendingDecision &&
                window.CoTaskPackages.Items.Count == 1 && window.CoTaskTechnicalText.Text.Contains("story.xp3") &&
                !window.CoTaskTechnicalText.Text.Contains("patch4.xp3"),
                "Historical coverage reintroduced a PE companion into the package selection.");
            Click(window.CoTaskDismiss);
        }
        finally { window.Close(); }
    }

    internal static void CheckSabbat(string root, string source)
    {
        string work = Path.Combine(root, "task105-sabbat");
        string settings = Path.Combine(Directory.CreateDirectory(Path.Combine(work, "Data")).FullName, "settings.json");
        DataJson.Save(settings, new { autoCompose = false, recent = Array.Empty<object>() });
        var window = new MainWindow(false, settings);
        try
        {
            window.Show();
            var scan = window.ScanFolderAsync(source);
            Pump(scan);
            var game = scan.Result?.Candidates.Single(c => c.EngineId == "kirikiri")
                ?? throw new InvalidOperationException("Sabbat was not recognized as Kirikiri.");
            Pump(window.ShowCoExtractionAsync());
            CheckSimpleView(window);
            CheckBrief(window, sandbox: true);
            Check(!window.CoGoRegularExtract.IsVisible &&
                window.CoExtractTechnicalTarget.Text.Contains("bootstrap-layout-verified") &&
                window.CoExtractTechnicalTarget.Text.Contains("patch4.xp3"),
                "Sabbat lost the verified sandbox route or the PE companion warning.");

            const string patch = "patch4.xp3";
            var edition = KirikiriEditionInventory.Inspect(game.Root);
            var main = edition.Programs.Single(p => p.RelativePath == "SabbatOfTheWitch.exe");
            Check(edition.RecommendedRoute == "co-extract-candidate" && edition.Packages.Length == 15 &&
                edition.Packages.All(p => p.Family == "Hxv4" && p.RelativePath != patch) &&
                edition.Programs.Any(p => p is { RelativePath: patch, Role: "patch-companion", Architecture: "x86" }) &&
                edition.Warnings.Any(s => s.Contains(patch)) &&
                main is { Role: "main-executable", Architecture: "x86", HasSignature: true, Sha256: not null },
                "Unexpected Sabbat program or archive inventory.");
            var rows = new ScanSourceOverview(game).Rows.Where(p => !p.Temporary && p.SourceRole != "peripheral").ToArray();
            var xp3 = rows.Where(p => p.Source.EndsWith(".xp3", StringComparison.OrdinalIgnoreCase)).ToArray();
            Check(xp3.Length == 15 && xp3.Select(p => p.Source).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .SetEquals(edition.Packages.Select(p => p.RelativePath)) &&
                !game.Packages.Any(p => Path.GetFileName(p).Equals(patch, StringComparison.OrdinalIgnoreCase)),
                "A companion module entered the normal scan or a real XP3 disappeared.");

            // Exercise the plan without opening a broker or requesting consent for any native code.
            var packages = rows.Select((row, i) => (Id: $"pkg{i + 1}", Path: SafeFiles.Child(game.Root, row.Source)))
                .ToDictionary(item => item.Id, item => item.Path);
            var stage = Path.Combine(work, "stage");
            var binding = new CoTaskBinding("scan", "task105-sabbat", "", "", game.Root, 0, "desktop", "", stage,
                packages, ["mock-inspect"], new(TimeSpan.FromMinutes(1), 1, 1 << 20, 1, 1));
            var prepared = CoHxPlan.Prepare(binding, edition, default, out var error);
            Check((error == null || prepared.HxWarnings.Length > 0) &&
                prepared.HxPlan is { Packages.Length: 15 } plan && prepared.HxPlanCandidates.Length == 1 &&
                plan.Packages.Select(id => Path.GetRelativePath(game.Root, packages[id])).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .SetEquals(edition.Packages.Select(p => p.RelativePath)) && plan.SourceSha256 == main.Sha256 &&
                prepared.Components[CoHxPlan.Component] == SafeFiles.Child(game.Root, main.RelativePath) &&
                !Directory.Exists(stage) && window.CoTaskController == null && window.CurrentCoTaskBroker == null,
                "Sabbat did not statically bind all fifteen archives to the original executable.");
        }
        finally { window.Close(); }
    }

    private static void CheckPairingHidden(MainWindow window)
    {
        window.UpdateLayout();
        Check(!window.CoTaskPairing.IsVisible && window.CoTaskCode.Text.Length == 0 &&
            !window.CoTaskCopyCode.IsEnabled && !window.CoTaskCopyPrompt.IsEnabled &&
            window.CoTaskCopyStatus.Text.Length == 0, "A hidden pairing panel retained a credential or copy state.");
    }

    private static void CheckPrompt(MainWindow window, bool pending)
    {
        window.UpdateLayout();
        var broker = window.CurrentCoTaskBroker!;
        string expectedPromptLabel = pending ? "复制指令（待授权）" : "复制启动指令发给 AI";
        Check(!broker.IsPaired && window.CoTaskPairing.IsVisible && window.CoTaskCode.IsVisible &&
            window.CoTaskCode.IsReadOnly && window.CoTaskCode.MinWidth >= 280 &&
            window.CoTaskCode.Text.Length == 32 && window.CoTaskCode.Text == broker.PairingCode &&
            window.CoTaskCode.ExtentWidth <= window.CoTaskCode.ViewportWidth &&
            window.CoTaskPairingStep.IsVisible == pending &&
            window.CoTaskCopyCode.IsVisible && Equals(window.CoTaskCopyCode.Content, "仅复制配对码") &&
            window.CoTaskCopyPrompt.IsVisible && Equals(window.CoTaskCopyPrompt.Content, expectedPromptLabel) &&
            ReferenceEquals(window.CoTaskCopyPrompt.Style, window.FindResource("Primary")) == !pending,
            "Pairing controls must show the complete code, clear state and single primary emphasis.");

        // Only keep boolean comparisons. Never print clipboard data or include it in assertion messages.
        var previous = window.WriteCoTaskClipboard;
        bool simulation = !pending && window.CoTaskController!.Snapshot().EffectiveMode == "simulation-only";
        bool correct = false;
        int copies = 0;
        window.WriteCoTaskClipboard = text =>
        {
            copies++;
            bool guidance = pending || simulation
                ? !text.Contains("混合分包") && !text.Contains("自主推进") &&
                    (!simulation || text.Contains("仅测试连接") && text.Contains("不要提取") && !text.Contains("继续提取"))
                : text.Contains("常规 MCP / CLI") && text.Contains("自主推进") &&
                    text.Contains("混合分包") && text.Contains("封包") && text.Contains("预算") &&
                    text.Contains("个别异常包不要中断整作") && text.Contains("如实汇总");
            correct = guidance && text.Contains("蓝匣") && text.Contains("BlueBox") && text.Contains("加密沙箱共解") &&
                text.Split(broker.PairingCode, StringSplitOptions.None).Length == 2 && text.Contains(ExpectedGuide) &&
                text.Contains("bluebox_co_request(pairingCode=") && text.Contains("勿") && text.Contains("复述") &&
                text.Contains("授权并开始共解") == pending && (text.Contains("完成加密沙箱授权") || text.Contains("已完成授权")) == !pending;
        };
        Click(window.CoTaskCopyPrompt);
        Check(correct && copies == 1 && window.CoTaskCopyStatus.Text == "已复制发给 AI 的启动指令",
            "Prompt copy missed the credential, guide, safety warning or correct authorization state.");
        window.WriteCoTaskClipboard = text => correct = text == broker.PairingCode;
        correct = false;
        Click(window.CoTaskCopyCode);
        Check(correct && window.CoTaskCopyStatus.Text == "已复制", "Code-only copy included additional content.");
        window.WriteCoTaskClipboard = _ => throw new System.Runtime.InteropServices.COMException("clipboard locked");
        foreach (var button in new[] { window.CoTaskCopyCode, window.CoTaskCopyPrompt })
        {
            window.CoTaskCode.Select(0, 0);
            Click(button);
            Check(window.CoTaskCopyStatus.Text.Contains("手动复制") && window.CoTaskCode.SelectionLength == 32 &&
                button.IsEnabled, "Clipboard contention must leave manual copying available.");
        }
        Check(window.CoTaskController!.Snapshot().State == (pending ? CoTaskState.PendingDecision : CoTaskState.Active) &&
            !broker.IsPaired, "Copying the prompt changed consent or paired the task.");
        window.WriteCoTaskClipboard = previous;
    }

    private static void Pair(MainWindow window, string work, CoTaskState state)
    {
        var broker = window.CurrentCoTaskBroker!;
        var client = new BlueBox.Cli.CoTaskClient(work);
        var request = client.SendAsync(new CoTaskCommand("request"), broker.PairingCode);
        Pump(request);
        window.RenderCoTask();
        Check(broker.IsPaired && request.Result.Task?.State == state,
            "Pairing did not preserve the desktop decision.");
        CheckPairingHidden(window);
    }

    internal static void Run(string root)
    {
        // The default suite and --check-c1-consent own the WPF STA and resource dictionary.
        string work = Directory.CreateDirectory(Path.Combine(root, "task080-desktop")).FullName;
        string settings = Path.Combine(work, "Data", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        var store = new UserSettingsStore(settings);
        DataJson.Save(settings, new { allowCoWorkerAppContainerProfile = true, coWorkerProfileReceipt = "invalid" });
        Check(!store.Read().AllowCoWorkerAppContainerProfile, "Manually editing settings granted a sensitive permission.");
        DataJson.Save(settings, new { autoCompose = false, recent = Array.Empty<object>() });
        Check(!store.Read().AllowCoWorkerAppContainerProfile, "Old settings silently enabled profile registration.");
        string scan = Directory.CreateDirectory(Path.Combine(work, "游戏甲")).FullName;
        File.WriteAllBytes(Path.Combine(scan, "image.dat"), new byte[128]);
        File.WriteAllBytes(Path.Combine(scan, "voice.dat"), new byte[128]);

        string source = Directory.CreateDirectory(Path.Combine(work, "游戏乙")).FullName;
        File.WriteAllBytes(Path.Combine(source, "archive.dat"), new byte[128]);
        string project = Directory.CreateDirectory(Path.Combine(work, "项目乙")).FullName;
        string manifest = Path.Combine(project, "bluebox.project.json");
        DataJson.Save(manifest, new ProjectDocument
        {
            ProjectId = "studio-02", Title = "项目乙", Status = "已完成", SourceRoot = source,
            PackageCoverage = [new() { Source = "archive.dat", Format = "test" }]
        });
        File.WriteAllText(Path.Combine(project, "assets.jsonl"), "");

        var demo = new MainWindow(true, settings);
        try
        {
            demo.Show();
            Click(demo.NavSettings);
            Click(demo.NavCoPermissions);
            Check(!demo.AllowCoWorkerProfiles.IsEnabled, "Render-demo allowed a profile grant.");
            Pump(demo.ShowCoExtractionAsync());
            Pump(demo.PrepareCoTaskAsync());
            Check(!demo.CoTaskBegin.IsVisible && !demo.CoTaskCard.IsVisible &&
                demo.CurrentCoTaskBroker == null && demo.CoTaskCardDisplayCount == 0,
                "Render-demo opened a broker.");
        }
        finally { demo.Close(); }

        var window = new MainWindow(false, settings);
        try
        {
            window.Show();
            Pump(window.ScanFolderAsync(scan));
            Pump(window.ShowCoExtractionAsync());
            CheckSimpleView(window);
            CheckBrief(window);
            Check(window.CoTaskCardDisplayCount == 0 && window.CoTaskBegin.IsVisible &&
                window.CoTaskBegin.IsEnabled && Equals(window.CoTaskBegin.Content, "加密沙箱共解"),
                "An ordinary game did not keep the secondary sandbox entry available without starting a task.");
            Pump(Task.WhenAll(Enumerable.Range(0, 10).Select(_ => window.PrepareCoTaskAsync())));
            var task = window.CoTaskController ?? throw new Exception(window.CoTaskNotice.Text);
            Check(window.CoTaskCardDisplayCount == 1 && window.CoTaskCard.IsVisible &&
                window.CoTaskStage.IsChecked == true && !window.CoTaskRegister.IsEnabled &&
                !window.CoTaskPatch.IsEnabled && window.CoTaskCreate.IsEnabled &&
                !window.CoTaskTarget.IsVisible && task.Snapshot().State == CoTaskState.PendingDecision,
                "Incorrect initial decision card, budget/pairing or write choice.");

            CheckPrompt(window, pending: true);
            Check(window.CoTaskApprove.IsVisible && window.CoTaskDismiss.IsVisible &&
                Equals(window.CoTaskApprove.Content, "授权并开始共解") && Equals(window.CoTaskDismiss.Content, "取消") &&
                ReferenceEquals(window.CoTaskApprove.Style, window.FindResource("Primary")) &&
                window.FindName("CoTaskRegular") is not Button { IsVisible: true } &&
                !VisibleLabels(window.CoExtractWorkbench).Contains("改用常规方式"),
                "The approval card must show direct pairing and a single primary approval decision.");

            Check(!window.CoTaskApprove.IsEnabled && !window.CoTaskDiagnostics.IsExpanded &&
                window.CoTaskInspect.IsChecked == false && window.CoTaskVerify.IsChecked == false,
                "A new task selected diagnostics by default.");
            CheckSimpleView(window);
            OpenDiagnostics(window);
            Toggle(window.CoTaskInspect, true);
            Check(window.CoTaskApprove.IsEnabled && window.CoTaskApproveHint.Text.Contains("连接"),
                "Missing explicit rehearsal summary.");
            window.CoTaskCreate.IsChecked = true;
            Check(!window.CoTaskRegister.IsEnabled && window.CoTaskStage.IsChecked == false &&
                !window.CoTaskApprove.IsEnabled && !window.CoTaskInspect.IsEnabled && window.CoTaskInspect.IsChecked == false &&
                window.CoTaskApproveHint.Text.Contains("仅暂存测试"), "Simulated approval allowed project creation.");
            window.CoTaskStage.IsChecked = true;
            Check(window.CoTaskRegister.IsChecked == false && !window.CoTaskRegister.IsEnabled &&
                !window.CoTaskApprove.IsEnabled && window.CoTaskInspect.IsEnabled,
                "Registration survived switching to stage-only.");
            OpenDiagnostics(window);
            Toggle(window.CoTaskInspect, true);
            window.CoTaskPackagesExpander.IsExpanded = true;
            window.UpdateLayout();
            Check(window.CoTaskSelectAll.IsVisible, "The package list is not reachable.");
            window.CoTaskSelectAll.IsChecked = false;
            Click(window.CoTaskSelectAll);
            Check(!window.CoTaskApprove.IsEnabled, "Empty package selection was approvable.");
            window.CoTaskSelectAll.IsChecked = true;
            Click(window.CoTaskSelectAll);
            Click(window.CoTaskApprove);
            Check(task.Snapshot() is { State: CoTaskState.Active, Policy: CoWritePolicy.StageOnly,
                RegisterOnSuccess: false, Tools: ["mock-inspect"], EffectiveMode: "simulation-only", CanCommit: false,
                AllowedPackageCount: 0 } && !window.CoTaskCard.IsVisible && window.CoTaskNotice.Text.Contains("仅测试连接") &&
                window.CoTaskProgress.IsVisible && !window.CoProfileGranted,
                "User selection changed at activation or a mock task acquired profile consent.");
            Check(task.AuthorizedBinding == null, "Simulation retained a host-only component grant.");
            CheckPrompt(window, pending: false);

            string? binding = task.BindingDigest;
            var refresh = window.RescanCoTargetAsync();
            Pump(refresh);
            Check(refresh.Result && !window.CoTaskTarget.IsVisible, "Rescanning the same game duplicated its title.");
            Pump(window.OpenProjectAsync(project));
            Pump(window.ShowCoExtractionAsync(preferProject: true));
            Click(window.NavLibrary);
            Pump(window.ShowCoExtractionAsync(preferProject: true));
            Pump(window.PrepareCoTaskAsync());
            Check(window.CoTaskController == task && task.BindingDigest == binding && task.Snapshot().State == CoTaskState.Active &&
                window.CoTaskTarget.IsVisible && window.CoTaskTarget.Text.Contains("锁定") &&
                window.CoTaskTarget.Text.Contains("与上方浏览目标不同") &&
                window.CoTaskTarget.Text.Contains(Path.GetFileName(scan), StringComparison.Ordinal) &&
                !window.CoTaskTarget.Text.Contains(scan, StringComparison.Ordinal) &&
                window.CoTaskLocation.Text.Contains(scan, StringComparison.Ordinal) && window.CoTaskCardDisplayCount == 1 &&
                window.CoUserDecisionCount == 1 && window.CoExtraConsentPromptCount == 0,
                "Navigation, rescan or diagnosis replaced the grant.");
            Click(window.CoTaskStop);
            Check(task.Snapshot().State == CoTaskState.Stopped, "Host stop did not revoke the task.");
            CheckPairingHidden(window);
            CheckProfileChoices(window, settings, store);

            Pump(window.PrepareCoTaskAsync());
            Check(window.CoTaskCard.IsVisible && window.CoTaskPatch.IsEnabled &&
                !window.CoTaskTarget.IsVisible && window.CoTaskCode.IsVisible &&
                window.CoTaskLocation.Text.Contains(source, StringComparison.Ordinal), "Wrong project source or hidden pairing code.");
            Click(window.CoTaskDismiss);
            Check(window.CoTaskController?.Snapshot().State == CoTaskState.Rejected,
                "Dismissal retained extension rights.");
            CheckPairingHidden(window);

            Pump(window.PrepareCoTaskAsync());
            Click(window.CoTaskDismiss);
            Check(window.CoTaskController?.Snapshot().State == CoTaskState.Rejected,
                "Cancel left a task pending.");
            Pump(window.PrepareCoTaskAsync());
            window.CoTaskPatch.IsChecked = true;
            Check(window.CoTaskLocation.Text.Contains(project, StringComparison.Ordinal) &&
                !window.CoTaskWriteHint.Text.Contains(project, StringComparison.Ordinal) &&
                !window.CoTaskRegister.IsEnabled && !window.CoTaskApprove.IsEnabled && !window.CoTaskVerify.IsEnabled &&
                window.CoTaskApproveHint.Text.Contains("仅暂存测试"), "A rehearsal could patch an existing project.");
            var patch = window.CoTaskController ?? throw new Exception(window.CoTaskNotice.Text);
            Check(patch.Snapshot().State == CoTaskState.PendingDecision, "Patch bypassed desktop authorization.");
            window.CoTaskStage.IsChecked = true;
            OpenDiagnostics(window);
            Toggle(window.CoTaskVerify, true);
            Click(window.CoTaskApprove);
            Check(patch.Snapshot() is { State: CoTaskState.Active, Policy: CoWritePolicy.StageOnly, RegisterOnSuccess: false },
                "Diagnostic task retained the rejected patch policy.");
            window.Close();
            Check(patch.Snapshot().State == CoTaskState.Stopped && window.CurrentCoTaskBroker == null &&
                window.CoTaskController == null && window.CoTaskCode.Text.Length == 0,
                "Shutdown retained the broker, pairing code or active grant.");
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    internal static void CheckHxCard(string root, int desiredGiB = 16)
    {
        string cardRoot = Path.Combine(root, "task090-card-" + desiredGiB);
        if (Directory.Exists(cardRoot)) cardRoot += "-" + Guid.NewGuid().ToString("N");
        string work = Directory.CreateDirectory(cardRoot).FullName;
        string settings = Path.Combine(work, "Data", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        DataJson.Save(settings, new { autoCompose = false, recent = Array.Empty<object>() });
        string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        string[] names = [.. Enumerable.Range(1, 13).Select(i => $"set{i}.xp3"), "launcher.exe", "patch.zip"];
        var packages = Enumerable.Range(0, names.Length).ToDictionary(i => $"pkg{i + 1}", i => Path.Combine(source, names[i]));
        foreach (var file in packages.Values) File.WriteAllText(file, "synthetic source for UI only");
        string[] eligible = packages.Keys.Take(13).ToArray();
        // Supply the frozen result of static inspection. Never load or invoke a game component.
        var binding = new CoTaskBinding("scan", "case-a", "", Path.Combine(work, "planned"), source, 0,
            "test", "", Path.Combine(work, "stage"), packages,
            ["mock-inspect", "mock-verify", "echo", CoHxPlan.Action, CoHxPlan.Extract, CoHxPlan.Compose, CoHxPlan.Audit, CoHxPlan.Pipeline],
            new(TimeSpan.FromMinutes(30), 64, 16L << 30, 100_000, 2))
        {
            Components = new() { [CoHxPlan.Component] = packages["pkg14"] },
            HxPlan = new(new string('A', 32), new string('B', 64), SafeFiles.HashFile(packages["pkg14"]), eligible),
            CommitBridge = new(work)
        };
        using var worker = new CoWorkerHost(Path.Combine(AppContext.BaseDirectory, "tools", "co-worker"), binding.StagingRoot);
        using var policy = new CoTaskPolicy(binding, worker);
        const long initial = 16L << 30;
        foreach (long invalid in new[] { 0, initial - 1, 24L << 30, (64L << 30) + 1, long.MaxValue })
            Check(!policy.Decide(true, eligible, [CoHxPlan.Extract], CoWritePolicy.StageOnly, false,
                [CoHxPlan.Component], invalid), "Accepted non-tier byte budget.");
        Check(!policy.Decide(true, eligible, ["mock-inspect"], CoWritePolicy.StageOnly, false, [], 32L << 30) &&
            policy.Snapshot() is { BytesLeft: initial, State: CoTaskState.PendingDecision }, "Simulation could inflate its budget.");
        using (var limited = new CoTaskPolicy(binding with { Budget = binding.Budget with { MaxBytes = 65536 } }, worker))
            Check(!limited.Decide(true, eligible, [CoHxPlan.Extract], CoWritePolicy.StageOnly, false,
                [CoHxPlan.Component], initial) && limited.Snapshot().BytesLeft == 65536, "A custom limit was overridden.");
        long free = 24L << 30;
        int automaticCopies = 0;
        var window = new MainWindow(false, settings)
        {
            CoVolumeFreeBytes = _ => free,
            WriteCoTaskClipboard = _ => automaticCopies++
        };
        try
        {
            window.Show();
            Pump(window.ScanFolderAsync(source));
            Pump(window.ShowCoExtractionAsync());
            window.AttachCoTaskCard("情况 A", names, false, binding, policy, worker);
            CheckSimpleView(window);
            Check(!window.CoTaskTarget.IsVisible && window.CoTaskPairing.IsVisible && window.CoTaskCode.IsVisible &&
                !ReferenceEquals(window.CoTaskCopyPrompt.Style, window.FindResource("Primary")),
                "A frozen source duplicated the current target or failed to show direct non-primary pairing before approval.");
            var native = window.CoTaskComponents.Children.OfType<CheckBox>().Single();
            var hint = window.CoTaskApproveHint;
            var tier = window.CoTaskByteBudget;
            var volume = window.CoTaskVolumeHint;
            Check(tier is { IsVisible: true, IsEnabled: false, SelectedIndex: 0 } &&
                tier.Items.Cast<ComboBoxItem>().Select(i => i.Content).SequenceEqual(new object[] { "16 GiB（默认）", "32 GiB", "64 GiB" }) &&
                volume.Text.Contains("24") && volume.Foreground != Brushes.Firebrick, "Missing default limit or volume.");
            Check(window.CoTaskCard.IsVisible && native.IsVisible && native.IsChecked == false &&
                !window.CoTaskProfileNotice.IsVisible && window.CoTaskProfileOnce.IsChecked == false &&
                !window.CoTaskWriteResetNotice.IsVisible && !window.CoTaskApprove.IsEnabled && hint.IsVisible &&
                window.CoTaskPackageCount.IsVisible && !window.CoTaskSelectAll.IsVisible &&
                window.CoTaskPackageCount.Text.Contains("15/15") && hint.Text.Contains("解密") &&
                !window.CoTaskDiagnostics.IsExpanded && window.CoTaskInspect.IsChecked == false &&
                window.CoTaskVerify.IsChecked == false && window.CoTaskEcho.IsChecked == false,
                "The initial card did not show the actual default scope.");
            Check(VisibleLabels(native).Contains("允许在隔离沙箱中解密并提取该游戏的加密封包") &&
                !window.CoTaskTarget.Text.Contains(source), "The user-facing permission contains the wrong action or a path.");
            window.CoTaskTechDetails.IsExpanded = true;
            window.UpdateLayout();
            string technical = string.Join("\n", VisibleLabels(window.CoTaskTechDetails));
            string[] required = [source, binding.StagingRoot, binding.PlannedOutputRoot, "SHA-256",
                binding.HxPlan!.SourceSha256, binding.HxPlan.BootstrapSha256, "AppContainer", "Job Object", "bootstrap.dll",
                "并发", "派生上限", "内存", "秒", "mock-inspect", "mock-verify", "echo",
                CoHxPlan.Action, CoHxPlan.Extract, CoHxPlan.Compose, CoHxPlan.Audit, CoHxPlan.Pipeline, "pkg1", "set1.xp3"];
            Check(required.All(value => technical.Contains(value, StringComparison.OrdinalIgnoreCase)),
                "An auditable permission, source digest or mapping is missing from expanded technical details.");
            window.CoTaskTechDetails.IsExpanded = false;
            window.CoTaskPackagesExpander.IsExpanded = true;
            window.UpdateLayout();
            for (int i = 0; i < names.Length; i++)
            {
                var item = Package(i);
                Check(item.IsChecked == true && item.IsEnabled && item.Content is TextBlock label &&
                    label.Text.Contains(names[i]) && !HasInternalLabels(label.Text) &&
                    label.Text.Contains("无需解密") == (i == 13) && label.Text.Contains("不适用") == (i == 14), "Wrong package label or default.");
            }
            Toggle(window.CoTaskSelectAll, false);
            Check(!window.CoTaskApprove.IsEnabled && hint.Text.Contains("封包") &&
                hint.Text.Contains("解密"), "Missing package/authorization reasons.");
            Toggle(window.CoTaskSelectAll, true);
            OpenDiagnostics(window);
            Toggle(window.CoTaskVerify, true);
            window.CoTaskCreate.IsChecked = true;
            Check(!window.CoTaskApprove.IsEnabled && !window.CoTaskRegister.IsEnabled &&
                window.CoTaskVerify.IsChecked == false && !window.CoTaskVerify.IsEnabled && !window.CoTaskEcho.IsEnabled &&
                native.IsChecked == false && hint.Text.Contains("解密授权") && hint.Text.Contains("仅暂存测试"),
                "Simulated creation enabled or auto-selected decryption.");
            window.CoTaskTechDetails.IsExpanded = false;
            window.CoTaskPackagesExpander.IsExpanded = false;
            if (desiredGiB == 32) window.CoTaskStage.IsChecked = true;
            Toggle(native, true);
            Check(window.CoTaskCreate.IsChecked == true && window.CoTaskRegister.IsChecked == true &&
                window.CoTaskRegister.IsEnabled && !window.CoTaskWriteResetNotice.IsVisible &&
                window.CoTaskProfileNotice.IsVisible && window.CoTaskProfileOnce.IsVisible &&
                Equals(window.CoTaskProfileOnce.Content, "仅本次任务允许开启隔离沙箱") &&
                !window.CoTaskApprove.IsEnabled, "Opt-in lost the save selection or silently granted sandbox consent.");
            CheckSimpleView(window);
            window.CoTaskNative.IsExpanded = false;
            window.UpdateLayout();
            Check(window.CoTaskProfileNotice.IsVisible && window.CoTaskProfileOnce.IsVisible &&
                !window.CoTaskProfileSaved.IsVisible && !window.CoTaskApprove.IsEnabled && hint.IsVisible &&
                hint.Text.Contains("隔离沙箱"), "The missing permission was hidden or inaccurate.");
            window.CoTaskNative.IsExpanded = true;
            window.CoTaskPackagesExpander.IsExpanded = true;
            window.UpdateLayout();
            Check(window.CoTaskPackageCount.Text.Contains("13/13") && window.CoTaskPackageCount.Text.Contains("跳过 2") &&
                Package(13) is { IsChecked: false, IsEnabled: false } && Package(14) is { IsChecked: false, IsEnabled: false },
                "Two ineligible packages were not cleared and disabled.");
            Toggle(window.CoTaskSelectAll, false);
            Check(!window.CoTaskApprove.IsEnabled && hint.Text.Contains("封包") &&
                hint.Text.Contains("隔离沙箱"), "Incomplete package or permission reasons.");
            Toggle(window.CoTaskSelectAll, true);
            Toggle(Package(0), false);
            Check(window.CoTaskPackageCount.Text.Contains("12/13"), "Manual narrowing failed.");
            window.CoTaskStage.IsChecked = true;
            Check(!window.CoTaskRegister.IsEnabled && window.CoTaskRegister.IsChecked == false &&
                !window.CoTaskInspect.IsEnabled, "Temporary-only mode retained registration or exposed simulation.");
            window.CoTaskCreate.IsChecked = true;
            Check(window.CoTaskRegister.IsChecked == true, "Choosing to save did not default to adding the project.");
            if (desiredGiB != 16) Toggle(window.CoTaskRegister, false);
            window.CoTaskStage.IsChecked = true;
            window.CoTaskCreate.IsChecked = true;
            Toggle(window.CoTaskProfileOnce, true);
            tier.SelectedIndex = 2;
            Check(tier.IsEnabled && window.CoTaskRegister.IsChecked == (desiredGiB == 16) && volume.Foreground == Brushes.Firebrick &&
                policy.Snapshot().BytesLeft == initial, "Pending selection silently changed the grant, or hid low space.");
            Toggle(native, false);
            Check(!tier.IsEnabled && tier.SelectedIndex == 0 && window.CoTaskStage.IsChecked == true &&
                window.CoTaskRegister.IsChecked == false && !window.CoTaskRegister.IsEnabled &&
                window.CoTaskProfileOnce.IsChecked == false && !window.CoTaskApprove.IsEnabled &&
                window.CoTaskWriteResetNotice.IsVisible && window.CoTaskWriteResetNotice.Text.Contains("仅暂存测试"),
                "Opt-out retained write rights, profile consent or an elevated budget, or gave no notice.");
            Check(!window.CoTaskProfileNotice.IsVisible && Package(13) is { IsEnabled: true, IsChecked: false } &&
                window.CoTaskPackageCount.Text.Contains("12/15") && hint.Text.Contains("解密"),
                "Disabling Hxv4 broadened the grant or retained the native tool.");
            Toggle(native, true);
            Check(Package(0).IsChecked == false && window.CoTaskPackageCount.Text.Contains("12/13") &&
                window.CoTaskCreate.IsChecked == true && window.CoTaskRegister.IsChecked == (desiredGiB == 16) &&
                !window.CoTaskApprove.IsEnabled && window.CoTaskProfileOnce.IsChecked == false,
                "Re-enabling decryption restored a manually excluded package, registration or consent.");
            Toggle(window.CoTaskSelectAll, true);
            Toggle(window.CoTaskProfileOnce, true);
            window.CoTaskCreate.IsChecked = true;
            Toggle(window.CoTaskSelectAll, false);
            Check(!window.CoTaskApprove.IsEnabled && hint.Text.Contains("封包"),
                "Native write policy did not require an eligible package.");
            Toggle(window.CoTaskSelectAll, true);
            Toggle(window.CoTaskRegister, true);
            tier.SelectedIndex = -1;
            Check(!window.CoTaskApprove.IsEnabled, "A missing tier granted permission.");
            tier.SelectedIndex = desiredGiB switch { 16 => 0, 32 => 1, 64 => 2, _ => throw new InvalidOperationException() };
            Check(hint.Text.Contains($"缓存上限 {desiredGiB} GiB") && volume.Text.Contains("项目") &&
                (volume.Foreground == Brushes.Firebrick) == (desiredGiB > 24) && window.CoTaskLimits.Text.Contains($"{desiredGiB:N2} GiB") &&
                policy.Snapshot().BytesLeft == initial && !window.CoTaskWriteHint.Text.Contains(binding.PlannedOutputRoot) &&
                window.CoTaskLocation.Text.Contains(binding.PlannedOutputRoot),
                "Approved tier, target volume or frozen path was not reflected.");
            free = 96L << 30;
            Toggle(window.CoTaskRegister, true);
            Check(volume.Text.Contains("96") && volume.Foreground != Brushes.Firebrick, "Capacity warning was stale.");
            Check(window.CoTaskApprove.IsEnabled && !window.CoProfileGranted && !window.CoTaskWriteResetNotice.IsVisible &&
                hint.Text.Contains("13 个") && hint.Text.Contains("已就绪") && hint.Text.Contains("自动新建项目并加入资源库"),
                "Approval summary did not reflect the final selection.");
            window.CoTaskPackagesExpander.IsExpanded = false;
            CheckSimpleView(window);
            if (desiredGiB == 32)
            {
                CheckPrompt(window, pending: true);
                Pair(window, work, CoTaskState.PendingDecision);
                Check(window.CoTaskApprove.IsVisible && window.CoTaskApprove.IsEnabled && !window.CoProfileGranted,
                    "Early pairing bypassed approval or disabled the desktop decision.");
            }
            Click(window.CoTaskApprove);
            window.UpdateLayout();
            if (desiredGiB == 32) CheckPairingHidden(window);
            else
            {
                Check(window.CoTaskPairing.IsVisible &&
                    window.CoTaskNotice.Text.Contains("已授权") && window.CoTaskNotice.Text.Contains("启动指令"),
                    "Approved task did not immediately present the pairing prompt.");
                CheckPrompt(window, pending: false);
                if (desiredGiB == 16) Pair(window, work, CoTaskState.Active);
            }
            Pump(window.PrepareCoTaskAsync());
            var grant = policy.Snapshot();
            long chosen = (long)desiredGiB << 30;
            VerifyBudgetHistory(work, chosen);
            Check(automaticCopies == 0, "Preparing, pairing or authorizing wrote to the clipboard without a click.");
            Check(grant.BytesLeft == chosen && window.CoTaskCounts.Text.Contains($"{desiredGiB:N2} GiB") &&
                !policy.Decide(true, eligible, [CoHxPlan.Extract], CoWritePolicy.StageOnly, false, [CoHxPlan.Component], 64L << 30) &&
                policy.Snapshot().BytesLeft == chosen && binding.Budget.MaxBytes == initial,
                "The granted byte limit was lost or could be changed after approval.");
            Check(grant is { State: CoTaskState.Active, Policy: CoWritePolicy.CreateProject, RegisterOnSuccess: true,
                Components: [CoHxPlan.Component], EffectiveMode: "commit-ready", CanCommit: true, AllowedPackageCount: 13,
                MissingRequirements.Length: 0 } && grant.Packages.SequenceEqual(eligible) && grant.Tools.Length == 5 &&
                grant.Tools.Contains(CoHxPlan.Pipeline) && window.CoTaskCardDisplayCount == 1 && window.CoUserDecisionCount == 1 &&
                window.CoExtraConsentPromptCount == 0 && worker.ActualProcessStartCount == 0 && worker.ProfileRegistrationCount == 0,
                "Unexpected scope, extra prompt or worker launch.");
            CheckSimpleView(window);
            Check(window.CoTaskCounts.Text.Contains("剩余时间") && window.CoTaskCounts.Text.Contains("项目尚未保存"),
                "The initial task did not show the tool budget and publication status.");
            var finishing = grant with { State = CoTaskState.Finalizing, SecondsLeft = 0, HostSecondsLeft = 73 };
            var progress = MainWindow.DescribeCoTaskBudget(finishing);
            Check(progress.Contains("保存剩余时间 1 分 13 秒") && !HasInternalLabels(progress),
                "A host finalization displayed the expired tool deadline.");
            var receipt = new CoHxCommitSummary("registration-pending", "case-a", 7, 0, 0, null, true, false)
                { SkippedExecutableAssets = 1 };
            var retry = finishing with { State = CoTaskState.Active, PublicationState = "published-pending-registration", HxCommit = receipt };
            progress = MainWindow.DescribeCoTaskBudget(retry);
            Check(progress.Contains("项目已保存，待加入资源库") && progress.Contains("已安全过滤可执行文件 1 项"),
                "Pending registration or the executable exclusion count was hidden.");
            var done = retry with { State = CoTaskState.Completed, HostSecondsLeft = 0, PublicationState = "registered",
                HxCommit = receipt with { Registered = true } };
            progress = MainWindow.DescribeCoTaskBudget(done);
            Check(progress.Contains("项目已保存并加入资源库") && !progress.Contains("剩余时间") &&
                MainWindow.DescribeCoTaskBudget(done with { PublicationState = "published", RegisterOnSuccess = false,
                    HxCommit = receipt }).Contains("项目已保存"), "Terminal state still showed a countdown or wrong publication state.");
        }
        finally { window.Close(); }

        CheckBox Package(int index) => PackageAt(window, index);
    }

    private static CheckBox PackageAt(MainWindow window, int index)
    {
        var list = window.CoTaskPackages;
        list.ScrollIntoView(list.Items[index]);
        window.UpdateLayout();
        return FindCheckBox(list.ItemContainerGenerator.ContainerFromIndex(index))
            ?? throw new InvalidOperationException($"Package row {index} was not realized.");

        static CheckBox? FindCheckBox(DependencyObject? parent)
        {
            if (parent == null || parent is CheckBox) return parent as CheckBox;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                if (FindCheckBox(VisualTreeHelper.GetChild(parent, i)) is { } box) return box;
            return null;
        }
    }

    internal static void CheckPatchConsent(string root)
    {
        // Bind the frozen inspection result only. No extraction, game code or project writes.
        foreach (var (scenario, canCreate, canWrite) in new[]
            { ("patch-preselected", true, true), ("patch-only", false, true), ("stage-only", true, false) })
        {
            string work = Path.Combine(root, "task101-" + scenario);
            string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
            string project = Directory.CreateDirectory(Path.Combine(work, "project")).FullName;
            string settings = Path.Combine(work, "Data", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            var files = new Dictionary<string, string> { ["pkg1"] = Path.Combine(source, "story.xp3"),
                ["pkg2"] = Path.Combine(Directory.CreateDirectory(Path.Combine(source, "extra")).FullName, "story.xp3") };
            foreach (var file in files.Values) File.WriteAllText(file, "synthetic placeholder");
            var binding = new CoTaskBinding("project", "test101", project, canCreate ? Path.Combine(work, "planned") : "",
                source, 0, "synthetic", "", Path.Combine(work, "stage"), files,
                [CoHxPlan.Action, CoHxPlan.Extract, CoHxPlan.Compose, CoHxPlan.Audit, CoHxPlan.Pipeline],
                new(TimeSpan.FromMinutes(30), 64, 16L << 30, 100_000, 2))
            {
                Components = new() { [CoHxPlan.Component] = files["pkg1"] },
                HxPlan = new(new string('A', 32), new string('B', 64), SafeFiles.HashFile(files["pkg1"]), ["pkg1", "pkg2"]),
                CommitBridge = canWrite ? new(work) : null
            };
            using var worker = new CoWorkerHost(Path.Combine(AppContext.BaseDirectory, "tools", "co-worker"), binding.StagingRoot);
            using var policy = new CoTaskPolicy(binding, worker);
            var window = new MainWindow(false, settings);
            try
            {
                window.Show();
                Pump(window.ShowCoExtractionAsync());
                window.AttachCoTaskCard(canWrite ? "项目甲" : "pkg1 · hx-derive", ["story.xp3"], true, binding, policy, worker);
                CheckSimpleView(window);
                Check(window.CoTaskPatch.IsEnabled && window.CoTaskCreate.IsEnabled == canCreate &&
                    window.CoTaskStage.IsChecked == true, "Unavailable or incorrect initial project choices.");
                var native = window.CoTaskComponents.Children.OfType<CheckBox>().Single();
                if (!canWrite)
                {
                    Toggle(native, true);
                    Check(window.CoTaskStage.IsChecked == true && !window.CoTaskRegister.IsEnabled &&
                        !window.CoTaskApprove.IsEnabled, "An untrusted component acquired write or sandbox permissions.");
                    Toggle(window.CoTaskProfileOnce, true);
                    window.CoTaskPatch.IsChecked = true;
                    Check(!window.CoTaskApprove.IsEnabled && !window.CoTaskRegister.IsEnabled &&
                        window.CoTaskApproveHint.Text.Contains("仅暂存测试") && worker.ActualProcessStartCount == 0,
                        "A missing commit bridge did not block project changes.");
                    continue;
                }
                window.CoTaskPackagesExpander.IsExpanded = true;
                window.UpdateLayout();
                var labels = VisibleLabels(window.CoTaskPackages).Where(s => s.Contains("story.xp3")).Distinct().ToArray();
                Check(labels.Length == 2 && labels.Any(s => s.Contains("游戏根目录")) &&
                    labels.Any(s => s.Contains("extra") && s.Contains("同版补充")) &&
                    labels.All(s => !s.Contains(source) && !HasInternalLabels(s)),
                    "Same-named packages could not be distinguished without internal IDs or absolute paths.");
                window.CoTaskPackagesExpander.IsExpanded = false;
                if (canCreate)
                {
                    window.CoTaskPatch.IsChecked = true;
                    Check(native.IsChecked == false && !window.CoTaskApprove.IsEnabled &&
                        window.CoTaskApproveHint.Text.Contains("解密授权"), "Patch could bypass explicit permission.");
                }
                Toggle(native, true);
                Check(window.CoTaskPatch.IsChecked == true && window.CoTaskRegister.IsChecked == true &&
                    window.CoTaskPackageCount.Text.Contains("1/2 个可处理的封包") && !window.CoTaskApprove.IsEnabled &&
                    window.CoTaskProfileNotice.IsVisible && window.CoTaskProfileOnce.IsChecked == false,
                    "Patch opt-in changed the output or silently included a supplemental package.");
                Toggle(window.CoTaskProfileOnce, true);
                Check(window.CoTaskApprove.IsEnabled, "Explicit sandbox permission did not complete patch selection.");
                Toggle(window.CoTaskRegister, false);
                window.CoTaskStage.IsChecked = true;
                window.CoTaskPatch.IsChecked = true;
                Check(window.CoTaskRegister.IsEnabled && window.CoTaskRegister.IsChecked == false &&
                    !window.CoTaskWriteResetNotice.IsVisible && policy.Snapshot().State == CoTaskState.PendingDecision &&
                    worker.ActualProcessStartCount == 0, "Changing policy overrode the user's registration preference.");
            }
            finally { window.Close(); }
        }
    }

    private static void CheckProfileChoices(MainWindow window, string settings, UserSettingsStore store)
    {
        Pump(window.PrepareCoTaskAsync());
        Check(window.CoTaskCard.IsVisible && !window.CoProfileGranted &&
            window.CoTaskEcho.IsChecked == false && window.CoTaskProfileOnce.IsChecked == false,
            "New task inherited profile consent.");
        bool hasWorker = File.Exists(Path.Combine(AppContext.BaseDirectory, "tools", "co-worker", CoWorkerImage.Name));
        OpenDiagnostics(window);
        Check(window.CoTaskEcho.IsEnabled == hasWorker, "Worker availability mismatch: " + window.CoTaskEcho.ToolTip);
        if (hasWorker)
        {
            Toggle(window.CoTaskEcho, true);
            Check(window.CoTaskProfileNotice.IsVisible && window.CoTaskProfileOnce.IsVisible &&
                !window.CoTaskApprove.IsEnabled && !window.CoProfileGranted, "Echo did not require explicit consent.");
            Toggle(window.CoTaskProfileOnce, true);
            Check(window.CoTaskApprove.IsEnabled && !window.CoProfileGranted, "Consent applied before task approval.");
            Toggle(window.CoTaskEcho, false);
            Toggle(window.CoTaskEcho, true);
            Check(!window.CoTaskApprove.IsEnabled && window.CoTaskProfileOnce.IsChecked == false,
                "Turning off echo retained an earlier grant.");
            Toggle(window.CoTaskProfileOnce, true);
            Click(window.CoTaskApprove);
            Check(window.CoProfileGranted && window.CoTaskRevokeProfile.IsVisible &&
                !store.Read().AllowCoWorkerAppContainerProfile, "One-time consent missing or persisted.");
            Click(window.CoTaskRevokeProfile);
            Check(!window.CoProfileGranted && !window.CoTaskRevokeProfile.IsVisible &&
                window.CoTaskController?.Snapshot().State == CoTaskState.Active, "Revocation broke the rest of the task.");
            Click(window.CoTaskStop);
            Pump(window.PrepareCoTaskAsync());
            OpenDiagnostics(window);
            Toggle(window.CoTaskEcho, true);
            Check(!window.CoTaskApprove.IsEnabled && !window.CoProfileGranted, "One-time grant crossed tasks.");
            Toggle(window.CoTaskProfileOnce, true);
        }
        Click(window.CoTaskDismiss);
        Check(!window.CoProfileGranted, "Dismissal acquired a profile grant.");

        Click(window.NavSettings);
        Click(window.NavCoPermissions);
        Check(window.CoPermissionsView.IsVisible && window.AllowCoWorkerProfiles.IsChecked == false,
            "Missing or pre-checked sensitive setting.");
        Toggle(window.AllowCoWorkerProfiles, true);
        Check(store.Read().AllowCoWorkerAppContainerProfile && !window.CoProfileGranted,
            "Saving consent failed or retroactively granted a task.");
        string relocated = Path.Combine(Path.GetDirectoryName(settings)!, "relocated-settings.json");
        File.Copy(settings, relocated, true);
        Check(!new UserSettingsStore(relocated).Read().AllowCoWorkerAppContainerProfile,
            "A copied installation inherited profile consent.");
        Pump(window.ShowCoExtractionAsync(preferProject: true));
        Pump(window.PrepareCoTaskAsync());
        Check(!window.CoProfileGranted && window.CoTaskEcho.IsChecked == false, "Saved consent automatically selected echo.");
        OpenDiagnostics(window);
        if (hasWorker)
        {
            Toggle(window.CoTaskEcho, true);
            Check(window.CoTaskApprove.IsEnabled && window.CoTaskProfileSaved.IsVisible && !window.CoTaskProfileOnce.IsVisible,
                "Task did not show the saved consent.");
        }
        else Toggle(window.CoTaskInspect, true);
        Click(window.CoTaskApprove);
        Check(window.CoProfileGranted == hasWorker, "Host grant differed from approved capabilities.");
        Click(window.NavSettings);
        Click(window.NavCoPermissions);
        Toggle(window.AllowCoWorkerProfiles, false);
        Check(!store.Read().AllowCoWorkerAppContainerProfile && !window.CoProfileGranted &&
            window.CoTaskController?.Snapshot().State == CoTaskState.Active, "Settings revocation failed.");
        Toggle(window.AllowCoWorkerProfiles, true);
        Check(!window.CoProfileGranted, "Changing settings enlarged an active grant.");
        Toggle(window.AllowCoWorkerProfiles, false);
        Pump(window.ShowCoExtractionAsync(preferProject: true));
        Click(window.CoTaskStop);
    }

    private static void Toggle(CheckBox control, bool value)
    {
        control.SetCurrentValue(CheckBox.IsCheckedProperty, value);
        Click(control);
    }

    private static void Click(System.Windows.Controls.Primitives.ButtonBase control)
    {
        Check(control.IsEnabled, "Disabled control " + control.Name);
        control.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Pump(Task task)
    {
        if (!task.IsCompleted)
        {
            var frame = new DispatcherFrame();
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = task.WaitAsync(TimeSpan.FromSeconds(45)).ContinueWith(_ =>
                dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            if (!task.IsCompleted) throw new TimeoutException("WPF task did not complete.");
        }
        task.GetAwaiter().GetResult();
    }
}
