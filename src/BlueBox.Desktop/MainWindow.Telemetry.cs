using System.Net.Http;
using System.Windows;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{

    private readonly TelemetryOutbox _telemetryOutbox;
    private readonly CancellationTokenSource _telemetryLifetime = new();
    private TelemetryCoordinator? _telemetryCoordinator;
    private Task _telemetryPreferenceSave = Task.CompletedTask;
    private Task _manualTelemetryDelivery = Task.CompletedTask;
    private Task? _telemetryShutdown;
    private bool _telemetryCloseScheduled;
    private Func<HttpMessageHandler>? _createTelemetryHandler;

    public Func<HttpMessageHandler>? CreateTelemetryHandler
    {
        get => _createTelemetryHandler;
        set
        {
            _createTelemetryHandler = value;
            TelemetrySettingsView.CreateTelemetryHandler = value;
        }
    }

    public Func<string, (bool Confirmed, string? UserNote)>? ConfirmManualTelemetry { get; set; }

    private void InitializeTelemetry()
    {
        var token = _telemetryLifetime.Token;
        TelemetrySettingsView.Configure(_settingsStore, _telemetryOutbox, token, _stateRoot);
        TelemetrySettingsView.ApplyPreferences(_settings);
        TelemetrySettingsView.PreferencesSaved += TelemetryPreferencesSaved;
        CoLocalEngineLibrary.ConfigureTelemetry(_telemetryOutbox, token);
        CoLocalEngineLibrary.TelemetryQueueChanged += RecipeTelemetryQueueChanged;
        if (!_renderMode) Loaded += StartTelemetryOnLoaded;
    }

    private async void StartTelemetryOnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= StartTelemetryOnLoaded;
        if (_closeRequested) return;
        if (await GetTelemetryCoordinator().ScheduleStartupFlush() && !_closeRequested &&
            CurrentPage == WorkspacePage.TelemetrySettings)
            await TelemetrySettingsView.RefreshAsync();
    }

    private TelemetryCoordinator GetTelemetryCoordinator() =>
        _telemetryCoordinator ??= new(_stateRoot, _settingsPath, handler: null, createHandler: CreateTelemetryHandler);

    private void ShowTelemetrySettings(object sender, RoutedEventArgs e)
    {
        if (CanStartAction) Navigate(WorkspacePage.TelemetrySettings);
    }

    private void TelemetryPreferencesSaved(UserSettings preferences)
    {
        _settings.TelemetryEnabled = preferences.TelemetryEnabled;
        _settings.TelemetryCollectUnknownEngines = preferences.TelemetryCollectUnknownEngines;
        _settings.TelemetryCollectExtractFailures = preferences.TelemetryCollectExtractFailures;
        _settings.TelemetryEndpointUrl = preferences.TelemetryEndpointUrl;
        _settings.TelemetryPromptDismissed = preferences.TelemetryPromptDismissed;
        RefreshUnknownTelemetryBanner();
    }

    private void RecipeTelemetryQueueChanged(object? sender, EventArgs e)
    {
        if (!_closeRequested) _ = TelemetrySettingsView.RefreshAsync();
    }

    private void RefreshUnknownTelemetryBanner()
    {
        if (UnknownEngineTelemetryBanner is not { } banner) return;
        bool canExtract = _candidate is { CanExtract: true } or { ResolutionTier: LocalEngineResolution.Mechanical } or
            { CanTrial: false, CanStart: true };
        bool show = !_closeRequested && !_localEngineScanStale && _lastScan?.CanReportUnknownEngine == true &&
            !_settings.TelemetryEnabled && !_settings.TelemetryPromptDismissed && !canExtract;
        banner.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private ScanResult? BeginUnknownTelemetryAction()
    {
        if (!CanStartAction || CurrentPage != WorkspacePage.Extraction ||
            UnknownEngineTelemetryBanner.Visibility != Visibility.Visible || !UnknownTelemetryActions.IsEnabled)
            return null;
        UnknownTelemetryActions.IsEnabled = false;
        return _lastScan;
    }

    private async void EnableAndSendUnknownClick(object sender, RoutedEventArgs e)
    {
        if (BeginUnknownTelemetryAction() is not { } scan) return;
        try
        {
            var save = Task.Run(() => _settingsStore.UpdateDesktopTelemetryConsent(enabled: true, includeUnknownEngines: true));
            _telemetryPreferenceSave = save;
            var preferences = await save;
            if (_closeRequested) return;
            TelemetryPreferencesSaved(preferences);
            TelemetrySettingsView.ApplyPreferences(preferences);
            bool enqueued = await CollectTelemetryAsync((coordinator, token) => coordinator.TryCollectUnknownEngine(scan, token));
            SetUnknownTelemetryStatus(scan, enqueued
                ? "已开启引擎识别改进。此次线索已加入后台发送队列。"
                : "已开启引擎识别改进。可在「反馈与改进」查看发件箱。");
        }
        catch (Exception error) when (DesktopTelemetry.IsOperationError(error))
        {
            SetUnknownTelemetryStatus(scan, "无法保存反馈授权，请在设置页重试。");
        }
        finally { UnknownTelemetryActions.IsEnabled = true; }
    }

    private async void DismissUnknownTelemetryClick(object sender, RoutedEventArgs e)
    {
        if (BeginUnknownTelemetryAction() is not { } scan) return;
        try
        {
            var save = Task.Run(() => _settingsStore.UpdateTelemetryPreferences(promptDismissed: true));
            _telemetryPreferenceSave = save;
            var preferences = await save;
            if (_closeRequested) return;
            TelemetryPreferencesSaved(preferences);
            TelemetrySettingsView.ApplyPreferences(preferences);
        }
        catch (Exception error) when (DesktopTelemetry.IsOperationError(error))
        {
            SetUnknownTelemetryStatus(scan, "无法保存提示设置，请重试。");
        }
        finally { UnknownTelemetryActions.IsEnabled = true; }
    }

    private async void ManualUnknownFeedbackClick(object sender, RoutedEventArgs e)
    {
        if (BeginUnknownTelemetryAction() is not { } scan) return;
        var token = _telemetryLifetime.Token;
        try
        {
            var (envelope, json) = await Task.Run(() =>
            {
                var clue = TelemetrySanitizer.CreateUnknownEngine(scan, token: token, submissionMode: "manual");
                return (clue, TelemetryReviewDialog.Format(clue));
            }, token);
            if (!CanStartAction || CurrentPage != WorkspacePage.Extraction || !ReferenceEquals(_lastScan, scan) ||
                UnknownEngineTelemetryBanner.Visibility != Visibility.Visible) return;
            var (confirmed, note) = ConfirmManualTelemetry?.Invoke(json) ?? TelemetryReviewDialog.Show(this,
                "仅此次手动反馈", "请核对这次将发送的脱敏线索。可填写附言。此次确认只授权发送这一条。", json);
            if (!confirmed || token.IsCancellationRequested) return;
            var approved = envelope with { UserNote = string.IsNullOrWhiteSpace(note) ? null : note };
            try { _ = TelemetrySanitizer.ValidateAndSerialize(approved); }
            catch (InvalidDataException)
            {
                SetUnknownTelemetryStatus(scan, "请删去附言中的本地路径、凭据或其他敏感内容，并控制在 500 字内。");
                return;
            }
            var delivery = DesktopTelemetry.SendApprovedAsync(approved, _settingsStore, _telemetryOutbox,
                CreateTelemetryHandler, "已发送本次线索", token);
            _manualTelemetryDelivery = delivery;
            string status = await delivery;
            SetUnknownTelemetryStatus(scan, status);
            if (!_closeRequested && CurrentPage == WorkspacePage.TelemetrySettings) _ = TelemetrySettingsView.RefreshAsync();
        }
        catch (Exception error) when (DesktopTelemetry.IsOperationError(error))
        {
            SetUnknownTelemetryStatus(scan, "未能完成本次反馈，请在「反馈与改进」检查发件箱。");
        }
        finally { UnknownTelemetryActions.IsEnabled = true; }
    }

    private void SetUnknownTelemetryStatus(ScanResult scan, string status)
    {
        if (CanStartAction && CurrentPage == WorkspacePage.Extraction && ReferenceEquals(_lastScan, scan)) StatusText.Text = status;
    }

    private void CollectScanTelemetry(ScanResult scan)
    {
        if (!_closeRequested && _settings.TelemetryEnabled && _settings.TelemetryCollectUnknownEngines && scan.CanReportUnknownEngine)
            _ = CollectTelemetryAsync((coordinator, token) => coordinator.TryCollectUnknownEngine(scan, token));
    }

    private async Task<bool> CollectTelemetryAsync(Func<TelemetryCoordinator, CancellationToken, bool> collect)
    {
        if (_closeRequested) return false;
        var token = _telemetryLifetime.Token;
        try
        {
            var coordinator = GetTelemetryCoordinator();
            return await Task.Run(() => collect(coordinator, token), token);
        }
        catch (Exception error) when (DesktopTelemetry.IsOperationError(error)) { return false; }
    }

    private async Task<BlueBox.Core.Workflows.ProjectExtractionResult> ExtractWithTelemetryAsync(GameCandidate game, string output,
        IProgress<WorkProgress> progress, CancellationToken token, BlueBox.Core.Workflows.ExtractionMode mode, ScanResult? scan)
    {
        BlueBox.Core.Workflows.ProjectExtractionResult result;
        try
        {
            bool limited = scan != null && (scan.Truncated || scan.ProbeLimited || scan.DepthLimited ||
                scan.SkippedDirectories > 0 || scan.AccessFailures > 0);
            result = await BlueBox.Core.Workflows.ProjectWorkflow.ExtractAsync(game, output, _settings.AutoCompose,
                progress, token, compose: ProjectComposition.RunAsync, mode: mode, scanLimited: limited);
        }
        catch (Exception error) when (error is not OperationCanceledException && !token.IsCancellationRequested)
        {
            if (mode == BlueBox.Core.Workflows.ExtractionMode.Default) CollectExtractionTelemetry(game, [], error);
            throw;
        }
        if (!token.IsCancellationRequested && result.Execution.ExecutedStages.Contains("extract"))
            CollectExtractionTelemetry(game, result.Project.Document.PackageCoverage, null);
        return result;
    }

    private void CollectExtractionTelemetry(GameCandidate game, IReadOnlyList<PackageCoverage> coverage, Exception? error)
    {
        if (_closeRequested || !_settings.TelemetryEnabled || !_settings.TelemetryCollectExtractFailures || game.CanTrial ||
            (error == null ? !coverage.Any(DesktopTelemetry.IsIncompleteArchive) : string.IsNullOrWhiteSpace(game.EngineId)))
            return;
        _ = CollectTelemetryAsync((coordinator, token) =>
        {
            if (error != null) return coordinator.TryCollectExtractFailure(DesktopTelemetry.ExtractionException(game, error), token);
            bool collected = false;
            var failures = DesktopTelemetry.SelectFailures(game, coverage);
            foreach (var failure in failures)
            {
                token.ThrowIfCancellationRequested();
                collected |= coordinator.TryCollectExtractFailure(failure, token);
            }
            return collected;
        });
    }

    private void StopTelemetry()
    {
        var deliveries = Task.WhenAll(_manualTelemetryDelivery, TelemetrySettingsView.PendingDelivery, CoLocalEngineLibrary.PendingTelemetryEnqueue, CoIssueLibrary.StopAsync());
        var preferences = Task.WhenAll(_telemetryPreferenceSave, TelemetrySettingsView.PendingPreferenceSave);
        var cleanup = DisposeTelemetryAsync(_telemetryLifetime, _telemetryCoordinator, deliveries);
        // Explicit consent decisions persist even if closing cancels network and presentation work.
        _telemetryShutdown = Task.WhenAll(ObserveTelemetryShutdownAsync(preferences), AwaitTelemetryShutdownAsync(cleanup));
    }

    private bool WaitForTelemetryOnClose()
    {
        if (_telemetryShutdown is not { IsCompleted: false } pending) return false;
        if (!_telemetryCloseScheduled)
        {
            if (!_telemetryPreferenceSave.IsCompleted || !TelemetrySettingsView.PendingPreferenceSave.IsCompleted)
                StatusText.Text = "正在保存反馈设置，完成后关闭。";
            _telemetryCloseScheduled = true;
            _ = CloseAfterTelemetryAsync(pending);
        }
        return true;
    }

    private async Task CloseAfterTelemetryAsync(Task pending)
    {
        await pending;
        if (!Dispatcher.HasShutdownStarted) _ = Dispatcher.BeginInvoke(new Action(Close));
    }

    private static async Task DisposeTelemetryAsync(CancellationTokenSource lifetime, TelemetryCoordinator? coordinator, Task deliveries)
    {
        using (lifetime)
        {
            Task cancel = lifetime.CancelAsync();
            await Task.WhenAll(cancel, coordinator?.DisposeAsync().AsTask() ?? Task.CompletedTask, deliveries).ConfigureAwait(false);
        }
    }

    private static async Task AwaitTelemetryShutdownAsync(Task cleanup)
    {
        try { await cleanup.WaitAsync(TimeSpan.FromMilliseconds(750)).ConfigureAwait(false); }
        catch (TimeoutException) { _ = ObserveTelemetryShutdownAsync(cleanup); }
        catch (Exception error) when (DesktopTelemetry.IsOperationError(error) || error is AggregateException) { }
    }

    private static async Task ObserveTelemetryShutdownAsync(Task cleanup)
    {
        try { await cleanup.ConfigureAwait(false); }
        catch (Exception error) when (DesktopTelemetry.IsOperationError(error) || error is AggregateException) { }
    }
}
