using System.Text.Json;

namespace BlueBox.Core;

public sealed record KirikiriStandPreset(string Id, string Label, IReadOnlyList<string> LayerIds)
{
    internal IReadOnlyList<string> EmptyAliases { get; init; } = [];
}

public sealed record KirikiriStandInfo(IReadOnlyList<KirikiriStandPreset> Dresses,
    IReadOnlyList<KirikiriStandPreset> Faces, IReadOnlyList<string> FaceGroups);

public static class KirikiriStandPresets
{
    public static IReadOnlyList<KirikiriStandLayer> BuildDefaultLayers(KirikiriStandSet set) =>
        BuildLayers(set, set.StandInfo?.Dresses.FirstOrDefault(), set.StandInfo?.Faces.FirstOrDefault());

    public static IReadOnlyList<KirikiriStandLayer> BuildLayers(KirikiriStandSet set,
        KirikiriStandPreset? dress, KirikiriStandPreset? face)
    {
        var available = set.Layers.Where(layer => !string.IsNullOrEmpty(layer.ImagePath) && layer.Opacity > 0).ToArray();
        var info = set.StandInfo;
        if (dress == null && face == null && info is null or { Dresses.Count: 0, Faces.Count: 0 })
            return OrderBottomToTop(set, GroupDefaults(available).DistinctBy(layer => layer.LayerId));

        var presetIds = new HashSet<string>(StringComparer.Ordinal);
        if (dress != null) presetIds.UnionWith(dress.LayerIds);
        if (face != null) presetIds.UnionWith(face.LayerIds);
        var picked = available.Where(layer => presetIds.Contains(layer.LayerId)).ToList();
        if (info == null) return OrderBottomToTop(set, picked);

        var occupiedGroups = set.Layers.Where(layer => presetIds.Contains(layer.LayerId))
            .Select(layer => layer.GroupId).ToHashSet(StringComparer.Ordinal);
        var faceGroupLabels = info.FaceGroups.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var faceIds = info.Faces.SelectMany(preset => preset.LayerIds).ToHashSet(StringComparer.Ordinal);
        var groupsWithFacePresets = set.Layers.Where(layer => faceIds.Contains(layer.LayerId))
            .Select(layer => layer.GroupId).ToHashSet(StringComparer.Ordinal);

        if (face != null && info.Dresses.Count == 0)
        {
            picked.AddRange(GroupDefaults(available.Where(layer => !faceIds.Contains(layer.LayerId) &&
                (layer.GroupId == "0" || !groupsWithFacePresets.Contains(layer.GroupId) && !occupiedGroups.Contains(layer.GroupId)) &&
                !GroupLabels(layer).Any(faceGroupLabels.Contains))));
        }

        var byGroupLabel = available.SelectMany(layer => GroupLabels(layer).Select(label => (label, layer)))
            .ToLookup(item => item.label, item => item.layer, StringComparer.OrdinalIgnoreCase);
        foreach (string label in info.FaceGroups)
        {
            var candidates = byGroupLabel[label];
            var group = candidates.FirstOrDefault();
            if (group == null || occupiedGroups.Contains(group.GroupId) ||
                face != null && groupsWithFacePresets.Contains(group.GroupId) ||
                candidates.Any(layer => layer.GroupId != group.GroupId) ||
                face?.EmptyAliases.Any(alias => alias.StartsWith(group.GroupName, StringComparison.OrdinalIgnoreCase)) == true)
                continue;
            if (candidates.FirstOrDefault(layer => layer.Visible) is { } visible && occupiedGroups.Add(visible.GroupId))
                picked.Add(visible);
        }
        return OrderBottomToTop(set, picked.DistinctBy(layer => layer.LayerId));
    }

    public static IReadOnlyList<KirikiriStandLayer> OrderBottomToTop(KirikiriStandSet set,
        IEnumerable<KirikiriStandLayer> layers)
    {
        var indices = new Dictionary<string, (int Index, int? ZOrder)>(StringComparer.Ordinal);
        for (int i = 0; i < set.Layers.Count; i++)
        {
            var layer = set.Layers[i];
            indices.TryAdd(layer.LayerId, (i, layer.ZOrder));
        }
        return layers.Select(layer => (Layer: layer,
                Table: indices.GetValueOrDefault(layer.LayerId, (Index: int.MaxValue, ZOrder: (int?)null))))
            .OrderBy(item => item.Layer.ZOrder ?? item.Table.ZOrder ?? int.MaxValue)
            .ThenByDescending(item => IsBase(item.Layer.Name))
            .ThenByDescending(item => item.Layer.Opacity)
            .ThenByDescending(item => (long)item.Layer.Width * item.Layer.Height)
            .ThenBy(item => item.Table.Index)
            .Select(item => item.Layer).ToArray();
    }

    private static bool IsBase(string name) => name is "ベース" or "素体" or "本体" ||
        name.Equals("base", StringComparison.OrdinalIgnoreCase) || name.Equals("body", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<KirikiriStandLayer> GroupDefaults(IEnumerable<KirikiriStandLayer> layers)
    {
        foreach (var group in layers.GroupBy(layer => layer.GroupId, StringComparer.Ordinal))
        {
            var visible = group.Where(layer => layer.Visible);
            if (group.Key == "0")
            {
                foreach (var layer in visible.DefaultIfEmpty(group.First())) yield return layer;
            }
            else yield return visible.FirstOrDefault() ?? group.First();
        }
    }

    private static IEnumerable<string> GroupLabels(KirikiriStandLayer layer)
    {
        yield return layer.GroupName;
        if (!string.IsNullOrEmpty(layer.GroupPath) && !layer.GroupName.Equals(layer.GroupPath, StringComparison.OrdinalIgnoreCase))
            yield return layer.GroupPath;
    }
}

internal sealed class KirikiriStandCompanions(string? projectRoot = null)
{
    private const int MaxCompanionBytes = 1024 * 1024;
    private const int MaxCommandChars = 8192;
    private const int MaxDressLabelPart = 256;
    private const StringSplitOptions Fields = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, DirectoryCompanions> directories = new(KirikiriStandImages.PathComparer);

    private sealed record DirectoryCompanions(Dictionary<string, string?> InfoPaths, Dictionary<string, string?> CharacterNames);
    private sealed record DressLine(string Id, string? Pose, string Reference);

    internal KirikiriStandSet Enrich(KirikiriStandSet set, CancellationToken token)
    {
        string folder = Path.GetDirectoryName(set.TablePath)!;
        string stem = set.CharacterName;
        string baseStem = UnsizedStem(stem);
        string[] stems = Names.Equals(stem, baseStem) ? [stem] : [stem, baseStem];
        string? displayName = null;
        var info = set.StandInfo;

        foreach (string? candidate in new[] { folder, Path.GetDirectoryName(folder) })
        {
            token.ThrowIfCancellationRequested();
            if (candidate == null || !InProject(candidate)) continue;
            var companions = IndexDirectory(candidate, token);
            foreach (string name in stems)
            {
                displayName ??= companions.CharacterNames.GetValueOrDefault(name);
                if (info != null || companions.InfoPaths.GetValueOrDefault(name) is not { } path) continue;
                try { info = ParseInfo(ReadText(path, token), set.Layers, token); }
                catch (Exception ex) when (Unavailable(ex)) { }
            }
            if (displayName != null && info != null) break;
        }

        displayName ??= set.CharacterDisplayName;
        if (displayName == null && Path.GetExtension(set.TablePath).Equals(".pbd", StringComparison.OrdinalIgnoreCase) &&
            !KirikiriStandImages.PathComparer.Equals(projectRoot, folder))
            displayName = FriendlyFolder(Path.GetFileName(folder));
        return set with { CharacterDisplayName = displayName, StandInfo = info };
    }

    internal static string? FriendlyFolder(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.ToLowerInvariant() is "." or ".." or
            "raw" or "resource" or "resources" or "资源" or "assets" or "data" or "image" or "images" or
            "fgimage" or "portrait" or "portraits" or "stand" or "stands" or "png" or "立绘")
            return null;
        return Path.GetExtension(name).ToLowerInvariant() is ".xp3" or ".zip" or ".pak" ? null : name;
    }

    private bool InProject(string path) => projectRoot == null || KirikiriStandImages.PathComparer.Equals(path, projectRoot) ||
        KirikiriStandImages.ProjectPath(projectRoot, path) != null;

    private DirectoryCompanions IndexDirectory(string directory, CancellationToken token)
    {
        if (directories.TryGetValue(directory, out var existing)) return existing;
        var index = new DirectoryCompanions(new(Names), new(Names));
        try
        {
            directory = AgentPaths.Input(directory, directory: true);
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            foreach (string path in Directory.EnumerateFiles(directory, "*", options))
            {
                token.ThrowIfCancellationRequested();
                switch (Path.GetExtension(path).ToLowerInvariant())
                {
                    case ".sinfo":
                        AddUnique(index.InfoPaths, Path.GetFileNameWithoutExtension(path), path);
                        break;
                    case ".stand":
                        try { ReadCharacterNames(path, index.CharacterNames, token); }
                        catch (Exception ex) when (Unavailable(ex)) { }
                        break;
                }
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { }
        directories[directory] = index;
        return index;
    }

    private void ReadCharacterNames(string path, Dictionary<string, string?> displayNames, CancellationToken token)
    {
        using var document = KirikiriStandLiteralReader.Parse(ReadText(path, token), token);
        string displayName = Path.GetFileNameWithoutExtension(path);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in root.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                AddRow(row);
            }
        }
        else AddRow(root);

        void AddRow(JsonElement row)
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("filename", out var value) ||
                value.ValueKind != JsonValueKind.String || value.GetString()?.Trim() is not { Length: > 0 } filename)
                return;
            string name = Leaf(Normalize(filename));
            if (Path.GetExtension(name).ToLowerInvariant() is ".pbd" or ".txt" or ".json")
                name = Path.GetFileNameWithoutExtension(name);
            if (name.Length > 0) AddUnique(displayNames, name, displayName);
        }
    }

    private string ReadText(string path, CancellationToken token)
    {
        if (!InProject(path)) throw new InvalidDataException("立绘伴随文件超过项目范围。");
        path = AgentPaths.Input(path, directory: false);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = input.Length;
        if (length is <= 0 or > MaxCompanionBytes) throw new InvalidDataException("立绘伴随文件长度无效。");
        var bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        return KagScript.Decode(bytes, out _, maxBytes: MaxCompanionBytes);
    }

    private static KirikiriStandInfo? ParseInfo(string text, IReadOnlyList<KirikiriStandLayer> layers, CancellationToken token)
    {
        var dressLines = new List<DressLine>();
        var faceGroups = new List<string>();
        var aliases = new Dictionary<string, string>(Names);
        var faceLines = new Dictionary<string, string[]>(Names);
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } raw)
        {
            token.ThrowIfCancellationRequested();
            string line = raw.Trim();
            if (line.Length is 0 or > MaxCommandChars || line.StartsWith('#') || line.StartsWith(';') ||
                line.StartsWith("//", StringComparison.Ordinal)) continue;
            var fields = line.Contains('\t') ? line.Split('\t', Fields) : line.Split((char[]?)null, Fields);
            switch (fields[0].ToLowerInvariant())
            {
                case "dress" when fields.Length == 4 && Names.Equals(fields[2], "base"):
                    dressLines.Add(new(fields[1], null, fields[3]));
                    break;
                case "dress" when fields.Length == 5 && Names.Equals(fields[2], "diff"):
                    dressLines.Add(new(fields[1], fields[3], fields[4]));
                    break;
                case "facegroup" when fields.Length == 2:
                    faceGroups.Add(Normalize(fields[1]));
                    break;
                case "fgname" when fields.Length == 3:
                    aliases[fields[1]] = fields[2];
                    break;
                case "fgalias" when fields.Length >= 3:
                    faceLines[fields[1]] = fields[2..];
                    break;
            }
        }
        if (dressLines.Count == 0 && faceGroups.Count == 0 && faceLines.Count == 0) return null;

        var qualified = new Dictionary<string, KirikiriStandLayer?>(Names);
        var byName = new Dictionary<string, KirikiriStandLayer?>(Names);
        foreach (var layer in layers)
        {
            token.ThrowIfCancellationRequested();
            AddUnique(byName, layer.Name, layer);
            AddUnique(qualified, Normalize(layer.GroupName + "/" + layer.Name), layer);
            if (!string.IsNullOrEmpty(layer.GroupPath))
                AddUnique(qualified, Normalize(layer.GroupPath + "/" + layer.Name), layer);
        }

        KirikiriStandLayer? Resolve(string reference)
        {
            string key = Normalize(reference);
            if (Names.Equals(key, "dummy")) return null;
            return qualified.TryGetValue(key, out var exact) ? exact : byName.GetValueOrDefault(Leaf(key));
        }

        var dresses = BuildDresses(dressLines, Resolve, token);
        var faces = new List<KirikiriStandPreset>();
        foreach (var (id, names) in faceLines)
        {
            token.ThrowIfCancellationRequested();
            var parts = new List<KirikiriStandLayer>();
            var empty = new List<string>();
            var labels = new List<string>();
            foreach (string name in names)
            {
                if (!aliases.TryGetValue(name, out string? reference)) continue;
                if (Names.Equals(reference, "dummy")) empty.Add(name);
                else if (Resolve(reference) is { } layer)
                {
                    parts.Add(layer);
                    labels.Add(name);
                }
            }
            if (parts.Count == 0 && empty.Count == 0) continue;
            string label = parts.Count > 0 ? id + " · " + string.Join(" / ", labels) : id;
            faces.Add(new(id, label, LayerIds(parts)) { EmptyAliases = empty.ToArray() });
        }

        return dresses.Count == 0 && faces.Count == 0 && faceGroups.Count == 0 ? null :
            new(dresses, faces.ToArray(), faceGroups.Distinct(Names).ToArray());
    }

    private static IReadOnlyList<KirikiriStandPreset> BuildDresses(List<DressLine> lines,
        Func<string, KirikiriStandLayer?> resolve, CancellationToken token)
    {
        var outfits = new List<KirikiriStandPreset>();
        foreach (var dress in lines.GroupBy(line => line.Id, Names))
        {
            token.ThrowIfCancellationRequested();
            var bases = dress.Where(line => line.Pose == null).ToArray();
            var body = FirstMatch(bases);
            if (bases.Length > 0 && body.Layer == null) continue;
            string bodyLabel = LimitLabel(body.Reference ?? "");
            string dressLabel = LimitLabel(dress.Key);
            int before = outfits.Count;
            foreach (var pose in dress.Where(line => line.Pose != null).GroupBy(line => line.Pose!, Names))
            {
                token.ThrowIfCancellationRequested();
                var diff = FirstMatch(pose);
                if (diff.Layer == null) continue;
                string label = body.Layer == null ? LimitLabel(diff.Reference!) : bodyLabel + " + " + LimitLabel(diff.Layer.Name);
                string[] ids = body.Layer is { } baseLayer && baseLayer.LayerId != diff.Layer.LayerId
                    ? [baseLayer.LayerId, diff.Layer.LayerId]
                    : [diff.Layer.LayerId];
                outfits.Add(new(dress.Key + "/" + pose.Key, dressLabel + " · " + label, ids));
            }
            if (body.Layer != null && outfits.Count == before)
                outfits.Add(new(dress.Key, dressLabel + " · " + bodyLabel, [body.Layer.LayerId]));
        }
        return outfits.ToArray();

        (string? Reference, KirikiriStandLayer? Layer) FirstMatch(IEnumerable<DressLine> entries) =>
            entries.Select(entry => ((string?)entry.Reference, Layer: resolve(entry.Reference))).FirstOrDefault(item => item.Layer != null);
    }

    private static string LimitLabel(string text) => text.Length <= MaxDressLabelPart ? text : text[..MaxDressLabelPart] + "…";

    private static string[] LayerIds(IEnumerable<KirikiriStandLayer> layers) =>
        layers.Select(layer => layer.LayerId).Distinct(StringComparer.Ordinal).ToArray();

    private static string Normalize(string value) => value.Trim().Replace('\\', '/');
    private static string Leaf(string value) => value[(value.LastIndexOf('/') + 1)..];

    private static string UnsizedStem(string stem)
    {
        int at = stem.LastIndexOf('_');
        return at > 0 && stem[(at + 1)..].ToLowerInvariant() is "ll" or "l" or "m" or "s" or "w" ? stem[..at] : stem;
    }

    private static void AddUnique<T>(Dictionary<string, T?> index, string key, T value) where T : class
    {
        if (!index.TryAdd(key, value) && !EqualityComparer<T>.Default.Equals(index[key], value)) index[key] = null;
    }

    private static bool Unavailable(Exception ex) => ex is ArgumentException or IOException or InvalidDataException or
        UnauthorizedAccessException or NotSupportedException or JsonException;
}
