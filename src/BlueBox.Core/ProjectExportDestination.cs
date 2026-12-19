namespace BlueBox.Core;

/// <summary>Protects native project data and read-only imports when exporting a separate file.</summary>
public static class ProjectExportDestination
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly string[] ManagedFiles =
        [CoExtractionPatchSnapshots.ProjectIndex, "assets.jsonl", CoExtractionProject.DialogueRelative, "分类索引.json",
            "文本/辅助翻译.jsonl", "文本/翻译术语表.json"];
    private static readonly string[] ManagedFolders = [ProjectOrganizer.Folder, "诊断"];

    public static string Validate(ProjectSession project, string destination, CancellationToken token = default)
    {
        string target = AgentPaths.Output(destination, directory: false);
        if (!SafeFiles.Within(target, project.Root)) return target;
        using var mutation = ProjectMutationGate.Enter(project.Root, token);
        CheckProjectTarget(project, target, token);
        return target;
    }

    public static void Publish(ProjectSession project, string stagedFile, string destination, CancellationToken token = default)
    {
        string target = AgentPaths.Output(destination, directory: false);
        using var mutation = SafeFiles.Within(target, project.Root) ? ProjectMutationGate.Enter(project.Root, token) : null;
        if (mutation != null)
        {
            // A patch may have registered another asset since the export began.
            target = AgentPaths.Output(target, directory: false);
            CheckProjectTarget(project, target, token);
        }
        token.ThrowIfCancellationRequested();
        File.Move(stagedFile, target, overwrite: true);
    }

    private static void CheckProjectTarget(ProjectSession project, string target, CancellationToken token)
    {
        const string managed = "所选位置是项目托管文件，请选择其他导出位置。";
        string root = Path.GetFullPath(project.Root);
        if (project.Document.Imported)
            throw new InvalidOperationException("请在只读导入项目以外选择保存位置。");
        if (ManagedFiles.Any(path => Paths.Equals(Path.GetFullPath(path, root), target)) ||
            ManagedFolders.Select(path => Path.Combine(root, path)).Any(path => Paths.Equals(path, target) || SafeFiles.Within(target, path)))
            throw new IOException(managed);

        ProjectMutationGate.VerifyNoPendingTransaction(root);
        var current = ProjectMutationGate.ReadCurrent(root);
        if (current?.Imported == true)
            throw new InvalidOperationException("请在只读导入项目以外选择保存位置。");
        if (current != null && (current.SchemaVersion != 1 || current.ProjectId != project.Document.ProjectId))
            throw new InvalidDataException("项目清单已变化，请重新打开项目后重试。");
        if (RegisteredPaths(root, project.Assets, token).Contains(target, Paths) ||
            RegisteredPaths(root, ProjectMutationGate.ReadAssetIndex(root, token) ?? [], token).Contains(target, Paths))
            throw new IOException(managed);
    }

    internal static IEnumerable<string> RegisteredPaths(string root, IEnumerable<AssetRecord> assets, CancellationToken token)
    {
        foreach (var asset in assets)
        {
            token.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(asset.RawPath)) yield return Path.GetFullPath(asset.RawPath, root);
            if (!string.IsNullOrWhiteSpace(asset.PreviewPath)) yield return Path.GetFullPath(asset.PreviewPath, root);
            if (!string.IsNullOrWhiteSpace(asset.VideoMp4)) yield return Path.GetFullPath(asset.VideoMp4, root);
        }
    }
}
