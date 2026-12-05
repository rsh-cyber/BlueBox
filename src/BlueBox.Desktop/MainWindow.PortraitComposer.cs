using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BlueBox.Core;
using Microsoft.Win32;
using ProjectCompositionService = BlueBox.Core.Workflows.ProjectCompositionService;

namespace BlueBox.Desktop;

public partial class MainWindow
{
    private const string PortraitFallbackHint = "当前项目暂无立绘分类，已显示全部已解码图片。";

    private sealed record PortraitSetChoice(KirikiriStandSet? Set, bool External = false)
    {
        public string DisplayName => Set == null ? "自由多层拼接" :
            External ? "外部 · " + Set.DisplayName : Set.DisplayName;
    }

    private sealed record PortraitGroupChoice(string? Id, string Name);

    private sealed record PortraitCandidate(PortraitStackLayer Input, string GroupId, string GroupName, string FileName)
    {
        public string Name => Input.Name;
        public string ImagePath => Input.ImagePath;
        public string Detail => FormattableString.Invariant($"X {Input.Left} · Y {Input.Top} · α {Input.Opacity}");

        public bool Matches(string search) => search.Length == 0 ||
            Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            GroupName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            (Input.LayerId?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
            FileName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(ImagePath).Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    private readonly ObservableCollection<PortraitStackLayer> _portraitStack = [];
    private readonly HashSet<string> _portraitPresetLayerKeys = new(StringComparer.Ordinal);
    private ProjectSession? _portraitDiscoveryProject;
    private IReadOnlyList<KirikiriStandSet> _portraitSets = [];
    private IReadOnlyList<AssetRecord>? _portraitFreeLayerSource;
    private IReadOnlyList<PortraitCandidate> _portraitFreeCandidates = [];
    private KirikiriStandSet? _externalPortraitSet;
    private PortraitSetChoice? _portraitSource;
    private PortraitCandidate? _portraitHover;
    private PortraitLightboxWindow? _portraitLightbox;
    private PortraitBatchWindow? _portraitBatchWindow;
    private bool _closingAfterPortraitBatch;
    private CancellationTokenSource? _portraitDiscoveryCancel;
    private CancellationTokenSource? _portraitLoadCancel;
    private CancellationTokenSource? _portraitRenderCancel;
    private Task _portraitRender = Task.CompletedTask;
    private PortraitImageCache _portraitImages = new();
    private bool _portraitReady, _bindingPortrait, _portraitNameEdited, _portraitLegacyPreview, _portraitSourceChosen;
    private bool _portraitLayerInputValid = true;
    private string? _portraitProjectRoot, _portraitProjectId;

    private void BindPortraitWorkbench(bool refresh)
    {
        if (!_portraitReady)
        {
            _portraitReady = true;
            PortraitStackList.ItemsSource = _portraitStack;
            ResetPortraitWorkbench();
        }
        if (!string.Equals(_portraitProjectRoot, _session?.Root, StringComparison.OrdinalIgnoreCase) ||
            _portraitProjectId != _session?.Document.ProjectId)
        {
            _portraitProjectRoot = _session?.Root;
            _portraitProjectId = _session?.Document.ProjectId;
            ResetPortraitWorkbench();
        }
        if (refresh)
        {
            _portraitFreeLayerSource = null;
            if (_portraitSource?.Set == null) RefreshPortraitCandidates();
        }
        if (refresh && CurrentPage == WorkspacePage.Composition) BeginPortraitDiscovery();
        UpdatePortraitActions();
    }

    private void ResetPortraitWorkbench()
    {
        PausePortraitWorkbench();
        _portraitDiscoveryProject = null;
        _portraitSets = [];
        _portraitFreeLayerSource = null;
        _portraitFreeCandidates = [];
        _externalPortraitSet = null;
        _portraitSource = null;
        _portraitSourceChosen = false;
        _portraitImages = new();
        _bindingPortrait = true;
        try
        {
            _portraitStack.Clear();
            _portraitPresetLayerKeys.Clear();
            _portraitNameEdited = _portraitLegacyPreview = false;
            PortraitFreeSearchBox.Clear();
            PortraitFreeGroupPicker.ItemsSource = null;
            PortraitNameBox.Clear();
            PortraitSourceStatus.Text = "";
            PortraitEncodingPicker.SelectedIndex = 0;
            PortraitAutoSortBox.IsChecked = false;
        }
        finally { _bindingPortrait = false; }
        BindPortraitSources();
        BindPortraitLayerEditor();
        ComposeInfo.Text = _session == null ? "打开外部坐标表，或从资源库选择项目。" : "选择图层以预览立绘。";
    }

    private void PausePortraitWorkbench()
    {
        _portraitBatchWindow?.CancelAndClose();
        _portraitDiscoveryCancel?.Cancel();
        _portraitDiscoveryCancel = null;
        _portraitLoadCancel?.Cancel();
        _portraitLoadCancel = null;
        CancelPortraitRender();
        CancelLegacyComposePreview();
        _portraitHover = null;
        _portraitLightbox?.Close();
        ClearPortraitCanvas();
    }

    private void ResumePortraitWorkbench()
    {
        BeginPortraitDiscovery();
        _portraitLegacyPreview = false;
        RefreshPortraitCandidates();
    }

    private void BeginPortraitDiscovery()
    {
        if (_session is not { } project || ReferenceEquals(project, _portraitDiscoveryProject) ||
            _portraitDiscoveryCancel != null) return;
        var cancellation = new CancellationTokenSource();
        _portraitDiscoveryCancel = cancellation;
        _ = DiscoverPortraitSetsAsync(project, cancellation);
    }

    private async Task DiscoverPortraitSetsAsync(ProjectSession project, CancellationTokenSource cancellation)
    {
        if (_portraitSource?.Set == null) PortraitSourceStatus.Text = "正在查找项目立绘坐标表…";
        try
        {
            var sets = await Task.Run(() => KirikiriStandParser.DiscoverInProject(project, cancellation.Token), cancellation.Token);
            if (!ReferenceEquals(_portraitDiscoveryCancel, cancellation)) return;
            if (!ReferenceEquals(project, _session))
            {
                _portraitDiscoveryCancel = null;
                BeginPortraitDiscovery();
                return;
            }
            _portraitDiscoveryProject = project;
            _portraitSets = sets.OrderBy(set => set.CharacterDisplayName ?? PortraitStem(set.CharacterName), StringComparer.OrdinalIgnoreCase)
                .ThenBy(set => UsablePortraitLayerCount(set) <= 1)
                .ThenBy(set => PortraitSizeRank(set.CharacterName))
                .ThenBy(set => set.CharacterName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(set => set.TablePath, StringComparer.OrdinalIgnoreCase).ToArray();
            _portraitFreeLayerSource = null;
            var suggested = _portraitSource?.Set == null && _portraitStack.Count == 0 && !_portraitSourceChosen
                ? _portraitSets.OrderBy(set => UsablePortraitLayerCount(set) <= 1).ThenBy(set => !HasPortraitPresets(set))
                    .ThenBy(set => PortraitSizeRank(set.CharacterName)).FirstOrDefault()
                : null;
            BindPortraitSources(suggested == null ? null : new(suggested));
            if (_portraitSource?.Set == null)
            {
                PortraitSourceStatus.Text = sets.Count == 0 ? "项目未发现可匹配图像的立绘坐标表。" : $"发现 {sets.Count} 份立绘坐标表。";
                RefreshPortraitCandidates();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (IsPortraitFileError(error))
        {
            if (ReferenceEquals(_portraitDiscoveryCancel, cancellation)) PortraitSourceStatus.Text = error.Message;
        }
        finally
        {
            if (ReferenceEquals(_portraitDiscoveryCancel, cancellation)) _portraitDiscoveryCancel = null;
            cancellation.Dispose();
        }
    }

    private static bool HasPortraitPresets(KirikiriStandSet? set) =>
        set?.StandInfo is { } info && (info.Dresses.Count > 0 || info.Faces.Count > 0);

    private static int UsablePortraitLayerCount(KirikiriStandSet set) => set.Layers.Count(layer => layer.ImagePath != null);

    private static string PortraitStem(string name)
    {
        int separator = name.LastIndexOf('_');
        return separator > 0 && name[(separator + 1)..].ToLowerInvariant() is "ll" or "l" or "m" or "s" or "w"
            ? name[..separator] : name;
    }

    private static int PortraitSizeRank(string name)
    {
        int separator = name.LastIndexOf('_');
        return (separator != -1 ? name[(separator + 1)..].ToLowerInvariant() : "") switch
        {
            "s" => 3,
            "w" => 2,
            "m" => 1,
            _ => 0
        };
    }

    private void BindPortraitSources(PortraitSetChoice? requested = null, bool reload = false)
    {
        var choices = new List<PortraitSetChoice> { new(null) };
        choices.AddRange(_portraitSets.Select(set => new PortraitSetChoice(set)));
        if (_externalPortraitSet != null) choices.Add(new(_externalPortraitSet, true));
        var current = _portraitSource;
        var desired = requested ?? current;
        var selected = choices.Find(choice => SamePortraitSource(choice, desired)) ?? choices[0];
        _bindingPortrait = true;
        try
        {
            PortraitSetPicker.ItemsSource = choices;
            PortraitSetPicker.SelectedItem = selected;
        }
        finally { _bindingPortrait = false; }
        if (reload || !SamePortraitSource(selected, current))
            SetPortraitSource(selected);
        else if (!ReferenceEquals(current?.Set, selected.Set))
            SetPortraitSource(selected, preserveStack: true);
    }

    private static bool SamePortraitSource(PortraitSetChoice choice, PortraitSetChoice? other) =>
        other != null && choice.External == other.External &&
        string.Equals(choice.Set?.TablePath, other.Set?.TablePath, StringComparison.OrdinalIgnoreCase);

    private static bool IsBinaryPortraitTable(KirikiriStandSet? set) => set != null &&
        Path.GetExtension(set.TablePath).Equals(".pbd", StringComparison.OrdinalIgnoreCase);

    private void SetPortraitSource(PortraitSetChoice choice, bool preserveStack = false)
    {
        if (!SamePortraitSource(choice, _portraitSource)) _portraitBatchWindow?.CancelAndClose();
        _portraitSource = choice;
        var set = choice.Set;
        _bindingPortrait = true;
        try
        {
            if (!preserveStack)
            {
                _portraitStack.Clear();
                _portraitPresetLayerKeys.Clear();
                _portraitNameEdited = false;
            }
            PortraitFreeFilters.Visibility = set == null ? Visibility.Visible : Visibility.Collapsed;
            PortraitGroupPicker.Visibility = set == null ? Visibility.Collapsed : Visibility.Visible;
            PortraitAutoComposeButton.Visibility = set == null ? Visibility.Collapsed : Visibility.Visible;
            PortraitPresetPanel.Visibility = HasPortraitPresets(set) ? Visibility.Visible : Visibility.Collapsed;
            var groupId = preserveStack ? (PortraitGroupPicker.SelectedItem as PortraitGroupChoice)?.Id : null;
            var groups = set == null ? null :
                new[] { new PortraitGroupChoice(null, "全部图层") }
                    .Concat(set.Groups.Select(group => new PortraitGroupChoice(group.GroupId, group.Name))).ToArray();
            PortraitGroupPicker.ItemsSource = groups;
            PortraitGroupPicker.SelectedItem = groups?.FirstOrDefault(group => group.Id == groupId) ?? groups?.FirstOrDefault();
            BindPortraitPresetPicker(PortraitDressPicker, set?.StandInfo?.Dresses, preserveStack);
            BindPortraitPresetPicker(PortraitFacePicker, set?.StandInfo?.Faces, preserveStack);
            if (set != null)
            {
                string format = IsBinaryPortraitTable(set) ? "Kirikiri PBD" : EncodingLabel(set.Encoding);
                PortraitSourceStatus.Text = $"{Path.GetFileName(set.TablePath)} · {format} · {UsablePortraitLayerCount(set)} 个可用图层";
            }
            else
                PortraitSourceStatus.Text = _session == null ? "打开外部坐标表即可开始。" : "";
        }
        finally { _bindingPortrait = false; }
        RefreshPortraitCandidates();
        if (set != null && !preserveStack && HasPortraitPresets(set)) ApplyPortraitPresets(set, reset: true);
        else
        {
            BindPortraitLayerEditor();
            PortraitStackChanged();
        }
    }

    private static void BindPortraitPresetPicker(ComboBox picker, IReadOnlyList<KirikiriStandPreset>? presets, bool preserveSelection)
    {
        string? currentId = preserveSelection ? (picker.SelectedItem as KirikiriStandPreset)?.Id : null;
        picker.ItemsSource = presets;
        picker.SelectedItem = presets?.FirstOrDefault(preset => preset.Id == currentId) ?? presets?.FirstOrDefault();
    }

    private static string EncodingLabel(KirikiriStandEncoding encoding) => encoding switch
    {
        KirikiriStandEncoding.ShiftJis => "Shift-JIS",
        KirikiriStandEncoding.Utf8 => "UTF-8",
        KirikiriStandEncoding.Utf16Le => "UTF-16 LE",
        _ => "自动检测"
    };

    private async void PortraitSetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_portraitReady || _bindingPortrait || PortraitSetPicker.SelectedItem is not PortraitSetChoice choice) return;
        _portraitSourceChosen = true;
        _portraitLoadCancel?.Cancel();
        _portraitLoadCancel = null;
        SetPortraitSource(choice);
        if (SelectedPortraitEncoding() != KirikiriStandEncoding.Auto && choice.Set != null && !IsBinaryPortraitTable(choice.Set))
            await ReadPortraitTableAsync(choice.Set.TablePath, choice.External);
    }

    private void PortraitSetPickerOpened(object sender, EventArgs e)
    {
        if (_portraitReady && !_bindingPortrait) _portraitSourceChosen = true;
    }

    private void PortraitSetPickerMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) PortraitSetPickerOpened(sender, e);
    }

    private async void PortraitEncodingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_portraitReady || _bindingPortrait || _portraitSource is not { Set: { } set } choice || IsBinaryPortraitTable(set)) return;
        await ReadPortraitTableAsync(set.TablePath, choice.External);
    }

    private KirikiriStandEncoding SelectedPortraitEncoding() => PortraitEncodingPicker.SelectedIndex switch
    {
        1 => KirikiriStandEncoding.ShiftJis,
        2 => KirikiriStandEncoding.Utf8,
        3 => KirikiriStandEncoding.Utf16Le,
        _ => KirikiriStandEncoding.Auto
    };

    private async void OpenExternalPortraitTable(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dialog = new OpenFileDialog { Title = "打开立绘坐标表",
            Filter = "立绘坐标表|*.pbd;*.txt;*.json|Kirikiri PBD|*.pbd|制表符坐标表|*.txt|JSON 图层元数据|*.json" };
        if (dialog.ShowDialog(this) == true) await OpenExternalPortraitTableAsync(dialog.FileName);
    }

    internal Task OpenExternalPortraitTableAsync(string path)
    {
        if (CurrentPage != WorkspacePage.Composition) Navigate(WorkspacePage.Composition);
        _portraitSourceChosen = true;
        return ReadPortraitTableAsync(path, external: true);
    }

    private async Task ReadPortraitTableAsync(string path, bool external)
    {
        _portraitLoadCancel?.Cancel();
        var cancellation = new CancellationTokenSource();
        _portraitLoadCancel = cancellation;
        var project = external ? null : _session;
        var encoding = SelectedPortraitEncoding();
        PortraitSourceStatus.Text = "正在读取 " + Path.GetFileName(path) + "…";
        UpdatePortraitActions();
        try
        {
            var set = await Task.Run(() => KirikiriStandParser.Parse(path, encoding, project, cancellation.Token), cancellation.Token);
            if (!ReferenceEquals(_portraitLoadCancel, cancellation)) return;
            if (!set.Layers.Any(layer => layer.ImagePath != null))
                throw new InvalidDataException("坐标表已读出，但未找到匹配的图层图像。");
            if (external) _externalPortraitSet = set;
            else _portraitSets = _portraitSets.Select(known => string.Equals(known.TablePath, set.TablePath, StringComparison.OrdinalIgnoreCase) ? set : known).ToArray();
            BindPortraitSources(new(set, external), reload: true);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (IsPortraitFileError(error))
        {
            if (ReferenceEquals(_portraitLoadCancel, cancellation)) PortraitSourceStatus.Text = error.Message;
        }
        finally
        {
            if (ReferenceEquals(_portraitLoadCancel, cancellation)) _portraitLoadCancel = null;
            cancellation.Dispose();
            UpdatePortraitActions();
        }
    }

    private void PortraitGroupChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_portraitReady && !_bindingPortrait) RefreshPortraitCandidates();
    }

    private void PortraitFreeSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_portraitReady && !_bindingPortrait) RefreshPortraitCandidates();
    }

    private void RefreshPortraitCandidates()
    {
        _portraitHover = null;
        if (CurrentPage != WorkspacePage.Composition)
        {
            PortraitCandidateList.ItemsSource = null;
            UpdatePortraitActions();
            return;
        }
        string search = PortraitFreeSearchBox.Text.Trim();
        if (_portraitSource?.Set is { } set)
        {
            var group = (PortraitGroupPicker.SelectedItem as PortraitGroupChoice)?.Id;
            var parents = set.Groups.ToDictionary(entry => entry.GroupId, entry => entry.ParentGroupId, StringComparer.Ordinal);
            PortraitCandidateList.ItemsSource = set.Layers
                .Where(layer => layer.ImagePath != null && InPortraitGroup(layer.GroupId, group, parents))
                .Select(layer => new PortraitCandidate(ToPortraitStackLayer(layer), layer.GroupId,
                    layer.GroupPath ?? layer.GroupName, Path.GetFileName(layer.ImagePath!)))
                .Where(candidate => candidate.Matches(search)).ToArray();
        }
        else
        {
            BindFreePortraitGroups(FreePortraitLayers());
            if (ShowAllLayersBox.IsChecked != true && _browse is { Layers.Count: 0, AllImageLayers.Count: > 0 })
                PortraitSourceStatus.Text = PortraitFallbackHint;
            else if (PortraitSourceStatus.Text == PortraitFallbackHint)
                PortraitSourceStatus.Text = _portraitSets.Count == 0 ? "项目未发现可匹配图像的立绘坐标表。"
                    : $"发现 {_portraitSets.Count} 份立绘坐标表。";
            var group = (PortraitFreeGroupPicker.SelectedItem as PortraitGroupChoice)?.Id;
            PortraitCandidateList.ItemsSource = _portraitFreeCandidates.Where(candidate =>
                (group == null || StringComparer.OrdinalIgnoreCase.Equals(candidate.GroupId, group)) && candidate.Matches(search)).ToArray();
        }
        if (!_portraitLegacyPreview) QueuePortraitRender();
        UpdatePortraitActions();
    }

    private IReadOnlyList<AssetRecord>? FreePortraitLayers() =>
        ShowAllLayersBox.IsChecked == true || _browse?.Layers.Count == 0 ? _browse?.AllImageLayers : _browse?.Layers;

    private static bool InPortraitGroup(string immediateGroup, string? selectedGroup, IReadOnlyDictionary<string, string> parents)
    {
        if (selectedGroup == null || immediateGroup == selectedGroup) return true;
        if (selectedGroup == "0") return false;
        var group = immediateGroup;
        for (int depth = 0; depth < 64 && group != "0" && parents.TryGetValue(group, out var parent); depth++)
        {
            if (parent == selectedGroup) return true;
            group = parent;
        }
        return false;
    }

    private void BindFreePortraitGroups(IReadOnlyList<AssetRecord>? layers)
    {
        if (ReferenceEquals(_portraitFreeLayerSource, layers) && PortraitFreeGroupPicker.ItemsSource != null) return;
        _portraitFreeLayerSource = layers;
        var knownNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var set in _portraitSets)
            if (!string.IsNullOrWhiteSpace(set.CharacterDisplayName)) knownNames.TryAdd(set.CharacterName, set.CharacterDisplayName);
        _portraitFreeCandidates = layers?.Select(layer => FreePortraitCandidate(layer, knownNames)).ToArray() ?? [];
        var groups = _portraitFreeCandidates.GroupBy(candidate => candidate.GroupId, StringComparer.OrdinalIgnoreCase)
            .Select(group => new PortraitGroupChoice(group.Key, $"{group.First().GroupName} ({group.Count()})"))
            .OrderBy(group => group.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        PortraitGroupChoice[] choices = [new(null, $"全部分组 ({_portraitFreeCandidates.Count})"), .. groups];
        var selected = (PortraitFreeGroupPicker.SelectedItem as PortraitGroupChoice)?.Id;
        _bindingPortrait = true;
        try
        {
            PortraitFreeGroupPicker.ItemsSource = choices;
            PortraitFreeGroupPicker.SelectedItem = choices.FirstOrDefault(choice =>
                StringComparer.OrdinalIgnoreCase.Equals(choice.Id, selected)) ?? choices[0];
        }
        finally { _bindingPortrait = false; }
    }

    private static PortraitCandidate FreePortraitCandidate(AssetRecord layer, IReadOnlyDictionary<string, string> knownNames)
    {
        string name = Path.GetFileNameWithoutExtension(layer.Name);
        string? directory = Path.GetDirectoryName(layer.Name);
        string? folder = Path.GetFileName(directory);
        int lastUnderscore = name.LastIndexOf('_');
        int prefixLength = name.IndexOfAny(['_', '-']);
        if (lastUnderscore > 0 && lastUnderscore + 1 < name.Length && name.AsSpan(lastUnderscore + 1).IndexOfAnyExceptInRange('0', '9') < 0)
            prefixLength = lastUnderscore;
        string prefix = prefixLength > 0 ? name[..prefixLength] : "";
        string? displayName = knownNames.GetValueOrDefault(prefix) ?? folder;
        string group = prefix.Length == 0
            ? (string.IsNullOrEmpty(folder) ? layer.Category : folder)
            : (string.IsNullOrEmpty(displayName) || StringComparer.OrdinalIgnoreCase.Equals(displayName, prefix) ? prefix : $"{displayName} · {prefix}");
        string groupId = (string.IsNullOrEmpty(directory) ? layer.Category : directory) + "\0" + prefix;
        const int max = MultiLayerPortraitComposer.MaxOffset;
        var input = new PortraitStackLayer(layer.Id, name, layer.PreviewPath,
            Math.Clamp(layer.OffsetX, -max, max), Math.Clamp(layer.OffsetY, -max, max), AssetId: layer.Id);
        return new(input, groupId, group, layer.Name);
    }

    private static PortraitStackLayer ToPortraitStackLayer(KirikiriStandLayer layer) =>
        new(layer.LayerId, layer.Name, layer.ImagePath!, layer.Left, layer.Top, layer.Opacity, layer.AssetId, layer.LayerId);

    private void PortraitAutoComposeClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _portraitLoadCancel != null || _portraitSource?.Set is not { } set) return;
        _bindingPortrait = true;
        try
        {
            PortraitDressPicker.SelectedIndex = PortraitDressPicker.Items.Count > 0 ? 0 : -1;
            PortraitFacePicker.SelectedIndex = PortraitFacePicker.Items.Count > 0 ? 0 : -1;
        }
        finally { _bindingPortrait = false; }
        ApplyPortraitPresets(set, reset: true);
    }

    private void PortraitPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_portraitReady || _bindingPortrait || _busy || _portraitLoadCancel != null || _portraitSource?.Set is not { } set) return;
        ApplyPortraitPresets(set, reset: false);
    }

    private void ApplyPortraitPresets(KirikiriStandSet set, bool reset)
    {
        var chosen = reset ? KirikiriStandPresets.BuildDefaultLayers(set) : KirikiriStandPresets.BuildLayers(set,
            PortraitDressPicker.SelectedItem as KirikiriStandPreset, PortraitFacePicker.SelectedItem as KirikiriStandPreset);
        var presets = chosen.DistinctBy(layer => layer.LayerId).ToArray();
        var previous = reset ? null : _portraitStack.ToDictionary(layer => layer.Key, StringComparer.Ordinal);
        var composed = presets.Select(layer => previous?.GetValueOrDefault(layer.LayerId) ?? ToPortraitStackLayer(layer)).ToList();
        var nextKeys = presets.Select(layer => layer.LayerId).ToHashSet(StringComparer.Ordinal);
        if (!reset)
        {
            var extras = _portraitStack.Where(layer => !_portraitPresetLayerKeys.Contains(layer.Key) &&
                (layer.LayerId == null || !nextKeys.Contains(layer.LayerId))).ToArray();
            if (extras.Length > 0)
            {
                var order = KirikiriStandPresets.OrderBottomToTop(set, set.Layers).Select((layer, index) => (layer.LayerId, index))
                    .DistinctBy(item => item.LayerId)
                    .ToDictionary(item => item.LayerId, item => item.index, StringComparer.Ordinal);
                composed = composed.Concat(extras).OrderBy(layer => layer.LayerId != null && order.TryGetValue(layer.LayerId, out var index)
                    ? index : int.MaxValue).ToList();
            }
        }

        string? selection = (PortraitStackList.SelectedItem as PortraitStackLayer)?.Key;
        _bindingPortrait = true;
        try
        {
            PortraitAutoSortBox.IsChecked = false;
            _portraitStack.Clear();
            _portraitPresetLayerKeys.Clear();
            _portraitPresetLayerKeys.UnionWith(nextKeys);
            foreach (var layer in composed) _portraitStack.Add(layer);
            PortraitStackList.SelectedItem = composed.FirstOrDefault(layer => layer.Key == selection);
        }
        finally { _bindingPortrait = false; }
        BindPortraitLayerEditor();
        PortraitStackChanged();
    }

    private void PortraitCandidateSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_portraitReady) UpdatePortraitActions();
    }

    private void PortraitCandidateEntered(object sender, MouseEventArgs e)
    {
        if (_busy || sender is not ListBoxItem { Content: PortraitCandidate candidate }) return;
        _portraitLegacyPreview = false;
        _portraitHover = candidate;
        QueuePortraitRender();
    }

    private void PortraitCandidateLeft(object sender, MouseEventArgs e)
    {
        if (sender is not ListBoxItem { Content: PortraitCandidate candidate } || !ReferenceEquals(_portraitHover, candidate)) return;
        _portraitHover = null;
        QueuePortraitRender();
    }

    private void PortraitCandidateDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject origin &&
            ItemsControl.ContainerFromElement(PortraitCandidateList, origin) is ListBoxItem { Content: PortraitCandidate candidate })
            AddPortraitLayer(candidate);
    }

    private void PortraitAddClicked(object sender, RoutedEventArgs e)
    {
        if (PortraitCandidateList.SelectedItem is PortraitCandidate candidate) AddPortraitLayer(candidate);
    }

    private void AddPortraitLayer(PortraitCandidate candidate)
    {
        if (_busy || _portraitLoadCancel != null) return;
        if (_portraitSource?.Set == null) _portraitSourceChosen = true;
        var layer = candidate.Input with { Key = Guid.NewGuid().ToString("N") };
        _portraitStack.Add(layer);
        PortraitStackList.SelectedItem = layer;
        PortraitStackChanged();
    }

    private void PortraitAutoSortChanged(object sender, RoutedEventArgs e)
    {
        if (_portraitReady && !_bindingPortrait && _portraitStack.Count > 0) PortraitStackChanged();
    }

    private void PortraitMoveUp(object sender, RoutedEventArgs e) => MovePortraitLayer(-1);
    private void PortraitMoveDown(object sender, RoutedEventArgs e) => MovePortraitLayer(1);

    private void MovePortraitLayer(int direction)
    {
        int from = PortraitStackList.SelectedIndex;
        int to = from + direction;
        if (_busy || from < 0 || to < 0 || to >= _portraitStack.Count) return;
        var selected = _portraitStack[from];
        _bindingPortrait = true;
        try
        {
            PortraitAutoSortBox.IsChecked = false;
            _portraitStack.Move(from, to);
            PortraitStackList.SelectedItem = selected;
        }
        finally { _bindingPortrait = false; }
        PortraitStackChanged();
    }

    private void PortraitRemoveClicked(object sender, RoutedEventArgs e) => RemovePortraitLayer();
    private void PortraitStackKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Delete or Key.Back)) return;
        RemovePortraitLayer();
        e.Handled = true;
    }

    private void RemovePortraitLayer()
    {
        int selected = PortraitStackList.SelectedIndex;
        if (_busy || selected < 0) return;
        _portraitStack.RemoveAt(selected);
        PortraitStackList.SelectedIndex = Math.Min(selected, _portraitStack.Count - 1);
        PortraitStackChanged();
    }

    private void PortraitClearClicked(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _portraitStack.Clear();
        PortraitStackChanged();
    }

    private void PortraitStackSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_portraitReady && !_bindingPortrait) BindPortraitLayerEditor();
    }

    private void BindPortraitLayerEditor()
    {
        var selected = PortraitStackList.SelectedItem as PortraitStackLayer;
        _portraitLayerInputValid = true;
        _bindingPortrait = true;
        try
        {
            PortraitXBox.Text = selected?.Left.ToString(CultureInfo.InvariantCulture) ?? "";
            PortraitYBox.Text = selected?.Top.ToString(CultureInfo.InvariantCulture) ?? "";
            PortraitOpacityBox.Text = selected?.Opacity.ToString(CultureInfo.InvariantCulture) ?? "";
            PortraitOpacitySlider.Value = selected?.Opacity ?? byte.MaxValue;
        }
        finally { _bindingPortrait = false; }
        UpdatePortraitActions();
    }

    private void PortraitLayerValueChanged(object sender, TextChangedEventArgs e)
    {
        if (!_portraitReady || _bindingPortrait || _busy || PortraitStackList.SelectedItem is not PortraitStackLayer layer) return;
        const int max = MultiLayerPortraitComposer.MaxOffset;
        if (!int.TryParse(PortraitXBox.Text, out var x) || x < -max || x > max ||
            !int.TryParse(PortraitYBox.Text, out var y) || y < -max || y > max ||
            !byte.TryParse(PortraitOpacityBox.Text, out var opacity))
        {
            _portraitLayerInputValid = false;
            CancelPortraitRender();
            ComposeInfo.Text = $"X 与 Y 需填写 −{max} 至 {max} 的整数，不透明度需在 0 至 255 之间。";
            UpdatePortraitActions();
            return;
        }
        bool wasInvalid = !_portraitLayerInputValid;
        _portraitLayerInputValid = true;
        if (x != layer.Left || y != layer.Top || opacity != layer.Opacity)
            ReplacePortraitLayer(layer with { Left = x, Top = y, Opacity = opacity },
                preserveOpacityText: ReferenceEquals(sender, PortraitOpacityBox));
        else if (wasInvalid) PortraitStackChanged();
    }

    private void PortraitOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_portraitReady || _bindingPortrait || _busy || PortraitStackList.SelectedItem is not PortraitStackLayer) return;
        int opacity = (int)Math.Round(e.NewValue);
        PortraitOpacityBox.Text = opacity.ToString(CultureInfo.InvariantCulture);
    }

    private void ReplacePortraitLayer(PortraitStackLayer layer, bool preserveOpacityText)
    {
        int index = PortraitStackList.SelectedIndex;
        _bindingPortrait = true;
        try
        {
            _portraitStack[index] = layer;
            PortraitStackList.SelectedIndex = index;
            if (!preserveOpacityText) PortraitOpacityBox.Text = layer.Opacity.ToString(CultureInfo.InvariantCulture);
            PortraitOpacitySlider.Value = layer.Opacity;
        }
        finally { _bindingPortrait = false; }
        PortraitStackChanged();
    }

    private void PortraitNameChanged(object sender, TextChangedEventArgs e)
    {
        if (_portraitReady && !_bindingPortrait) _portraitNameEdited = true;
    }

    private void PortraitStackChanged()
    {
        _portraitHover = null;
        _portraitLegacyPreview = false;
        UpdatePortraitName();
        QueuePortraitRender();
        UpdatePortraitActions();
    }

    private void UpdatePortraitName()
    {
        if (_portraitNameEdited) return;
        _bindingPortrait = true;
        try { PortraitNameBox.Text = SuggestedPortraitFileName(_portraitStack); }
        finally { _bindingPortrait = false; }
    }

    private string SuggestedPortraitFileName(IReadOnlyList<PortraitStackLayer> layers) => layers.Count == 0 ? "" :
        MultiLayerPortraitComposer.BuildSuggestedFileName(_portraitSource?.Set?.CharacterName ??
            Path.GetFileNameWithoutExtension(layers[0].Name), layers);

    private string PortraitProjectSaveHint()
    {
        if (_portraitSource?.External == true) return "外部坐标表可以另存 PNG。项目配方需要使用项目内的图层。";
        if (_session?.Document.Imported == true) return "此项目为只读导入。请将合成图另存到项目目录之外。";
        if (_session == null) return "打开蓝匣项目后可保存项目配方。";
        return "";
    }

    private void UpdatePortraitActions()
    {
        if (!_portraitReady) return;
        bool idle = !_busy;
        int index = PortraitStackList.SelectedIndex;
        PortraitAddButton.IsEnabled = idle && _portraitLoadCancel == null && PortraitCandidateList.SelectedItem != null;
        PortraitMoveUpButton.IsEnabled = idle && index > 0;
        PortraitMoveDownButton.IsEnabled = idle && index >= 0 && index < _portraitStack.Count - 1;
        PortraitRemoveButton.IsEnabled = PortraitLayerEditor.IsEnabled = idle && index >= 0;
        PortraitClearButton.IsEnabled = idle && _portraitStack.Count > 0;
        PortraitExportButton.IsEnabled = PortraitClearButton.IsEnabled && _portraitLoadCancel == null && _portraitLayerInputValid;
        PortraitSaveHint.Text = PortraitProjectSaveHint();
        PortraitSaveProjectButton.IsEnabled = PortraitExportButton.IsEnabled && PortraitSaveHint.Text.Length == 0;
        var set = _portraitSource?.Set;
        bool available = idle && _portraitLoadCancel == null;
        PortraitEncodingPicker.IsEnabled = idle && set != null && !IsBinaryPortraitTable(set);
        PortraitAutoComposeButton.IsEnabled = available && set != null;
        PortraitBatchButton.IsEnabled = available && (set != null || FreePortraitLayers()?.Count > 0);
        PortraitDressPicker.IsEnabled = available && PortraitDressPicker.Items.Count > 0;
        PortraitFacePicker.IsEnabled = available && PortraitFacePicker.Items.Count > 0;
        PortraitSetPicker.IsEnabled = idle;
        PortraitViewLargeButton.IsEnabled = ComposeImage.Source != null;
    }

    private void OpenPortraitBatch(object sender, RoutedEventArgs e)
    {
        if (!PortraitBatchButton.IsEnabled || CurrentPage != WorkspacePage.Composition || _closeRequested) return;
        if (_portraitBatchWindow is { } open)
        {
            open.Activate();
            return;
        }

        var project = _session;
        var source = _portraitSource;
        var stand = source?.Set;
        PortraitBatchCandidate[] candidates = [];
        if (source?.External != true)
        {
            BindFreePortraitGroups(FreePortraitLayers());
            candidates = _portraitFreeCandidates.Select(candidate =>
                new PortraitBatchCandidate(candidate.Input, candidate.GroupId, candidate.GroupName, candidate.FileName)).ToArray();
        }
        if (candidates.Length == 0 && stand != null)
            candidates = stand.Layers.Where(layer => layer.ImagePath != null).Select(layer =>
                new PortraitBatchCandidate(ToPortraitStackLayer(layer), layer.GroupId, layer.GroupPath ?? layer.GroupName,
                    Path.GetFileName(layer.ImagePath!))).ToArray();
        if (stand == null) _portraitSourceChosen = true;

        var batch = new PortraitBatchWindow(project, stand, candidates, _portraitStack.ToArray(), source?.External == true)
            { Owner = this };
        _portraitBatchWindow = batch;
        batch.Closed += (_, _) =>
        {
            if (ReferenceEquals(_portraitBatchWindow, batch)) _portraitBatchWindow = null;
        };
        batch.BatchCompleted += result =>
        {
            if (_closeRequested || !ReferenceEquals(project, _session) || CurrentPage != WorkspacePage.Composition ||
                !ReferenceEquals(stand, _portraitSource?.Set) || result.Succeeded == 0) return;
            string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(result.OutputDirectory));
            ComposeInfo.Text = $"已生成 {result.Succeeded:N0} 张批量立绘 · {folderName}";
            StatusText.Text = "批量立绘保存于 " + result.OutputDirectory;
        };
        batch.Show();
    }

    private bool WaitForPortraitBatchOnClose()
    {
        if (_portraitBatchWindow is not { } batch) return false;
        var closed = batch.CancelAndCloseAsync();
        if (closed.IsCompletedSuccessfully) return false;
        if (!_closingAfterPortraitBatch)
        {
            _closingAfterPortraitBatch = true;
            _ = CloseAfterPortraitBatchAsync(closed);
        }
        return true;
    }

    private async Task CloseAfterPortraitBatchAsync(Task closed)
    {
        try { await closed; }
        catch (Exception error) { Trace.TraceError("等待批量立绘窗口关闭失败。{0}", error); }
        finally
        {
            await Dispatcher.Yield(DispatcherPriority.Normal);
            _closingAfterPortraitBatch = false;
            Close();
        }
    }

    private void CancelPortraitRender()
    {
        _portraitRenderCancel?.Cancel();
        _portraitRenderCancel = null;
    }

    private void ClearPortraitCanvas()
    {
        ComposeImage.Source = null;
        PortraitCanvasMeta.Text = PortraitHoverHint.Text = "";
        PortraitViewLargeButton.IsEnabled = false;
    }

    private void ShowLegacyPortrait()
    {
        CancelLegacyComposePreview();
        _portraitLegacyPreview = true;
        _portraitHover = null;
        CancelPortraitRender();
        ClearPortraitCanvas();
    }

    private void QueuePortraitRender()
    {
        CancelPortraitRender();
        if (CurrentPage != WorkspacePage.Composition || _portraitLegacyPreview || _busy || !_portraitLayerInputValid) return;
        CancelLegacyComposePreview();
        var layers = _portraitStack.ToArray();
        var hovered = _portraitHover;
        if (layers.Length == 0 && hovered == null)
        {
            ClearPortraitCanvas();
            ComposeInfo.Text = "选择图层以预览立绘。";
            return;
        }
        var cancellation = new CancellationTokenSource();
        _portraitRenderCancel = cancellation;
        _portraitRender = RenderPortraitAsync(_portraitRender, layers, hovered,
            PortraitAutoSortBox.IsChecked == true, _portraitImages, cancellation);
    }

    private async Task RenderPortraitAsync(Task previous, PortraitStackLayer[] layers, PortraitCandidate? hovered,
        bool sort, PortraitImageCache cache, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            await previous;
            await Task.Delay(hovered == null ? 18 : 45, token);
            var frame = await ProjectComposition.RunOnStaAsync(ct =>
            {
                var ordered = OrderPortraitLayers(layers, sort, cache, ct);
                IReadOnlyList<PortraitStackLayer> display = hovered == null ? ordered : OrderPortraitLayers(
                    [.. layers, hovered.Input], sort, cache, ct);
                var bitmap = ImageTools.CompositeMultiLayer(display.Select(layer =>
                    (cache.Get(layer.ImagePath, ct), layer.Left, layer.Top, layer.Opacity)).ToArray(), ct);
                return (ordered, display.Count, bitmap);
            }, token);
            if (!ReferenceEquals(_portraitRenderCancel, cancellation)) return;
            if (sort && hovered == null) ApplyPortraitOrder(frame.ordered);
            ComposeImage.Source = frame.bitmap;
            ComposeInfo.Text = "立绘预览";
            PortraitCanvasMeta.Text = $"{frame.bitmap.PixelWidth:N0} × {frame.bitmap.PixelHeight:N0} px · {frame.Count} 层";
            PortraitHoverHint.Text = hovered == null ? "" : "悬停预览 · " + hovered.Name;
            UpdatePortraitActions();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (IsPortraitFileError(error))
        {
            if (!ReferenceEquals(_portraitRenderCancel, cancellation)) return;
            ClearPortraitCanvas();
            ComposeInfo.Text = error.Message;
        }
        finally
        {
            if (ReferenceEquals(_portraitRenderCancel, cancellation)) _portraitRenderCancel = null;
            cancellation.Dispose();
        }
    }

    private void ApplyPortraitOrder(IReadOnlyList<PortraitStackLayer> layers)
    {
        if (_portraitStack.SequenceEqual(layers)) return;
        var selected = PortraitStackList.SelectedItem;
        _bindingPortrait = true;
        try
        {
            _portraitStack.Clear();
            foreach (var layer in layers) _portraitStack.Add(layer);
            PortraitStackList.SelectedItem = selected;
        }
        finally { _bindingPortrait = false; }
        UpdatePortraitName();
    }

    private static IReadOnlyList<PortraitStackLayer> OrderPortraitLayers(IReadOnlyList<PortraitStackLayer> layers,
        bool sort, PortraitImageCache cache, CancellationToken token) => sort
        ? MultiLayerPortraitComposer.AutoSortLayers(layers, layer => ImageTools.ComputeOpaqueWeight(cache.Get(layer.ImagePath, token), token))
        : layers;

    private static bool IsPortraitFileError(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidDataException or FormatException or ArgumentException or NotSupportedException or InvalidOperationException;

    private sealed class PortraitImageCache
    {
        private const long MaxPixels = 12_000_000;
        private readonly Dictionary<string, (DateTime Modified, long Length, BitmapSource Image)> _images = new(StringComparer.OrdinalIgnoreCase);
        private long _pixelCount;

        internal BitmapSource Get(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            CheckPortraitDiskPath(file);
            if (_images.TryGetValue(path, out var cached))
            {
                if (file.LastWriteTimeUtc == cached.Modified && file.Length == cached.Length) return cached.Image;
                _images.Remove(path);
                _pixelCount -= (long)cached.Image.PixelWidth * cached.Image.PixelHeight;
            }
            var layer = ImageTools.LoadPortraitLayer(path, token);
            long pixels = (long)layer.PixelWidth * layer.PixelHeight;
            if (_pixelCount + pixels > MaxPixels || _images.Count >= 128)
            {
                _images.Clear();
                _pixelCount = 0;
            }
            if (pixels <= MaxPixels)
            {
                _images[path] = (file.LastWriteTimeUtc, file.Length, layer);
                _pixelCount += pixels;
            }
            return layer;
        }
    }

    private static void CheckPortraitDiskPath(FileInfo file)
    {
        if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("请选择普通文件。立绘输入和输出不能经过符号链接。");
        for (var folder = file.Directory; folder != null; folder = folder.Parent)
            if (folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("立绘文件路径不能经过目录链接。");
    }

    private async void PortraitSaveClicked(object sender, RoutedEventArgs e)
    {
        try { await SavePortraitStackAsync(); }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsPortraitFileError(error)) { ComposeInfo.Text = error.Message; }
    }

    internal async Task<CompositionOutput> SavePortraitStackAsync()
    {
        if (_busy || _session is not { } project || !_portraitLayerInputValid || _portraitStack.Count == 0 || PortraitProjectSaveHint().Length != 0)
            throw new InvalidOperationException("保存配方需要可写的蓝匣项目和项目内图层。");
        var layers = _portraitStack.ToArray();
        bool sort = PortraitAutoSortBox.IsChecked == true;
        string? character = _portraitSource?.Set?.CharacterName;
        string name = _portraitNameEdited ? PortraitNameBox.Text.Trim() : "";
        if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        var cache = _portraitImages;
        Busy(true);
        using var cancellation = new CancellationTokenSource();
        _taskCancellation = cancellation;
        var token = cancellation.Token;
        try
        {
            CancelPortraitRender();
            await _portraitRender;
            await Task.WhenAll(_filterTask, _audioTask);
            token.ThrowIfCancellationRequested();
            var output = await ProjectComposition.RunOnStaAsync(ct =>
            {
                var ordered = OrderPortraitLayers(layers, sort, cache, ct);
                string recipeName = name.Length == 0 ? Path.GetFileNameWithoutExtension(MultiLayerPortraitComposer.BuildSuggestedFileName(
                    character ?? layers[0].Name, ordered)) : name;
                var recipe = ProjectCompositionService.CreateMultiRecipe(project, ordered, recipeName);
                return ProjectComposition.Save(project, recipe, ct);
            }, token);
            await RefreshCompositionProjectAsync(project, token);
            if (_session?.Document.ProjectId == project.Document.ProjectId)
                ComposeInfo.Text = "已保存多层配方与合成立绘。";
            return output;
        }
        finally
        {
            _taskCancellation = null;
            Busy(false);
            if (sort) QueuePortraitRender();
        }
    }

    private async void PortraitExportClicked(object sender, RoutedEventArgs e)
    {
        if (_busy || _portraitStack.Count == 0) return;
        var dialog = new SaveFileDialog { Title = "另存合成立绘", Filter = "PNG 图像|*.png", DefaultExt = ".png",
            AddExtension = true, FileName = PortraitDialogName() };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            await ExportPortraitStackAsync(dialog.FileName);
            ComposeInfo.Text = "已另存 PNG · " + Path.GetFileName(dialog.FileName);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (IsPortraitFileError(error)) { ComposeInfo.Text = error.Message; }
    }

    internal async Task ExportPortraitStackAsync(string destination)
    {
        if (_busy || !_portraitLayerInputValid || _portraitStack.Count == 0) throw new InvalidOperationException("请添加要导出的图层并确认图层坐标。");
        var validate = CapturePortraitExportValidation();
        validate(destination);
        var layers = _portraitStack.ToArray();
        bool sort = PortraitAutoSortBox.IsChecked == true;
        var cache = _portraitImages;
        Busy(true);
        using var cancellation = new CancellationTokenSource();
        _taskCancellation = cancellation;
        try
        {
            CancelPortraitRender();
            await _portraitRender;
            await ProjectComposition.RunOnStaAsync(ct =>
            {
                var png = ProjectComposition.RenderMulti(OrderPortraitLayers(layers, sort, cache, ct), ct);
                ct.ThrowIfCancellationRequested();
                validate(destination);
                ImageTools.ReplacePng(destination, png);
                return true;
            }, cancellation.Token);
        }
        finally
        {
            _taskCancellation = null;
            Busy(false);
            if (sort) QueuePortraitRender();
        }
    }

    private string PortraitDialogName()
    {
        string name = PortraitNameBox.Text.Trim();
        if (_portraitStack.Count == 0 && CompositionResults.SelectedItem is CompositionOutput output)
            name = Path.GetFileName(output.Path);
        if (name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        name = SafeFiles.Slug(name.Length > 0 ? name : "合成立绘");
        return MultiLayerPortraitComposer.BuildSuggestedFileName(name, []);
    }

    private Action<string> CapturePortraitExportValidation()
    {
        string? importedRoot = _session?.Document.Imported == true ? _session.Root : null;
        string? sourceRoot = _session?.Document.SourceRoot;
        var inputs = _portraitStack.Select(layer => layer.ImagePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_session != null)
            foreach (var asset in _session.Assets)
            {
                inputs.Add(asset.RawPath);
                inputs.Add(asset.PreviewPath);
            }
        if (_portraitSource?.Set is { } set)
        {
            inputs.Add(set.TablePath);
            foreach (var layer in set.Layers)
                if (layer.ImagePath is { } path) inputs.Add(path);
        }
        if (_portraitLegacyPreview)
        {
            foreach (var item in new[] { BaseLayerBox.SelectedItem, OverlayLayerBox.SelectedItem }.OfType<AssetRecord>())
                inputs.Add(item.PreviewPath);
            if (CompositionResults.SelectedItem is CompositionOutput output) inputs.Add(output.Path);
        }
        return destination =>
        {
            var target = new FileInfo(destination);
            if (!target.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase) || target.Directory == null)
                throw new IOException("请选择以 .png 结尾的普通文件。");
            _ = SafeFiles.Child(target.Directory.FullName, target.Name);
            if (inputs.Contains(target.FullName) ||
                (importedRoot != null && SafeFiles.Within(target.FullName, importedRoot)) ||
                (!string.IsNullOrEmpty(sourceRoot) && SafeFiles.Within(target.FullName, sourceRoot)))
                throw new IOException("请选择项目或原素材之外的位置另存 PNG。");
            if (!target.Directory.Exists) throw new IOException("另存目录不存在。");
            CheckPortraitDiskPath(target);
        };
    }

    private void OpenPortraitLightboxFromImage(object sender, MouseButtonEventArgs e) => OpenPortraitLightbox(sender, e);
    private void OpenPortraitLightbox(object sender, RoutedEventArgs e)
    {
        if (ComposeImage.Source is not BitmapSource image) return;
        _portraitLightbox?.Close();
        var window = new PortraitLightboxWindow(image, PortraitDialogName(), CapturePortraitExportValidation()) { Owner = this };
        _portraitLightbox = window;
        window.Closed += (_, _) => { if (ReferenceEquals(_portraitLightbox, window)) _portraitLightbox = null; };
        window.Show();
    }
}
