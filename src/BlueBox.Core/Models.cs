using System.ComponentModel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public static class DataJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };
    public static readonly JsonSerializerOptions LineOptions = new(Options) { WriteIndented = false };
    public static Encoding Japanese { get; }
    static DataJson()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Japanese = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }
    public static void Save<T>(string path, T value) => SafeFiles.WriteReplacement(path, stream =>
    {
        if (value is ProjectDocument { MountedDisc: { } disc } document)
            JsonSerializer.Serialize(stream, disc.PersistedDocument(document), Options);
        else JsonSerializer.Serialize(stream, value, Options);
    });
    public static T Load<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options)
        ?? throw new InvalidDataException("项目文件为空。");
    public static IEnumerable<T> ReadLines<T>(string path)
    {
        if (!File.Exists(path)) yield break;
        foreach (var line in File.ReadLines(path))
            if (!string.IsNullOrWhiteSpace(line))
                yield return JsonSerializer.Deserialize<T>(line, Options)
                    ?? throw new InvalidDataException("索引包含空记录。");
    }
}

public sealed class GameCandidate
{
    public string Root { get; set; } = "";
    public string Title { get; set; } = "";
    public string Engine { get; set; } = "";
    public string EngineId { get; set; } = "";
    public string Confidence { get; set; } = "unknown";
    public string EntryKind { get; set; } = "resources";
    public string ResolutionTier { get; set; } = LocalEngineResolution.Official;
    public string? LocalEngineId { get; set; }
    public string? LocalEngineName { get; set; }
    public List<LocalEngineMatch> LocalEngineMatches { get; set; } = [];
    [JsonIgnore] internal string LocalEnginePortableRoot { get; set; } = BlindRoundPaths.DefaultState;
    [JsonIgnore] internal bool LocalEngineFallbackAllowed { get; set; } = true;
    [JsonIgnore] internal List<string> LocalArchiveSources { get; } = [];
    public int TotalFiles { get; set; }
    public int LooseMediaFiles { get; set; }
    public List<GameCandidate> AdditionalEntrances { get; set; } = [];
    public List<ReaderTrial> ReaderTrials { get; set; } = [];
    public List<ScanEvidence> Evidence { get; set; } = [];
    public List<ScanFormat> Formats { get; set; } = [];
    public List<ScanStage> Stages { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public List<string> ResourceFileExamples { get; set; } = [];
    public List<ExecutableHint> ProgramCandidates { get; set; } = [];
    public string RecommendedExe { get; set; } = "";
    public List<string> OtherExecutables { get; set; } = [];
    public Dictionary<string,string> PackageReaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, string[]> DiscCompanions { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal string? SelectedDiscImage { get; set; }
    public List<DiscScanSummary> OpticalDiscs { get; init; } = [];
    public Dictionary<string,string> IndependentSources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Packages { get; set; } = [];
    public Dictionary<string,long> PackageOrigins { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> LooseScenarios { get; set; } = [];
    public List<PackageCoverage> PackageCoverage { get; set; } = [];
    public Dictionary<string,string> AuxiliarySources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> DetachedVideoSignatures { get; set; } = [];
    public List<string> LooseVideos { get; set; } = [];
    public List<string> ProtectedFiles { get; set; } = [];
    [JsonIgnore] internal List<string> MetaLooseSources { get; set; } = [];
    public long EstimatedEntries { get; set; }
    public bool CanExtract { get; set; }
    public bool CanTrial => EngineId == "unknown";
    public bool CanStart => IndependentSources.Count>0 || CanExtract || CanTrial || LooseVideos.Count>0 || LooseScenarios.Count>0 || PackageCoverage.Any(p=>!p.Temporary && p.DirectoryEntries>0);
    public string Capability { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? DuplicateOf { get; set; }
    public int Score { get; set; }
    [JsonIgnore] public string Detail => Engine + " · " + (CanExtract
        ? EstimatedEntries.ToString("N0") + " 个已识别条目"
        : EngineId == "unknown" ? TotalFiles.ToString("N0") + " 个文件，保留疑似入口"
        : Packages.Count.ToString("N0") + " 个资源文件（候选识别）") + OpticalDescription +
        (DuplicateOf is int index ? $" · 与第 {index + 1} 个入口来源和读取计划相同" : "");
    [JsonIgnore] private string OpticalDescription
    {
        get
        {
            var discs = OpticalDiscs.Concat(AdditionalEntrances.SelectMany(entry => entry.OpticalDiscs)).ToArray();
            return discs.Length == 0 ? "" : "\n" + string.Join("\n", discs.Select(disc => disc.Description));
        }
    }
}

public sealed class ScanResult
{
    internal const int TelemetryFileLimit = 4096;
    public string SelectedFolder { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SelectedDiscImage { get; set; }
    public List<GameCandidate> Candidates { get; set; } = [];
    public string ResolutionTier { get; set; } = LocalEngineResolution.Independent;
    public List<LocalEngineMatch> LocalEngineMatches { get; set; } = [];
    public List<ReaderTrial> ReaderTrials { get; set; } = [];
    public List<string> Notes { get; set; } = [];
    public int FilesVisited { get; set; }
    public GameCandidate? TrialFolder { get; set; }
    public int HeadersChecked { get; set; }
    public long HeaderBytesRead { get; set; }
    public int SkippedDirectories { get; set; }
    public int AccessFailures { get; set; }
    public bool DepthLimited { get; set; }
    public bool ProbeLimited { get; set; }
    public Dictionary<string,int> ExtensionCounts { get; set; } = [];
    public string FolderKind { get; set; } = "unknown";
    public string Guidance { get; set; } = "";
    public string SuggestedFolder { get; set; } = "";
    public bool Truncated { get; set; }
    [JsonIgnore] internal IReadOnlyList<string>? TelemetryScannedFiles { get; set; }
    [JsonIgnore] internal IReadOnlyList<string> TelemetryArchiveEvidence { get; set; } = [];
    [JsonIgnore] internal bool HasUnexplainedLargeArchives { get; set; }
    [JsonIgnore] public bool CanReportUnknownEngine => SelectedDiscImage == null && FilesVisited > 0 && FolderKind != "installer" &&
        (HasUnexplainedLargeArchives || !Candidates.Any(candidate => !candidate.CanTrial && candidate.CanStart &&
            candidate.ResolutionTier != LocalEngineResolution.Mechanical && candidate.EngineId != LocalEngineFallback.EngineId));
}

public sealed class AssetRecord
{
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal ProjectCgImageProof? CgImageProof { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DiscEntrance { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public ExternalPackageBinding? SourceBinding { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public ExternalAssetReview? ExternalReview { get; set; }
    internal AssetRecord Copy() => (AssetRecord)MemberwiseClone();
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? ExternalMediaFormat { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public bool? ContentVerified => ExternalMediaFormat is "tjs2" or "kirikiri-text-0" or "kirikiri-text-1" or "kirikiri-text-2"
        ? false : null;
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? ExternalParentAssetId { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public ExternalAssetClassification? ExternalClassification { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? EntranceEngine { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? EntranceBrowseGroup { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? EntranceCategoryEvidence { get; set; }
    public string Id { get; set; } = "";
    public string Package { get; set; } = "";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public int? ArchiveIndex { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? ArchiveLayout { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? ArchiveMember { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? OriginalName { get; set; }
    // Host-only logical member name. Empty means anonymous, null is a legacy or ordinary project.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? KirikiriStandMemberName { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? UnityVirtualPath { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? UnityPathSource { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public int? UnityClassId { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public UnityScriptObject? UnityScript { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public MetaEvidence? Meta { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<MetaScriptDropEvidence>? MetaScriptDrops { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<DynamicPortraitMembership>? DynamicPortraits { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? ParentResource { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "other";
    public string Category { get; set; } = "其他";
    [JsonIgnore] public string CategoryEvidence { get; set; } = "";
    [JsonIgnore] public string BrowseCategory { get; set; } = "";
    [JsonIgnore] public string BrowseGroup { get; set; } = "";
    public long Offset { get; set; }
    public long StoredSize { get; set; }
    public long DecodedSize { get; set; }
    public bool IsLooseScenario { get; set; }
    public string RawPath { get; set; } = "";
    public string PreviewPath { get; set; } = "";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<HgFrameFile>? HgFrames { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public bool MediaInspected { get; set; }
    public string MediaExtension { get; set; } = "";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? PayloadReader { get; set; }
    public string VideoMp4 { get; set; } = "";
    public string VideoIssue { get; set; } = "";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public Mpeg2RecoveryEvidence? VideoRecovery { get; set; }
    public string VideoSha256 { get; set; } = "";
    public string PreviewSha256 { get; set; } = "";
    public long PreviewByteLength { get; set; }
    [JsonIgnore] private long DisplayBytes => Name.EndsWith(".pgd", StringComparison.OrdinalIgnoreCase) && CanPreview && PreviewByteLength > 0 ? PreviewByteLength : DecodedSize;
    public string DependencyAssetId { get; set; } = "";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<ArtemisIptTile>? ArtemisIptTiles { get; set; }
    public string ImageVariant { get; set; } = "";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int LayerWidth { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int LayerHeight { get; set; }
    public int OffsetX { get; set; }
    public int OffsetY { get; set; }
    [JsonIgnore] public string DisplayName => PreviewPath.Length>0 && (Path.GetExtension(Name).ToLowerInvariant() is ".tga" or ".aiff" or ".aif" || Name.EndsWith(".hzcframe",StringComparison.OrdinalIgnoreCase)||Name.EndsWith(".odnr",StringComparison.OrdinalIgnoreCase)||Name.EndsWith(".cbg", StringComparison.OrdinalIgnoreCase)||Name.EndsWith(".pgd", StringComparison.OrdinalIgnoreCase)||Name.EndsWith(".pdt", StringComparison.OrdinalIgnoreCase)||Name.EndsWith(".tlg", StringComparison.OrdinalIgnoreCase)||HgFrames is {Count:>0}) && CanPreview ? Path.GetFileName(PreviewPath) : Name;
    public string Sha256 { get; set; } = "";
    public string State { get; set; } = "已导出";
    public string Error { get; set; } = "";
    public string Dependency { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    [JsonIgnore] public string DisplaySize => DisplayBytes >= 1048576
        ? (DisplayBytes / 1048576d).ToString("F1") + " MB" : (DisplayBytes / 1024d).ToString("F1") + " KB";
    [JsonIgnore] public bool CanPreview => !string.IsNullOrEmpty(PreviewPath) && File.Exists(PreviewPath);
    [JsonIgnore] public bool IsImage => Kind == "image";
    [JsonIgnore] public bool IsAudio => Kind == "audio";
}

public sealed record DynamicPortraitMembership(string ModelId, string Group, string Role, string RelativePath,
    string Evidence, DynamicPortraitSummary? Summary = null);

public sealed record DynamicPortraitSummary(string Format, int Version, int TextureCount, int MotionCount, int ExpressionCount,
    IReadOnlyList<string> Files)
{
    public int? CanvasWidth { get; init; }
    public int? CanvasHeight { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PreviewAssetId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PreviewFile { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? PreviewWidth { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? PreviewHeight { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PreviewSkipReason { get; init; }
}

public sealed class TextRecord
{
    public int Id { get; set; }
    public int Offset { get; set; }
    public string Text { get; set; } = "";
}

public sealed record ArtemisIptTile(string Member, string AssetId, string Sha256);
public sealed record ScriptTextVariant(int Slot,string Speaker,string Text);

public sealed record ScriptVoiceCall(string Script,string Operation,string Reference,int? ByteOffset=null,int? Line=null,string? Field=null)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public int? Channel { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? RawId { get; init; }
}
public sealed record ScriptResourceUse(string AssetId,string ScriptId,string Category,string Operation,string Reference,long ByteOffset,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? SupportingScriptId=null,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? AdditionalSupportingScriptIds=null);
public sealed record DisplayMacroSource(string Name,string Script,int StartLine,int EndLine,string Graphic);
public sealed record ScriptDisplayPage(string FirstId,int Part,int Parts,DisplayMacroSource[] Macros);
public sealed record ScriptCallEdge(string Storage,string Label,int Line,string? Target=null,int? TargetLine=null);

public sealed record ExternalVoiceTrack(string AssetId, string Sha256);

public sealed class DialogueLine : INotifyPropertyChanged
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public ExternalDialogueSource? ExternalSource { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public ExternalSpeakerClaim? ExternalSpeaker { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? ExternalEditEvidence { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? ExternalVoiceAssetId { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? ExternalVoiceSha256 { get; set; }
    // The first claim keeps its original wire format. Extra claims follow script order, including repeats.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<ExternalVoiceTrack>? AdditionalVoiceTracks { get; set; }
    private bool? previewVoiceVerified;
    public event PropertyChangedEventHandler? PropertyChanged;

    internal DialogueLine CopyForVoiceBinding()
    {
        var copy = (DialogueLine)MemberwiseClone();
        copy.PropertyChanged = null;
        return copy;
    }

    public void SetPreviewVoiceVerification(bool? verified)
    {
        if (previewVoiceVerified == verified) return;
        previewVoiceVerified = verified;
        PropertyChanged?.Invoke(this, new(nameof(VoiceLabel)));
    }

    public string Id { get; set; } = "";
    public int ScriptOffset { get; set; }
    public int TextId { get; set; }
    public string Original { get; set; } = "";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? OriginalLanguage { get; set; }
    public string Speaker { get; set; } = "";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? SpeakerBindingStatus { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? SpeakerToken { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? SpeakerEvidence { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? DeclaredSpeaker { get; set; }
    public string Kind { get; set; } = "dialogue";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? ScriptVoiceCandidateId {get;set;}
    [JsonIgnore] public string VoiceCandidatePath { get; set; } = "";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? VoiceEvidence { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? CandidateAssetId { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public ScriptVoiceCall? VoiceCall {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public ScriptCallEdge? ScriptCall {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public ScriptDisplayPage? DisplayPage {get;set;}
    public string VoiceName { get; set; } = "";
    public string VoiceStatus { get; set; } = "";
    public List<string> IndexedVoiceEntries { get; set; } = [];
    public List<string> VoicePaths { get; set; } = [];
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<ScriptTextVariant>? ScriptVariants { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<PatchReading>? PatchReadings { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public PatchOriginalCandidate? PatchSuggestion { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public bool PatchOnly { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? SourceLayer { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? StorySourceArchive { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public PsbTextReference? PsbReference { get; set; }
    [JsonIgnore] public bool HasPatchText => PatchReadings is {Count:>0} || PsbReference!=null;
    [JsonIgnore] public string PatchExcerpt => PatchReadings is {Count:>0}?PatchReadings[0].Text.Replace("\r","").Replace("\n"," "):PsbReference!=null?Excerpt:"";
    public string Translation { get; set; } = "";
    public string SourceScript { get; set; } = "";
    public int SourceLine { get; set; }
    public string SourceScope { get; set; } = "";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? KagLabel { get; set; }
    public string RawText { get; set; } = "";
    [JsonIgnore] public int ScriptSequence { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? NativeSection { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? NativeSectionEvidence { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<ScriptResourceUse>? NativePageAudioEvents { get; set; }
    [JsonIgnore] public string StorySection { get; set; } = "";
    [JsonIgnore] public string StoryRoute { get; set; } = "";
    [JsonIgnore] public string SequenceLabel => string.Join(" · ",new[]{"第 " + ScriptSequence + " 段",StoryRoute,StorySection}.Where(s=>s.Length>0).Distinct());
    [JsonIgnore] public string DefaultSpeaker { get; set; } = "";
    [JsonIgnore] public string TextFolder => Kind switch {
        "system-text"=>"界面文案","test-text"=>"测试文案","credits-text"=>"制作名单","technical-text"=>"脚本资料",_=>"文案"
    };
    [JsonIgnore] public bool IsStoryText => TextFolder=="文案";
    [JsonIgnore] public bool IsSeparateStoryLayer => IsStoryText && SourceLayer is "external" or "patch";
    [JsonIgnore] public bool IsMainStoryText => IsStoryText && !PatchOnly && !IsSeparateStoryLayer;
    [JsonIgnore] public string DisplaySpeaker => Kind switch {
        _ when !IsStoryText=>TextFolder, _ when DefaultSpeaker.Length>0=>DefaultSpeaker,
        _ when SpeakerBindingStatus=="narrator"=>"旁白",
        _ when SpeakerBindingStatus=="unresolved" && DeclaredSpeaker is {Length:>0} name=>name+"（声明名）",
        _ when SpeakerBindingStatus is "conflict" or "unresolved" or "missing"=>"说话人待解析",
        _ when !string.IsNullOrEmpty(Speaker)=>Speaker,
        "script-text"=>"说话人待解析", _=>"旁白 / 系统"
    };
    [JsonIgnore] public string OriginalSpeakerLabel => SpeakerBindingStatus == null ? Speaker : DisplaySpeaker;
    public string TranslationSpeakerLabel(PatchReading reading) =>
        reading.Speaker.Length == 0 && SpeakerBindingStatus != null ? DisplaySpeaker : reading.Speaker;
    internal bool VoiceProofPending { get; set; }
    [JsonIgnore] public string VoiceLabel
    {
        get
        {
            if (previewVoiceVerified == false) return "所选音轨未通过核验";
            if (VoicePaths.Count > 0)
            {
                string label = VoiceStatus == "history-reference" ? "回看配音" : DisplayPage != null ? "整页共用配音" : "有语音";
                if (previewVoiceVerified == true) return label + (VoicePaths.Count > 1 ? " · 所选音轨已核验" : " · 已核验");
                return VoiceProofPending ? label + " · 待核验" : label;
            }
            if (VoiceCandidatePath.Length > 0) return "候选配音";
            return VoiceStatus switch
            {
                "indexed-reference" => "已定位配音，音频待解码",
                "no-voice-sentinel" => "无语音",
                "missing-reference" => "缺少语音文件",
                "ambiguous-reference" => "语音重名待核对",
                "effect-candidate" => "带效果参数的语音候选",
                "no-direct-reference" => "未见直接配音",
                _ => "待确认",
            };
        }
    }
    [JsonIgnore] public string Excerpt => Original.Replace("\r", "").Replace("\n", " ");
}

public sealed class ProjectDocument
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public CoExtractionInfo? CoExtraction { get; set; }
    public List<string> AdditionalEntrances { get; set; } = [];
    public List<string> DetachedVideoSignatures { get; set; } = [];
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<string>? CollapsedPatchScripts { get; set; }
    public int MissingDependencies { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    public StudentProjectReview? StudentReview { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public KagLayout? KagLayout { get; set; }
    public string CategoryIndexHash { get; set; } = "";
    public int OrganizerRevision { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int MetaRevision { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int DynamicPortraitRevision { get; set; }
    public int KagTextRevision { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public bool HasEmbeddedTranslations { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public bool HasExternalPatchTranslations { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int VoiceTraceRevision {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int NativeScenarioRevision {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int NnnTextRevision {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? NnnGlyphProofHash {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<ScriptResourceUse>? ScriptResourceUses {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string,string[]>? ScriptMessageSources {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<string>? SiglusLooseVoiceSources { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? BurikoResourceInventorySha256 {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? LiveMakerResourceInventorySha256 {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? StaticScenarioInventorySha256 {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public bool StaticScenarioLooseCollected {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? VoiceTraceIndexHash {get;set;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public List<PatchDistributionProof>? PatchDistributions { get; set; }
    public Dictionary<string,string> AvgNameDefaults { get; set; } = new();
    public List<PackageCoverage> PackageCoverage {get;set;} = [];
    public Dictionary<string,string> AuxiliarySources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool? HasVerifiedOutput { get; set; }
    public Dictionary<string,string> ScenarioRoutes {get;set;} = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ScenarioCatalogIds {get;set;} = [];
    public List<string> IndexedVoiceNames {get;set;} = [];
    public string OrganizationStatus {get;set;} = "";
    public int SchemaVersion { get; set; } = 1;
    public string AppVersion { get; set; } = AppUpdateService.CurrentVersion;
    public string ProjectId { get; set; } = Guid.NewGuid().ToString("N");
    public string ImageConversionStatus { get; set; } = "尚未检查 PGD 图像";
    public int PgdConverted { get; set; }
    public int PgdFailed { get; set; }
    public string TextSupport { get; set; } = "unknown";
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public int SceneAudioEvents { get; set; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)] public bool KagSayDisabled { get; set; }
    public string VoiceSupport { get; set; } = "unknown";
    public string TextStatus { get; set; } = "";
    public List<ScanStage> CompletionStages { get; set; } = [];
    public string CompositionStatus { get; set; } = "尚未检查本游戏的合成条件";
    public List<CompositionRecipe> CompositionRecipes { get; set; } = [];
    public List<CompositionOutput> CompositionOutputs { get; set; } = [];
    public string Title { get; set; } = "";
    public string Engine { get; set; } = "";
    public string SourceRoot { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? SelectedDiscImage { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<DiscScanSummary>? OpticalDiscs { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DiscProjectSource? DiscSource { get; set; }
    internal MountedDiscInput? MountedDisc { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExtractionSource? ExtractionSource { get; set; }
    internal ProjectDocument Copy() => (ProjectDocument)MemberwiseClone();
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResolutionTier { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<LocalEngineMatch>? LocalEngineMatches { get; set; }
    public string Status { get; set; } = "未开始";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public int AssetCount { get; set; }
    public int StringCount { get; set; }
    public int DialogueCount { get; set; }
    public string DialogueHash { get; set; } = "";
    public int VoiceCandidateCount { get; set; }
    public int IndexedVoiceLinks { get; set; }
    public int VoiceLinks { get; set; }
    public int UnresolvedCalls { get; set; }
    public bool Imported { get; set; }
    public List<string> Notes { get; set; } = [];
    public Dictionary<string, string> SourceFingerprints { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string[]>? ArchiveCompanions { get; set; }
    public Dictionary<string, bool> PackageChecksums { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ProjectSession
{
    internal string? BrowseIndexRoot { get; set; }
    public string Root { get; set; } = "";
    public ProjectDocument Document { get; set; } = new();
    public List<AssetRecord> Assets { get; set; } = [];
    public List<DialogueLine> Lines { get; set; } = [];
    public string ProjectFile => Path.Combine(Root, "bluebox.project.json");
    [JsonIgnore] public bool HasDeferredVoiceVerification => BrowseIndex != null;
    internal BrowseProjectIndex? BrowseIndex { get; set; }
    internal ScenarioText.DialogueUpdate? PendingDialogue { get; set; }
    internal HashSet<string>? NativePathsWithoutHashes { get; set; }
}

public sealed class WorkProgress
{
    public string Stage { get; set; } = "";
    public string Message { get; set; } = "";
    public int Current { get; set; }
    public int Total { get; set; }
    public double Percent => Total == 0 ? 0 : Math.Clamp(Current * 100d / Total, 0, 100);
}

public static class AssetKinds
{
    internal static bool IsAudioExtension(string extension) => extension.ToLowerInvariant() is
        ".ogg" or ".wav" or ".aiff" or ".aif" or ".mp3" or ".wma" or ".flac" or ".um3" or ".opus" or ".m4a";

    public static bool IsVideo(string file) => Path.GetExtension(file).ToLowerInvariant() is
        ".mpg" or ".mpeg" or ".mpe" or ".m1v" or ".m2v" or ".avi" or ".wmv" or ".asf" or ".mp4" or ".m4v" or ".mov" or ".ogv" or ".webm" or ".mkv" or ".flv" or ".m2ts" or ".mts" or ".vob";
    public static (string Kind, string Category) Classify(string name, string package = "")
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        var p = Path.GetFileNameWithoutExtension(package).ToLowerInvariant();
        if (new[] { ".png", ".jpg", ".jpeg", ".bmp", ".tga", ".pgd", ".gal", ".tlg", ".webp", ".gif", ".tif", ".tiff", ".hg3", ".hg2", ".pdt" }.Contains(ext))
        {
            string category = p switch {
                "ev" => "CG", "st" => "立绘", "face" => "头像与表情", "bk" => "背景",
                "sd" => "SD", "mask" => "蒙版", "system" => "界面", "tips" => "资料",
                "battle" => "战斗演出", _ => "其他图像"
            };
            if (p == "patch")
            {
                if (name.StartsWith("EV", StringComparison.OrdinalIgnoreCase)) category = "CG";
                else if (name.StartsWith("ST", StringComparison.OrdinalIgnoreCase)) category = "立绘";
                else if (name.StartsWith("FA", StringComparison.OrdinalIgnoreCase)) category = "头像与表情";
                else if (name.StartsWith("BK", StringComparison.OrdinalIgnoreCase)) category = "背景";
            }
            return ("image", category);
        }
        if (IsAudioExtension(ext))
        {
            var u = name.ToUpperInvariant();
            return ("audio", p == "voice" || u.StartsWith("VO") ? "语音" :
                p is "bgm" or "music" || u.StartsWith("BGM") ? "音乐" :
                p is "se" or "effect" || u.StartsWith("SE") || u.StartsWith("SYS_") ? "音效" : "其他音频");
        }
        if (IsVideo(name)) return ("video", "视频");
        if (new[] { ".src", ".dat", ".csv", ".ini", ".txt", ".bso", ".lsb", ".ybn", ".ks", ".tjs", ".ani", ".mix", ".rpy", ".scn" }.Contains(ext) ||
            StaticScenarioFiles.IsRenpyCompiled(name)) return ("script", "脚本与文案");
        if (ext == ".pswj" || name.EndsWith(".pswj.sign", StringComparison.OrdinalIgnoreCase)) return ("protected", "待支持的汉化资源");
        return ("other", "其他");
    }
}
