using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using Microsoft.Win32;

namespace BlueBox.Desktop;

public partial class TelemetrySettingsPanel : UserControl
{
    private static readonly JsonSerializerOptions PreviewJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private UserSettingsStore? _settingsStore;
    private TelemetryOutbox? _outbox;
    private CancellationToken _lifetimeToken;
    private UserSettings _preferences = new();
    private TelemetryOutboxSummary? _summary;
    private bool _applyingPreferences;
    private bool _savingPreferences;
    private bool _queueBusy;
    private bool _refreshRequested;
    private bool _replacingQueue;
    private string? _previewEventId;
    private string _portableRoot = AppContext.BaseDirectory;
    private bool _focusToolPost;

    public TelemetrySettingsPanel() => InitializeComponent();

    public Func<HttpMessageHandler>? CreateTelemetryHandler { get; set; }
    public Func<string?>? ChooseTelemetryExportPath { get; set; }
    internal Task PendingDelivery { get; private set; } = Task.CompletedTask;
    internal Task PendingPreferenceSave { get; private set; } = Task.CompletedTask;
    internal event Action<UserSettings>? PreferencesSaved;

    private bool Active => !_lifetimeToken.IsCancellationRequested && !Dispatcher.HasShutdownStarted;
    private string? SelectedEventId => TelemetryPendingList.SelectedValue as string;

    internal void Configure(UserSettingsStore settingsStore, TelemetryOutbox outbox, CancellationToken lifetimeToken,
        string? portableRoot = null)
    {
        _portableRoot = portableRoot ?? AppContext.BaseDirectory;
        _settingsStore = settingsStore;
        _outbox = outbox;
        _lifetimeToken = lifetimeToken;
        UpdateControls();
    }

    internal void ApplyPreferences(UserSettings settings)
    {
        if (!Active) return;
        bool endpointEdited = TelemetryEndpointBox.Text != _preferences.TelemetryEndpointUrl;
        _preferences = settings;
        _applyingPreferences = true;
        try
        {
            TelemetryEnabledCheckBox.IsChecked = settings.TelemetryEnabled;
            CollectUnknownCheckBox.IsChecked = settings.TelemetryEnabled && settings.TelemetryCollectUnknownEngines;
            CollectFailureCheckBox.IsChecked = settings.TelemetryEnabled && settings.TelemetryCollectExtractFailures;
            if (!endpointEdited) TelemetryEndpointBox.Text = settings.TelemetryEndpointUrl;
        }
        finally { _applyingPreferences = false; }
        UpdateSummary();
        UpdateControls();
    }

    internal Task RefreshAsync()
    {
        _refreshRequested = true;
        return RunQueueAsync();
    }

    internal void FocusToolOutbox()
    {
        _focusToolPost = true;
        if (!_queueBusy) _ = RefreshAsync();
    }

    private async void ConsentChanged(object sender, RoutedEventArgs e)
    {
        if (_applyingPreferences || _settingsStore == null || sender is not CheckBox box) return;
        bool selected = box.IsChecked == true;
        if (box == TelemetryEnabledCheckBox)
            await SavePreferencesAsync(store => store.UpdateDesktopTelemetryConsent(selected));
        else if (_preferences.TelemetryEnabled && box == CollectUnknownCheckBox)
            await SavePreferencesAsync(store => store.UpdateTelemetryPreferences(collectUnknownEngines: selected));
        else if (_preferences.TelemetryEnabled && box == CollectFailureCheckBox)
            await SavePreferencesAsync(store => store.UpdateTelemetryPreferences(collectExtractFailures: selected));
    }

    private void EndpointEdited(object sender, TextChangedEventArgs e)
    {
        if (_settingsStore == null || _applyingPreferences) return;
        TelemetryEndpointErrorText.Visibility = Visibility.Collapsed;
        UpdateControls();
    }

    private async void SaveEndpointClicked(object sender, RoutedEventArgs e)
    {
        if (!SaveTelemetryEndpointButton.IsEnabled) return;
        string endpoint = TelemetryEndpointBox.Text.Trim();
        try { _ = TelemetryEndpoint.Resolve(endpoint); }
        catch (ArgumentException error)
        {
            SetText(TelemetryEndpointErrorText, error.Message);
            return;
        }
        await SavePreferencesAsync(store => store.UpdateTelemetryPreferences(endpointUrl: endpoint), endpointSaved: true);
    }

    private async Task SavePreferencesAsync(Func<UserSettingsStore, UserSettings> save, bool endpointSaved = false)
    {
        if (!Active || _savingPreferences || _settingsStore is not { } store) return;
        _savingPreferences = true;
        UpdateControls();
        try
        {
            await ReportFailureAsync(async () =>
            {
                var saving = Task.Run(() => save(store));
                PendingPreferenceSave = saving;
                var updated = await saving;
                if (!Active) return;
                ApplyPreferences(updated);
                if (endpointSaved) TelemetryEndpointBox.Text = updated.TelemetryEndpointUrl;
                SetText(TelemetryPreferenceStatusText, endpointSaved ? "已保存中转地址。" : "已保存授权选项。");
                PreferencesSaved?.Invoke(updated);
            }, TelemetryPreferenceStatusText, "无法保存反馈设置，请重试。");
        }
        finally
        {
            _savingPreferences = false;
            if (Active) ApplyPreferences(_preferences);
        }
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void PreviewClicked(object sender, RoutedEventArgs e)
    {
        if (SelectedEventId is not { } eventId) return;
        await RunQueueAsync(async outbox =>
        {
            string? formatted = await Task.Run(() =>
            {
                if (outbox.ReadPendingJson(eventId) is not { } json) return null;
                using var document = JsonDocument.Parse(json);
                return JsonSerializer.Serialize(document.RootElement, PreviewJson);
            }, _lifetimeToken);
            if (!Active) return;
            if (formatted == null)
            {
                _refreshRequested = true;
                SetText(TelemetryStatusText, "选中的线索已离开发件箱。");
                return;
            }
            _previewEventId = eventId;
            TelemetryPreviewBox.Text = formatted;
            TelemetryPreviewBox.Visibility = Visibility.Visible;
            TelemetryPreviewBox.ScrollToHome();
            TelemetryPreviewBox.BringIntoView();
            SetText(TelemetryStatusText, "");
        }, "无法读取所选线索。");
    }

    private async void FlushClicked(object sender, RoutedEventArgs e)
    {
        if (!FlushTelemetryButton.IsEnabled || _settingsStore is not { } store) return;
        var handlerFactory = CreateTelemetryHandler;
        string displayedEndpoint = _preferences.TelemetryEndpointUrl;
        await RunQueueAsync(async outbox =>
        {
            SetText(TelemetryStatusText, "正在投递待发送线索…");
            _refreshRequested = true;
            var delivery = Task.Run(async () =>
            {
                var settings = store.Read();
                if (settings.TelemetryEndpointUrl != displayedEndpoint) return new TelemetryFlushResult("stopped");
                try { _ = TelemetryEndpoint.Resolve(settings.TelemetryEndpointUrl); }
                catch (ArgumentException) { return new TelemetryFlushResult("invalid-endpoint"); }
                using var relay = new TelemetryRelayClient(outbox, handlerFactory?.Invoke());
                return await relay.FlushAsync(settings, explicitRequest: true, token: _lifetimeToken,
                    allowNextRequest: () => store.Read().TelemetryEndpointUrl == settings.TelemetryEndpointUrl).ConfigureAwait(false);
            }, _lifetimeToken);
            PendingDelivery = delivery;
            var result = await delivery;
            if (Active) SetText(TelemetryStatusText, FlushMessage(result));
        }, "无法完成投递，请刷新发件箱后重试。");
    }

    private async void SendToolClicked(object sender, RoutedEventArgs e)
    {
        if (!SendToolButton.IsEnabled || _settingsStore is not { } store ||
            TelemetryPendingList.SelectedItem is not PendingRow { IsTool: true, IsSending: false } row) return;
        string configured = _preferences.TelemetryEndpointUrl;
        var handlerFactory = CreateTelemetryHandler;
        await RunQueueAsync(async outbox =>
        {
            _refreshRequested = true;
            Uri endpoint;
            try { endpoint = TelemetryEndpoint.Resolve(configured); }
            catch (ArgumentException) { SetText(TelemetryStatusText, "请先保存有效的中转地址。"); return; }
            if (endpoint.AbsolutePath != "/v1/events" || endpoint.Query.Length != 0)
            {
                SetText(TelemetryStatusText, "工具投稿需要不含查询参数的 /v1/events 收件地址。");
                return;
            }
            string? json = await Task.Run(() => outbox.ReadPendingJson(row.EventId), _lifetimeToken);
            if (!Active || !IsVisible) return;
            if (json == null) { SetText(TelemetryStatusText, "投稿已离开发件箱。"); return; }
            string destination = string.IsNullOrEmpty(configured) ? "官方收件地址" : "自定义收件地址";
            if (!TelemetryReviewDialog.ReviewTool(this, json,
                $"将这份工具说明和源码发送至{destination} {endpoint.AbsoluteUri}。请核对收件地址和投稿版本。仅发送选中这一条。",
                "确认发送此投稿")) return;
            var delivery = Task.Run(async () =>
            {
                var settings = store.Read();
                if (settings.TelemetryEndpointUrl != configured || outbox.ReadPendingJson(row.EventId) != json)
                    return new TelemetryFlushResult("stopped");
                using var relay = new TelemetryRelayClient(outbox, handlerFactory?.Invoke());
                return await relay.FlushEventAsync(settings, row.EventId, _lifetimeToken).ConfigureAwait(false);
            }, _lifetimeToken);
            PendingDelivery = delivery;
            SetText(TelemetryStatusText, "正在检查收件端并投递选中的工具投稿…");
            var result = await delivery;
            if (!Active) return;
            SetText(TelemetryStatusText, result switch
            {
                { Sent: > 0 } => "收件端已接收工具投稿，等待私密审核。",
                { Status: "stopped" } => "中转地址或投稿内容已变更，请重新核对。",
                { Status: "deferred" } => "尚未收到有效回执。请确认收件端已支持私密工具投稿，稍后手动重试或离线导出。",
                _ => FlushMessage(result)
            });
        }, "未能投递工具投稿，请刷新发件箱后重试。");
    }

    private async void ExportToolPostClicked(object sender, RoutedEventArgs e)
    {
        if (!ExportToolPostButton.IsEnabled ||
            TelemetryPendingList.SelectedItem is not PendingRow { IsTool: true } row) return;
        await RunQueueAsync(async outbox =>
        {
            string? path = ChooseTelemetryExportPath is { } choose ? choose() : ShowExportDialog(toolPost: true);
            if (string.IsNullOrWhiteSpace(path)) return;
            await Task.Run(() =>
            {
                string json = outbox.ReadPendingJson(row.EventId) ?? throw new InvalidDataException();
                CommunityToolSubmission.ExportJson(_portableRoot, path, json);
            }, _lifetimeToken);
            if (Active) SetText(TelemetryStatusText, "已导出所选工具投稿及完整源码。");
        }, "无法导出投稿。请检查发件箱，并选择可写入的新 JSON 文件名。");
    }

    private async void ExportClicked(object sender, RoutedEventArgs e)
    {
        if (!ExportTelemetryButton.IsEnabled) return;
        await RunQueueAsync(async outbox =>
        {
            string? path = ChooseTelemetryExportPath is { } choose ? choose() : ShowExportDialog();
            if (string.IsNullOrWhiteSpace(path)) return;
            int count = await Task.Run(() => outbox.ExportPendingBundle(path), _lifetimeToken);
            if (Active) SetText(TelemetryStatusText, $"已导出 {count} 条脱敏线索。");
        }, "无法导出线索包，请选择可写入的新文件名。");
    }

    private string? ShowExportDialog(bool toolPost = false)
    {
        var dialog = new SaveFileDialog
        {
            Title = toolPost ? "离线导出选中的工具投稿" : "导出脱敏线索包",
            Filter = "JSON 文件 (*.json)|*.json",
            DefaultExt = ".json",
            FileName = toolPost ? "蓝匣工具投稿.json" : "蓝匣脱敏线索.json",
            AddExtension = true,
            OverwritePrompt = false,
            RestoreDirectory = true
        };
        bool? saved = Window.GetWindow(this) is { } owner ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return saved == true ? dialog.FileName : null;
    }

    private async void DeleteClicked(object sender, RoutedEventArgs e)
    {
        if (SelectedEventId is not { } eventId) return;
        bool tool = TelemetryPendingList.SelectedItem is PendingRow { IsTool: true };
        await ChangeQueueAsync(outbox => outbox.DeletePending(eventId, preserveInFlight: true),
            deleted => deleted ? (tool ? "已删除所选投稿，保留本机工具。" : "已删除所选线索。") : "所选记录正在投递或已经离开发件箱。",
            "无法删除所选线索。");
    }

    private async void ClearClicked(object sender, RoutedEventArgs e)
    {
        if (!ClearTelemetryButton.IsEnabled) return;
        if (TelemetryPendingList.Items.OfType<PendingRow>().Any(row => row.IsTool && !row.IsSending) &&
            MessageBox.Show(Window.GetWindow(this), "将同时移除所有待发送的工具投稿和线索，保留本机工具。继续清空？",
                "清空发件箱", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await ChangeQueueAsync(outbox => outbox.ClearPending(preserveInFlight: true),
            count => $"已清除 {count} 条待发送记录。正在投递的请求会继续处理。", "无法清空发件箱。");
    }

    private Task ChangeQueueAsync<T>(Func<TelemetryOutbox, T> change, Func<T, string> message, string failure) =>
        RunQueueAsync(async outbox =>
        {
            _refreshRequested = true;
            var result = await Task.Run(() => change(outbox), _lifetimeToken);
            if (Active) SetText(TelemetryStatusText, message(result));
        }, failure);

    private async Task RunQueueAsync(Func<TelemetryOutbox, Task>? action = null, string failure = "无法读取发件箱。")
    {
        if (!Active || _queueBusy || _outbox is not { } outbox) return;
        _queueBusy = true;
        UpdateControls();
        try
        {
            if (action != null) await ReportFailureAsync(() => action(outbox), TelemetryStatusText, failure);
            while (_refreshRequested && Active)
            {
                _refreshRequested = false;
                await ReportFailureAsync(() => LoadQueueAsync(outbox), TelemetryStatusText, "无法读取发件箱，请重试。");
            }
        }
        finally
        {
            _queueBusy = false;
            if (Active) UpdateControls();
        }
    }

    private async Task LoadQueueAsync(TelemetryOutbox outbox)
    {
        var previousPreferences = _preferences;
        var store = _settingsStore;
        var (summary, rows, currentPreferences) = await Task.Run(() =>
            (outbox.GetSummary(), outbox.ListPending().Select(PendingRow.From).ToArray(), store?.Read()), _lifetimeToken);
        if (!Active) return;
        if (currentPreferences != null && !_savingPreferences && ReferenceEquals(_preferences, previousPreferences))
            ApplyPreferences(currentPreferences);
        _summary = summary;
        string? previousSelection = SelectedEventId;
        _replacingQueue = true;
        try
        {
            TelemetryPendingList.ItemsSource = rows;
            TelemetryPendingList.SelectedItem = rows.FirstOrDefault(row => row.EventId == previousSelection);
        }
        finally { _replacingQueue = false; }
        SyncPendingSelection();
        UpdateSummary();
        if (_focusToolPost)
        {
            _focusToolPost = false;
            var post = rows.LastOrDefault(row => row.IsTool);
            TelemetryPendingList.SelectedItem = post;
            if (post != null) TelemetryPendingList.ScrollIntoView(post);
            SetText(TelemetryStatusText, post == null ? "暂无待发送的工具投稿。" : "请核对所选工具投稿后再发送。");
            if (IsVisible) TelemetryStatusText.BringIntoView();
        }
    }

    private void PendingSelectionChanged(object sender, SelectionChangedEventArgs e) => SyncPendingSelection();

    private void SyncPendingSelection()
    {
        if (_outbox == null || _replacingQueue) return;
        if (_previewEventId != SelectedEventId)
        {
            _previewEventId = null;
            TelemetryPreviewBox.Clear();
            TelemetryPreviewBox.Visibility = Visibility.Collapsed;
        }
        UpdateControls();
    }

    private void UpdateControls()
    {
        bool canConfigure = Active && _settingsStore != null && !_savingPreferences;
        TelemetryEnabledCheckBox.IsEnabled = canConfigure;
        CollectUnknownCheckBox.IsEnabled = CollectFailureCheckBox.IsEnabled = canConfigure && _preferences.TelemetryEnabled;
        TelemetryEndpointBox.IsEnabled = canConfigure;
        SaveTelemetryEndpointButton.IsEnabled = canConfigure && TelemetryEndpointBox.Text != _preferences.TelemetryEndpointUrl;
        bool canUseQueue = Active && _outbox != null && !_queueBusy;
        RefreshTelemetryButton.IsEnabled = canUseQueue;
        TelemetryPendingList.IsEnabled = canUseQueue;
        PreviewTelemetryButton.IsEnabled = canUseQueue && SelectedEventId != null;
        DeleteTelemetryButton.IsEnabled = canUseQueue && TelemetryPendingList.SelectedItem is PendingRow { IsSending: false };
        bool tool = TelemetryPendingList.SelectedItem is PendingRow { IsTool: true };
        ClearTelemetryButton.IsEnabled = canUseQueue && !tool && TelemetryPendingList.Items.OfType<PendingRow>().Any(row => !row.IsSending);
        SendToolButton.Visibility = ExportToolPostButton.Visibility = ToolPostHint.Visibility =
            tool ? Visibility.Visible : Visibility.Collapsed;
        SendToolButton.IsEnabled = tool && DeleteTelemetryButton.IsEnabled && !_savingPreferences &&
            TelemetryEndpointBox.Text == _preferences.TelemetryEndpointUrl;
        ExportToolPostButton.IsEnabled = tool && canUseQueue;
        FlushTelemetryButton.Visibility = ExportTelemetryButton.Visibility = ClearTelemetryButton.Visibility =
            tool ? Visibility.Collapsed : Visibility.Visible;
        ExportTelemetryButton.IsEnabled = canUseQueue && !tool && TelemetryPendingList.Items.OfType<PendingRow>().Any(row => !row.IsTool);
        FlushTelemetryButton.IsEnabled = canUseQueue && !tool && !_savingPreferences &&
            TelemetryPendingList.Items.OfType<PendingRow>().Any(row => !row.IsTool && !row.IsSending);
    }

    private void UpdateSummary()
    {
        if (_summary is not { } summary) return;
        string recent = summary.LastAttemptUtc is { } last ? $"{LocalTime(last)} · {DeliveryLabel(summary.LastResult)}" : "暂无投递记录";
        if ((summary.LastResult is "created" or "aggregated" or "deduplicated" or "accepted") && summary.LastIssueNumber is { } issue)
            recent += $"（Issue #{issue}）";
        string configured = _preferences.TelemetryEndpointUrl;
        string endpoint;
        try
        {
            var uri = TelemetryEndpoint.Resolve(configured);
            endpoint = $"{(configured.Length == 0 ? "官方" : "自定义")} · {uri.Authority}";
        }
        catch (ArgumentException) { endpoint = "中转地址无效"; }
        TelemetrySummaryText.Text = $"待发送 {TelemetryPendingList.Items.Count} 条 · 已发送 {summary.SentCount} 条\n最近投递 · {recent}\n中转 · {endpoint}";
    }

    private async Task ReportFailureAsync(Func<Task> work, TextBlock status, string failure)
    {
        try { await work(); }
        catch (OperationCanceledException) when (!Active) { }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException or
            ArgumentException or NotSupportedException or JsonException)
        {
            if (Active) SetText(status, failure);
        }
    }

    private static void SetText(TextBlock block, string message)
    {
        block.Text = message;
        block.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string FlushMessage(TelemetryFlushResult result)
    {
        string counts = $"已发送 {result.Sent} 条，拒收 {result.Dropped} 条，待重试 {result.Deferred} 条。";
        if (result.CapabilityDeferred > 0)
            counts += $"收件端尚未确认支持 {result.CapabilityDeferred} 条投稿，原稿已保留在发件箱。可离线导出，或在服务升级后重试。";
        return result.Status switch
        {
            "invalid-endpoint" => "中转地址无效，请保存有效的 HTTPS 地址。",
            "outbox-error" => "发件箱读写出错。" + counts,
            "stopped" => "设置已变更，投递已停止。" + counts,
            "cancelled" => "投递已暂停。" + counts,
            "deferred" when result.AutoQuotaDeferred > 0 && result.AutoQuotaDeferred == result.Deferred && result.Dropped == 0 =>
                result.Sent > 0 ? $"已发送 {result.Sent} 条。自动线索继续排队。" : "自动线索继续排队。",
            "deferred" when result.NextRetryUtc is { } next => counts + $"下次可于 {LocalTime(next)} 重试。",
            "completed" when result.Sent == 0 && result.Dropped == 0 => "当前没有可投递的线索。",
            _ => counts
        };
    }

    private static string DeliveryLabel(string? result) => result switch
    {
        "created" => "中转已创建记录",
        "aggregated" => "中转已归并线索",
        "deduplicated" => "中转已去重",
        "accepted" => "中转已接收",
        "http-400" or "http-413" or "http-415" => "中转拒收",
        "auto-quota" => "自动线索排队中",
        "http-429" => "中转请求过多",
        "http-5xx" => "中转暂不可用",
        "http-redirect" => "中转返回重定向",
        "http-unexpected" => "中转响应异常",
        "network" => "网络连接失败",
        "timeout" => "连接超时",
        _ => "暂无结果"
    };

    private static string LocalTime(DateTimeOffset utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private sealed record PendingRow(string EventId, string Kind, string Details, string Delivery, bool IsSending, bool IsTool)
    {
        internal static PendingRow From(TelemetryPendingEvent item)
        {
            string kind = item.Kind switch
            {
                "unknown-engine" => "未知引擎线索",
                "extract-failure" => "解包异常线索",
                "local-engine-recipe" => "本机引擎配方",
                CommunityToolSubmission.Kind => "工具投稿",
                _ => "线索"
            };
            string source = item.SubmissionMode == "manual" ? "手动提交" : "自动采集";
            if (item is { Kind: CommunityToolSubmission.Kind, ToolName: { } name, ToolRevision: { } revision })
                kind += $" · {name.ReplaceLineEndings(" ")} · 修订 {revision}";
            string details = $"{LocalTime(item.CreatedUtc)} · {item.SizeBytes:N0} 字节 · 指纹 {item.FingerprintHash[..12]}";
            bool quietRetry = item.LastError == "auto-quota" || item.SubmissionMode != "manual" && item.LastError == "http-429";
            string delivery = item.IsSending ? "正在投递" : quietRetry ? "排队中" :
                item.Attempts == 0 ? "等待投递" : $"已尝试 {item.Attempts} 次";
            if (item.NextRetryUtc is { } retry) delivery += $" · 可于 {LocalTime(retry)} 重试";
            if (item.Kind is "local-engine-recipe" or CommunityToolSubmission.Kind && item.LastError == "http-unexpected")
                delivery += " · 收件能力或回执待核实，原稿已保留";
            else if (!quietRetry && item.LastError != null) delivery += $" · 最近错误 {DeliveryLabel(item.LastError)}";
            return new(item.EventId, $"{kind} · {source}", details, delivery, item.IsSending, item.Kind == CommunityToolSubmission.Kind);
        }
    }
}
