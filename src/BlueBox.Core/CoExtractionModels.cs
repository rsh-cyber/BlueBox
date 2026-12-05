namespace BlueBox.Core;

public sealed record CoExtractionProvenance(string? Agent, string? Tool, string? Note, DateTimeOffset? TimestampUtc);

public sealed class CoExtractionInfo
{
    public string Origin { get; set; } = "";
    public string? StagedRoot { get; set; }
    public CoExtractionProvenance? Provenance { get; set; }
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
    string? Evidence = null, string? Package = null);

internal sealed record ExternalDialogueInput(string SourceScript, int SourceLine, string? Speaker, string? Original,
    string? Translation, string? Kind, string? VoiceRelativePath, string? Evidence);
