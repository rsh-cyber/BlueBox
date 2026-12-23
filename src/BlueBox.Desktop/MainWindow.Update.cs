using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private readonly string _appUpdateRoot;
    private CancellationTokenSource? _appUpdateCancellation;
    private AppUpdateCheckResult? _appUpdateOffer;
    private PreparedAppUpdate? _preparedAppUpdate;
    private bool _appUpdateStartupStarted;

    internal Func<AppUpdateService> CreateAppUpdateService { get; set; } = static () => new();
    internal Func<bool>? ConfirmAppUpdateRestart { get; set; }

    private void InitializeAppUpdateUi()
    {
        string version = AppUpdateService.CurrentVersion;
        bool isSnapshot = version.Contains("-snapshot", StringComparison.OrdinalIgnoreCase);
        string channel = isSnapshot ? "快照版" : version.Contains('-') ? "预发布" : "正式版";
        Title = $"蓝匣 · Gal 资源工坊  |  {version}";
        SidebarVersionText.Text = $"{version}  /  {channel}";
        FooterVersionText.Text = $"BLUEBOX / {version}";
        UpdateCurrentVersionText.Text = isSnapshot ? $"当前版本 {version}（快照版 · 实验性构建，可能不稳定）" : $"当前版本 {version}";
        UpdateAutoCheckBox.IsChecked = _settings.AutoCheckUpdates;
        UpdateDomesticMirrorBox.IsChecked = _settings.PreferDomesticUpdateMirror;
        UpdateAllowPrereleaseBox.IsChecked = _settings.AllowPrereleaseUpdates;
        UpdateMirrorPrefixBox.Text = _settings.UpdateMirrorPrefix;
        ValidateAppUpdateMirror();
        RefreshAppUpdateControls();
    }

    internal async Task StartAppUpdateStartupAsync(string? startupError = null)
    {
        if (_renderMode || _closeRequested || _appUpdateStartupStarted) return;
        _appUpdateStartupStarted = true;

        if (BlindRoundPaths.Current == null && Directory.Exists(_appUpdateRoot))
        {
            try { PluginInstaller.RecoverPendingTransaction(_appUpdateRoot); }
            catch (Exception error) when (IsAppUpdateError(error)) { }
        }

        try
        {
            if (PortableUpdateApplier.ConsumeLastUpdateResult(_appUpdateRoot) is { } result)
            {
                UpdateLastResultText.Text = result.Success ? $"已更新到 {result.ToVersion}。{result.Message}"
                    : result.RolledBack ? $"更新失败，原有文件已恢复。{result.Message}" : $"更新未完成。{result.Message}";
                UpdateLastResultText.Visibility = Visibility.Visible;
                StatusText.Text = UpdateLastResultText.Text;
                UpdateStatusText.Text = UpdateLastResultText.Text;
            }
        }
        catch (Exception error) when (IsAppUpdateError(error))
        {
            startupError ??= "无法读取上次更新结果。" + error.Message;
        }

        if (startupError != null)
        {
            UpdateLastResultText.Text = UpdateStatusText.Text = StatusText.Text = startupError;
            UpdateLastResultText.Visibility = Visibility.Visible;
            return;
        }
        if (_settings.AutoCheckUpdates) await CheckAppUpdateAsync(silent: true);
    }

    private void AppUpdateMirrorChanged(object sender, TextChangedEventArgs e) => ValidateAppUpdateMirror();

    private void ValidateAppUpdateMirror()
    {
        if (UpdateSavePrefsButton is null || UpdateMirrorValidationText is null) return;
        string errorText = "";
        try { _ = AppUpdateService.NormalizeMirrorPrefix(UpdateMirrorPrefixBox.Text); }
        catch (ArgumentException) { errorText = "请输入不含凭据、查询参数或片段的 HTTPS 前缀。"; }
        UpdateMirrorValidationText.Text = errorText;
        UpdateMirrorValidationText.Visibility = errorText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSavePrefsButton.IsEnabled = errorText.Length == 0 && !_closeRequested;
    }

    private void SaveAppUpdatePreferences(object sender, RoutedEventArgs e)
    {
        if (_closeRequested || !UpdateSavePrefsButton.IsEnabled) return;
        try
        {
            var saved = _settingsStore.UpdateAppUpdatePreferences(UpdateAutoCheckBox.IsChecked == true,
                UpdateDomesticMirrorBox.IsChecked == true, UpdateMirrorPrefixBox.Text,
                allowPrereleaseUpdates: UpdateAllowPrereleaseBox.IsChecked == true);
            CopyAppUpdatePreferences(saved);
            UpdateMirrorPrefixBox.Text = saved.UpdateMirrorPrefix;
            UpdateStatusText.Text = "已保存更新设置。";
        }
        catch (Exception error) when (IsAppUpdateError(error)) { UpdateStatusText.Text = "保存更新设置失败。" + error.Message; }
    }

    private void CopyAppUpdatePreferences(UserSettings snapshot)
    {
        _settings.AutoCheckUpdates = snapshot.AutoCheckUpdates;
        _settings.PreferDomesticUpdateMirror = snapshot.PreferDomesticUpdateMirror;
        _settings.AllowPrereleaseUpdates = snapshot.AllowPrereleaseUpdates;
        _settings.UpdateMirrorPrefix = snapshot.UpdateMirrorPrefix;
        _settings.SkippedUpdateVersion = snapshot.SkippedUpdateVersion;
        _settings.LastAnnouncedUpdateDate = snapshot.LastAnnouncedUpdateDate;
        _settings.LastAnnouncedUpdateVersion = snapshot.LastAnnouncedUpdateVersion;
    }

    private void OpenAppUpdateReleasePage(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(AppUpdateService.DefaultReleasePageUrl) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (IsAppUpdateError(error)) { UpdateStatusText.Text = "无法打开发布页。" + error.Message; }
    }

    private async void CheckAppUpdate(object sender, RoutedEventArgs e) => await CheckAppUpdateAsync(silent: false);

    private async Task CheckAppUpdateAsync(bool silent)
    {
        if (_closeRequested || _appUpdateCancellation != null) return;
        _appUpdateOffer = null;
        _preparedAppUpdate = null;
        await RunAppUpdateOperationAsync("正在检查更新…", async token =>
        {
            using var service = CreateAppUpdateService();
            var result = await service.CheckForUpdatesAsync(_settings.PreferDomesticUpdateMirror, _settings.UpdateMirrorPrefix,
                allowPrerelease: _settings.AllowPrereleaseUpdates, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            UpdateStatusText.Text = result.Message;
            if (result is not { Status: AppUpdateCheckStatus.UpdateAvailable, Manifest: { } manifest, SelectedPackage: not null }) return;

            if (_settings.SkippedUpdateVersion == manifest.Version)
            {
                UpdateStatusText.Text = $"已忽略 {manifest.Version}。";
                return;
            }
            _appUpdateOffer = result;
            if (silent && await Task.Run(() =>
                    _settingsStore.TryRecordAppUpdateAnnouncement(manifest.Version, DateOnly.FromDateTime(DateTime.Today)), token) &&
                !token.IsCancellationRequested)
                StatusText.Text = $"发现蓝匣新版本 {manifest.Version} · 可在「设置 → 软件更新」查看更新。";
        });
    }

    private void SkipAppUpdate(object sender, RoutedEventArgs e)
    {
        if (_closeRequested || _appUpdateCancellation != null || _appUpdateOffer?.Manifest is not { } manifest) return;
        try
        {
            CopyAppUpdatePreferences(_settingsStore.UpdateAppUpdatePreferences(skippedUpdateVersion: manifest.Version));
            _appUpdateOffer = null;
            _preparedAppUpdate = null;
            UpdateStatusText.Text = $"已忽略 {manifest.Version}。";
            RefreshAppUpdateControls();
        }
        catch (Exception error) when (IsAppUpdateError(error)) { UpdateStatusText.Text = "无法保存忽略版本。" + error.Message; }
    }

    private async void InstallAppUpdate(object sender, RoutedEventArgs e)
    {
        if (_closeRequested || _appUpdateCancellation != null ||
            _appUpdateOffer is not { Manifest: { } manifest, SelectedPackage: { } package } offer) return;
        // A background co-task may keep running while a package downloads. No installer
        // handoff or restart is allowed until the final check below also sees a quiet host.
        if (_preparedAppUpdate == null && AppUpdateDownloadBlocked()) return;

        if (_preparedAppUpdate == null)
        {
            await RunAppUpdateOperationAsync("正在下载并验证更新包…", async token =>
            {
                var progress = new Progress<AppUpdateProgress>(value => ShowAppUpdateProgress(value, token));
                using var service = CreateAppUpdateService();
                string zip = await service.DownloadPackageAsync(offer, _appUpdateRoot, _settings.PreferDomesticUpdateMirror,
                    _settings.UpdateMirrorPrefix, progress, token);
                token.ThrowIfCancellationRequested();
                var prepared = await Task.Run(() => PortableUpdateApplier.PrepareUpdateAsync(_appUpdateRoot, zip, manifest,
                    package, progress, token), token);
                token.ThrowIfCancellationRequested();
                _preparedAppUpdate = prepared;
                UpdateStatusText.Text = $"{manifest.Version} 已校验并准备完成。";
            });
        }
        if (_closeRequested || _preparedAppUpdate is not { } update || AppUpdateRestartBlocked()) return;

        bool restart = ConfirmAppUpdateRestart?.Invoke() ?? MessageBox.Show(this,
            $"重启蓝匣并安装 {manifest.Version}？", "软件更新", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes;
        if (!restart || _closeRequested || AppUpdateRestartBlocked()) return;

        bool apply = false;
        await RunAppUpdateOperationAsync("正在等待更新程序接手…", async token =>
        {
            var command = PortableUpdateApplier.StageInstallAndCreateRunner(update, Environment.ProcessId,
                AppUpdateService.CurrentVersion, waitForApproval: true);
            using var runner = Process.Start(command) ?? throw new InvalidOperationException("无法启动更新程序。");
            using var approval = runner.StandardInput;
            using var output = runner.StandardOutput;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            string? ready;
            try { ready = await output.ReadLineAsync(deadline.Token).AsTask().WaitAsync(deadline.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("更新程序接手超时。蓝匣保持打开，可再次尝试安装。");
            }
            if (ready != "BLUEBOX_UPDATE_READY")
                throw new InvalidOperationException("更新程序未能接管安装。请确认没有其他蓝匣正在更新，再重试。");
            token.ThrowIfCancellationRequested();
            if (_closeRequested || AppUpdateRestartBlocked()) return;
            approval.WriteLine("BLUEBOX_UPDATE_APPLY");
            approval.Flush();
            apply = true;
        });
        if (apply && !_closeRequested) Close();
    }

    private bool AppUpdateRestartBlocked()
    {
        if (AppUpdateDownloadBlocked()) return true;
        if (!CoTaskRestartBusy()) return false;
        UpdateStatusText.Text = "更新已准备好。请等待共解任务结束，或取消未授权的任务后再重启安装。";
        return true;
    }

    private bool AppUpdateDownloadBlocked()
    {
        if (!_busy && _auxOperation == null && _videoSaveCancellation == null && !TranslationSettingsView.HasActiveLocalOperations &&
            _portraitBatchWindow?.HasActiveExport != true) return false;
        UpdateStatusText.Text = "请等待提取、辅助翻译、本地模型、批量立绘或视频保存任务结束后再安装更新。";
        return true;
    }

    private async Task RunAppUpdateOperationAsync(string status, Func<CancellationToken, Task> run)
    {
        using var request = new CancellationTokenSource();
        _appUpdateCancellation = request;
        UpdateProgressText.Text = status;
        UpdateProgressBar.IsIndeterminate = true;
        UpdateStatusText.Text = status;
        RefreshAppUpdateControls();
        try { await run(request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
            if (!_closeRequested) UpdateStatusText.Text = "已取消更新操作。";
        }
        catch (Exception error) when (IsAppUpdateError(error))
        {
            if (!_closeRequested) UpdateStatusText.Text = "更新操作失败。" + error.Message;
        }
        finally
        {
            _appUpdateCancellation = null;
            RefreshAppUpdateControls();
            if (_closeRequested) _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    private void ShowAppUpdateProgress(AppUpdateProgress value, CancellationToken token)
    {
        if (_closeRequested || token.IsCancellationRequested || _appUpdateCancellation?.Token != token) return;
        UpdateProgressBar.IsIndeterminate = value.Total <= 0;
        if (value.Total > 0) UpdateProgressBar.Value = Math.Clamp((double)value.Current * 100 / value.Total, 0, 100);
        UpdateProgressText.Text = value.Total > 0 ? $"{value.Stage} · {value.Current:N0} / {value.Total:N0}" : value.Stage;
    }

    private void RefreshAppUpdateControls()
    {
        bool running = _appUpdateCancellation != null;
        var offer = _appUpdateOffer;
        bool available = offer is { Manifest: not null, SelectedPackage: not null };
        UpdateCheckButton.IsEnabled = !running && !_closeRequested;
        UpdateOfferPanel.Visibility = UpdateInstallButton.Visibility = UpdateSkipVersionButton.Visibility = available
            ? Visibility.Visible : Visibility.Collapsed;
        UpdateInstallButton.IsEnabled = UpdateSkipVersionButton.IsEnabled = available && !running && !_closeRequested;
        string installAction = _preparedAppUpdate == null ? "下载并安装更新" : "重启并安装更新";
        UpdateInstallButton.Content = installAction;
        AutomationProperties.SetName(UpdateInstallButton, installAction);
        UpdateCancelButton.Visibility = UpdateProgressPanel.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        UpdateCancelButton.IsEnabled = running && !_closeRequested && _appUpdateCancellation?.IsCancellationRequested == false;

        if (offer is { Manifest: { } manifest, SelectedPackage: { } package })
        {
            string kind = package == manifest.PatchPackage ? "更新包" : "完整包";
            UpdatePackageText.Text = $"{manifest.Version} · {kind} · {package.Size:N0} 字节";
            UpdateNotesBox.Text = string.IsNullOrWhiteSpace(manifest.Notes) ? "此版本未附更新日志。" : manifest.Notes;
        }
    }

    private void CancelAppUpdateClick(object sender, RoutedEventArgs e) => CancelAppUpdateOperation();

    private void CancelAppUpdateOperation()
    {
        _appUpdateCancellation?.Cancel();
        UpdateCancelButton.IsEnabled = false;
    }

    private static bool IsAppUpdateError(Exception error) => IsSettingsError(error) || error is InvalidOperationException or ArgumentException or
        FormatException or HttpRequestException or Win32Exception or CryptographicException or JsonException or TimeoutException;
}
