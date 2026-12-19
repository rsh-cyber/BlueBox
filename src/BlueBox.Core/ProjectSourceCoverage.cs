using System.Text.Json.Serialization;

namespace BlueBox.Core;

// SourceBinding is an external claim bound to bytes observed at a relative source path.
// It is independent of browse categories and of the media verifier's result.
public sealed record ExternalPackageBinding(string Source, string SourceSha256, string Kind, string? Tool)
{
    // Optional claimed interval in the source file. Bounds are checked at ingest.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? SourceOffset { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? SourceLength { get; init; }
}

// Per-file observations. A single source member or interval can produce multiple assets.
public sealed record ExternalReviewCounts(int Files, int MediaFiles, int DistinctMediaHashes, int TextFiles, int BinaryScripts,
    int ReferenceLists, int FrameDescriptions, int DeclaredTextScripts, int RangeVerified, int RangeConflicted, int Images,
    int PixelsMatched, int PixelsConflicted, int ImageCandidates, int LayoutConflicted, int Conflicts, int PlaneFiles)
{
    public int SchemaVersion => 2;
    public int PixelsUnchecked => Images - PixelsMatched - PixelsConflicted;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExternalMediaCounts? MediaEvidence { get; init; }

    internal static bool MediaPassed(AssetRecord asset) =>
        asset.Kind is "image" or "audio" or "video" && asset.Error.Length == 0 &&
        asset.ExternalMediaFormat is not (null or "unverified") && asset.State != IntakeFormatSummary.Deferred;

    internal static ExternalReviewCounts Measure(IEnumerable<AssetRecord> assets)
    {
        int files = 0, media = 0, text = 0, binary = 0, lists = 0, frames = 0, scripts = 0,
            verified = 0, failed = 0, images = 0, matched = 0, mismatch = 0, candidates = 0, badLayout = 0, conflicts = 0, planes = 0;
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var framesReview = new ExternalFrameEvidence();
        foreach (var asset in assets)
        {
            files++;
            var review = asset.ExternalReview;
            if (review?.HasConflict == true) conflicts++;
            if (review?.RangeStatus == "match") verified++;
            if (review?.RangeStatus == "mismatch") failed++;
            if (asset.ExternalMediaFormat == "script-text" && asset.Error.Length == 0)
            {
                text++;
                if (review?.TextRole == "reference-list") lists++;
                if (review?.TextRole == "frame-description") frames++;
                if (review?.TextRole == "script") scripts++;
            }
            if (asset.ExternalMediaFormat == "script-binary" && asset.Error.Length == 0) binary++;
            if (!MediaPassed(asset)) continue;
            media++;
            if (asset.Sha256 is { Length: 64 }) hashes.Add(asset.Sha256);
            if (asset.Kind != "image") continue;
            images++;
            framesReview.Add(asset, review);
            if (review?.PixelStatus == "match") matched++;
            else if (review?.PixelStatus is "dimension-mismatch" or "mismatch") mismatch++;
            else if (review?.LayoutStatus == "candidate") candidates++;
            if (review?.LayoutStatus == "conflict") badLayout++;
            if (review?.Image?.PlaneRole is "alpha" or "mask") planes++;
        }
        return new(files, media, hashes.Count, text, binary, lists, frames, scripts, verified, failed, images, matched,
            mismatch, candidates, badLayout, conflicts + framesReview.AdditionalConflicts, planes) { MediaEvidence = framesReview.Summarize() };
    }

    public string Describe() =>
        $"媒体格式通过 {MediaFiles:N0} 项（内容去重 {DistinctMediaHashes:N0}） · 文本 {TextFiles:N0} 项（引用清单 {ReferenceLists:N0}、帧描述 {FrameDescriptions:N0}） · 二进制脚本 {BinaryScripts:N0} 项" +
        $" · 原样区段一致 {RangeVerified:N0}，不符 {RangeConflicted:N0} · 图像像素一致 {PixelsMatched:N0}/{Images:N0}，不符 {PixelsConflicted:N0}，待核 {PixelsUnchecked:N0}" +
        (MediaEvidence is not { } media ? "" :
            $" · 仅透明度差异 {media.AlphaOnly:N0}，仅颜色差异 {media.ColorOnly:N0}，两项差异 {media.ColorAndAlpha:N0}，尺寸不同 {media.SizeMismatch:N0}" +
            (media.FrameGroups == 0 ? "" :
                $" · 已分组 {media.FrameGroups:N0} 组，已导出 {media.ExportedFrames:N0} 帧，对照 {media.ComparedFrames:N0} 帧，缺帧 {media.MissingFrames:N0}，组冲突 {media.ConflictingGroups:N0}")) +
        (Conflicts == 0 ? "" : $" · {Conflicts:N0} 项证据冲突，请修订或缩小提案范围");
}

public sealed record ExternalIntakeQuality(int MediaFiles, int DistinctMediaHashes, int Images, int Audio,
    int SourceRanges, int DerivedAssets, string[] Warnings)
{
    public ExternalReviewCounts? Review { get; init; }
    public int SchemaVersion => Review?.SchemaVersion ?? 1;
    public int? TextFiles => Review?.TextFiles;
    public int? RangeVerified => Review?.RangeVerified;
    public int? RangeConflicted => Review?.RangeConflicted;
    public int? PixelsMatched => Review?.PixelsMatched;
    public int? PixelsConflicted => Review?.PixelsConflicted;
    public int? ReferenceLists => Review?.ReferenceLists;
    public int? FrameDescriptions => Review?.FrameDescriptions;
    public int? BinaryScripts => Review?.BinaryScripts;
    public int? ImageCandidates => Review?.ImageCandidates;
    public int? ConfirmedMembers => null; // sourceKind alone is only an external claim
    public int? DialogueLines { get; init; }
    public int? VoiceLinks { get; init; }
    public int? VerifiedVoiceBindings { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IntakeFormatSummary? Formats { get; init; }

    internal static IEnumerable<string> SourceWarnings(bool baseline, bool tool, int unmapped)
    {
        if (!baseline) yield return "缺少原生基线，原生覆盖未知。请填写同一游戏的 nativeBaselineProject。";
        if (!tool) yield return "来源工具未记录，请填写 provenance.tool。";
        if (unmapped > 0) yield return $"{unmapped} 项缺少来源，请逐项填写 assetHints 的 sourcePackage 和 sourceKind。仅知来源区段时用 derived，成员未核。";
    }

    internal static ExternalIntakeQuality Measure(List<AssetRecord> assets, bool baseline, bool tool, int unmapped)
    {
        var review = ExternalReviewCounts.Measure(assets);
        int images = review.Images;
        int audio = assets.Count(a => a.Kind == "audio" && ExternalReviewCounts.MediaPassed(a));
        int derived = assets.Count(a => a.SourceBinding?.Kind == "derived");
        var warnings = SourceWarnings(baseline, tool, unmapped).ToList();
        warnings.Add("本批文件核验不衡量整作覆盖，请另核完整目录及剧本验收结果。");
        if (derived > 0) warnings.Add($"{derived} 项派生产物的原始成员身份未核。");
        if (images > 0) warnings.Add("图像可读性不能证明颜色、透明度和 CG 完整性，请用独立样本对照。");
        if (audio > 0) warnings.Add("音频可读性不能证明语音与台词对应，请另核脚本关联。");
        if (review.ImageCandidates > 0) warnings.Add($"{review.ImageCandidates:N0} 张图像布局待核，不能仅凭步长或行相关性确认。");
        if (review.PlaneFiles > 0) warnings.Add($"{review.PlaneFiles:N0} 个透明度或蒙版平面，需核对主图和图层合成。");
        if (review.MediaEvidence is { } media)
        {
            if (media.AlphaOnly > 0) warnings.Add($"{media.AlphaOnly:N0} 张图仅透明度不同。请分开复核色键、独立透明度平面和背景合成。");
            if (media.MissingFrames > 0) warnings.Add($"按帧组声明尚缺 {media.MissingFrames:N0} 帧，不含声明冲突的组。");
            if (media.ConflictingGroups > 0) warnings.Add($"{media.ConflictingGroups:N0} 个帧组的总数冲突或帧号重复，已排除在声明总数与缺帧统计之外。");
        }
        if (review.Conflicts > 0) warnings.Add($"{review.Conflicts:N0} 项证据冲突，请核对原样区段、图像布局和参照来源。");
        return new(review.MediaFiles, review.DistinctMediaHashes, images, audio,
            assets.Count(a => a.SourceBinding is { SourceOffset: >= 0, SourceLength: > 0 }), derived, warnings.ToArray())
            { Review = review };
    }
}

public sealed record NativePackageResult(string Source, string Role, bool DirectoryRead, long DirectoryEntries, long Exported,
    string? Reader = null, ArchiveDiagnostic[]? Diagnostics = null, PriorReaderEvidence? PriorOfficial = null);
public sealed record OutsideCoverageSource(string Source, int Assets);
public sealed record NativeCoverageEvidence(string ProjectId, ExtractionSource? Reader, CoverageSummary Summary,
    int ProjectAssets, long CoveredExports, int OutsideCoverageAssets, NativePackageResult[] Packages,
    OutsideCoverageSource[] OutsideSources)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DiagnosticOnly => Reader?.Operation == "diagnostic-attempt" && Packages is { Length: 0 };
}
public sealed record ExternalPackageResult(string Source, string SourceSha256, int Members, int Derivatives,
    int MediaVerified, string[] ReportedTools)
{
    public ExternalReviewCounts? Review { get; init; }
    public int SchemaVersion => Review?.SchemaVersion ?? 1;
    public int? TextFiles => Review?.TextFiles;
    public int? RangeVerified => Review?.RangeVerified;
    public int? RangeConflicted => Review?.RangeConflicted;
    public int? PixelsMatched => Review?.PixelsMatched;
    public int? PixelsConflicted => Review?.PixelsConflicted;
}

public sealed record ProjectPackageResult(string Source, NativePackageResult? Native, ExternalPackageResult[] External);

public sealed record ProjectSourceCoverage(int ProjectAssets, NativeCoverageEvidence? Native,
    ExternalPackageResult[] ExternalPackages, int UnmappedExternalAssets, bool HasExternalInput)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExternalIntakeQuality? Quality { get; init; }

    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static string Key(string path) => path.Replace('\\', '/');

    // Join by the explicitly recorded relative package path. Separate source hashes remain separate revisions.
    public ProjectPackageResult[] Packages
    {
        get
        {
            var native = (Native?.Packages ?? []).ToLookup(p => p.Source, Names);
            var external = ExternalPackages.ToLookup(p => p.Source, Names);
            return native.Select(p => p.Key).Union(external.Select(p => p.Key), Names).Order(Names)
                .SelectMany(source => native[source].DefaultIfEmpty().Select(row =>
                    new ProjectPackageResult(source, row, external[source].ToArray()))).ToArray();
        }
    }

    public string Description
    {
        get
        {
            var parts = new List<string>();
            if (Native is { DiagnosticOnly: true }) parts.Add("原生尝试零产物，未记录逐包清单，覆盖未知");
            else if (Native is {} n)
            {
                parts.Add(n.Summary.Description);
                parts.Add($"原生覆盖表导出 {n.CoveredExports:N0} 项，原生项目登记 {n.ProjectAssets:N0} 项（覆盖表外 {n.OutsideCoverageAssets:N0} 项）");
            }
            else parts.Add("原生逐包覆盖未记录");
            if (HasExternalInput)
            {
                parts.Add(ExternalPackages.Length == 0 ? "外部逐包来源未记录" :
                    $"外部来源 {ExternalPackages.Length:N0} 个，成员 {ExternalPackages.Sum(p => p.Members):N0} 项，派生 {ExternalPackages.Sum(p => p.Derivatives):N0} 项");
                if (Quality?.Review is { } review)
                {
                    parts.Add(review.Describe());
                    parts.Add($"台词 {Quality.DialogueLines:N0}，语音链接 {Quality.VoiceLinks:N0}，经剧本核对的关联 {Quality.VerifiedVoiceBindings?.ToString("N0") ?? "待核"}。外部成员身份与整作覆盖待核");
                }
                if (UnmappedExternalAssets > 0) parts.Add($"外部来源未登记 {UnmappedExternalAssets:N0} 项");
            }
            parts.Add($"当前项目登记 {ProjectAssets:N0} 项");
            return string.Join(" · ", parts);
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public object NativeSummary => Native is { DiagnosticOnly: false } n ? (object)n.Summary :
        new { state = "unrecorded", description = "原生逐包覆盖未记录" };

    public static ProjectSourceCoverage From(ProjectSession project)
    {
        bool ingest = project.Document.CoExtraction?.Origin == "ingest";
        var native = ingest ? project.Document.CoExtraction?.NativeBaseline : CaptureNative(project);
        var external = project.Assets.Where(a => ingest || a.ExternalMediaFormat != null || a.SourceBinding != null).ToList();
        var packages = external.Where(a => a.SourceBinding != null)
            .GroupBy(a => (Key(a.SourceBinding!.Source).ToUpperInvariant(), a.SourceBinding.SourceSha256))
            .Select(group =>
            {
                var binding = group.First().SourceBinding!;
                var review = ExternalReviewCounts.Measure(group);
                return new ExternalPackageResult(binding.Source, binding.SourceSha256,
                    group.Count(a => a.SourceBinding!.Kind == "member"), group.Count(a => a.SourceBinding!.Kind == "derived"),
                    review.MediaFiles, group.Select(a => a.SourceBinding!.Tool).OfType<string>().Distinct(Names).Order(Names).ToArray())
                    { Review = review };
            }).OrderBy(p => p.Source, Names).ThenBy(p => p.SourceSha256, StringComparer.Ordinal).ToArray();
        int unmapped = external.Count(a => a.SourceBinding == null);
        bool tool = !string.IsNullOrWhiteSpace(project.Document.CoExtraction?.Provenance?.Tool) ||
            (external.Count > 0 && external.All(a => !string.IsNullOrWhiteSpace(a.SourceBinding?.Tool)));
        return new(project.Assets.Count, native, packages, unmapped, ingest || external.Count > 0)
        {
            Quality = ingest || external.Count > 0 ? ExternalIntakeQuality.Measure(external, native != null, tool, unmapped) with
            {
                Formats = IntakeFormatSummary.Measure(project.Root, external),
                DialogueLines = project.Lines.Count,
                VoiceLinks = project.Lines.Count(line => line.VoicePaths.Count > 0),
                VerifiedVoiceBindings = project.Document.CoExtraction?.ScriptAcceptance?.VerifiedVoiceBindings
            } : null
        };
    }

    private static NativeCoverageEvidence? CaptureNative(ProjectSession project)
    {
        var doc = project.Document;
        if (doc.PackageCoverage.Count == 0 || doc.Imported) return null;
        var rows = doc.PackageCoverage.Where(p => !p.Temporary).Select(p =>
            new NativePackageResult(Key(p.Source), p.SourceRole, p.DirectoryReadable, p.DirectoryEntries, p.Exported,
                p.Format, ArchiveDiagnostic.ForRow(p), p.PriorOfficial)).ToArray();
        var paths = rows.Select(r => r.Source).ToHashSet(Names);
        var native = project.Assets.Where(asset => asset.ExternalMediaFormat == null && asset.SourceBinding == null).ToList();
        var outside = native.Where(a => !paths.Contains(Key(a.Package))).GroupBy(a => Key(a.Package), Names)
            .Select(g => new OutsideCoverageSource(g.Key, g.Count())).OrderBy(s => s.Source, Names).ToArray();
        return new(doc.ProjectId, doc.ExtractionSource, CoverageSummary.From(doc), native.Count, rows.Sum(r => r.Exported),
            outside.Sum(g => g.Assets), rows, outside);
    }

    internal static NativeCoverageEvidence? ReadBaseline(string? baseline, string? sourceRoot, string target, string staged, CancellationToken token)
    {
        if (baseline == null) return null;
        if (sourceRoot == null || !Path.IsPathFullyQualified(baseline))
            throw new InvalidDataException("nativeBaselineProject 需要原始游戏目录和已登记的原生基线项目绝对路径。");
        string folder = AgentPaths.Input(baseline, directory: true);
        AgentPaths.KeepDisjoint(target, folder);
        AgentPaths.KeepDisjoint(staged, folder);
        AgentPaths.KeepDisjoint(sourceRoot, folder);
        string file = AgentPaths.Input(Path.Combine(folder, "bluebox.project.json"), directory: false);
        using var guard = ProjectMutationGate.Enter(folder, token);
        ProjectMutationGate.VerifyNoPendingTransaction(folder);
        var doc = DataJson.Load<ProjectDocument>(file);
        if (doc.SchemaVersion != 1 || doc.Imported || doc.CoExtraction != null || doc.ExtractionSource?.Operation is not ("extract" or "diagnostic-attempt") ||
            !Path.IsPathFullyQualified(doc.SourceRoot) ||
            !Names.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(doc.SourceRoot)), Path.TrimEndingDirectorySeparator(sourceRoot)))
            throw new InvalidDataException("nativeBaselineProject 必须是相同原始游戏目录的原生提取项目。");
        if (BlindRoundPaths.Current is {} round &&
            (!(SafeFiles.Within(folder, round.Work) || SafeFiles.Within(folder, round.Projects)) ||
                doc.ExtractionSource.EarlierSourceUnknown || doc.ExtractionSource.Runs is not { Length: > 0 } runs ||
                runs.Any(r => !r.BlindTest || r.CoreSha256 == null || r.CoreSha256 != ExtractionSource.CurrentRuntime.CoreSha256 ||
                    !Names.Equals(r.CorePath, ExtractionSource.CurrentRuntime.CorePath) ||
                    !Names.Equals(Path.GetDirectoryName(r.EntryPath), Path.GetDirectoryName(ExtractionSource.CurrentRuntime.EntryPath)))))
            throw new InvalidDataException("盲测基线必须位于本轮 work 或 project 内，由本轮测试包入口执行并记录程序指纹。");
        var session = ProjectRepository.Open(folder, token);
        if (CaptureNative(session) is { } evidence) return evidence;
        // Unknown programs can leave only a diagnostic project. Retain the attempt without inventing a directory.
        if (doc.ExtractionSource is { Operation: "diagnostic-attempt", Runs.Length: > 0, EarlierSourceUnknown: false } &&
            doc.HasVerifiedOutput is false && doc.AssetCount == 0 && doc.DialogueCount == 0 &&
            session.Assets.Count == 0 && session.Lines.Count == 0 && doc.PackageCoverage.Count == 0)
            return new(doc.ProjectId, doc.ExtractionSource, CoverageSummary.From(doc), 0, 0, 0, [], []);
        throw new InvalidDataException("nativeBaselineProject 缺少逐包覆盖记录。");
    }
}
