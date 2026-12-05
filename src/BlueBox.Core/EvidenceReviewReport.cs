using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed class EvidenceReviewReport
{
    public string Mode { get; set; } = "仅规则对照";
    public string[] DialogueChecks { get; set; } = [];
    public int VoiceReferencesChecked { get; set; }
    public int VoiceBankTracksChecked { get; set; }
    public int ImagesWithUsage { get; set; }
    public int ImageConflicts { get; set; }
    public int ImageCandidates { get; set; }
    public int AmbiguousImageReferences { get; set; }
    public int VerifiedSceneTransitions { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    public int OutOfScopeProjectSuggestions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    public int StudentAssetDecisions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    public int RuleFallbacks { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    public Dictionary<string, int> ReviewActions { get; init; } = [];
}
