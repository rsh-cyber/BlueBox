using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task044AppUpdateTests
{
    private const string FromVersion = "1.0.0";
    private const string NextVersion = "1.0.1";
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    public static void RunSettings(string root, Action<string, Action> test)
    {
        test("TASK-044 旧设置默认离线且更新偏好与资源库字段原子保留", () =>
        {
            var home = FixtureRoot(root);
            string path = UserSettingsStore.GetDefaultPath(home);
            File.WriteAllText(path, """{"autoCompose":false,"outputBase":"saved-output","recent":[],"future":{"n":2}}""");
            var store = new UserSettingsStore(path);
            var initial = store.Read();
            Check(!initial.AutoCheckUpdates && initial.PreferDomesticUpdateMirror && initial.UpdateMirrorPrefix == "", "旧设置默认值错误。");

            store.UpdateAppUpdatePreferences(true, false, "https://mirror.example/forward");
            store.SetAutoCompose(true);
            store.UpdateAppUpdatePreferences(skippedUpdateVersion: NextVersion);
            var current = store.Read();
            Check(current.AutoCompose && current.OutputBase == "saved-output" && current.AutoCheckUpdates &&
                !current.PreferDomesticUpdateMirror && current.UpdateMirrorPrefix == "https://mirror.example/forward/" &&
                current.SkippedUpdateVersion == NextVersion && current.ExtensionData?["future"].GetProperty("n").GetInt32() == 2,
                "偏好更新覆盖了其他更新字段或既有设置。");

            byte[] before = File.ReadAllBytes(path);
            try { store.UpdateAppUpdatePreferences(autoCheckUpdates: false, updateMirrorPrefix: "http://mirror.example/"); }
            catch (Exception error) when (error is ArgumentException or FormatException) { }
            Check(File.ReadAllBytes(path).SequenceEqual(before), "拒绝非法镜像时仍改动了设置文件。");
        });

        test("TASK-044 多窗口同日仅有一次更新提醒，忽略与关停按最新设置生效", () =>
        {
            string path = UserSettingsStore.GetDefaultPath(FixtureRoot(root));
            var initial = new UserSettingsStore(path);
            var today = new DateOnly(2026, 12, 5);
            Check(!initial.TryRecordAppUpdateAnnouncement(NextVersion, today) && !File.Exists(path), "关闭自动检查时写入了提醒记录。");
            initial.UpdateAppUpdatePreferences(autoCheckUpdates: true);
            int announcements = Enumerable.Range(0, 8).AsParallel()
                .Count(_ => new UserSettingsStore(path).TryRecordAppUpdateAnnouncement(NextVersion, today));
            Check(announcements == 1 && !initial.TryRecordAppUpdateAnnouncement(NextVersion, today), "同日重复提醒。");
            Check(initial.TryRecordAppUpdateAnnouncement(NextVersion, today.AddDays(1)), "跨日后未能再次提醒。");
            initial.UpdateAppUpdatePreferences(skippedUpdateVersion: NextVersion);
            Check(!initial.TryRecordAppUpdateAnnouncement(NextVersion, today.AddDays(2)), "忽略版本仍然触发提醒。");

            var saved = initial.Read();
            Check(saved.LastAnnouncedUpdateVersion == NextVersion && saved.LastAnnouncedUpdateDate == "2026-12-06", "持久化日期判断不一致。");
        });
    }

    public static void RunDesktop(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-044 WPF 三处版本显示来自动程序集，非法镜像即时阻止保存", () =>
        {
            using var fixture = new WindowFixture(root);
            var window = fixture.Window;
            fixture.OpenHelp();
            string version = AppUpdateService.CurrentVersion;
            Check(version.Length > 0 && window.Title.Contains(version, StringComparison.Ordinal) &&
                fixture.Element<TextBlock>("SidebarVersionText").Text.StartsWith(version, StringComparison.Ordinal) &&
                fixture.Element<TextBlock>("FooterVersionText").Text == $"BLUEBOX / {version}" &&
                fixture.Element<TextBlock>("UpdateCurrentVersionText").Text.Contains(version, StringComparison.Ordinal), "版本未同步。");

            var check = fixture.Element<CheckBox>("UpdateAutoCheckBox");
            var mirrors = fixture.Element<CheckBox>("UpdateDomesticMirrorBox");
            var prefix = fixture.Element<TextBox>("UpdateMirrorPrefixBox");
            var save = fixture.Element<Button>("UpdateSavePrefsButton");
            Check(check.IsChecked == false && mirrors.IsChecked == true && save.IsEnabled &&
                AutomationProperties.GetName(check).Length > 0 && AutomationProperties.GetName(prefix).Length > 0, "默认值或可访问名称不正确。");
            check.IsChecked = true;
            mirrors.IsChecked = false;
            prefix.Text = "https://example.invalid/proxy?secret=test";
            Check(!save.IsEnabled && fixture.Element<TextBlock>("UpdateMirrorValidationText").Text.Length > 0, "非法前缀未即时拦截。");
            Click(save);
            Check(!fixture.Store.Read().AutoCheckUpdates, "通过非法前缀保存了设置。");
            prefix.Text = "https://example.invalid/proxy";
            Check(save.IsEnabled, "有效前缀无法保存。");
            Click(save);
            var updated = fixture.Store.Read();
            Check(updated.AutoCheckUpdates && !updated.PreferDomesticUpdateMirror &&
                updated.UpdateMirrorPrefix == "https://example.invalid/proxy/" && fixture.Http.ManifestRequests == 0, "保存偏好错误或触发了联网。");
        });

        test("TASK-044 WPF 手动检查展示已签名日志和包大小，忽略仅影响当前版本", () =>
        {
            using var fixture = new WindowFixture(root);
            fixture.OpenHelp();
            Click(fixture.Element<Button>("UpdateCheckButton"));
            pump(Until(() => fixture.Element<Button>("UpdateSkipVersionButton").IsEnabled));
            Check(fixture.Element<TextBox>("UpdateNotesBox").Text == SampleHttp.Notes &&
                fixture.Element<TextBlock>("UpdatePackageText").Text.Contains("更新包", StringComparison.Ordinal) &&
                fixture.Element<TextBlock>("UpdatePackageText").Text.Contains("字节", StringComparison.Ordinal) &&
                fixture.Element<Button>("UpdateInstallButton").IsEnabled, "已签名更新信息或下载动作未显示。");
            Click(fixture.Element<Button>("UpdateSkipVersionButton"));
            Check(fixture.Store.Read().SkippedUpdateVersion == NextVersion, "忽略版本未持久化。");
            Click(fixture.Element<Button>("UpdateCheckButton"));
            pump(Until(() => fixture.Element<TextBlock>("UpdateStatusText").Text.Contains("已忽略", StringComparison.Ordinal)));
            Check(fixture.Http.ManifestRequests == 2 && !fixture.Element<Button>("UpdateInstallButton").IsEnabled,
                "忽略后未重新检查，或仍能安装该版本。");
        });

        test("TASK-044 WPF 正常启动默认不联网，演示模式即使开启偏好也跳过", () =>
        {
            using var normal = new WindowFixture(root);
            pump(normal.Window.StartAppUpdateStartupAsync());
            Check(normal.Http.ManifestRequests == 0, "旧设置默认触发了联网检查。");

            using var demo = new WindowFixture(root, store => store.UpdateAppUpdatePreferences(autoCheckUpdates: true), renderMode: true);
            pump(demo.Window.StartAppUpdateStartupAsync());
            Check(demo.Http.ManifestRequests == 0, "演示运行触发了更新检查。");
        });

        test("TASK-044 WPF 启动静默检查一次，同版本同日只提示一次", () =>
        {
            string home = FixtureRoot(root);
            var today = DateOnly.FromDateTime(DateTime.Today);
            var yesterday = today.AddDays(-1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            using (var first = new WindowFixture(root, store => store.UpdateAppUpdatePreferences(autoCheckUpdates: true,
                lastAnnouncedUpdateVersion: NextVersion, lastAnnouncedUpdateDate: yesterday), home: home))
            {
                pump(first.Window.StartAppUpdateStartupAsync());
                pump(first.Window.StartAppUpdateStartupAsync());
                Check(first.Http.ManifestRequests == 1 && first.Element<TextBlock>("StatusText").Text.Contains(NextVersion, StringComparison.Ordinal),
                    "启动检查重复或未提示已验签的新版本。");
                Check(first.Store.Read().LastAnnouncedUpdateDate == today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "没有持久化提醒日期。");
            }
            using (var sameDay = new WindowFixture(root, home: home))
            {
                pump(sameDay.Window.StartAppUpdateStartupAsync());
                Check(sameDay.Http.ManifestRequests == 1 && !sameDay.Element<TextBlock>("StatusText").Text.Contains(NextVersion, StringComparison.Ordinal),
                    "同日重复出现底部提醒，或静默检查被错误跳过。");
            }
            using var skipped = new WindowFixture(root, store => store.UpdateAppUpdatePreferences(skippedUpdateVersion: NextVersion), home: home);
            pump(skipped.Window.StartAppUpdateStartupAsync());
            Check(skipped.Http.ManifestRequests == 1 && !skipped.Element<TextBlock>("StatusText").Text.Contains(NextVersion, StringComparison.Ordinal),
                "自动检查提示了已忽略的版本。");
        });

        test("TASK-044 WPF 关窗取消并等待正在下载的更新", () =>
        {
            using var fixture = new WindowFixture(root);
            fixture.OpenHelp();
            fixture.Http.HoldPackage = true;
            Click(fixture.Element<Button>("UpdateCheckButton"));
            pump(Until(() => fixture.Element<Button>("UpdateInstallButton").IsEnabled));
            Click(fixture.Element<Button>("UpdateInstallButton"));
            pump(fixture.Http.PackageStarted.Task.WaitAsync(WaitLimit));
            Check(fixture.Element<Button>("UpdateCancelButton").IsEnabled && fixture.Window.IsVisible, "下载时缺少取消动作。");

            fixture.Window.Close();
            pump(fixture.Http.PackageCancelled.Task.WaitAsync(WaitLimit));
            pump(fixture.Closed.Task.WaitAsync(WaitLimit));
            Check(!File.Exists(Path.Combine(fixture.Home, "Data", "updates", "pending-update.json")), "取消下载后仍创建了安装计划。");
        });

        test("TASK-044 WPF 提取期间拒绝退出安装，有效下载准备完成后可确认重启", () =>
        {
            using var fixture = new WindowFixture(root);
            fixture.OpenHelp();
            Click(fixture.Element<Button>("UpdateCheckButton"));
            var install = fixture.Element<Button>("UpdateInstallButton");
            pump(Until(() => install.IsEnabled));
            var setBusy = typeof(MainWindow).GetMethod("Busy", BindingFlags.Instance | BindingFlags.NonPublic)!;
            setBusy.Invoke(fixture.Window, [true]);
            try
            {
                Click(install);
                Check(fixture.Http.PackageRequests == 0 && fixture.Element<TextBlock>("UpdateStatusText").Text.Contains("等待", StringComparison.Ordinal),
                    "提取期间开始了退出安装路径。");
            }
            finally { setBusy.Invoke(fixture.Window, [false]); }

            int confirms = 0;
            fixture.Window.ConfirmAppUpdateRestart = () => { confirms++; return false; };
            Click(install);
            pump(Until(() => confirms == 1 && install.IsEnabled));
            Check(fixture.Http.PackageRequests == 1 && install.Content as string == "重启并安装更新" &&
                !File.Exists(Path.Combine(fixture.Home, "Data", "updates", "pending-update.json")) && fixture.Window.IsVisible,
                "拒绝重启后未保留已校验更新或仍安排了安装。");
        });

        test("TASK-044 WPF 启动只展示一次本地回滚结果且保持离线", () =>
        {
            using var fixture = new WindowFixture(root);
            const string message = "写入失败。已完整回滚。";
            string path = Path.Combine(fixture.Home, "Data", "updates", "last-update-result.json");
            DataJson.Save(path, new { schemaVersion = 1, updateId = Guid.NewGuid().ToString("N"), success = false,
                rolledBack = true, message, fromVersion = FromVersion, toVersion = NextVersion, appliedFileCount = 1 });
            pump(fixture.Window.StartAppUpdateStartupAsync());
            Check(fixture.Element<TextBlock>("StatusText").Text.Contains(message, StringComparison.Ordinal) &&
                fixture.Element<TextBlock>("UpdateStatusText").Text.Contains(message, StringComparison.Ordinal) &&
                !File.Exists(path) && fixture.Http.ManifestRequests == 0, "回滚提示未显示、未消费，或触发了联网。");
        });
    }

    private sealed class WindowFixture : IDisposable
    {
        public WindowFixture(string root, Action<UserSettingsStore>? configure = null, bool renderMode = false, string? home = null)
        {
            Home = home ?? FixtureRoot(root);
            string settings = UserSettingsStore.GetDefaultPath(Home);
            Store = new(settings);
            configure?.Invoke(Store);
            Window = new(renderMode, settings) { ShowActivated = false, ShowInTaskbar = false };
            Window.CreateAppUpdateService = Http.CreateService;
            Window.Closed += (_, _) => Closed.TrySetResult();
            Window.Show();
        }

        public string Home { get; }
        public MainWindow Window { get; }
        public UserSettingsStore Store { get; }
        public SampleHttp Http { get; } = new();
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public T Element<T>(string name) where T : FrameworkElement => Window.FindName(name) as T ??
            throw new InvalidOperationException("缺少更新控件 " + name);
        public void OpenHelp()
        {
            Click(Element<Button>("NavUpdate"));
            Check(Window.CurrentPage == WorkspacePage.Updates &&
                Element<FrameworkElement>("UpdateView").Visibility == Visibility.Visible &&
                Element<FrameworkElement>("HelpView").Visibility == Visibility.Collapsed,
                "点击软件更新栏位后未切换到独立更新页面。");
        }
        public void Dispose() { if (!Closed.Task.IsCompleted) Window.Close(); }
    }

    private sealed class SampleHttp
    {
        public const string Notes = "模拟签名日志。\n第二行";
        private readonly byte[] _package = CreatePayload();
        private readonly byte[] _manifest;
        private readonly string _publicKey;
        private int _manifestRequests;
        private int _packageRequests;
        public int ManifestRequests => Volatile.Read(ref _manifestRequests);
        public int PackageRequests => Volatile.Read(ref _packageRequests);
        public bool HoldPackage { get; set; }
        public TaskCompletionSource PackageStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PackageCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SampleHttp()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            _publicKey = key.ExportSubjectPublicKeyInfoPem();
            var manifest = new AppUpdateManifest
            {
                SchemaVersion = 1,
                Version = NextVersion,
                PublishedAtUtc = "2026-12-05T08:00:00Z",
                Notes = Notes,
                ReleasePageUrl = AppUpdateService.DefaultReleasePageUrl,
                MinSupportedVersion = FromVersion,
                PatchPackage = new AppUpdatePackage("update.zip", "https://packages.invalid/update.zip", _package.Length,
                    Convert.ToHexString(SHA256.HashData(_package))),
                SignatureAlgorithm = "ECDSA-P256-SHA256"
            }.Sign(key.ExportPkcs8PrivateKeyPem());
            _manifest = JsonSerializer.SerializeToUtf8Bytes(manifest, DataJson.Options);
        }

        public AppUpdateService CreateService() => new(new Handler(this), _publicKey, FromVersion);

        private static byte[] CreatePayload()
        {
            using var bytes = new MemoryStream();
            using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (string name in new[] { "BlueBox.exe", "BlueBox.dll", "BlueBox.Core.dll" })
                {
                    using var entry = archive.CreateEntry(name).Open();
                    entry.Write("sample file"u8);
                }
            }
            return bytes.ToArray();
        }

        private sealed class Handler(SampleHttp server) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/latest.json", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref server._manifestRequests);
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(server._manifest) };
                }
                Check(request.RequestUri.AbsolutePath.EndsWith("/update.zip", StringComparison.Ordinal), "请求了未知的测试地址。");
                Interlocked.Increment(ref server._packageRequests);
                server.PackageStarted.TrySetResult();
                if (server.HoldPackage)
                {
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
                    catch (OperationCanceledException) { server.PackageCancelled.TrySetResult(); throw; }
                }
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(server._package) };
            }
        }
    }

    private static string FixtureRoot(string root)
    {
        string home = Path.Combine(root, "task044-update-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(home, "Data"));
        return home;
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

    private static async Task Until(Func<bool> ready)
    {
        using var deadline = new CancellationTokenSource(WaitLimit);
        while (!ready()) await Task.Delay(12, deadline.Token);
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
