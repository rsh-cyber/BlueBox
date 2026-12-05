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

public enum WorkspacePage { Library, Extraction, Results, Composition, Help, Videos, CoExtract, TranslationSettings, Updates }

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
        _settingsPath = Path.GetFullPath(settingsPath ?? UserSettingsStore.GetDefaultPath(AppContext.BaseDirectory));
        _settingsStore = new(_settingsPath);
        string portableRoot = settingsPath == null
            ? AppContext.BaseDirectory
            : Path.GetDirectoryName(Path.GetDirectoryName(_settingsPath)!) ?? Path.GetDirectoryName(_settingsPath)!;
        _appUpdateRoot = portableRoot;
        _localCatalog = new(portableRoot);
        _localLlamaManager = new();
        _translationSettingsStore = new(settingsPath == null
            ? TranslationSettingsStore.GetDefaultPath(AppContext.BaseDirectory)
            : Path.Combine(Path.GetDirectoryName(_settingsPath)!, "translator-settings.json"));
        _canRegisterCoProject = !renderMode || settingsPath != null;
        _coRulesPath = Path.GetFullPath(rulesPath ?? Path.Combine(AppContext.BaseDirectory, "Data", OrganizeRules.FileName));
        InitializeComponent(); DataContext = this;
        TranslationSettingsView.LocalDownloadStatusChanged += LocalDownloadStatusChanged;
        InitializeAuxiliaryTranslation();
        CoExtractRules.Configure(_coRulesPath);
        CoExtractRules.ReorganizeRequested += ReorganizeCoProject;
        try { _settings = _settingsStore.Read(); }
        catch (Exception error) when (IsSettingsError(error)) { }
        InitializeAppUpdateUi();
        _settings.OutputBase = UserSettingsStore.ResolveOutputBase(AppContext.BaseDirectory, _settings.OutputBase);
        RefreshRecentMetadata();
        OutputLabel.Text = _settings.OutputBase;
        AutoComposeBox.IsChecked = _settings.AutoCompose;
        UpdateOutputPlan(); BindCompositionProject();
        RefreshRecent(); Navigate(WorkspacePage.Library);
        HelpText.Text =
            "① 在“提取资源”选择游戏文件夹。蓝匣会查找子目录中的资源包、主程序和汉化资源。\n\n" +
            "② 在“解包保存位置”选好输出文件夹，核对本次项目路径。展开“识别依据与支持范围”可查看各封包的目录和抽验结果，再点“开始提取并整理”。\n\n" +
            "③ 在资源库打开项目记录，查看分类资源或文案。侧栏“视频”可播放或另存 MP4。有已确认的立绘配方时，蓝匣会随提取生成该游戏的立绘。\n\n" +
            "旧项目需要补提时，在结果页点击“复查并补提”。此操作需要原游戏目录，输出写回当前项目。逐包结果在“诊断”文件夹的“封包覆盖报告.json”。\n\n" +
            "吉里吉里 XP3 分别检查目录、载荷和实际导出数，只导出启动脚本时会单独提示。《真爱百合》的已适配 Cx 配置可用于恢复语音、图片、剧本和影片。文案可来自 KAG 或已支持的 PSB v2/v3 场景，帮助和测试文本有各自的筛选项。已导出的对应音频可以试听。只有目录引用时，在“目录已对应的台词”中查看包名和条目名。\n\n" +
            "Softpal 的 GE2/GE3 和部分 PGD3 会生成 PNG。Bruns 可读取已支持的静态文案并标出推定配音。另支持部分 AVG32 PACL、CatSystem2 KIF、YU-RIS YPF、Ren’Py RPA、RPG Maker RGSSAD 和 NScripter 系列归档。打开引擎库可按格式、文件头和作品查询试读线索、实测范围与待验证项。\n\n" +
            "文案页可导出翻译模板。辅助翻译仅在你配置接口并主动点击翻译时发送选中的原文和所设上下文，结果保存在项目的辅助翻译文件。\n\n" +
            "遇到未知引擎时可使用“尝试提取 PNG / WAV”，并导出识别报告。AI 共解 Skill 可通过同目录的 bluebox-cli.exe 导出整理规则、将外部暂存资源入库、补全已有项目及回滚补全，并用 --register 将项目加入资源库。";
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
        ExtractButton.IsEnabled = !value && _candidate is { CanStart: true } && _plannedOutput.Length > 0;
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
        bool isSettingsPage = page is WorkspacePage.TranslationSettings or WorkspacePage.Help or WorkspacePage.Updates;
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
    }
    private async void ChooseGame(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dialog = new OpenFolderDialog { Title = "选择游戏文件夹，自动检索提取入口" };
        if (dialog.ShowDialog(this) == true) await ScanFolderAsync(dialog.FolderName);
    }
    private async void FolderDrop(object sender, DragEventArgs e)
    {
        if (_busy || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var entries = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (entries?.Length == 1 && Directory.Exists(entries[0])) { e.Handled = true; await ScanFolderAsync(entries[0]); }
    }
    private async void ScanSuggestedParent(object sender, RoutedEventArgs e)
    {
        if (!_busy && Directory.Exists(_suggestedFolder)) await ScanFolderAsync(_suggestedFolder);
    }
    public async Task<ScanResult?> ScanFolderAsync(string folder)
    {
        if (_busy) return null;
        Busy(true); Home(); HeroPanel.Visibility = FeaturePanel.Visibility = Visibility.Collapsed; ProgressPanel.Visibility = Visibility.Visible;
        DetectionPanel.Visibility = Visibility.Collapsed; _candidate = null; _lastScan = null; _suggestedFolder = "";
        RecognitionEvidence.Text = ""; RecognitionExpander.IsExpanded = false; CompositionHint.Text = "";
        ReleaseBrowseSession(); SetTaskResult(null);
        _plannedOutput = ""; UpdateOutputPlan();
        ExtractButton.IsEnabled = false; ScanParentButton.Visibility = Visibility.Collapsed;
        TaskBar.IsIndeterminate = true; ProgressStage.Text = "自动检索入口"; ProgressDetail.Text = folder;
        StatusText.Text = "正在检查目录结构与资源格式…";
        _taskCancellation = new();
        try
        {
            var progress = new Progress<WorkProgress>(ReportProgress);
            var result = await Task.Run(() => new GameScanner().Scan(folder, progress, _taskCancellation.Token));
            _lastScan = result;
            SourceLabel.Text = result.SelectedFolder;
            CandidateBox.ItemsSource = result.Candidates; CandidateBox.SelectedIndex = result.Candidates.Count > 0 ? 0 : -1;
            CandidateBox.Visibility = result.Candidates.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            DetectedGameTitle.Text = result.Candidates.FirstOrDefault()?.Title ?? "未识别到入口";
            DetectedGameTitle.Visibility = result.Candidates.Count > 1 ? Visibility.Collapsed : Visibility.Visible;
            DetectionPanel.Visibility = Visibility.Visible;
            if (result.Candidates.Count == 0)
            {
                var installer = result.FolderKind == "installer";
                DetectionHeading.Text = installer ? "选中了安装包目录" : "未识别到提取入口";
                DetectedGameTitle.Text = installer ? "尚未找到已安装的游戏资源" : "当前文件夹没有可识别的资源";
                CandidateDetail.Text = result.Guidance;
                EntryLabel.Text = ""; EntryLabel.Visibility = Visibility.Collapsed;
                ExtractButton.Content = installer ? "安装包暂不支持提取" : "暂无可提取资源";
                if(result.TrialFolder!=null){
                    _candidate=result.TrialFolder;DetectionHeading.Text="未确认入口，可尝试提取";
                    DetectedGameTitle.Text=_candidate.Title;ExtractButton.Content="尝试提取 PNG / WAV  →";
                    RecognitionEvidence.Text=result.Guidance;UpdateOutputPlan(true);
                }
                _suggestedFolder = result.SuggestedFolder;
                ScanParentButton.Visibility = _suggestedFolder.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            ProgressStage.Text = "检索完成"; TaskBar.IsIndeterminate = false; TaskBar.Value = 100;
            ProgressDetail.Text = "清点 " + result.FilesVisited.ToString("N0") + " 个文件，检查文件头 " +
                result.HeadersChecked.ToString("N0") + " 次，找到 " + result.Candidates.Count + " 组候选。" +
                (result.Truncated || result.DepthLimited || result.ProbeLimited ? " 达到扫描上限，详见报告。" : "");
            if (_candidate == null) RecognitionEvidence.Text = string.Join("\n", result.Notes);
            StatusText.Text = _candidate?.CanTrial == true ? "可尝试提取，结果将记录在诊断报告中" : _candidate is { CanStart: true } ? "已自动识别，核对后即可开始整理"
                : _candidate?.Confidence == "unknown" ? "已保留疑似入口与识别依据，引擎待分析"
                : result.Candidates.Count > 0 ? "已识别引擎或格式，此版本尚不支持提取"
                : result.FolderKind == "installer" ? "选中了安装分发目录，请查找已安装的游戏资源" : "未找到可识别入口";
            _coPreferProject = false;
            BindCoProject();
            return result;
        }
        catch (OperationCanceledException) { StatusText.Text = "检索已取消，可以重新选择文件夹。"; return null; }
        catch (Exception ex) { ShowError(ex); return null; }
        finally { TaskBar.IsIndeterminate = false; Busy(false); _taskCancellation?.Dispose(); _taskCancellation = null; }
    }
    private void CandidateChanged(object sender, SelectionChangedEventArgs e)
    {
        _candidate = CandidateBox.SelectedItem as GameCandidate;
        if (_candidate == null) { ExtractButton.IsEnabled = false; UpdateOutputPlan(); return; }
        SourceLabel.Text = _candidate.Root;
        bool incompleteProbe=_candidate.PackageCoverage.Any(p=>!p.Temporary && (!p.DirectoryReadable || p.Sampled>p.Verified || p.RejectedEntries>0 || p.DirectoryIsPartial));
        DetectionHeading.Text = incompleteProbe && _candidate.CanExtract ? "已识别入口，部分封包待核验" : !_candidate.CanExtract && !_candidate.CanTrial && _candidate.CanStart ? "已找到可复查的资源来源" : _candidate.CanExtract ? "已找到可提取入口" :
            _candidate.Confidence == "unknown" ? "已定位疑似入口，引擎待确认" :
            _candidate.Confidence == "confirmed" ? "已识别引擎，提取模块待接入" : "已识别资源格式，暂不支持提取";
        RecognitionEvidence.Text = RecognitionDescription(_candidate);
        StatusText.Text = incompleteProbe && _candidate.CanStart ? "已保留封包检查结果，逐项提取后将报告实际覆盖情况" : _candidate.CanExtract ? "已自动识别，核对后即可开始整理" :
            _candidate.Confidence == "unknown" ? "疑似入口已保留，引擎待分析" : "引擎识别与资源提取分别报告";
        EntryLabel.Visibility = Visibility.Visible;
        var sources=new[]{_candidate}.Concat(_candidate.AdditionalEntrances).SelectMany(c=>c.Packages.Concat(c.IndependentSources.Keys)
            .Concat(c.LooseScenarios).Concat(c.LooseVideos)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        CandidateDetail.Text = _candidate.Detail + "\n" + _candidate.Capability +
            (sources>1?$"\n本次将合并提取 {sources:N0} 个来源，按入口保留文件和核验结果。":"");
        EntryLabel.Text = _candidate.RecommendedExe.Length > 0
            ? "推荐主程序：" + Path.GetFileName(_candidate.RecommendedExe) + "（仅识别，不运行）"
            : "按资源结构确定入口，不要求运行游戏。";
        UpdateOutputPlan(true);
        ExtractButton.IsEnabled = !_busy && _candidate.CanStart && _plannedOutput.Length > 0;
        CompositionHint.Text = !_candidate.CanExtract && !_candidate.CanTrial && _candidate.CanStart ? "将逐包记录实际导出情况，散装来源单独统计。" : _candidate.CanTrial ? "试提取会把找到的资源和检查报告写入本次输出目录。" : !_candidate.CanExtract ? "提取模块接入后，再按该游戏实际格式判断立绘与文案支持。" : _candidate.Engine.StartsWith("Softpal", StringComparison.Ordinal)
            ? "图片：解包后自动转 PNG，并按基底还原 PGD3 差分；原文件同时保留。"
            : "立绘：解包后检查本游戏的图层与已确认配方，可用时自动生成。";
        UpdateExtractButtonLabel(_candidate);
        BindCoProject();
    }
    private void UpdateExtractButtonLabel(GameCandidate candidate)
    {
        ExtractButton.Content = candidate switch
        {
            { CanTrial: true } when candidate.IndependentSources.Count > 0 => "提取可读资源  →",
            { CanTrial: true } => "尝试提取 PNG / WAV  →",
            { CanStart: false } => "此格式暂不支持提取",
            { CanExtract: false } => "复查并整理可读资源  →",
            _ when CanResume() => "继续提取并整理  →",
            _ => "开始提取并整理  →"
        };
    }
    private static string StageLabel(string state) => state switch {
        "available" => "可用", "pending-verification" => "待验证", "partial" => "部分支持", "not-found" => "未发现",
        "unavailable" => "未支持", _ => "待确认"
    };
    private static string RecognitionDescription(GameCandidate candidate)
    {
        var confidence = candidate.Confidence == "confirmed" ? "多项依据确认" :
            candidate.Confidence == "probable" ? "格式候选，仍需核对" : "未知引擎，仅定位候选";
        string protection = PackageCoverage.ProtectionSummary(candidate.PackageCoverage);
        return "识别结论：" + confidence + "\n\n" +
            string.Join("\n", candidate.Evidence.Select(e => e.Path + "： " + e.Description)) +
            (candidate.PackageCoverage.Count==0?"":"\n\n封包检查：\n"+string.Join("\n",candidate.PackageCoverage.Take(18).Select(p=>
                p.Source+" · "+(p.Temporary?"临时文件":!p.DirectoryReadable?"目录未读":p.Format.StartsWith("XP3",StringComparison.Ordinal)?
                    $"目录 {p.DirectoryEntries:N0} 项，抽验 {p.Verified}/{p.Sampled}，主体通过 {p.VerifiedContent} 项":$"目录 {p.DirectoryEntries:N0} 项")))+
                (candidate.PackageCoverage.Count>18?"\n其余来源见导出的识别报告。":""))+
            (protection.Length > 0 ? "\n" + protection : "") +
            "\n\n支持范围：\n" + string.Join("\n", candidate.Stages.Select(s => s.Name + " · " + StageLabel(s.State) + " · " + s.Description)) +
            (candidate.Warnings.Count > 0 ? "\n\n需核对：\n" + string.Join("\n", candidate.Warnings) : "") +
            (CandidateExamples(candidate));
    }
    private static string CandidateExamples(GameCandidate candidate) => candidate.ResourceFileExamples.Count > 0
        ? "\n\n资源示例：\n" + string.Join("\n", candidate.ResourceFileExamples) : "";
    public void SaveScanReport(string file)
    {
        if (_lastScan == null) throw new InvalidOperationException("请先扫描游戏文件夹。");
        DataJson.Save(file, _lastScan);
    }
    private void ExportScanReport(object sender, RoutedEventArgs e)
    {
        if (_lastScan == null || _busy) return;
        var dialog = new SaveFileDialog { Title = "保存引擎与入口识别报告", Filter = "JSON 报告|*.json",
            FileName = "蓝匣_入口识别报告.json", InitialDirectory = _settings.OutputBase };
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
                (d.Status.StartsWith("已暂停", StringComparison.Ordinal) || d.Status.StartsWith("遇到问题", StringComparison.Ordinal) || d.Status.Contains("可继续",StringComparison.Ordinal) || d.Status=="处理中");
        }
        catch { return false; }
    }
    public void SetOutputFolder(string folder)
    {
        if (_busy) throw new InvalidOperationException("任务运行期间不能更改保存位置。");
        folder = Path.GetFullPath(folder);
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
        if (_busy || _candidate is not { CanStart: true }) return;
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
            var session = await ProjectWorkflow.ExtractAsync(game, _lastOutput, _settings.AutoCompose, progress, token);
            await RecordTaskResultAsync(session);
            StatusText.Text = session.Document.Status + " · " + session.Document.OrganizationStatus;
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
        Remember(project);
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
        var previous=_session!;
        Busy(true);_taskCancellation=new();
        var token=_taskCancellation.Token;
        PgdCancelButton.Content="暂停补提";PgdCancelButton.Visibility=Visibility.Visible;
        var progress=new Progress<WorkProgress>(p=>StatusText.Text=p.Stage+" · "+p.Message);
        try{
            StatusText.Text="正在复查原游戏目录…";
            var scan=await Task.Run(()=>new GameScanner().Scan(previous.Document.SourceRoot,progress,token),token);
            var candidates=scan.Candidates.Concat(scan.TrialFolder==null?[]:new[]{scan.TrialFolder});
            var source=candidates.FirstOrDefault(c=>Path.TrimEndingDirectorySeparator(Path.GetFullPath(c.Root)).Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(previous.Document.SourceRoot)),StringComparison.OrdinalIgnoreCase) &&
                c.Engine.Equals(previous.Document.Engine,StringComparison.OrdinalIgnoreCase) && c.CanStart);
            if(source==null){StatusText.Text="原游戏目录中未找到本项目对应的可处理入口。";return;}
            var result=await ProjectWorkflow.ExtractAsync(source,previous.Root,_settings.AutoCompose,progress,token);
            await Refresh(result);StatusText.Text=result.Document.Status+" · "+result.Document.OrganizationStatus;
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
            Remember(result);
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
            await OpenProjectAsync(record.Root);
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
        string? route = RoutePicker.Visibility == Visibility.Visible && RoutePicker.SelectedIndex > 0 ? RoutePicker.SelectedItem as string : null;
        string? language = SelectedTranslationLanguage(_visibleFilter);
        string? auxLanguage = includeAux ? _auxLanguage : null;
        var dialog = new SaveFileDialog { Filter = "文本文件|*.txt", FileName = DialogueExportFileName(displayed.Document.Title, language, auxLanguage) };
        if (dialog.ShowDialog(this) != true) return;
        await ExportProjectTextAsync(displayed, dialog.FileName, new UTF8Encoding(true), "台词已导出。",
            project =>
            {
                AuxiliaryTranslationSnapshot? auxSnapshot = null;
                if (includeAux)
                {
                    try { auxSnapshot = new AuxiliaryTranslationStore(project).Load(); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
                }
                return DialogueExportRows(project, patch, route, language, auxSnapshot, auxLanguage);
            }, includeAux);
    }

    internal static string DialogueExportFileName(string title, string? language, string? auxiliaryLanguage = null) =>
        SafeFiles.Slug(title) + "_台词" +
        (language == null ? "" : "_" + EmbeddedMultilingualText.LanguageDisplayName(language)) +
        (string.IsNullOrWhiteSpace(auxiliaryLanguage) ? "" : "_附辅助译文_" + EmbeddedMultilingualText.LanguageDisplayName(auxiliaryLanguage)) +
        ".txt";

    internal static IEnumerable<string> DialogueExportRows(ProjectSession project, bool patch, string? route, string? language = null) =>
        DialogueExportRows(project, patch, route, language, null, null);

    internal static IEnumerable<string> DialogueExportRows(ProjectSession project, bool patch, string? route, string? language,
        AuxiliaryTranslationSnapshot? auxiliary, string? auxiliaryLanguage)
    {
        string label = project.Document.Engine == "Ren'Py" ? "译文　" : "汉化　";
        string? selected = patch ? EmbeddedMultilingualText.CanonicalLanguageBucket(language) : null;
        var exportLines = project.Lines.Where(l => patch ? l.HasPatchText : l.IsStoryText && !l.PatchOnly);
        if (route != null) exportLines = exportLines.Where(l => l.StoryRoute == route);
        foreach (var line in exportLines)
        {
            var readings = patch ? ProjectBrowseView.TranslationReadings(line, selected).ToArray() : [];
            if (selected != null && readings.Length == 0) continue;
            string auxSuffix = "";
            if (auxiliary != null && !string.IsNullOrWhiteSpace(auxiliaryLanguage) && !line.PatchOnly &&
                auxiliary.TryGet(line, auxiliaryLanguage, out var auxEntry))
            {
                auxSuffix = $"\n辅助译文 [{EmbeddedMultilingualText.LanguageDisplayName(auxEntry.TargetLanguage)}]　{auxEntry.TranslatedText}";
            }
            yield return (line.StorySection.Length > 0 ? line.SequenceLabel + "　" : "") + "[" + line.Id + "] " + line.DisplaySpeaker + "：" +
                (line.OriginalLanguage is { Length: > 0 } originalLanguage ? $" [{originalLanguage}] " : "") + (line.PatchOnly ? "原句待核对" : line.Original) +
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
        var dialog = new SaveFileDialog { Filter = "JSONL 翻译模板|*.jsonl", FileName = SafeFiles.Slug(displayed.Document.Title) + "_翻译模板.jsonl" };
        if (dialog.ShowDialog(this) != true) return;
        await ExportProjectTextAsync(displayed, dialog.FileName, new UTF8Encoding(false), "翻译模板已导出。",
            project => TranslationTemplateRows(project, language));
    }

    internal static IEnumerable<string> TranslationTemplateRows(ProjectSession project) =>
        TranslationTemplateRows(project, null);

    internal static IEnumerable<string> TranslationTemplateRows(ProjectSession project, string? language)
    {
        string? selected = EmbeddedMultilingualText.CanonicalLanguageBucket(language);
        return project.Lines.Where(line => line.IsStoryText && !line.PatchOnly)
            .Select(line => JsonSerializer.Serialize(new TranslationTemplateRow(line, selected), DataJson.LineOptions));
    }

    private sealed class TranslationTemplateRow(DialogueLine line, string? language)
    {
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

    internal async Task ExportProjectTextAsync(ProjectSession displayed, string destination, Encoding encoding, string completed,
        Func<ProjectSession, IEnumerable<string>> rows, bool includeAuxiliary = false)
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
            await Task.Run(() =>
            {
                string target = ProjectExportDestination.Validate(displayed, destination, token);
                DialogueOrder.Apply(project, token);
                string temp = target + "." + Guid.NewGuid().ToString("N") + ".part";
                try
                {
                    using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var output = new StreamWriter(file, encoding))
                    {
                        foreach (var row in rows(project))
                        {
                            token.ThrowIfCancellationRequested();
                            output.WriteLine(row);
                        }
                    }
                    ProjectExportDestination.Publish(displayed, temp, target, token);
                }
                finally { TemporaryFiles.Delete(temp); }
            }, token);
            StatusText.Text = completed;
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
    private void Remember(ProjectSession session)
    {
        if (!TryUpdateSettings(() => _settingsStore.Register(session))) _settings.RememberProject(session);
        RefreshRecent();
    }
    private void LibrarySearchChanged(object sender, TextChangedEventArgs e) => RefreshRecent();
    private void RefreshRecent()
    {
        if (RecentItems == null || LibrarySearchBox == null) return;
        foreach (var record in _settings.Recent.Where(r => r.Coverage.Length == 0))
        {
            record.RefreshFromDisk();
            if (record.Coverage.Length == 0) record.Coverage = "文案与语音对应：尚未核对";
        }
        var query = LibrarySearchBox.Text.Trim();
        var records = _settings.Recent.Where(p => query.Length == 0 ||
            p.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            p.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            p.Root.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            p.Engine.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!records.SequenceEqual(RecentItems.Items.Cast<RecentProject>()))
            RecentItems.ItemsSource = records;
        LibraryCountLabel.Text = _settings.Recent.Count.ToString("N0") + " 条项目记录 · 保存在本机";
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
            Notify(nameof(CanStartAction));
            RefreshProjectActionAvailability();
            ShowBackgroundLocalDownloadStatus(null);
        }
        CancelCoDiagnosis();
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
        if (TranslationSettingsView.HasActiveLocalOperations)
        {
            e.Cancel = true;
            StatusText.Text = "正在结束本地离线引擎操作，完成后自动关闭。";
            _taskCancellation?.Cancel();
            _videoSaveCancellation?.Cancel();
            CancelOpening();
            CancelViewPreparation();
            _closingAfterLocalOperations = true;
            _ = CloseAfterLocalOperationsAsync();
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
        ReleaseBrowseSession(); StopVideoPreview();
    }

    private async Task CloseAfterLocalOperationsAsync()
    {
        try { await TranslationSettingsView.CancelAndWaitLocalOperationsAsync(); }
        catch (Exception error) { ShowError(error); }
        finally
        {
            _closingAfterLocalOperations = false;
            _ = Dispatcher.BeginInvoke(new Action(Close));
        }
    }

    protected override void OnClosed(EventArgs e)
    {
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
            title = Title, theme = "blue", folderSelectionOnly = true, detectedCandidates,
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
