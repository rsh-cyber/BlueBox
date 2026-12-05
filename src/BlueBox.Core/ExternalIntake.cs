namespace BlueBox.Core;

internal static class ExternalIntake
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private const string DefaultPackage = "外部共解";
    private sealed record Admitted(ExternalAssetInput Hint, string Relative, AssetRecord Asset);

    internal static IReadOnlyList<AssetRecord> AddAssets(ProjectSession project, string sourceRoot,
        IReadOnlyList<ExternalAssetInput> files, string? patchId, bool decode, List<string> warnings, CancellationToken token)
    {
        string prefix = patchId == null ? "" : "ai_patch/" + patchId + "/";
        var inputs = new HashSet<string>(Names);
        var plans = files.Select(hint =>
        {
            string path = AgentPaths.SourceMember(sourceRoot, hint.Path, allowAbsolute: false);
            string relative = Relative(sourceRoot, path);
            if (!inputs.Add(relative)) throw new ArgumentException("外部资产路径重复：" + hint.Path);
            return (Hint: hint, Path: path, Relative: relative);
        }).ToArray();
        var admitted = new List<Admitted>();
        foreach (var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                ProjectOrganizer.CheckPath(sourceRoot, plan.Path);
                using var source = new FileStream(plan.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (ExternalMediaProbe.IsExecutable(source, plan.Relative))
                {
                    warnings.Add(plan.Relative + "：跳过可执行文件、运行库或系统快捷方式。");
                    continue;
                }
                string rawPath = SafeFiles.Child(project.Root, "资源/" + prefix + plan.Relative);
                ProjectOrganizer.CheckPath(project.Root, rawPath);
                string digest = SafeFiles.CopyRange(plan.Path, 0, source.Length, rawPath, token);
                var record = new AssetRecord
                {
                    Id = prefix + plan.Relative, Name = plan.Relative, OriginalName = plan.Relative, RawPath = rawPath,
                    StoredSize = source.Length, DecodedSize = source.Length, Sha256 = digest,
                    Package = DefaultPackage, ExternalMediaFormat = "unverified", MediaInspected = true
                };
                project.Assets.Add(record);
                admitted.Add(new(plan.Hint, plan.Relative, record));
            }
            catch (Exception error) when (IsInputFailure(error))
            {
                warnings.Add(plan.Relative + "：" + error.Message);
            }
        }

        foreach (var entry in admitted)
        {
            token.ThrowIfCancellationRequested();
            var asset = entry.Asset;
            string package = DefaultPackage;
            if (entry.Hint.Package is { Length: > 0 } hint)
            {
                try { package = Relative(project.Root, SafeFiles.Child(project.Root, hint)); }
                catch (InvalidDataException error) { warnings.Add(entry.Relative + "：忽略不安全的包标识。" + error.Message); }
            }
            try
            {
                ExternalMediaProbe.Media media;
                using (var stream = File.OpenRead(asset.RawPath))
                    media = ExternalMediaProbe.Inspect(stream, entry.Relative, asset.Sha256, token);
                (asset.ExternalMediaFormat, asset.Kind, asset.Category, asset.Width, asset.Height) =
                    (media.Format, media.Kind, media.Category, media.Width, media.Height);
                asset.State = "外部资源已核验";
                asset.MediaExtension = media.Extension ?? "";
                if (media.Playable)
                {
                    var selected = asset.RawPath;
                    if (!Path.GetExtension(asset.RawPath).Equals(media.Extension, StringComparison.OrdinalIgnoreCase))
                    {
                        string area = asset.Kind == "image" ? "PNG/" : "资源/";
                        selected = SafeFiles.Child(project.Root, area + prefix + "已核验媒体/" + entry.Relative + media.Extension);
                        ProjectOrganizer.CheckPath(project.Root, selected);
                        if (!Names.Equals(SafeFiles.CopyRange(asset.RawPath, 0, asset.DecodedSize, selected, token), asset.Sha256))
                            throw new InvalidDataException("媒体复制后的 SHA-256 不符。");
                    }
                    SetPreview(asset, selected, asset.Sha256, asset.DecodedSize, media.Extension!);
                    if (asset.Kind == "video")
                    {
                        asset.VideoMp4 = Relative(project.Root, selected);
                        asset.VideoSha256 = asset.Sha256;
                    }
                }
                else if (media.RequiresDecode && decode)
                {
                    asset.Package = package;
                    Decode(project, asset, entry.Relative, prefix, media.Format, warnings, token);
                }
                else if (media.RequiresDecode)
                {
                    asset.State = "原件已保留，跳过转换";
                    warnings.Add(entry.Relative + "：已按 --no-decode 跳过专用格式验证与转换。");
                    continue;
                }
                asset.Package = package;
                ApplyHint(entry, warnings);
            }
            catch (Exception error) when (IsInputFailure(error))
            {
                asset.ExternalMediaFormat = "unverified";
                asset.Package = DefaultPackage;
                asset.Kind = "other";
                asset.Category = "待解码资源";
                asset.State = "外部原件已保留，未通过核验";
                asset.Error = error.Message;
                asset.PreviewPath = "";
                asset.VideoMp4 = "";
                warnings.Add(entry.Relative + "：" + error.Message);
            }
        }
        return admitted.Select(row => row.Asset).ToArray();
    }

    private static void ApplyHint(Admitted entry, List<string> warnings)
    {
        if (entry.Hint.Category == null && entry.Hint.Group == null && entry.Hint.Evidence == null) return;
        try
        {
            var claim = new ExternalAssetClassification(entry.Hint.Category, entry.Hint.Group, entry.Hint.Evidence ?? "外部清单");
            if (!OrganizeRules.TryExternalClassification(claim, out string? category, out string? group))
                throw new ArgumentException("外部分类、分组或证据无效。Meta 和动态立绘由蓝匣核验。");
            entry.Asset.ExternalClassification = new(category, group, claim.Evidence);
        }
        catch (ArgumentException error) { warnings.Add(entry.Relative + "：" + error.Message); }
    }

    private static void Decode(ProjectSession project, AssetRecord asset, string relative, string prefix,
        string format, List<string> warnings, CancellationToken token)
    {
        bool model = format is "psb" or "lz4";
        bool audio = format is "nwa" or "fsb5";
        string parent = SafeFiles.Child(project.Root, (audio ? "资源/" : "PNG/") + prefix + "专用格式/" + relative + ".layers");
        ProjectOrganizer.CheckPath(project.Root, parent);
        Directory.CreateDirectory(parent);
        var result = AgentDecoder.Decode(asset.RawPath, parent, model ? "psb" : format, token, out var outputs);
        foreach (string warning in result.Warnings ?? []) warnings.Add(relative + "：" + warning);
        if (model)
        {
            if (!Path.GetExtension(asset.Name).Equals(".psb", StringComparison.OrdinalIgnoreCase)) asset.Name += ".psb";
            asset.State = "PSB 原件已核验";
            asset.Category = "PSB 对象";
            foreach (var output in outputs)
            {
                string kind = output.Format == "png" ? "image" : "other";
                var (category, tag) = output.RelativePath switch
                {
                    PsbResources.ModelMetadataFileName => ("索引与元数据", PsbResources.ModelMetadataTag),
                    PsbResources.ViewerModelFileName => ("PSB 对象", PsbResources.ViewerModelTag),
                    PsbResources.PreviewImageFileName => ("静态预览", PsbResources.PreviewImageTag),
                    _ => ("动画纹理", "PSB/EMOTE")
                };
                project.Assets.Add(Derivative(asset, parent, output, kind, category, tag));
            }
            return;
        }

        var first = outputs[0];
        string selected = SafeFiles.Child(parent, first.RelativePath);
        SetPreview(asset, selected, first.Sha256, first.Bytes, "." + first.Format);
        asset.Width = first.Width ?? 0;
        asset.Height = first.Height ?? 0;
        asset.Category = audio ? "其他音频" : "其他图像";
        asset.State = "专用格式已核验并转换";
        foreach (var output in outputs.Skip(1))
            project.Assets.Add(Derivative(asset, parent, output, "image", "其他图像", "专用格式附加帧"));
    }

    private static AssetRecord Derivative(AssetRecord asset, string parent, AgentDecoder.Output output, string kind, string category, string tag)
    {
        string name = asset.Name + ".layers/" + output.RelativePath;
        string raw = SafeFiles.Child(parent, output.RelativePath);
        var child = new AssetRecord
        {
            Id = "derived|" + asset.Id + "|" + output.RelativePath, Name = name, RawPath = raw, Package = asset.Package,
            Kind = kind, Category = category, ParentResource = asset.Name, State = tag, ExternalMediaFormat = output.Format,
            ExternalParentAssetId = asset.Id,
            Width = output.Width ?? 0, Height = output.Height ?? 0, Sha256 = output.Sha256,
            DecodedSize = output.Bytes, StoredSize = output.Bytes, MediaInspected = true
        };
        if (kind == "image") SetPreview(child, raw, output.Sha256, output.Bytes, ".png");
        return child;
    }

    private static void SetPreview(AssetRecord asset, string file, string fingerprint, long bytes, string extension)
    {
        asset.PreviewPath = file;
        asset.PreviewSha256 = fingerprint;
        asset.PreviewByteLength = bytes;
        asset.MediaExtension = extension;
    }

    internal static void Relocate(AssetRecord asset, string from, string to)
    {
        asset.RawPath = Under(asset.RawPath);
        if (asset.PreviewPath.Length > 0) asset.PreviewPath = Under(asset.PreviewPath);
        string Under(string path) => SafeFiles.Child(to, Relative(from, path));
    }

    internal static string? AudioFor(ProjectSession project, AssetRecord asset, CancellationToken token)
    {
        if (asset.Kind != "audio" || asset.Sha256.Length != 64 || asset.Error.Length != 0) return null;
        string path = BrowseProjectIndex.HasConversion(asset) ? asset.PreviewPath : asset.RawPath;
        try
        {
            using var opened = new ScriptAudioProof(project.Root, token).OpenVerifiedPreview(path, asset,
                native: false, requireHash: true, new ScriptAudioProof.PreviewCache(project));
            if (KirikiriMedia.Identify(opened, requireAudioPayload: true) == ".m4a" &&
                !ExternalIsoMedia.Verify(opened, audioOnly: true, token))
                return null;
            return opened.Name;
        }
        catch (Exception error) when (IsInputFailure(error)) { return null; }
    }

    internal static bool IsInputFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or
            FormatException or NotSupportedException or OverflowException or IndexOutOfRangeException;

    internal static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
}
