using System.Text.Json.Serialization;

namespace BlueBox.Core;

// Budget is charged only after a verified member is atomically published. Skips are checks, not writes.
public class CoHxCounts
{
    [JsonInclude] public int ExtractedCount { get; internal set; }
    [JsonInclude] public int SkippedExistingCount { get; internal set; }
    [JsonInclude] public int FailedCount { get; internal set; }
    [JsonInclude] public int UnresolvedCount { get; internal set; }
    [JsonInclude] public long BytesWritten { get; internal set; }
    [JsonInclude] public Dictionary<string, int> StatusCounts { get; internal set; } = [];
    [JsonInclude] public Dictionary<string, int> NameSources { get; internal set; } = [];
    [JsonInclude] public Dictionary<string, int> MagicCounts { get; internal set; } = [];
    public int UnknownFormatRetainedCount => MagicCounts.GetValueOrDefault("unknown");
    public int RejectedChecksumCount => StatusCounts.GetValueOrDefault("adler-mismatch");

    internal void Count(string status, long bytes = 0, string source = "", string magic = "")
    {
        StatusCounts[status] = StatusCounts.GetValueOrDefault(status) + 1;
        switch (status)
        {
            case "verified": ExtractedCount++; BytesWritten += bytes; break;
            case "skipped-existing": SkippedExistingCount++; break;
            case "unresolved-mapping": UnresolvedCount++; return;
            default: FailedCount++; return;
        }
        NameSources[source] = NameSources.GetValueOrDefault(source) + 1;
        MagicCounts[magic] = MagicCounts.GetValueOrDefault(magic) + 1;
    }
}

public sealed class CoHxPackageSummary : CoHxCounts
{
    public string Archive { get; init; } = "";
    public string ArchiveSha256 { get; init; } = "";
    [JsonInclude] public int OuterEntryCount { get; internal set; }
    [JsonInclude] public int ProtectedCount { get; internal set; }
    [JsonInclude] public int PlainCount { get; internal set; }
    [JsonInclude] public int MappedCount { get; internal set; }
    [JsonInclude] public int BootstrapSkippedCount { get; internal set; }
    public int TargetCount => OuterEntryCount - BootstrapSkippedCount;
    [JsonInclude] public int AuthenticatedRecords { get; internal set; }
    [JsonInclude] public string ChecksumSource { get; internal set; } = "";
    [JsonInclude] public Dictionary<string, int> CandidateFileHits { get; internal set; } = [];
    [JsonInclude] public Dictionary<string, int> CandidatePairHits { get; internal set; } = [];
    // Keep precise locations local. Neither the worker profile nor a large list of members belongs on the wire.
    internal List<(int Index, string FileHash, string DomainHash, string? Path)> CandidateLocations { get; } = [];
    internal CoVoiceMatch[] VoiceMatches { get; set; } = [];
    [JsonInclude] public int VoiceMatchCount { get; internal set; }
}

public sealed class CoHxExtractSummary : CoHxCounts
{
    [JsonInclude] public string RequestedScope { get; internal set; } = "";
    [JsonInclude] public string EffectiveScope { get; internal set; } = "";
    public int PackageTargetCount => Packages.Sum(p => p.TargetCount);
    [JsonInclude] public int ReferencedStemCount { get; internal set; }
    public bool ReferencedStemCountKnown => EffectiveScope == "targeted-voices" || ReferencedStemCount > 0;
    [JsonInclude] public int UnselectedMemberCount { get; internal set; }
    [JsonInclude] public int RemainingMembers { get; internal set; }
    public bool HasMoreMembers => RemainingMembers > 0;
    [JsonInclude] public bool FastReturn { get; internal set; }
    public string Guidance => Status switch
    {
        "budget-exceeded" or "disk-space-low" => "已停止本页。保留已验成果，请先核对剩余文件、字节预算与磁盘空间。",
        "no-verified-script" => "尚无已核验剧本，请先提取剧本，再按引用定向提取。",
        not "verified" => "请检查失败原因及按包明细，勿将未完成的提取视为全包齐备。",
        _ when EffectiveScope == "targeted-voices" && HasMoreVoices =>
            $"尚有 {RemainingVoiceStems} 个匹配词干待提。请用新 callId 定向续提，注意 minimumVoiceBatch。",
        _ when EffectiveScope == "targeted-voices" =>
            (UnmatchedVoiceStems > 0 ? $"已提齐匹配项，仍有 {UnmatchedVoiceStems} 个词干未匹配。" :
                ReferencedStemCount == 0 ? "已验剧本没有语音引用。" : "已提齐全部剧本语音引用。") +
            (UnselectedMemberCount > 0 ? $"若需包内其余 {UnselectedMemberCount} 项，请显式传 voiceScope=\"full\"。" : ""),
        _ when HasMoreMembers => $"整包仍有 {RemainingMembers} 项待提，请用新 callId 和 voiceScope=\"full\" 续提。",
        _ when SampleLimited => "本次受抽样上限限制，请核对未覆盖成员。",
        _ when EffectiveScope == "full-package" => "整包提取范围已完成。请运行剧本与语音核验并核对已绑定行数、未匹配引用及解码失败数。",
        _ when EffectiveScope == "member" => "仅核验指定成员。",
        _ => "已完成本次选定范围。"
    };

    public int ReusedCount => SkippedExistingCount;
    [JsonInclude] public int TotalVoiceStems { get; internal set; }
    [JsonInclude] public int UnmatchedVoiceStems { get; internal set; }
    [JsonInclude] public int RemainingVoiceStems { get; internal set; }
    [JsonInclude] public int MinimumVoiceBatch { get; internal set; }
    public bool HasMoreVoices => RemainingVoiceStems > 0;

    internal CoHxExtractSummary AsVoiceReplay()
    {
        var prior = Packages.Single();
        int count = prior.VoiceMatchCount;
        long memory = GC.GetTotalMemory(false);
        return new()
        {
            RequestedScope = "package", EffectiveScope = "targeted-voices", FastReturn = true,
            ReferencedStemCount = ReferencedStemCount, TotalVoiceStems = TotalVoiceStems,
            UnselectedMemberCount = UnselectedMemberCount, TaskFilesWritten = TaskFilesWritten,
            TaskBytesWritten = TaskBytesWritten, InitialManagedBytes = memory, PeakManagedBytes = memory,
            PeakWorkingSetBytes = Environment.WorkingSet, SkippedExistingCount = count,
            StatusCounts = new() { ["skipped-existing"] = count }, MagicCounts = new(MagicCounts),
            NameSources = new(NameSources),
            Packages = [new()
            {
                Archive = prior.Archive, ArchiveSha256 = prior.ArchiveSha256, OuterEntryCount = prior.OuterEntryCount,
                ProtectedCount = prior.ProtectedCount, PlainCount = prior.PlainCount, MappedCount = prior.MappedCount,
                BootstrapSkippedCount = prior.BootstrapSkippedCount, AuthenticatedRecords = prior.AuthenticatedRecords,
                ChecksumSource = prior.ChecksumSource, VoiceMatchCount = count, SkippedExistingCount = count,
                StatusCounts = new() { ["skipped-existing"] = count }, MagicCounts = new(prior.MagicCounts),
                NameSources = new(prior.NameSources)
            }]
        };
    }

    // Host-only evidence, recorded at the stream boundary. Never infer eligibility from the last status
    // or from a summary deserialized from staging. The journal retains every rejected member.
    internal const int MaxRejections = 64;
    internal int AuthenticatedRejections { get; private set; }
    internal List<CoHxRejectedMember> Rejections { get; } = [];
    internal HashSet<string> RejectedArchives { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal bool OnlyAuthenticatedRejections => Status == "adler-mismatch" && UnresolvedCount == 0 &&
        FailedCount > 0 && FailedCount == AuthenticatedRejections;

    [JsonInclude] public string[] PartialPackages { get; internal set; } = [];
    [JsonInclude] public CoHxRejectedMember[] FailedMembers { get; internal set; } = [];
    [JsonInclude] public bool FailedMembersTruncated { get; internal set; }

    // Never promote an interrupted run, an unauthenticated index or an all-rejected batch.
    // Eligibility comes exclusively from in-memory receipts, never from the serialized fields above.
    internal void PublishRejections()
    {
        FailedMembers = Rejections.ToArray();
        FailedMembersTruncated = AuthenticatedRejections > FailedMembers.Length;
    }

    internal void CompleteEdition(int packageCount)
    {
        PublishRejections();
        if (!OnlyAuthenticatedRejections || SampleLimited || Packages.Count != packageCount ||
            ExtractedCount + SkippedExistingCount == 0 ||
            Packages.Any(p => p.ProtectedCount > 0 &&
                (p.AuthenticatedRecords == 0 || p.ProtectedCount != p.MappedCount))) return;
        PartialPackages = RejectedArchives.ToArray();
        Status = "partial";
    }

    internal void RecordRejection(CoHxPackageSummary package, CoHxReceipt receipt)
    {
        AuthenticatedRejections++;
        RejectedArchives.Add(package.Archive);
        if (Rejections.Count < MaxRejections)
            Rejections.Add(new(package.Archive, receipt.Identity.OuterIndex, receipt.Status,
                receipt.Identity.ExpectedAdler32, receipt.ActualAdler32));
    }

    [JsonInclude] public string Status { get; internal set; } = "verified";
    public string Manifest { get; init; } = "co-extract-manifest.jsonl";
    public string Summary { get; init; } = "co-extract-summary.json";
    [JsonInclude] public List<CoHxPackageSummary> Packages { get; internal set; } = [];
    [JsonInclude] public long InitialManagedBytes { get; internal set; }
    [JsonInclude] public long PeakManagedBytes { get; internal set; }
    [JsonInclude] public long PeakWorkingSetBytes { get; internal set; }
    [JsonInclude] public long TaskBytesWritten { get; internal set; }
    [JsonInclude] public long TaskFilesWritten { get; internal set; }
    [JsonInclude] public bool SampleLimited { get; internal set; }
}

internal sealed record CoHxReceipt(CoHxMemberIdentity Identity, string Status, long Bytes = 0, string Sha256 = "",
    string ActualAdler32 = "", string Magic = "", string RelativePath = "", string NameSource = "",
    string Reason = "", bool Collision = false, string OriginalResolvedPath = "", bool ReplacedCorrupt = false,
    string OuterAdler32 = "", string CallId = "");
