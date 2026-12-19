using System.Text.Json.Serialization;

namespace BlueBox.Core;

public record LocalEngineProposal
{
    public string Name { get; init; } = "";
    public string EngineId { get; init; } = "";
    public string? LineageId { get; init; }
    public string ExecutionKind { get; init; } = "";
    public string[] Extensions { get; init; } = [];
    public int MagicOffset { get; init; }
    public string? MagicHex { get; init; }
    public string? MagicAnchor { get; init; }
    public string[] CompanionHints { get; init; } = [];
    public string Summary { get; init; } = "";
    public string AlgorithmNotes { get; init; } = "";
    public LocalEngineReaderRoute? ReaderRoute { get; init; }
    public DeclarativeArchiveSpec? DeclarativeSpec { get; init; }
    public string? BoundSnapshotId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? EvidenceAssetIds { get; init; }
}

public sealed record LocalEngineVerification(bool SourceVerified, int ValidAssets, int ValidDialogue,
    int OutputCount, double ValidRate, int NetAddedAssets, int NetAddedDialogue, bool IndependentlyReproduced)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SourceMappedAssets { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExternalReviewCounts? Quality { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int RetainedOriginals { get; init; }
}

public sealed record LocalEngineSampleProof(string SourcePackageSha256, string SourcePackageExtension,
    long SourceSampleSize, string BoundProjectId, int Revision, DateTimeOffset ConfirmedUtc);

public sealed record LocalEnginePredecessor(string Id, int Revision);

public sealed record LocalEngineRecord : LocalEngineProposal
{
    public LocalEngineRecord() { }
    internal LocalEngineRecord(LocalEngineProposal proposal) : base(proposal) { }

    public string Id { get; init; } = "";
    public int SchemaVersion { get; init; } = 1;
    public string SourcePackagePath { get; init; } = "";
    public string SourcePackageExtension { get; init; } = "";
    public string SourcePackageSha256 { get; init; } = "";
    public long SourceSampleSize { get; init; }
    public string SourceHeaderHex { get; init; } = "";
    public string BoundProjectPath { get; init; } = "";
    public string BoundSourceRoot { get; init; } = "";
    public string BoundProjectId { get; init; } = "";
    public string? BoundSnapshotSha256 { get; init; }
    public string EvidenceSha256 { get; init; } = "";
    public LocalEngineVerification Verification { get; init; } = new(false, 0, 0, 0, 0, 0, 0, false);
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset? ConfirmedUtc { get; init; }
    public int Revision { get; init; } = 1;
    public string? SupersedesId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LocalEnginePredecessor? RetainedPredecessor { get; init; }
    public List<LocalEngineSampleProof>? VerifiedSamples { get; init; }
    public string? ConfirmSeal { get; init; }

    public string VerificationSummary()
    {
        var v = Verification;
        int valid = v.ValidAssets + v.ValidDialogue;
        string scope = EvidenceAssetIds is { } ids ? $"指定证据 {ids.Length:N0} 项" : "整批项目证据";
        string mapping = v.SourceMappedAssets is int count ? $"映射至本源文件 {count:N0}/{v.ValidAssets:N0} 项资产" : "旧记录未统计来源映射";
        string retained = v.RetainedOriginals == 0 ? "" : $" · 另有 {v.RetainedOriginals:N0} 项原件待解码，未计入分母";
        string replay = v.IndependentlyReproduced ? "已独立复现" : "AI 配方建议，独立复现待验";
        return $"{scope} · 有效资产 {v.ValidAssets:N0} · 有效台词 {v.ValidDialogue:N0} · {mapping}\n" +
            $"本批产物基础检查通过率 {valid:N0}/{v.OutputCount:N0}（{v.ValidRate:P1}） · 未通过 {v.OutputCount - valid:N0} 项{retained} · 整作覆盖未知\n" +
            (v.Quality == null ? "历史口径，媒体格式及像素一致性未知" : v.Quality.Describe()) +
            $" · 完整目录与语音对应待核 · {replay}";
    }
}

public sealed record LocalEngineInventory(IReadOnlyList<LocalEngineRecord> Pending, IReadOnlyList<LocalEngineRecord> Confirmed)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
