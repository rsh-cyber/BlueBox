using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task041MainWindowTests
{
    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-041 WPF 忙碌时禁用导航并拒绝已排队的点击", () =>
        {
            var (window, project) = CreateWindow(root, "navigation");
            try
            {
                var nav = new[] { "NavLibrary", "NavExtraction", "NavVideos", "NavSettings", "NavTranslationSettings", "NavHelp", "NavUpdate" }
                    .Select(name => Find<Button>(window, name))
                    .Concat(new[] { FindButtonByCaption(window, "返回资源库"), FindButtonByCaption(window, "提取资源  →") })
                    .ToArray();
                SetBusy(window, true);
                try
                {
                    Drain(window, pump);
                    Require(nav.All(button => !button.IsEnabled), "项目运行中仍有可用的导航入口。");
                    // A routed click can already be queued before the IsEnabled binding updates.
                    foreach (var button in nav) Click(button);
                    Require(window.CurrentPage == WorkspacePage.Results && ReferenceEquals(project, window.CurrentSession),
                        "已排队的导航点击切走了正在使用的项目。");
                }
                finally { SetBusy(window, false); }

                Drain(window, pump);
                Require(nav.All(button => button.IsEnabled), "任务完成后导航未恢复。");
                Click(nav[2]);
                Require(window.CurrentPage == WorkspacePage.Videos, "任务完成后未能进入视频页。");
                Click(nav[0]);
                Require(window.CurrentPage == WorkspacePage.Library && window.CurrentSession == null,
                    "任务完成后返回资源库未释放项目。");
            }
            finally { window.Close(); }
        });

        test("TASK-041 WPF 辅助翻译运行与取消收尾期间互斥项目写入和附译导出", () =>
        {
            var (window, project) = CreateWindow(root, "auxiliary");
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? auxiliary = null;
            try
            {
                var mutations = new[] { "RecheckButton", "ParseTextButton", "ConvertPgdButton", "OrganizedFolderButton", "OrganizeAgain" }
                    .Select(name => Find<Button>(window, name)).ToArray();
                var export = FindButtonByCaption(window, "导出台词");
                var include = Find<CheckBox>(window, "ExportIncludeAuxBox");
                Require(mutations.All(button => button.IsEnabled), "样本缺少可执行的复查、文案、PGD 或整理入口。");

                include.IsChecked = true;
                Func<object, Task<string>> hold = _ => completion.Task;
                auxiliary = (Task)Invoke(window, "RunAuxiliaryOperationAsync", false, hold)!;
                Drain(window, pump);
                Require(mutations.All(button => !button.IsEnabled) && !export.IsEnabled,
                    "辅助翻译期间仍可修改项目或导出正在写入的辅助译文。");
                Require(window.CanStartAction, "辅助翻译错误地锁住了整个窗口。");

                foreach (var button in mutations) Click(button);
                Require(window.CanStartAction && ReferenceEquals(window.CurrentSession, project), "绕过按钮后触发了项目写入。");

                string exportPath = Path.Combine(project.Root, "export.txt");
                pump(window.ExportProjectTextAsync(project, exportPath, Encoding.UTF8, "已导出。", _ => ["原文"], includeAuxiliary: true));
                Require(!File.Exists(exportPath), "绕过按钮后执行了附辅助译文的导出。");
                include.IsChecked = false;
                Require(export.IsEnabled && mutations.All(button => !button.IsEnabled), "只导出原文的操作也被禁用。");
                pump(window.ExportProjectTextAsync(project, exportPath, Encoding.UTF8, "已导出。", _ => ["原文"]));
                Require(File.ReadAllText(exportPath).Trim() == "原文" && !auxiliary.IsCompleted, "辅助翻译时未能独立导出原文。");
                include.IsChecked = true;
                Require(!export.IsEnabled, "勾选附辅助译文后未立即锁定导出。");

                Invoke(window, "CancelAuxiliaryWork");
                Require(mutations.All(button => !button.IsEnabled) && !export.IsEnabled,
                    "取消请求早于辅助写入收尾解除互斥。");
                completion.TrySetResult("夹具辅助翻译已完成。");
                pump(auxiliary.WaitAsync(TimeSpan.FromSeconds(5)));
                Require(mutations.All(button => button.IsEnabled) && export.IsEnabled, "辅助翻译完成后操作未立即恢复。");
            }
            finally
            {
                completion.TrySetResult("");
                if (auxiliary is not null) pump(auxiliary.WaitAsync(TimeSpan.FromSeconds(5)));
                window.Close();
            }
        });

        test("TASK-041 WPF 下载离开翻译设置后在底部显示进度并保留前台状态", () =>
        {
            var (window, _) = CreateWindow(root, "background-download");
            var page = Find<TranslationSettingsPage>(window, "TranslationSettingsView");
            var transfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var start = new TaskCompletionSource<Action<LocalDownloadProgress>>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                page.DownloadLocalModelAsync = async (_, _, _, progress, token) =>
                {
                    start.SetResult(progress);
                    await transfer.Task.WaitAsync(token);
                };
                Click(Find<Button>(window, "NavTranslationSettings"));
                var model = StartDownload(page);
                pump(start.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                var footer = Find<TextBlock>(window, "BackgroundDownloadStatusText");
                var foreground = Find<TextBlock>(window, "StatusText");
                Require(footer.Visibility == Visibility.Collapsed, "翻译设置与主窗重复显示同一个下载进度。");

                Click(Find<Button>(window, "NavHelp"));
                Require(window.CurrentPage == WorkspacePage.Help && window.CanStartAction &&
                    footer.Visibility == Visibility.Visible && footer.Text.Contains(model.DisplayName, StringComparison.Ordinal),
                    "后台下载阻塞了页面切换，或切换后未显示当前进度。");
                foreground.Text = "前台任务消息";
                start.Task.Result(new(27, 60, 1024 * 1024, "测试镜像", "正在下载"));
                Drain(window, pump);
                Require(footer.Text.Contains("45", StringComparison.Ordinal) && footer.Text.Contains("MB/s", StringComparison.Ordinal) &&
                    foreground.Text == "前台任务消息", "后台状态没有刷新百分比和速度，或覆盖了前台提示。");

                transfer.SetResult();
                pump(WaitLocalIdleAsync(page));
                Require(footer.Visibility == Visibility.Collapsed && footer.Text.Length == 0, "结束后残留后台进度。");
            }
            finally
            {
                transfer.TrySetResult();
                pump(page.CancelAndWaitLocalOperationsAsync().WaitAsync(TimeSpan.FromSeconds(5)));
                window.Close();
            }
        });

        test("TASK-041 WPF 主窗口关闭取消并等待本地操作，再释放引擎和订阅", () =>
        {
            var (window, _) = CreateWindow(root, "close-local");
            var page = Find<TranslationSettingsPage>(window, "TranslationSettingsView");
            var start = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var manager = Field<LocalLlamaServerManager>(window, "_localLlamaManager");
            bool finishedBeforeClose = false;
            bool closedWhileFinished = false;
            window.Closed += (_, _) =>
            {
                closedWhileFinished = finishedBeforeClose;
                closed.TrySetResult();
            };
            try
            {
                page.DownloadLocalModelAsync = async (_, _, _, _, token) =>
                {
                    start.SetResult(token);
                    await finish.Task;
                    finishedBeforeClose = true;
                    token.ThrowIfCancellationRequested();
                };
                Click(Find<Button>(window, "NavTranslationSettings"));
                StartDownload(page);
                pump(start.Task.WaitAsync(TimeSpan.FromSeconds(5)));

                window.Close();
                window.Close();
                Require(start.Task.Result.IsCancellationRequested && !closed.Task.IsCompleted && !Field<bool>(manager, "_disposed"),
                    "取消后尚未结束活动操作就关闭窗口或释放了本地引擎。");
                Require(Find<TextBlock>(window, "StatusText").Text.Contains("正在结束本地离线引擎操作", StringComparison.Ordinal),
                    "主窗未给出等待本地操作结束的提示。");

                finish.SetResult();
                pump(closed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                Require(closedWhileFinished && Field<bool>(manager, "_disposed") && !page.HasActiveLocalOperations &&
                    Field<LocalLlamaServerManager?>(page, "_localManager") == null,
                    "主窗未按活动操作收尾、解除订阅、释放引擎的顺序关闭。");
            }
            finally
            {
                finish.TrySetResult();
                if (!closed.Task.IsCompleted)
                {
                    pump(page.CancelAndWaitLocalOperationsAsync().WaitAsync(TimeSpan.FromSeconds(5)));
                    if (!closed.Task.IsCompleted) window.Close();
                }
            }
        });
    }

    private static (MainWindow Window, ProjectSession Project) CreateWindow(string root, string folder)
    {
        string home = Directory.CreateDirectory(Path.Combine(root, "task041-window", folder)).FullName;
        var window = new MainWindow(true, Path.Combine(home, "Data", "settings.json"))
        {
            ShowActivated = false,
            ShowInTaskbar = false,
        };
        try
        {
            var project = new ProjectSession
            {
                Root = Directory.CreateDirectory(Path.Combine(home, "project")).FullName,
                Document = new()
                {
                    Title = "TASK-041 WPF 样本",
                    Engine = "Kirikiri / XP3",
                    SourceRoot = Directory.CreateDirectory(Path.Combine(home, "source")).FullName,
                },
            };
            project.Assets.Add(new() { Id = "pgd-fixture", Name = "sprite.pgd", Kind = "image" });
            project.Lines.Add(new() { Id = "line1", Kind = "dialogue", Speaker = "灯", Original = "赤い橋。", SourceScript = "scene.ks" });
            window.Show();
            window.DisplaySession(project);
            return (window, project);
        }
        catch
        {
            window.Close();
            throw;
        }
    }

    private static void SetBusy(MainWindow window, bool value) => Invoke(window, "Busy", value);
    private static void Drain(MainWindow window, Action<Task> pump) =>
        pump(window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static T Find<T>(FrameworkElement element, string name) where T : FrameworkElement =>
        element.FindName(name) as T ?? throw new InvalidDataException("找不到控件 " + name);
    private static Button FindButtonByCaption(DependencyObject parent, string caption) =>
        LogicalChildren(parent).OfType<Button>().Single(button => Equals(button.Content, caption));
    private static IEnumerable<DependencyObject> LogicalChildren(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var descendant in LogicalChildren(child)) yield return descendant;
        }
    }

    private static object? Invoke(object instance, string name, params object[] arguments) =>
        (instance.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidDataException("找不到工作台操作 " + name)).Invoke(instance, arguments);
    private static void Require(bool success, string message)
    {
        if (!success) throw new InvalidDataException(message);
    }

    private static LocalModelEntry StartDownload(TranslationSettingsPage page)
    {
        var model = LocalTranslationCatalog.BuiltInModels[0];
        Invoke(page, "LocalModelPrimaryAction", new Button { Tag = model.Id }, new RoutedEventArgs(Button.ClickEvent));
        return model;
    }

    private static async Task WaitLocalIdleAsync(TranslationSettingsPage page)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (page.HasActiveLocalOperations) await Task.Delay(10, timeout.Token);
    }

    private static T Field<T>(object instance, string name) =>
        (T)(instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidDataException("找不到活动状态 " + name)).GetValue(instance)!;
}
