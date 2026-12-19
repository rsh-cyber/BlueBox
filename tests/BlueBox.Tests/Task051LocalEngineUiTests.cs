using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task051LocalEngineUiTests
{
    private const string Witness = "witness.png";
    private const string Description = "本机探索出的引擎和解码方法";
    private static readonly byte[] Picture = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [23, 62, 138, 255] });

    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-051 使用说明的本机引擎入口保留官方库并受繁忙导航保护", () =>
        {
            var fixture = new Fixture(root, "help-entry");
            UseWindow(fixture, window =>
            {
                Click(window, "NavSettings");
                Click(window, "NavHelp");
                var entry = Find<Button>(window, "HelpLocalEnginesButton");
                var official = Find<Button>(window, "EngineLibraryButton");
                Check(window.CurrentPage == WorkspacePage.Help, "设置页面没有切换到使用说明。");
                Wait(pump, () => entry.IsVisible && official.IsVisible);
                Check(entry.IsEnabled &&
                    Find<TextBlock>(window, "HelpLocalEnginesDescription").Text == Description,
                    "使用说明未同时提供官方库及带说明的本机入口。");

                var scan = window.ScanFolderAsync(fixture.Game);
                try
                {
                    Check(!entry.IsEnabled, "扫描期间本机引擎导航仍可操作。");
                    Click(entry);
                    Check(window.CurrentPage == WorkspacePage.Extraction, "繁忙期间从提取页跳到了本机引擎库。");
                }
                finally { pump(scan); }

                Click(window, "NavSettings");
                Click(entry);
                Wait(pump, () => Ready(Panel(window)));
                Check(window.CurrentPage == WorkspacePage.CoExtract && Panel(window).IsVisible &&
                    !Find<FrameworkElement>(window, "CoExtractWorkbench").IsVisible &&
                    Equals(Find<Button>(window, "CoExtractLocalEngineTab").Tag, "selected"),
                    "使用说明未直达 AI 共解的本机引擎子标签。");
            });
        });

        test("TASK-051 共解双标签与刷新按钮同步外部待确认数", () =>
        {
            var fixture = new Fixture(root, "badges", settingsAtRoot: true);
            fixture.Propose("第一条提案");
            UseWindow(fixture, window =>
            {
                var tab = Find<Button>(window, "CoExtractLocalEngineTab");
                pump(window.ShowCoExtractionAsync());
                Badge(window, 1);
                Check(Find<FrameworkElement>(window, "CoExtractWorkbench").IsVisible && !Panel(window).IsVisible,
                    "AI 共解默认未显示原工作台。");

                fixture.Propose("第二条提案");
                ActivateWorkbench(window);
                Wait(pump, () => Equals(tab.Content, "本机引擎 (2)"));
                Check(Find<FrameworkElement>(window, "CoExtractWorkbench").IsVisible, "激活后刷新徽标时切离了工作台。");

                fixture.Propose("第三条提案");
                Click(tab);
                Wait(pump, () => Pending(window).Items.Count == 3 && Ready(Panel(window)));
                Badge(window, 3);
                Check(Panel(window).IsVisible, "常驻本机引擎标签未显示清单。");

                fixture.Propose("第四条提案");
                Click(Panel(window), "RefreshEnginesButton");
                Wait(pump, () => Pending(window).Items.Count == 4 && Ready(Panel(window)));
                Badge(window, 4);
                Click(window, "CoExtractWorkbenchTab");
                Check(Find<FrameworkElement>(window, "CoExtractWorkbench").IsVisible &&
                    !Panel(window).IsVisible && Equals(Find<Button>(window, "CoExtractWorkbenchTab").Tag, "selected"),
                    "返回原工作台后页内标签状态不一致。");
            });
        });

        test("TASK-051 WPF 确认后按四种字段搜索并实际提取，取消或确认删除按选择生效", () =>
        {
            var fixture = new Fixture(root, "confirm-extract-delete");
            var proposal = fixture.Propose("见证封包");
            string inputHash = SafeFiles.HashFile(fixture.Archive);
            string settingsHash = SafeFiles.HashFile(fixture.Settings);
            UseWindow(fixture, window =>
            {
                var initial = window.ScanFolderAsync(fixture.Game);
                pump(initial);
                Check(initial.Result is { LocalEngineMatches.Count: 0 } && fixture.Store.List().Confirmed.Count == 0,
                    "待确认提案参与了桌面扫描。");
                OpenPanel(window, pump, 1);
                var confirm = ItemButton(Pending(window), "ConfirmEngineButton");
                using (ProjectMutationGate.Enter(fixture.Project, CancellationToken.None))
                {
                    Click(confirm);
                    Check(!confirm.IsEnabled && !Find<Button>(Panel(window), "RefreshEnginesButton").IsEnabled,
                        "后台复核期间仍允许对同一提案重复提交。");
                    Click(confirm);
                }
                Wait(pump, () => Confirmed(window).Items.Count == 1 && Ready(Panel(window)));
                Badge(window, 0);
                Check(fixture.Store.List().Confirmed.Single().Id == proposal.Id && Status(window).Contains("已写入本机引擎库", StringComparison.Ordinal),
                    "确认后的记录、状态和待确认徽标不同步。");

                var search = Find<TextBox>(Panel(window), "LocalEngineSearchBox");
                foreach (string query in new[] { "见证", "FIXTURE-051", ".bx51", "0x42 58 35 31" })
                {
                    search.Text = query;
                    Check(Confirmed(window).Items.Count == 1, $"关键词 {query} 未命中已收录记录。");
                }
                search.Text = "未登记条目";
                Check(Confirmed(window).Items.Count == 0, "搜索没有过滤无关记录。");
                search.Clear();

                var recognized = window.ScanFolderAsync(fixture.Game);
                pump(recognized);
                Check(recognized.Result?.ResolutionTier == LocalEngineResolution.Mechanical &&
                    Find<TextBlock>(window, "LocalEngineMatchText").Text.Contains("[本机引擎库]", StringComparison.Ordinal) &&
                    Find<TextBlock>(window, "RecognitionEvidence").Text.Contains("见证封包", StringComparison.Ordinal),
                    "桌面扫描未使用隔离根的已确认规则或未展示来源。");
                string output = window.PlannedOutputFolder;
                var extract = Find<Button>(window, "ExtractButton");
                Check(extract.IsEnabled && (extract.Content as string)?.Contains("开始提取并整理", StringComparison.Ordinal) == true,
                    "通过机械试读的本机候选没有正常的提取入口。");
                Click(extract);
                Wait(pump, () => window.CanStartAction);
                var result = ProjectRepository.Open(output);
                var image = result.Assets.Single(asset => asset.Name == Witness);
                Check(result.Document.ResolutionTier == LocalEngineResolution.Mechanical &&
                    File.ReadAllBytes(image.RawPath).SequenceEqual(Picture) && Directory.Exists(Path.Combine(output, ProjectOrganizer.Folder)),
                    "桌面实际提取未输出本机规则恢复的字节或整理目录。");

                OpenPanel(window, pump, 0);
                int prompts = 0;
                SetDeleteConfirmation(window, record => { prompts++; return false; });
                Click(ItemButton(Confirmed(window), "DeleteEngineButton"));
                Check(prompts == 1 && fixture.Store.List().Confirmed.Count == 1, "取消二次确认仍删除了本机规则。");
                SetDeleteConfirmation(window, record => { prompts++; return record.Id == proposal.Id; });
                Click(ItemButton(Confirmed(window), "DeleteEngineButton"));
                Wait(pump, () => Confirmed(window).Items.Count == 0 && Ready(Panel(window)));
                Badge(window, 0);
                var rescanned = window.ScanFolderAsync(fixture.Game);
                pump(rescanned);
                Check(prompts == 2 && rescanned.Result is { LocalEngineMatches.Count: 0 } && fixture.Store.List().Confirmed.Count == 0 &&
                    File.Exists(image.RawPath) && SafeFiles.HashFile(fixture.Archive) == inputHash && SafeFiles.HashFile(fixture.Settings) == settingsHash,
                    "删除规则后扫描仍命中，或删除影响了游戏、项目或设置文件。");
            });
        });

        test("TASK-051 忽略只移除所选待确认提案并立刻更新徽标", () =>
        {
            var fixture = new Fixture(root, "ignore");
            var active = fixture.Store.ConfirmProposal(fixture.Propose("已收录方案").Id);
            fixture.Propose("忽略此提案");
            UseWindow(fixture, window =>
            {
                OpenPanel(window, pump, 1);
                Click(ItemButton(Pending(window), "RejectEngineButton"));
                Wait(pump, () => Pending(window).Items.Count == 0 && Ready(Panel(window)));
                Badge(window, 0);
                var inventory = fixture.Store.List();
                Check(inventory.Pending.Count == 0 && inventory.Confirmed.Single().Id == active.Id &&
                    Confirmed(window).Items.Count == 1 && Status(window).Contains("已忽略", StringComparison.Ordinal),
                    "忽略提案影响了已确认记录，或未刷新 UI。");
            });
        });

        test("TASK-051 补丁回滚自动撤回隔离库绑定条目并刷新隐藏清单", () =>
        {
            var fixture = new Fixture(root, "rollback", withPatch: true);
            var active = fixture.Propose("随快照撤回的已确认记录");
            fixture.Store.ConfirmProposal(active.Id);
            fixture.Propose("随快照撤回的待确认记录");
            UseWindow(fixture, window =>
            {
                pump(window.OpenProjectAsync(fixture.Project));
                OpenPanel(window, pump, 1);
                Check(Confirmed(window).Items.Count == 1, "回滚前没有显示已确认快照记录。");
                Click(window, "CoExtractWorkbenchTab");
                window.CoWorkbenchAdvanced.IsExpanded = true;
                window.UpdateLayout();
                var history = Find<ListBox>(window, "CoExtractHistory");
                Check(history.IsVisible && window.CoExtractRollback.IsVisible, "展开维护工具后未显示补丁历史与回滚入口。");
                history.SelectedIndex = 0;
                Check(Find<Button>(window, "CoExtractRollback").IsEnabled && !Panel(window).IsVisible,
                    "已应用补丁未提供正常的回滚入口。");
                var rollback = window.RollbackCoExtractionAsync(fixture.Snapshot!);
                pump(rollback);
                var actual = fixture.Store.List();
                Badge(window, 0);
                Check(rollback.Result && actual.Pending.Count == 0 && actual.Confirmed.Count == 0 &&
                    Pending(window).Items.Count == 0 && Confirmed(window).Items.Count == 0,
                    "主窗未从同一便携根撤回规则，或回滚后徽标和隐藏清单仍旧。");
                Check(ProjectRepository.Open(fixture.Project).Assets.All(asset => asset.Name != Witness),
                    "回滚未移除真实补丁产物。");
            });
        });

        test("TASK-051 源封包变化时确认显示实证错误并保留待确认状态", () =>
        {
            var fixture = new Fixture(root, "tampered");
            var proposal = fixture.Propose("变更前提案");
            UseWindow(fixture, window =>
            {
                OpenPanel(window, pump, 1);
                byte[] changed = File.ReadAllBytes(fixture.Archive);
                changed[^1] ^= 1;
                File.WriteAllBytes(fixture.Archive, changed);
                Click(ItemButton(Pending(window), "ConfirmEngineButton"));
                Wait(pump, () => Ready(Panel(window)) && Status(window).Contains("失败", StringComparison.Ordinal));
                var current = fixture.Store.List();
                Badge(window, 1);
                Check(Status(window).Contains("源封包", StringComparison.Ordinal) && current.Pending.Single().Id == proposal.Id &&
                    current.Confirmed.Count == 0 && Confirmed(window).Items.Count == 0,
                    "变更后源封包通过确认，或失败原因未显示。");
            });
        });

        test("TASK-051 本机 AI 解码方案从提取页进入当前来源的共解简报", () =>
        {
            var fixture = new Fixture(root, "recipe");
            var recipe = fixture.Store.ConfirmProposal(fixture.Propose("可复用方案", advisory: true).Id);
            UseWindow(fixture, window =>
            {
                var scan = window.ScanFolderAsync(fixture.Game);
                pump(scan);
                var action = Find<Button>(window, "CoExtractLocalRecipeButton");
                var heading = Find<TextBlock>(window, "DetectionHeading").Text;
                var detail = Find<TextBlock>(window, "CandidateDetail").Text;
                var evidence = Find<TextBlock>(window, "RecognitionEvidence").Text;
                var extract = (string?)Find<Button>(window, "ExtractButton").Content;
                Check(scan.Result?.ResolutionTier == LocalEngineResolution.Recipe && scan.Result.Candidates.All(candidate => !candidate.CanExtract) &&
                    heading.Contains("命中本机引擎库（AI 解码方案）", StringComparison.Ordinal) &&
                    !detail.Contains("保留疑似入口", StringComparison.Ordinal) &&
                    evidence.Contains("[本机引擎库]", StringComparison.Ordinal) && action.IsVisible && action.IsEnabled &&
                    extract?.Contains("尝试提取 PNG / WAV", StringComparison.Ordinal) == true,
                    $"提取页标记异常。识别 {scan.Result?.ResolutionTier}，可机械提取 {scan.Result?.Candidates.Any(candidate => candidate.CanExtract)}。" +
                    $"标题「{heading}」，候选详情「{detail}」，含本机依据 {evidence.Contains("[本机引擎库]", StringComparison.Ordinal)}，" +
                    $"共解按钮可见 {action.IsVisible}、可用 {action.IsEnabled}，提取按钮「{extract}」。");
                Click(action);
                Wait(pump, () => window.CurrentPage == WorkspacePage.CoExtract && window.CurrentProjectBrief.Length > 0);
                Check(Find<FrameworkElement>(window, "CoExtractWorkbench").IsVisible &&
                    window.CurrentProjectBrief.Contains(fixture.Game, StringComparison.Ordinal) &&
                    window.CurrentProjectBrief.Contains(recipe.Id, StringComparison.Ordinal) &&
                    window.CurrentProjectBrief.Contains("bluebox_local_engine_list", StringComparison.Ordinal),
                    "从提取页带入的共解简报没有引用当前来源的已确认方案。");
            });
        });

        test("TASK-051 删除命中方案后立即停用旧扫描，共解重新扫描同步提取页", () =>
        {
            var fixture = new Fixture(root, "removed-match");
            var recipe = fixture.Store.ConfirmProposal(fixture.Propose("撤回此方案", advisory: true).Id);
            UseWindow(fixture, window =>
            {
                pump(window.ScanFolderAsync(fixture.Game));
                OpenPanel(window, pump, 0);
                SetDeleteConfirmation(window, record => record.Id == recipe.Id);
                Click(ItemButton(Confirmed(window), "DeleteEngineButton"));
                Wait(pump, () => Ready(Panel(window)) && Confirmed(window).Items.Count == 0);

                Click(window, "CoExtractWorkbenchTab");
                Check(window.CurrentProjectBrief.Length == 0 && !Find<Button>(window, "CoExtractCopyBrief").IsEnabled,
                    "已删除方案仍可从旧扫描简报复制。");
                Click(window, "NavExtraction");
                Check(!Find<FrameworkElement>(window, "LocalEngineMatchPanel").IsVisible &&
                    (Find<Button>(window, "ExtractButton").Content as string)?.Contains("重新扫描当前目录", StringComparison.Ordinal) == true,
                    "已删除的命中仍显示在提取页，或旧候选仍可直接提取。");

                pump(window.ShowCoExtractionAsync());
                window.CoWorkbenchAdvanced.IsExpanded = true;
                window.UpdateLayout();
                Check(window.CoExtractRefresh.IsVisible && window.CoExtractRefresh.IsEnabled, "维护工具中无法重新扫描。");
                Click(window, "CoExtractRefresh");
                Wait(pump, () => window.CanStartAction && window.CurrentProjectBrief.Length > 0);
                Check(!window.CurrentProjectBrief.Contains(recipe.Id, StringComparison.Ordinal), "共解重新扫描仍引用已撤回的方案。");
                Click(window, "NavExtraction");
                Check((Find<Button>(window, "ExtractButton").Content as string)?.Contains("尝试提取 PNG / WAV", StringComparison.Ordinal) == true &&
                    !Find<TextBlock>(window, "DetectionHeading").Text.Contains("本机引擎库", StringComparison.Ordinal) &&
                    !Find<TextBlock>(window, "RecognitionEvidence").Text.Contains("撤回此方案", StringComparison.Ordinal) &&
                    Find<TextBlock>(window, "ProgressDetail").Text.Contains("找到 0 组候选", StringComparison.Ordinal),
                    "共解重新扫描后，提取页未显示本轮试提取结果。");
            });
        });

        test("TASK-051 确认已写入但待确认文件被占用时按实际记录刷新", () =>
        {
            var fixture = new Fixture(root, "committed-cleanup");
            var proposal = fixture.Propose("占用期间确认");
            string pendingFile = Path.Combine(Path.GetDirectoryName(fixture.Settings)!, "engine-library", "pending.jsonl");
            UseWindow(fixture, window =>
            {
                OpenPanel(window, pump, 1);
                using var held = new FileStream(pendingFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                Click(ItemButton(Pending(window), "ConfirmEngineButton"));
                Wait(pump, () => Ready(Panel(window)));
                var inventory = fixture.Store.List();
                Check(inventory.Pending.Count == 0 && inventory.Confirmed.Single().Id == proposal.Id &&
                    File.ReadAllText(pendingFile).Contains(proposal.Id, StringComparison.Ordinal),
                    "用例未复现已确认文件提交、待确认影子清理受阻的情况。");
                Badge(window, 0);
                Check(Confirmed(window).Items.Count == 1 && Pending(window).Items.Count == 0 && Status(window).Contains("已写入本机引擎库", StringComparison.Ordinal),
                    "已生效记录仍显示确认失败或保留在待确认界面。");
            });
        });

        test("TASK-051 关闭窗口时取消等待证据锁的确认并保持提案待确认", () =>
        {
            var fixture = new Fixture(root, "closing");
            var proposal = fixture.Propose("关闭时仍待核验");
            UseWindow(fixture, window =>
            {
                OpenPanel(window, pump, 1);
                using (ProjectMutationGate.Enter(fixture.Project, CancellationToken.None))
                {
                    Click(ItemButton(Pending(window), "ConfirmEngineButton"));
                    window.Close();
                    Check(window.IsVisible, "主窗在后台确认退出前已关闭。");
                }
                Wait(pump, () => !window.IsVisible);
                var inventory = fixture.Store.List();
                Check(inventory.Pending.Single().Id == proposal.Id && inventory.Confirmed.Count == 0,
                    "窗口关闭后取消的确认仍生效。");
            });
        });
    }

    internal static void RunReviewedConfirmationTest(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-052 WPF 确认仅对列表中审阅的完整草稿生效", () =>
        {
            var fixture = new Fixture(root, "reviewed-confirmation");
            var original = fixture.Propose("原先审阅的提案");
            string pendingFile = Path.Combine(Path.GetDirectoryName(fixture.Settings)!, "engine-library", "pending.jsonl");
            UseWindow(fixture, window =>
            {
                OpenPanel(window, pump, 1);
                const string changed = "加载列表后更改的提案";
                var row = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(pendingFile))!;
                row["name"] = changed;
                File.WriteAllText(pendingFile, row.ToJsonString(DataJson.LineOptions) + Environment.NewLine);
                Click(ItemButton(Pending(window), "ConfirmEngineButton"));
                Wait(pump, () => Ready(Panel(window)));
                var inventory = fixture.Store.List();
                Check(inventory.Confirmed.Count == 0 && inventory.Pending.Single() is { } pending &&
                    pending.Id == original.Id && pending.Name == changed &&
                    Status(window).Contains("失败", StringComparison.Ordinal),
                    "窗口确认了列表加载后已更改的同 ID 提案，或未反馈复核失败。");
            });
        });
    }

    internal sealed class Fixture
    {
        internal string Game { get; }
        internal string Archive { get; }
        internal string Project { get; }
        internal string Settings { get; }
        internal string? Snapshot { get; }
        internal LocalEngineStore Store { get; }

        internal Fixture(string root, string label, bool settingsAtRoot = false, bool withPatch = false)
        {
            string work = Path.Combine(root, "task051-wpf", label);
            string portable = Directory.CreateDirectory(Path.Combine(work, "portable")).FullName;
            string outputs = Directory.CreateDirectory(Path.Combine(work, "extraction-output")).FullName;
            Game = Directory.CreateDirectory(Path.Combine(work, "source-game")).FullName;
            Settings = settingsAtRoot ? Path.Combine(portable, "isolated.json") : UserSettingsStore.GetDefaultPath(portable);
            DataJson.Save(Settings, new { outputBase = outputs, autoCompose = false, autoCheckUpdates = false });
            Archive = Path.Combine(Game, "content.bx51");
            using (var writer = new BinaryWriter(File.Create(Archive)))
            {
                writer.Write("BX51"u8);
                writer.Write(1);
                writer.Write("witness.png"u8);
                writer.BaseStream.Position = 24;
                writer.Write(32);
                writer.Write(Picture.Length);
                writer.Write(Picture);
            }

            string stage = Directory.CreateDirectory(Path.Combine(work, "staged")).FullName;
            Project = Path.Combine(work, "evidence-project");
            Store = new LocalEngineStore(portable);
            var commands = new AgentCommands(portable);
            if (withPatch)
            {
                File.WriteAllBytes(Path.Combine(stage, "base.png"), PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [6, 8, 12, 255] }));
                commands.Ingest(stage, Project, sourceRoot: Game);
                string patch = Directory.CreateDirectory(Path.Combine(work, "patch-stage")).FullName;
                File.WriteAllBytes(Path.Combine(patch, Witness), Picture);
                DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new { schemaVersion = 1, addAssets = new[] { new { path = Witness } } });
                var written = commands.Patch(Project, patch);
                Snapshot = JsonSerializer.SerializeToElement(written.Data, DataJson.LineOptions).GetProperty("snapshotId").GetString();
            }
            else
            {
                File.WriteAllBytes(Path.Combine(stage, Witness), Picture);
                commands.Ingest(stage, Project, sourceRoot: Game);
            }
        }

        internal LocalEngineRecord Propose(string name, bool advisory = false) =>
            Store.Propose(Proposal(name, advisory), Archive, Project);

        internal LocalEngineProposal Proposal(string name, bool advisory = false) => new()
        {
            Name = name, EngineId = "fixture-051", Extensions = [".bx51"], MagicHex = "42583531",
            ExecutionKind = advisory ? "ai-recipe" : "declarative-archive", BoundSnapshotId = Snapshot,
            Summary = "经实际项目验证的单成员封包。", AlgorithmNotes = "比对源封包目录和已导出的 PNG。",
            CompanionHints = ["同目录索引仅供核对。"],
            DeclarativeSpec = advisory ? null : new()
            {
                Count = new() { Offset = 4, Width = 4 }, DirectoryOffset = 8,
                Entries = new() { NameLength = 16, RecordSize = 24, Offset = new() { Offset = 16, Width = 4 },
                    StoredLength = new() { Offset = 20, Width = 4 } }
            }
        };
    }

    internal static void UseWindow(Fixture fixture, Action<MainWindow> run)
    {
        var window = new MainWindow(renderMode: true, settingsPath: fixture.Settings) { ShowActivated = false, ShowInTaskbar = false };
        try { window.Show(); run(window); }
        finally { if (window.IsVisible) window.Close(); }
    }

    internal static void OpenPanel(MainWindow window, Action<Task> pump, int pending)
    {
        pump(window.ShowCoExtractionAsync());
        Click(window, "CoExtractLocalEngineTab");
        Wait(pump, () => Panel(window).IsVisible && Pending(window).Items.Count == pending && Ready(Panel(window)));
    }

    internal static LocalEngineLibraryPanel Panel(MainWindow window) => Find<LocalEngineLibraryPanel>(window, "CoLocalEngineLibrary");
    internal static ListBox Pending(MainWindow window) => Find<ListBox>(Panel(window), "PendingEngineList");
    internal static ListBox Confirmed(MainWindow window) => Find<ListBox>(Panel(window), "ConfirmedEngineList");
    internal static bool Ready(FrameworkElement panel) => Find<Button>(panel, "RefreshEnginesButton").IsEnabled;
    internal static string Status(MainWindow window) => Find<TextBlock>(Panel(window), "EngineLibraryStatus").Text;

    private static void Badge(MainWindow window, int expected)
    {
        string content = expected == 0 ? "本机引擎" : $"本机引擎 ({expected})";
        Check(Equals(Find<Button>(window, "CoExtractLocalEngineTab").Content, content), $"待确认徽标应为 {content}。");
    }

    private static void SetDeleteConfirmation(MainWindow window, Func<LocalEngineRecord, bool> confirm) => Panel(window).ConfirmDeleteRecord = confirm;

    private static void ActivateWorkbench(MainWindow window)
    {
        // Model window activation without taking focus away from the user's desktop.
        var activate = typeof(MainWindow).GetMethod("OnActivated", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("找不到主窗激活入口。");
        activate.Invoke(window, [EventArgs.Empty]);
    }

    internal static Button ItemButton(ListBox list, string name) => ItemControl<Button>(list, name);

    internal static T ItemControl<T>(ListBox list, string name) where T : FrameworkElement
    {
        list.ScrollIntoView(list.Items[0]);
        list.UpdateLayout();
        return list.ItemContainerGenerator.ContainerFromIndex(0) is DependencyObject item
            ? FindVisual<T>(item, name) ?? throw new InvalidOperationException($"条目没有控件 {name}。")
            : throw new InvalidOperationException("未呈现本机引擎列表项。");
    }

    private static T? FindVisual<T>(DependencyObject node, string name) where T : FrameworkElement
    {
        if (node is T candidate && candidate.Name == name) return candidate;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            if (FindVisual<T>(VisualTreeHelper.GetChild(node, i), name) is { } found) return found;
        return null;
    }

    internal static T Find<T>(FrameworkElement root, string name) where T : FrameworkElement =>
        root.FindName(name) as T ?? throw new InvalidOperationException($"窗口中缺少控件 {name}。");

    internal static void Click(FrameworkElement root, string name) => Click(Find<Button>(root, name));
    internal static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    internal static void Wait(Action<Task> pump, Func<bool> ready) => pump(WaitAsync(ready));

    private static async Task WaitAsync(Func<bool> ready)
    {
        var watch = Stopwatch.StartNew();
        while (!ready() && watch.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(15);
        Check(ready(), "WPF 操作在时限内未达到预期状态。");
    }

    internal static void Check(bool condition, string detail)
    {
        if (!condition) throw new InvalidDataException(detail);
    }
}
