using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BlueBox.Core;
using Microsoft.Win32;

namespace BlueBox.Desktop;

public enum WorkspacePage { Library, Extraction, Results, Composition, Help, Videos, CoExtract, TranslationSettings, Updates, Plugins, TelemetrySettings, CoPermissions }

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly UserSettingsStore _settingsStore;
    private UserSettings _settings = new();
    private bool _busy;
    private bool _closeRequested;
    private bool _closingAfterLocalOperations;
    private CancellationTokenSource? _taskCancellation;
    private CancellationTokenSource? _audioCancellation;
    private ProjectSession? _session;
    private string? _taskResultRoot;
    private GameCandidate? _candidate;
    private ScanResult? _lastScan;
    private bool _localEngineScanStale;
    private string _lastOutput = "";
    private string _suggestedFolder = "";
    private string _filter = "all";
    private string _selectedFile = "";
    private string _plannedOutput = "";
    public string PlannedOutputFolder => _plannedOutput;
    private readonly bool _renderMode;
    public bool CanStartAction => !_busy && !_closeRequested;
    private bool CanChangeProject => CanStartAction && _auxOperation == null;
    private bool CanExportDialogue(bool includeAuxiliary) => CanStartAction && (!includeAuxiliary || _auxOperation == null);
    public event PropertyChangedEventHandler? PropertyChanged;
    public ProjectSession? CurrentSession => _session;

    public MainWindow(bool renderMode = false, string? settingsPath = null, string? rulesPath = null)
    {
        _renderMode = renderMode;
        var blind = BlindRoundPaths.Current;
        _settingsPath = Path.GetFullPath(settingsPath ?? blind?.Settings ?? UserSettingsStore.GetDefaultPath(AppContext.BaseDirectory));
        _settingsStore = new(_settingsPath);
        string settingsFolder = Path.GetDirectoryName(_settingsPath)!;
        string portableRoot = settingsPath == null ? blind?.State ?? AppContext.BaseDirectory
            : Path.GetFileName(settingsFolder).Equals("Data", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(settingsFolder) ?? settingsFolder : settingsFolder;
        _stateRoot = portableRoot;
        _appUpdateRoot = blind?.Package ?? portableRoot;
        _telemetryOutbox = new(portableRoot, settingsPath: _settingsPath);
        _localCatalog = new(_appUpdateRoot);
        _localLlamaManager = new();
        _translationSettingsStore = new(settingsPath == null
            ? TranslationSettingsStore.GetDefaultPath(portableRoot)
            : Path.Combine(Path.GetDirectoryName(_settingsPath)!, "translator-settings.json"));
        _canRegisterCoProject = !renderMode || settingsPath != null;
        _coRulesPath = Path.GetFullPath(rulesPath ?? Path.Combine(portableRoot, "Data", OrganizeRules.FileName));
        InitializeComponent(); DataContext = this;
        if (_renderMode) CoTaskArea.Visibility = Visibility.Collapsed;
        ConfigureRecheckMenu();
        TranslationSettingsView.LocalDownloadStatusChanged += LocalDownloadStatusChanged;
        InitializeAuxiliaryTranslation();
        CoExtractRules.Configure(_coRulesPath);
        CoExtractRules.ReorganizeRequested += ReorganizeCoProject;
        CoLocalEngineLibrary.Configure(_stateRoot);
        CoToolLibrary.Configure(_stateRoot);
        CoIssueLibrary.Configure(_stateRoot, () => _settingsStore.Read().TelemetryEndpointUrl);
        CoIssueLibrary.InventoryChanged += IssueInventoryChanged;
        CoLocalEngineLibrary.InventoryLoaded += LocalEngineInventoryLoaded;
        try { _settings = _settingsStore.Read(); }
        catch (Exception error) when (IsSettingsError(error)) { }
        InitializeTelemetry();
        InitializeAppUpdateUi();
        _settings.OutputBase = UserSettingsStore.ResolveOutputBase(blind == null ? AppContext.BaseDirectory : portableRoot, _settings.OutputBase);
        RefreshRecentMetadata();
        OutputLabel.Text = _settings.OutputBase;
        AutoComposeBox.IsChecked = _settings.AutoCompose;
        UpdateOutputPlan(); BindCompositionProject();
        RefreshRecent(); Navigate(WorkspacePage.Library);
        HelpText.Text =
            "① 在“提取资源”选择或拖入游戏文件夹、光盘镜像。蓝匣会查找资源包、主程序、汉化资源和光盘音轨。\n\n" +
            "② 在“解包保存位置”选好输出文件夹，核对本次项目路径。展开“识别依据与支持范围”可查看各封包的目录和抽验结果，再点“开始提取并整理”。\n\n" +
            "③ 在资源库打开项目记录，查看分类资源或文案。侧栏“视频”可播放或另存 MP4。有已确认的立绘配方时，蓝匣会随提取生成该游戏的立绘。\n\n" +
            "旧项目需要补提时，在结果页点击“复查并补提”。此操作需要原游戏目录或光盘镜像，输出写回当前项目。逐包结果在“诊断”文件夹的“封包覆盖报告.json”。\n\n" +
            "吉里吉里 XP3 分别检查目录、载荷和实际导出数，只导出启动脚本时会单独提示。《真爱百合》的已适配 Cx 配置可用于恢复语音、图片、剧本和影片。文案可来自 KAG 或已支持的 PSB v2/v3 场景，帮助和测试文本有各自的筛选项。已导出的对应音频可以试听。只有目录引用时，在“目录已对应的台词”中查看包名和条目名。\n\n" +
            "Softpal 的 GE2/GE3 和部分 PGD3 会生成 PNG。Bruns 可读取已支持的静态文案并标出推定配音。另支持部分 AVG32 PACL、CatSystem2 KIF、YU-RIS YPF、Ren’Py RPA、RPG Maker RGSSAD 和 NScripter 系列归档。打开引擎库可按格式、文件头和作品查询试读线索、实测范围与待验证项。\n\n" +
            "文案页可导出翻译模板。远程翻译前会确认范围，除原文外还可能发送说话人、命中术语及译名和已译上文。上下文设为零只关闭上文，术语备注默认不发送。辅助译文保存在项目内。\n\n" +
            "资源库里的项目搬盘后可点“重新定位”。如旧索引仍引用原路径，蓝匣会以只读方式浏览新位置。已有原生项目可通过 bluebox-cli.exe project register <项目目录> 补登记。\n\n" +
            "自 1.1.3 起，命令行 voice-align <项目目录> 默认只读检查。脚本可明确指定 --mode inspect，匹配时使用 --mode match 和 --rule。MCP 调用须指定模式。\n\n" +
            "遇到未知引擎时可使用“尝试提取 PNG / WAV”，并导出识别报告。AI 共解 Skill 可通过同目录的 bluebox-cli.exe 导出整理规则、将外部暂存资源入库、补全已有项目及回滚补全，并用 --register 将项目加入资源库。经核验的 AI 提案可在“本机引擎”内查看与确认。\n\n" + AgentWorkspaceBrief.ProposalGuide;
    }
    private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    private void Busy(bool value)
    {
        if (value)
        {
            _refreshFilterWhenIdle |= _filterCancellation != null;
            CancelFiltering();
            CancelLegacyComposePreview();
            StopAudioCore();
        }
        _busy = value; Notify(nameof(CanStartAction));
        UpdateCoExtractActions();
        CancelButton.IsEnabled = value;
        CancelButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        if (!value && _closeRequested) Dispatcher.BeginInvoke(new Action(Close));
        ExtractButton.IsEnabled = CanStartAction && (_localEngineScanStale || _candidate is { CanStart: true } && _plannedOutput.Length > 0);
        ComposerNavButton.IsEnabled = !value && _session != null;
        BindCompositionProject(false);
        SearchBox.IsEnabled = AssetList.IsEnabled = StoryList.IsEnabled = VoiceBox.IsEnabled = TranslationLanguagePicker.IsEnabled = !value;
        PlayButton.IsEnabled = !value && VoiceBox.Items.Count > 0;
        if (!value && !_closeRequested && CurrentPage == WorkspacePage.Results && _browse != null)
        {
            if (_refreshFilterWhenIdle) ApplyFilter();
            else SyncResultPreview();
            _refreshFilterWhenIdle = false;
        }
        RefreshAuxiliaryTranslation();
    }

    private void RefreshProjectActionAvailability()
    {
        bool writable = CanChangeProject && _session is { Document.Imported: false };
        RecheckButton.IsEnabled = writable && _browse?.CanRecheck == true;
        CgResumeStart.IsEnabled = writable && _cgResumeAvailable;
        ParseTextButton.IsEnabled = writable && ParseTextButton.Visibility == Visibility.Visible;
        ConvertPgdButton.IsEnabled = writable && ConvertPgdButton.Visibility == Visibility.Visible;
        OrganizedFolderButton.IsEnabled = OrganizeAgain.IsEnabled = writable;
        RefreshDialogueExportAction();
    }

    private void ExportAuxiliaryOptionChanged(object sender, RoutedEventArgs e) => RefreshDialogueExportAction();

    private void RefreshDialogueExportAction()
    {
        if (ExportDialogueButton is { } button)
            button.IsEnabled = CanExportDialogue(ExportIncludeAuxBox.IsChecked == true);
    }

    private void LocalDownloadStatusChanged(object? sender, string? status) => ShowBackgroundLocalDownloadStatus(status);

    private void ShowBackgroundLocalDownloadStatus(string? status)
    {
        bool visible = !_closeRequested && CurrentPage != WorkspacePage.TranslationSettings && !string.IsNullOrEmpty(status);
        BackgroundDownloadStatusText.Text = visible ? status : "";
        BackgroundDownloadStatusText.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public WorkspacePage CurrentPage { get; private set; } = WorkspacePage.Library;
    private WorkspacePage _lastSettingsPage = WorkspacePage.TranslationSettings;
    private void Navigate(WorkspacePage page)
    {
        bool enteringComposition = page == WorkspacePage.Composition && CurrentPage != page;
        if (CurrentPage == WorkspacePage.Composition && page != CurrentPage) PausePortraitWorkbench();
        if (CurrentPage == WorkspacePage.CoExtract && page != CurrentPage)
        {
            CancelCoDiagnosis();
            _coOperationCancellation?.Cancel();
        }
        if (CurrentPage == WorkspacePage.TranslationSettings && page != CurrentPage) TranslationSettingsView.CancelPendingRequests();
        if (CurrentPage == WorkspacePage.Results && page != CurrentPage)
        {
            if (_portraitPreviewRequest != null)
            {
                CancelPortraitPreview();
                // Reload this selection on return if its preview was still pending.
                _previewAsset = null;
            }
            CancelAuxiliaryWork();
            _auxBatchOpen = false;
        }
        if (page != WorkspacePage.Results) { CancelFiltering(); CancelOpening(); }
        StopAudioCore(); StopVideoPreview(); CurrentPage = page;
        bool isSettingsPage = page is WorkspacePage.TranslationSettings or WorkspacePage.Help or WorkspacePage.Updates or WorkspacePage.Plugins or WorkspacePage.TelemetrySettings or WorkspacePage.CoPermissions;
        if (isSettingsPage) _lastSettingsPage = page;
        LibraryView.Visibility = page == WorkspacePage.Library ? Visibility.Visible : Visibility.Collapsed;
        ExtractionView.Visibility = page == WorkspacePage.Extraction ? Visibility.Visible : Visibility.Collapsed;
        ResultsView.Visibility = page == WorkspacePage.Results ? Visibility.Visible : Visibility.Collapsed;
        VideosView.Visibility = page == WorkspacePage.Videos ? Visibility.Visible : Visibility.Collapsed;
        NavVideos.Tag = page == WorkspacePage.Videos ? "selected" : "";
        if (page == WorkspacePage.Videos) BindVideoProject();
        ComposerView.Visibility = page == WorkspacePage.Composition ? Visibility.Visible : Visibility.Collapsed;
        if (enteringComposition) ResumePortraitWorkbench();
        SettingsView.Visibility = isSettingsPage ? Visibility.Visible : Visibility.Collapsed;
        NavSettings.Tag = isSettingsPage ? "selected" : "";
        HelpView.Visibility = page == WorkspacePage.Help ? Visibility.Visible : Visibility.Collapsed;
        UpdateView.Visibility = page == WorkspacePage.Updates ? Visibility.Visible : Visibility.Collapsed;
        CoExtractView.Visibility = page == WorkspacePage.CoExtract ? Visibility.Visible : Visibility.Collapsed;
        NavCoExtract.Tag = page == WorkspacePage.CoExtract ? "selected" : "";
        TranslationSettingsScreen.Visibility = page == WorkspacePage.TranslationSettings ? Visibility.Visible : Visibility.Collapsed;
        NavTranslationSettings.Tag = page == WorkspacePage.TranslationSettings ? "selected" : "";
        if (page == WorkspacePage.TranslationSettings) SyncTranslationSettingsProject();
        HeaderTaskActions.Visibility = page == WorkspacePage.Extraction ? Visibility.Visible : Visibility.Collapsed;
        HeaderLibraryActions.Visibility = page is WorkspacePage.Library or WorkspacePage.Results ? Visibility.Visible : Visibility.Collapsed;
        NavLibrary.Tag = page is WorkspacePage.Library or WorkspacePage.Results ? "selected" : "";
        NavExtraction.Tag = page == WorkspacePage.Extraction ? "selected" : "";
        ComposerNavButton.Tag = page == WorkspacePage.Composition ? "selected" : "";
        NavHelp.Tag = page == WorkspacePage.Help ? "selected" : "";
        NavUpdate.Tag = page == WorkspacePage.Updates ? "selected" : "";
        PluginMarketplaceView.Visibility = page == WorkspacePage.Plugins ? Visibility.Visible : Visibility.Collapsed;
        NavPlugins.Tag = page == WorkspacePage.Plugins ? "selected" : "";
        if (page == WorkspacePage.Plugins) PluginMarketplaceView.Bind(_appUpdateRoot, _settingsStore);
        TelemetrySettingsView.Visibility = page == WorkspacePage.TelemetrySettings ? Visibility.Visible : Visibility.Collapsed;
        NavTelemetrySettings.Tag = page == WorkspacePage.TelemetrySettings ? "selected" : "";
        CoPermissionsView.Visibility = page == WorkspacePage.CoPermissions ? Visibility.Visible : Visibility.Collapsed;
        NavCoPermissions.Tag = page == WorkspacePage.CoPermissions ? "selected" : "";
        if (page == WorkspacePage.CoPermissions) RefreshCoProfileSetting();
        if (page == WorkspacePage.TelemetrySettings)
        {
            CoIssueLibrary.RefreshCounts();
            _ = TelemetrySettingsView.RefreshAsync();
        }
        ShowBackgroundLocalDownloadStatus(TranslationSettingsView.LocalDownloadStatus);
        RefreshAuxiliaryTranslation();
    }

    private void SyncTranslationSettingsProject()
    {
        if (_closeRequested) return;
        if (CurrentPage == WorkspacePage.TranslationSettings)
        {
            BackToTranslationResults.Visibility = _session == null ? Visibility.Collapsed : Visibility.Visible;
            TranslationSettingsView.Bind(_translationSettingsStore, _session, _localCatalog, _localLlamaManager);
        }
        else TranslationSettingsView.UpdateProjectContext(_session);
    }

    private void Home() => Navigate(WorkspacePage.Extraction);
    private void ShowLibrary(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction) return;
        Navigate(WorkspacePage.Library);
        ReleaseBrowseSession();
        RefreshRecent();
    }
    private void ShowTask(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction) return;
        if (_taskResultRoot != null ? _session?.Root != _taskResultRoot :
            _candidate != null && _session?.Document.SourceRoot != _candidate.Root) ReleaseBrowseSession();
        Home();
    }
    private void ShowComposer(object sender, RoutedEventArgs e)
    {
        if (_busy || _session == null) { StatusText.Text = "请先解包或打开本游戏项目，再查看对应立绘。"; return; }
        BindCompositionProject(); Navigate(WorkspacePage.Composition);
    }
    private void ShowSettings(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction) return;
        Navigate(_lastSettingsPage);
    }
    private void ShowHelp(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction) return;
        Navigate(WorkspacePage.Help);
    }
    private void ShowUpdate(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction) return;
        Navigate(WorkspacePage.Updates);
    }
    private void ShowPlugins(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction) return;
        Navigate(WorkspacePage.Plugins);
    }
    private async void ShowTaskResult(object sender, RoutedEventArgs e)
    {
        if (!_busy && _taskResultRoot is { } root) await OpenProjectAsync(root);
    }
    private void SetTaskResult(ProjectSession? project)
    {
        _taskResultRoot = project?.Root;
        if (project == null)
        {
            TaskResultPanel.Visibility = Visibility.Collapsed;
            TaskResultTitle.Text = TaskResultDetail.Text = "";
            return;
        }
        TaskResultPanel.Visibility = Visibility.Visible;
        TaskResultTitle.Text = project.Document.Title + " · " + project.Document.Status;
        TaskResultDetail.Text = project.Assets.Count.ToString("N0") + " 个资源 · " +
            ProjectTextService.Summary(project.Document) + "\n保存到：" + project.Root;
        if (project.Document.LocalEngineMatches is { } matches &&
            matches.Any(match => match.ResolutionTier == LocalEngineResolution.Mechanical))
            TaskResultDetail.Text += "\n[本机引擎库] " + LocalEngineNames(matches.Where(match => match.ResolutionTier == LocalEngineResolution.Mechanical));
    }
    private async void ChooseGame(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dialog = new OpenFolderDialog { Title = "选择游戏文件夹，自动检索提取入口" };
        if (dialog.ShowDialog(this) == true) await ScanFolderAsync(dialog.FolderName);
    }
    private async void ChooseDiscImage(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction) return;
        var dialog = new OpenFileDialog
        {
            Title = "选择光盘镜像",
            Filter = "光盘镜像|*.iso;*.udf;*.cue;*.mds;*.mdf;*.ccd;*.nrg;*.cdi;*.c2d"
        };
        if (dialog.ShowDialog(this) == true) await ScanFolderAsync(dialog.FileName);
    }
    private async void SourceDrop(object sender, DragEventArgs e)
    {
        if (!CanStartAction || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var entries = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (entries is [string path] && (Directory.Exists(path) || GameScanner.IsDiscImage(path) && File.Exists(path)))
        {
            e.Handled = true;
            await ScanFolderAsync(path);
        }
    }
    private async void ScanSuggestedParent(object sender, RoutedEventArgs e)
    {
        if (!_busy && Directory.Exists(_suggestedFolder)) await ScanFolderAsync(_suggestedFolder);
    }

    private GameScanner CreateGameScanner() => new(null, null, _stateRoot);

    public async Task<ScanResult?> ScanFolderAsync(string folder)
    {
        if (_busy || _closeRequested) return null;
        await CoLocalEngineLibrary.WaitForOperationAsync();
        if (_busy || _closeRequested) return null;
        Busy(true); Home(); HeroPanel.Visibility = FeaturePanel.Visibility = Visibility.Collapsed; ProgressPanel.Visibility = Visibility.Visible;
        DetectionPanel.Visibility = Visibility.Collapsed; _candidate = null; _lastScan = null; _suggestedFolder = "";
        RefreshUnknownTelemetryBanner();
        _localEngineScanStale = false;
        RecognitionEvidence.Text = ""; RecognitionExpander.IsExpanded = false; CompositionHint.Text = "";
        ShowLocalEngineMatches(null);
        ReleaseBrowseSession(); SetTaskResult(null);
        _plannedOutput = ""; UpdateOutputPlan();
        ExtractButton.IsEnabled = false; ScanParentButton.Visibility = Visibility.Collapsed;
        UpdateScanCoExtractAction(null);
        TaskBar.IsIndeterminate = true; ProgressStage.Text = "自动检索入口"; ProgressDetail.Text = folder;
        StatusText.Text = GameScanner.IsDiscImage(folder) && File.Exists(folder) ? "正在检查光盘目录与资源格式…" : "正在检查目录结构与资源格式…";
        _taskCancellation = new();
        try
        {
            var progress = new Progress<WorkProgress>(ReportProgress);
            var result = await Task.Run(() => CreateGameScanner().Scan(folder, progress, _taskCancellation.Token));
            DisplayScanResult(result);
            StatusText.Text = _candidate != null && new ScanSourceOverview(_candidate).NeedsSourceReview is { } review
                ? review : _candidate?.ResolutionTier == LocalEngineResolution.Recipe ? "可在 AI 共解中复核并使用本机方案。"
                : _candidate?.CanTrial == true ? "可尝试提取，结果将记录在诊断报告中" : _candidate is { CanStart: true } ? "已自动识别，核对后即可开始整理"
                : _candidate?.Confidence == "unknown" ? "已保留疑似入口与识别依据，引擎待分析"
                : result.Candidates.Count > 0 ? "已识别引擎或格式，此版本尚不支持提取"
                : result.FolderKind == "installer" ? "选中了安装分发目录，请查找已安装的游戏资源" : "未找到可识别入口";
            _coPreferProject = false;
            BindCoProject();
            return result;
        }
        catch (OperationCanceledException) { StatusText.Text = "检索已取消，可以重新选择游戏文件夹或光盘镜像。"; return null; }
        catch (Exception ex) { ShowError(ex); return null; }
        finally { TaskBar.IsIndeterminate = false; Busy(false); _taskCancellation?.Dispose(); _taskCancellation = null; }
    }

    private void DisplayScanResult(ScanResult result)
    {
        _localEngineScanStale = false;
        _lastScan = result;
        CollectScanTelemetry(result);
        RecognitionExpander.Visibility = Visibility.Visible;
        SourceLabel.Text = result.SelectedDiscImage ?? result.SelectedFolder;
        CandidateBox.ItemsSource = result.Candidates;
        CandidateBox.SelectedIndex = result.Candidates.Count > 0 ? 0 : -1;
        CandidateBox.Visibility = result.Candidates.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        DetectedGameTitle.Text = result.Candidates.FirstOrDefault()?.Title ?? "未识别到入口";
        DetectedGameTitle.Visibility = result.Candidates.Count > 1 ? Visibility.Collapsed : Visibility.Visible;
        DetectionPanel.Visibility = Visibility.Visible;
        ProgressPanel.Visibility = Visibility.Visible;
        ProgressStage.Text = "检索完成";
        TaskBar.IsIndeterminate = false;
        TaskBar.Value = 100;
        ProgressDetail.Text = $"清点 {result.FilesVisited:N0} 个文件，检查文件头 {result.HeadersChecked:N0} 次，找到 {result.Candidates.Count} 组候选。" +
            (result.Truncated || result.DepthLimited || result.ProbeLimited ? " 达到扫描上限，详见报告。" : "");
        _suggestedFolder = result.SuggestedFolder;
        ScanParentButton.Visibility = _suggestedFolder.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (result.Candidates.Count > 0)
        {
            RefreshUnknownTelemetryBanner();
            return;
        }

        _candidate = result.TrialFolder;
        UpdateScanProposalActions();
        bool installer = result.FolderKind == "installer";
        DetectionHeading.Text = installer ? "选中了安装包目录" : result.SelectedDiscImage != null ? "光盘镜像无法读取" : "未识别到提取入口";
        DetectedGameTitle.Text = result.SelectedDiscImage is { } image ? Path.GetFileName(image) :
            installer ? "尚未找到已安装的游戏资源" : "当前文件夹没有可识别的资源";
        CandidateDetail.Text = result.Guidance;
        EntryLabel.Text = "";
        EntryLabel.Visibility = Visibility.Collapsed;
        CompositionHint.Text = "";
        ExtractButton.Content = installer ? "安装包暂不支持提取" : "暂无可提取资源";
        RecognitionEvidence.Text = string.Join("\n", result.Notes);
        ShowLocalEngineMatches(null);
        UpdateScanCoExtractAction(_candidate);
        if (_candidate != null)
        {
            DetectionHeading.Text = "未确认入口，可尝试提取";
            DetectedGameTitle.Text = _candidate.Title;
            UpdateExtractButtonLabel(_candidate);
            RecognitionEvidence.Text = result.Guidance;
        }
        UpdateOutputPlan(true);
        RefreshUnknownTelemetryBanner();
    }

    private void InvalidateLocalEngineScan(IReadOnlySet<string> confirmedIds)
    {
        if (_localEngineScanStale || _lastScan is not { } scan || !scan.LocalEngineMatches.Any(match => !confirmedIds.Contains(match.Id))) return;
        _localEngineScanStale = true;
        UpdateScanProposalActions();
        RefreshUnknownTelemetryBanner();
        DetectionHeading.Text = "本机引擎库已更新";
        CandidateBox.Visibility = Visibility.Collapsed;
        DetectedGameTitle.Text = ActiveScanTitle(ActiveScanRoot() ?? scan.SelectedFolder);
        DetectedGameTitle.Visibility = Visibility.Visible;
        CandidateDetail.Text = "本次扫描命中的本机规则有变动，请重新扫描当前目录。";
        EntryLabel.Visibility = ScanParentButton.Visibility = RecognitionExpander.Visibility = ProgressPanel.Visibility = Visibility.Collapsed;
        CompositionHint.Text = RecognitionEvidence.Text = "";
        ShowLocalEngineMatches(null);
        UpdateScanCoExtractAction(null);
        ExtractButton.Content = "重新扫描当前目录  →";
        UpdateOutputPlan();
        if (_activeCoTargetKind == CoTargetKind.Scan) BindCoProject();
    }
    private void CandidateChanged(object sender, SelectionChangedEventArgs e)
    {
        _candidate = CandidateBox.SelectedItem as GameCandidate;
        UpdateScanProposalActions();
        RefreshUnknownTelemetryBanner();
        ShowLocalEngineMatches(_candidate);
        if (_candidate == null) { ExtractButton.IsEnabled = false; UpdateScanCoExtractAction(null); UpdateOutputPlan(); return; }
        SourceLabel.Text = _lastScan?.SelectedDiscImage ?? _candidate.Root;
        bool localRecipe = _candidate.ResolutionTier == LocalEngineResolution.Recipe;
        var inventory = new ScanSourceOverview(_candidate);
        bool incompleteProbe=inventory.Rows.Any(p=>!p.Temporary && (!p.DirectoryReadable || p.Sampled>p.Verified || p.RejectedEntries>0 || p.DirectoryIsPartial));
        DetectionHeading.Text = inventory.NeedsSourceReview ?? (localRecipe ? "命中本机引擎库（AI 解码方案）" :
            incompleteProbe && _candidate.CanExtract ? "已识别入口，部分封包待核验" : !_candidate.CanExtract && !_candidate.CanTrial && _candidate.CanStart ? "已找到可复查的资源来源" : _candidate.CanExtract ? "已找到可提取入口" :
            _candidate.Confidence == "unknown" ? "已定位疑似入口，引擎待确认" :
            _candidate.Confidence == "confirmed" ? "已识别引擎，提取模块待接入" : "已识别资源格式，暂不支持提取");
        RecognitionEvidence.Text = RecognitionDescription(_candidate, inventory.Rows);
        StatusText.Text = inventory.ProtectedXp3Review ?? (localRecipe ? "可在 AI 共解中复核并使用本机方案。" :
            incompleteProbe && _candidate.CanStart ? "已保留封包检查结果，逐项提取后将报告实际覆盖情况" : _candidate.CanExtract ? "已自动识别，核对后即可开始整理" :
            _candidate.Confidence == "unknown" ? "疑似入口已保留，引擎待分析" : "引擎识别与资源提取分别报告");
        EntryLabel.Visibility = Visibility.Visible;
        var sources=new[]{_candidate}.Concat(_candidate.AdditionalEntrances).SelectMany(c=>c.Packages.Concat(c.IndependentSources.Keys)
            .Concat(c.LooseScenarios).Concat(c.LooseVideos)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        CandidateDetail.Text = (inventory.Rows.Count > 0 ? inventory.Description + "\n" : "") +
            (localRecipe ? _candidate.Engine : _candidate.Detail) + "\n" + _candidate.Capability +
            (inventory.ProtectedXp3Review == null && sources>1?$"\n本次将合并提取 {sources:N0} 个来源，按入口保留文件和核验结果。":"");
        EntryLabel.Text = _candidate.RecommendedExe.Length > 0
            ? "推荐主程序：" + Path.GetFileName(_candidate.RecommendedExe) + "（仅识别，不运行）"
            : "按资源结构确定入口，不要求运行游戏。";
        UpdateOutputPlan(true);
        ExtractButton.IsEnabled = !_busy && _candidate.CanStart && _plannedOutput.Length > 0;
        CompositionHint.Text = !_candidate.CanExtract && !_candidate.CanTrial && _candidate.CanStart ? "将逐包记录实际导出情况，散装来源单独统计。" : _candidate.CanTrial ? "试提取会把找到的资源和检查报告写入本次输出目录。" : !_candidate.CanExtract ? "提取模块接入后，再按该游戏实际格式判断立绘与文案支持。" : _candidate.Engine.StartsWith("Softpal", StringComparison.Ordinal)
            ? "图片：解包后自动转 PNG，并按基底还原 PGD3 差分；原文件同时保留。"
            : "立绘：解包后检查本游戏的图层与已确认配方，可用时自动生成。";
        UpdateExtractButtonLabel(_candidate, inventory);
        UpdateScanCoExtractAction(_candidate, inventory);
        BindCoProject();
    }

    private static IEnumerable<LocalEngineMatch> LocalEngineMatchesOf(GameCandidate? candidate) => candidate == null ? []
        : candidate.LocalEngineMatches.Concat(candidate.AdditionalEntrances.SelectMany(entry => entry.LocalEngineMatches));

    private static string LocalEngineNames(IEnumerable<LocalEngineMatch> matches)
    {
        var names = matches.Select(AgentWorkspaceBrief.LocalEngineDescription).Distinct(StringComparer.Ordinal).Take(5).ToArray();
        return names.Length < 5 ? string.Join("、", names) : string.Join("、", names.Take(4)) + " 等";
    }

    private void ShowLocalEngineMatches(GameCandidate? candidate)
    {
        var matches = LocalEngineMatchesOf(candidate).ToArray();
        var mechanical = matches.Where(match => match.ResolutionTier == LocalEngineResolution.Mechanical).ToArray();
        var recipes = matches.Where(match => match.ResolutionTier == LocalEngineResolution.Recipe).ToArray();
        var notices = new List<string>(2);
        if (mechanical.Length > 0)
            notices.Add($"[本机引擎库] {LocalEngineNames(mechanical)} · 已试读，可随提取处理对应封包。");
        if (recipes.Length > 0)
            notices.Add($"[本机引擎库] {LocalEngineNames(recipes)} · AI 解码方案可在共解简报中查看。");
        LocalEngineMatchText.Text = string.Join("\n", notices);
        LocalEngineMatchPanel.Visibility = notices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CoExtractLocalRecipeButton.Visibility = recipes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private void UpdateScanCoExtractAction(GameCandidate? candidate, ScanSourceOverview? inventory = null)
    {
        var primary = (Style)FindResource("Primary");
        if (_localEngineScanStale || candidate == null)
        {
            ScanCoExtractButton.Visibility = Visibility.Collapsed;
            ScanCoExtractButton.ClearValue(StyleProperty);
            ExtractButton.Style = primary;
            return;
        }
        bool protectedXp3 = (inventory ?? new ScanSourceOverview(candidate)).ProtectedXp3Review != null;
        bool needsCoExtract = protectedXp3 || !candidate.CanExtract || candidate.ResolutionTier == LocalEngineResolution.Recipe;
        ScanCoExtractButton.Visibility = needsCoExtract ? Visibility.Visible : Visibility.Collapsed;
        if (needsCoExtract)
        {
            ScanCoExtractButton.Style = primary;
            ExtractButton.ClearValue(StyleProperty);
        }
        else
        {
            ScanCoExtractButton.ClearValue(StyleProperty);
            ExtractButton.Style = primary;
        }
    }

    private void UpdateExtractButtonLabel(GameCandidate candidate, ScanSourceOverview? inventory = null)
    {
        if (_localEngineScanStale) return;
        bool protectedXp3 = (inventory ?? new ScanSourceOverview(candidate)).ProtectedXp3Review != null;
        ExtractButton.Content = candidate switch
        {
            { CanTrial: true } when candidate.IndependentSources.Count > 0 => "提取可读资源  →",
            { CanTrial: true } => "尝试提取 PNG / WAV  →",
            { CanStart: false } => "此格式暂不支持提取",
            { CanExtract: false } => "复查并整理可读资源  →",
            _ when CanResume() => "继续提取并整理  →",
            _ when protectedXp3 => "仅提取可读部分",
            _ => "开始提取并整理  →"
        };
    }
    private static string StageLabel(string state) => state switch {
        "available" => "可用", "pending-verification" => "待验证", "partial" => "部分支持", "not-found" => "未发现",
        "unavailable" => "未支持", _ => "待确认"
    };
    private static string RecognitionDescription(GameCandidate candidate, IReadOnlyList<PackageCoverage> rows)
    {
        var confidence = candidate.Confidence == "confirmed" ? "多项依据确认" :
            candidate.Confidence == "probable" ? "格式候选，仍需核对" : candidate.ResolutionTier switch
            {
                LocalEngineResolution.Mechanical => "本机读取规则已通过试读",
                LocalEngineResolution.Recipe => "本机 AI 解码方案已匹配",
                _ => "未知引擎，仅定位候选"
            };
        string protection = PackageCoverage.ProtectionSummary(rows);
        return "识别结论：" + confidence + "\n\n" +
            string.Join("\n", candidate.Evidence.Select(e =>
                (e.Kind is LocalEngineResolution.Mechanical or LocalEngineResolution.Recipe ? "[本机引擎库] " : "") +
                e.Path + "： " + e.Description)) +
            (rows.Count==0?"":"\n\n封包检查：\n"+string.Join("\n",rows.Take(18).Select(p=>
                p.SourceRole=="unknown" || p.Xp3Protection != null || p.NeedsXp3CoExtraction ? CoverageSummary.Detail(p) : p.Source+" · "+(p.Temporary?"临时文件":!p.DirectoryReadable?"目录未读":p.Format.StartsWith("XP3",StringComparison.Ordinal)?
                    $"目录 {p.DirectoryEntries:N0} 项，抽验 {p.Verified}/{p.Sampled}，主体通过 {p.VerifiedContent} 项":$"目录 {p.DirectoryEntries:N0} 项")))+
                (rows.Count>18?"\n其余来源见导出的识别报告。":""))+
            (protection.Length > 0 ? "\n" + protection : "") +
            "\n\n支持范围：\n" + string.Join("\n", candidate.Stages.Select(s => s.Name + " · " + StageLabel(s.State) + " · " + s.Description)) +
            (candidate.Warnings.Count > 0 ? "\n\n需核对：\n" + string.Join("\n", candidate.Warnings) : "") +
            (CandidateExamples(candidate));
    }
    private static string CandidateExamples(GameCandidate candidate) => candidate.ResourceFileExamples.Count > 0
        ? "\n\n资源示例：\n" + string.Join("\n", candidate.ResourceFileExamples) : "";
    public void SaveScanReport(string file)
    {
        if (_lastScan == null) throw new InvalidOperationException("请先扫描游戏文件夹或光盘镜像。");
        if (_localEngineScanStale) throw new InvalidOperationException("本机规则有变动，请重新扫描后保存报告。");
        SaveManualScanReport(file, _lastScan, BlindRoundPaths.Current);
    }

    internal static void SaveManualScanReport(string file, ScanResult scan, BlindRoundPaths? round)
    {
        string source = string.IsNullOrWhiteSpace(scan.SelectedDiscImage) ? scan.SelectedFolder : scan.SelectedDiscImage;
        if (string.IsNullOrWhiteSpace(source)) throw new InvalidDataException("请重新扫描以确认游戏来源。");
        if (round != null)
        {
            round.SaveScanReport(source, file, scan);
            return;
        }
        string input = File.Exists(source) ? Path.GetDirectoryName(Path.GetFullPath(source))! : source;
        string report = AgentCommands.ReportDestination(file, true, null, input);
        AgentCommands.SaveReport(report, JsonSerializer.SerializeToUtf8Bytes(scan, DataJson.Options));
    }
    private void ExportScanReport(object sender, RoutedEventArgs e)
    {
        if (_lastScan == null || _busy) return;
        var dialog = new SaveFileDialog { Title = "保存引擎与入口识别报告", Filter = "JSON 报告|*.json",
            FileName = "蓝匣_入口识别报告.json", InitialDirectory = BlindRoundPaths.Current is { RoundId: not null } round
                ? round.Evidence : _settings.OutputBase };
        if (dialog.ShowDialog(this) == true)
        { try { SaveScanReport(dialog.FileName); StatusText.Text = "识别报告已保存：" + dialog.FileName; } catch(Exception ex) { ShowError(ex); } }
    }
    private bool CanResume()
    {
        if (_candidate == null || _lastOutput.Length == 0) return false;
        var file = Path.Combine(_lastOutput, "bluebox.project.json");
        try
        {
            if (!File.Exists(file)) return false;
            var d = DataJson.Load<ProjectDocument>(file);
            return !d.Imported && d.SourceRoot.Equals(_candidate.Root, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(d.SelectedDiscImage, _lastScan?.SelectedDiscImage, StringComparison.OrdinalIgnoreCase) &&
                (d.Status.StartsWith("已暂停", StringComparison.Ordinal) || d.Status.StartsWith("遇到问题", StringComparison.Ordinal) ||
                 d.Status.Contains("可继续",StringComparison.Ordinal) || d.Status=="处理中" ||
                 BlueBox.Core.Workflows.ProjectWorkflow.HasPendingStage(_lastOutput, d.ProjectId));
        }
        catch { return false; }
    }
    public void SetOutputFolder(string folder)
    {
        if (_busy) throw new InvalidOperationException("任务运行期间不能更改保存位置。");
        folder = Path.GetFullPath(folder);
        if (BlindRoundPaths.Current is { } round && !round.AllowsProjectFolder(folder))
        {
            StatusText.Text = $"本轮盲测项目请保存到 {round.Projects} 或其子目录。";
            return;
        }
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("保存文件夹不存在。");
        _settings.OutputBase = folder; _lastOutput = ""; UpdateOutputPlan(true);
        if (TryUpdateSettings(() => _settingsStore.SetOutputBase(folder))) RefreshRecent();
    }
    private void ChangeOutput(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dialog = new OpenFolderDialog { Title = "选择解包保存文件夹（将为本游戏创建独立子文件夹）", InitialDirectory = _settings.OutputBase };
        if (dialog.ShowDialog(this) == true) SetOutputFolder(dialog.FolderName);
    }
    private void UpdateOutputPlan(bool refresh = false)
    {
        OutputLabel.Text = _settings.OutputBase;
        if (_localEngineScanStale)
        {
            _plannedOutput = "";
            OutputProjectLabel.Text = "重新扫描后将按当前识别结果生成输出路径。";
            ExtractButton.IsEnabled = CanStartAction;
            return;
        }
        if (_candidate is not { CanStart: true })
        {
            _plannedOutput = ""; OutputProjectLabel.Text = "选定可提取的游戏后，将在这里创建游戏项目子文件夹。"; return;
        }
        try
        {
            if (CanResume()) _plannedOutput = _lastOutput;
            else if (refresh || _plannedOutput.Length == 0) _plannedOutput = ProjectOutput.Plan(_candidate, _settings.OutputBase);
            OutputProjectLabel.Text = "本次完整输出路径：" + _plannedOutput;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        { _plannedOutput = ""; OutputProjectLabel.Text = ex.Message; }
        ExtractButton.IsEnabled = !_busy && _plannedOutput.Length > 0;
    }
    private async void StartExtraction(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction) return;
        if (_localEngineScanStale && _lastScan is { } stale)
        {
            await ScanFolderAsync(stale.SelectedDiscImage ?? stale.SelectedFolder);
            return;
        }
        if (_candidate is not { CanStart: true }) return;
        var game = _candidate;
        UpdateOutputPlan();
        if (_plannedOutput.Length == 0) { StatusText.Text = "请先选择有效的解包保存文件夹。"; return; }
        if (!CanResume() && Directory.Exists(_plannedOutput))
        { StatusText.Text = "预览的输出目录已存在，请重新选择保存文件夹。"; return; }
        _lastOutput = _plannedOutput;
        bool autoCompose = AutoComposeBox.IsChecked == true;
        _settings.AutoCompose = autoCompose;
        if (TryUpdateSettings(() => _settingsStore.SetAutoCompose(autoCompose))) RefreshRecent();
        Busy(true); Home(); HeroPanel.Visibility = FeaturePanel.Visibility = Visibility.Collapsed; ProgressPanel.Visibility = Visibility.Visible; TaskBar.IsIndeterminate = false;
        _taskCancellation = new(); var token = _taskCancellation.Token;
        StatusText.Text = "正在独立提取并整理，原游戏目录保持只读。";
        try
        {
            var progress = new Progress<WorkProgress>(ReportProgress);
            var mode = File.Exists(Path.Combine(_lastOutput, ".bluebox-resume.json"))
                ? BlueBox.Core.Workflows.ExtractionMode.Resume : BlueBox.Core.Workflows.ExtractionMode.Default;
            var run = await ExtractWithTelemetryAsync(game, _lastOutput, progress, token, mode, _lastScan);
            var session = run.Project;
            await RecordTaskResultAsync(session);
            StatusText.Text = DescribeRun(run);
        }
        catch (OperationCanceledException)
        {
            ProgressStage.Text = "任务已暂停"; ProgressDetail.Text = "已导出部分保留，点击“继续提取并整理”恢复。";
            StatusText.Text = "已暂停，可继续";
            await RestoreSavedTaskAsync();
        }
        catch (Exception ex)
        {
            ShowError(ex);
            await RestoreSavedTaskAsync();
        }
        finally
        {
            Busy(false); TaskBar.IsIndeterminate = false;
            _taskCancellation?.Dispose(); _taskCancellation = null;
            if (_taskResultRoot != null && !CanResume()) UpdateOutputPlan(true);
            UpdateExtractButtonLabel(game);
        }
    }
    private async Task RecordTaskResultAsync(ProjectSession project)
    {
        SetTaskResult(project);
        if (CurrentPage != WorkspacePage.Library && !_closeRequested)
        {
            var view = await PrepareRefreshAsync(project);
            if (view != null && CurrentPage != WorkspacePage.Library && !_closeRequested) ShowPreparedSession(view, false);
        }
        if (CoverageSummary.HasOutput(project)) Remember(project);
    }

    private async Task RestoreSavedTaskAsync()
    {
        if (!File.Exists(Path.Combine(_lastOutput, "bluebox.project.json"))) return;
        try { await RecordTaskResultAsync(await Task.Run(() => ProjectRepository.OpenForBrowse(_lastOutput))); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { }
    }
    private async void RecheckProject(object sender,RoutedEventArgs e)
    {
        if(!CanChangeProject || !ProjectBrowseView.CanRecheckSource(_session))return;
        if (sender == RecheckButton)
        {
            RecheckButton.ContextMenu.IsOpen = true;
            return;
        }
        var mode = ((sender as MenuItem)?.Tag as string) switch
        {
            "retry-failed" => BlueBox.Core.Workflows.ExtractionMode.RetryFailed,
            "verify" => BlueBox.Core.Workflows.ExtractionMode.SkipExisting,
            _ => BlueBox.Core.Workflows.ExtractionMode.Resume
        };
        var previous=_session!;
        Busy(true);_taskCancellation=new();
        var token=_taskCancellation.Token;
        PgdCancelButton.Content="暂停补提";PgdCancelButton.Visibility=Visibility.Visible;
        var progress=new Progress<WorkProgress>(p=>StatusText.Text=p.Stage+" · "+p.Message);
        try{
            string input = previous.Document.SelectedDiscImage ?? previous.Document.SourceRoot;
            StatusText.Text = previous.Document.SelectedDiscImage == null ? "正在复查原游戏目录…" : "正在复查原光盘镜像…";
            var scan=await Task.Run(()=>CreateGameScanner().Scan(input,progress,token),token);
            var candidates=scan.Candidates.Concat(scan.TrialFolder==null?[]:new[]{scan.TrialFolder});
            var source=candidates.FirstOrDefault(c=>Path.TrimEndingDirectorySeparator(Path.GetFullPath(c.Root)).Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(previous.Document.SourceRoot)),StringComparison.OrdinalIgnoreCase) &&
                c.Engine.Equals(previous.Document.Engine,StringComparison.OrdinalIgnoreCase) && c.CanStart);
            if(source==null){StatusText.Text="在原始来源中未找到本项目的提取入口。";return;}
            if (mode == BlueBox.Core.Workflows.ExtractionMode.Resume &&
                !File.Exists(Path.Combine(previous.Root, ".bluebox-resume.json")))
            {
                var issues = await Task.Run(() => ProjectRepository.PreviewResourceRepairs(previous.Root, token), token);
                if (issues.Count != 0) { StatusText.Text = $"发现 {issues.Count} 项路径或内容差异，请先打开“检查资源路径”。"; return; }
                if (!CanRestartLegacyProject()) return;
                mode = BlueBox.Core.Workflows.ExtractionMode.Default;
            }
            var run=await ExtractWithTelemetryAsync(source,previous.Root,progress,token,mode,scan);
            if (run.Execution.Action is not ("needs-resume" or "no-retryable" or "skipped")) await Refresh(run.Project);
            StatusText.Text=DescribeRun(run);
        }
        catch(OperationCanceledException){
            await RefreshSaved();StatusText.Text="补提已暂停，已有导出可继续使用。";
        }
        catch(Exception ex){await RefreshSaved();ShowError(ex);}
        finally{
            PgdCancelButton.Visibility=Visibility.Collapsed;PgdCancelButton.Content="暂停转换";
            _taskCancellation.Dispose();_taskCancellation=null;Busy(false);
        }
        async Task Refresh(ProjectSession result){
            await RefreshDisplayedSessionAsync(previous, result, false);
            if(_taskResultRoot==result.Root)SetTaskResult(result);
            if(CoverageSummary.HasOutput(result)) Remember(result);
        }
        async Task RefreshSaved(){
            try{await Refresh(await Task.Run(()=>ProjectRepository.OpenForBrowse(previous.Root)));}
            catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException){}
        }
    }
    private static bool CanParseText(ProjectSession? session) => session is { Document.Imported: false } &&
            ProjectTextService.CanReparse(session);
    private async void ParseCurrentText(object sender, RoutedEventArgs e)
    {
        if (!CanChangeProject || !CanParseText(_session)) return;
        var displayed = _session!; Busy(true); _taskCancellation = new();
        var token = _taskCancellation.Token;
        PgdCancelButton.Content = "暂停解析"; PgdCancelButton.Visibility = Visibility.Visible;
        try
        {
            var project = await StrictProjectAsync(displayed, token);
            var progress = new Progress<WorkProgress>(p => StatusText.Text =
                p.Stage + " · " + p.Current + " / " + p.Total);
            var report = await Task.Run(() => ProjectTextService.Run(project, progress, token), token);
            if(File.Exists(Path.Combine(project.Root,ProjectOrganizer.Folder,"整理报告.json")))
                await Task.Run(() => ProjectOrganizer.Run(project, progress, token), token);
            await RefreshDisplayedSessionAsync(displayed, project, true, "story");
            Remember(project); StatusText.Text = ProjectTextService.Summary(project.Document) +
                (report.Errors.Count > 0 ? "；部分文件需核对诊断报告" : "");
        }
        catch (OperationCanceledException) { StatusText.Text = "文案解析已暂停，原始资源保留，可重新解析。"; }
        catch (Exception ex) { ShowError(ex); }
        finally
        { PgdCancelButton.Visibility = Visibility.Collapsed; PgdCancelButton.Content = "暂停转换";
            _taskCancellation?.Dispose(); _taskCancellation = null; Busy(false); }
    }
    private bool _pgdConversionActive;
    private async void ConvertCurrentPgd(object sender, RoutedEventArgs e)
    {
        if (!CanChangeProject || _session is not { Document.Imported: false }) return;
        var displayed = _session; _pgdConversionActive = true; Busy(true); _taskCancellation = new();
        var token = _taskCancellation.Token;
        ProjectSession project = displayed;
        PgdCancelButton.Visibility = Visibility.Visible;
        try
        {
            project = await StrictProjectAsync(displayed, token);
            var progress = new Progress<WorkProgress>(p => {
                StatusText.Text = p.Message + " · " + p.Current.ToString("N0") + " / " + p.Total.ToString("N0");
            });
            var report = await Task.Run(() => PgdConversionService.Run(project, progress, token), token);
            if(File.Exists(Path.Combine(project.Root,ProjectOrganizer.Folder,"整理报告.json")))
                await Task.Run(() => ProjectOrganizer.Run(project, progress, token), token);
            await RefreshDisplayedSessionAsync(displayed, project, true);
            Remember(project); StatusText.Text = report.Status;
        }
        catch (OperationCanceledException)
        { await RefreshDisplayedSessionAsync(displayed, project, true);
            Remember(project); StatusText.Text = project.Document.ImageConversionStatus; }
        catch (Exception ex) { ShowError(ex); }
        finally
        {
            _pgdConversionActive = false; PgdCancelButton.Visibility = Visibility.Collapsed;
            _taskCancellation?.Dispose(); _taskCancellation = null; Busy(false);
        }
    }
    private void CancelTask(object sender, RoutedEventArgs e)
    {
        if (_openCancellation != null)
        {
            CancelOpening(); OpenCancelButton.IsEnabled = false; StatusText.Text = "正在取消打开项目…";
            return;
        }
        _taskCancellation?.Cancel(); CancelButton.IsEnabled = false; ProgressDetail.Text = "正在保留已完成记录，请稍候…";
        if (_pgdConversionActive) StatusText.Text = "正在保存 PGD 转换进度，请稍候…";
    }
    private void ReportProgress(WorkProgress p)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.Invoke(() => ReportProgress(p)); return; }
        ProgressStage.Text = p.Stage; ProgressDetail.Text = p.Message +
            (p.Total > 0 ? "    " + p.Current.ToString("N0") + " / " + p.Total.ToString("N0") : "");
        TaskBar.IsIndeterminate = p.Total == 0; if (p.Total > 0) TaskBar.Value = p.Percent;
    }
    private async void OpenExisting(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var d = new OpenFolderDialog { Title = "选择蓝匣项目或已有解包结果文件夹" };
        if (d.ShowDialog(this) == true) await OpenProjectAsync(d.FolderName);
    }
    private async void OpenRecent(object sender, RoutedEventArgs e)
    {
        if (!_busy && sender is Button { DataContext: RecentProject record } && _settings.Recent.Contains(record))
            await OpenProjectAsync(record.Root, record);
    }
    private async void RelocateRecent(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction || _renderMode || sender is not Button { DataContext: RecentProject record } ||
            !_settings.Recent.Contains(record)) return;
        var dialog = new OpenFolderDialog { Title = "选择该蓝匣项目的新位置" };
        if (dialog.ShowDialog(this) != true) return;
        string target = dialog.FolderName;
        using var relocation = new CancellationTokenSource();
        _taskCancellation = relocation;
        Busy(true);
        try
        {
            string? confirmedId = record.ProjectId;
            if (confirmedId == null)
            {
                var candidate = await Task.Run(() => ProjectRepository.ReadLibraryHeader(target));
                if (_closeRequested || MessageBox.Show(this,
                    $"旧记录「{record.Title}」未保存项目 ID。\n原目录：{record.Root}\n\n新目录：{target}\n" +
                    $"「{candidate.Title}」 · {candidate.Engine} · {candidate.AssetCount:N0} 个资源 · {candidate.DialogueCount:N0} 行台词\n\n确认是同一项目并更新记录？",
                    "核对旧项目", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                confirmedId = candidate.ProjectId;
            }
            StatusText.Text = "正在核验项目索引和资源路径…";
            var updated = await Task.Run(() => _settingsStore.Relocate(record, target, confirmedId, relocation.Token),
                relocation.Token);
            _settings.Recent = updated.Recent;
            ForgetPendingRegistration(record.Root);
            RefreshRecent();
        }
        catch (OperationCanceledException) when (relocation.IsCancellationRequested)
        { StatusText.Text = "已取消重新定位。"; return; }
        catch (Exception error) { ShowError(error); return; }
        finally { _taskCancellation = null; Busy(false); }
        var relocated = _settings.Recent.FirstOrDefault(item => RecentProject.SameRoot(item.Root, target));
        if (relocated != null) await OpenProjectAsync(target, relocated);
    }
    private void DeleteRecent(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { DataContext: RecentProject record } || !_settings.Recent.Contains(record)) return;
        var answer = MessageBox.Show(this,
            $"将从蓝匣资源库移除「{record.Title}」的记录。不会删除磁盘上的项目文件夹或任何已提取文件。",
            "删除记录", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes) RemoveRecentRecord(record.Root);
    }
    private void AssetSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_bindingResults || _busy || _session == null || ProjectBrowseView.IsText(_visibleFilter)) return;
        if (AssetList.SelectedItem is AssetRecord asset) ShowAsset(asset);
        else ClearPreview();
    }

    private void ShowAsset(AssetRecord asset)
    {
        ClearPreview();
        _previewAsset = asset;
        _selectedFile = asset.CanPreview ? asset.PreviewPath : asset.RawPath;
        PreviewTitle.Text = asset.DisplayName; PreviewMeta.Text = asset.BrowseCategory + " · " + asset.Package + " · " + asset.DisplaySize +
            (asset.Dependency.Length > 0 ? "\n基底：" + asset.Dependency : "") + (asset.CategoryEvidence.Length>0?"\n分类依据："+asset.CategoryEvidence:"");
        if(asset.HgFrames!=null && asset.Error.Length>0)PreviewMeta.Text+="\n"+asset.Error;
        if(asset.HgFrames is {Count:>1} frames)PreviewMeta.Text+="\n共 "+frames.Count+" 帧，打开所在文件夹可查看全部 PNG。";
        RevealButton.IsEnabled = File.Exists(_selectedFile);
        if (asset.DynamicPortraits?.FirstOrDefault(member => member.Summary != null) is { Summary: { } model } primary)
        {
            if (_session is { } project && DynamicPortraitModels.OrganizedPrimaryPath(project.Root,primary) is { } organized)
            {
                _selectedFile=organized;
                RevealButton.Content="模型文件位置";
                RevealButton.IsEnabled=true;
            }
            var summary = new StringBuilder().AppendLine($"{model.Format} · 模型版本 {model.Version}");
            if (model.CanvasWidth is int width && model.CanvasHeight is int height)
                summary.AppendLine($"画布 {width} × {height}");
            summary.AppendLine($"纹理图集 {model.TextureCount:N0} · 动作 {model.MotionCount:N0} · 表情 {model.ExpressionCount:N0}");
            PreviewMeta.Text+="\n"+summary.ToString().TrimEnd()+$" · 关联文件 {model.Files.Count:N0}";
            if(model.PreviewSkipReason is { Length:>0 } reason)summary.AppendLine("静态预览待核 · "+reason);
            summary.AppendLine().AppendLine($"关联文件 {model.Files.Count:N0}");
            foreach (string file in model.Files) summary.AppendLine(file);
            TextPreview.Text = summary.ToString();
            TextPreview.Visibility = Visibility.Visible;
            EmptyPreview.Visibility = Visibility.Collapsed;
            if(model.PreviewAssetId is { } id)
            {
                if(_session is { } current && _browse?.FindPortraitPreview(id) is { } image && DynamicPortraitModels.IsPreviewFor(asset,primary,image))
                    _ = LoadPortraitPreviewAsync(current,asset,image,asset,model);
                else PreviewMeta.Text+="\n无法核对预览来源，已保留模型摘要。";
            }
        }
        else if (DynamicPortraitModels.IsGeneratedPreview(asset))
        {
            if(_session is { } current && asset.DynamicPortraits is { Count:1 } members &&
                _browse?.FindPortraitPrimary(members[0].ModelId) is { } source &&
                source.DynamicPortraits?.Any(member=>DynamicPortraitModels.IsPreviewFor(source,member,asset))==true)
                _ = LoadPortraitPreviewAsync(current,asset,asset,source,null);
            else PreviewHint.Text="无法核对预览来源。";
        }
        else if (asset.Kind == "image" && asset.CanPreview)
        {
            try { PreviewImage.Source = ImageTools.Load(asset.PreviewPath, 1200); ImageFrame.Visibility = Visibility.Visible; EmptyPreview.Visibility = Visibility.Collapsed; }
            catch (Exception ex) { PreviewHint.Text = "无法预览该图像：" + ex.Message; }
        }
        else if (asset.Kind == "video")
        {
            PreviewHint.Text = VideoStatus(asset);
            BrowseVideoButton.Visibility = Visibility.Visible;
        }
        else if (asset.Kind == "audio") SetVoices([asset.RawPath], "▶  试听音频");
        else if (asset.Kind == "script" && (asset.BrowseCategory == "Meta文档" ||
            Path.GetExtension(asset.RawPath).ToLowerInvariant() is ".txt" or ".csv" or ".ini"))
        {
            try
            {
                if (new FileInfo(asset.RawPath).Length <= 2 * 1024 * 1024)
                {
                    string text;
                    if (asset.BrowseCategory == "Meta文档")
                    {
                        Encoding encoding = asset.MetaScriptDrops?.Any(drop => drop.TextEncoding == "utf-16le") == true ?
                            new UnicodeEncoding(false, false, true) : new UTF8Encoding(false, true);
                        using var reader = new StreamReader(asset.RawPath, encoding, detectEncodingFromByteOrderMarks: true);
                        text = reader.ReadToEnd();
                    }
                    else
                    {
                        var bytes = File.ReadAllBytes(asset.RawPath);
                        try { text = new UTF8Encoding(false, true).GetString(bytes); } catch { text = DataJson.Japanese.GetString(bytes); }
                    }
                    TextPreview.Text = text; TextPreview.Visibility = Visibility.Visible; EmptyPreview.Visibility = Visibility.Collapsed;
                }
            } catch (Exception ex) { PreviewHint.Text = "原文件已保留：" + ex.Message; }
        }
        else PreviewHint.Text = asset.Kind == "image" ? asset.State + "。\n可以打开已有 PNG 导出结果浏览。" :
            "已保存原文件，可打开文件位置查看。";
    }
    private void StorySelected(object sender, SelectionChangedEventArgs e)
    {
        if (_bindingResults || _busy || _session == null || !ProjectBrowseView.IsText(_visibleFilter)) return;
        if (StoryList.SelectedItem is DialogueLine line)
        {
            if (!ReferenceEquals(line, _previewLine)) ShowStoryLine(line);
        }
        else ClearPreview();
        RefreshAuxiliaryScopes();
    }

    private void ShowStoryLine(DialogueLine line)
    {
        ClearPreview();
        _previewLine = line;
        PreviewTitle.Text = line.DisplaySpeaker;
        ShowStoryText(line);
        if (line.VoicePaths.Count > 0) SetVoices(line.VoicePaths, "▶  播放原语音");
        else if(line.VoiceCandidatePath.Length>0)SetVoices([line.VoiceCandidatePath],"▶  试听候选配音");
        else if(line.IndexedVoiceEntries.Count>0)AudioStatus.Text="语音在封包目录中有匹配，资源尚未完成解码。";
        else AudioStatus.Text = line.VoiceStatus == "no-voice-sentinel" ? "脚本标记此处没有语音。" : "该条记录没有可播放的确定语音引用。";
    }

    private void ShowStoryText(DialogueLine line)
    {
        OriginalTextPreview.Clear();
        OriginalTextPreview.Visibility = Visibility.Collapsed;
        OriginalTextColumn.Width = new GridLength(0);
        PreviewMeta.Text = line.SequenceLabel + " · " + (line.SourceScript.Length > 0 ? line.SourceScript + (line.SourceLine>0?":"+line.SourceLine:" · 偏移 "+line.ScriptOffset) + "\n" : "") + line.Id + (line.VoiceEvidence is {Length:>0} evidence?"\n"+evidence:"");
        if (line.SourceLayer is "main" or "patch" or "external")
        {
            string layer = line.SourceLayer switch { "patch" => "更新补丁", "external" => "外置语言", _ => "主剧本原版" };
            PreviewMeta.Text += $"\n{layer} · {line.SourceScope} · 偏移 {line.ScriptOffset}";
            if (line.VoiceName.Length > 0) PreviewMeta.Text += "\n原语音引用　" + line.VoiceName;
        }
        if (line.IsMainStoryText && _browse?.Sources is { } sources)
            PreviewMeta.Text += "\n剧本来源　" + ProjectBrowseView.SourceLabel(sources.Group(line));
        if(line.SpeakerEvidence is {Length:>0} speakerEvidence)PreviewMeta.Text+="\n"+speakerEvidence;
        if(line.DisplayPage is { } page)PreviewMeta.Text+=$"\n整页配音，第 {page.Part}/{page.Parts} 个显示片段　"+string.Join("、",page.Macros.Select(d=>d.Script+" 第 "+d.StartLine+" 行"));
        if(line.VoiceCall is { } call)PreviewMeta.Text+="\n"+call.Operation+"　"+call.Script+(call.ByteOffset is int offset?$" @0x{offset:X}":call.Line is int n?$" 第 {n} 行":"")+"　"+call.Reference;
        if(line.IndexedVoiceEntries.Count>0)PreviewMeta.Text+="\n封包内语音："+string.Join("、",line.IndexedVoiceEntries);
        TextPreview.Text = line.Original;
        var readings = _visibleFilter == "patch-text" ? ProjectBrowseView.TranslationReadings(line, _visibleTranslationLanguage).ToArray() : [];
        if (readings.Length > 0)
        {
            string label = _session?.Document.Engine == "Ren'Py" ? "译文" : "汉化";
            TextPreview.Text = string.Join("\n\n", readings.Select(p => LanguageHeading("译文", p.Language, label) + "　" +
                line.TranslationSpeakerLabel(p) + "\n" + p.Text + (p.PsbReference is { } linked ? "\n" + linked.Caption : "")));
            if (!line.PatchOnly && readings.Any(p => !string.IsNullOrWhiteSpace(p.Language)))
            {
                OriginalTextPreview.Text = LanguageHeading("原文", line.OriginalLanguage) + "　" + line.OriginalSpeakerLabel + "\n" + line.Original;
                OriginalTextPreview.Visibility = Visibility.Visible;
                OriginalTextColumn.Width = new GridLength(1, GridUnitType.Star);
            }
            else TextPreview.Text+=line.PatchOnly?"\n\n原句待核对":"\n\n原文　"+line.OriginalSpeakerLabel+"\n"+line.Original;
            if(line.PatchOnly && line.PatchSuggestion is { } suggestion){
                TextPreview.Text+="\n\nE5 候选原句（待核对）　"+suggestion.Speaker+"\n"+suggestion.Text;
                PreviewMeta.Text+="\n候选来源："+suggestion.Script+" · 第 "+suggestion.Line+" 行 · "+suggestion.Id;
            }
            PreviewMeta.Text+="\n"+string.Join("\n",readings.Select(p=>p.Script+" · "+(p.Location.Length>0?p.Location:"第 "+p.Line+" 行")+" · "+p.Evidence));
        }
        if(line.PsbReference is { } reference){
            TextPreview.Text+="\n\n"+reference.Caption;
            PreviewMeta.Text+="\n同条消息　"+line.SourceScope+" · "+reference.Reader+" · 日版显示原稿待核对";
        }
        if (_visibleTranslationLanguage == null && line.ScriptVariants is { } variants)
            foreach (var variant in variants.Where(variant => !EmbeddedMultilingualText.IsCoveredVariant(line, variant)))
                TextPreview.Text += $"\n\n脚本版本 {variant.Slot + 1}　{variant.Speaker}\n{variant.Text}";
        TextPreview.Visibility = Visibility.Visible; EmptyPreview.Visibility = Visibility.Collapsed;
    }

    private static string LanguageHeading(string caption, string? language, string? fallback = null) => string.IsNullOrWhiteSpace(language)
        ? fallback ?? caption : $"{caption} [{EmbeddedMultilingualText.LanguageDisplayName(language)}]";
    private void RevealSelected(object sender, RoutedEventArgs e)
    {
        var file = _selectedFile.Length > 0 ? _selectedFile : VoiceBox.SelectedItem as string;
        if (file == null || !File.Exists(file)) return;
        try { using var process = Process.Start(new ProcessStartInfo("explorer.exe") {
            Arguments = "/select,\"" + file.Replace("\"", "") + "\"", UseShellExecute = true }); }
        catch (Exception error) { ShowError(error); }
    }
    private static bool NeedsOrganizationUpdate(ProjectSession project) =>
        project.Document.OrganizerRevision<ProjectOrganizer.Revision || ProjectTextService.NeedsVoiceUpgrade(project);
    private async void BrowseOrganized(object sender,RoutedEventArgs e)
    {
        if(!CanChangeProject || _session is not { Document.Imported:false } project)return;
        string path=Path.Combine(project.Root,ProjectOrganizer.Folder);
        if(NeedsOrganizationUpdate(project) || !File.Exists(Path.Combine(path,"整理报告.json")))await OrganizeAsync(project);
        if(!_renderMode && CurrentPage==WorkspacePage.Results && _session is { } active && active.Root==project.Root &&
            !NeedsOrganizationUpdate(active) && File.Exists(Path.Combine(path,"整理报告.json")))
        {
            try { using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (Exception error) { ShowError(error); }
        }
    }
    private async void Reorganize(object sender,RoutedEventArgs e)
    {
        if(_session is { Document.Imported:false } project)await OrganizeAsync(project);
    }
    private async Task OrganizeAsync(ProjectSession displayed)
    {
        if (!CanChangeProject || !ReferenceEquals(_session, displayed)) return;
        Busy(true);_taskCancellation=new();PgdCancelButton.Content="暂停整理";PgdCancelButton.Visibility=Visibility.Visible;
        var token = _taskCancellation.Token;
        StatusText.Text="正在核验音轨并准备分类…";
        try{
            var project = await StrictProjectAsync(displayed, token);
            var progress=new Progress<WorkProgress>(p=>StatusText.Text=$"整理 {p.Message}　{p.Current:N0} / {p.Total:N0}");
            if(ProjectTextService.NeedsVoiceUpgrade(project)){
                var parsed=await Task.Run(()=>ProjectTextService.Run(project,progress,token),token);
                if(parsed.Errors.Count>0 || ProjectTextService.NeedsVoiceUpgrade(project))throw new IOException(parsed.Errors.FirstOrDefault()??"原脚本暂时无法重新解析，旧整理结果已保留。");
            }
            await Task.Run(()=>ProjectOrganizer.Run(project,progress,token),token);
            await RefreshDisplayedSessionAsync(displayed, project, true);
            StatusText.Text=project.Document.OrganizationStatus;
        }catch(OperationCanceledException){StatusText.Text="整理已暂停，可再次整理。";}
        catch(Exception ex){ShowError(ex);}
        finally{PgdCancelButton.Visibility=Visibility.Collapsed;PgdCancelButton.Content="暂停转换";_taskCancellation.Dispose();_taskCancellation=null;Busy(false);}
    }
    private void RevealSceneAudio(object sender,RoutedEventArgs e)
    {
        if(_session==null)return;
        string path=Path.Combine(_session.Root,"诊断","场景音频索引.html");
        if(!File.Exists(path)){StatusText.Text="重新解析文案可生成场景音频索引。";return;}
        try{using var process=Process.Start(new ProcessStartInfo("explorer.exe","/select,\""+path+"\""){UseShellExecute=true});}
        catch(Exception ex){ShowError(ex);}
    }
    private void OpenProjectFolder(object sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        try { using var process = Process.Start(new ProcessStartInfo(_session.Root) { UseShellExecute = true }); }
        catch (Exception error) { ShowError(error); }
    }
    private async void ExportDialogue(object sender, RoutedEventArgs e)
    {
        bool includeAux = ExportIncludeAuxBox.IsChecked == true;
        if (!CanExportDialogue(includeAux)) return;
        if (_session is not { Lines.Count: > 0 } displayed) { StatusText.Text = "本项目尚无已解析台词。"; return; }
        bool patch = _visibleFilter == "patch-text";
        string? sourceLayer = ProjectBrowseView.SelectedLayer(_visibleFilter);
        string? route = RoutePicker.Visibility == Visibility.Visible && RoutePicker.SelectedIndex > 0 ? RoutePicker.SelectedItem as string : null;
        string? language = SelectedTranslationLanguage(_visibleFilter);
        var version = SelectedStoryVersion(_visibleFilter);
        string requested = _auxLanguage;
        await ExportReviewedTextAsync(displayed, new UTF8Encoding(true), includeAux, async (project, token) =>
        {
            AuxiliaryExportReview? review = null;
            if (includeAux)
            {
                try
                {
                    review = await Task.Run(() => CheckAuxiliaryExport(project, requested, patch, route, language, sourceLayer, version, token), token);
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    token.ThrowIfCancellationRequested();
                    if (MessageBox.Show(this, "无法读取辅助译文，未写入文件。是否另行导出不含辅助译文的台词？",
                        "辅助译文读取失败", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                        return null;
                }
                token.ThrowIfCancellationRequested();
                if (review != null)
                {
                    if (review.Total == 0) throw new InvalidDataException("当前范围没有可导出的台词，请调整筛选。");
                    if (review.Hits == 0)
                    {
                        if (MessageBox.Show(this, review.Summary + "\n是否导出不含辅助译文的台词？", "所选语言没有匹配译文",
                            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                            return null;
                        review = null;
                    }
                    else if (MessageBox.Show(this, review.Summary + "\n是否导出当前可用译文？未匹配的行只保留原有内容。",
                        "核对辅助译文", MessageBoxButton.YesNo, MessageBoxImage.Information,
                        review.Hits == review.Total && review.Bad == 0 ? MessageBoxResult.Yes : MessageBoxResult.No) != MessageBoxResult.Yes)
                        return null;
                }
            }
            token.ThrowIfCancellationRequested();
            string? auxLanguage = review == null ? null : requested;
            var dialog = new SaveFileDialog { Filter = "文本文件|*.txt",
                FileName = DialogueExportFileName(displayed.Document.Title, language, auxLanguage, version) };
            if (dialog.ShowDialog(this) != true) return null;
            string status = review?.Summary ?? (includeAux ? "未附辅助译文。" : "");
            return new TextExportPlan(dialog.FileName, "台词已导出。" + status,
                p => DialogueExportRows(p, patch, route, language, review?.Snapshot, auxLanguage, sourceLayer, version));
        });
    }

    internal sealed record AuxiliaryExportReview(string Language, int Total, int Hits, AuxiliaryTranslationSnapshot Snapshot)
    {
        internal int Bad => Snapshot.Diagnostics.Count;
        internal string Summary => $"{EmbeddedMultilingualText.LanguageDisplayName(Language)} · 台词 {Total:N0} 条 · " +
            $"匹配辅助译文 {Hits:N0} 条 · 译文文件损坏记录 {Bad:N0} 条";
    }

    internal static AuxiliaryExportReview CheckAuxiliaryExport(ProjectSession project, string requested, bool patch = false,
        string? route = null, string? language = null, string? sourceLayer = null,
        StorySelection version = StorySelection.All, CancellationToken token = default)
    {
        var snapshot = new AuxiliaryTranslationStore(project).Load();
        var sources = ExportSources(project, sourceLayer, version);
        string? selected = patch ? EmbeddedMultilingualText.CanonicalLanguageBucket(language) : null;
        int total = 0, hits = 0;
        foreach (var row in ExportSelection(project, patch, route, sourceLayer, version, sources))
        {
            token.ThrowIfCancellationRequested();
            if (selected != null && !ProjectBrowseView.TranslationReadings(row, selected).Any()) continue;
            total++;
            if (!row.PatchOnly && snapshot.TryGet(row, requested, out _)) hits++;
        }
        return new(requested, total, hits, snapshot);
    }

    private static IEnumerable<DialogueLine> ExportSelection(ProjectSession project, bool patch, string? route, string? sourceLayer,
        StorySelection version, StorySources? sources)
    {
        var lines = project.Lines.Where(l => patch ? l.HasPatchText && !l.IsSeparateStoryLayer :
            sourceLayer == null ? l.IsMainStoryText : l.IsSeparateStoryLayer && l.SourceLayer == sourceLayer);
        if (version != StorySelection.All) lines = lines.Where(l => sources!.Includes(l, version));
        return route == null ? lines : lines.Where(l => l.StoryRoute == route);
    }

    private static string VersionSuffix(StorySelection version) =>
        version == StorySelection.All ? "" : "_" + ProjectBrowseView.SourceLabel(version);

    internal static string DialogueExportFileName(string title, string? language, string? auxiliaryLanguage = null,
        StorySelection version = StorySelection.All) =>
        SafeFiles.Slug(title) + "_台词" + VersionSuffix(version) +
        (language == null ? "" : "_" + EmbeddedMultilingualText.LanguageDisplayName(language)) +
        (string.IsNullOrWhiteSpace(auxiliaryLanguage) ? "" : "_附辅助译文_" + EmbeddedMultilingualText.LanguageDisplayName(auxiliaryLanguage)) +
        ".txt";

    internal static IEnumerable<string> DialogueExportRows(ProjectSession project, bool patch, string? route, string? language = null) =>
        DialogueExportRows(project, patch, route, language, null, null);

    internal static IEnumerable<string> DialogueExportRows(ProjectSession project, bool patch, string? route, string? language,
        AuxiliaryTranslationSnapshot? auxiliary, string? auxiliaryLanguage, string? sourceLayer = null,
        StorySelection version = StorySelection.All)
    {
        string label = project.Document.Engine == "Ren'Py" ? "译文　" : "汉化　";
        string? selected = patch ? EmbeddedMultilingualText.CanonicalLanguageBucket(language) : null;
        var sources = ExportSources(project, sourceLayer, version);
        foreach (var line in ExportSelection(project, patch, route, sourceLayer, version, sources))
        {
            var readings = patch ? ProjectBrowseView.TranslationReadings(line, selected).ToArray() : [];
            if (selected != null && readings.Length == 0) continue;
            string auxSuffix = "";
            if (auxiliary != null && !string.IsNullOrWhiteSpace(auxiliaryLanguage) && !line.PatchOnly &&
                auxiliary.TryGet(line, auxiliaryLanguage, out var auxEntry))
            {
                auxSuffix = $"\n辅助译文 [{EmbeddedMultilingualText.LanguageDisplayName(auxEntry.TargetLanguage)}]　{auxEntry.TranslatedText}";
            }
            yield return (sources != null ? "【" + ProjectBrowseView.SourceLabel(sources.Group(line)) + "】" : "") +
                (line.StorySection.Length > 0 ? line.SequenceLabel + "　" : "") + "[" + line.Id + "] " + line.DisplaySpeaker + "：" +
                (line.OriginalLanguage is { Length: > 0 } originalLanguage ? $" [{originalLanguage}] " : "") + (line.PatchOnly && sourceLayer == null ? "原句待核对" : line.Original) +
                (readings.Length > 0 ? "\n" + string.Join("\n", readings.Select(p => (p.Language is { Length: > 0 } locale ? $"译文 [{locale}]　" : label) +
                    line.TranslationSpeakerLabel(p) + "　" + p.Text + " [" + p.Script + "]" + (p.PsbReference is { } pr ? "\n" + pr.Caption : ""))) : "") +
                auxSuffix +
                (line.PsbReference is { } reference ? "\n" + reference.Caption + "\n日版显示原稿待核对　" + line.SourceScope : "") +
                (patch && line.PatchSuggestion is { } hint ? "\nE5 候选原句（待核对）　" + hint.Text + " [" + hint.Script + " · 第 " + hint.Line + " 行]" : "") +
                (line.VoiceName.Length > 0 ? "\n[" + line.VoiceLabel + "] " + line.VoiceName : "");
        }
    }
    private async void ExportTranslationTemplate(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (_session is not { Lines.Count: > 0 } displayed) { StatusText.Text = "本项目尚无已解析台词。"; return; }
        string? language = SelectedTranslationLanguage(_visibleFilter);
        string? sourceLayer = ProjectBrowseView.SelectedLayer(_visibleFilter);
        var version = SelectedStoryVersion(_visibleFilter);
        var dialog = new SaveFileDialog { Filter = "JSONL 翻译模板|*.jsonl", FileName = SafeFiles.Slug(displayed.Document.Title) + "_翻译模板" + VersionSuffix(version) + ".jsonl" };
        if (dialog.ShowDialog(this) != true) return;
        await ExportProjectTextAsync(displayed, dialog.FileName, new UTF8Encoding(false), "翻译模板已导出。",
            project => TranslationTemplateRows(project, language, sourceLayer, version));
    }

    internal static IEnumerable<string> TranslationTemplateRows(ProjectSession project) =>
        TranslationTemplateRows(project, null);

    private static StorySources? ExportSources(ProjectSession project, string? sourceLayer, StorySelection version)
    {
        var sources = sourceLayer == null ? StorySources.Read(project) : null;
        if (version != StorySelection.All && sources == null)
            throw new InvalidDataException("剧本来源发生变化，请重新打开项目后选择版本。");
        return sources;
    }

    internal static IEnumerable<string> TranslationTemplateRows(ProjectSession project, string? language, string? sourceLayer = null,
        StorySelection version = StorySelection.All)
    {
        var sources = ExportSources(project, sourceLayer, version);
        string? selected = EmbeddedMultilingualText.CanonicalLanguageBucket(language);
        return project.Lines.Where(line => sourceLayer == null ? line.IsMainStoryText :
                line.IsSeparateStoryLayer && line.SourceLayer == sourceLayer)
            .Where(line => version == StorySelection.All || sources!.Includes(line, version))
            .Select(line => JsonSerializer.Serialize(new TranslationTemplateRow(line, selected, sources), DataJson.LineOptions));
    }

    private sealed class TranslationTemplateRow(DialogueLine line, string? language, StorySources? sources)
    {
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
        public string? StorySource => sources == null ? null : ProjectBrowseView.SourceLabel(sources.Group(line));
        private readonly List<PatchReading>? selectedReadings = language == null ? null : ProjectBrowseView.TranslationReadings(line, language).ToList();
        public string Id => line.Id;
        public string Speaker => line.Speaker;
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? DisplaySpeaker => line.SpeakerBindingStatus == null ? null : line.DisplaySpeaker;
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? SpeakerBindingStatus => line.SpeakerBindingStatus;
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? SpeakerToken => line.SpeakerToken;
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? SpeakerEvidence => line.SpeakerEvidence;
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? DeclaredSpeaker => line.DeclaredSpeaker;
        public string Original => line.Original;
        public PsbTextReference? PsbReference => line.PsbReference;
        public string Translation => selectedReadings?.FirstOrDefault()?.Text ?? line.Translation;
        public string VoiceName => line.VoiceName;
        public string VoiceStatus => line.VoiceStatus;
        public string? VoiceEvidence => line.VoiceEvidence;
        public ScriptVoiceCall? VoiceCall => line.VoiceCall;
        public ScriptCallEdge? ScriptCall => line.ScriptCall;
        public ScriptDisplayPage? DisplayPage => line.DisplayPage;
        public string? CandidateAssetId => line.CandidateAssetId;
        public List<string> IndexedVoiceEntries => line.IndexedVoiceEntries;
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? OriginalLanguage => line.OriginalLanguage;
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? Section =>
            line.OriginalLanguage == null && line.SpeakerBindingStatus == null ? null : line.NativeSection;
        [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<PatchReading>? LocaleReadings =>
            selectedReadings is { Count: > 0 } ? selectedReadings :
            language == null && (line.OriginalLanguage != null || line.SpeakerBindingStatus != null) ? line.PatchReadings : null;
    }

    private sealed record TextExportPlan(string Destination, string Completed, Func<ProjectSession, IEnumerable<string>> Rows);

    internal Task ExportProjectTextAsync(ProjectSession displayed, string destination, Encoding encoding, string completed,
        Func<ProjectSession, IEnumerable<string>> rows, bool includeAuxiliary = false) =>
        ExportReviewedTextAsync(displayed, encoding, includeAuxiliary,
            (_, _) => Task.FromResult<TextExportPlan?>(new TextExportPlan(destination, completed, rows)));

    private async Task ExportReviewedTextAsync(ProjectSession displayed, Encoding encoding, bool includeAuxiliary,
        Func<ProjectSession, CancellationToken, Task<TextExportPlan?>> review)
    {
        if (!CanExportDialogue(includeAuxiliary) || !ReferenceEquals(_session, displayed)) return;
        Busy(true);
        using var cancellation = new CancellationTokenSource();
        _taskCancellation = cancellation;
        var token = cancellation.Token;
        PgdCancelButton.Content = "取消导出";
        PgdCancelButton.Visibility = Visibility.Visible;
        StatusText.Text = "正在核验引用并导出文案…";
        try
        {
            var project = await StrictProjectAsync(displayed, token);
            await Task.Run(() => DialogueOrder.Apply(project, token), token);
            var plan = await review(project, token);
            if (plan == null) { StatusText.Text = "已取消导出，原文件未改动。"; return; }
            await Task.Run(() =>
            {
                string target = ProjectExportDestination.Validate(displayed, plan.Destination, token);
                string temp = target + "." + Guid.NewGuid().ToString("N") + ".part";
                try
                {
                    using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var output = new StreamWriter(file, encoding))
                    {
                        foreach (var row in plan.Rows(project))
                        {
                            token.ThrowIfCancellationRequested();
                            output.WriteLine(row);
                        }
                    }
                    ProjectExportDestination.Publish(displayed, temp, target, token);
                }
                finally { TemporaryFiles.Delete(temp); }
            }, token);
            StatusText.Text = plan.Completed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { StatusText.Text = "已取消导出。"; }
        catch (Exception error) { ShowError(error); }
        finally
        {
            _taskCancellation = null;
            PgdCancelButton.Content = "暂停转换";
            PgdCancelButton.Visibility = Visibility.Collapsed;
            Busy(false);
        }
    }
    private bool _bindingComposition;
    private string _compositionProjectId = "";
    private void BindCompositionProject(bool refreshLayers = true)
    {
        ComposerNavButton.IsEnabled = !_busy && _session != null;
        ComposeBatchButton.IsEnabled = !_busy && _session is { Document.Imported: false } &&
            _session.Document.CompositionRecipes.Count > 0;
        ComposerProjectTitle.Text = _session == null ? "立绘工作台" : _session.Document.Title + " · 立绘";
        CompositionSummary.Text = _session == null ? ""
            : BuildCompositionSummary(_session, _browse?.Layers.Count, _browse?.UnconvertedPgd);
        var canEdit = !_busy && _session is { Document.Imported: false };
        ShowAllLayersBox.IsEnabled = !_busy && _session != null;
        if (refreshLayers)
        {
            _bindingComposition = true;
            try
            {
                var previousBase = (BaseLayerBox.SelectedItem as AssetRecord)?.Id;
                var previousOverlay = (OverlayLayerBox.SelectedItem as AssetRecord)?.Id;
                var projectId = _session?.Document.ProjectId ?? "";
                if (_compositionProjectId != projectId)
                {
                    ShowAllLayersBox.IsChecked = false; OffsetXBox.Text = OffsetYBox.Text = "0";
                    LegacyLayerSearchBox.Clear();
                    ComposeNameBox.Text = "立绘组合_1"; ComposeImage.Source = null;
                    previousBase = previousOverlay = null; _compositionProjectId = projectId;
                }
                BindLegacyLayerPickers(previousBase, previousOverlay);
                CompositionResults.ItemsSource = _browse?.CompositionOutputs;
            }
            finally { _bindingComposition = false; }
        }
        ManualLayersPanel.IsEnabled = canEdit && (LegacyCompositionLayers()?.Count ?? 0) >= 2;
        ComposeSaveButton.IsEnabled = ManualLayersPanel.IsEnabled;
        BindPortraitWorkbench(refreshLayers);
    }
    private static string BuildCompositionSummary(ProjectSession session, int? layers, bool? unconvertedPgd)
    {
        const string portraitNote = "立绘拼接做的测试不多，感觉会出的问题可能不少，就当附赠功能吧";
        var availability = ProjectComposition.Availability(session, layers, unconvertedPgd).Trim();
        var status = (session.Document.CompositionStatus ?? "").Trim();
        var parts = new List<string>(3);
        if (availability.Length > 0) parts.Add(availability);
        if (status.Length > 0 && !string.Equals(status, availability, StringComparison.Ordinal)) parts.Add(status);
        parts.Add(portraitNote);
        return string.Join("\n", parts);
    }
    private void CompositionLayerFilterChanged(object sender, RoutedEventArgs e)
    { if (!_bindingComposition && _portraitReady) BindCompositionProject(); }

    private List<AssetRecord>? LegacyCompositionLayers() => ShowAllLayersBox.IsChecked == true ? _browse?.AllImageLayers : _browse?.Layers;

    private void BindLegacyLayerPickers(string? previousBase, string? previousOverlay)
    {
        var layers = LegacyCompositionLayers();
        var background = layers?.FirstOrDefault(layer => layer.Id == previousBase) ?? layers?.FirstOrDefault();
        var overlay = layers?.FirstOrDefault(layer => layer.Id == previousOverlay) ?? layers?.Skip(1).FirstOrDefault();
        if (!ReferenceEquals(BaseLayerBox.SelectedItem, background) || !ReferenceEquals(OverlayLayerBox.SelectedItem, overlay))
            CancelLegacyComposePreview();
        string query = LegacyLayerSearchBox.Text.Trim();
        BindLegacyPicker(BaseLayerBox, background);
        BindLegacyPicker(OverlayLayerBox, overlay);

        void BindLegacyPicker(ComboBox picker, AssetRecord? selected)
        {
            picker.ItemsSource = query.Length == 0 ? layers : layers?.FindAll(layer => ReferenceEquals(layer, selected) ||
                layer.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || layer.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase));
            picker.SelectedItem = selected;
        }
    }

    private void RefreshLegacyLayerFilter()
    {
        var previousBase = (BaseLayerBox.SelectedItem as AssetRecord)?.Id;
        var previousOverlay = (OverlayLayerBox.SelectedItem as AssetRecord)?.Id;
        _bindingComposition = true;
        try { BindLegacyLayerPickers(previousBase, previousOverlay); }
        finally { _bindingComposition = false; }
    }

    private void LegacyLayerSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_portraitReady && !_bindingComposition) RefreshLegacyLayerFilter();
    }

    private void CompositionLayerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_bindingComposition) return;
        if (_portraitReady && !string.IsNullOrWhiteSpace(LegacyLayerSearchBox.Text)) RefreshLegacyLayerFilter();
        UpdateComposePreview();
    }

    private void CompositionOffsetChanged(object sender, TextChangedEventArgs e) => UpdateComposePreview();
    public async Task SaveProjectCompositionAsync()
    {
        if (_busy || _session is not { } displayed) throw new InvalidOperationException("请先打开可操作的游戏项目。");
        if (!CanChangeProject) throw new InvalidOperationException("请等待辅助翻译或关窗操作结束。");
        if (BaseLayerBox.SelectedItem is not AssetRecord background || OverlayLayerBox.SelectedItem is not AssetRecord overlay)
            throw new InvalidOperationException("本游戏还没有可用的基底和上层图像。");
        if (!int.TryParse(OffsetXBox.Text, out var x) || !int.TryParse(OffsetYBox.Text, out var y))
            throw new ArgumentException("偏移需要填写整数。");
        string name = ComposeNameBox.Text;
        Busy(true);
        using var cancellation = new CancellationTokenSource();
        _taskCancellation = cancellation;
        var token = cancellation.Token;
        try
        {
            await Task.WhenAll(_filterTask, _audioTask);
            var output = await ProjectComposition.RunOnStaAsync(ct =>
            {
                var recipe = ProjectComposition.CreateRecipe(displayed, background, overlay, x, y, name);
                return ProjectComposition.Save(displayed, recipe, ct, refreshOrganized: true);
            }, token);
            await RefreshCompositionProjectAsync(displayed, token);
            if (_session is { } active && active.Document.ProjectId == displayed.Document.ProjectId)
            {
                ComposeNameBox.Text = "立绘组合_" + (active.Document.CompositionRecipes.Count + 1);
                CompositionResults.SelectedItem = _browse?.CompositionOutputs.FirstOrDefault(item => item.RecipeId == output.RecipeId);
                ComposeInfo.Text = "本项目合成目录：" + Path.GetDirectoryName(output.Path);
            }
            StatusText.Text = displayed.Document.CompositionStatus;
        }
        finally { _taskCancellation = null; Busy(false); }
    }
    public async Task<CompositionReport> GenerateProjectCompositionsAsync()
    {
        if (_busy || _session == null) throw new InvalidOperationException("请先打开可操作的游戏项目。");
        if (!CanChangeProject) throw new InvalidOperationException("请等待辅助翻译或关窗操作结束。");
        var displayed = _session; Busy(true); _taskCancellation = new();
        var token = _taskCancellation.Token;
        try
        {
            await Task.WhenAll(_filterTask, _audioTask);
            var progress = new Progress<WorkProgress>(ReportProgress);
            var report = await ProjectComposition.RegenerateAsync(displayed, progress, token);
            await RefreshCompositionProjectAsync(displayed, token);
            if (_session?.Root == displayed.Root)
            {
                CompositionSummary.Text = report.Status + "\n" + string.Join("\n", report.Notes);
                CompositionResults.SelectedIndex = CompositionResults.Items.Count - 1;
                ComposeInfo.Text = "本项目合成目录：" + Path.Combine(displayed.Root, "合成立绘");
            }
            StatusText.Text = report.Status; return report;
        }
        finally { _taskCancellation?.Dispose(); _taskCancellation = null; Busy(false); }
    }

    private async Task RefreshCompositionProjectAsync(ProjectSession displayed, CancellationToken token)
    {
        var project = await Task.Run(() => ProjectRepository.OpenForBrowse(displayed.Root, token), token);
        if (project.Document.Imported || project.Document.ProjectId != displayed.Document.ProjectId)
            throw new InvalidDataException("项目清单已变化，请重新打开项目后重试。");
        await RefreshDisplayedSessionAsync(displayed, project, false);
    }
    private async void ComposeSave(object sender, RoutedEventArgs e)
    { try { await SaveProjectCompositionAsync(); } catch (Exception ex) { ComposeInfo.Text = ex.Message; } }
    private async void ComposeBatch(object sender, RoutedEventArgs e)
    { try { await GenerateProjectCompositionsAsync(); } catch (Exception ex) { ComposeInfo.Text = ex.Message; } }
    private void CompositionOutputSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_bindingComposition || _session == null || CompositionResults.SelectedItem is not CompositionOutput output) return;
        ShowLegacyPortrait();
        try
        {
            if (!SafeFiles.Within(output.Path, _session.Root)) throw new InvalidDataException("合成结果不属于当前游戏项目。");
            ComposeImage.Source = ImageTools.Load(output.Path);
            ComposeInfo.Text = output.Name;
            if (ComposeImage.Source is BitmapSource image) PortraitCanvasMeta.Text = $"{image.PixelWidth:N0} × {image.PixelHeight:N0} px";
        }
        catch (Exception ex) { ComposeInfo.Text = ex.Message; }
        finally { UpdatePortraitActions(); }
    }
    public bool RemoveRecentRecord(string root)
    {
        if (_busy || string.IsNullOrWhiteSpace(root)) return false;
        bool Matches(string? path) => RecentProject.SameRoot(path, root);

        if (!_settings.Recent.Any(record => Matches(record.Root))) return false;
        if (_renderMode) _settings.RemoveRecentProject(root);
        else if (!TryUpdateSettings(() => _settingsStore.Remove(root)))
        {
            StatusText.Text = "无法保存资源库设置，删除记录未完成。";
            return false;
        }

        ForgetPendingRegistration(root);
        if (Matches(_taskResultRoot))
        {
            SetTaskResult(null);
            ProgressPanel.Visibility = Visibility.Collapsed;
            ProgressStage.Text = ProgressDetail.Text = "";
        }
        if (Matches(_lastOutput))
        {
            _lastOutput = "";
            if (_candidate != null) UpdateExtractButtonLabel(_candidate);
        }
        if (Matches(_plannedOutput)) UpdateOutputPlan(true);
        if (Matches(_lastLibraryProjectRoot)) _lastLibraryProjectRoot = null;
        if (Matches(_session?.Root))
        {
            ReleaseBrowseSession();
            if (CurrentPage is WorkspacePage.Results or WorkspacePage.Composition or WorkspacePage.Videos or WorkspacePage.CoExtract)
                Navigate(WorkspacePage.Library);
        }
        else BindCoProject();
        RefreshRecent();
        StatusText.Text = "已从资源库删除记录。";
        return true;
    }
    private void Remember(ProjectSession session, bool opened = false)
    {
        if (session.Document.HasVerifiedOutput == false && !CoverageSummary.HasOutput(session)) return;
        if (_renderMode) _settings.RememberProject(session, opened);
        else if (TryUpdateSettings(() => opened ? _settingsStore.RecordOpened(session, registerIfMissing: true) :
            _settingsStore.Register(session))) ForgetPendingRegistration(session.Root);
        else QueuePendingRegistration(session, opened);
        RefreshRecent();
    }
    private void LibrarySearchChanged(object sender, TextChangedEventArgs e) => FilterRecent(false);
    private void RefreshRecent() => FilterRecent(true);
    private void FilterRecent(bool refreshStatus)
    {
        if (RecentItems == null || LibrarySearchBox == null) return;
        foreach (var record in _settings.Recent.Where(r => r.Coverage.Length == 0))
        {
            record.RefreshFromDisk();
            if (record.Coverage.Length == 0) record.Coverage = "文案与语音对应：尚未核对";
        }
        if (refreshStatus)
            foreach (var record in _settings.Recent) record.RefreshAvailability();
        var query = LibrarySearchBox.Text.Trim();
        var records = _settings.Recent.Where(p => query.Length == 0 ||
            p.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            p.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            p.Root.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            p.Engine.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (refreshStatus || !records.SequenceEqual(RecentItems.Items.Cast<RecentProject>()))
            RecentItems.ItemsSource = records;
        LibraryCountLabel.Text = _settings.Recent.Count.ToString("N0") + " 条项目记录 · " +
            (_renderMode ? "预览" : _pendingRegistrations.Count == 0 ? "保存在本机" : $"{_pendingRegistrations.Count} 条变更未保存");
        RecentEmpty.Visibility = records.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RecentEmpty.Text = _settings.Recent.Count == 0 ? "还没有记录。提取完成后会自动加入，也可以添加已有结果。"
            : "没有匹配的项目记录，请换个关键词。";
    }
    private bool TryUpdateSettings(Func<UserSettings> update)
    {
        if (_renderMode) return false;
        try
        {
            _settings.Recent = update().Recent;
            return true;
        }
        catch (Exception error) when (IsSettingsError(error)) { return false; }
    }
    private static bool IsSettingsError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException;
    private void ShowError(Exception ex) { StatusText.Text = ex.Message; ProgressDetail.Text = ex.Message; }
    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (!_closeRequested)
        {
            _closeRequested = true;
            ShutdownCoTasks();
            Notify(nameof(CanStartAction));
            RefreshProjectActionAvailability();
            ShowBackgroundLocalDownloadStatus(null);
            StopTelemetry();
        }
        CancelCoDiagnosis();
        _cgInspection?.Cancel();
        Task stopLocalEngines = Task.WhenAll(CoLocalEngineLibrary.StopAsync(), CoToolLibrary.StopAsync());
        CancelAppUpdateOperation();
        TranslationSettingsView.CancelPendingRequests();
        CancelAuxiliaryWork();
        CancelPortraitPreview();
        CancelLegacyComposePreview();
        if (_closingAfterLocalOperations)
        {
            e.Cancel = true;
            return;
        }
        if (TranslationSettingsView.HasActiveLocalOperations || !stopLocalEngines.IsCompleted || !_coShutdown.IsCompleted)
        {
            e.Cancel = true;
            StatusText.Text = !_coShutdown.IsCompleted ? "正在等待共解任务安全结束，完成后自动关闭。"
                : !stopLocalEngines.IsCompleted ? "正在结束本机引擎库和工具库操作，完成后自动关闭。"
                : "正在结束本地离线引擎操作，完成后自动关闭。";
            _taskCancellation?.Cancel();
            _videoSaveCancellation?.Cancel();
            CancelOpening();
            CancelViewPreparation();
            _closingAfterLocalOperations = true;
            _ = CloseAfterLocalOperationsAsync(stopLocalEngines);
            return;
        }
        if (WaitForPortraitBatchOnClose())
        {
            e.Cancel = true;
            StatusText.Text = "正在结束批量立绘，完成后自动关闭。";
            return;
        }
        if (_videoSaveCancellation != null)
        {
            _videoSaveCancellation.Cancel(); _taskCancellation?.Cancel(); CancelOpening(); CancelViewPreparation();
            e.Cancel = true; StatusText.Text = "正在结束视频另存，完成后自动关闭。"; return;
        }
        if (_busy) { _taskCancellation?.Cancel(); CancelOpening(); CancelViewPreparation(); e.Cancel = true; StatusText.Text = "正在结束任务，完成后自动关闭。"; return; }
        if (_auxOperation != null)
        {
            e.Cancel = true;
            StatusText.Text = "正在结束辅助翻译，已完成的译文正在保存。";
            return;
        }
        if (_appUpdateCancellation != null)
        {
            e.Cancel = true;
            StatusText.Text = "正在取消软件更新，完成后自动关闭。";
            return;
        }
        if (WaitForTelemetryOnClose())
        {
            e.Cancel = true;
            return;
        }
        ReleaseBrowseSession(); StopVideoPreview();
    }

    private async Task CloseAfterLocalOperationsAsync(Task stopLocalEngines)
    {
        try { await Task.WhenAll(TranslationSettingsView.CancelAndWaitLocalOperationsAsync(), stopLocalEngines, _coShutdown); }
        catch (Exception error) { ShowError(error); }
        finally
        {
            _closingAfterLocalOperations = false;
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        ShutdownCoTasks();
        CoIssueLibrary.InventoryChanged -= IssueInventoryChanged;
        CoIssueLibrary.Dispose();
        CoLocalEngineLibrary.InventoryLoaded -= LocalEngineInventoryLoaded;
        CoLocalEngineLibrary.TelemetryQueueChanged -= RecipeTelemetryQueueChanged;
        TelemetrySettingsView.PreferencesSaved -= TelemetryPreferencesSaved;
        TranslationSettingsView.LocalDownloadStatusChanged -= LocalDownloadStatusChanged;
        TranslationSettingsView.UnbindLocalEngine();
        _localLlamaManager.Dispose();
        base.OnClosed(e);
    }

    public async Task RenderDemoAsync(string target, string? scanFolder = null)
    {
        Directory.CreateDirectory(target);
        Width = 1320; Height = 880;
        void Capture(string name)
        {
            var root = RootVisual; root.Width = 1320; root.Height = 840;
            root.InvalidateMeasure(); root.InvalidateArrange();
            root.Measure(new Size(1320, 840)); root.Arrange(new Rect(0, 0, 1320, 840)); root.UpdateLayout();
            var image = new RenderTargetBitmap(1320, 840, 96, 96, PixelFormats.Pbgra32); image.Render(root);
            ImageTools.SavePng(image, Path.Combine(target, name));
        }
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Capture("01_首页.png");
        var demo = DemoData.Create(target); DisplaySession(demo); Remember(demo);
        FilterClick(new Button { Tag = "image" }, new RoutedEventArgs(Button.ClickEvent)); AssetList.SelectedIndex = 0;
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Capture("02_图片浏览.png"); var imageLoaded = PreviewImage.Source != null;
        FilterClick(new Button { Tag = "story" }, new RoutedEventArgs(Button.ClickEvent)); StoryList.SelectedIndex = 0;
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Capture("03_剧情与语音.png");
        var storyVerified = StoryList.Visibility == Visibility.Visible && TextPreview.Text == demo.Lines[0].Original;
        ShowComposer(this, new RoutedEventArgs()); await SaveProjectCompositionAsync();
        Capture("05_本游戏立绘.png");
        var projectCompositionBound = _session?.Document.ProjectId == demo.Document.ProjectId &&
            BaseLayerBox.Items.Cast<AssetRecord>().All(a => SafeFiles.Within(a.PreviewPath, demo.Root)) &&
            demo.Document.CompositionOutputs.Count == 1;
        ShowLibrary(this, new RoutedEventArgs()); Capture("06_资源库记录.png");
        var libraryRecordsPageVerified = CurrentPage == WorkspacePage.Library &&
            LibraryView.Visibility == Visibility.Visible && ExtractionView.Visibility == Visibility.Collapsed &&
            RecentItems.Items.Count > 0 && (string?)NavLibrary.Tag == "selected";
        var detectedCandidates = 0;
        if (!string.IsNullOrEmpty(scanFolder)) { var scan = await ScanFolderAsync(scanFolder); detectedCandidates = scan?.Candidates.Count ?? 0; Capture("04_自动检索入口.png"); }
        var navigationSeparated = CurrentPage == WorkspacePage.Extraction;
        if (!string.IsNullOrEmpty(scanFolder))
        {
            var planned = _plannedOutput; var source = SourceLabel.Text;
            ShowLibrary(this, new RoutedEventArgs()); ShowTask(this, new RoutedEventArgs());
            navigationSeparated = CurrentPage == WorkspacePage.Extraction && _plannedOutput == planned &&
                SourceLabel.Text == source && (string?)NavExtraction.Tag == "selected";
        }
        DataJson.Save(Path.Combine(target, "界面验证.json"), new {
            title = Title, theme = "blue", folderSelectionOnly = false, detectedCandidates,
            outputFolderChoiceVisible = OutputPanel.Visibility == Visibility.Visible,
            outputParent = OutputLabel.Text, plannedOutput = _plannedOutput, projectCompositionBound, storyVerified,
            libraryRecordsPageVerified, navigationSeparated, libraryRecordCount = RecentItems.Items.Count,
            demoAssets = demo.Assets.Count, demoLines = demo.Lines.Count,
            detectionHeading = DetectionHeading.Text, extractEnabled = ExtractButton.IsEnabled,
            candidateDetail = CandidateDetail.Text, status = StatusText.Text,
            parentScanVisible = ScanParentButton.Visibility == Visibility.Visible,
            imagePreviewLoaded = imageLoaded,
            storyVisible = storyVerified,
            originalDisplayed = storyVerified,
            filterHandlerExercised = true
        });
    }
}
