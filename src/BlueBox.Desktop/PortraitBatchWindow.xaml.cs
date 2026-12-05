using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BlueBox.Core;
using Microsoft.Win32;

namespace BlueBox.Desktop;

internal sealed record PortraitBatchCandidate(PortraitStackLayer Layer, string GroupId, string GroupName, string FileName)
{
    public string Name => Layer.Name;
    public string ImagePath => Layer.ImagePath;
    public string Coordinates => $"X {Layer.Left:+0;-0;0}   Y {Layer.Top:+0;-0;0}";
}

public partial class PortraitBatchWindow : Window
{
    private readonly ProjectSession? _project;
    private readonly KirikiriStandSet? _stand;
    private readonly string _name;
    private readonly IReadOnlyList<PortraitStackLayer> _fixedLayers;
    private readonly List<PortraitBatchCandidate> _freeCandidates;
    private readonly ObservableCollection<SlotChoice> _slots = [];
    private readonly PresetChoice[] _dresses;
    private readonly PresetChoice[] _faces;
    private readonly GroupChoice[] _groups;
    private BatchPortraitPlan? _plan;
    private int _nextSlot;
    private bool _ready;
    private bool _updatingChecks;
    private bool _updatingSort;
    private TabItem? _activeMode;
    private readonly Dictionary<TabItem, bool> _autoSort = [];

    internal PortraitBatchWindow(ProjectSession? project, KirikiriStandSet? stand,
        IReadOnlyList<PortraitBatchCandidate> freeCandidates, IReadOnlyList<PortraitStackLayer> fixedLayers, bool externalSource = false)
    {
        _project = project;
        _stand = stand;
        _name = stand?.CharacterName ?? project?.Document.Title ?? "立绘";
        _fixedLayers = fixedLayers.ToArray();
        _freeCandidates = freeCandidates.ToList();
        _dresses = CreatePresetChoices(stand?.StandInfo?.Dresses);
        _faces = CreatePresetChoices(stand?.StandInfo?.Faces);
        _groups = stand?.Layers.Where(layer => !string.IsNullOrEmpty(layer.ImagePath) && layer.Opacity > 0)
            .GroupBy(layer => layer.GroupId, StringComparer.Ordinal)
            .Select(group => new GroupChoice(group.Key, group.First().GroupPath ?? group.First().GroupName,
                group.Select(layer => new GroupLayerChoice(layer, UpdateGroupChoices)).ToArray())).ToArray() ?? [];

        InitializeComponent();
        BatchDressList.ItemsSource = _dresses;
        BatchFaceList.ItemsSource = _faces;
        BatchGroupList.ItemsSource = _groups;
        BatchGroupList.SelectedIndex = _groups.Length > 0 ? 0 : -1;
        BatchSlotList.ItemsSource = _slots;
        AddSlot();
        FillFreeGroups();

        BatchFixedLayersBox.Visibility = _fixedLayers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BatchPresetTab.Visibility = _dresses.Length + _faces.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        BatchGroupTab.Visibility = _stand != null ? Visibility.Visible : Visibility.Collapsed;
        BatchModePicker.SelectedItem = BatchPresetTab.Visibility == Visibility.Visible
            ? BatchPresetTab : _stand != null ? BatchGroupTab : BatchFreeTab;
        if (!externalSource && project is { Document.Imported: false })
        {
            string safeName = Path.GetFileNameWithoutExtension(MultiLayerPortraitComposer.BuildSuggestedFileName(_name, []));
            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            BatchOutputPathBox.Text = SafeFiles.Child(project.Root, Path.Combine("合成立绘", $"批量_{safeName}_{timestamp}"));
        }

        _ready = true;
        ShowGroupSelection();
        ShowSlotSelection();
        ShowFreeCandidates();
        UpdateOutputPathPrompt();
        ApplyMode();
    }

    private PresetChoice[] CreatePresetChoices(IReadOnlyList<KirikiriStandPreset>? presets) =>
        presets?.Select((preset, index) => new PresetChoice(preset, index == 0, RebuildPlan)).ToArray() ?? [];

    private void ChangeMode(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && ReferenceEquals(e.OriginalSource, BatchModePicker)) ApplyMode();
    }

    private void ApplyMode()
    {
        _activeMode = (TabItem)BatchModePicker.SelectedItem;
        _updatingSort = true;
        BatchAutoSortBox.IsChecked = _autoSort.GetValueOrDefault(_activeMode, _activeMode == BatchFreeTab);
        _updatingSort = false;
        RebuildPlan();
    }

    private void ChangeSort(object sender, RoutedEventArgs e)
    {
        if (!_ready || _updatingSort || _activeMode == null || _closeRequested) return;
        _autoSort[_activeMode] = BatchAutoSortBox.IsChecked == true;
        QueuePreview();
    }

    private void ChangeFixedLayers(object sender, RoutedEventArgs e) => RebuildPlan();

    private void SelectAllDresses(object sender, RoutedEventArgs e) => SetChoices(_dresses, true);
    private void ClearDresses(object sender, RoutedEventArgs e) => SetChoices(_dresses, false);
    private void SelectAllFaces(object sender, RoutedEventArgs e) => SetChoices(_faces, true);
    private void ClearFaces(object sender, RoutedEventArgs e) => SetChoices(_faces, false);
    private void SelectAllGroupLayers(object sender, RoutedEventArgs e) => SetGroupChoices(true);
    private void ClearGroupLayers(object sender, RoutedEventArgs e) => SetGroupChoices(false);

    private void SetGroupChoices(bool selected)
    {
        if (BatchGroupList.SelectedItem is GroupChoice group) SetChoices(group.Layers, selected);
    }

    private void SetChoices(IEnumerable<CheckableChoice> choices, bool selected)
    {
        _updatingChecks = true;
        try
        {
            foreach (var choice in choices) choice.Selected = selected;
        }
        finally { _updatingChecks = false; }
        UpdateGroupChoices();
    }

    private void UpdateGroupChoices()
    {
        if (!_ready || _updatingChecks) return;
        (BatchGroupList.SelectedItem as GroupChoice)?.RefreshSummary();
        RebuildPlan();
    }

    private void SelectGroup(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) ShowGroupSelection();
    }

    private void ShowGroupSelection()
    {
        var group = BatchGroupList.SelectedItem as GroupChoice;
        _updatingChecks = true;
        BatchGroupAllowNoneBox.IsChecked = group?.AllowNone == true;
        _updatingChecks = false;
        BatchGroupAllowNoneBox.IsEnabled = BatchGroupSelectAllButton.IsEnabled = BatchGroupClearButton.IsEnabled = group != null;
        ShowGroupLayers();
    }

    private void ChangeGroupAllowNone(object sender, RoutedEventArgs e)
    {
        if (!_ready || _updatingChecks || BatchGroupList.SelectedItem is not GroupChoice group) return;
        group.AllowNone = BatchGroupAllowNoneBox.IsChecked == true;
        UpdateGroupChoices();
    }

    private void FilterGroupLayers(object sender, TextChangedEventArgs e)
    {
        if (_ready) ShowGroupLayers();
    }

    private void ShowGroupLayers()
    {
        var group = BatchGroupList.SelectedItem as GroupChoice;
        string query = BatchGroupSearchBox.Text.Trim();
        BatchGroupLayerList.ItemsSource = group?.Layers.Where(choice =>
            Matches(query, choice.Name, choice.Layer.LayerId, choice.FileName)).ToArray();
    }

    private void FillFreeGroups(string? selectId = null)
    {
        var choices = _freeCandidates.GroupBy(candidate => candidate.GroupId, StringComparer.OrdinalIgnoreCase)
            .Select(group => new CandidateGroup(group.Key, $"{group.First().GroupName} ({group.Count()})"))
            .OrderBy(group => group.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        CandidateGroup[] groups = [new(null, "全部分组"), .. choices];
        BatchFreeGroupPicker.ItemsSource = groups;
        BatchFreeGroupPicker.SelectedItem = choices.FirstOrDefault(group => group.Id == selectId) ?? groups[0];
    }

    private void FilterFreeCandidates(object sender, RoutedEventArgs e)
    {
        if (_ready) ShowFreeCandidates();
    }

    private void ShowFreeCandidates()
    {
        var group = BatchFreeGroupPicker.SelectedItem as CandidateGroup;
        string query = BatchFreeSearchBox.Text.Trim();
        BatchFreeCandidateList.ItemsSource = _freeCandidates.Where(candidate =>
            (group?.Id == null || candidate.GroupId.Equals(group.Id, StringComparison.OrdinalIgnoreCase)) &&
            Matches(query, candidate.Name, candidate.GroupName, candidate.FileName)).ToArray();
        UpdateSlotControls();
    }

    private static bool Matches(string query, params string[] fields) =>
        query.Length == 0 || fields.Any(field => field.Contains(query, StringComparison.OrdinalIgnoreCase));

    private void PickFiles(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择批量拼接图层",
            Filter = "图像|*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.gif;*.tif;*.tiff;*.ico",
            Multiselect = true
        };
        if (dialog.ShowDialog(this) != true) return;

        const string addedGroup = "batch:local-files";
        var knownPaths = _freeCandidates.Select(candidate => candidate.ImagePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string file in dialog.FileNames)
        {
            try
            {
                var input = new FileInfo(file);
                if (!input.Exists || input.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("请选择存在的普通图像文件。");
                for (var parent = input.Directory; parent != null; parent = parent.Parent)
                    if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new IOException("请选择普通目录中的图像文件。");
                if (knownPaths.Add(input.FullName))
                    _freeCandidates.Add(new(new(input.FullName, input.Name, input.FullName, 0, 0),
                        addedGroup, "手动选择的图片", input.Name));
            }
            catch (Exception error) when (CanReport(error)) { SetStatus(error.Message); }
        }
        BatchFreeSearchBox.Clear();
        FillFreeGroups(addedGroup);
    }

    private void NewSlot(object sender, RoutedEventArgs e)
    {
        AddSlot();
        RebuildPlan();
    }

    private void AddSlot()
    {
        var slot = new SlotChoice($"槽位 {++_nextSlot}");
        _slots.Add(slot);
        BatchSlotList.SelectedItem = slot;
    }

    private void DeleteSlot(object sender, RoutedEventArgs e)
    {
        int index = BatchSlotList.SelectedIndex;
        if (index < 0) return;
        _slots.RemoveAt(index);
        BatchSlotList.SelectedIndex = Math.Min(index, _slots.Count - 1);
        RebuildPlan();
    }

    private void SelectSlot(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) ShowSlotSelection();
    }

    private void ShowSlotSelection()
    {
        var slot = BatchSlotList.SelectedItem as SlotChoice;
        BatchSlotItemsList.ItemsSource = slot?.Items;
        _updatingChecks = true;
        BatchSlotAllowNoneBox.IsChecked = slot?.AllowNone == true;
        _updatingChecks = false;
        UpdateSlotControls();
    }

    private void ChangeSlotAllowNone(object sender, RoutedEventArgs e)
    {
        if (!_ready || _updatingChecks || BatchSlotList.SelectedItem is not SlotChoice slot) return;
        slot.AllowNone = BatchSlotAllowNoneBox.IsChecked == true;
        UpdateSlot(slot);
    }

    private void ChangeFreeSelection(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) UpdateSlotControls();
    }

    private void AddToSlot(object sender, RoutedEventArgs e)
    {
        if (BatchSlotList.SelectedItem is not SlotChoice slot) return;
        foreach (var candidate in BatchFreeCandidateList.SelectedItems.OfType<PortraitBatchCandidate>())
            if (!slot.Items.Contains(candidate)) slot.Items.Add(candidate);
        UpdateSlot(slot);
    }

    private void RemoveFromSlot(object sender, RoutedEventArgs e)
    {
        if (BatchSlotList.SelectedItem is not SlotChoice slot) return;
        foreach (var candidate in BatchSlotItemsList.SelectedItems.OfType<PortraitBatchCandidate>().ToArray())
            slot.Items.Remove(candidate);
        UpdateSlot(slot);
    }

    private void ClearSlot(object sender, RoutedEventArgs e)
    {
        if (BatchSlotList.SelectedItem is not SlotChoice slot) return;
        slot.Items.Clear();
        UpdateSlot(slot);
    }

    private void UpdateSlot(SlotChoice slot)
    {
        slot.RefreshSummary();
        UpdateSlotControls();
        RebuildPlan();
    }

    private void UpdateSlotControls()
    {
        bool slotSelected = BatchSlotList.SelectedItem != null;
        BatchDeleteSlotButton.IsEnabled = BatchSlotAllowNoneBox.IsEnabled = slotSelected;
        BatchFreeAddButton.IsEnabled = slotSelected && BatchFreeCandidateList.SelectedItems.Count > 0;
        BatchRemoveItemsButton.IsEnabled = slotSelected && BatchSlotItemsList.SelectedItems.Count > 0;
        BatchClearSlotButton.IsEnabled = slotSelected && BatchSlotItemsList.Items.Count > 0;
    }

    private void RebuildPlan()
    {
        if (!_ready || _updatingChecks || _closeRequested) return;
        _plan = null;
        try
        {
            var (slots, factors) = SelectedSlots();
            if (slots.Count > 0)
                _plan = BatchPortraitComposer.PlanJobs(_name, slots, BatchFixedLayersBox.IsChecked == true ? _fixedLayers : null);
            ShowCombinationCount(factors);
            QueuePreview();
        }
        catch (Exception error) when (CanReport(error))
        {
            ShowCombinationCount([]);
            QueuePreview();
            BatchPreviewMeta.Text = error.Message;
        }
        UpdateRunControls();
    }

    private (IReadOnlyList<BatchPortraitSlot> Slots, IReadOnlyList<int> Factors) SelectedSlots()
    {
        if (_activeMode == BatchPresetTab && _stand != null)
        {
            var dresses = _dresses.Where(choice => choice.Selected).Select(choice => choice.Preset).ToArray();
            var faces = _faces.Where(choice => choice.Selected).Select(choice => choice.Preset).ToArray();
            if (dresses.Length + faces.Length == 0) return ([], []);
            return (BatchPortraitComposer.BuildPresetSlots(_stand, dresses, faces),
                new[] { dresses.Length, faces.Length }.Where(count => count > 0).ToArray());
        }

        if (_activeMode == BatchGroupTab && _stand != null)
        {
            var groups = _groups.Select(group => new BatchPortraitGroupSelection(group.Id,
                    group.Layers.Where(choice => choice.Selected).Select(choice => choice.Layer).ToArray(), group.AllowNone))
                .Where(group => group.Layers.Count > 0 || group.AllowNone).ToArray();
            return (BatchPortraitComposer.BuildGroupSlots(_stand, groups),
                groups.Select(group => group.Layers.Count + (group.AllowNone ? 1 : 0)).ToArray());
        }

        var slots = _slots.Select(slot => new BatchPortraitSlot(slot.Name,
            slot.Items.Select(candidate => new BatchPortraitOption(candidate.Name, [candidate.Layer])).ToArray(),
            slot.AllowNone)).ToArray();
        return (BatchPortraitComposer.BuildFreeSlots(slots),
            slots.Select(slot => slot.Options.Count + (slot.AllowNone ? 1 : 0)).ToArray());
    }

    private void ShowCombinationCount(IReadOnlyList<int> factors)
    {
        int jobs = _plan?.Jobs.Count ?? 0;
        long total = _plan?.TotalCombinations ?? 0;
        bool limited = _plan?.ExceedsLimit == true;
        long combinations = factors.Count == 0 ? 0 : 1;
        foreach (int factor in factors)
            combinations = factor > 0 && combinations > long.MaxValue / factor
                ? long.MaxValue : combinations * factor;
        string product = factors.Count > 1 && combinations == total ? string.Join(" × ", factors) + " = " : "";
        BatchCountText.Text = limited
            ? $"预计组合：{product}{total}，超过 {_plan!.MaxCombinations} 张的安全上限。"
            : jobs == 0 ? "预计生成：0 张 PNG，请选择可组合的图层。"
            : combinations > jobs ? $"预计生成：{jobs} 张 PNG（已排除空组合）"
            : $"预计生成：{product}{jobs} 张 PNG";
        BatchCountText.Foreground = limited || jobs == 0 ? Brushes.Firebrick : Foreground;
    }

    private abstract class ChoiceSummary : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void Notify(string property) => PropertyChanged?.Invoke(this, new(property));
    }

    private abstract class CheckableChoice(bool selected, Action onChange) : ChoiceSummary
    {
        private bool _selected = selected;

        public bool Selected
        {
            get => _selected;
            set
            {
                if (_selected == value) return;
                _selected = value;
                Notify(nameof(Selected));
                onChange();
            }
        }
    }

    private sealed class PresetChoice(KirikiriStandPreset preset, bool selected, Action onChange)
        : CheckableChoice(selected, onChange)
    {
        public KirikiriStandPreset Preset { get; } = preset;
        public string Label => Preset.Label;
    }

    private sealed class GroupLayerChoice(KirikiriStandLayer layer, Action onChange) : CheckableChoice(false, onChange)
    {
        public KirikiriStandLayer Layer { get; } = layer;
        public string Name => Layer.Name;
        public string ImagePath => Layer.ImagePath!;
        public string FileName => Path.GetFileName(ImagePath);
        public string Coordinates => $"X {Layer.Left:+0;-0;0}   Y {Layer.Top:+0;-0;0}";
    }

    private sealed class GroupChoice(string id, string name, GroupLayerChoice[] layers) : ChoiceSummary
    {
        public string Id { get; } = id;
        public GroupLayerChoice[] Layers { get; } = layers;
        public bool AllowNone { get; set; }
        public string Summary => $"{name} ({Layers.Count(choice => choice.Selected)}/{Layers.Length})" + (AllowNone ? " + 无" : "");
        public void RefreshSummary() => Notify(nameof(Summary));
    }

    private sealed class SlotChoice(string name) : ChoiceSummary
    {
        public string Name { get; } = name;
        public ObservableCollection<PortraitBatchCandidate> Items { get; } = [];
        public bool AllowNone { get; set; }
        public string Summary => $"{Name} ({Items.Count})" + (AllowNone ? " + 无" : "");
        public void RefreshSummary() => Notify(nameof(Summary));
    }

    private sealed record CandidateGroup(string? Id, string Name);
}
