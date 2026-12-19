using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(180);
    private ProjectBrowseView? _browse;
    private CancellationTokenSource? _openCancellation;
    private CancellationTokenSource? _viewPreparationCancellation;
    private CancellationTokenSource? _filterCancellation;
    private Task _filterTask = Task.CompletedTask;
    private long _filterVersion;
    private bool _suppressFilter;
    private bool _bindingResults;
    private bool _refreshFilterWhenIdle;
    private string _visibleFilter = "all";
    private string? _visibleTranslationLanguage;

    public Task OpenProjectAsync(string folder) => OpenProjectAsync(folder, null);

    private async Task OpenProjectAsync(string folder, RecentProject? record, bool fromCoTask = false)
    {
        if (_closeRequested || _busy && _openCancellation == null) return;
        var taskHistory = fromCoTask ? CoTaskController?.History : null;
        CancelOpening();
        // A finished task points at a specific project ID. Keep the current session
        // and its drafts intact until that ID has been verified under the project lock.
        if (!fromCoTask)
        {
            ReleaseBrowseSession();
            if (CurrentPage is WorkspacePage.Results or WorkspacePage.Composition or WorkspacePage.Videos or WorkspacePage.CoExtract or WorkspacePage.TranslationSettings)
                Navigate(WorkspacePage.Library);
        }
        using var opening = new CancellationTokenSource();
        _openCancellation = opening;
        var token = opening.Token;
        Busy(true);
        OpenCancelButton.IsEnabled = true;
        OpenCancelButton.Visibility = Visibility.Visible;
        StatusText.Text = "正在读取项目索引和核验脚本…";
        var progress = new Progress<string>(message =>
        {
            if (ReferenceEquals(_openCancellation, opening) && !token.IsCancellationRequested) StatusText.Text = message;
        });
        try
        {
            var view = await Task.Run(() =>
            {
                var project = record == null ? ProjectRepository.OpenForBrowse(folder, token) :
                    ProjectRepository.OpenLibraryRecord(record, token);
                ((IProgress<string>)progress).Report("正在准备分类和说话人筛选…");
                return new ProjectBrowseView(project, token);
            }, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_openCancellation, opening)) return;
            if (fromCoTask) ReleaseBrowseSession();
            ShowPreparedSession(view, true);
            var session = view.Project;
            // Opening a receipt never grants library registration or retries a failed registration.
            if (!fromCoTask)
            {
                Remember(session, opened: true);
                if (!_renderMode && session.Document.CoExtraction != null)
                    new CoTaskHistory(_stateRoot, null, session.Root, session.Document.SourceRoot).Opened(session.Document.ProjectId);
            }
            else
            {
                if (TryUpdateSettings(() => _settingsStore.RecordOpened(session, registerIfMissing: false))) RefreshRecent();
                taskHistory?.Opened(session.Document.ProjectId);
            }
            if (_candidate == null && !session.Document.Imported) _lastOutput = session.Root;
            StatusText.Text = "已载入 " + session.Assets.Count.ToString("N0") + " 个资源 · " +
                (record?.IndexRoot != null ? "原索引使用旧路径，当前只读浏览" : session.Document.Status);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (ReferenceEquals(_openCancellation, opening)) StatusText.Text = "已取消打开项目。";
        }
        catch (Exception error)
        {
            if (ReferenceEquals(_openCancellation, opening)) ShowError(error);
        }
        finally
        {
            if (ReferenceEquals(_openCancellation, opening))
            {
                _openCancellation = null;
                OpenCancelButton.Visibility = Visibility.Collapsed;
                Busy(false);
            }
        }
    }

    private void CancelOpening() => _openCancellation?.Cancel();
    private void CancelViewPreparation() => _viewPreparationCancellation?.Cancel();

    public void DisplaySession(ProjectSession session, bool showResults = true) =>
        ShowPreparedSession(new ProjectBrowseView(session, CancellationToken.None), showResults);

    private async Task RefreshDisplayedSessionAsync(ProjectSession previous, ProjectSession project, bool showResults, string filter = "all")
    {
        bool CanRefresh() => !_closeRequested && ReferenceEquals(_session, previous) &&
            (!showResults || CurrentPage == WorkspacePage.Results);
        if (!CanRefresh()) return;
        var view = await PrepareRefreshAsync(project, previous.HasDeferredVoiceVerification && !project.HasDeferredVoiceVerification);
        if (view != null && CanRefresh()) ShowPreparedSession(view, showResults, filter);
    }

    private async Task<ProjectBrowseView?> PrepareRefreshAsync(ProjectSession project, bool reopen = false)
    {
        CancelViewPreparation();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_taskCancellation?.Token ?? CancellationToken.None);
        _viewPreparationCancellation = source;
        var token = source.Token;
        try
        {
            return await Task.Run(() =>
            {
                var current = reopen ? ProjectRepository.OpenForBrowse(project.Root, token) : project;
                return new ProjectBrowseView(current, token);
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        finally
        {
            if (ReferenceEquals(_viewPreparationCancellation, source)) _viewPreparationCancellation = null;
        }
    }

    private const int VisibleResourceRows = 6;

    private void ResizeResultSummary(object sender, SizeChangedEventArgs e)
    {
        if (ResultsView.ActualHeight <= 0 || ResultPickers == null) return;
        static double Occupied(FrameworkElement item) => item.ActualHeight + item.Margin.Top + item.Margin.Bottom;
        // Each list uses the same row template. Reserve six full rows before sizing the explanation.
        double height = ResultsView.ActualHeight - Occupied(ResultsHeading) - Occupied(ResultStats) -
            Occupied(ResultFilters) - Occupied(ResultPickers) - 22; // card padding, two edges and rounding
        double rowHeight = Math.Clamp(Math.Floor((height - 102) / VisibleResourceRows), 42, 68);
        if (ResultsView.Resources["ResourceRowHeight"] is not double prior || prior != rowHeight)
            ResultsView.Resources["ResourceRowHeight"] = rowHeight;
        CoverageScroll.MaxHeight = Math.Clamp(height - VisibleResourceRows * rowHeight, 24, 214);
    }

    private void PackageDetailsChanged(object sender, RoutedEventArgs e)
    {
        bool show = PackageDetailsToggle.IsChecked == true;
        PackageDetailsPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            CoverageScroll.ScrollToTop();
            return;
        }
        // Wait for the expanded block to be measured, then reveal its first complete line.
        Dispatcher.InvokeAsync(() =>
        {
            if (PackageDetailsToggle.IsChecked == true && CoverageScroll.Content is UIElement content)
                CoverageScroll.ScrollToVerticalOffset(PackageDetailsPane.TranslatePoint(new Point(), content).Y);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void SetPackageDetails(string text, int count, bool reset)
    {
        PackageDetails.Text = text;
        PackageDetailsToggle.Content = $"逐包明细  ·  {count:N0}";
        PackageDetailsToggle.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (reset || count == 0)
        {
            PackageDetailsToggle.IsChecked = false;
            CoverageScroll.ScrollToTop();
        }
    }

    private void ShowPreparedSession(ProjectBrowseView view, bool showResults, string filter = "all")
    {
        CancelFiltering();
        _refreshFilterWhenIdle = false;
        ClearPreview();
        var session = view.Project;
        bool projectChanged = !ReferenceEquals(_session, session);
        if (projectChanged)
        {
            CancelLegacyComposePreview();
            _bindingResults = true;
            try { AssetList.SelectedItem = StoryList.SelectedItem = null; }
            finally { _bindingResults = false; }
        }
        _session = session;
        SyncTranslationSettingsProject();
        _lastLibraryProjectRoot = session.Root;
        BindCoProject();
        _browse = view;
        SetAuxiliaryProject(session);
        _filter = filter;
        _suppressFilter = true;
        try
        {
            SpeakerPicker.ItemsSource = view.Speakers;
            SpeakerPicker.SelectedIndex = 0;
            StoryVersionPicker.ItemsSource = view.StoryChoices;
            StoryVersionPicker.SelectedIndex = 0;
            RoutePicker.ItemsSource = view.Routes;
            RoutePicker.SelectedIndex = 0;
            TranslationLanguagePicker.ItemsSource = view.TranslationLanguages;
            TranslationLanguagePicker.SelectedIndex = 0;
            CategoryPicker.ItemsSource = view.Categories;
            CategoryPicker.SelectedIndex = 0;
            SearchBox.Text = "";
            SuggestionOnlyBox.IsChecked = false;
            SuggestionOnlyBox.Content = $"仅看候选原句（{view.Suggestions:N0}）";
        }
        finally { _suppressFilter = false; }

        BindCompositionProject();
        if (showResults) Navigate(WorkspacePage.Results);
        else if (CurrentPage == WorkspacePage.Videos) BindVideoProject();
        OrganizedFolderButton.Visibility = OrganizeAgain.Visibility = session.Document.Imported ? Visibility.Collapsed : Visibility.Visible;
        OrganizedFolderButton.Content = NeedsOrganizationUpdate(session) ? "按新版规则整理" :
            view.HasOrganizedReport ? "打开分类文件夹" : "整理到分类文件夹";
        ProjectTitle.Text = session.Document.Title;
        BindCgResume(session);
        UpdateResultProposalActions(session.Document);
        ProjectSubtitle.Text = session.Document.Engine + "   ·   " + session.Document.Status + "\n" +
            ExtractionSource.Describe(session.Document.ExtractionSource);
        RecheckButton.Visibility = view.CanRecheck ? Visibility.Visible : Visibility.Collapsed;
        ParseTextButton.Visibility = CanParseText(session) ? Visibility.Visible : Visibility.Collapsed;
        ImageStat.Text = view.Images.ToString("N0");
        SceneAudioButton.Visibility = view.HasSceneAudio ? Visibility.Visible : Visibility.Collapsed;
        PatchFilterButton.Content = ProjectOrganizer.TranslationFolder(session.Document);
        PatchFilterButton.Visibility = view.HasPatch ? Visibility.Visible : Visibility.Collapsed;
        MetaFilterButton.Visibility = view.HasMeta ? Visibility.Visible : Visibility.Collapsed;
        DynamicPortraitFilterButton.Visibility = view.HasDynamicPortraits ? Visibility.Visible : Visibility.Collapsed;
        AudioStat.Text = view.Audio.ToString("N0");
        var textCounts = DialogueLineCounts.From(session.Lines);
        TextStat.Text = $"{textCounts.BodyLines:N0}  /  {textCounts.BodyVoiceLinks:N0}" +
            (textCounts.ChoiceLines > 0 ? $"  ·  {textCounts.ChoiceLines:N0} 选项" : "");
        if (view.Sources != null) TextStat.Text += " · 多版本";
        TextStat.ToolTip = textCounts.Describe() +
            (view.Sources != null ? "\n按来源统计，包含不同版本的重叠台词。请在文案列表按版本筛选。" : "") +
            $"\n语音候选 {session.Document.VoiceCandidateCount:N0} 条。" +
            (textCounts.BodyLines == 0 ? "\n当前项目未见正文，请检查脚本导出和解析报告。" : "") +
            "\n用 voice-align <项目> --mode inspect 只读检查。规则示例见 capabilities --summary 的 voiceAlignment.examples。" +
            "\n用 --mode match --rule <文件> 试配，确认后再添加 --apply，保留 snapshotId 以便回滚。";
        ProjectNotes.Text = string.Join("\n", session.Document.Notes) + "\n立绘：" + session.Document.CompositionStatus;
        bool pgd = !session.Document.Imported && view.HasPgd;
        ConvertPgdButton.Visibility = pgd ? Visibility.Visible : Visibility.Collapsed;
        RefreshProjectActionAvailability();
        ImageConversionLabel.Text = session.Document.ImageConversionStatus + "\n" + string.Join("\n",
            session.Document.CompletionStages.Select(stage => stage.Name + " · " + StageLabel(stage.State) + " · " + stage.Description));
        string protection = PackageCoverage.ProtectionSummary(session.Document.PackageCoverage);
        var gaps = ExtractionGap.Collect(session.Document.PackageCoverage);
        string issues = gaps.Length == 0 ? "" : $"有 {gaps.Length:N0} 个来源待核，见逐包明细。";
        var sourceCoverage = ProjectSourceCoverage.From(session);
        string mapped = string.Join("\n", sourceCoverage.ExternalPackages.Select(row =>
            $"{row.Source} · 外部声明成员 {row.Members:N0} · 派生 {row.Derivatives:N0} · 媒体核验 {row.MediaVerified:N0}" +
            $" · 文本 {row.TextFiles:N0} · 原样一致 {row.RangeVerified:N0} · 像素一致 {row.PixelsMatched:N0} · 证据冲突 {row.Review?.Conflicts:N0}"));
        string? scriptCheck = session.Document.CoExtraction is { } co
            ? co.ScriptAcceptance?.Description ?? ScriptAcceptance.UnrecordedDescription : null;
        var initial = session.Document.CoExtraction?.InitialIntake;
        string intakeStatus = initial is { Rejected: > 0 }
            ? $"首次入库 · 台词 {initial.Imported:N0}/{initial.Declared:N0}，拒收 {initial.Rejected:N0} 条" +
              (initial.PrimaryCode == "invalid-dialogue-kind" ? "（台词类型错误）" : "") +
              "。补丁后的结果见当前剧本核对。\n" : "";
        CoverageLabel.Text = intakeStatus + ProjectTextService.Summary(session.Document) +
            (session.Document.CoExtraction?.ImageReadiness is { } imageInfo ? "\n" + imageInfo.Description : "") +
            (view.BoundLines == 0 ? "" : $"\n全部文案 · 有语音路径 {view.BoundLines:N0} 行 · 绑定 {view.BoundTracks:N0} 轨次 · 去重 {view.DistinctTracks:N0} 轨 · 实播未统计") +
            (scriptCheck == null ? "" : "\n" + scriptCheck) +
            "\n" + sourceCoverage.Description +
            (issues.Length > 0 ? "\n" + issues : "") + (protection.Length > 0 ? "\n" + protection : "") +
            (session.Document.OrganizationStatus.Length > 0 ? "\n" + session.Document.OrganizationStatus : "");
        var packageDetails = gaps.Select(g => g.Description).Concat(mapped.Length == 0 ? [] : new[] { mapped });
        SetPackageDetails(string.Join("\n", packageDetails), gaps.Length + sourceCoverage.ExternalPackages.Length, projectChanged);
        ApplyFilter();
    }

    private void ReleaseBrowseSession()
    {
        if (_session == null) ResetPortraitWorkbench();
        CancelFiltering();
        SetAuxiliaryProject(null);
        MetaFilterButton.Visibility = Visibility.Collapsed;
        DynamicPortraitFilterButton.Visibility = Visibility.Collapsed;
        CancelViewPreparation();
        _refreshFilterWhenIdle = false;
        _session = null;
        BindCgResume(null);
        SyncTranslationSettingsProject();
        BindCoProject();
        _browse = null;
        ClearPreview();
        _suppressFilter = _bindingResults = true;
        try
        {
            AssetList.ItemsSource = StoryList.ItemsSource = null;
            SpeakerPicker.ItemsSource = RoutePicker.ItemsSource = CategoryPicker.ItemsSource = null;
            StoryVersionPicker.ItemsSource = null;
            StoryVersionPicker.Visibility = Visibility.Collapsed;
            TranslationLanguagePicker.ItemsSource = null;
            TranslationLanguagePicker.Visibility = Visibility.Collapsed;
            SearchBox.Clear();
        }
        finally { _suppressFilter = _bindingResults = false; }
        ProjectTitle.Text = ProjectSubtitle.Text = ProjectNotes.Text = CoverageLabel.Text = "";
        SetPackageDetails("", 0, true);
        ImageStat.Text = AudioStat.Text = TextStat.Text = "";
        TextStat.ToolTip = null;
        BindVideoProject();
        BindCompositionProject();
        RefreshProjectActionAvailability();
    }

    private void CancelFiltering()
    {
        _filterVersion++;
        var previous = _filterCancellation;
        _filterCancellation = null;
        previous?.Cancel();
    }

    private void SpeakerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_busy && !_suppressFilter) ApplyFilter();
    }

    private void CategorySelected(object sender, SelectionChangedEventArgs e)
    {
        if (_busy || _suppressFilter || _session == null) return;
        if (CategoryPicker.SelectedIndex > 0 && CategoryPicker.SelectedItem is string category) _filter = "group:" + category;
        else if (_filter.StartsWith("group:", StringComparison.Ordinal)) _filter = "all";
        else return;
        ApplyFilter();
    }

    private void FilterClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _suppressFilter || _session == null || sender is not Button { Tag: string filter }) return;
        _filter = filter;
        _suppressFilter = true;
        try { CategoryPicker.SelectedIndex = 0; }
        finally { _suppressFilter = false; }
        ApplyFilter();
    }

    private void SuggestionFilterClick(object sender, RoutedEventArgs e)
    {
        if (!_busy && !_suppressFilter) ApplyFilter();
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!_busy && !_suppressFilter) RequestFilter(debounce: true);
    }

    private void ApplyFilter() => RequestFilter(debounce: false);

    private StorySelection SelectedStoryVersion(string mode) => mode is "story" or "patch-text"
        ? (StoryVersionPicker.SelectedItem as ProjectBrowseView.StoryChoice)?.Selection ?? StorySelection.All
        : StorySelection.All;

    private string? SelectedTranslationLanguage(string mode) => mode == "patch-text"
        ? (TranslationLanguagePicker.SelectedItem as ProjectBrowseView.LanguageChoice)?.Bucket : null;

    private void RequestFilter(bool debounce)
    {
        if (_suppressFilter || _browse is not { } view) return;
        CancelFiltering();
        var filter = new ProjectBrowseView.Filter(_filter, SearchBox.Text.Trim(),
            ProjectBrowseView.UsesSpeaker(_filter) && SpeakerPicker.SelectedIndex > 0 ? SpeakerPicker.SelectedItem as string : null,
            ProjectBrowseView.UsesRoute(_filter) && RoutePicker.SelectedIndex > 0 ? RoutePicker.SelectedItem as string : null,
            _filter == "patch-text" && view.Suggestions > 0 && SuggestionOnlyBox.IsChecked == true,
            SelectedTranslationLanguage(_filter), SelectedStoryVersion(_filter));
        if (!debounce && filter.Query.Length == 0)
        {
            PublishFilter(view, filter, view.Find(filter, CancellationToken.None));
            return;
        }

        var cancellation = new CancellationTokenSource();
        _filterCancellation = cancellation;
        _filterTask = FilterAsync(_filterTask, view, filter, debounce, _filterVersion, cancellation);
    }

    private async Task FilterAsync(Task previous, ProjectBrowseView view, ProjectBrowseView.Filter filter, bool debounce,
        long version, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        bool Current() => !token.IsCancellationRequested && version == _filterVersion && ReferenceEquals(view, _browse);
        try
        {
            await previous;
            if (debounce) await Task.Delay(SearchDelay, token);
            var result = await Task.Run(() => view.Find(filter, token), token);
            if (Current()) PublishFilter(view, filter, result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (Current()) ShowError(error);
        }
        finally
        {
            if (ReferenceEquals(_filterCancellation, cancellation)) _filterCancellation = null;
            cancellation.Dispose();
        }
    }

    private void PublishFilter(ProjectBrowseView view, ProjectBrowseView.Filter filter, ProjectBrowseView.FilterResult result)
    {
        bool isText = result.Lines != null;
        bool changedMode = _visibleFilter != filter.Mode;
        bool changedLanguage = _visibleTranslationLanguage != filter.TranslationLanguage;
        _visibleFilter = filter.Mode;
        _visibleTranslationLanguage = filter.TranslationLanguage;
        SuggestionOnlyBox.Visibility = filter.Mode == "patch-text" && view.Suggestions > 0 ? Visibility.Visible : Visibility.Collapsed;
        StoryVersionPicker.Visibility = view.Sources != null && filter.Mode is "story" or "patch-text"
            ? Visibility.Visible : Visibility.Collapsed;
        RoutePicker.Visibility = ProjectBrowseView.UsesRoute(filter.Mode) && view.Routes.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        SpeakerPicker.Visibility = ProjectBrowseView.UsesSpeaker(filter.Mode) ? Visibility.Visible : Visibility.Collapsed;
        TranslationLanguagePicker.Visibility = filter.Mode == "patch-text" && view.TranslationLanguages.Length > 1
            ? Visibility.Visible : Visibility.Collapsed;
        StoryList.Tag = filter.TranslationLanguage;
        StoryList.Visibility = isText ? Visibility.Visible : Visibility.Collapsed;
        AssetList.Visibility = isText ? Visibility.Collapsed : Visibility.Visible;
        if (isText && changedMode)
            StoryList.ItemTemplate = (DataTemplate)FindResource(filter.Mode == "patch-text" ? "PatchRow" : "StoryRow");

        _bindingResults = true;
        try
        {
            if (result.Lines is { } lines)
            {
                AssetList.ItemsSource = null;
                var selected = StoryList.SelectedItem as DialogueLine;
                StoryList.SelectionMode = SelectionMode.Single;
                StoryList.ItemsSource = lines;
                if (selected != null && StoryList.SelectedItem == null && lines.Contains(selected)) StoryList.SelectedItem = selected;
            }
            else
            {
                StoryList.ItemsSource = null;
                var selected = AssetList.SelectedItem as AssetRecord;
                AssetList.ItemsSource = result.Assets;
                if (selected != null && AssetList.SelectedItem == null && result.Assets?.Contains(selected) == true) AssetList.SelectedItem = selected;
            }
        }
        finally { _bindingResults = false; }

        SyncResultPreview(changedMode, changedLanguage);
        RefreshAuxiliaryScopes();
        if (filter.Mode == "story" && result.Lines?.Count == 0 && filter.Query.Length == 0 && view.StoryLines == 0)
            PreviewHint.Text = "本项目尚未解析剧情文案。可在类别筛选中查看其他文案。";
    }

    private void SyncResultPreview(bool changedMode = false, bool changedLanguage = false)
    {
        bool isText = ProjectBrowseView.IsText(_visibleFilter);
        if (isText && StoryList.SelectedItem is DialogueLine line)
        {
            if (changedMode || !ReferenceEquals(line, _previewLine)) ShowStoryLine(line);
            else if (changedLanguage) ShowStoryText(line);
        }
        else if (!isText && AssetList.SelectedItem is AssetRecord asset)
        {
            if (!ReferenceEquals(asset, _previewAsset)) ShowAsset(asset);
        }
        else if (_previewLine != null || _previewAsset != null || changedMode) ClearPreview();
    }
}
