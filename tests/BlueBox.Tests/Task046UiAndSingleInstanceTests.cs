using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task046UiAndSingleInstanceTests
{
    public static void Run(string root, Action<string, Action> test)
    {
        test("TASK-046 WPF 侧栏使用软件图标且移除底部离线小字", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "task046-ui", "brand")).FullName;
            var window = new MainWindow(true, Path.Combine(home, "Data", "settings.json"))
            {
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            try
            {
                var icon = RequireElement<Image>(window, "SidebarAppIcon");
                Check(icon.Source != null, "侧栏未渲染软件图标。");
                Check(icon.Source!.Width > 0 && icon.Source.Height > 0, "侧栏软件图标尺寸无效。");
                if (icon.Source is BitmapFrame frame && frame.Decoder?.Frames.Count > 0)
                    Check(frame.PixelWidth > 0 && frame.PixelHeight > 0, "侧栏软件图标未能正确解码。");

                bool hasOfflineSubtitle = Descendants(window)
                    .OfType<TextBlock>()
                    .Any(text => string.Equals(text.Text, "本地处理 · 默认不联网", StringComparison.Ordinal));
                Check(!hasOfflineSubtitle, "侧栏底部仍残留“本地处理 · 默认不联网”小字。");
                Check(window.FindName("SidebarVersionText") is TextBlock version && version.Text.Length > 0,
                    "侧栏版本角标丢失。");
            }
            finally { window.Close(); }
        });

        // Determine the expected channel from the test build, independently of the product binaries.
        string expectedVersion = typeof(Task046UiAndSingleInstanceTests).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+', 2)[0];
        string expectedChannel = expectedVersion.Contains("-snapshot", StringComparison.OrdinalIgnoreCase)
            ? "快照版"
            : AppSemanticVersion.Parse(expectedVersion).IsPrerelease ? "预发布" : "正式版";
        test($"TASK-047 {expectedChannel}项目清单默认采用当前程序集版本", () =>
        {
            string? assemblyVersion = typeof(AppUpdateService).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+', 2)[0];
            string version = AppUpdateService.CurrentVersion;
            string projectVersion = new ProjectDocument().AppVersion;
            Check(AppSemanticVersion.TryParse(assemblyVersion, out var release) && assemblyVersion == expectedVersion &&
                release.IsPrerelease == (expectedChannel != "正式版") &&
                release.CompareTo(AppSemanticVersion.Parse("1.0.0")) >= 0 && version == assemblyVersion && projectVersion == version,
                $"程序集、发行版和项目清单应采用相同的{expectedChannel}版本，实际为 {assemblyVersion} / {version} / {projectVersion}。");
        });

        test($"TASK-047 WPF 标题和侧栏正确显示{expectedChannel}版本", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "task047-version")).FullName;
            var window = new MainWindow(true, Path.Combine(home, "Data", "settings.json"))
            {
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            try
            {
                string version = AppUpdateService.CurrentVersion;
                var badge = RequireElement<TextBlock>(window, "SidebarVersionText");
                Check(window.Title == $"蓝匣 · Gal 资源工坊  |  {version}" &&
                    version == expectedVersion && badge.Text == $"{expectedVersion}  /  {expectedChannel}", $"标题或侧栏版别有误：{window.Title} / {badge.Text}");
            }
            finally { window.Close(); }
        });

        test("TASK-046 WPF 设置栏统一收纳翻译设置、使用说明与软件更新并记忆子页", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "task046-ui", "settings")).FullName;
            var window = new MainWindow(true, Path.Combine(home, "Data", "settings.json"))
            {
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            try
            {
                var navSettings = RequireElement<Button>(window, "NavSettings");
                var navLibrary = RequireElement<Button>(window, "NavLibrary");
                var navTranslation = RequireElement<Button>(window, "NavTranslationSettings");
                var navHelp = RequireElement<Button>(window, "NavHelp");
                var navUpdate = RequireElement<Button>(window, "NavUpdate");
                var settingsView = RequireElement<Grid>(window, "SettingsView");
                var translationScreen = RequireElement<Grid>(window, "TranslationSettingsScreen");
                var helpView = RequireElement<ScrollViewer>(window, "HelpView");
                var updateView = RequireElement<ScrollViewer>(window, "UpdateView");

                Check(settingsView.Visibility == Visibility.Collapsed && Equals(navSettings.Tag, ""),
                    "初始资源库页不应显示设置视图。");

                Click(navSettings);
                Check(window.CurrentPage == WorkspacePage.TranslationSettings &&
                    settingsView.Visibility == Visibility.Visible &&
                    translationScreen.Visibility == Visibility.Visible &&
                    helpView.Visibility == Visibility.Collapsed &&
                    updateView.Visibility == Visibility.Collapsed &&
                    Equals(navSettings.Tag, "selected") &&
                    Equals(navTranslation.Tag, "selected"),
                    "点击设置默认未进入翻译设置子页。");

                Click(navHelp);
                Check(window.CurrentPage == WorkspacePage.Help &&
                    settingsView.Visibility == Visibility.Visible &&
                    helpView.Visibility == Visibility.Visible &&
                    translationScreen.Visibility == Visibility.Collapsed &&
                    updateView.Visibility == Visibility.Collapsed &&
                    Equals(navSettings.Tag, "selected") &&
                    Equals(navHelp.Tag, "selected"),
                    "切换至使用说明子页失败。");

                Click(navUpdate);
                Check(window.CurrentPage == WorkspacePage.Updates &&
                    settingsView.Visibility == Visibility.Visible &&
                    updateView.Visibility == Visibility.Visible &&
                    helpView.Visibility == Visibility.Collapsed &&
                    Equals(navSettings.Tag, "selected") &&
                    Equals(navUpdate.Tag, "selected"),
                    "切换至软件更新子页失败。");

                Click(navLibrary);
                Check(window.CurrentPage == WorkspacePage.Library &&
                    settingsView.Visibility == Visibility.Collapsed &&
                    Equals(navSettings.Tag, ""),
                    "离开设置后未隐藏设置视图。");

                Click(navSettings);
                Check(window.CurrentPage == WorkspacePage.Updates &&
                    settingsView.Visibility == Visibility.Visible &&
                    updateView.Visibility == Visibility.Visible &&
                    Equals(navUpdate.Tag, "selected"),
                    "重新点击设置未能恢复上次停留的子页。");
            }
            finally { window.Close(); }
        });

        test("TASK-046 单实例互斥锁阻止重复启动并支持释放与崩溃恢复", () =>
        {
            Check(SingleInstanceGuard.AlreadyRunningMessage.Contains("已有", StringComparison.Ordinal) &&
                SingleInstanceGuard.AlreadyRunningMessage.Contains("关掉后重试", StringComparison.Ordinal),
                "重复启动提示文案不明确。");

            string suffix = Guid.NewGuid().ToString("N");
            string mutexName = $@"Global\BlueBox.Desktop.TestSingleInstance.{suffix}";

            using (var first = new SingleInstanceGuard(mutexName, checkExistingBlueBoxWindows: false))
            {
                Check(first.TryAcquire(TimeSpan.FromMilliseconds(50)), "首个实例未能获取全局互斥锁。");

                bool secondAcquired = Task.Run(() =>
                {
                    using var second = new SingleInstanceGuard(mutexName, checkExistingBlueBoxWindows: false);
                    return second.TryAcquire(TimeSpan.FromMilliseconds(60));
                }).GetAwaiter().GetResult();

                Check(!secondAcquired, "第二个实例错误地绕过了单实例互斥锁。");
            }

            bool afterDisposeAcquired = Task.Run(() =>
            {
                using var next = new SingleInstanceGuard(mutexName, checkExistingBlueBoxWindows: false);
                return next.TryAcquire(TimeSpan.FromMilliseconds(60));
            }).GetAwaiter().GetResult();
            Check(afterDisposeAcquired, "首个实例释放后，新实例未能重新获取互斥锁。");

            string abandonedMutex = $@"Global\BlueBox.Desktop.TestAbandoned.{suffix}";
            var holder = new Thread(() =>
            {
                var leaked = new Mutex(initiallyOwned: true, abandonedMutex);
                GC.KeepAlive(leaked);
            }) { IsBackground = true };
            holder.Start();
            holder.Join();

            using var recovered = new SingleInstanceGuard(abandonedMutex, checkExistingBlueBoxWindows: false);
            Check(recovered.TryAcquire(TimeSpan.FromMilliseconds(200)), "前一个实例异常退出留下遗弃互斥锁后，新实例未能接管。");
        });

        test("TASK-047 WPF 软件更新页支持保存与回显预发布更新开关", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "task047-prerelease-toggle")).FullName;
            string settingsPath = Path.Combine(home, "Data", "settings.json");
            var window = new MainWindow(true, settingsPath) { ShowActivated = false, ShowInTaskbar = false };
            try
            {
                var box = RequireElement<CheckBox>(window, "UpdateAllowPrereleaseBox");
                var save = RequireElement<Button>(window, "UpdateSavePrefsButton");
                Check(box.IsChecked == false, "默认应关闭预发布/快照更新。");
                box.IsChecked = true;
                Click(save);
                Check(new UserSettingsStore(settingsPath).Read().AllowPrereleaseUpdates, "预发布更新开关未持久化到 settings.json。");
            }
            finally { window.Close(); }

            var reopened = new MainWindow(true, settingsPath) { ShowActivated = false, ShowInTaskbar = false };
            try
            {
                var box = RequireElement<CheckBox>(reopened, "UpdateAllowPrereleaseBox");
                Check(box.IsChecked == true, "重启后未正确回显已开启的预发布更新开关。");
            }
            finally { reopened.Close(); }
        });
    }

    private static T RequireElement<T>(FrameworkElement root, string name) where T : class =>
        root.FindName(name) as T ?? throw new InvalidOperationException($"找不到控件 {name}。");

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject node) continue;
            yield return node;
            foreach (DependencyObject nested in Descendants(node))
                yield return nested;
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
