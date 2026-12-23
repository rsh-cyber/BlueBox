using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BlueBox.Core;
using Microsoft.Win32;

namespace BlueBox.Desktop;

public partial class PluginMarketplacePanel : UserControl
{
    private string _installRoot = "";
    private UserSettingsStore? _settingsStore;
    private PluginCatalogManifest? _remoteCatalog;
    private CancellationTokenSource? _operationCts;
    private bool _busy;

    internal Func<PluginCatalogClient> CreateCatalogClient { get; set; } = static () => new();
    internal Func<PluginPackageManifest, bool>? ConfirmRiskConsentOverride { get; set; }
    internal string? PublicKeyPemOverride { get; set; }

    public PluginMarketplacePanel()
    {
        InitializeComponent();
    }

    public void Bind(string installRoot, UserSettingsStore settingsStore)
    {
        _installRoot = installRoot;
        _settingsStore = settingsStore;
        try
        {
            if (BlindRoundPaths.Current == null && Directory.Exists(_installRoot))
                PluginInstaller.RecoverPendingTransaction(_installRoot);
        }
        catch (Exception error) when (IsExpectedError(error))
        {
            PluginStatusText.Text = "插件事务恢复提示：" + error.Message;
        }
        RefreshView();
    }

    public void RefreshView()
    {
        bool blind = BlindRoundPaths.Current != null;
        PluginBlindNotice.Visibility = blind ? Visibility.Visible : Visibility.Collapsed;
        RefreshCatalogButton.IsEnabled = !blind && !_busy && _settingsStore is not null;
        ImportPluginButton.IsEnabled = !blind && !_busy && _settingsStore is not null;
        OpenPluginsFolderButton.IsEnabled = !blind && !_busy && !string.IsNullOrWhiteSpace(_installRoot);
        CancelTransferButton.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        PluginStatusText.Visibility = string.IsNullOrWhiteSpace(PluginStatusText.Text) ? Visibility.Collapsed : Visibility.Visible;

        IReadOnlyList<InstalledPluginInfo> installed = [];
        if (!blind && _settingsStore is not null && !string.IsNullOrWhiteSpace(_installRoot))
        {
            try
            {
                // Always read fresh persisted settings so install/toggle/uninstall updates UI immediately.
                var settings = _settingsStore.Read();
                installed = PluginInstaller.ListInstalled(_installRoot, settings, PublicKeyPemOverride);
            }
            catch (Exception error) when (IsExpectedError(error))
            {
                PluginStatusText.Text = "读取已安装插件列表失败：" + error.Message;
            }
        }

        RenderCards(installed, _remoteCatalog?.Plugins ?? []);
    }

    private void RenderCards(IReadOnlyList<InstalledPluginInfo> installed, IReadOnlyList<PluginCatalogEntry> catalog)
    {
        PluginCardsPanel.Children.Clear();
        var installedById = installed.ToDictionary(p => p.Manifest.Id, StringComparer.OrdinalIgnoreCase);
        var catalogById = catalog.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var allIds = installedById.Keys
            .Concat(catalogById.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (allIds.Length == 0)
        {
            PluginEmptyCard.Visibility = Visibility.Visible;
            PluginCardsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        PluginEmptyCard.Visibility = Visibility.Collapsed;
        PluginCardsPanel.Visibility = Visibility.Visible;
        foreach (string id in allIds)
        {
            installedById.TryGetValue(id, out var local);
            catalogById.TryGetValue(id, out var remote);
            PluginCardsPanel.Children.Add(BuildPluginCard(local, remote));
        }
    }

    private Border BuildPluginCard(InstalledPluginInfo? local, PluginCatalogEntry? remote)
    {
        string id = local?.Manifest.Id ?? remote!.Id;
        string name = remote?.Name ?? local!.Manifest.Name;
        string summary = remote?.Summary ?? local!.Manifest.Summary;
        string version = local?.Manifest.Version ?? remote!.Version;
        string license = remote?.License ?? local!.Manifest.License;
        string? licenseUrl = remote?.LicenseUrl ?? local?.Manifest.LicenseUrl;
        string? sourceOfferUrl = remote?.SourceOfferUrl ?? local?.Manifest.SourceOfferUrl;
        string riskLevel = remote?.RiskLevel ?? local!.Manifest.RiskLevel;
        IReadOnlyList<string> warnings = remote?.RiskWarnings ?? local!.Manifest.RiskWarnings;

        var card = new Border
        {
            Style = (Style)FindResource("Card"),
            Margin = new Thickness(0, 0, 0, 12)
        };
        var body = new StackPanel();

        var header = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        header.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 10, 4),
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(MakeBadge($"v{version}", "#E9F1FF", "#2459B8"));
        if (local is not null && !local.IsOfficial)
            header.Children.Add(MakeBadge("第三方", "#FFF4E5", "#935509"));
        if (!string.IsNullOrWhiteSpace(license))
            header.Children.Add(MakeBadge(license, "#F1F3F6", "#46556B"));
        if (riskLevel != PluginRiskLevels.Standard)
            header.Children.Add(MakeRiskBadge(riskLevel));
        if (local is not null)
        {
            header.Children.Add(MakeStatusBadge(local));
        }
        body.Children.Add(header);

        if (!string.IsNullOrWhiteSpace(summary))
        {
            body.Children.Add(new TextBlock
            {
                Text = summary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 4)
            });
        }
        string authorSegment = !string.IsNullOrWhiteSpace(local?.Manifest.Author) ? $" · 作者：{local!.Manifest.Author}" : "";
        string entrySegment = !string.IsNullOrWhiteSpace(local?.Manifest.Entry) ? $" · 入口：{local!.Manifest.Entry}" : "";
        body.Children.Add(new TextBlock
        {
            Text = $"标识：{id}{authorSegment}{entrySegment} · 兼容蓝匣 {(remote?.MinAppVersion ?? local!.Manifest.MinAppVersion)}+" +
                (remote is not null ? $" · 安装包 {FormatBytes(remote.Package.Bytes)}" : ""),
            Style = (Style)FindResource("MutedText"),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap
        });

        if (local is { State: PluginStates.Failed } failedLocal)
        {
            var diag = failedLocal.Diagnostic ?? PluginDiagnosticsHelper.Create(
                failedLocal.ReasonCode,
                "plugin.state",
                failedLocal.IntegrityError ?? PluginReasonCodes.DefaultMessage(failedLocal.ReasonCode));
            body.Children.Add(BuildDiagnosticBox(failedLocal, diag));
        }

        if (warnings.Count > 0)
        {
            var warningList = new StackPanel { Margin = new Thickness(12, 4, 0, 0) };
            foreach (string w in warnings)
                warningList.Children.Add(new TextBlock { Text = "• " + w, TextWrapping = TextWrapping.Wrap, Style = (Style)FindResource("MutedText"), Margin = new Thickness(0, 2, 0, 0) });
            body.Children.Add(new Expander
            {
                Header = "查看风险提示与使用边界",
                IsExpanded = PluginRiskLevels.RequiresRiskConsent(riskLevel),
                Margin = new Thickness(0, 8, 0, 0),
                Content = warningList
            });
        }

        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        bool hasUpdate = local is not null && remote is not null &&
            AppSemanticVersion.Parse(remote.Version).CompareTo(AppSemanticVersion.Parse(local.Manifest.Version)) > 0;
        if (remote is not null && (local is null || hasUpdate))
        {
            var installBtn = new Button
            {
                Content = hasUpdate ? $"更新到 v{remote.Version}" : "安装插件",
                Style = (Style)FindResource("Primary"),
                IsEnabled = !_busy,
                Margin = new Thickness(0, 0, 8, 4)
            };
            installBtn.Click += async (_, _) => await InstallFromCatalogAsync(remote);
            actions.Children.Add(installBtn);
        }
        if (local is not null)
        {
            bool structuralError = local.ReasonCode is PluginReasonCodes.ManifestMissing
                or PluginReasonCodes.ManifestInvalid
                or PluginReasonCodes.IdMismatch
                or PluginReasonCodes.UnsafePath;
            if (!structuralError)
            {
                string toggleLabel = local.Enabled
                    ? "停用"
                    : local.State == PluginStates.Failed ? "重试启用" : "启用";
                var toggleBtn = new Button
                {
                    Content = toggleLabel,
                    IsEnabled = !_busy,
                    Margin = new Thickness(0, 0, 8, 4)
                };
                toggleBtn.Click += async (_, _) => await TogglePluginEnabledAsync(local);
                actions.Children.Add(toggleBtn);
            }

            var uninstallBtn = new Button
            {
                Content = "卸载",
                IsEnabled = !_busy,
                Margin = new Thickness(0, 0, 8, 4)
            };
            uninstallBtn.Click += (_, _) => UninstallPlugin(local, name);
            actions.Children.Add(uninstallBtn);
        }
        if (!string.IsNullOrEmpty(licenseUrl))
        {
            var licBtn = new Button { Content = "查看许可", Margin = new Thickness(0, 0, 8, 4) };
            licBtn.Click += (_, _) => OpenSafeHttpsUrl(licenseUrl);
            actions.Children.Add(licBtn);
        }
        if (!string.IsNullOrEmpty(sourceOfferUrl))
        {
            var srcBtn = new Button { Content = "对应源码", Margin = new Thickness(0, 0, 8, 4) };
            srcBtn.Click += (_, _) => OpenSafeHttpsUrl(sourceOfferUrl);
            actions.Children.Add(srcBtn);
        }
        body.Children.Add(actions);

        card.Child = body;
        return card;
    }

    private async void RefreshCatalogClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || BlindRoundPaths.Current != null || _settingsStore is null) return;
        await RunAsync("正在刷新官方插件目录…", async token =>
        {
            var settings = _settingsStore.Read();
            using var client = CreateCatalogClient();
            var result = await client.FetchCatalogAsync(settings.PreferDomesticUpdateMirror, settings.UpdateMirrorPrefix, token);
            _remoteCatalog = result.Status == PluginCatalogFetchStatus.Available ? result.Catalog : null;
            PluginStatusText.Text = result.Message;
        });
    }

    private async void ImportPluginClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || BlindRoundPaths.Current != null || _settingsStore is null) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择蓝匣插件包（.zip）",
            Filter = "蓝匣插件包 (*.zip)|*.zip"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        await RunAsync("正在检查本地插件包…", async token =>
        {
            // Stage once into a controlled temp copy so inspect, risk consent, and install use identical bytes (no TOCTOU).
            string? stagedCopy = null;
            try
            {
                stagedCopy = await Task.Run(() => PluginInstaller.StageOfflineImport(_installRoot, dialog.FileName, token), token);
                var inspected = await Task.Run(() => PluginInstaller.InspectArchive(stagedCopy, PublicKeyPemOverride), token);
                var manifest = inspected.Manifest;
                string? acceptedRiskVersion = null;
                if (PluginRiskLevels.RequiresRiskConsent(manifest.RiskLevel))
                {
                    if (!ConfirmRiskConsent(manifest))
                    {
                        PluginStatusText.Text = "已取消安装高风险插件。";
                        return;
                    }
                    acceptedRiskVersion = manifest.Version;
                }
                PluginStatusText.Text = $"正在安装并试跑 {manifest.Name} v{manifest.Version}…";
                var installed = await Task.Run(() => PluginInstaller.InstallFromArchive(
                    _installRoot, stagedCopy, _settingsStore, expectedCatalog: null,
                    acceptedRiskVersion: acceptedRiskVersion, enableAfterInstall: true,
                    publicKeyPem: PublicKeyPemOverride, cancellationToken: token), token);
                if (installed.Enabled)
                {
                    PluginStatusText.Text = installed.IsOfficial
                        ? $"已安装并启用插件 {installed.Manifest.Name} v{installed.Manifest.Version}。"
                        : $"已安装并启用第三方插件 {installed.Manifest.Name} v{installed.Manifest.Version}。";
                }
                else
                {
                    string reason = installed.ProbeResult?.Diagnostic?.Summary ?? PluginReasonCodes.DefaultMessage(installed.ProbeResult?.ReasonCode);
                    PluginStatusText.Text = $"插件 {installed.Manifest.Name} v{installed.Manifest.Version} 已导入，但启用试跑失败：{reason}";
                }
            }
            finally
            {
                try { if (!string.IsNullOrEmpty(stagedCopy) && File.Exists(stagedCopy)) File.Delete(stagedCopy); }
                catch { }
            }
        });
    }

    private async Task InstallFromCatalogAsync(PluginCatalogEntry entry)
    {
        if (_busy || BlindRoundPaths.Current != null || _settingsStore is null) return;
        string? acceptedRiskVersion = null;
        if (PluginRiskLevels.RequiresRiskConsent(entry.RiskLevel))
        {
            var preview = new PluginPackageManifest
            {
                Id = entry.Id, Name = entry.Name, Summary = entry.Summary, Version = entry.Version,
                MinAppVersion = entry.MinAppVersion, MaxAppVersion = entry.MaxAppVersion,
                Category = entry.Category, License = entry.License, LicenseUrl = entry.LicenseUrl,
                SourceOfferUrl = entry.SourceOfferUrl, RiskLevel = entry.RiskLevel,
                RiskWarnings = entry.RiskWarnings, Capabilities = entry.Capabilities
            };
                if (!ConfirmRiskConsent(preview))
                {
                    SetStatus("已取消安装高风险插件。");
                    return;
                }
            acceptedRiskVersion = entry.Version;
        }

        await RunAsync($"正在下载 {entry.Name} v{entry.Version}…", async token =>
        {
            var settings = _settingsStore.Read();
            string tempDir = Path.Combine(PluginInstaller.GetPluginDataRoot(_installRoot), "downloads");
            string? downloaded = null;
            try
            {
                using var client = CreateCatalogClient();
                var progress = new Progress<PluginTransferProgress>(p =>
                {
                    PluginStatusText.Text = p.TotalBytes is > 0
                        ? $"{p.Stage} {FormatBytes(p.CompletedBytes)} / {FormatBytes(p.TotalBytes.Value)}"
                        : p.Stage;
                    PluginProgressBar.Visibility = Visibility.Visible;
                    PluginProgressBar.IsIndeterminate = p.TotalBytes is not > 0;
                    if (p.TotalBytes is > 0)
                        PluginProgressBar.Value = Math.Clamp(p.CompletedBytes * 100.0 / p.TotalBytes.Value, 0, 100);
                });
                downloaded = await client.DownloadPackageAsync(entry, tempDir, settings.PreferDomesticUpdateMirror,
                    settings.UpdateMirrorPrefix, progress, token);
                PluginStatusText.Text = $"正在校验、安装并试跑 {entry.Name}…";
                var installed = await Task.Run(() => PluginInstaller.InstallFromArchive(
                    _installRoot, downloaded, _settingsStore, expectedCatalog: entry,
                    acceptedRiskVersion: acceptedRiskVersion, enableAfterInstall: true, cancellationToken: token), token);
                if (installed.Enabled)
                {
                    PluginStatusText.Text = $"已安装并启用插件 {installed.Manifest.Name} v{installed.Manifest.Version}。";
                }
                else
                {
                    string reason = installed.ProbeResult?.Diagnostic?.Summary ?? PluginReasonCodes.DefaultMessage(installed.ProbeResult?.ReasonCode);
                    PluginStatusText.Text = $"插件 {installed.Manifest.Name} v{installed.Manifest.Version} 已安装，但启用试跑失败：{reason}";
                }
            }
            finally
            {
                try { if (!string.IsNullOrEmpty(downloaded) && File.Exists(downloaded)) File.Delete(downloaded); }
                catch { }
            }
        });
    }

    private async Task TogglePluginEnabledAsync(InstalledPluginInfo info)
    {
        if (_busy || BlindRoundPaths.Current != null || _settingsStore is null) return;
        bool nextEnabled = !info.Enabled;
        string? accepted = info.AcceptedRiskVersion;
        if (nextEnabled && PluginRiskLevels.RequiresRiskConsent(info.Manifest.RiskLevel) &&
            !string.Equals(accepted, info.Manifest.Version, StringComparison.Ordinal))
        {
            if (!ConfirmRiskConsent(info.Manifest))
            {
                SetStatus("未确认风险声明，插件保持停用。");
                return;
            }
            accepted = info.Manifest.Version;
        }

        string initial = nextEnabled
            ? (string.IsNullOrWhiteSpace(info.Manifest.Entry) ? $"正在启用 {info.Manifest.Name}…" : $"正在试跑并启用 {info.Manifest.Name}…")
            : $"正在停用 {info.Manifest.Name}…";
        await RunAsync(initial, async token =>
        {
            var probe = await Task.Run(() => PluginInstaller.SetPluginEnabled(
                _installRoot, info.Manifest.Id, nextEnabled, _settingsStore, accepted,
                PublicKeyPemOverride, cancellationToken: token), token);
            if (!nextEnabled)
            {
                PluginStatusText.Text = $"已停用插件：{info.Manifest.Name}。";
            }
            else if (probe.Success)
            {
                PluginStatusText.Text = string.IsNullOrWhiteSpace(info.Manifest.Entry)
                    ? $"已启用插件：{info.Manifest.Name}。"
                    : $"试跑通过（{probe.ElapsedMs:F0} ms），已启用插件：{info.Manifest.Name}。";
            }
            else
            {
                string summary = probe.Diagnostic?.Summary ?? PluginReasonCodes.DefaultMessage(probe.ReasonCode);
                PluginStatusText.Text = $"插件「{info.Manifest.Name}」试跑失败：{summary}（{probe.ReasonCode}），已保持停用。";
            }
        });
    }

    private void UninstallPlugin(InstalledPluginInfo info, string displayName)
    {
        if (_busy || BlindRoundPaths.Current != null || _settingsStore is null) return;
        string dirName = string.IsNullOrWhiteSpace(info.DirectoryName) ? info.Manifest.Id : info.DirectoryName;
        var confirm = MessageBox.Show(Window.GetWindow(this),
            $"确定卸载插件「{displayName}」并删除其位于 tools/plugins/{dirName} 的文件吗？",
            "卸载插件", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;
        try
        {
            PluginInstaller.Uninstall(_installRoot, info.Manifest.Id, _settingsStore, dirName);
            SetStatus($"已卸载插件「{displayName}」。");
            RefreshView();
        }
        catch (Exception error) when (IsExpectedError(error))
        {
            SetStatus("卸载插件失败：" + error.Message);
        }
    }

    private void OpenPluginsFolderClicked(object sender, RoutedEventArgs e)
    {
        if (BlindRoundPaths.Current != null || string.IsNullOrWhiteSpace(_installRoot)) return;
        try
        {
            string dir = PluginInstaller.EnsurePlainDirectory(PluginInstaller.GetPluginsRoot(_installRoot), mustExist: false);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error) when (IsExpectedError(error))
        {
            SetStatus("无法打开插件目录：" + error.Message);
        }
    }

    private void SetStatus(string text)
    {
        PluginStatusText.Text = text;
        PluginStatusText.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void CancelTransferClicked(object sender, RoutedEventArgs e) => _operationCts?.Cancel();

    private async Task RunAsync(string initialStatus, Func<CancellationToken, Task> work)
    {
        _busy = true;
        _operationCts = new CancellationTokenSource();
        PluginStatusText.Text = initialStatus;
        PluginProgressBar.Visibility = Visibility.Collapsed;
        RefreshView();
        try
        {
            await work(_operationCts.Token);
        }
        catch (OperationCanceledException)
        {
            PluginStatusText.Text = "已取消插件操作。";
        }
        catch (Exception error) when (IsExpectedError(error))
        {
            PluginStatusText.Text = "插件操作失败：" + error.Message;
        }
        finally
        {
            _operationCts.Dispose();
            _operationCts = null;
            _busy = false;
            PluginProgressBar.Visibility = Visibility.Collapsed;
            RefreshView();
        }
    }

    private bool ConfirmRiskConsent(PluginPackageManifest manifest)
    {
        if (ConfirmRiskConsentOverride is not null)
            return ConfirmRiskConsentOverride(manifest);

        var dialog = new Window
        {
            Title = "风险提示与确认",
            Width = 500,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            Background = Brushes.White
        };

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = $"即将安装/启用高敏扩展：{manifest.Name} v{manifest.Version}",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(new TextBlock
        {
            Text = $"风险等级：{(manifest.RiskLevel == PluginRiskLevels.Experimental ? "实验性（高风险）" : "需注意（敏感权限）")} · 许可：{manifest.License}",
            Foreground = new SolidColorBrush(Color.FromRgb(147, 85, 9)),
            Margin = new Thickness(0, 6, 0, 10),
            TextWrapping = TextWrapping.Wrap
        });

        foreach (string warning in manifest.RiskWarnings)
        {
            root.Children.Add(new TextBlock
            {
                Text = "• " + warning,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6)
            });
        }

        var check = new CheckBox
        {
            Content = "我已知晓杀软误报与兼容风险，且承诺仅用于本人合法持有的非 DRM 本地作品。",
            Margin = new Thickness(0, 10, 0, 14),
            FontWeight = FontWeights.SemiBold
        };
        root.Children.Add(check);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancelBtn = new Button { Content = "取消", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var okBtn = new Button { Content = "确认继续", Padding = new Thickness(14, 6, 14, 6), IsEnabled = false, IsDefault = true };
        check.Checked += (_, _) => okBtn.IsEnabled = true;
        check.Unchecked += (_, _) => okBtn.IsEnabled = false;
        okBtn.Click += (_, _) => { dialog.DialogResult = true; dialog.Close(); };
        cancelBtn.Click += (_, _) => { dialog.DialogResult = false; dialog.Close(); };
        buttons.Children.Add(cancelBtn);
        buttons.Children.Add(okBtn);
        root.Children.Add(buttons);

        dialog.Content = root;
        return dialog.ShowDialog() == true;
    }

    private void OpenSafeHttpsUrl(string url)
    {
        if (!AppUpdateManifest.TryGetHttpsUri(url, out var uri))
        {
            SetStatus("拒绝打开非 HTTPS 链接。");
            return;
        }
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (IsExpectedError(error)) { SetStatus("无法打开链接：" + error.Message); }
    }

    private Border BuildDiagnosticBox(InstalledPluginInfo info, PluginDiagnostic diag)
    {
        var box = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(255, 245, 245)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(245, 194, 199)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 8, 0, 0)
        };
        var content = new StackPanel();
        content.Children.Add(new TextBlock
        {
            Text = diag.Summary,
            Foreground = new SolidColorBrush(Color.FromRgb(156, 46, 55)),
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });

        var metaParts = new List<string> { $"原因码：{diag.ReasonCode}" };
        if (!string.IsNullOrWhiteSpace(diag.Stage)) metaParts.Add($"阶段：{diag.Stage}");
        if (diag.ExitCode is int code) metaParts.Add($"退出码：{code}");
        if (diag.ElapsedMs is double ms) metaParts.Add($"耗时：{ms:F0} ms");
        content.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", metaParts),
            Foreground = new SolidColorBrush(Color.FromRgb(125, 58, 64)),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 0)
        });

        if (!string.IsNullOrWhiteSpace(diag.Diagnostic))
        {
            var detailBox = new TextBox
            {
                Text = diag.Diagnostic,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11.5,
                MaxHeight = 160,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(235, 210, 213)),
                Padding = new Thickness(6),
                Margin = new Thickness(0, 6, 0, 0)
            };
            content.Children.Add(new Expander
            {
                Header = "查看诊断详情",
                IsExpanded = false,
                Margin = new Thickness(0, 6, 0, 0),
                Content = detailBox
            });
        }

        var copyBtn = new Button
        {
            Content = "复制报错详情",
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 11.5
        };
        copyBtn.Click += (_, _) =>
        {
            try
            {
                string report = PluginDiagnosticsHelper.FormatCopyableReport(
                    info.Manifest.Id, info.Manifest.Name, info.Manifest.Version, diag);
                Clipboard.SetText(report);
                SetStatus("已复制插件报错详情。");
            }
            catch (Exception error) when (IsExpectedError(error) || error is System.Runtime.InteropServices.ExternalException)
            {
                SetStatus("无法写入剪贴板：" + error.Message);
            }
        };
        content.Children.Add(copyBtn);

        box.Child = content;
        return box;
    }

    private static Border MakeStatusBadge(InstalledPluginInfo info) => info.State switch
    {
        PluginStates.Active => MakeBadge("已启用", "#E8F6EE", "#1E6B3A"),
        PluginStates.Failed => MakeBadge(
            info.ReasonCode is PluginReasonCodes.ProbeFailed or PluginReasonCodes.ProbeTimeout or PluginReasonCodes.ProcessStartFailed
                ? "启动失败"
                : "异常",
            "#FDECEC", "#9C2E37"),
        _ => MakeBadge("已停用", "#F1F3F6", "#46556B")
    };

    private static Border MakeBadge(string text, string bgHex, string fgHex) => new()
    {
        Background = (Brush)new BrushConverter().ConvertFromString(bgHex)!,
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(8, 2, 8, 2),
        Margin = new Thickness(0, 0, 6, 4),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)new BrushConverter().ConvertFromString(fgHex)!
        }
    };

    private static Border MakeRiskBadge(string riskLevel) => riskLevel switch
    {
        PluginRiskLevels.Experimental => MakeBadge("实验性 DLC", "#FDECEC", "#9C2E37"),
        PluginRiskLevels.Elevated => MakeBadge("高敏权限", "#FFF4E5", "#935509"),
        _ => MakeBadge("标准扩展", "#EEF4FF", "#2459B8")
    };

    private static string FormatBytes(long bytes) =>
        bytes >= (1L << 20) ? $"{bytes / (1024.0 * 1024.0):F1} MiB"
        : bytes >= 1024 ? $"{bytes / 1024.0:F1} KiB"
        : $"{bytes} B";

    private static bool IsExpectedError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException
            or ArgumentException or JsonException or HttpRequestException or System.ComponentModel.Win32Exception;
}
