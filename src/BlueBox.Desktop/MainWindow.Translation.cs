using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using BlueBox.Core;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private sealed record AuxiliaryLanguage(string Code, string Name);

    private static readonly AuxiliaryLanguage[] AuxiliaryLanguages =
        new[] { "zh-Hans", "zh-Hant", "en", "ja" }
        .Select(code => new AuxiliaryLanguage(code, EmbeddedMultilingualText.LanguageDisplayName(code))).ToArray();

    private sealed class AuxiliaryProject(ProjectSession project)
    {
        internal readonly ProjectSession Project = project;
        internal readonly AuxiliaryTranslationStore Store = new(project);
        internal readonly DialogueLine[] Originals = project.Lines.Where(IsAuxiliaryOriginal).ToArray();
        private volatile ConcurrentDictionary<(string, string), AuxiliaryTranslationEntry> _entries = new();
        private readonly object _entryChanges = new();
        private Dictionary<string, int> _translatedCounts = new(StringComparer.Ordinal);
        private int _version;
        internal bool Ready;
        internal string Note = "";
        internal int Version => Volatile.Read(ref _version);

        internal bool TryGet(DialogueLine line, string language, out AuxiliaryTranslationEntry? entry)
        {
            if (_entries.TryGetValue((line.Id, language), out entry) &&
                StringComparer.OrdinalIgnoreCase.Equals(entry.OriginalSha256, AuxiliaryTranslationStore.HashOriginal(line.Original)))
                return true;
            entry = null;
            return false;
        }

        internal string? FindText(DialogueLine line, string language) =>
            TryGet(line, language, out var entry) ? entry!.TranslatedText : null;

        internal int CountTranslated(string language)
        {
            lock (_entryChanges) return _translatedCounts.GetValueOrDefault(language);
        }

        internal void LoadEntries(ConcurrentDictionary<(string, string), AuxiliaryTranslationEntry> entries, Dictionary<string, int> counts)
        {
            lock (_entryChanges)
            {
                _entries = entries;
                _translatedCounts = counts;
                Interlocked.Increment(ref _version);
            }
        }

        internal void Update(AuxiliaryTranslationEntry entry)
        {
            lock (_entryChanges)
            {
                var key = (entry.LineId, entry.TargetLanguage);
                if (_entries.TryAdd(key, entry))
                    _translatedCounts[entry.TargetLanguage] = _translatedCounts.GetValueOrDefault(entry.TargetLanguage) + 1;
                else _entries[key] = entry;
                Interlocked.Increment(ref _version);
            }
        }

        internal void Remove(DialogueLine line, string language)
        {
            lock (_entryChanges)
            {
                if (!_entries.TryRemove((line.Id, language), out _)) return;
                _translatedCounts[language]--;
                Interlocked.Increment(ref _version);
            }
        }
    }

    private sealed class AuxiliaryOperation(AuxiliaryProject project, string language, bool batch) : IDisposable
    {
        private readonly ConcurrentDictionary<string, StringBuilder> _activeLines = new(StringComparer.Ordinal);
        internal readonly AuxiliaryProject Project = project;
        internal readonly string Language = language;
        internal readonly bool IsBatch = batch;
        internal readonly CancellationTokenSource Cancellation = new();
        internal volatile BatchTranslationSession? Batch;
        internal volatile BatchTranslationProgress? Progress;
        internal DialogueLine? CompletedLine;
        internal bool NoRetryNeeded;

        internal void Start(DialogueLine line) => _activeLines.TryAdd(line.Id, new StringBuilder());

        internal void Append(DialogueLine line, string delta)
        {
            if (_activeLines.TryGetValue(line.Id, out var content))
            {
                lock (content) content.Append(delta);
            }
        }

        internal bool TryGetPreview(DialogueLine line, out string text)
        {
            text = "";
            if (!_activeLines.TryGetValue(line.Id, out var content)) return false;
            lock (content) text = content.ToString();
            return true;
        }

        internal void RecordProgress(BatchTranslationProgress progress)
        {
            _activeLines.TryRemove(progress.LineId, out _);
            Progress = progress;
        }

        public void Dispose()
        {
            Batch?.Dispose();
            Cancellation.Dispose();
        }
    }

    private readonly TranslationSettingsStore _translationSettingsStore;
    private readonly LocalTranslationCatalog _localCatalog;
    private readonly LocalLlamaServerManager _localLlamaManager;
    private readonly HashSet<DialogueLine> _auxCheckedLines = [];
    private DispatcherTimer? _auxUpdateTimer;
    private AuxiliaryProject? _auxProject;
    private AuxiliaryOperation? _auxOperation;
    private AuxiliaryProject? _auxBadgeProject;
    private int _auxBadgeVersion;
    private string? _auxBadgeLanguage;
    private AuxiliaryProject? _auxBatchBadgeProject;
    private bool _auxBatchBadgeVisible;
    private int _auxBatchBadgeVersion = -1;
    private int _auxCheckVersion;
    private string _auxLanguage = "zh-Hans";
    private bool _auxSettingLanguage;
    private bool _auxBatchOpen;
    private object? _auxFilteredItems;
    private int _auxFilteredCount;
    private int[] _auxScopeCounts = [0, 0, 0];
    private (string Language, int Checked, int Filtered, int Total, int Translated)? _auxBatchSummary;
    private IReadOnlyList<FailedTranslation> _auxFailedLines = [];
    private BatchTranslationProgress? _auxLastProgress;
    private string _auxMessage = "";

    private void InitializeAuxiliaryTranslation()
    {
        _auxUpdateTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(60) };
        _auxUpdateTimer.Tick += (_, _) => RefreshAuxiliaryTranslation();
        AuxTargetLanguagePicker.ItemsSource = AuxiliaryLanguages;
        AuxBatchTargetLanguagePicker.ItemsSource = AuxiliaryLanguages;
        SelectAuxiliaryLanguage(_auxLanguage);
        AuxBatchPolicyPicker.SelectedIndex = 0;
        TranslationSettingsView.SettingsSaved += (_, _) =>
        {
            try { SelectAuxiliaryLanguage(_translationSettingsStore.Load().TargetLanguage); }
            catch (Exception error) { _auxMessage = AuxiliaryError(error); }
            RefreshAuxiliaryScopes();
        };
    }

    private void ShowTranslationSettings(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction) return;
        Navigate(WorkspacePage.TranslationSettings);
    }

    private void ReturnToTranslationResults(object sender, RoutedEventArgs e)
    {
        if (!CanStartAction) return;
        Navigate(_session != null ? WorkspacePage.Results : WorkspacePage.Library);
        if (_session != null) ApplyFilter();
    }

    private void SelectAuxiliaryLanguage(string language)
    {
        if (!AuxiliaryLanguages.Any(choice => choice.Code == language)) language = "zh-Hans";
        _auxSettingLanguage = true;
        try
        {
            AuxTargetLanguagePicker.SelectedValue = language;
            AuxBatchTargetLanguagePicker.SelectedValue = language;
        }
        finally { _auxSettingLanguage = false; }
        if (_auxLanguage == language) return;
        _auxLanguage = language;
        _auxFailedLines = [];
        _auxLastProgress = null;
        _auxMessage = "";
    }

    private void AuxiliaryTargetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_auxSettingLanguage || (sender as ComboBox)?.SelectedValue is not string language) return;
        SelectAuxiliaryLanguage(language);
        RefreshAuxiliaryScopes();
    }

    private void SetAuxiliaryProject(ProjectSession? session)
    {
        if (ReferenceEquals(_auxProject?.Project, session)) return;
        CancelAuxiliaryWork();
        _auxProject = session == null ? null : new AuxiliaryProject(session);
        _auxBatchOpen = false;
        _auxCheckedLines.Clear();
        _auxCheckVersion++;
        _auxFilteredItems = null;
        _auxFilteredCount = 0;
        _auxScopeCounts = [0, 0, 0];
        _auxFailedLines = [];
        _auxLastProgress = null;
        _auxMessage = "";
        if (_auxProject is { } project) _ = LoadAuxiliaryProjectAsync(project);
        RefreshAuxiliaryTranslation();
    }

    private async Task LoadAuxiliaryProjectAsync(AuxiliaryProject project)
    {
        try
        {
            var (entries, counts, target, note) = await Task.Run(() =>
            {
                var snapshot = project.Store.Load();
                var index = new ConcurrentDictionary<(string, string), AuxiliaryTranslationEntry>();
                var translatedCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                if (snapshot.Entries.Count > 0)
                {
                    var originals = new Dictionary<string, DialogueLine>(project.Originals.Length, StringComparer.Ordinal);
                    foreach (var line in project.Originals) originals[line.Id] = line;
                    foreach (var pair in snapshot.Entries)
                    {
                        if (!originals.TryGetValue(pair.Key.LineId, out var line) ||
                            !StringComparer.OrdinalIgnoreCase.Equals(pair.Value.OriginalSha256, AuxiliaryTranslationStore.HashOriginal(line.Original)))
                            continue;
                        index[pair.Key] = pair.Value;
                        string language = pair.Key.TargetLanguage;
                        translatedCounts[language] = translatedCounts.GetValueOrDefault(language) + 1;
                    }
                }
                string? selected = null;
                string diagnostic = snapshot.Diagnostics.Count > 0
                    ? $"已跳过 {snapshot.Diagnostics.Count:N0} 条损坏的辅助译文记录。" : "";
                try { selected = _translationSettingsStore.Load().TargetLanguage; }
                catch (Exception error) { diagnostic = AuxiliaryError(error); }
                return (index, translatedCounts, selected, diagnostic);
            });
            if (!ReferenceEquals(project, _auxProject) || _closeRequested) return;
            if (target != null) SelectAuxiliaryLanguage(target);
            project.LoadEntries(entries, counts);
            project.Note = note;
            project.Ready = true;
        }
        catch (Exception error)
        {
            if (ReferenceEquals(project, _auxProject) && !_closeRequested) project.Note = AuxiliaryError(error);
        }
        finally
        {
            if (ReferenceEquals(project, _auxProject) && !_closeRequested) RefreshAuxiliaryScopes();
        }
    }

    private static bool IsAuxiliaryOriginal(DialogueLine line) => !line.PatchOnly && !string.IsNullOrWhiteSpace(line.Original);

    private bool IsAuxiliaryView => CurrentPage == WorkspacePage.Results && _auxProject != null &&
        ProjectBrowseView.IsText(_visibleFilter) && _visibleFilter != "patch-text";

    private void RefreshAuxiliaryTranslation()
    {
        RefreshProjectActionAvailability();
        bool hasOriginals = CurrentPage == WorkspacePage.Results && _auxProject is { Originals.Length: > 0 };
        bool visible = IsAuxiliaryView;
        bool batchVisible = visible && _auxBatchOpen;

        AuxBatchButton.Visibility = hasOriginals ? Visibility.Visible : Visibility.Collapsed;
        AuxBatchButton.IsEnabled = hasOriginals && !_busy;
        AuxBatchButton.Content = batchVisible ? "退出批量翻译" : "批量翻译";
        ResultsTranslationSettingsButton.Visibility = hasOriginals ? Visibility.Visible : Visibility.Collapsed;
        ResultsTranslationSettingsButton.IsEnabled = hasOriginals && !_busy;

        SinglePreviewHost.Visibility = batchVisible ? Visibility.Collapsed : Visibility.Visible;
        BatchTranslationPanel.Visibility = batchVisible ? Visibility.Visible : Visibility.Collapsed;
        AuxTranslationToolbar.Visibility = visible && !batchVisible ? Visibility.Visible : Visibility.Collapsed;
        RefreshAuxiliaryBadge(visible, batchVisible);
        if (!batchVisible) _auxBatchSummary = null;
        if (!visible)
        {
            DisplayAuxiliaryText(null, "");
            return;
        }

        var project = _auxProject!;
        var operation = ReferenceEquals(_auxOperation?.Project, project) ? _auxOperation : null;
        string reportedLanguage = EmbeddedMultilingualText.LanguageDisplayName(_auxLanguage);
        bool canWrite = project.Ready && !project.Project.Document.Imported && _auxOperation == null && !_busy && !_closeRequested;

        if (batchVisible)
        {
            DisplayAuxiliaryText(null, "");
        }
        else
        {
            var line = StoryList.SelectedItem as DialogueLine;
            AuxiliaryTranslationEntry? entry = null;
            if (line != null && IsAuxiliaryOriginal(line)) project.TryGet(line, _auxLanguage, out entry);
            if (line != null && operation?.Language == _auxLanguage && operation.TryGetPreview(line, out string streaming))
                DisplayAuxiliaryText($"正在翻译 [{reportedLanguage}]…", streaming);
            else DisplayAuxiliaryText(entry == null ? null : $"辅助译文 [{reportedLanguage}] · {entry.Model}", entry?.TranslatedText ?? "");

            AuxTranslateButton.Content = entry == null ? "翻译本句" : "重翻本句";
            AuxTranslateButton.IsEnabled = canWrite && line != null && IsAuxiliaryOriginal(line);
            AuxClearButton.Visibility = entry != null ? Visibility.Visible : Visibility.Collapsed;
            AuxClearButton.IsEnabled = canWrite && entry != null;
            AuxTargetLanguagePicker.IsEnabled = _auxOperation == null && project.Ready;
        }

        string statusText = _auxMessage.Length > 0 ? _auxMessage :
            project.Project.Document.Imported ? "只读导入项目无法保存辅助译文。" :
            project.Note.Length > 0 ? project.Note : !project.Ready ? "正在读取辅助译文…" : "";
        AuxTranslationStatus.Text = statusText;
        AuxTranslationStatus.Visibility = !batchVisible && statusText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!batchVisible) return;

        bool cancelling = operation?.Cancellation.IsCancellationRequested == true;
        var summary = (Language: _auxLanguage, Checked: _auxCheckedLines.Count, Filtered: _auxFilteredCount,
            Total: project.Originals.Length, Translated: project.CountTranslated(_auxLanguage));
        if (_auxBatchSummary != summary)
        {
            _auxBatchSummary = summary;
            int untranslatedCount = Math.Max(0, summary.Total - summary.Translated);
            AuxBatchSelectionSummary.Text =
                $"已勾选 {summary.Checked:N0} 条 · 当前筛选列表 {summary.Filtered:N0} 条 · 全项目原文 {summary.Total:N0} 条（跨版本，含更新补丁、外置语言与其他文本，排除仅补丁行）（{reportedLanguage}已译 {summary.Translated:N0} 条 / 未译 {untranslatedCount:N0} 条）";
        }
        AuxBatchCheckAllButton.IsEnabled = _auxOperation == null && !_busy && _auxFilteredCount > 0;
        AuxBatchCheckUntranslatedButton.IsEnabled = _auxOperation == null && !_busy && project.Ready && _auxFilteredCount > 0;
        AuxBatchClearChecksButton.IsEnabled = _auxOperation == null && !_busy && summary.Checked > 0;
        AuxBatchTargetLanguagePicker.IsEnabled = _auxOperation == null && project.Ready;

        AuxBatchStartButton.IsEnabled = canWrite && AuxBatchScopePicker.SelectedIndex is >= 0 and < 3 &&
            _auxScopeCounts[AuxBatchScopePicker.SelectedIndex] > 0;
        AuxBatchPauseButton.IsEnabled = operation?.Batch != null && !cancelling;
        AuxBatchPauseButton.Content = operation?.Batch?.IsPaused == true ? "继续" : "暂停";
        AuxBatchStopButton.IsEnabled = operation?.IsBatch == true && !cancelling;
        AuxBatchRetryButton.Content = _auxFailedLines.Count == 0 ? "重试失败" : $"重试失败 ({_auxFailedLines.Count:N0})";
        AuxBatchRetryButton.IsEnabled = canWrite && _auxFailedLines.Count > 0;
        AuxBatchScopePicker.IsEnabled = AuxBatchPolicyPicker.IsEnabled = _auxOperation == null;

        var progress = operation?.Progress ?? _auxLastProgress;
        int advanced = progress == null ? 0 : progress.Completed + progress.Skipped + progress.Failed;
        AuxBatchProgress.Maximum = progress == null ? 1 : Math.Max(1, progress.Total);
        AuxBatchProgress.Value = advanced;
        AuxBatchProgressText.Text = progress == null ? "" :
            $"{advanced:N0} / {progress.Total:N0} · 已译 {progress.Completed:N0} · 跳过 {progress.Skipped:N0} · 失败 {progress.Failed:N0}" +
            (string.IsNullOrWhiteSpace(progress.SourceScript) ? "" : "\n" + progress.SourceScript);

        AuxBatchStatusText.Text = statusText;
        AuxBatchStatusText.Visibility = statusText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshAuxiliaryBadge(bool visible, bool batchVisible)
    {
        var project = visible ? _auxProject : null;
        int version = project?.Version ?? 0;
        string? language = project == null ? null : _auxLanguage;
        if (!ReferenceEquals(project, _auxBadgeProject) || language != _auxBadgeLanguage || version != _auxBadgeVersion)
        {
            _auxBadgeProject = project;
            _auxBadgeLanguage = language;
            _auxBadgeVersion = version;
            Predicate<DialogueLine>? lookup = project == null ? null :
                line => IsAuxiliaryOriginal(line) && project.TryGet(line, language!, out _);
            AuxTranslatedBadgeConverter.SetContext(StoryList, lookup);
        }

        var batchProject = batchVisible ? _auxProject : null;
        if (!ReferenceEquals(batchProject, _auxBatchBadgeProject) ||
            batchVisible != _auxBatchBadgeVisible ||
            _auxCheckVersion != _auxBatchBadgeVersion)
        {
            _auxBatchBadgeProject = batchProject;
            _auxBatchBadgeVisible = batchVisible;
            _auxBatchBadgeVersion = _auxCheckVersion;
            AuxTranslatedBadgeConverter.SetBatchMode(StoryList, batchVisible ? Visibility.Visible : Visibility.Collapsed);
            Predicate<DialogueLine>? isChecked = batchVisible ? line => _auxCheckedLines.Contains(line) : null;
            AuxTranslatedBadgeConverter.SetBatchSelection(StoryList, isChecked);
        }
    }

    private void DisplayAuxiliaryText(string? title, string text)
    {
        bool visible = title != null;
        AuxTranslationArea.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        AuxTranslationRow.MinHeight = visible ? 104 : 0;
        AuxTranslationRow.Height = visible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        AuxTranslationTitle.Text = title ?? "";
        if (AuxTranslationPreview.Text != text) AuxTranslationPreview.Text = text;
    }

    private void ToggleAuxiliaryBatch(object sender, RoutedEventArgs e)
    {
        if (_busy || _auxProject is not { Originals.Length: > 0 }) return;
        if (_auxBatchOpen && IsAuxiliaryView)
        {
            _auxBatchOpen = false;
            RefreshAuxiliaryTranslation();
            return;
        }
        _auxBatchOpen = true;
        if (!IsAuxiliaryView)
        {
            SwitchToAuxiliaryOriginalView();
            return;
        }
        RefreshAuxiliaryScopes();
    }

    private void CloseAuxiliaryBatch(object sender, RoutedEventArgs e)
    {
        if (!_auxBatchOpen) return;
        _auxBatchOpen = false;
        RefreshAuxiliaryTranslation();
    }

    private void SwitchToAuxiliaryOriginalView()
    {
        if (_browse is not { } view) return;
        string targetFilter = "story";
        int categoryIndex = 0;
        if (view.StoryLines == 0)
        {
            for (int i = 1; i < view.Categories.Length; i++)
            {
                string candidate = "group:" + view.Categories[i];
                if (ProjectBrowseView.IsText(candidate))
                {
                    targetFilter = candidate;
                    categoryIndex = i;
                    break;
                }
            }
        }
        _filter = targetFilter;
        _suppressFilter = true;
        try { CategoryPicker.SelectedIndex = categoryIndex; }
        finally { _suppressFilter = false; }
        ApplyFilter();
    }

    private void AuxiliaryItemCheckClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is CheckBox { DataContext: DialogueLine line } checkBox)
            ToggleAuxiliaryLineChecked(line, checkBox.IsChecked == true);
    }

    private void StoryListPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsAuxiliaryView || !_auxBatchOpen || _busy) return;
        var source = e.OriginalSource as DependencyObject;
        if (FindAncestor<CheckBox>(source, StoryList) != null) return;
        var item = FindAncestor<ListBoxItem>(source, StoryList);
        if (item?.DataContext is not DialogueLine line || !IsAuxiliaryOriginal(line)) return;
        ToggleAuxiliaryLineChecked(line);
        e.Handled = true;
    }

    private void StoryListPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsAuxiliaryView || !_auxBatchOpen || _busy || e.Key != Key.Space) return;
        var source = e.OriginalSource as DependencyObject;
        if (FindAncestor<CheckBox>(source, StoryList) != null) return;
        var item = FindAncestor<ListBoxItem>(source, StoryList);
        if (item?.DataContext is not DialogueLine line || !IsAuxiliaryOriginal(line)) return;
        ToggleAuxiliaryLineChecked(line);
        e.Handled = true;
    }

    private void ToggleAuxiliaryLineChecked(DialogueLine line, bool? explicitChecked = null)
    {
        if (!IsAuxiliaryOriginal(line)) return;
        if (_auxOperation != null)
        {
            _auxCheckVersion++;
            RefreshAuxiliaryTranslation();
            return;
        }
        bool next = explicitChecked ?? !_auxCheckedLines.Contains(line);
        if (next) _auxCheckedLines.Add(line);
        else _auxCheckedLines.Remove(line);
        _auxCheckVersion++;
        RefreshAuxiliaryScopes(preferCheckedScope: _auxCheckedLines.Count > 0);
    }

    private static T? FindAncestor<T>(DependencyObject? node, DependencyObject? stopAt = null) where T : DependencyObject
    {
        while (node != null && !ReferenceEquals(node, stopAt))
        {
            if (node is T match) return match;
            node = node is Visual or Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    private void CheckAllFilteredAuxiliary(object sender, RoutedEventArgs e)
    {
        if (!IsAuxiliaryView || _auxOperation != null) return;
        foreach (var line in StoryList.Items.OfType<DialogueLine>().Where(IsAuxiliaryOriginal))
            _auxCheckedLines.Add(line);
        _auxCheckVersion++;
        RefreshAuxiliaryScopes(preferCheckedScope: _auxCheckedLines.Count > 0);
    }

    private void CheckUntranslatedFilteredAuxiliary(object sender, RoutedEventArgs e)
    {
        if (!IsAuxiliaryView || _auxProject is not { } project || _auxOperation != null) return;
        _auxCheckedLines.Clear();
        foreach (var line in StoryList.Items.OfType<DialogueLine>().Where(line => IsAuxiliaryOriginal(line) && !project.TryGet(line, _auxLanguage, out _)))
            _auxCheckedLines.Add(line);
        _auxCheckVersion++;
        RefreshAuxiliaryScopes(preferCheckedScope: _auxCheckedLines.Count > 0);
    }

    private void ClearCheckedAuxiliary(object sender, RoutedEventArgs e)
    {
        if (!IsAuxiliaryView || _auxOperation != null || _auxCheckedLines.Count == 0) return;
        _auxCheckedLines.Clear();
        _auxCheckVersion++;
        RefreshAuxiliaryScopes();
    }

    private void RefreshAuxiliaryScopes(bool preferCheckedScope = false)
    {
        if (IsAuxiliaryView && _auxBatchOpen)
        {
            if (!ReferenceEquals(StoryList.ItemsSource, _auxFilteredItems))
            {
                _auxFilteredItems = StoryList.ItemsSource;
                _auxFilteredCount = StoryList.Items.OfType<DialogueLine>().Count(IsAuxiliaryOriginal);
            }
            int checkedCount = _auxCheckedLines.Count;
            int total = _auxProject!.Originals.Length;
            int selectedScope = preferCheckedScope ? 0 : Math.Max(0, AuxBatchScopePicker.SelectedIndex);
            if (AuxBatchScopePicker.ItemsSource == null ||
                checkedCount != _auxScopeCounts[0] || _auxFilteredCount != _auxScopeCounts[1] || total != _auxScopeCounts[2])
            {
                _auxScopeCounts = [checkedCount, _auxFilteredCount, total];
                AuxBatchScopePicker.ItemsSource = new[]
                {
                    $"已勾选 ({checkedCount:N0} 条)",
                    $"当前筛选列表 ({_auxFilteredCount:N0} 条)",
                    $"全项目原文 · 跨版本与来源 ({total:N0} 条)"
                };
                AuxBatchScopePicker.SelectedIndex = selectedScope;
            }
            else if (preferCheckedScope && AuxBatchScopePicker.SelectedIndex != 0)
            {
                AuxBatchScopePicker.SelectedIndex = 0;
            }
        }
        RefreshAuxiliaryTranslation();
    }

    private void AuxiliaryScopeChanged(object sender, SelectionChangedEventArgs e) => RefreshAuxiliaryTranslation();

    private bool CanStartAuxiliary() => IsAuxiliaryView && !_busy && !_closeRequested && _auxOperation == null &&
        _auxProject is { Ready: true, Project.Document.Imported: false };

    private async void TranslateAuxiliaryLine(object sender, RoutedEventArgs e)
    {
        if (!CanStartAuxiliary() || StoryList.SelectedItem is not DialogueLine line || !IsAuxiliaryOriginal(line)) return;
        await RunAuxiliaryOperationAsync(false, async operation =>
        {
            var (settings, key, glossary) = await ReadAuxiliaryRequestSettingsAsync(
                operation.Project.Project, operation.Language, operation.Cancellation.Token).ConfigureAwait(false);
            using var translator = TextTranslationEngine.CreateTranslator(settings, key);
            glossary = await ReviewRequestAsync(operation, settings, glossary, [line]).ConfigureAwait(false);
            string? Confirmed(DialogueLine row) => operation.Project.FindText(row, operation.Language);
            var context = TextTranslationEngine.IsMachineTranslation(settings.PresetId)
                ? []
                : TextTranslationEngine.CollectContext(operation.Project.Originals, line, settings.ContextWindow, Confirmed);
            operation.Start(line);
            string translation = await translator.TranslateAsync(new(line.Original, line.Speaker, context, glossary),
                delta => operation.Append(line, delta), operation.Cancellation.Token).ConfigureAwait(false);
            SaveAuxiliaryResult(operation, line, settings, translation);
            operation.CompletedLine = line;
            return "辅助译文已保存。";
        });
    }

    private async void ClearAuxiliaryLine(object sender, RoutedEventArgs e)
    {
        if (!CanStartAuxiliary() || StoryList.SelectedItem is not DialogueLine line || !IsAuxiliaryOriginal(line)) return;
        await RunAuxiliaryOperationAsync(false, operation =>
        {
            operation.Cancellation.Token.ThrowIfCancellationRequested();
            operation.Project.Store.Delete(line, operation.Language);
            operation.Project.Remove(line, operation.Language);
            return Task.FromResult("已清除本句辅助译文。");
        });
    }

    private async void StartAuxiliaryBatch(object sender, RoutedEventArgs e)
    {
        if (!CanStartAuxiliary()) return;
        IReadOnlyList<DialogueLine> rows;
        switch (AuxBatchScopePicker.SelectedIndex)
        {
            case 0:
                rows = _auxProject!.Originals.Where(_auxCheckedLines.Contains).ToArray();
                break;
            case 1:
                rows = StoryList.Items.OfType<DialogueLine>().Where(IsAuxiliaryOriginal).ToArray();
                break;
            case 2:
                rows = _auxProject!.Originals;
                break;
            default:
                return;
        }
        var policy = AuxBatchPolicyPicker.SelectedIndex == 1 ? BatchTranslationPolicy.OverwriteExisting : BatchTranslationPolicy.SkipExisting;
        await RunAuxiliaryBatchAsync(rows, policy);
    }

    private async void RetryAuxiliaryBatch(object sender, RoutedEventArgs e)
    {
        if (!CanStartAuxiliary()) return;
        var failures = _auxFailedLines;
        var policy = AuxBatchPolicyPicker.SelectedIndex == 1 ? BatchTranslationPolicy.OverwriteExisting : BatchTranslationPolicy.SkipExisting;
        await RunAuxiliaryBatchAsync(failures.Select(f => f.Line).ToArray(), policy, failures);
    }

    private Task RunAuxiliaryBatchAsync(IReadOnlyList<DialogueLine> rows, BatchTranslationPolicy policy,
        IReadOnlyList<FailedTranslation>? failures = null)
    {
        if (rows.Count == 0) return Task.CompletedTask;
        return RunAuxiliaryOperationAsync(true, async operation =>
        {
            var current = operation.Project.Store.Load();
            if (current.Diagnostics.Count > 0)
                throw new InvalidDataException($"辅助译文有 {current.Diagnostics.Count:N0} 条损坏记录，请先核对后再批量翻译。");
            foreach (var line in rows)
            {
                operation.Cancellation.Token.ThrowIfCancellationRequested();
                if (current.TryGet(line, operation.Language, out var entry))
                {
                    if (!operation.Project.TryGet(line, operation.Language, out var previous) || previous != entry)
                        operation.Project.Update(entry);
                }
                else operation.Project.Remove(line, operation.Language);
            }
            if (failures != null)
            {
                rows = failures.Where(f => f.CanRetry(current, operation.Language, policy)).Select(f => f.Line).ToArray();
                if (rows.Count == 0)
                {
                    operation.NoRetryNeeded = true;
                    return "原文或译文已有变化，或已跳过已译项。本次未发出翻译请求。";
                }
            }
            var pending = policy == BatchTranslationPolicy.OverwriteExisting ? rows :
                rows.Where(line => !current.TryGet(line, operation.Language, out _)).ToArray();
            var (settings, key, glossary) = await ReadAuxiliaryRequestSettingsAsync(
                operation.Project.Project, operation.Language, operation.Cancellation.Token).ConfigureAwait(false);
            using var translator = TextTranslationEngine.CreateTranslator(settings, key);
            glossary = await ReviewRequestAsync(operation, settings, glossary, pending).ConfigureAwait(false);
            var batch = new BatchTranslationSession(operation.Project.Originals, rows, settings, translator,
                line => operation.Project.FindText(line, operation.Language),
                (line, text) => { SaveAuxiliaryResult(operation, line, settings, text); return Task.CompletedTask; },
                glossary, policy);
            operation.Batch = batch;
            await batch.RunAsync(operation.RecordProgress, operation.Append, operation.Cancellation.Token, operation.Start).ConfigureAwait(false);
            return batch.IsCancelled ? "批量翻译已停止，已完成的译文已保存。" :
                batch.Failures.Count == 0 ? "批量翻译已完成。" : $"批量翻译已结束，首个失败原因 · {batch.Failures[0].ErrorMessage}";
        });
    }

    private void PauseAuxiliaryBatch(object sender, RoutedEventArgs e)
    {
        if (_auxOperation is not { Batch: { } batch } operation || operation.Cancellation.IsCancellationRequested) return;
        if (batch.IsPaused)
        {
            batch.Resume();
            _auxMessage = "已继续批量翻译。";
        }
        else
        {
            batch.Pause();
            _auxMessage = "已暂停启动新请求。";
        }
        RefreshAuxiliaryTranslation();
    }

    private void StopAuxiliaryBatch(object sender, RoutedEventArgs e)
    {
        CancelAuxiliaryWork();
        _auxMessage = "正在停止批量翻译…";
        RefreshAuxiliaryTranslation();
    }

    private void CancelAuxiliaryWork() => _auxOperation?.Cancellation.Cancel();

    internal async Task<(TranslationSettings Settings, string Key, IReadOnlyList<GlossaryEntry> Glossary)> ReadAuxiliaryRequestSettingsAsync(
        ProjectSession project, string language, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var settings = _translationSettingsStore.Load() with { TargetLanguage = language };
        if (settings.PresetId == "llama-server" && !string.IsNullOrWhiteSpace(settings.LocalModelId))
        {
            var localEntry = _localCatalog.FindById(settings.LocalModelId)
                ?? throw new InvalidOperationException("已选的托管本地模型不在列表中，请前往「设置 → 翻译设置」重新选择或导入模型。");
            if (!_localCatalog.IsDownloaded(localEntry))
                throw new InvalidOperationException($"本地离线模型「{localEntry.DisplayName}」尚未下载或文件缺失，请在「翻译设置」重新下载或导入。");
            var serverStatus = await _localLlamaManager.StartAsync(_localCatalog, localEntry, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(serverStatus.BaseUrl))
                throw new InvalidOperationException("本地翻译引擎未提供可用端点，请在「设置 → 翻译设置」检查引擎。");
            settings = settings with { BaseUrl = serverStatus.BaseUrl, Model = localEntry.Id };
        }
        string key = TranslationSettingsStore.GetApiKeyForEndpoint(settings, settings.BaseUrl, settings.PresetId);
        if (TextTranslationEngine.IsOpenAiCompatible(settings.PresetId))
        {
            if (string.IsNullOrWhiteSpace(settings.BaseUrl) || string.IsNullOrWhiteSpace(settings.Model))
                throw new InvalidOperationException("请先在「翻译设置」填写接口地址和模型。");
        }
        else if (settings.PresetId is "mymemory" or "libretranslate")
        {
            if (string.IsNullOrWhiteSpace(settings.BaseUrl))
                settings = settings with { BaseUrl = TextTranslationEngine.DefaultBaseUrl(settings.PresetId) };
        }
        else if (settings.PresetId is "deepl-free" or "deepl-pro")
        {
            if (string.IsNullOrWhiteSpace(settings.BaseUrl) || string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException("请先在「翻译设置」填写 DeepL 接口地址和 Auth Key。");
        }
        else if (settings.PresetId == "baidu")
        {
            if (string.IsNullOrWhiteSpace(settings.BaseUrl) || string.IsNullOrWhiteSpace(settings.AppId) || string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException("请先在「翻译设置」填写百度翻译 AppID 和密钥。");
        }
        else if (settings.PresetId == "tencent")
        {
            if (string.IsNullOrWhiteSpace(settings.BaseUrl) || string.IsNullOrWhiteSpace(settings.AppId) || string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException("请先在「翻译设置」填写腾讯翻译 SecretId 和 SecretKey。");
        }
        var glossary = TranslationSettingsStore.MergeGlossary(settings.GlobalGlossary,
            TranslationSettingsStore.LoadProjectGlossary(project));
        return (settings, key, glossary);
    }

    private static void SaveAuxiliaryResult(AuxiliaryOperation operation, DialogueLine line, TranslationSettings settings, string text) =>
        operation.Project.Update(operation.Project.Store.Save(line, operation.Language, text,
            TextTranslationEngine.DisplayModelName(settings), settings.PresetId));

    private async Task RunAuxiliaryOperationAsync(bool batch, Func<AuxiliaryOperation, Task<string>> run)
    {
        var project = _auxProject!;
        using var operation = new AuxiliaryOperation(project, _auxLanguage, batch);
        _auxOperation = operation;
        UpdateCoExtractActions();
        if (batch) _auxLastProgress = null;
        _auxMessage = batch ? "正在准备批量翻译…" : "";
        _auxUpdateTimer!.Start();
        RefreshAuxiliaryTranslation();
        string message;
        try { message = await Task.Run(() => run(operation)); }
        catch (OperationCanceledException) when (operation.Cancellation.IsCancellationRequested) { message = "辅助翻译已停止。"; }
        catch (Exception error) { message = AuxiliaryError(error); }
        finally
        {
            _auxOperation = null;
            _auxUpdateTimer.Stop();
            UpdateCoExtractActions();
        }
        if (ReferenceEquals(project, _auxProject))
        {
            _auxMessage = message;
            if (batch && operation.Language == _auxLanguage && operation.Batch != null)
            {
                _auxLastProgress = operation.Progress;
                _auxFailedLines = operation.Batch.FailedItems.Select(line =>
                {
                    project.TryGet(line, operation.Language, out var entry);
                    return new FailedTranslation(line, line.Id, AuxiliaryTranslationStore.HashOriginal(line.Original),
                        operation.Language, entry);
                }).ToArray();
            }
            else if (operation.NoRetryNeeded) _auxFailedLines = [];
            else if (operation.CompletedLine is { } translated)
            {
                _auxFailedLines = _auxFailedLines.Where(f => f.Id != translated.Id ||
                    f.Language != operation.Language).ToArray();
                if (_auxFailedLines.Count == 0) _auxLastProgress = null;
            }
        }
        RefreshAuxiliaryTranslation();
        if (_closeRequested && !_busy) _ = Dispatcher.BeginInvoke(new Action(Close));
    }

    private static string AuxiliaryError(Exception error) => error switch
    {
        CryptographicException => "无法在当前 Windows 用户下读取已保存的密钥。请在翻译设置中重新填写。",
        IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or InvalidOperationException => error.Message,
        _ => "辅助翻译未完成。请在翻译设置检查接口和模型。"
    };
}
