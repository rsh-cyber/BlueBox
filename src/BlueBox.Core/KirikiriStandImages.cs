namespace BlueBox.Core;

internal sealed class KirikiriStandImages
{
    internal static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly string? projectRoot;
    private readonly Dictionary<string, List<AssetRecord>> indexed = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<string, string?>> siblings = new(PathComparer);

    internal KirikiriStandImages() { }

    internal KirikiriStandImages(ProjectSession project, string root, CancellationToken token)
    {
        projectRoot = root;
        foreach (var asset in project.Assets)
        {
            token.ThrowIfCancellationRequested();
            if (!IsPreviewExtension(Path.GetExtension(asset.PreviewPath))) continue;
            AddStem(asset.Name, asset);
            AddStem(asset.OriginalName, asset);
            AddStem(asset.RawPath, asset);
            AddStem(asset.PreviewPath, asset);
        }
    }

    private void AddStem(string? name, AssetRecord asset)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        string stem = Path.GetFileNameWithoutExtension(name.Replace('\\', '/'));
        if (!indexed.TryGetValue(stem, out var matches)) indexed.Add(stem, matches = []);
        if (matches.Count == 0 || !ReferenceEquals(matches[^1], asset)) matches.Add(asset);
    }

    internal (string? ImagePath, string? AssetId) Find(string tablePath, AssetRecord? table, string stem, CancellationToken token)
    {
        string folder = Path.GetDirectoryName(tablePath)!;
        if (projectRoot != null && indexed.TryGetValue(stem, out var candidates))
        {
            int bestRank = int.MaxValue;
            (string? ImagePath, string? AssetId) best = default;
            bool ambiguous = false;
            foreach (var asset in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (ProjectPath(projectRoot, asset.PreviewPath) == null || !PhysicalFile(asset.PreviewPath, out string? preview)) continue;

                string? raw = null;
                if (!string.IsNullOrEmpty(asset.RawPath))
                {
                    if (ProjectPath(projectRoot, asset.RawPath) == null) continue;
                    try { raw = AgentPaths.Output(asset.RawPath, directory: false); }
                    catch (Exception ex) when (Unavailable(ex)) { continue; }
                }

                int rank = MatchRank(table, folder, asset, raw, preview!);
                string? id = string.IsNullOrWhiteSpace(asset.Id) ? null : asset.Id;
                if (rank < bestRank)
                {
                    bestRank = rank;
                    best = (preview, id);
                    ambiguous = false;
                }
                else if (rank == bestRank && (!PathComparer.Equals(best.ImagePath, preview) || best.AssetId != id))
                {
                    ambiguous = true;
                }
            }
            if (bestRank != int.MaxValue) return ambiguous ? default : best;
        }

        var directoryImages = Siblings(folder, token);
        if (!directoryImages.TryGetValue(stem, out string? sibling) || sibling == null || !PhysicalFile(sibling, out string? image)) return default;
        return (image, null);
    }

    private Dictionary<string, string?> Siblings(string folder, CancellationToken token)
    {
        if (siblings.TryGetValue(folder, out var result)) return result;
        result = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            foreach (string path in Directory.EnumerateFiles(folder, "*", options))
            {
                token.ThrowIfCancellationRequested();
                if (!IsSiblingExtension(Path.GetExtension(path))) continue;
                string stem = Path.GetFileNameWithoutExtension(path);
                if (!result.TryAdd(stem, path)) result[stem] = null;
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { result.Clear(); }
        siblings.Add(folder, result);
        return result;
    }

    private static int MatchRank(AssetRecord? table, string folder, AssetRecord image, string? raw, string preview)
    {
        if (raw != null && PathComparer.Equals(folder, Path.GetDirectoryName(raw))) return 0;
        if (table != null && table.Package.Length != 0 && string.Equals(table.Package, image.Package, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(SourceDirectory(table.Name), SourceDirectory(image.Name), StringComparison.OrdinalIgnoreCase)) return 1;
        return PathComparer.Equals(folder, Path.GetDirectoryName(preview)) ? 2 : 3;
    }

    private static string SourceDirectory(string name)
    {
        string path = name.Replace('\\', '/');
        int separator = path.LastIndexOf('/');
        return separator < 0 ? "" : path[..separator];
    }

    internal static string? ProjectPath(string root, string path)
    {
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(path)) return null;
        try
        {
            string full = Path.GetFullPath(path);
            if (!SafeFiles.Within(full, root)) return null;
            string relative = Path.GetRelativePath(root, full);
            // GetRelativePath also checks containment with the host platform's path casing rules.
            return Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                ? null : full;
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    private static bool PhysicalFile(string path, out string? full)
    {
        try { full = AgentPaths.Input(path, directory: false); return true; }
        catch (Exception ex) when (Unavailable(ex)) { full = null; return false; }
    }

    private static bool Unavailable(Exception ex) => ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException;

    private static bool IsSiblingExtension(string extension) => extension.ToLowerInvariant() is ".png" or ".webp" or ".bmp" or ".jpg" or ".jpeg";

    private static bool IsPreviewExtension(string extension) => IsSiblingExtension(extension) ||
        extension.ToLowerInvariant() is ".gif" or ".tif" or ".tiff" or ".ico";
}
