namespace BlueBox.Core;

internal static class YurisAssetOverlay
{
    private static readonly StringComparer Names = StaticScenarioFiles.Names;

    internal static void Apply(ProjectSession project, StaticScenarioInventory inventory, CancellationToken token)
    {
        // A partial YPF inventory may hide another member at the same logical path.
        if (!inventory.HasCompleteYurisBase || project.Document.Imported || !Path.IsPathFullyQualified(project.Document.SourceRoot)) return;

        foreach (var loose in project.Assets)
        {
            token.ThrowIfCancellationRequested();
            if (loose.BrowseCategory != "其他图像" || loose.CategoryEvidence.Length != 0 || loose.IsLooseScenario ||
                inventory.IsArchiveAsset(loose) || inventory.LogicalName(loose) is not { } relative ||
                !IsWholeFile(project.Document, loose, relative))
                continue;

            var matches = inventory.Assets[relative].Where(inventory.IsArchiveAsset).ToArray();
            if (matches.FirstOrDefault() is not { } reference || !HasImagePreview(project.Root, loose) ||
                matches.Any(member => member.BrowseCategory != reference.BrowseCategory ||
                !Names.Equals(StaticScenarioFiles.Member(member.OriginalName ?? member.Name), relative) ||
                !HasImagePreview(project.Root, member))) continue;
            if (ResourceGroups.ArchiveImageDirectoryEvidence(relative, reference.BrowseCategory) is not { } directoryEvidence) continue;

            // Each exact member proves the same browse category. The loose file keeps its own identity.
            string packages = string.Join("、", matches.Select(member => member.Package.Replace('\\', '/')).Distinct(Names).Order(Names));
            loose.BrowseCategory = reference.BrowseCategory;
            loose.BrowseGroup = "";
            loose.CategoryEvidence = $"散装图像与 YPF 成员完整路径 {relative} 一致 · {packages} · {directoryEvidence}";
        }
    }

    private static bool IsWholeFile(ProjectDocument document, AssetRecord asset, string relative)
    {
        if (asset.ArchiveIndex is not (null or 0) || asset.Offset != 0 || asset.DecodedSize <= 0) return false;

        // Readers can index a standalone image as an archive of one. Its full-file digest proves its source.
        string source = Path.Combine(document.SourceRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        return document.SourceFingerprints.TryGetValue(source, out string? fingerprint) && Names.Equals(fingerprint, asset.Sha256);
    }

    private static bool HasImagePreview(string root, AssetRecord asset) =>
        asset.Kind == "image" && asset.Error.Length == 0 && asset.Width > 0 && asset.Height > 0 && asset.Sha256.Length == 64 &&
        asset.RawPath.Length != 0 && asset.PreviewPath.Length != 0 && SafeFiles.Within(asset.RawPath, root) &&
        SafeFiles.Within(asset.PreviewPath, root) && File.Exists(asset.RawPath) && asset.CanPreview;
}
