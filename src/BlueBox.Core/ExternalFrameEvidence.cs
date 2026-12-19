namespace BlueBox.Core;

// Only frames carrying explicit identity participate in sequence counts. File order
// and directory names cannot establish frame identity or an expected frame count.
public sealed record ExternalMediaCounts(int AlphaOnly, int ColorOnly, int ColorAndAlpha, int SizeMismatch,
    int ColorKeyImages, int SeparateAlphaImages, int FrameGroups, long DeclaredFrames, int ExportedFrames,
    int ComparedFrames, long MissingFrames, int ConflictingGroups, int DuplicateFrames, int UncomparedFrames);

internal sealed class ExternalFrameEvidence
{
    private sealed class Group(int expected)
    {
        internal int Expected { get; } = expected;
        internal HashSet<int> Observed { get; } = [];
        internal HashSet<int> Compared { get; } = [];
        internal bool Conflict { get; set; }
        internal int WithoutFileConflict { get; set; }
    }

    private readonly Dictionary<string, Group> groups = new(StringComparer.OrdinalIgnoreCase);
    private int alphaOnly, colorOnly, colorAndAlpha, dimensions, keys, planes, duplicate;
    // A frame group conflict makes all of its declarations ambiguous. Count each file once.
    internal int AdditionalConflicts => groups.Values.Sum(group => group.Conflict ? group.WithoutFileConflict : 0);

    internal void Add(AssetRecord asset, ExternalAssetReview? review)
    {
        if (review == null) return;
        switch (review.PixelComparison?.Difference)
        {
            case "alpha-only": alphaOnly++; break;
            case "color-only": colorOnly++; break;
            case "color-and-alpha": colorAndAlpha++; break;
            case "dimensions": dimensions++; break;
        }
        if (review.Image is not { } image) return;
        if (image.AlphaSource is "header-color-key" or "color-key") keys++;
        if (image.AlphaSource is "separate-alpha-plane" or "alpha-plane") planes++;
        if (image is not { FrameGroup: { } id, FrameIndex: int index, FrameCount: int count }) return;
        var source = asset.SourceBinding;
        string key = string.Concat(source?.SourceSha256, "\0", source?.Source.Replace('\\', '/'), "\0", id.Replace('\\', '/'));
        if (!groups.TryGetValue(key, out var group)) groups.Add(key, group = new(count));
        if (!review.HasConflict) group.WithoutFileConflict++;
        if (group.Expected != count || count is < 1 or > 1_000_000 || index < 1 || index > count)
            group.Conflict = true;
        if (!group.Observed.Add(index))
        {
            duplicate++;
            group.Conflict = true;
        }
        if (review.PixelStatus is "match" or "mismatch" or "dimension-mismatch") group.Compared.Add(index);
    }

    internal ExternalMediaCounts? Summarize()
    {
        if (groups.Count == 0 && alphaOnly + colorOnly + colorAndAlpha + dimensions + keys + planes == 0) return null;
        long declared = 0, missing = 0;
        int conflicts = 0, exported = 0, compared = 0;
        foreach (var group in groups.Values)
        {
            exported += group.Observed.Count;
            compared += group.Compared.Count;
            if (group.Conflict) { conflicts++; continue; }
            declared += group.Expected;
            missing += group.Expected - group.Observed.Count;
        }
        return new(alphaOnly, colorOnly, colorAndAlpha, dimensions, keys, planes, groups.Count, declared,
            exported, compared, missing, conflicts, duplicate, exported - compared);
    }
}
