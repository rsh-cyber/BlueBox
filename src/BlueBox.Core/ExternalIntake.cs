namespace BlueBox.Core;

internal static class ExternalIntake
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private const string DefaultPackage = "外部共解";
    private const string UnverifiedFormat = "unverified";
    private const string RetainedState = "外部原件已保留，未通过核验";
    private const string RetainedCategory = "待解码资源";
    private const string PatchFolder = "ai_patch/";
    private sealed record Admitted(ExternalAssetInput Hint, string Relative, AssetRecord Asset);

    // Host virtual names have no directory entry in the private manifest tree.
    // Resolve checks the actual source and its ancestors before each read.
    internal static string LogicalInput(string root, string name) =>
        CoCommitIo.Current?.TryGet(root, name, out _) == true
            ? SafeFiles.Child(root, name) : AgentPaths.SourceMember(root, name, allowAbsolute: false);

    internal static IReadOnlyList<AssetRecord> AddAssets(ProjectSession project, string sourceRoot,
        IReadOnlyList<ExternalAssetInput> files, string? patchId, bool decode, List<string> warnings, CancellationToken token,
        string? bindingRoot = null, string? tool = null, IReadOnlySet<string>? rejectedAudio = null,
        ProjectAssetAliases? aliases = null)
    {
        var packageHashes = new Dictionary<string, (string Hash, long Length)>(Names);
        var io = CoCommitIo.Current;
        string prefix = patchId == null ? "" : PatchFolder + patchId + "/";
        var inputs = new HashSet<string>(Names);
        var plans = files.Select(hint =>
        {
            string path = LogicalInput(sourceRoot, hint.Path);
            string relative = Relative(sourceRoot, path);
            if (!inputs.Add(relative)) throw new ArgumentException("外部资产路径重复：" + hint.Path);
            ExternalAssetEvidence.Validate(sourceRoot, relative, hint.ByteExact, hint.SourceOffset, hint.SourceLength,
                hint.ImageEvidence, hint.TextRole);
            ExternalPackageBinding? binding = null;
            if (hint.SourcePackage != null || hint.SourceKind != null || hint.SourceOffset != null || hint.SourceLength != null)
            {
                if (string.IsNullOrWhiteSpace(bindingRoot) || string.IsNullOrWhiteSpace(hint.SourcePackage) || hint.SourceKind is not ("member" or "derived"))
                    throw new InvalidDataException(hint.Path + "：sourcePackage 和 sourceKind（member / derived）必须成对提供，并绑定原始游戏目录。");
                string packagePath = AgentPaths.SourceMember(bindingRoot, hint.SourcePackage, allowAbsolute: false);
                if (!packageHashes.TryGetValue(packagePath, out var package))
                {
                    token.ThrowIfCancellationRequested();
                    using var packageFile = File.OpenRead(AgentPaths.Input(packagePath, directory: false));
                    package = (SafeFiles.HashStream(packageFile, token), packageFile.Length);
                    packageHashes.Add(packagePath, package);
                }
                if (hint.SourceOffset != null || hint.SourceLength != null)
                {
                    if (hint.SourceOffset is not long offset || hint.SourceLength is not long length ||
                        offset < 0 || length <= 0 || offset > package.Length - length)
                        throw new InvalidDataException(hint.Path + "：来源区段超出原始文件。");
                }
                binding = new(Relative(bindingRoot, packagePath), package.Hash, hint.SourceKind, tool)
                    { SourceOffset = hint.SourceOffset, SourceLength = hint.SourceLength };
            }
            return (Hint: hint, Path: path, Relative: relative, Binding: binding);
        }).ToArray();
        var admitted = new List<Admitted>();
        var previews = new List<AssetRecord>();
        foreach (var plan in plans)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                (long Bytes, string Sha256) proof = default;
                bool mapped = io != null && io.TryGet(sourceRoot, plan.Relative, out proof);
                if (!mapped) ProjectOrganizer.CheckPath(sourceRoot, plan.Path);
                string input = mapped ? io!.Resolve(sourceRoot, plan.Relative) : plan.Path;
                using var source = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (ExternalMediaProbe.IsExecutable(source, plan.Relative))
                {
                    if (io != null) throw new InvalidDataException("预检后资产变为可执行文件。");
                    warnings.Add(plan.Relative + ExternalMediaProbe.ExecutableWarning);
                    continue;
                }
                string rawPath = SafeFiles.Child(project.Root, "资源/" + prefix + plan.Relative);
                ProjectOrganizer.CheckPath(project.Root, rawPath);
                if (mapped && source.Length != proof.Bytes) throw new InvalidDataException("暂存资产长度发生变化。");
                string digest = io == null ? SafeFiles.CopyRange(plan.Path, 0, source.Length, rawPath, token)
                    : SafeFiles.CopyNewIntakeFile(source, rawPath, io, aliases, token);
                if (mapped && !Names.Equals(digest, proof.Sha256)) throw new InvalidDataException("暂存资产 SHA-256 不符。");
                var record = new AssetRecord
                {
                    Id = prefix + plan.Relative, Name = plan.Relative, OriginalName = plan.Relative, RawPath = rawPath,
                    StoredSize = source.Length, DecodedSize = source.Length, Sha256 = digest,
                    Package = DefaultPackage, ExternalMediaFormat = UnverifiedFormat, MediaInspected = true, SourceBinding = plan.Binding
                };
                project.Assets.Add(record);
                admitted.Add(new(plan.Hint, plan.Relative, record));
                io?.Accepted();
            }
            catch (Exception error) when (io == null && IsInputWarning(error))
            {
                warnings.Add(plan.Relative + "：" + error.Message);
            }
        }

        io?.Phase("media-probe", admitted.Count);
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
                // A successful header probe cannot override a failed full decode of these exact bytes.
                if (rejectedAudio?.Contains(asset.Sha256) == true)
                {
                    asset.Package = package;
                    asset.Kind = "audio";
                    asset.Category = RetainedCategory;
                    asset.State = RetainedState;
                    asset.Error = "audio-decode-failed：严格音频解码失败，仅保留原件。";
                    warnings.Add(entry.Relative + "：" + asset.Error);
                    continue;
                }
                ExternalMediaProbe.Media media;
                using (var stream = File.OpenRead(asset.RawPath))
                    media = ExternalMediaProbe.Inspect(stream, entry.Relative, asset.Sha256, token);
                (asset.ExternalMediaFormat, asset.Kind, asset.Category, asset.Width, asset.Height) =
                    (media.Format, media.Kind, media.Category, media.Width, media.Height);
                asset.State = media.Format switch
                {
                    "wmv" or "asf" => "ASF/WMV 视频流结构已核验，原件已保留，尚未转码为 MP4",
                    "pbd" when media.Category == "PBD 立绘表" => "PBD 立绘表已核验，按表名与图层 ID 匹配，未唯一命中项待核",
                    _ => "外部资源已核验"
                };
                asset.MediaExtension = media.Extension ?? "";
                if (asset.ContentVerified == false)
                {
                    asset.Package = asset.SourceBinding?.Source ?? package;
                    asset.State = asset.Category + "已识别结构，内容未核验。原件已保留。";
                    continue;
                }
                if (IntakeFormatSummary.IsOriginalVideo(asset)) package = asset.SourceBinding?.Source ?? package;
                if (media.Playable)
                {
                    var selected = asset.RawPath;
                    if (!Path.GetExtension(asset.RawPath).Equals(media.Extension, StringComparison.OrdinalIgnoreCase))
                    {
                        string area = asset.Kind == "image" ? "PNG/" : "资源/";
                        selected = SafeFiles.Child(project.Root, area + prefix + "已核验媒体/" + entry.Relative + media.Extension);
                        ProjectOrganizer.CheckPath(project.Root, selected);
                        if (aliases?.TryCreate(project.Root, asset.RawPath, selected, asset.Sha256, token) != true
                            && !Names.Equals(SafeFiles.CopyRange(asset.RawPath, 0, asset.DecodedSize, selected, token), asset.Sha256))
                            throw new InvalidDataException("媒体复制后的 SHA-256 不符。");
                    }
                    SetPreview(asset, selected, asset.Sha256, asset.DecodedSize, media.Extension!);
                    if (asset.Kind == "video")
                    {
                        asset.VideoMp4 = Relative(project.Root, selected);
                        asset.VideoSha256 = asset.Sha256;
                    }
                }
                else if (media.Format == "tlg" && io?.HostPreviews == true &&
                    asset.SourceBinding?.Kind == "member" && io.TryGet(sourceRoot, entry.Relative, out _))
                    previews.Add(asset);
                else if (media.RequiresDecode && decode)
                {
                    asset.Package = package;
                    Decode(project, asset, entry.Relative, prefix, media.Format, warnings, token);
                }
                else if (media.RequiresDecode)
                {
                    asset.Package = package;
                    asset.State = IntakeFormatSummary.Deferred;
                    continue;
                }
                asset.Package = package;
                ApplyHint(entry, warnings);
            }
            catch (Exception error) when (IsInputWarning(error))
            {
                if (io?.HostPreviews == true && asset.SourceBinding?.Kind == "member" &&
                    entry.Relative.EndsWith(".tlg", StringComparison.OrdinalIgnoreCase) &&
                    io.TryGet(sourceRoot, entry.Relative, out _))
                {
                    asset.ExternalMediaFormat = "tlg";
                    asset.Package = package;
                    asset.Kind = "image";
                    previews.Add(asset);
                    continue;
                }
                asset.ExternalMediaFormat = UnverifiedFormat;
                asset.Package = DefaultPackage;
                asset.Kind = "other";
                asset.Category = RetainedCategory;
                asset.State = RetainedState;
                asset.Error = error.Message;
                asset.PreviewPath = "";
                asset.VideoMp4 = "";
                warnings.Add(entry.Relative + "：" + error.Message);
            }
            finally { if (!token.IsCancellationRequested) io?.Advance(); }
        }
        if (previews.Count > 0)
        {
            io!.Phase("tlg-preview", previews.Count);
            foreach (var a in previews)
            {
                HostTlgPreviews.Write(project, a, io, aliases, token);
                io.Advance();
            }
            foreach (var group in previews.Where(a => a.Error.Length != 0).GroupBy(a => (a.Package, a.Error)))
                warnings.Add($"{group.Key.Package} · TLG 仅保留原件 {group.Count()} 张 · {group.Key.Error}");
        }
        // A failed content comparison does not invalidate a readable file or discard partial work.
        foreach (var entry in admitted)
        {
            var asset = entry.Asset;
            if (asset.Error.Length > 0) continue;
            var hint = entry.Hint;
            if (hint.ImageEvidence?.ReferencePath != null && bindingRoot != null)
                AgentPaths.KeepDisjoint(sourceRoot, bindingRoot);
            asset.ExternalReview = ExternalAssetEvidence.Measure(asset, bindingRoot, hint.ByteExact,
                hint.ImageEvidence, hint.TextRole, token);
            if (asset.ExternalReview?.HasConflict == true)
                warnings.Add(entry.Relative + " 的来源区段、图像布局或像素证据存在冲突，需修订或缩小提案范围。");
        }
        var assets = admitted.Select(row => row.Asset).ToArray();
        foreach (var group in IntakeFormatSummary.Group(assets, deferred: true))
            warnings.Add($"{group.Package} · {group.Format} · {group.Count:N0} 项 · {group.Description}");
        return assets;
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
            ExternalParentAssetId = asset.Id, SourceBinding = asset.SourceBinding is {} source ? source with { Kind = "derived" } : null,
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

    internal static string? AudioFor(ProjectSession project, AssetRecord asset, CancellationToken token,
        DiagnosticTimings? metrics = null, bool diagnosis = false)
    {
        if (asset.Kind != "audio" || asset.Sha256.Length != 64 || asset.Error.Length != 0) return null;
        string path = BrowseProjectIndex.HasConversion(asset) ? asset.PreviewPath : asset.RawPath;
        try
        {
            using var opened = new ScriptAudioProof(project.Root, token, metrics).OpenVerifiedPreview(path, asset,
                native: false, requireHash: true, new ScriptAudioProof.PreviewCache(project), combineAudioHash: diagnosis);
            if (KirikiriMedia.Identify(opened, requireAudioPayload: true) == ".m4a" &&
                !ExternalIsoMedia.Verify(opened, audioOnly: true, token))
                return null;
            return opened.Name;
        }
        catch (Exception error) when (IsInputWarning(error)) { return null; }
    }

    internal static bool IsInputWarning(Exception error) => IsInputFailure(error) && !SafeFiles.FatalIntakeIo(error);

    internal static bool IsInputFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or
            FormatException or NotSupportedException or OverflowException or IndexOutOfRangeException;

    internal static bool IsRetainedOriginal(AssetRecord asset) =>
        asset is { ExternalMediaFormat: UnverifiedFormat, State: RetainedState, Category: RetainedCategory, Package: DefaultPackage,
            Kind: "other", Error: ExternalMediaProbe.UnsupportedFormat, MediaInspected: true, ExternalParentAssetId: null,
            ArchiveMember: null, PreviewPath: "", PreviewSha256: "", PreviewByteLength: 0, VideoMp4: "", VideoSha256: "",
            Width: 0, Height: 0, DecodedSize: > 0 } && asset.StoredSize == asset.DecodedSize && asset.OriginalName == asset.Name &&
        (asset.Id == asset.Name || PatchIdOf(asset.Id) is { } patchId && asset.Id == PatchFolder + patchId + "/" + asset.Name);

    internal static string? PatchIdOf(string id)
    {
        const int IdLength = 32;
        int end = PatchFolder.Length + IdLength;
        return id.Length > end && id[end] == '/' && id.StartsWith(PatchFolder, StringComparison.OrdinalIgnoreCase)
            ? id[PatchFolder.Length..end] : null;
    }

    internal static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
}
