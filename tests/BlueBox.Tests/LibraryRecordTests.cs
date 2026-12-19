using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class LibraryRecordTests
{
    private sealed class CallbackProgress(Action<WorkProgress> report) : IProgress<WorkProgress>
    {
        public void Report(WorkProgress value) => report(value);
    }

    public static void Run(string root, string input, Action<string, Action> test, Action<Task> pump, Action<MainWindow> untilIdle)
    {
        test("资源库删除按规范路径移除现存和失效记录，磁盘原件保持一致", () => {
            var folder = Path.Combine(root, "资源库路径删除");
            var project = CreateProject(folder, "已提取项目");
            var missing = Record(Path.Combine(folder, "已迁移"), "失效记录");
            var other = Record(Path.Combine(folder, "已提取项目2"), "相邻路径记录");
            var settings = SeedSettings(folder, project, Record(project.Root.ToUpperInvariant() + @"\\", "旧别名"), missing, other);
            var before = Snapshot(project.Root);
            WithWindow(settings, window => {
                Check(window.RemoveRecentRecord(project.Root.ToLowerInvariant().Replace('\\', '/') + "//"), "大小写或末尾分隔符不同导致删除失败");
                Check(!window.RemoveRecentRecord(project.Root), "同项目别名仍留在资源库");
                Check(!Directory.Exists(missing.Root) && window.RemoveRecentRecord(missing.Root + "\\"), "无法删除失效目录的记录");
                Check(Cards(window).Items.Cast<RecentProject>().Single().Root == other.Root, "相邻项目被误删除");
                var saved = DataJson.Load<UserSettings>(settings);
                Check(!saved.AutoCompose && saved.OutputBase == folder && saved.Recent.Single().Root == other.Root,
                    "保存未保留无关记录或提取偏好");
            });
            WithWindow(settings, window =>
                Check(Cards(window).Items.Cast<RecentProject>().Single().Root == other.Root, "重开窗口后恢复了已删除记录"));
            Check(Snapshot(project.Root).SequenceEqual(before), "项目原件、目录或清单被改动");
        });

        test("资源库删除在搜索过滤中更新总数和两种空态", () => {
            var folder = Path.Combine(root, "资源库搜索删除");
            var selected = Record(Path.Combine(folder, "selected"), "唯一的搜索匹配");
            var other = Record(Path.Combine(folder, "other"), "仍在记录中");
            WithWindow(SeedSettings(folder, selected, other), window => {
                var search = Find<TextBox>(window, "LibrarySearchBox");
                var count = Find<TextBlock>(window, "LibraryCountLabel");
                var empty = Find<TextBlock>(window, "RecentEmpty");
                search.Text = "搜索匹配";
                Check(Cards(window).Items.Count == 1 && empty.Visibility == Visibility.Collapsed, "搜索没有定位唯一记录");
                Check(window.RemoveRecentRecord(selected.Root), "未能删除搜索命中的记录");
                Check(Cards(window).Items.Count == 0 && count.Text.StartsWith("1 条项目记录", StringComparison.Ordinal) &&
                    empty.Visibility == Visibility.Visible && empty.Text.Contains("没有匹配"), "筛选结果、总数或无匹配提示没有刷新");
                search.Clear();
                Check(Cards(window).Items.Count == 1 && empty.Visibility == Visibility.Collapsed, "清空搜索后其余记录没有出现");
                search.Text = other.Title;
                Check(window.RemoveRecentRecord(other.Root) && Cards(window).Items.Count == 0 &&
                    count.Text.StartsWith("0 条项目记录", StringComparison.Ordinal) &&
                    empty.Visibility == Visibility.Visible && empty.Text.Contains("还没有记录"), "删完后没有进入资源库空态");
            });
        });

        test("资源库设置写入失败时保留卡片、已打开项目和原设置", () => {
            var folder = Path.Combine(root, "资源库保存失败");
            var project = CreateProject(folder, "保留的项目");
            var settings = SeedSettings(folder, project);
            WithWindow(settings, window => {
                pump(window.OpenProjectAsync(project.Root));
                Click(Find<Button>(window, "NavLibrary"));
                var before = File.ReadAllBytes(settings);
                using var lockedSettings = File.Open(settings, FileMode.Open, FileAccess.Read, FileShare.Read);
                Check(!window.RemoveRecentRecord(project.Root), "设置未写入却报告删除成功");
                Check(Cards(window).Items.Count == 1 && window.CurrentSession == null &&
                    Find<TextBlock>(window, "StatusText").Text.Contains("无法保存") &&
                    File.ReadAllBytes(settings).SequenceEqual(before), "保存失败时界面、当前项目或原设置未保留");
                pump(window.OpenProjectAsync(project.Root));
                Check(window.CurrentSession?.Root == project.Root && File.ReadAllBytes(settings).SequenceEqual(before),
                    "保存失败后不能重新打开原项目，或原设置发生变化");
            });
        });

        test("资源库忙碌时禁删，删除本次提取记录清除活动项目与旧结果入口", () => {
            var folder = Path.Combine(root, "资源库任务结果删除");
            var other = Record(Path.Combine(folder, "其他目录"), "其他记录");
            var settings = SeedSettings(folder, other);
            WithWindow(settings, window => {
                window.Show();
                window.UpdateLayout();
                var delete = CardButton(window, "DeleteRecentRecordButton");
                var scan = window.ScanFolderAsync(input);
                try
                {
                    Check(!window.CanStartAction && !delete.IsEnabled && !window.RemoveRecentRecord(other.Root),
                        "后台扫描期间仍允许删除记录");
                }
                finally { pump(scan); }
                var extract = Find<Button>(window, "ExtractButton");
                Check(extract.IsEnabled, "构造样本缺少可提取入口");
                Click(extract);
                untilIdle(window);
                var project = window.CurrentSession?.Root ?? throw new InvalidOperationException("构造样本未完成提取");
                var panel = Find<FrameworkElement>(window, "TaskResultPanel");
                var before = Snapshot(project);
                Click(Find<Button>(window, "NavLibrary"));
                Check(window.RemoveRecentRecord(other.Root) && panel.Visibility == Visibility.Visible &&
                    window.CurrentSession == null, "删除其他记录清除了当前提取结果入口或资源库仍持有项目");
                Check(window.RemoveRecentRecord(project.ToUpperInvariant() + "/"), "删除当前提取记录失败");
                Check(window.CurrentSession == null && panel.Visibility == Visibility.Collapsed &&
                    !Find<Button>(window, "ComposerNavButton").IsEnabled && Find<ItemsControl>(window, "AssetList").Items.Count == 0,
                    "当前项目、资源或提取结果状态仍可使用");
                Click(Find<Button>(window, "NavExtraction"));
                Click(Find<Button>(window, "ViewTaskResultButton"));
                Check(window.CurrentPage == WorkspacePage.Extraction && window.CurrentSession == null &&
                    DataJson.Load<UserSettings>(settings).Recent.Count == 0, "旧提取结果入口重新打开或写回了被删除的记录");
                Check(Snapshot(project).SequenceEqual(before), "删除本次提取记录动了项目文件");
            });
        });

        test("删除暂停项目记录后提取页保留候选并清除继续提示", () => {
            var folder = Path.Combine(root, "资源库暂停项目删除");
            var project = Path.Combine(folder, "已暂停的提取结果");
            var settings = SeedSettings(folder);
            var candidate = new GameScanner().Scan(input).Candidates.Single();
            using var cancellation = new CancellationTokenSource();
            var progress = new CallbackProgress(p => {
                if (p.Stage == "提取与整理" && p.Current >= 1) cancellation.Cancel();
            });
            try { new ExtractionService().Extract(candidate, project, progress, cancellation.Token); }
            catch (OperationCanceledException) { }
            Check(ProjectRepository.Open(project).Document.Status.StartsWith("已暂停"), "没有生成可继续的旧项目");

            WithWindow(settings, window => {
                pump(window.OpenProjectAsync(project));
                pump(window.ScanFolderAsync(input));
                var extract = Find<Button>(window, "ExtractButton");
                Check(window.PlannedOutputFolder == project && extract.Content?.ToString()?.Contains("继续提取") == true,
                    "暂停项目未进入继续提取状态");
                Click(extract);
                Click(Find<Button>(window, "CancelButton"));
                untilIdle(window);
                var panel = Find<FrameworkElement>(window, "ProgressPanel");
                Check(panel.Visibility == Visibility.Visible && Find<TextBlock>(window, "ProgressStage").Text == "任务已暂停",
                    "窗口没有重新暂停旧任务");
                var before = Snapshot(project);
                Click(Find<Button>(window, "NavLibrary"));
                Check(window.RemoveRecentRecord(project), "未能删除暂停项目记录");
                Click(Find<Button>(window, "NavExtraction"));
                Check(panel.Visibility == Visibility.Collapsed && Find<TextBlock>(window, "ProgressDetail").Text.Length == 0 &&
                    extract.Content?.ToString()?.Contains("开始提取") == true && extract.IsEnabled &&
                    window.PlannedOutputFolder.Length > 0 && window.PlannedOutputFolder != project,
                    "删除暂停记录后仍显示继续提取提示，或丢失原扫描候选");
                Check(Snapshot(project).SequenceEqual(before), "暂停项目已经导出的文件被改动");
            });
        });

        test("资源库实际窗口打开与删除操作分离，确认可取消", () => {
            var folder = Path.Combine(root, "资源库窗口删除");
            var project = CreateProject(folder, "窗口记录");
            var settings = SeedSettings(folder, project);
            var originalFiles = Snapshot(project.Root);
            WithWindow(settings, window => {
                window.Show();
                window.UpdateLayout();
                var open = CardButton(window, "OpenRecentRecordButton");
                var delete = CardButton(window, "DeleteRecentRecordButton");
                var buttons = Descendants(Cards(window)).OfType<Button>().ToArray();
                var relocate = CardButton(window, "RelocateRecentRecordButton");
                Check(buttons.Length == 3 && relocate.Focusable && AutomationProperties.GetName(relocate) == "重新定位 " + project.Title &&
                    !Descendants(open).Contains(relocate) && !Descendants(delete).Contains(relocate) &&
                    !Descendants(open).Contains(delete) && !Descendants(delete).Contains(open),
                    "资源卡没有独立的打开和删除记录按钮");
                Check(AutomationProperties.GetName(delete) == "删除记录 " + project.Title && delete.Focusable &&
                    AutomationProperties.GetName(open).Contains(project.Title), "操作缺少可访问名称或键盘焦点");
                var owner = new WindowInteropHelper(window).Handle;
                var before = File.ReadAllBytes(settings);
                Answer(DeclineButton);
                Check(window.CurrentPage == WorkspacePage.Library && window.CurrentSession == null &&
                    Cards(window).Items.Count == 1 && File.ReadAllBytes(settings).SequenceEqual(before),
                    "取消删除打开了项目或改变了设置");

                Invoke(open);
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                untilIdle(window);
                Check(window.CurrentPage == WorkspacePage.Results && window.CurrentSession?.Root == project.Root,
                    "打开按钮未进入对应项目");
                Click(Find<Button>(window, "NavLibrary"));
                window.UpdateLayout();
                delete = CardButton(window, "DeleteRecentRecordButton");
                Answer(AcceptButton);
                Check(window.CurrentPage == WorkspacePage.Library && window.CurrentSession == null &&
                    Cards(window).Items.Count == 0 && DataJson.Load<UserSettings>(settings).Recent.Count == 0,
                    "确认删除没有移除记录或误进了项目页面");
                Click(open);
                Check(window.CurrentSession == null && DataJson.Load<UserSettings>(settings).Recent.Count == 0,
                    "已移除的卡片重新打开并写回了项目");

                void Answer(int button)
                {
                    var response = Task.Run(() => AnswerNativeDialog(owner, button));
                    Invoke(delete);
                    pump(response);
                    window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                    var (defaultButton, message) = response.Result;
                    Check(defaultButton == DeclineButton && message.Contains(project.Title) &&
                        message.Contains("不会删除磁盘上的项目文件夹或任何已提取文件"), "确认框缺少磁盘保护说明或安全的默认按钮");
                }
            });
            WithWindow(settings, window => Check(Cards(window).Items.Count == 0, "重开后重新出现已确认删除的记录"));
            Check(Snapshot(project.Root).SequenceEqual(originalFiles), "通过窗口删除记录改动了项目文件");
        });
    }

    private static RecentProject Record(string folder, string title) => new() {
        Root = folder, Title = title, Coverage = "已有分类记录"
    };

    private static RecentProject CreateProject(string parent, string title)
    {
        var folder = Path.Combine(parent, title);
        DataJson.Save(Path.Combine(folder, "bluebox.project.json"), new ProjectDocument {
            Title = title, Engine = "窗口测试样例", Status = "提取完成"
        });
        var assets = Path.Combine(folder, "已提取资源");
        Directory.CreateDirectory(assets);
        File.WriteAllText(Path.Combine(assets, "原件.txt"), "需要保留的资源");
        Directory.CreateDirectory(Path.Combine(folder, "空目录"));
        return Record(folder, title);
    }

    private static string SeedSettings(string folder, params RecentProject[] records)
    {
        var settings = Path.Combine(folder, "Data", "settings.json");
        DataJson.Save(settings, new UserSettings { OutputBase = folder, AutoCompose = false, Recent = [.. records] });
        return settings;
    }

    private static string[] Snapshot(string folder) => Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(folder, path) + (Directory.Exists(path) ? "/" : " " + SafeFiles.HashFile(path)))
        .Order(StringComparer.Ordinal).ToArray();

    private static void WithWindow(string settings, Action<MainWindow> test)
    {
        var window = new MainWindow(false, settings);
        try { test(window); }
        finally { window.Close(); }
    }

    private static T Find<T>(MainWindow window, string name) where T : FrameworkElement => (T)window.FindName(name);
    private static ItemsControl Cards(MainWindow window) => Find<ItemsControl>(window, "RecentItems");
    private static Button CardButton(MainWindow window, string name) =>
        Descendants(Cards(window)).OfType<Button>().Single(button => button.Name == name);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Invoke(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)!).Invoke();

    private static IEnumerable<DependencyObject> Descendants(DependencyObject current)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(current); i++)
        {
            var child = VisualTreeHelper.GetChild(current, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private const int AcceptButton = 6;
    private const int DeclineButton = 7;
    private const uint GetDefaultButton = 0x0400;
    private const uint CommandMessage = 0x0111;
    private const uint FirstChild = 5;
    private const uint NextSibling = 2;

    private static (int DefaultButton, string Text) AnswerNativeDialog(nint owner, int answer)
    {
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < TimeSpan.FromSeconds(8))
        {
            var dialog = GetLastActivePopup(owner);
            if (dialog != 0 && dialog != owner && GetDlgItem(dialog, DeclineButton) != 0)
            {
                var text = new StringBuilder();
                var label = new StringBuilder(2048);
                for (var child = GetWindow(dialog, FirstChild); child != 0; child = GetWindow(child, NextSibling))
                    if (GetWindowText(child, label, label.Capacity) > 0) text.AppendLine(label.ToString());
                var defaultButton = (int)(SendMessage(dialog, GetDefaultButton, 0, 0).ToInt64() & 0xFFFF);
                Check(PostMessage(dialog, CommandMessage, (nint)answer, GetDlgItem(dialog, answer)), "无法响应删除确认框");
                return (defaultButton, text.ToString());
            }
            Thread.Sleep(20);
        }
        throw new TimeoutException("没有打开由主窗口拥有的删除确认框");
    }

    [DllImport("user32.dll")]
    private static extern nint GetLastActivePopup(nint owner);
    [DllImport("user32.dll")]
    private static extern nint GetDlgItem(nint dialog, int id);
    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }
}
