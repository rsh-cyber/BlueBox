using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed class CoHxComposeSummary
{
    [JsonInclude] public string Status { get; internal set; } = "verified";
    public string Manifest { get; init; } = "co-compose-manifest.jsonl";
    public string Summary { get; init; } = "co-compose-summary.json";
    [JsonInclude] public int ContainerCount { get; internal set; }
    [JsonInclude] public int LayerCount { get; internal set; }
    [JsonInclude] public int ExportedLayerCount { get; internal set; }
    [JsonInclude] public int SkippedLayerCount { get; internal set; }
    [JsonInclude] public int DiffPlanCount { get; internal set; }
    [JsonInclude] public int ComposedCount { get; internal set; }
    [JsonInclude] public int SkippedExistingCount { get; internal set; }
    [JsonInclude] public int UniqueImages { get; internal set; }
    [JsonInclude] public int CrossCatalogReused { get; internal set; }
    [JsonInclude] public string? CatalogSha256 { get; internal set; }
    [JsonInclude] public int UncomposableCount { get; internal set; }
    [JsonInclude] public int NonPimgContainerCount { get; internal set; }
    [JsonInclude] public int DecodeFailed { get; internal set; }
    [JsonInclude] public int RemainingPlans { get; internal set; }
    [JsonInclude] public bool QuotaBlocked { get; internal set; }
    [JsonInclude] public long EstimatedRemainingBytes { get; internal set; }
    [JsonInclude] public int ResolvedAliasCount { get; internal set; }
    public int CompletedPlans => ComposedCount + SkippedExistingCount;
    public bool HasMore => RemainingPlans > 0 && SampleLimited && !QuotaBlocked;
    public bool CanResume => HasMore && Status is "verified" or "partial";
    public string? QuotaHint => QuotaBlocked
        ? "本次授权的剩余字节不足以写入下一张成图。已保留通过核验的成果，请停止翻页。扩大预算需要用户在新任务中明确授权。"
        : null;
    [JsonInclude] public int UnresolvedCount { get; internal set; }
    [JsonInclude] public Dictionary<string, int> UnresolvedReasons { get; internal set; } = [];
    [JsonInclude] public bool SampleLimited { get; internal set; }
    [JsonInclude] public long BytesWritten { get; internal set; }
    [JsonInclude] public CoHxCatalogAudit? CatalogAudit { get; internal set; }
    [JsonInclude] public CoHxCatalogPreview? CatalogPreview { get; internal set; }
    public bool SelectionRequired => Status == "ambiguous-catalog";
    public bool PageVerified => CompletedPlans > 0 && Status is "verified" or "partial";
    public bool QueueComplete => PageVerified && RemainingPlans == 0 && !SampleLimited && !QuotaBlocked;
}

// Latest page per selected pair. RemainingPlans describes the last selected catalog, not
// a sum of overlapping queues. UniqueImages and CrossCatalogReused count physical files once.
public sealed record CoCgCoverage(int UniqueImages, int CrossCatalogReused, int RemainingPlans,
    CoCgCatalogCoverage[] Catalogs)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResumeCatalogSha256 { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? EstimatedRemainingBytes { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CoHxCatalogPreview? PendingSelection { get; init; }
}
public sealed record CoCgCatalogCoverage(string CatalogSha256, string? DiffMapPath, string? DiffMapPackage,
    string? CgListPath, string? CgListPackage, int ReusedImages, int RemainingPlans)
{
    public string? DiffMapSha256 { get; init; }
    public string? CgListSha256 { get; init; }
    public bool SingleOnly { get; init; }
}

public sealed record CoHxCatalogCandidate(string Kind, string Archive, string RelativePath, string Sha256,
    string Encoding, int RowCount, int EntryCount, bool VersionConflict)
{
    public string LanguageHint => "未标注语言，编码不能证明语言";
}
public sealed record CoHxCatalogPair(string Archive, string CgListPath, string DiffMapPath, int MatchedTags);
public sealed record CoHxCatalogPreview(CoHxCatalogCandidate[] Candidates, CoHxCatalogPair[] RecommendedPairs,
    bool VersionConflict, bool Truncated, int RejectedCount)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CoHxCatalogPair[]? SharedMapPairs { get; init; }
    public string? ConflictReason => VersionConflict || Candidates.GroupBy(c => c.Kind).Any(g => g.Count() > 1)
        ? "同类目录有多个来源。请向用户说明来源和覆盖，确认后指定 cgListPath 和 diffMapPath。同包配对与共用差分表均只作候选。暂缓可先建库，稍后在项目页选源。"
        : Truncated || RejectedCount > 0 ? "目录预览不完整，请核验来源后显式指定对应路径。" : null;

    public IEnumerable<CoHxCatalogPair> Choices() => RecommendedPairs.Concat(SharedMapPairs ?? []);
}

internal sealed record CoPimgLimits(long MinFreeBytes = 256L << 20, Func<long>? Available = null, Action? Writing = null,
    Action<long, TimeSpan>? ContainerVerified = null);

internal sealed record CoPimgOutput(string Kind, string Source, int LayerId, string RelativePath, long Bytes,
    string FileSha256, PimgProof? Proof = null, bool Collision = false, bool Repaired = false)
{
    public string? CatalogTag { get; init; }
    public string? PlanId { get; init; }
    public string? ContainerSha256 { get; init; }
    public string? CatalogSha256 { get; init; }
    // Omit absent fields so legacy authenticated checkpoints retain their canonical digest.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SelectionSha256 { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool CrossCatalogReused { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool ExplicitBaseVerified { get; init; }
    public int[] StackLayerIds { get; init; } = [];
    public string[] StackLayerNames { get; init; } = [];
}

internal sealed record CoPimgEntry(CoHxReceipt Receipt, PimgContainer Container, FileStream Input);
