using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class Task056TelemetryUiTests
{
    private static void RunSettings(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-056 WPF 设置四个标签可切换且查看默认授权不会写入", () =>
        {
            var fixture = new SettingsFixture(root, "settings-navigation");
            fixture.WithWindow(window =>
            {
                SettingsClick(window, "NavSettings");
                var tabs = new (string Nav, string View)[]
                {
                    ("NavHelp", "HelpView"),
                    ("NavUpdate", "UpdateView"),
                    ("NavTelemetrySettings", "TelemetrySettingsView"),
                    ("NavTranslationSettings", "TranslationSettingsScreen")
                };
                foreach (var tab in tabs)
                {
                    SettingsClick(window, tab.Nav);
                    foreach (var (nav, view) in tabs)
                        SettingsCheck(SettingsFind<FrameworkElement>(window, view).IsVisible == (view == tab.View) &&
                            Equals(SettingsFind<Button>(window, nav).Tag, "selected") == (nav == tab.Nav),
                            "设置标签或对应内容区域没有正确切换。" + tab.Nav);
                }

                var panel = OpenTelemetryPanel(window, pump);
                foreach (string name in new[] { "TelemetryEnabledCheckBox", "CollectUnknownCheckBox", "CollectFailureCheckBox" })
                {
                    var box = SettingsFind<CheckBox>(panel, name);
                    SettingsCheck(box.IsChecked == false && box.IsEnabled == (name == "TelemetryEnabledCheckBox"),
                        "默认授权未关闭或子开关仍可用。" + name);
                }
                SettingsCheck(SettingsSummary(panel).Contains("待发送 0 条 · 已发送 0 条", StringComparison.Ordinal) &&
                    !File.Exists(fixture.SettingsPath) && !Directory.Exists(fixture.TelemetryPath) && fixture.Requests == 0,
                    "查看反馈设置产生了设置写入、队列写入或 HTTP 请求。");
            });
        });

        test("TASK-056 WPF 授权开关和子选项跨窗口持久化", () =>
        {
            var fixture = new SettingsFixture(root, "settings-consent");
            fixture.WithWindow(window =>
            {
                var panel = OpenTelemetryPanel(window, pump);
                SetTelemetryCheckBox(panel, "TelemetryEnabledCheckBox", value: true, pump);
                SettingsCheck(fixture.Store.Read() is
                    { TelemetryEnabled: true, TelemetryCollectUnknownEngines: false, TelemetryCollectExtractFailures: false } &&
                    SettingsFind<CheckBox>(panel, "CollectUnknownCheckBox").IsChecked == false &&
                    SettingsFind<CheckBox>(panel, "CollectFailureCheckBox").IsChecked == false,
                    "首次启用总开关时隐式开启了尚未选择的类型。");
                SetTelemetryCheckBox(panel, "CollectUnknownCheckBox", value: true, pump);
                SetTelemetryCheckBox(panel, "CollectFailureCheckBox", value: true, pump);
                SetTelemetryCheckBox(panel, "CollectFailureCheckBox", value: false, pump);
                SettingsCheck(fixture.Store.Read() is { TelemetryCollectUnknownEngines: true, TelemetryCollectExtractFailures: false },
                    "子开关未写入设置文件。");
            });
            fixture.WithWindow(window =>
            {
                var panel = OpenTelemetryPanel(window, pump);
                SettingsCheck(SettingsFind<CheckBox>(panel, "TelemetryEnabledCheckBox").IsChecked == true &&
                    SettingsFind<CheckBox>(panel, "CollectUnknownCheckBox").IsChecked == true &&
                    SettingsFind<CheckBox>(panel, "CollectFailureCheckBox").IsChecked == false,
                    "重新打开窗口时未还原授权选项。");
                SetTelemetryCheckBox(panel, "TelemetryEnabledCheckBox", value: false, pump);
                SettingsCheck(!fixture.Store.Read().TelemetryEnabled &&
                    !SettingsFind<CheckBox>(panel, "CollectUnknownCheckBox").IsEnabled &&
                    !SettingsFind<CheckBox>(panel, "CollectFailureCheckBox").IsEnabled,
                    "总开关关闭后未保存或未禁用子开关。");
            });
            fixture.WithWindow(window =>
            {
                var panel = OpenTelemetryPanel(window, pump);
                SettingsCheck(SettingsFind<CheckBox>(panel, "TelemetryEnabledCheckBox").IsChecked == false && fixture.Requests == 0,
                    "重新打开窗口仍显示参与回传，或修改授权时发起了投递。");
                SetTelemetryCheckBox(panel, "TelemetryEnabledCheckBox", value: true, pump);
                SettingsCheck(fixture.Store.Read() is
                    { TelemetryEnabled: true, TelemetryCollectUnknownEngines: true, TelemetryCollectExtractFailures: false },
                    "重新参与时丢失了之前明确保存的类型选择。");
            });
        });

        test("TASK-056 WPF 关闭期间仍保存已选择的撤回授权", () =>
        {
            var fixture = new SettingsFixture(root, "settings-close-during-save");
            fixture.Store.UpdateDesktopTelemetryConsent(enabled: true, includeUnknownEngines: true);
            fixture.WithWindow(window =>
            {
                var panel = OpenTelemetryPanel(window, pump);
                string name = @"Global\BlueBox.Settings." + Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes(Path.GetFullPath(fixture.SettingsPath).ToUpperInvariant())));
                var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var holder = Task.Run(() =>
                {
                    using var gate = new Mutex(false, name);
                    SettingsCheck(gate.WaitOne(TimeSpan.FromSeconds(5)), "未能取得测试设置互斥锁。");
                    try
                    {
                        held.SetResult();
                        release.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                    }
                    finally { gate.ReleaseMutex(); }
                });
                try
                {
                    pump(held.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                    SettingsFind<CheckBox>(panel, "TelemetryEnabledCheckBox").IsChecked = false;
                    window.Close();
                    SettingsCheck(window.IsVisible, "授权尚未落盘时窗口已经关闭。");
                }
                finally { release.TrySetResult(); }
                pump(holder.WaitAsync(TimeSpan.FromSeconds(5)));
                SettingsWait(pump, () => !window.IsVisible, "保存授权后窗口没有关闭。");
            });
            SettingsCheck(!fixture.Store.Read().TelemetryEnabled && fixture.Requests == 0, "立即退出丢失了撤回授权。");
        });

        test("TASK-056 WPF 拒绝非 HTTPS 端点并保存有效地址或清空回默认", () =>
        {
            var fixture = new SettingsFixture(root, "settings-endpoint");
            const string endpoint = "https://relay.example.invalid/v1/events";
            fixture.WithWindow(window =>
            {
                var panel = OpenTelemetryPanel(window, pump);
                SettingsFind<Expander>(panel, "TelemetryEndpointExpander").IsExpanded = true;
                var box = SettingsFind<TextBox>(panel, "TelemetryEndpointBox");
                var error = SettingsFind<TextBlock>(panel, "TelemetryEndpointErrorText");
                box.Text = "http://relay.example.invalid/v1/events";
                SettingsClick(panel, "SaveTelemetryEndpointButton");
                SettingsWait(pump, () => error.IsVisible && error.Text.Contains("HTTPS", StringComparison.Ordinal), "非 HTTPS 地址没有校验提示。");
                SettingsCheck(!File.Exists(fixture.SettingsPath), "不合规地址触发了设置写入。");

                box.Text = endpoint;
                SettingsClick(panel, "SaveTelemetryEndpointButton");
                SettingsWait(pump, () => SettingsReady(panel) && SettingsSummary(panel).Contains("relay.example.invalid", StringComparison.Ordinal),
                    "保存 HTTPS 地址后没有刷新中转摘要。");
                SettingsCheck(fixture.Store.Read().TelemetryEndpointUrl == endpoint && error.Visibility == Visibility.Collapsed,
                    "合法地址未保存，或校验提示仍显示。");
            });
            fixture.WithWindow(window =>
            {
                var panel = OpenTelemetryPanel(window, pump);
                SettingsFind<Expander>(panel, "TelemetryEndpointExpander").IsExpanded = true;
                var box = SettingsFind<TextBox>(panel, "TelemetryEndpointBox");
                SettingsCheck(box.Text == endpoint, "重新打开窗口未显示已经保存的端点。");
                box.Clear();
                SettingsClick(panel, "SaveTelemetryEndpointButton");
                SettingsWait(pump, () => SettingsReady(panel) && SettingsSummary(panel).Contains("官方", StringComparison.Ordinal),
                    "清空地址后未显示官方中转。");
                SettingsCheck(fixture.Store.Read().TelemetryEndpointUrl == "" && fixture.Requests == 0,
                    "清空地址未还原默认，或修改地址发起了 HTTP 请求。");
            });
        });

        test("TASK-056 WPF 发件箱预览、显式发送、离线导出、删除与清空", () =>
        {
            var fixture = new SettingsFixture(root, "settings-outbox");
            var sent = fixture.AddEvent(".dat");
            fixture.WithWindow(window =>
            {
                var panel = OpenTelemetryPanel(window, pump);
                var list = SettingsFind<ListBox>(panel, "TelemetryPendingList");
                SettingsCheck(list.Items.Count == 1 && SettingsSummary(panel).Contains("待发送 1 条 · 已发送 0 条", StringComparison.Ordinal),
                    "面板未载入发件箱。");
                list.SelectedIndex = 0;
                SettingsClick(panel, "PreviewTelemetryButton");
                var preview = SettingsFind<TextBox>(panel, "TelemetryPreviewBox");
                SettingsWait(pump, () => preview.IsVisible && preview.Text.Length != 0 && SettingsReady(panel), "预览未显示发件箱明文。");
                using (var shown = JsonDocument.Parse(preview.Text))
                {
                    SettingsCheck(preview.IsReadOnly && shown.RootElement.GetProperty("eventId").GetString() == sent.EventId &&
                        shown.RootElement.GetProperty("kind").GetString() == "unknown-engine", "预览不对应所选事件或可编辑。");
                }
                SettingsCheck(fixture.Requests == 0, "预览意外发起了 HTTP 请求。");

                SettingsClick(panel, "FlushTelemetryButton");
                SettingsWait(pump, () => SettingsReady(panel) && list.Items.Count == 0 &&
                    SettingsSummary(panel).Contains("已发送 1 条", StringComparison.Ordinal), "发送后列表或已发送计数未刷新。");
                SettingsCheck(fixture.Outbox.GetSummary() is { PendingCount: 0, SentCount: 1, LastIssueNumber: 56 } &&
                    fixture.Requests == 1 && !fixture.Store.Read().TelemetryEnabled && fixture.LastSentEventId == sent.EventId,
                    "关闭长期授权时的手动投递未收到回执、发错事件或改变了授权。");

                var removed = fixture.AddEvent(".arc");
                var retained = fixture.AddEvent(".bin");
                SettingsClick(panel, "RefreshTelemetryButton");
                SettingsWait(pump, () => SettingsReady(panel) && list.Items.Count == 2, "刷新按钮未显示新增事件。");
                string path = Path.Combine(fixture.Root, "exported-clues.json");
                ((TelemetrySettingsPanel)panel).ChooseTelemetryExportPath = () => path;
                SettingsClick(panel, "ExportTelemetryButton");
                SettingsWait(pump, () => SettingsReady(panel) && File.Exists(path), "导出未产生离线线索包。");
                using (var bundle = JsonDocument.Parse(File.ReadAllText(path)))
                {
                    var ids = bundle.RootElement.GetProperty("events").EnumerateArray()
                        .Select(entry => entry.GetProperty("eventId").GetString()).ToHashSet();
                    SettingsCheck(ids.SetEquals(new[] { removed.EventId, retained.EventId }) && list.Items.Count == 2 && fixture.Requests == 1,
                        "离线导出内容不匹配，或导出影响了队列和投递。");
                }

                list.SelectedIndex = 0;
                SettingsClick(panel, "DeleteTelemetryButton");
                SettingsWait(pump, () => SettingsReady(panel) && list.Items.Count == 1, "删除选中后未刷新队列。");
                SettingsCheck(fixture.Outbox.ReadPendingJson(removed.EventId) == null && fixture.Outbox.ReadPendingJson(retained.EventId) != null,
                    "删除选中影响了错误的条目。");
                SettingsClick(panel, "ClearTelemetryButton");
                SettingsWait(pump, () => SettingsReady(panel) && list.Items.Count == 0, "清空后仍有待发送条目。");
                SettingsCheck(fixture.Outbox.GetSummary() is { PendingCount: 0, SentCount: 1 } && fixture.Requests == 1,
                    "清空失败、删除了投递记录或发起了额外投递。");
            });
        });
    }

    private static FrameworkElement OpenTelemetryPanel(MainWindow window, Action<Task> pump)
    {
        SettingsClick(window, "NavSettings");
        SettingsClick(window, "NavTelemetrySettings");
        var panel = SettingsFind<FrameworkElement>(window, "TelemetrySettingsView");
        SettingsWait(pump, () => panel.IsVisible && SettingsReady(panel) && SettingsSummary(panel).Contains("待发送", StringComparison.Ordinal),
            "反馈面板没有载入。");
        return panel;
    }

    private static string SettingsSummary(FrameworkElement panel) => SettingsFind<TextBlock>(panel, "TelemetrySummaryText").Text;

    private static bool SettingsReady(FrameworkElement panel) => SettingsFind<Button>(panel, "RefreshTelemetryButton").IsEnabled;

    private static void SetTelemetryCheckBox(FrameworkElement root, string name, bool value, Action<Task> pump)
    {
        var box = SettingsFind<CheckBox>(root, name);
        SettingsCheck(box.IsEnabled, "授权开关未启用。" + name);
        if (box.IsChecked == value) return;
        var peer = new CheckBoxAutomationPeer(box);
        ((IToggleProvider)peer.GetPattern(PatternInterface.Toggle)!).Toggle();
        SettingsWait(pump, () => box.IsEnabled && box.IsChecked == value, "授权开关未完成保存。" + name);
    }

    private static T SettingsFind<T>(FrameworkElement root, string name) where T : FrameworkElement =>
        root.FindName(name) as T ?? throw new InvalidDataException("缺少反馈与改进控件。" + name);

    private static void SettingsClick(FrameworkElement root, string name)
    {
        var button = SettingsFind<Button>(root, name);
        SettingsCheck(button.IsEnabled, "反馈与改进按钮未启用。" + name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    private static void SettingsWait(Action<Task> pump, Func<bool> ready, string message)
    {
        pump(WaitAsync());

        async Task WaitAsync()
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!ready() && DateTime.UtcNow < deadline) await Task.Delay(15);
            SettingsCheck(ready(), message);
        }
    }

    private static void SettingsCheck(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private sealed class SettingsFixture(string root, string name)
    {
        internal string Root { get; } = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        internal string SettingsPath => UserSettingsStore.GetDefaultPath(Root);
        internal string TelemetryPath => Path.Combine(Root, "Data", "telemetry");
        internal UserSettingsStore Store => new(SettingsPath);
        internal TelemetryOutbox Outbox => new(Root);
        internal int Requests;
        internal string? LastSentEventId;

        internal void WithWindow(Action<MainWindow> run)
        {
            var window = new MainWindow(renderMode: true, settingsPath: SettingsPath)
            {
                CreateTelemetryHandler = () => new SettingsHandler(this),
                ShowActivated = false,
                ShowInTaskbar = false
            };
            try { window.Show(); run(window); }
            finally { if (window.IsVisible) window.Close(); }
        }

        internal TelemetryEventEnvelope AddEvent(string extension)
        {
            var envelope = TelemetrySanitizer.CreateUnknownEngine(new ScanResult
            {
                FilesVisited = 1,
                ExtensionCounts = new() { [extension] = 1 }
            });
            SettingsCheck(Outbox.Enqueue(envelope), "无法创建测试用发件箱条目。");
            return envelope;
        }
    }

    private sealed class SettingsHandler(SettingsFixture fixture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SettingsCheck(request.Method == HttpMethod.Post && request.RequestUri == new Uri(TelemetryEndpoint.DefaultUrl),
                "发件箱没有使用预期的中转地址或请求方法。");
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            fixture.LastSentEventId = payload.RootElement.GetProperty("eventId").GetString();
            Interlocked.Increment(ref fixture.Requests);
            return new(HttpStatusCode.Accepted) { Content = new StringContent("{\"status\":\"created\",\"issueNumber\":56}") };
        }
    }
}
