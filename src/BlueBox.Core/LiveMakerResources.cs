namespace BlueBox.Core;

internal static class LiveMakerResources
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static string Slash(string path) => path.Replace('\\', '/');

    internal static string? Member(AssetRecord asset) => MemberPath(asset.ArchiveMember ?? asset.OriginalName);

    internal static string? MemberPath(string? value)
    {
        if (value is not { Length: > 0 and <= 1024 } || value.IndexOfAny([':', '?', '*', '"', '<', '>', '|']) >= 0 ||
            value.Any(char.IsControl)) return null;
        string path = Slash(value);
        return path.Split('/').Any(part => part is "" or "." or "..") ? null : path;
    }

    internal static string? CompiledPage(string? value)
    {
        string? page = MemberPath(value);
        if (page?.EndsWith(".lsc", StringComparison.OrdinalIgnoreCase) == true) page = page[..^4] + ".lsb";
        return page?.EndsWith(".lsb", StringComparison.OrdinalIgnoreCase) == true ? page : null;
    }

    internal static HashSet<string> CompletePackages(ProjectSession project) => project.Document.PackageCoverage
        .Where(row => !row.Temporary).GroupBy(row => Slash(row.Source), Names)
        .Where(group => group.Take(2).ToArray() is [{ Format: "DAT/vf", Incomplete: false, DirectoryEntries: > 0 }])
        .Select(group => group.Key).ToHashSet(Names);

    internal static List<ScriptResourceUse> Resolve(ProjectSession project, IReadOnlySet<string> packages,
        IEnumerable<(LiveMakerScript Script, LiveMakerReference Reference)> references,
        out Dictionary<(string ScriptId, int Offset), ScriptResourceUse> pageAudio, CancellationToken token)
    {
        var members = project.Assets.Where(asset => asset.ArchiveIndex.HasValue && packages.Contains(Slash(asset.Package)) &&
                Member(asset) != null)
            .ToLookup(asset => Slash(asset.Package) + "\0" + Member(asset), Names);
        var audio = new ScriptAudioProof(project.Root, token);
        var uses = new List<ScriptResourceUse>();
        pageAudio = new();
        var added = new HashSet<(string AssetId, string Category)>();
        foreach (var (script, reference) in references)
        {
            token.ThrowIfCancellationRequested();
            string? path = MemberPath(reference.Path);
            if (path is null) continue;
            var matches = members[Slash(script.Asset.Package) + "\0" + path].Take(2).ToArray();
            if (matches is not [{ Error.Length: 0 } asset]) continue;
            bool firstUse = added.Add((asset.Id, reference.Category));
            if ((!firstUse && !reference.IsPageAudio) || !ValidAsset(project, asset, reference.Category, audio)) continue;
            var use = new ScriptResourceUse(asset.Id, script.Asset.Id, reference.Category, reference.Operation,
                $"{asset.Package}#{asset.ArchiveIndex}:{path}", reference.Offset, reference.SupportingScriptId,
                reference.AdditionalSupportingScriptIds);
            if (firstUse) uses.Add(use);
            if (reference.IsPageAudio) pageAudio.TryAdd((script.Asset.Id, reference.Offset), use);
        }
        return uses;
    }

    private static bool ValidAsset(ProjectSession project, AssetRecord asset, string category, ScriptAudioProof audio) => category switch
    {
        "音乐" or "音效" or "语音" => audio.IsVerified(asset),
        "背景" or "立绘" or "CG" or "界面" or "场景图像" => asset.Kind == "image" && VerifyImage(project, asset),
        _ => false,
    };

    internal static bool VerifyImage(ProjectSession project, AssetRecord asset)
    {
        if (!asset.CanPreview || asset.Sha256.Length != 64) return false;
        try
        {
            ProjectOrganizer.CheckPath(project.Root, asset.RawPath);
            return (asset.DecodedSize <= 0 || new FileInfo(asset.RawPath).Length == asset.DecodedSize) &&
                Names.Equals(SafeFiles.HashFile(asset.RawPath), asset.Sha256);
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
