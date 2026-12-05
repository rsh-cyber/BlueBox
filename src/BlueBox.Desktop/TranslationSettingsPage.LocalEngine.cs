using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BlueBox.Core;
using Microsoft.Win32;

namespace BlueBox.Desktop;

public partial class TranslationSettingsPage
{
    private static readonly (SolidColorBrush Background, SolidColorBrush Foreground) ReadyBadge =
        (FrozenBrush(0xE8F5EB), FrozenBrush(0x235B3B));
    private static readonly (SolidColorBrush Background, SolidColorBrush Foreground) DownloadBadge =
        (FrozenBrush(0xE8F0FE), FrozenBrush(0x1E55B3));
    private static readonly (SolidColorBrush Background, SolidColorBrush Foreground) ImportedBadge =
        (FrozenBrush(0xEBF2FF), FrozenBrush(0x255BB2));
    private static readonly (SolidColorBrush Background, SolidColorBrush Foreground) MissingBadge =
        (FrozenBrush(0xFDECEA), FrozenBrush(0x9C3A2B));
    private static readonly (SolidColorBrush Background, SolidColorBrush Foreground) PartialBadge =
        (FrozenBrush(0xFEF3DC), FrozenBrush(0x8C5305));
    private static readonly (SolidColorBrush Background, SolidColorBrush Foreground) IdleBadge =
        (FrozenBrush(0xEEF2F7), FrozenBrush(0x5A6B82));

    private static SolidColorBrush FrozenBrush(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    private LocalTranslationCatalog? _localCatalog;
    private LocalLlamaServerManager? _localManager;
    private IReadOnlyList<LocalModelEntry> _installedLocalModels = [];
    private readonly List<LocalModelEntry> _downloadQueue = [];
    private Task? _activeLocalTask;
    private CancellationTokenSource? _localDownloadCts;
    private CancellationTokenSource? _localStartCts;
    private CancellationTokenSource? _localProbeCts;
    private string? _downloadingModelId;
    private string? _localNotice;
    private long _localNoticeRevision;
    private bool _downloadOnly;
    private bool _localEngineClosing;

    internal bool HasActiveLocalOperations => _activeLocalTask is { IsCompleted: false };
    internal string? LocalDownloadStatus { get; private set; }
    internal event EventHandler<string?>? LocalDownloadStatusChanged;

    internal Func<LocalTranslationCatalog, LocalModelEntry, bool, Action<LocalDownloadProgress>, CancellationToken, Task>
        DownloadLocalModelAsync { get; set; } = DownloadModelAsync;

    internal void BindLocalEngine(LocalTranslationCatalog catalog, LocalLlamaServerManager manager)
    {
        if (_localEngineClosing) return;
        if (_localManager != null) _localManager.StatusChanged -= LocalManagerStatusChanged;
        _localCatalog = catalog;
        _localManager = manager;
        _localManager.StatusChanged += LocalManagerStatusChanged;
        RefreshLocalEngineUi();
    }

    internal async Task CancelAndWaitLocalOperationsAsync()
    {
        _localEngineClosing = true;
        var active = _activeLocalTask;
        try
        {
            CancelPendingRequests();
            _localDownloadCts?.Cancel();
            _localStartCts?.Cancel();
            _localProbeCts?.Cancel();
        }
        finally
        {
            if (active != null)
            {
                try { await active; }
                catch (OperationCanceledException) when (_localEngineClosing) { }
            }
        }
    }

    internal void UnbindLocalEngine()
    {
        _localEngineClosing = true;
        if (_localManager != null) _localManager.StatusChanged -= LocalManagerStatusChanged;
        _localManager = null;
        _localCatalog = null;
        _installedLocalModels = [];
    }

    private void LocalManagerStatusChanged(object? sender, LocalServerStatus status)
    {
        long noticeRevision = Interlocked.Read(ref _localNoticeRevision);
        void ApplyStatus()
        {
            if (_localManager is not { } manager || !ReferenceEquals(manager, sender) || _localEngineClosing) return;
            if (status.IsRunning && ReferenceEquals(manager.CurrentStatus, status) && noticeRevision == _localNoticeRevision)
                SetLocalNotice(null);
            RefreshLocalEngineUi();
        }
        if (Dispatcher.CheckAccess()) ApplyStatus();
        else _ = Dispatcher.InvokeAsync(ApplyStatus, DispatcherPriority.Background);
    }

    private void SetLocalNotice(string? notice)
    {
        _localNotice = notice;
        Interlocked.Increment(ref _localNoticeRevision);
    }

    private void RefreshLocalEngineUi()
    {
        if (_localCatalog is not { } catalog || _localManager is not { } manager) return;

        bool bundled = catalog.IsEngineBundled;
        LocalEnginePresenceLabel.Text = bundled
            ? "内置引擎：llama-server.exe 已就绪（Vulkan GPU / CPU 自动切换）"
            : $"未检测到内置引擎（缺少 {catalog.EngineExecutablePath}）";
        LocalEnginePresenceLabel.Foreground = bundled ? ReadyBadge.Foreground : MissingBadge.Foreground;

        var status = manager.CurrentStatus;
        bool idle = !HasActiveLocalOperations && !_localEngineClosing;
        bool canQueue = !_localEngineClosing && _localDownloadCts is { IsCancellationRequested: false };
        LocalEngineStatusLabel.Text = "运行状态：" + (_localNotice ?? status.Message);
        LocalStopEngineButton.IsEnabled = status.IsRunning && idle;
        LocalCheckEngineButton.IsEnabled = bundled && idle;
        LocalImportGgufButton.IsEnabled = idle;
        LocalMirrorSourceBox.IsEnabled = !_localEngineClosing && _localDownloadCts is null;
        LocalPauseDownloadButton.IsEnabled = canQueue;

        var rows = new List<LocalModelRow>();
        var installed = new List<LocalModelEntry>();
        foreach (var entry in catalog.GetAllModels())
        {
            bool downloaded = catalog.IsDownloaded(entry);
            if (downloaded) installed.Add(entry);
            long partialBytes = catalog.GetPartialBytes(entry);
            bool isRunningThis = status.IsRunning && string.Equals(status.ModelId, entry.Id, StringComparison.OrdinalIgnoreCase);
            bool isDownloadingThis = string.Equals(_downloadingModelId, entry.Id, StringComparison.OrdinalIgnoreCase);
            bool isQueued = _downloadQueue.Any(model => model.Id == entry.Id);

            string badge;
            Brush badgeBg;
            Brush badgeFg;
            if (isRunningThis)
            {
                badge = "运行中";
                (badgeBg, badgeFg) = ReadyBadge;
            }
            else if (isDownloadingThis || isQueued)
            {
                badge = isDownloadingThis ? "下载中" : "排队中";
                (badgeBg, badgeFg) = DownloadBadge;
            }
            else if (!entry.IsBuiltIn)
            {
                badge = downloaded ? "已导入" : "文件缺失";
                (badgeBg, badgeFg) = downloaded ? ImportedBadge : MissingBadge;
            }
            else if (downloaded)
            {
                badge = "已下载";
                (badgeBg, badgeFg) = ReadyBadge;
            }
            else if (partialBytes > 0)
            {
                badge = "可续传";
                (badgeBg, badgeFg) = PartialBadge;
            }
            else
            {
                badge = "未下载";
                (badgeBg, badgeFg) = IdleBadge;
            }

            string primaryLabel = isRunningThis ? "已启用" :
                isDownloadingThis ? "下载中" :
                isQueued ? "移出队列" :
                canQueue && entry.IsBuiltIn && !downloaded ? "加入下载队列" :
                downloaded ? "启动并启用" :
                partialBytes > 0 ? "继续下载并启用" : "下载并启用";

            bool canPrimary = !isRunningThis && (canQueue
                ? isQueued || (entry.IsBuiltIn && !downloaded && !isDownloadingThis)
                : idle && (entry.IsBuiltIn || downloaded) && (!downloaded || bundled));
            bool canRemove = idle && !isRunningThis && (!entry.IsBuiltIn || downloaded || partialBytes > 0);
            string removeLabel = entry.IsBuiltIn ? "删除" : "移除";

            string sizeSummary = entry.ExpectedBytes > 0
                ? $"大小约 {FormatBytes(entry.ExpectedBytes)}" +
                  (partialBytes > 0 && !downloaded ? $" · 已下载断点 {FormatBytes(partialBytes)}" : "") +
                  $" · 推荐模板：{entry.RecommendedPromptPreset}"
                : $"推荐模板：{entry.RecommendedPromptPreset}";

            rows.Add(new LocalModelRow(
                entry.Id,
                entry.DisplayName,
                entry.Description,
                sizeSummary,
                badge,
                badgeBg,
                badgeFg,
                primaryLabel,
                canPrimary,
                removeLabel,
                canRemove ? Visibility.Visible : Visibility.Collapsed,
                canRemove));
        }

        LocalModelList.ItemsSource = rows;
        _installedLocalModels = installed;
        RefreshLocalProviderLinkage();
    }

    private void CheckLocalEngine(object sender, RoutedEventArgs e)
    {
        if (_localEngineClosing || HasActiveLocalOperations ||
            _localCatalog is not { IsEngineBundled: true } catalog || _localManager is not { } manager)
            return;
        BeginLocalOperation(async () =>
        {
            using var cancellation = new CancellationTokenSource();
            _localProbeCts = cancellation;
            try
            {
                SetLocalNotice("正在检测引擎与显卡…");
                RefreshLocalEngineUi();
                var result = await manager.ProbeEngineAsync(catalog, cancellation.Token);
                SetLocalNotice(result.Summary + (result.Success && _installedLocalModels.Count == 0
                    ? " 下载或导入任意 GGUF 模型后即可离线翻译。"
                    : ""));
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                SetLocalNotice("已取消引擎自检。");
            }
            finally { _localProbeCts = null; }
        });
    }

    private string LocalProviderHint()
    {
        if (_localManager == null || _localCatalog is not { IsEngineBundled: true })
            return "未检测到蓝匣内置 llama-server.exe，可手动填写外部自建 llama-server 地址。";
        if (RunningLocalServer is { } running)
            return $"蓝匣内置离线引擎运行中（{running.ModelDisplayName} · {running.AccelerationMode} · {running.BaseUrl}），可直接点击「测试连接」验证。";
        if (_installedLocalModels.Count > 0)
            return $"蓝匣内置离线引擎已就绪（本地已有 {_installedLocalModels.Count} 个 GGUF 模型，待按需启动）。选择本地模型后点「测试连接」或开始翻译将自动拉起引擎，也可手动填写外部 llama-server 地址。";
        return "蓝匣内置 llama-server.exe 已就绪，但尚未下载或导入 GGUF 模型。请先在上方下载或导入模型，或点「检测引擎与显卡」自检，也可手动填写外部 llama-server 地址。";
    }

    private LocalServerStatus? RunningLocalServer =>
        _localManager?.CurrentStatus is { IsRunning: true, BaseUrl.Length: > 0, ModelId.Length: > 0 } status ? status : null;

    private Task<LocalServerStatus> StartLocalEngineForEndpointAsync(LocalTranslationCatalog catalog, LocalLlamaServerManager manager,
        LocalModelEntry entry, CancellationToken token)
    {
        SetLocalNotice(null);
        var operation = StartAsync();
        _activeLocalTask = operation;
        return operation;

        async Task<LocalServerStatus> StartAsync()
        {
            // Register the startup before yielding control so window closing can await the manager.
            await Dispatcher.Yield();
            try
            {
                token.ThrowIfCancellationRequested();
                RefreshLocalEngineUi();
                return await Task.Run(() => manager.StartAsync(catalog, entry, token));
            }
            finally
            {
                _activeLocalTask = null;
                RefreshLocalEngineUi();
            }
        }
    }

    private void LocalModelPrimaryAction(object sender, RoutedEventArgs e)
    {
        if (_localEngineClosing || _localCatalog is not { } catalog || _localManager is not { } manager || _store is null) return;
        if (sender is not Button { Tag: string modelId } || catalog.FindById(modelId) is not { } entry) return;

        bool downloaded = catalog.IsDownloaded(entry);
        if (_localDownloadCts is { IsCancellationRequested: false })
        {
            int queued = _downloadQueue.FindIndex(model => model.Id == entry.Id);
            if (queued >= 0)
            {
                _downloadQueue.RemoveAt(queued);
            }
            else if (entry.IsBuiltIn && !downloaded && _downloadingModelId != entry.Id)
            {
                _downloadQueue.Add(entry);
                _downloadOnly = true;
            }
            else return;
            RefreshLocalEngineUi();
            return;
        }

        if (HasActiveLocalOperations) return;
        if (downloaded)
        {
            BeginLocalOperation(() => StartLocalModelAsync(catalog, manager, entry));
        }
        else if (entry.IsBuiltIn)
        {
            BeginLocalOperation(() => DownloadModelsAsync(catalog, manager, entry));
        }
        else
        {
            SetLocalNotice("自定义模型文件不存在，请重新导入。");
            RefreshLocalEngineUi();
        }
    }

    private void BeginLocalOperation(Func<Task> operation)
    {
        SetLocalNotice(null);
        _activeLocalTask = RunLocalOperationAsync(operation);
    }

    private async Task RunLocalOperationAsync(Func<Task> operation)
    {
        // Publish the tracked task before any UI refresh or manager callback can re-enter the page.
        await System.Windows.Threading.Dispatcher.Yield();
        try
        {
            if (_localEngineClosing) return;
            RefreshLocalEngineUi();
            await operation();
        }
        catch (Exception error)
        {
            SetLocalNotice(error.Message);
        }
        finally
        {
            _activeLocalTask = null;
            RefreshLocalEngineUi();
        }
    }

    private async Task DownloadModelsAsync(LocalTranslationCatalog catalog, LocalLlamaServerManager manager, LocalModelEntry entry)
    {
        bool preferDomestic = (LocalMirrorSourceBox.SelectedValue as string) != "official";
        using var cancellation = new CancellationTokenSource();
        _localDownloadCts = cancellation;
        _downloadOnly = false;
        LocalDownloadPanel.Visibility = Visibility.Visible;
        int completed = 0;
        LocalModelEntry current = entry;
        try
        {
            while (true)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                LocalModelEntry model = current;
                _downloadingModelId = model.Id;
                LocalDownloadProgressBar.Value = 0;
                LocalDownloadStatusLabel.Text = $"准备下载 {model.DisplayName}…";
                SetLocalDownloadStatus($"后台下载 {model.DisplayName}：准备连接…");
                RefreshLocalEngineUi();

                if (!catalog.IsDownloaded(model))
                    await DownloadLocalModelAsync(catalog, model, preferDomestic,
                        progress => ReportLocalDownloadProgress(model, cancellation, progress), cancellation.Token);
                completed++;

                cancellation.Token.ThrowIfCancellationRequested();
                if (_downloadQueue.Count == 0) break;
                current = _downloadQueue[0];
                _downloadQueue.RemoveAt(0);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            SetLocalNotice("已暂停下载（断点已保留，下次点击可继续下载）。" + ClearedQueueNotice());
            return;
        }
        catch (Exception error)
        {
            SetLocalNotice($"下载 {current.DisplayName} 失败。{error.Message}" + ClearedQueueNotice());
            return;
        }
        finally
        {
            _localDownloadCts = null;
            _downloadingModelId = null;
            _downloadQueue.Clear();
            LocalDownloadPanel.Visibility = Visibility.Collapsed;
            SetLocalDownloadStatus(null);
        }

        if (_downloadOnly)
            SetLocalNotice($"下载队列已完成，共处理 {completed} 个模型，可按需启动。");
        else if (!_localEngineClosing)
            await StartLocalModelAsync(catalog, manager, entry);
    }

    private string ClearedQueueNotice() => _downloadQueue.Count == 0 ? "" : " 下载队列已清空。";

    private static async Task DownloadModelAsync(LocalTranslationCatalog catalog, LocalModelEntry entry,
        bool preferDomestic, Action<LocalDownloadProgress> progress, CancellationToken token)
    {
        using var downloader = new LocalModelDownloader();
        await downloader.DownloadAsync(catalog, entry, preferDomestic, progress, token).ConfigureAwait(false);
    }

    private void ReportLocalDownloadProgress(LocalModelEntry entry, CancellationTokenSource cancellation, LocalDownloadProgress progress)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(_localDownloadCts, cancellation) || cancellation.IsCancellationRequested ||
                _downloadingModelId != entry.Id || _localEngineClosing) return;

            double pct = progress.TotalBytes > 0
                ? Math.Clamp((double)progress.DownloadedBytes / progress.TotalBytes * 100.0, 0, 100)
                : 0;
            LocalDownloadProgressBar.Value = pct * 10.0;
            string speed = progress.BytesPerSecond > 0 ? $" · {FormatBytes((long)progress.BytesPerSecond)}/s" : "";
            string bytes = FormatBytes(progress.DownloadedBytes);
            string amount = progress.TotalBytes > 0 ? $"{pct:F1}% ({bytes} / {FormatBytes(progress.TotalBytes)})" : bytes;
            LocalDownloadStatusLabel.Text = $"{progress.Stage} {amount}{speed}";
            string background = progress.TotalBytes > 0 ? $"{pct:F1}%" : bytes;
            string detail = speed.Length > 0 ? speed : $" · {progress.Stage}";
            SetLocalDownloadStatus($"后台下载 {entry.DisplayName}：{background}{detail}");
        }, DispatcherPriority.Background);
    }

    private void SetLocalDownloadStatus(string? status)
    {
        if (LocalDownloadStatus == status) return;
        LocalDownloadStatus = status;
        LocalDownloadStatusChanged?.Invoke(this, status);
    }

    private async Task StartLocalModelAsync(LocalTranslationCatalog catalog, LocalLlamaServerManager manager, LocalModelEntry entry)
    {
        if (!catalog.IsEngineBundled)
        {
            SetLocalNotice($"模型已就绪，但未找到内置 {LocalTranslationCatalog.EngineExecutableName}。");
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _localStartCts = cancellation;
        try
        {
            var status = await Task.Run(() => manager.StartAsync(catalog, entry, cancellation.Token));
            cancellation.Token.ThrowIfCancellationRequested();
            ApplyManagedLocalModelToSettings(entry, status);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            SetLocalNotice("已取消启动本地引擎。");
        }
        finally { _localStartCts = null; }
    }

    private void ApplyManagedLocalModelToSettings(LocalModelEntry entry, LocalServerStatus status)
    {
        if (_store is null || string.IsNullOrEmpty(status.BaseUrl)) return;
        var current = _store.Load();
        var updated = current with
        {
            PresetId = "llama-server",
            BaseUrl = status.BaseUrl,
            Model = entry.Id,
            LocalModelId = entry.Id,
            PromptPreset = entry.RecommendedPromptPreset,
        };
        _savedSettings = _store.Save(updated);

        _loadingForm = true;
        try
        {
            TranslationPresetBox.SelectedValue = _savedSettings.PresetId;
            UseRunningLocalEndpoint(status);
            TranslationPromptPresetBox.SelectedValue = _savedSettings.PromptPreset;
        }
        finally
        {
            _loadingForm = false;
        }
        InvalidateEndpointResponse();
        UpdateProviderFields();
        UpdateApiKeyControls();
        UpdatePromptFields();
        TranslationSaveStatusLabel.Text = $"已自动启用本地离线模型：{entry.DisplayName}。";
        SettingsSaved?.Invoke(this, EventArgs.Empty);
    }

    private void PauseLocalDownload(object sender, RoutedEventArgs e)
    {
        if (_localEngineClosing || _localDownloadCts is not { IsCancellationRequested: false } cancellation) return;
        cancellation.Cancel();
        RefreshLocalEngineUi();
    }

    private void StopLocalEngine(object sender, RoutedEventArgs e)
    {
        if (_localEngineClosing || HasActiveLocalOperations || _localManager is not { } manager) return;
        BeginLocalOperation(() => Task.Run(manager.StopAsync));
    }

    private void ImportLocalGguf(object sender, RoutedEventArgs e)
    {
        if (_localEngineClosing || HasActiveLocalOperations || _localCatalog is null) return;
        try
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择本地 GGUF 模型文件",
                Filter = "GGUF 模型文件|*.gguf|所有文件|*.*",
                CheckFileExists = true,
            };
            var owner = Window.GetWindow(this);
            if ((owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true)
                ImportLocalGgufFile(dialog.FileName);
        }
        catch (Exception error)
        {
            SetLocalNotice(error.Message);
            RefreshLocalEngineUi();
        }
    }

    private void ImportLocalGgufFile(string filePath)
    {
        if (_localEngineClosing || HasActiveLocalOperations || _localCatalog is not { } catalog) return;
        try
        {
            var imported = catalog.ImportCustomModel(filePath);
            SetLocalNotice($"已导入本地模型「{imported.DisplayName}」，点击「启动并启用」即可装载。");
        }
        catch (Exception error)
        {
            SetLocalNotice(error.Message);
        }
        RefreshLocalEngineUi();
    }

    private void OpenLocalModelsFolder(object sender, RoutedEventArgs e)
    {
        if (_localEngineClosing || _localCatalog is not { } catalog) return;
        try
        {
            Directory.CreateDirectory(catalog.ModelsDirectory);
            using var process = Process.Start(new ProcessStartInfo(catalog.ModelsDirectory) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            SetLocalNotice(error.Message);
            RefreshLocalEngineUi();
        }
    }

    private void LocalModelRemoveAction(object sender, RoutedEventArgs e)
    {
        if (_localEngineClosing || HasActiveLocalOperations || _localCatalog is not { } catalog) return;
        if (sender is not Button { Tag: string modelId } || catalog.FindById(modelId) is not { } entry) return;
        if (_localManager?.CurrentStatus is { IsRunning: true } status && status.ModelId == entry.Id) return;
        try
        {
            catalog.RemoveOrDeleteModel(entry);
            ClearRemovedModelEndpoint(entry.Id);
            SetLocalNotice(entry.IsBuiltIn
                ? $"已删除模型文件 {entry.FileName}。"
                : $"已从列表移除自定义模型「{entry.DisplayName}」（原文件未删除）。");
        }
        catch (Exception error)
        {
            SetLocalNotice(error.Message);
        }
        RefreshLocalEngineUi();
    }

    private void ClearRemovedModelEndpoint(string modelId)
    {
        if (_store is null) return;
        var previous = _savedSettings;
        _savedSettings = _store.ClearRemovedLocalModelEndpoint(modelId);
        if (_savedSettings.PresetId != LocalEnginePreset ||
            !string.Equals(_savedSettings.LocalModelId, modelId, StringComparison.OrdinalIgnoreCase))
            return;

        if (SelectedPresetId == LocalEnginePreset && !_endpointEditedManually &&
            string.Equals(TranslationModelBox.Text.Trim(), modelId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(TranslationBaseUrlBox.Text.Trim(), previous.BaseUrl, StringComparison.OrdinalIgnoreCase))
        {
            _loadingForm = true;
            try { TranslationBaseUrlBox.Clear(); }
            finally { _loadingForm = false; }
            InvalidateEndpointResponse();
            UpdateApiKeyControls();
        }
        SettingsSaved?.Invoke(this, EventArgs.Empty);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }

    private sealed record LocalModelRow(
        string Id,
        string DisplayName,
        string Description,
        string SizeSummary,
        string StatusBadge,
        Brush BadgeBackground,
        Brush BadgeForeground,
        string PrimaryActionLabel,
        bool CanPrimaryAction,
        string RemoveActionLabel,
        Visibility RemoveVisibility,
        bool CanRemoveAction);
}
