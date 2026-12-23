using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private enum CoTargetKind { None, Scan, Project }
    private enum CoRoute { Regular, Checking, Sandbox, SandboxTrace, UnsupportedProtected, Uncertain }
    private CoRoute _coRoute;
    private bool _coRouteNeedsConfirmation;
    private sealed record CoTargetChoice(CoTargetKind Kind, string Label, string Path);

    private readonly string _settingsPath;
    private readonly string _stateRoot;
    private readonly string _coRulesPath;
    private readonly bool _canRegisterCoProject;
    private string? _lastLibraryProjectRoot;
    private bool _coPreferProject;
    private bool _suppressCoTargetSwitch;
    private CoTargetKind _activeCoTargetKind;
    private string? _activeCoProjectRoot;
    private ProjectDocument? _activeCoProjectDocument;
    private CancellationTokenSource? _coDiagnosisCancellation;
    private CancellationTokenSource? _coOperationCancellation;
    private static string SkillFile => Path.Combine(AppContext.BaseDirectory, "skill", "SKILL.md");
    public string CurrentProjectBrief { get; private set; } = "";

    public void RefreshLibraryFromStore()
    {
        try
        {
            _settings.Recent = _settingsStore.Read().Recent;
            RefreshRecentMetadata();
            RefreshRecent();
        }
        catch (Exception error) when (IsSettingsError(error)) { ShowError(error); }
    }

    private void RefreshRecentMetadata()
    {
        foreach (var record in _settings.Recent)
            record.RefreshFromDisk();
    }

    private void RefreshLibraryClick(object sender, RoutedEventArgs e) => RefreshLibraryFromStore();
    private async void ShowCoExtract(object sender, RoutedEventArgs e) => await ShowCoExtractionAsync(preferProject: false);
    private async void ShowCoExtractFromResults(object sender, RoutedEventArgs e) => await ShowCoExtractionAsync(preferProject: true);

    public Task ShowCoExtractionAsync(bool preferProject = false)
    {
        if (!CanStartAction) return Task.CompletedTask;
        _coPreferProject = preferProject;
        return ShowCoExtractTabAsync(localEngines: false);
    }

    private async void ShowCoExtractWorkbenchTab(object sender, RoutedEventArgs e) => await ShowCoExtractTabAsync(localEngines: false);
    private async void ShowLocalEngineLibrary(object sender, RoutedEventArgs e) => await ShowCoExtractTabAsync(localEngines: true);

    private void SelectCoSection(FrameworkElement section)
    {
        if (CurrentPage != WorkspacePage.CoExtract) Navigate(WorkspacePage.CoExtract);
        if (section != CoExtractWorkbench) CancelCoDiagnosis();
        SetTab(CoExtractWorkbench, CoExtractWorkbenchTab);
        SetTab(CoLocalEngineLibrary, CoExtractLocalEngineTab);
        SetTab(CoIssueLibrary, CoExtractIssuesTab);
        SetTab(CoToolLibrary, CoExtractToolsTab);

        void SetTab(FrameworkElement panel, Button tab)
        {
            panel.Visibility = panel == section ? Visibility.Visible : Visibility.Collapsed;
            tab.Tag = panel == section ? "selected" : "";
        }
    }

    private async void ShowToolLibrary(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction) return;
        SelectCoSection(CoToolLibrary);
        CoIssueLibrary.RefreshCounts();
        await CoToolLibrary.RefreshAsync();
    }

    private void OpenToolOutbox(object? sender, EventArgs e)
    {
        if (!CanStartAction) return;
        Navigate(WorkspacePage.TelemetrySettings);
        TelemetrySettingsView.FocusToolOutbox();
    }

    private async Task ShowCoExtractTabAsync(bool localEngines)
    {
        if (!CanStartAction) return;
        SelectCoSection(localEngines ? CoLocalEngineLibrary : CoExtractWorkbench);
        CoIssueLibrary.RefreshCounts();
        if (localEngines)
        {
            await CoLocalEngineLibrary.RefreshAsync();
            return;
        }

        string model = Path.Combine(AppContext.BaseDirectory, "models", "e5");
        bool commandReady = File.Exists(Path.Combine(AppContext.BaseDirectory, "bluebox-cli.exe"));
        bool guideReady = File.Exists(SkillFile);
        bool modelReady = File.Exists(Path.Combine(model, "model_int8.onnx")) && File.Exists(Path.Combine(model, "tokenizer.json"));
        bool ready = commandReady && guideReady && modelReady;
        CoConnectionStatus.Text = ready ? "✓ AI 协作接口已就绪" : "⚠ 部分 AI 组件缺失，请展开检查";
        CoConnectionStatus.Foreground = ready ? Brushes.SeaGreen : Brushes.DarkGoldenrod;
        CoConnectionDetails.IsExpanded = !ready;
        static string State(bool present) => present ? "已就绪" : "文件缺失";
        CoExtractReadiness.Text = $"bluebox-cli.exe  {State(commandReady)}     ·     skill\\SKILL.md  {State(guideReady)}\n" +
            $"multilingual-e5-small-int8  {State(modelReady)}\n蓝匣目录　{AppContext.BaseDirectory}";
        CoExtractOpenSkill.IsEnabled = Directory.Exists(Path.GetDirectoryName(SkillFile));
        BindCoProject();
        await Task.WhenAll(DiagnoseCoProjectAsync(), CoLocalEngineLibrary.RefreshAsync());
    }

    private void LocalEngineInventoryLoaded(object? sender, EventArgs e)
    {
        CoExtractLocalEngineTab.Content = CoLocalEngineLibrary.PendingCount > 0
            ? $"本机引擎 ({CoLocalEngineLibrary.PendingCount})" : "本机引擎";
        InvalidateLocalEngineScan(CoLocalEngineLibrary.ConfirmedIds);
    }

    protected override async void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (CanStartAction && CurrentPage == WorkspacePage.CoExtract && CoIssueLibrary?.IsVisible == true)
            CoIssueLibrary.RefreshIfIdle();
        if (CanStartAction && (CurrentPage == WorkspacePage.CoExtract && CoExtractWorkbench.IsVisible ||
            CurrentPage == WorkspacePage.Extraction && !_localEngineScanStale && _lastScan?.LocalEngineMatches.Count > 0))
            await CoLocalEngineLibrary.RefreshAsync();
    }

    private string? ActiveScanRoot()
    {
        if (_lastScan == null) return null;
        string root = !string.IsNullOrWhiteSpace(_candidate?.Root) ? _candidate!.Root : _lastScan.SelectedFolder;
        return string.IsNullOrWhiteSpace(root) ? null : root;
    }

    private string ActiveScanTitle(string scanRoot)
    {
        if (!string.IsNullOrWhiteSpace(_candidate?.Title)) return _candidate!.Title;
        string trimmed = Path.TrimEndingDirectorySeparator(scanRoot);
        return Path.GetFileName(trimmed) is { Length: > 0 } name ? name : scanRoot;
    }

    // Display only. The task binding, full paths and AI brief continue to use the original values.
    private static string CoDisplayName(string? raw, string fallback = "未命名游戏")
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        string name = raw.Trim();
        if (Path.IsPathRooted(name)) name = Path.GetFileName(Path.TrimEndingDirectorySeparator(name));
        if (name.Length == 0 || name.Any(char.IsControl) || Regex.IsMatch(name,
            @"[a-z]:[\\/]|\\\\|[0-9a-f]{32,}|sha-256|pkg[0-9]+|hx-(?:derive|extract|compose|audit|pipeline|bootstrap)|" +
            @"bootstrap(?:\.dll|-source)|appcontainer|job object|hxv4|mock-(?:inspect|verify)|\becho\b|co-tasks|bluebox_co_|" +
            @"compose-pimg|audit-scripts-voices|run-pipeline|simulation-only|" +
            @"sandbox-io-trace|sandbox-cpu-emu|trace-only|trace-target|emu-target|appcontainer-zero-cap|ntdll|\bRVA\b|宿主收尾|\p{Cf}|" +
            @"bluebox-cli\.exe|skill\.md|multilingual-e5-small-int8", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return fallback;
        return name;
    }

    private (string? Root, ProjectDocument? Document) ResolveLibraryProject()
    {
        if (_session != null) return (_session.Root, _session.Document);
        if (string.IsNullOrWhiteSpace(_lastLibraryProjectRoot)) return (null, null);
        string manifest = Path.Combine(_lastLibraryProjectRoot, "bluebox.project.json");
        if (!File.Exists(manifest))
        {
            _lastLibraryProjectRoot = null;
            return (null, null);
        }
        try
        {
            return (_lastLibraryProjectRoot, DataJson.Load<ProjectDocument>(manifest));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            _lastLibraryProjectRoot = null;
            return (null, null);
        }
    }

    private void BindCoProject()
    {
        CancelCoDiagnosis();
        string? sessionDescription = _session == null ? null : AgentWorkspaceBrief.SourceDescription(_session.Document);
        ResultsCoSource.Text = sessionDescription ?? "";

        string? scanRoot = ActiveScanRoot();
        var (projectRoot, projectDoc) = ResolveLibraryProject();
        bool sameAsExtractedScan = scanRoot != null && projectDoc != null &&
            !string.IsNullOrWhiteSpace(projectDoc.SourceRoot) &&
            RecentProject.SameRoot(projectDoc.SourceRoot, scanRoot);

        LocalEngineMatch[] localRecipes = _localEngineScanStale ? [] : LocalEngineMatchesOf(_candidate).Where(match => match.ResolutionTier == LocalEngineResolution.Recipe)
            .DistinctBy(match => match.Id).ToArray();
        // A fresh scan and a registered snapshot differ even when their game folder is identical.
        bool hasScanChoice = scanRoot != null;
        bool hasProjectChoice = projectRoot != null && projectDoc != null;

        // Priority: when both exist, default to the Gal currently loaded in the Extraction screen
        // unless the user explicitly entered from ResultsView or manually switched to the Library project.
        CoTargetKind selectedKind = (hasScanChoice, hasProjectChoice) switch
        {
            (true, true) => _coPreferProject ? CoTargetKind.Project : CoTargetKind.Scan,
            (true, false) => CoTargetKind.Scan,
            (false, true) => CoTargetKind.Project,
            _ => CoTargetKind.None
        };

        _suppressCoTargetSwitch = true;
        try
        {
            if (hasScanChoice && hasProjectChoice)
            {
                var choices = new CoTargetChoice[]
                {
                    new(CoTargetKind.Scan, $"本次扫描 · {CoDisplayName(ActiveScanTitle(scanRoot!))}", scanRoot!),
                    new(CoTargetKind.Project, $"资源库项目 · {CoDisplayName(projectDoc!.Title)}{(projectDoc.Imported ? "（只读）" : "")}", projectRoot!)
                };
                CoExtractTargetPicker.ItemsSource = choices;
                CoExtractTargetPicker.SelectedIndex = selectedKind == CoTargetKind.Project ? 1 : 0;
                CoExtractTargetRow.Visibility = Visibility.Visible;
            }
            else
            {
                CoExtractTargetPicker.ItemsSource = null;
                CoExtractTargetRow.Visibility = Visibility.Collapsed;
            }
        }
        finally { _suppressCoTargetSwitch = false; }

        _activeCoTargetKind = selectedKind;
        _coRoute = CoRoute.Regular;
        _coRouteNeedsConfirmation = false;
        _coIssueObservation = "";
        _activeCoProjectRoot = selectedKind == CoTargetKind.Project ? projectRoot : null;
        _activeCoProjectDocument = selectedKind == CoTargetKind.Project ? projectDoc : null;
        var patches = _activeCoProjectDocument?.CoExtraction?.Patches;
        bool hasPatches = patches is { Count: > 0 };
        CoPatchBadge.Text = hasPatches ? $"含 {patches!.Count:N0} 条历史补丁" : "";
        CoPatchBadge.Visibility = hasPatches ? Visibility.Visible : Visibility.Collapsed;
        CoExtractHistory.ItemsSource = patches?.AsEnumerable().Reverse().ToArray();
        CoExtractHistory.Visibility = hasPatches ? Visibility.Visible : Visibility.Collapsed;
        CoExtractHistoryEmpty.Text = "暂无补丁记录";
        CoExtractHistoryEmpty.Visibility = hasPatches ? Visibility.Collapsed : Visibility.Visible;
        CoExtractTechnicalTarget.Text = "";

        if (selectedKind == CoTargetKind.Scan && _lastScan != null && scanRoot != null)
        {
            string title = ActiveScanTitle(scanRoot);
            CoExtractSource.Text = CoDisplayName(title);
            if (_localEngineScanStale)
            {
                CoExtractDiagnosis.Text = "游戏文件夹 · 本机规则有变化，请先重新扫描。";
                CoExtractTechnicalTarget.Text = $"当前扫描　{title}\n源目录　{scanRoot}";
            }
            else
            {
                var brief = AgentWorkspaceBrief.FromScan(AppContext.BaseDirectory, _lastScan, _candidate, _plannedOutput,
                    includeEdition: false);
                CoExtractDiagnosis.Text = _candidate == null
                    ? _lastScan.FolderKind == "installer" ? "当前是安装包，请改选安装后的游戏文件夹。" : "游戏文件夹 · 未找到提取入口，可复制简报请 AI 检查。"
                    : $"游戏文件夹 · 已扫描 {_lastScan.FilesVisited:N0} 个文件" +
                        (localRecipes.Length > 0 ? " · 有可用的本机方案" : "");
                CoExtractTechnicalTarget.Text = $"当前扫描　{title}\n{brief.Summary}";
                CurrentProjectBrief = brief.Text;
                if (AgentWorkspaceBrief.NeedsKirikiriEdition(_candidate)) _coRoute = CoRoute.Checking;
                if (localRecipes.Length > 0)
                    CoExtractTechnicalTarget.Text += $"\n命中本机引擎库（AI 解码方案） · {LocalEngineNames(localRecipes)}";
            }
            CoExtractRefresh.Content = "重新扫描目录";
            CoExtractHistoryEmpty.Text = sameAsExtractedScan ? "切换到资源库项目可查看补丁历史。" : "打开项目后可查看补丁历史。";
        }
        else if (selectedKind == CoTargetKind.Project && projectDoc != null)
        {
            if (CanInspectCoProject(projectDoc)) _coRoute = CoRoute.Checking;
            string description = AgentWorkspaceBrief.SourceDescription(projectDoc);
            CoExtractSource.Text = CoDisplayName(projectDoc.Title);
            CoExtractDiagnosis.Text = (_session != null ? "当前项目" : "资源库最近项目") +
                (projectDoc.Imported ? "（只读）" : "") +
                $" · {projectDoc.AssetCount:N0} 个资源 · {projectDoc.DialogueCount:N0} 条文案";
            CoExtractTechnicalTarget.Text = $"当前项目　{projectDoc.Title} · {description}\n项目目录　{projectRoot}\n游戏目录　{projectDoc.SourceRoot}";
            CoExtractRefresh.Content = "刷新当前项目";
        }
        else
        {
            CoExtractSource.Text = "尚未选择游戏";
            CoExtractDiagnosis.Text = "请先在「提取资源」选择游戏文件夹，或在「资源库」打开项目。";
            CoExtractRefresh.Content = "刷新当前项目";
        }

        UpdateCoExtractActions();
    }

    private async void CoTargetSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressCoTargetSwitch || _busy || CoExtractTargetPicker.SelectedItem is not CoTargetChoice choice) return;
        _coPreferProject = choice.Kind == CoTargetKind.Project;
        BindCoProject();
        await DiagnoseCoProjectAsync();
    }

    private void CancelCoDiagnosis()
    {
        _coDiagnosisCancellation?.Cancel();
        CurrentProjectBrief = "";
        CoExtractCopyBrief.IsEnabled = false;
    }

    // Route from local project metadata. Opening the workbench must not collect a task's entire asset list.
    private static bool CanInspectCoProject(ProjectDocument project)
    {
        string root = project.SourceRoot;
        if (project.Imported || string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) ||
            !char.IsAsciiLetter(root[0]) || root[1] != ':') return false;
        return string.Equals(project.Engine, "Kirikiri", StringComparison.OrdinalIgnoreCase) ||
            project.PackageCoverage.Any(p => !p.Temporary && p.SourceRole != "peripheral" &&
                p.Source?.EndsWith(".xp3", StringComparison.OrdinalIgnoreCase) == true) ||
            project.CoExtraction?.NativeBaseline?.Packages.Any(p => p.Role != "peripheral" &&
                p.Source?.EndsWith(".xp3", StringComparison.OrdinalIgnoreCase) == true) == true;
    }

    // A deferred structural sample is not a failed decode. Keep the raw inventory intact;
    // the regular reader still has to verify the large payload independently at extraction.
    private static bool OnlyBudgetDeferred(KirikiriEditionReport report, IReadOnlyList<PackageCoverage> coverage)
    {
        if (report.DeferredPackages.Length == 0 || report.BlockedPackages.Length != 0) return false;
        foreach (string path in report.DeferredPackages)
        {
            var package = report.Packages.FirstOrDefault(p => p.RelativePath == path);
            if (package is not { Family: "yuz:", Stage: "profile-unverified", DirectoryReadable: true, OfficialProfile: null } ||
                !package.DeferredByBudget ||
                !report.Packages.Any(p => p.Family == package.Family && p.Stage == "official-profile-matched"))
                return false;
            var row = coverage.FirstOrDefault(p => p.Source == path);
            if (row is not { Temporary: false, DirectoryReadable: true, DirectoryIsPartial: false, ContentEntries: > 0,
                    RejectedEntries: 0, Sampled: 0, Verified: 0 }) return false;
            if (row is { Attempted: false, DeferredContentSamples: > 0,
                    Xp3Protection: { Status: "profile-unverified", VerifiedProfile: null } }) continue;
            if (!row.Attempted || row.ExportedContent != row.ContentEntries || row.Unexported != 0 ||
                row.Xp3Protection is not { Status: "profile-verified", VerifiedProfile: not null }) return false;
        }
        return true;
    }

    private static bool CanOfferSandboxTrace(KirikiriEditionReport report, string? traceToolsDir)
    {
        if (!report.Programs.Any(p => p.Role is "main-executable" or "crack-or-loader" &&
            p.RelativePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            return false;
        string dir = string.IsNullOrWhiteSpace(traceToolsDir)
            ? Path.Combine(AppContext.BaseDirectory, "tools", "co-trace")
            : traceToolsDir;
        return File.Exists(Path.Combine(dir, "source.json")) &&
            File.Exists(Path.Combine(dir, "BlueBox.CoTrace.x86.exe")) &&
            File.Exists(Path.Combine(dir, "BlueBox.CoTrace.x64.exe"));
    }

    private static CoRoute InspectCoRoute(string root, IReadOnlyList<PackageCoverage> coverage, CancellationToken token,
        out KirikiriEditionReport? edition, out string details, out bool needsConfirmation, string? traceToolsDir = null)
    {
        edition = null;
        details = "";
        needsConfirmation = false;
        try
        {
            var report = KirikiriEditionInventory.Inspect(root, token: token);
            edition = report;
            details = $"\n原始路由　{report.RecommendedRoute} · 主程序　{report.MainArchitecture}";
            foreach (var package in report.Packages.Where(p => report.DeferredPackages.Contains(p.RelativePath)))
                details += $"\n待提取核验　{package.RelativePath} · {package.Family} · {package.Stage} · {package.Evidence}";
            foreach (var package in report.Packages.Where(p => report.BlockedPackages.Contains(p.RelativePath)))
                details += $"\n受阻　{package.RelativePath} · {package.Family} · {package.Stage} · {package.Evidence}";
            foreach (string warning in report.Warnings) details += "\n" + warning;
            if (!RecentProject.SameRoot(root, report.ResolvedRoot))
            {
                details += "\n沙箱静态核查　source-mismatch";
                return CoRoute.Uncertain;
            }
            if (report.RecommendedRoute == "normal-readonly")
            {
                if (report.DeferredPackages.Length > 0 && !OnlyBudgetDeferred(report, coverage)) return CoRoute.Uncertain;
                return CoRoute.Regular;
            }
            bool incomplete = report.RecommendedRoute == "incomplete-or-ambiguous";
            if (!incomplete && report.RecommendedRoute != "co-extract-candidate") return CoRoute.Uncertain;
            string? diagnostic = report.SandboxDiagnostic;
            if (report.ApprovableCount == 0)
            {
                details += "\n沙箱静态核查　" + diagnostic;
                if (!incomplete && CanOfferSandboxTrace(report, traceToolsDir))
                {
                    details += "\n只读沙箱探测　trace-probe-available";
                    return CoRoute.SandboxTrace;
                }
                return incomplete ? CoRoute.Uncertain : CoRoute.UnsupportedProtected;
            }
            details += "\n沙箱静态核查　bootstrap-layout-verified";
            if (diagnostic != null) details += "\n" + diagnostic;
            needsConfirmation = incomplete || diagnostic != null;
            return CoRoute.Sandbox;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            details += "\n只读核查失败　" + error.Message;
            return CoRoute.Uncertain;
        }
    }

    // Preserve AgentWorkspaceBrief.WithKirikiriEdition's wire text without inspecting the same game twice.
    private static AgentWorkspaceBrief WithCoScanEvidence(AgentWorkspaceBrief brief, KirikiriEditionReport? edition)
    {
        if (edition == null)
        {
            const string failure = "\n发行版盘点未完成，请核对游戏目录及访问权限。";
            return new(brief.Summary + failure, brief.Text + failure);
        }
        if (edition.StaticCandidateCount == 0) return brief;
        string hint = edition.AgentHint();
        return new(brief.Summary + "\n" + hint, brief.Text + "\n" + hint + "\n用 bluebox_kirikiri_inspect 只读核对逐包证据。");
    }

    private bool CanOfferDirectExtraction => _activeCoTargetKind == CoTargetKind.Scan && !_localEngineScanStale &&
        _coRoute == CoRoute.Regular && _candidate is { CanExtract: true, CanTrial: false } && _plannedOutput.Length > 0;

    private void GoRegularExtract(object sender, RoutedEventArgs e)
    {
        if (CanStartAction && CanOfferDirectExtraction && ExtractButton.IsEnabled) Navigate(WorkspacePage.Extraction);
    }

    private static bool IsLocalDrivePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return false;
        try
        {
            string full = Path.GetFullPath(path);
            return full.Length >= 3 && char.IsAsciiLetter(full[0]) && full[1] == ':' &&
                full[2] is '\\' or '/' && !full.StartsWith(@"\\", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private bool HasTraceableScanRoot => _activeCoTargetKind == CoTargetKind.Scan && _lastScan != null &&
        !_localEngineScanStale && _lastScan.FolderKind != "installer" &&
        ActiveScanRoot() is { } root && IsLocalDrivePath(root) && Directory.Exists(root);

    private void UpdateCoLaunchOptions()
    {
        bool checking = _coRoute == CoRoute.Checking;
        bool sandbox = _coRoute == CoRoute.Sandbox;
        bool sandboxTrace = _coRoute == CoRoute.SandboxTrace;
        bool sandboxFirst = sandbox || sandboxTrace;
        bool unsupported = _coRoute is CoRoute.UnsupportedProtected or CoRoute.Uncertain;
        bool direct = CanOfferDirectExtraction;
        bool hasTarget = _activeCoTargetKind == CoTargetKind.Project || HasTraceableScanRoot;
        CoRouteHint.Text = _coRoute switch
        {
            CoRoute.Checking => "正在检查封包类型和可用的读取方式…",
            CoRoute.Sandbox => "检测到受保护加密封包，本机已有对应沙箱方案。直接点「启动加密沙箱共解」，按步骤授权后把指令发给 AI 即可。" +
                (_coRouteNeedsConfirmation ? " 目录内有额外文件或多个主程序，进入授权页后可按需核对。" : ""),
            CoRoute.SandboxTrace => "检测到受保护加密封包（暂无内置解密方案）。推荐优先启动只读沙箱探测，先在隔离环境收集读取和函数线索，再交给 AI 推进分析与解包。",
            CoRoute.UnsupportedProtected => "检测到受保护封包，当前没有内置沙箱方案。建议先点「复制给 AI（常规共解）」做静态排查。",
            CoRoute.Uncertain => "封包状态尚未完全确认。建议先用常规 AI 共解排查，也可手动打开加密沙箱查看。",
            CoRoute.Regular when _activeCoTargetKind == CoTargetKind.Scan &&
                _candidate?.PackageCoverage.Any(p => p is { DeferredContentSamples: > 0, Attempted: false }) == true =>
                "封包较大，推荐直接用常规 AI 共解并在提取后核对结果。",
            _ when hasTarget && CurrentProjectBrief.Length > 0 =>
                "推荐使用常规 AI 共解（速度快、免配对）；如遇到常规打不开的加密封包，再切到加密沙箱共解。",
            _ => ""
        };
        CoRouteHint.Visibility = CoRouteHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CoReportIssue.Visibility = CanReportCoTarget ? Visibility.Visible : Visibility.Collapsed;
        CoReportIssue.IsEnabled = CanReportCoTarget && CanStartAction;
        CoGoRegularExtract.Visibility = direct ? Visibility.Visible : Visibility.Collapsed;
        CoGoRegularExtract.IsEnabled = direct && CanStartAction;

        var primary = (Style)FindResource("Primary");
        CoExtractCopyBrief.Content = "复制给 AI（常规共解）";
        if (sandboxFirst) CoExtractCopyBrief.ClearValue(StyleProperty);
        else CoExtractCopyBrief.Style = primary;
        CoExtractCopyBrief.Visibility = checking ? Visibility.Collapsed : Visibility.Visible;
        CoExtractCopyBrief.IsEnabled = !checking && CanStartAction && CurrentProjectBrief.Length > 0;

        // A running card belongs to its frozen binding. Browsing another source cannot repurpose it.
        bool canPrepare = !_renderMode && !checking && _coTaskPreparation == null && !_coTaskTimer.IsEnabled;
        bool showSandbox = canPrepare && hasTarget;
        CoTaskBegin.Content = sandbox ? "启动加密沙箱共解" : sandboxTrace ? "启动只读沙箱探测" : unsupported ? "手动打开加密沙箱" : "加密沙箱共解";
        if (sandboxFirst) CoTaskBegin.Style = primary;
        else CoTaskBegin.ClearValue(StyleProperty);
        CoTaskBegin.Visibility = showSandbox ? Visibility.Visible : Visibility.Collapsed;
        CoTaskBegin.IsEnabled = showSandbox && !_clearingCoStage && CanStartAction;

        if (CoLaunchActions.Children.Count >= 2)
        {
            var first = sandboxFirst ? (UIElement)CoTaskBegin : CoExtractCopyBrief;
            if (!ReferenceEquals(CoLaunchActions.Children[0], first))
            {
                CoLaunchActions.Children.Remove(first);
                CoLaunchActions.Children.Insert(0, first);
            }
        }

        string? displayedSource = _activeCoTargetKind == CoTargetKind.Scan ? ActiveScanRoot() : _activeCoProjectDocument?.SourceRoot;
        bool targetChanged = _coBinding is { } locked && (!RecentProject.SameRoot(locked.SourceRoot, displayedSource) ||
            (locked.TargetKind == "project"
                ? _activeCoTargetKind != CoTargetKind.Project ||
                  !RecentProject.SameRoot(locked.ProjectRoot, _activeCoProjectRoot) ||
                  locked.ProjectId != _activeCoProjectDocument?.ProjectId
                : _activeCoTargetKind != CoTargetKind.Scan || CoScanIdentity() != _coLockedScan));
        CoTaskTarget.Visibility = targetChanged ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task DescribeKirikiriScanAsync()
    {
        if (_closeRequested || _localEngineScanStale || CurrentPage != WorkspacePage.CoExtract ||
            CoExtractWorkbench.Visibility != Visibility.Visible || _candidate is not { } candidate ||
            !AgentWorkspaceBrief.NeedsKirikiriEdition(candidate) || CurrentProjectBrief.Length == 0) return;
        var original = new AgentWorkspaceBrief(CoExtractTechnicalTarget.Text, CurrentProjectBrief);
        CancelCoDiagnosis();
        using var source = new CancellationTokenSource();
        _coDiagnosisCancellation = source;
        var token = source.Token;
        var brief = original;
        var route = CoRoute.Uncertain;
        bool needsConfirmation = false;
        string observation = "";
        try
        {
            string? traceDir = CoTraceToolsDir;
            (route, brief, needsConfirmation, observation) = await Task.Run(() =>
            {
                var result = InspectCoRoute(candidate.Root, candidate.PackageCoverage, token, out var edition, out var details,
                    out bool confirm, traceDir);
                var evidence = WithCoScanEvidence(original, edition);
                return (result, evidence with { Summary = evidence.Summary + details }, confirm, CoIssueObservation(edition, result));
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { brief = original with { Summary = original.Summary + "\n发行版盘点失败：" + error.Message }; }
        finally
        {
            if (ReferenceEquals(_coDiagnosisCancellation, source))
            {
                _coDiagnosisCancellation = null;
                if (!token.IsCancellationRequested && !_closeRequested && !_localEngineScanStale &&
                    _activeCoTargetKind == CoTargetKind.Scan && ReferenceEquals(candidate, _candidate))
                {
                    CurrentProjectBrief = brief.Text;
                    CoExtractTechnicalTarget.Text = brief.Summary;
                    _coRoute = route;
                    _coRouteNeedsConfirmation = needsConfirmation;
                    _coIssueObservation = observation;
                    UpdateCoExtractActions();
                }
            }
        }
    }

    private async Task DiagnoseCoProjectAsync()
    {
        if (_activeCoTargetKind == CoTargetKind.Scan)
        {
            await DescribeKirikiriScanAsync();
            return;
        }
        if (_activeCoTargetKind != CoTargetKind.Project) return;
        await CoLocalEngineLibrary.WaitForOperationAsync();
        if (_activeCoTargetKind != CoTargetKind.Project || string.IsNullOrWhiteSpace(_activeCoProjectRoot) ||
            _closeRequested || CurrentPage != WorkspacePage.CoExtract || CoExtractWorkbench.Visibility != Visibility.Visible) return;
        string targetRoot = _activeCoProjectRoot;
        CancelCoDiagnosis();
        using var source = new CancellationTokenSource();
        _coDiagnosisCancellation = source;
        var token = source.Token;
        string summary = CoExtractDiagnosis.Text;
        string details = CoExtractTechnicalTarget.Text;
        CoExtractDiagnosis.Text = "正在核对封包、资源分类、说话人和语音…";
        try
        {
            var project = _coRoute == CoRoute.Checking ? _activeCoProjectDocument : null;
            string? traceDir = CoTraceToolsDir;
            var (brief, route, needsConfirmation, observation) = await Task.Run(() =>
            {
                var result = new AgentCommands(_stateRoot).Diagnose(targetRoot, sampleLimit: 0, token: token);
                token.ThrowIfCancellationRequested();
                var report = AgentWorkspaceBrief.FromDiagnosis(AppContext.BaseDirectory, targetRoot, result);
                string diagnostics = "";
                bool confirm = false;
                KirikiriEditionReport? edition = null;
                var route = project?.SourceRoot != null && result.ExitCode is 0 or 2 &&
                    !report.Summary.StartsWith("请打开「提取资源」", StringComparison.Ordinal)
                    ? InspectCoRoute(project.SourceRoot, project.PackageCoverage, token, out edition, out diagnostics, out confirm, traceDir) : CoRoute.Regular;
                return (report with { Summary = report.Summary + diagnostics }, route, confirm, CoIssueObservation(edition, route));
            }, token);
            if (token.IsCancellationRequested || _activeCoTargetKind != CoTargetKind.Project ||
                !RecentProject.SameRoot(_activeCoProjectRoot, targetRoot)) return;
            _coRoute = route;
            _coRouteNeedsConfirmation = needsConfirmation;
            _coIssueObservation = observation;
            CurrentProjectBrief = brief.Text;
            CoExtractTechnicalTarget.Text = details + "\n" + brief.Summary;
            CoExtractDiagnosis.Text = brief.Summary.StartsWith("请打开「提取资源」", StringComparison.Ordinal)
                ? "请在「提取资源」重新扫描原游戏，另选一个空的保存位置。" : summary;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested)
            {
                _coRoute = CoRoute.Regular;
                _coIssueObservation = "项目诊断未完成。";
                CoExtractDiagnosis.Text = "暂时无法核对项目，请检查文件后在「高级与维护工具」中刷新。";
                CoExtractTechnicalTarget.Text = details + "\n项目诊断失败：" + error.Message;
            }
        }
        finally
        {
            if (ReferenceEquals(_coDiagnosisCancellation, source)) _coDiagnosisCancellation = null;
            UpdateCoExtractActions();
        }
    }

    private void UpdateCoExtractActions()
    {
        bool hasScan = !_busy && _activeCoTargetKind == CoTargetKind.Scan && _lastScan != null;
        bool hasProject = !_busy && _activeCoTargetKind == CoTargetKind.Project &&
            !string.IsNullOrWhiteSpace(_activeCoProjectRoot) && _activeCoProjectDocument != null;
        bool writable = hasProject && CanChangeProject && !_activeCoProjectDocument!.Imported;
        CoExtractTargetPicker.IsEnabled = !_busy;
        CoExtractRefresh.IsEnabled = hasScan || hasProject;
        UpdateCoLaunchOptions();
        CoTaskOpenProject.IsEnabled = CanChangeProject;
        CoExtractRollback.IsEnabled = writable && CoExtractHistory.SelectedItem is CoExtractionPatchRecord;
        CoExtractHistory.IsEnabled = !_busy;
        CoExtractRules.IsEnabled = !_busy;
        CoExtractRules.CanReorganize = writable;
    }

    private void CoPatchSelected(object sender, SelectionChangedEventArgs e) => UpdateCoExtractActions();

    private async void RefreshCoProject(object sender, RoutedEventArgs e)
    {
        if (_activeCoTargetKind == CoTargetKind.Scan) await RescanCoTargetAsync();
        else await RefreshCurrentProjectAsync();
    }

    public async Task<bool> RescanCoTargetAsync()
    {
        string? scanRoot = ActiveScanRoot();
        if (_busy || _closeRequested || string.IsNullOrWhiteSpace(scanRoot)) return false;
        await CoLocalEngineLibrary.WaitForOperationAsync();
        if (_busy || _closeRequested) return false;
        CancelCoDiagnosis();
        using var source = new CancellationTokenSource();
        _coOperationCancellation = _taskCancellation = source;
        var token = source.Token;
        Busy(true);
        StatusText.Text = "正在重新扫描当前读取的目录…";
        try
        {
            var result = await Task.Run(() => CreateGameScanner().Scan(scanRoot, null, token), token);
            if (token.IsCancellationRequested) return false;
            DisplayScanResult(result);
            RefreshLibraryFromStore();
            var matched = _settings.Recent.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.SourceRoot) &&
                RecentProject.SameRoot(r.SourceRoot, ActiveScanRoot()) &&
                File.Exists(Path.Combine(r.Root, "bluebox.project.json")));
            if (matched != null) _lastLibraryProjectRoot = matched.Root;
            BindCoProject();
            await DiagnoseCoProjectAsync();
            StatusText.Text = matched != null
                ? "已重新扫描目录，并在资源库检测到同源已入库项目（可在上方切换查看）。"
                : "已重新扫描当前读取的目录。";
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) ShowError(error);
            return false;
        }
        finally
        {
            _coOperationCancellation = _taskCancellation = null;
            Busy(false);
        }
    }

    public async Task RefreshCurrentProjectAsync() => await RunCoProjectOperationAsync(null, "已刷新当前项目。");

    private async void ReorganizeCoProject(object? sender, EventArgs e) => await ReorganizeCoExtractionAsync();
    public async Task ReorganizeCoExtractionAsync()
    {
        if (CoExtractRules.ReorganizationRule is not { } reviewed) return;
        await RunCoProjectOperationAsync((commands, root, registration, token) =>
            commands.Organize(root, reviewed.Path, reviewed.Revision, token: token, options: registration), "已按当前生效的规则重新整理。");
    }

    private async void RollbackCoPatch(object sender, RoutedEventArgs e)
    {
        if (!CanChangeProject || CoExtractHistory.SelectedItem is not CoExtractionPatchRecord patch || string.IsNullOrWhiteSpace(_activeCoProjectRoot)) return;
        if (MessageBox.Show(this, $"将恢复到补丁 {patch.Id} 应用之前。该补丁及之后应用的所有补丁都会回滚。\n\n项目：{_activeCoProjectRoot}",
            "回滚 AI 补丁", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            await RollbackCoExtractionAsync(patch.SnapshotId);
    }

    public async Task<bool> RollbackCoExtractionAsync(string snapshotId)
    {
        if (!CanChangeProject || string.IsNullOrWhiteSpace(snapshotId) ||
            _activeCoProjectDocument?.CoExtraction?.Patches?.Any(p => p?.SnapshotId == snapshotId) != true)
            return false;
        bool rolledBack = await RunCoProjectOperationAsync((commands, root, registration, token) =>
            commands.Rollback(root, snapshotId, registration, token, portableRulesPath: _coRulesPath), "已回滚所选补丁。");
        if (!_closeRequested) await CoLocalEngineLibrary.RefreshAsync();
        return rolledBack;
    }

    private async Task<bool> RunCoProjectOperationAsync(
        Func<AgentCommands, string, ProjectCommandOptions?, CancellationToken, AgentResult>? mutation, string completed)
    {
        if (_busy || _closeRequested || _activeCoTargetKind != CoTargetKind.Project ||
            string.IsNullOrWhiteSpace(_activeCoProjectRoot) || _activeCoProjectDocument == null ||
            mutation != null && (!CanChangeProject || _activeCoProjectDocument.Imported)) return false;
        string targetRoot = _activeCoProjectRoot;
        CancelCoDiagnosis();
        using var source = new CancellationTokenSource();
        _coOperationCancellation = _taskCancellation = source;
        var token = source.Token;
        Busy(true);
        StatusText.Text = mutation == null ? "正在重新读取项目…" : "正在更新项目及整理结果…";
        try
        {
            ProjectCommandOptions? registration = _canRegisterCoProject ? new(Register: true, SettingsPath: _settingsPath) : null;
            AgentResult? result = null;
            if (mutation != null)
            {
                result = await Task.Run(() => mutation(new AgentCommands(_stateRoot), targetRoot, registration, token), token);
                if (registration != null) RefreshLibraryFromStore();
            }
            var view = await Task.Run(() => new ProjectBrowseView(ProjectRepository.OpenForBrowse(targetRoot, token), token), token);
            if (token.IsCancellationRequested) return false;
            ShowPreparedSession(view, false);
            if (_taskResultRoot == targetRoot) SetTaskResult(view.Project);
            if (mutation == null || registration == null) Remember(view.Project);
            if (CurrentPage == WorkspacePage.CoExtract) await DiagnoseCoProjectAsync();
            if (!token.IsCancellationRequested && ReferenceEquals(_session, view.Project))
                StatusText.Text = completed + (result?.Warnings is { Count: > 0 } warnings ? " " + string.Join("；", warnings) : "");
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        catch (OrganizeRuleFileChangedException error)
        {
            if (!token.IsCancellationRequested)
            {
                CoExtractRules.ShowDiskChange(error);
                ShowError(error);
            }
            return false;
        }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) ShowError(error);
            return false;
        }
        finally
        {
            _coOperationCancellation = _taskCancellation = null;
            Busy(false);
        }
    }

    private void CopyToClipboard(string text, string feedback)
    {
        try { Clipboard.SetText(text); StatusText.Text = feedback; }
        catch (ExternalException error) { ShowError(error); }
    }

    private void CopySkillPath(object sender, RoutedEventArgs e) => CopyToClipboard(SkillFile, "已复制 Skill 文件路径。");
    private void CopyMcpConfiguration(object sender, RoutedEventArgs e) =>
        CopyToClipboard(AgentWorkspaceBrief.McpConfiguration(AppContext.BaseDirectory), "已复制 MCP 配置 JSON。");
    private void CopyAgentGuide(object sender, RoutedEventArgs e) => CopyToClipboard(
        $"请先阅读蓝匣 Skill：{SkillFile}\n先用 bluebox_workspace 查工作区，用 bluebox_capabilities（summary=true）记录实际蓝匣版本和构建。" +
        (BlindRoundPaths.Current is { } round ? "\n" + round.Describe() + "\n" + BlindTestMode.AgentInstructions : "") +
        "\n" + AgentWorkspaceBrief.ToolGuide(AppContext.BaseDirectory, BlindTestMode.IsActive) +
        "\n新游戏先用 bluebox_scan 查各入口和逐包清单，按返回的入口索引用 bluebox_extract 提取。对用途待核的单个来源用 bluebox_inspect / bluebox_probe 核实。" +
        "\n已打开项目先用 bluebox_diagnose（summary=true）。有对白和语音调用证据时再用 bluebox_voice_align 的 inspect 模式。音乐和音效单独统计。" +
        "\n已有外部暂存资源时，用 bluebox_ingest 验真并创建新项目。已有项目需补全时用 bluebox_patch，保留 data.snapshotId 供 bluebox_rollback 使用。需要登记时显式传 register=true。\n" + AgentWorkspaceBrief.ProposalGuide,
        "已复制 AI 协作指引。");
    private void CopyProjectBrief(object sender, RoutedEventArgs e)
    {
        if (BlindRoundPaths.Current is { } round)
        {
            try { round.CheckAccess(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            {
                ShowError(error);
                return;
            }
        }
        if (!CoExtractCopyBrief.IsEnabled || CurrentProjectBrief.Length == 0) return;
        try
        {
            string protectedNote = _coRoute switch
            {
                CoRoute.Sandbox => "桌面端检测到受保护加密封包且有可用沙箱方案；若常规只读解不开，请提醒我在桌面端切换「加密沙箱共解」完成授权。\n",
                CoRoute.SandboxTrace => "桌面端检测到受保护加密封包（暂无内置解密方案，但已就绪只读沙箱探测）；若静态分析缺少线索，请提醒我在桌面端启动「只读沙箱探测」授权分析。\n",
                CoRoute.UnsupportedProtected => "桌面端检测到受保护加密封包；请先做只读静态排查，如仍缺线索可提醒我结合沙箱探测进一步核查。\n",
                _ => "若实际遇到常规无法读取的加密封包，请提醒我在桌面端切换「加密沙箱共解」授权处理。\n"
            };
            WriteCoTaskClipboard("请使用蓝匣（BlueBox）协助我分析并解包这个游戏（常规 AI 共解，无需配对码）。\n" +
                $"如尚未了解蓝匣工具，请先阅读：{SkillFile}\n" +
                "请自主组合蓝匣常规 MCP / CLI 工具推进解包与验真建库；遇到个别异常封包不要中断整作，继续处理其余封包并如实汇总。\n" +
                protectedNote +
                "以下是当前目标信息，请直接开始：\n\n" + CurrentProjectBrief);
            StatusText.Text = "已复制常规共解指令，直接发给 AI 即可开始。";
        }
        catch (Exception error) when (CoClipboardUnavailable(error))
        {
            StatusText.Text = "剪贴板不可用，请稍后重试复制常规共解指令。";
        }
    }

    private void OpenSkillDirectory(object sender, RoutedEventArgs e)
    {
        string folder = Path.GetDirectoryName(SkillFile)!;
        if (!Directory.Exists(folder)) return;
        try
        {
            var explorer = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
                { UseShellExecute = false, ArgumentList = { folder } };
            Process.Start(explorer)?.Dispose();
        }
        catch (Exception error) { ShowError(error); }
    }
}
