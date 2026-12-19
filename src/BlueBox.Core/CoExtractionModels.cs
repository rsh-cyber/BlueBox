namespace BlueBox.Core;

public sealed record CoExtractionProvenance(string? Agent, string? Tool, string? Note, DateTimeOffset? TimestampUtc)
{
    // A recovered bundle (including an older one) is untrusted input just like any other manifest.
    internal CoExtractionProvenance AsExternal() =>
        string.Equals(Agent?.Trim(), "BlueBox", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Tool?.Trim(), "C-07", StringComparison.OrdinalIgnoreCase) ||
        Note?.Contains("Host verified", StringComparison.OrdinalIgnoreCase) == true
            ? new("External", null, "External intake (unverified)", TimestampUtc)
            : this;

    internal static CoExtractionProvenance VerifiedByHost() =>
        new("BlueBox", "C-07", "Host verified", DateTimeOffset.UtcNow);
}

public sealed class CoExtractionInfo
{
    public string Origin { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? IntakeVerification { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoHostEvidence? HostEvidence { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public KirikiriImageReadiness? ImageReadiness { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NativeCoverageEvidence? NativeBaseline { get; set; }
    public string? StagedRoot { get; set; }
    public CoExtractionProvenance? Provenance { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ScriptWitness[]? ScriptWitnesses { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ScriptAcceptance? ScriptAcceptance { get; set; }
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OriginalIntake? InitialIntake { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? ScriptAcceptanceRecordedUtc { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ScriptMap[]? ScriptMaps { get; set; }
    public List<CoExtractionPatchRecord> Patches { get; set; } = [];
}

public sealed record CoExtractionPatchRecord(string Id, string SnapshotId, DateTimeOffset AppliedUtc,
    CoExtractionProvenance? Provenance, int AddedAssets, int UpdatedAssets, int UpdatedDialogue,
    int AddedDialogue, string SnapshotSha256);

public sealed record ExternalAssetClassification(string? Category, string? Group, string Evidence);
public sealed record ExternalDialogueSource(string AssetId, string Sha256, string? Evidence,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    CoExtractionProvenance? Provenance = null);
public sealed record ExternalSpeakerClaim(string Speaker, string Evidence);

internal sealed record ExternalAssetInput(string Path, string? Category = null, string? Group = null,
    string? Evidence = null, string? Package = null, string? SourcePackage = null, string? SourceKind = null,
    long? SourceOffset = null, long? SourceLength = null, bool? ByteExact = null, ExternalImageEvidence? ImageEvidence = null,
    string? TextRole = null);

internal sealed record ExternalDialogueInput(string SourceScript, int SourceLine, string? Speaker, string? Original,
    string? Translation, string? Kind, string? VoiceRelativePath, string? Evidence, string? RawOriginal = null);
