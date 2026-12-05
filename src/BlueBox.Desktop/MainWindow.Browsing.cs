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

    public async Task OpenProjectAsync(string folder)
    {
        if (_closeRequested || _busy && _openCancellation == null) return;
        CancelOpening();
        ReleaseBrowseSession();
        if (CurrentPage is WorkspacePage.Results or WorkspacePage.Composition or WorkspacePage.Videos or WorkspacePage.CoExtract or WorkspacePage.TranslationSettings)
            Navigate(WorkspacePage.Library);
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
                var project = ProjectRepository.OpenForBrowse(folder, token);
                ((IProgress<string>)progress).Report("正在准备分类和说话人筛选…");
                return new ProjectBrowseView(project, token);
            }, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_openCancellation, opening)) return;
            ShowPreparedSession(view, true);
            var session = view.Project;
            Remember(session);
            if (_candidate == null && !session.Document.Imported) _lastOutput = session.Root;
            StatusText.Text = "已载入 " + session.Assets.Count.ToString("N0") + " 个资源 · " + session.Document.Status;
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

    private void ShowPreparedSession(ProjectBrowseView view, bool showResults, string filter = "all")
    {
        CancelFiltering();
        _refreshFilterWhenIdle = false;
        ClearPreview();
        var session = view.Project;
        if (!ReferenceEquals(_session, session))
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
        ProjectSubtitle.Text = session.Document.Engine + "   ·   " + session.Document.Status;
        RecheckButton.Visibility = view.CanRecheck ? Visibility.Visible : Visibility.Collapsed;
        ParseTextButton.Visibility = CanParseText(session) ? Visibility.Visible : Visibility.Collapsed;
        ImageStat.Text = view.Images.ToString("N0");
        SceneAudioButton.Visibility = view.HasSceneAudio ? Visibility.Visible : Visibility.Collapsed;
        PatchFilterButton.Content = ProjectOrganizer.TranslationFolder(session.Document);
        PatchFilterButton.Visibility = view.HasPatch ? Visibility.Visible : Visibility.Collapsed;
        MetaFilterButton.Visibility = view.HasMeta ? Visibility.Visible : Visibility.Collapsed;
        DynamicPortraitFilterButton.Visibility = view.HasDynamicPortraits ? Visibility.Visible : Visibility.Collapsed;
        AudioStat.Text = view.Audio.ToString("N0");
        TextStat.Text = $"{view.StoryLines:N0}  /  {view.VoicedStoryLines:N0}" +
            (session.Document.VoiceCandidateCount > 0 ? $"  ·  {session.Document.VoiceCandidateCount:N0} 候选" : "");
        ProjectNotes.Text = string.Join("\n", session.Document.Notes) + "\n立绘：" + session.Document.CompositionStatus;
        bool pgd = !session.Document.Imported && view.HasPgd;
        ConvertPgdButton.Visibility = pgd ? Visibility.Visible : Visibility.Collapsed;
        RefreshProjectActionAvailability();
        ImageConversionLabel.Text = session.Document.ImageConversionStatus + "\n" + string.Join("\n",
            session.Document.CompletionStages.Select(stage => stage.Name + " · " + StageLabel(stage.State) + " · " + stage.Description));
        string protection = PackageCoverage.ProtectionSummary(session.Document.PackageCoverage);
        CoverageLabel.Text = ProjectTextService.Summary(session.Document) + (protection.Length > 0 ? "\n" + protection : "") +
            (session.Document.OrganizationStatus.Length > 0 ? "\n" + session.Document.OrganizationStatus : "");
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
        SyncTranslationSettingsProject();
        BindCoProject();
        _browse = null;
        ClearPreview();
        _suppressFilter = _bindingResults = true;
        try
        {
            AssetList.ItemsSource = StoryList.ItemsSource = null;
            SpeakerPicker.ItemsSource = RoutePicker.ItemsSource = CategoryPicker.ItemsSource = null;
            TranslationLanguagePicker.ItemsSource = null;
            TranslationLanguagePicker.Visibility = Visibility.Collapsed;
            SearchBox.Clear();
        }
        finally { _suppressFilter = _bindingResults = false; }
        ProjectTitle.Text = ProjectSubtitle.Text = ProjectNotes.Text = CoverageLabel.Text = "";
        ImageStat.Text = AudioStat.Text = TextStat.Text = "";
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
            SelectedTranslationLanguage(_filter));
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
