using System.Collections.ObjectModel;
using System.Globalization;

namespace BlueBox.Core;

public sealed record BatchPortraitOption(string Label, IReadOnlyList<PortraitStackLayer> Layers, string? NameToken = null);

public sealed record BatchPortraitSlot(string Name, IReadOnlyList<BatchPortraitOption> Options, bool AllowNone = false);

public sealed record BatchPortraitJob(int Index, string FileName, IReadOnlyList<PortraitStackLayer> Layers);

public sealed record BatchPortraitPlan(long TotalCombinations, IReadOnlyList<BatchPortraitJob> Jobs, bool ExceedsLimit,
    int MaxCombinations);

public sealed record BatchPortraitResult(int Total, int Succeeded, int Skipped, int Failed, bool Cancelled,
    string OutputDirectory, IReadOnlyList<string> OutputFiles, IReadOnlyList<string> Errors);

public sealed record BatchPortraitGroupSelection(string GroupId, IReadOnlyList<KirikiriStandLayer> Layers,
    bool AllowNone = false);

public static partial class BatchPortraitComposer
{
    public const int DefaultMaxCombinations = 500;
    public const int HardMaxCombinations = 2000;

    private sealed record PresetSelection(IReadOnlyList<KirikiriStandPreset> Dresses, IReadOnlyList<KirikiriStandPreset> Faces);

    private sealed class StandSlots(BatchPortraitSlot[] slots, KirikiriStandSet set, PresetSelection? presets = null)
        : ReadOnlyCollection<BatchPortraitSlot>(slots)
    {
        public KirikiriStandSet Set { get; } = set;
        public PresetSelection? Presets { get; } = presets;
    }

    private readonly record struct LayerPlacement(string Path, int Left, int Top, int Opacity);

    private static readonly IEqualityComparer<LayerPlacement> PlacementComparer = EqualityComparer<LayerPlacement>.Create(
        (left, right) => KirikiriStandImages.PathComparer.Equals(left.Path, right.Path) && left.Left == right.Left &&
            left.Top == right.Top && left.Opacity == right.Opacity,
        placement => HashCode.Combine(KirikiriStandImages.PathComparer.GetHashCode(placement.Path),
            placement.Left, placement.Top, placement.Opacity));

    /// <summary>Returns the selected preset axes for use directly with <see cref="PlanJobs"/>.</summary>
    public static IReadOnlyList<BatchPortraitSlot> BuildPresetSlots(KirikiriStandSet set,
        IReadOnlyList<KirikiriStandPreset> dresses, IReadOnlyList<KirikiriStandPreset> faces)
    {
        if (dresses.Count == 0 && faces.Count == 0) return [];
        var selection = new PresetSelection(dresses.ToArray(), faces.ToArray());
        var available = set.Layers.Where(HasImage).ToLookup(layer => layer.LayerId, StringComparer.Ordinal);
        var slots = new List<BatchPortraitSlot>(2);
        if (selection.Dresses.Count > 0) slots.Add(BuildSlot("服装 / 姿势", selection.Dresses));
        if (selection.Faces.Count > 0) slots.Add(BuildSlot("表情预设", selection.Faces));
        return new StandSlots(slots.ToArray(), set, selection);

        BatchPortraitSlot BuildSlot(string name, IReadOnlyList<KirikiriStandPreset> presets) =>
            new(name, presets.Select(preset => new BatchPortraitOption(preset.Label,
                preset.LayerIds.SelectMany(id => available[id]).Select(ToStackLayer).ToArray(), preset.Id)).ToArray());
    }

    /// <summary>Returns the selected stand group axes for use directly with <see cref="PlanJobs"/>.</summary>
    public static IReadOnlyList<BatchPortraitSlot> BuildGroupSlots(KirikiriStandSet set,
        IReadOnlyList<BatchPortraitGroupSelection> groups)
    {
        var slots = groups.Select(group => new BatchPortraitSlot(
            set.Groups.FirstOrDefault(item => item.GroupId == group.GroupId)?.Name ??
            group.Layers.FirstOrDefault()?.GroupName ?? group.GroupId,
            group.Layers.Where(HasImage).Select(layer => new BatchPortraitOption(layer.Name, [ToStackLayer(layer)])).ToArray(),
            group.AllowNone)).ToArray();
        return new StandSlots(slots, set);
    }

    public static IReadOnlyList<BatchPortraitSlot> BuildFreeSlots(IReadOnlyList<BatchPortraitSlot> slots) => slots.ToArray();

    public static BatchPortraitPlan PlanJobs(string name, IReadOnlyList<BatchPortraitSlot> slots,
        IReadOnlyList<PortraitStackLayer>? fixedLayers = null, int maxCombinations = DefaultMaxCombinations,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        int limit = Math.Clamp(maxCombinations, 0, HardMaxCombinations);
        if (slots.Count == 0) return new(0, [], false, limit);

        fixedLayers ??= [];
        var stand = slots as StandSlots;
        long total = stand?.Presets is { } selection
            ? CountPresetJobs(stand.Set, selection, slots, fixedLayers.Count > 0, token)
            : CountJobs(slots, fixedLayers.Count > 0, token);
        if (total == 0 || total > limit) return new(total, [], total > limit, limit);

        var ranks = stand == null ? null : StandLayerRanks(stand.Set);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffixes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var jobs = new List<BatchPortraitJob>((int)total);
        var indices = new int[slots.Count];
        var options = new List<BatchPortraitOption>(slots.Count);
        do
        {
            token.ThrowIfCancellationRequested();
            options.Clear();
            for (int i = 0; i < slots.Count; i++)
                if (indices[i] < slots[i].Options.Count) options.Add(slots[i].Options[indices[i]]);

            var selectedLayers = stand?.Presets is { } presets
                ? KirikiriStandPresets.BuildLayers(stand.Set, GetPreset(presets.Dresses, indices[0]),
                    GetPreset(presets.Faces, indices[^1])).Select(ToStackLayer)
                : options.SelectMany(option => option.Layers);
            var merged = MergeLayers(selectedLayers.Concat(fixedLayers), token);
            if (merged.Count == 0) continue;

            var layers = ranks == null ? merged.ToArray() : merged.OrderBy(layer => layer.LayerId is { } id
                ? ranks.GetValueOrDefault(id, int.MaxValue) : int.MaxValue).ToArray();
            var namingParts = options.Select(option => string.IsNullOrWhiteSpace(option.NameToken) ? option.Label : option.NameToken)
                .Where(part => !string.IsNullOrWhiteSpace(part));
            string batchName = string.Join("_", namingParts.Prepend(string.IsNullOrWhiteSpace(name) ? "立绘" : name))
                .Replace('\\', '_').Replace(':', '_');
            string suggestedName = MultiLayerPortraitComposer.BuildSuggestedFileName(batchName, []);
            jobs.Add(new(jobs.Count, GetUniqueName(suggestedName, names, nextSuffixes), layers));
        }
        while (jobs.Count < total && Advance(slots, indices));

        return new(total, jobs.ToArray(), false, limit);
    }

    private static long CountJobs(IReadOnlyList<BatchPortraitSlot> slots, bool hasFixedLayers, CancellationToken token)
    {
        long filled = hasFixedLayers ? 1 : 0;
        long empty = hasFixedLayers ? 0 : 1;
        foreach (var slot in slots)
        {
            token.ThrowIfCancellationRequested();
            long choices = slot.Options.Count + (slot.AllowNone ? 1L : 0L);
            if (choices == 0) return 0;
            filled = Multiply(filled, choices);
            if (empty == 0) continue;

            long filledChoices = 0;
            foreach (var option in slot.Options)
            {
                token.ThrowIfCancellationRequested();
                if (option.Layers.Count > 0) filledChoices++;
            }

            // Track drawable and empty combinations separately so a saturated product never needs subtraction.
            long newlyFilled = Multiply(empty, filledChoices);
            filled = filled > long.MaxValue - newlyFilled ? long.MaxValue : filled + newlyFilled;
            empty = Multiply(empty, choices - filledChoices);
        }
        return filled;
    }

    private static long Multiply(long left, long right) => right != 0 && left > long.MaxValue / right
        ? long.MaxValue : left * right;

    private static long CountPresetJobs(KirikiriStandSet set, PresetSelection selection, IReadOnlyList<BatchPortraitSlot> slots,
        bool hasFixedLayers, CancellationToken token)
    {
        long total = (long)Math.Max(1, selection.Dresses.Count) * Math.Max(1, selection.Faces.Count);
        if (hasFixedLayers) return total;

        var emptyDresses = EmptyPresets(selection.Dresses, slots[0].Options, token);
        var emptyFaces = EmptyPresets(selection.Faces, slots[^1].Options, token);
        if (emptyDresses.Count == 0 || emptyFaces.Count == 0) return total;

        long resolved = total - (long)emptyDresses.Count * emptyFaces.Count;
        if (set.StandInfo is not { } info || !set.Layers.Any(HasImage) ||
            (info.FaceGroups.Count == 0 && (info.Dresses.Count > 0 || selection.Faces.Count == 0))) return resolved;

        // Only pairs without drawable preset layers need inspection for companion defaults.
        foreach (var dress in emptyDresses)
        foreach (var face in emptyFaces)
        {
            token.ThrowIfCancellationRequested();
            if (KirikiriStandPresets.BuildLayers(set, dress, face).Count > 0) resolved++;
        }
        return resolved;
    }

    private static IReadOnlyList<KirikiriStandPreset?> EmptyPresets(IReadOnlyList<KirikiriStandPreset> presets,
        IReadOnlyList<BatchPortraitOption> options, CancellationToken token)
    {
        if (presets.Count == 0) return [null];
        var empty = new List<KirikiriStandPreset?>();
        for (int i = 0; i < presets.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (options[i].Layers.Count == 0) empty.Add(presets[i]);
        }
        return empty;
    }

    private static KirikiriStandPreset? GetPreset(IReadOnlyList<KirikiriStandPreset> presets, int index) =>
        presets.Count == 0 ? null : presets[index];

    private static Dictionary<string, int> StandLayerRanks(KirikiriStandSet set)
    {
        var ordered = KirikiriStandPresets.OrderBottomToTop(set, set.Layers);
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < ordered.Count; i++) ranks.TryAdd(ordered[i].LayerId, i);
        return ranks;
    }

    private static bool HasImage(KirikiriStandLayer layer) => !string.IsNullOrEmpty(layer.ImagePath) && layer.Opacity > 0;

    private static PortraitStackLayer ToStackLayer(KirikiriStandLayer layer) =>
        new(layer.LayerId, layer.Name, layer.ImagePath!, layer.Left, layer.Top, layer.Opacity, layer.AssetId, layer.LayerId);

    private static List<PortraitStackLayer> MergeLayers(IEnumerable<PortraitStackLayer> layers, CancellationToken token)
    {
        var merged = new List<PortraitStackLayer>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var placements = new HashSet<LayerPlacement>(PlacementComparer);
        foreach (var layer in layers)
        {
            token.ThrowIfCancellationRequested();
            string? id = string.IsNullOrWhiteSpace(layer.LayerId) ? null : layer.LayerId;
            var placement = new LayerPlacement(layer.ImagePath, layer.Left, layer.Top, layer.Opacity);
            if ((id != null && ids.Contains(id)) || !placements.Add(placement)) continue;
            if (id != null) ids.Add(id);
            merged.Add(layer);
        }
        return merged;
    }

    private static bool Advance(IReadOnlyList<BatchPortraitSlot> slots, int[] indices)
    {
        for (int i = indices.Length - 1; i >= 0; i--)
        {
            int last = slots[i].Options.Count - (slots[i].AllowNone ? 0 : 1);
            if (indices[i] < last)
            {
                indices[i]++;
                return true;
            }
            indices[i] = 0;
        }
        return false;
    }

    private static string GetUniqueName(string fileName, HashSet<string> used, Dictionary<string, int> nextSuffixes)
    {
        if (used.Add(fileName)) return fileName;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        int suffix = nextSuffixes.GetValueOrDefault(fileName, 2);
        string candidate;
        do
        {
            candidate = stem + "_" + suffix.ToString(CultureInfo.InvariantCulture) + ".png";
            suffix++;
        }
        while (!used.Add(candidate));

        nextSuffixes[fileName] = suffix;
        return candidate;
    }
}
