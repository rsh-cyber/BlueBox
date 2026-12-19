using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

// Asset IDs are part of script/voice and patch identity. Only the disk location
// can be compacted. Existing projects retain the layout they were created with.
internal sealed class ArchiveMemberPaths
{
    internal const string MapName = ".bluebox-archive-paths.jsonl";
    private readonly HashSet<string> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> renamedFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly string root;
    private readonly string map;
    private readonly bool compact;
    private bool dirty;

    internal ArchiveMemberPaths(ProjectSession project, bool existing)
    {
        root = Path.Combine(project.Root, "资源");
        map = SafeFiles.CheckProjectPath(project.Root, Path.Combine(project.Root, MapName));
        compact = !existing || File.Exists(map);
        if (!compact) return;
        foreach (var asset in project.Assets)
            if (SafeFiles.Within(asset.RawPath, root))
                Reserve(asset.RawPath);
    }

    private void Reserve(string path)
    {
        files.Add(path);
        for (string? dir = Path.GetDirectoryName(path); dir != null && SafeFiles.Within(dir, root);
            dir = Path.GetDirectoryName(dir)) folders.Add(dir);
    }

    internal string Allocate(string source, ResourceSlice slice, string legacyPath)
    {
        if (!compact || slice.ArchiveIndex is not int index || slice.OriginalName == null ||
            slice.ParentResource != null || legacyPath.StartsWith(".bluebox-local-recovery/", StringComparison.Ordinal))
        {
            // A numbered recovery can follow an unnumbered original in the same run.
            string original = SafeFiles.Child(root, legacyPath);
            if (compact) Reserve(original);
            return original;
        }

        string relative = source.Replace('\\', '/') + "/" + slice.Name.Replace('\\', '/');
        _ = SafeFiles.Child(root, relative);
        string[] parts = relative.Split('/');
        string current = root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string desired = Path.Combine(current, parts[i]);
            if (!renamedFolders.TryGetValue(desired, out string? actual))
            {
                actual = desired;
                for (int n = 1; files.Contains(actual); n++)
                    actual = Path.Combine(current, SafeFiles.TruncateFileName(parts[i], 220) + "~dir" + n);
                if (actual != desired) renamedFolders.Add(desired, actual);
            }
            folders.Add(actual);
            current = actual;
        }
        string target = Path.Combine(current, parts[^1]);
        for (int n = 0; folders.Contains(target) || files.Contains(target); n++)
        {
            string suffix = $"~{index:D6}" + (n == 0 ? "" : "-" + n);
            string extension = Path.GetExtension(parts[^1]);
            int length = 255 - suffix.Length - extension.Length;
            if (length < 1) throw new InvalidDataException("成员重名且扩展名过长，无法安全消歧。");
            string leaf = SafeFiles.TruncateFileName(Path.GetFileNameWithoutExtension(parts[^1]), length);
            target = Path.Combine(current, leaf + suffix + extension);
        }
        files.Add(target);
        dirty = true;
        return SafeFiles.CheckProjectPath(root, target);
    }

    internal static bool Matches(ProjectSession project, string path, CancellationToken token)
    {
        // A retry may commit additional raw files before it is interrupted.
        // Accept a changed map only if every row still matches the asset index.
        string resources = Path.Combine(project.Root, "资源");
        using var reader = File.OpenText(path);
        foreach (var a in project.Assets)
        {
            token.ThrowIfCancellationRequested();
            if (a.ArchiveIndex == null || !SafeFiles.Within(a.RawPath, resources)) continue;
            if (reader.ReadLine() != MapRow(project, a)) return false;
        }
        return reader.ReadLine() == null;
    }

    private static string MapRow(ProjectSession project, AssetRecord a) => JsonSerializer.Serialize(new
    {
        a.Id, a.OriginalName, path = Path.GetRelativePath(project.Root, a.RawPath).Replace('\\', '/')
    }, DataJson.LineOptions);

    internal void Save(ProjectSession project)
    {
        if (!dirty) return;
        SafeFiles.WriteReplacement(map, stream =>
        {
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
            foreach (var a in project.Assets)
                if (a.ArchiveIndex != null && SafeFiles.Within(a.RawPath, root))
                    writer.WriteLine(MapRow(project, a));
        });
    }
}

public sealed record ResourceRepair(string AssetId, string ExpectedRelativePath, string Status, string[] Candidates, string Sha256);

public static partial class ProjectRepository
{
    public static IReadOnlyList<ResourceRepair> PreviewResourceRepairs(string root, CancellationToken token = default)
    {
        root = AgentPaths.Input(root, directory: true);
        using var gate = ProjectMutationGate.Enter(root, token);
        ProjectMutationGate.VerifyNoPendingTransaction(root);
        AgentPaths.CheckProjectTree(root, token);
        var project = Open(root, token);
        if (project.Document.Imported) throw new InvalidDataException("只读导入不支持修复。");
        var issues = new List<ResourceRepair>();
        var missing = new List<AssetRecord>();
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in project.Assets)
        {
            token.ThrowIfCancellationRequested();
            string path = SafeFiles.CheckProjectPath(root, asset.RawPath);
            known.Add(path);
            if (!string.IsNullOrEmpty(asset.PreviewPath)) known.Add(asset.PreviewPath);
            if (!File.Exists(path)) missing.Add(asset);
            else if (new FileInfo(path).Length != asset.DecodedSize || Hash(path) != asset.Sha256)
                issues.Add(new(asset.Id, Path.GetRelativePath(root, path), "modified", [], asset.Sha256));
        }

        string resources = Path.Combine(root, "资源");
        if (missing.Count == 0) return issues;
        var lengths = missing.Select(a => a.DecodedSize).ToHashSet();
        var candidates = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(resources))
            foreach (var path in SafeFiles.EnumerateFiles(resources))
            {
                token.ThrowIfCancellationRequested();
                if (known.Contains(path) || !lengths.Contains(new FileInfo(path).Length)) continue;
                string hash = Hash(path);
                if (!candidates.TryGetValue(hash, out var matches)) candidates.Add(hash, matches = []);
                matches.Add(Path.GetRelativePath(root, path));
            }
        var duplicates = missing.GroupBy(a => a.Sha256).Where(g => g.Count() != 1).Select(g => g.Key).ToHashSet();
        foreach (var asset in missing)
        {
            var matches = candidates.GetValueOrDefault(asset.Sha256) ?? [];
            string status = matches.Count == 0 ? "missing" :
                matches.Count == 1 && !duplicates.Contains(asset.Sha256) ? "moved" : "ambiguous";
            issues.Add(new(asset.Id, Path.GetRelativePath(root, asset.RawPath), status, matches.ToArray(), asset.Sha256));
        }
        return issues;

        string Hash(string path)
        {
            using var stream = File.OpenRead(SafeFiles.CheckProjectPath(root, path));
            return SafeFiles.HashStream(stream, token);
        }
    }

    // Explicit confirmation only. Restore a copy without moving a user file,
    // editing a reference or replacing any file that appeared after the preview.
    public static void RestoreResourceCopy(string root, string assetId, string expectedSha256, CancellationToken token = default)
    {
        root = AgentPaths.Input(root, directory: true);
        using var gate = ProjectMutationGate.Enter(root, token);
        var issue = PreviewResourceRepairs(root, token).SingleOrDefault(i => i.AssetId == assetId);
        if (issue?.Status != "moved" || issue.Sha256 != expectedSha256)
            throw new InvalidDataException("修复候选已变化或无法唯一确定，请重新预览。");
        var resourceRoot = Path.Combine(root, "资源");
        var from = SafeFiles.CheckProjectPath(resourceRoot, SafeFiles.Child(root, issue.Candidates.Single()));
        var to = SafeFiles.CheckProjectPath(resourceRoot, SafeFiles.Child(root, issue.ExpectedRelativePath));
        using var guard = SafeFiles.ProtectProjectWrites(root);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        string temporary = to + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            if (SafeFiles.CopyRange(from, 0, new FileInfo(from).Length, temporary, token) != expectedSha256)
                throw new InvalidDataException("修复前文件内容已变化，已保留原件。");
            token.ThrowIfCancellationRequested();
            File.Move(temporary, SafeFiles.CheckWritePath(to), overwrite: false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
