namespace BlueBox.Core;

public sealed record LibraryTool(string Id, string Name, string Category, string Summary, string Runtime, string Usage,
    string[] Tags, string[] Extensions, string[] MagicHints, string[] EngineHints, string[] Dependencies, string LastVerifiedNote = "")
{
    // Only declarations shipped in the reviewed official index carry verified conditions.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ToolConditions? Conditions { get; internal init; }
}
public sealed record ToolConditions(string[] Stages, string[] InputKinds, string Prerequisite,
    string Unsupported, bool WritesFiles, string Evidence, string NextStep);
public sealed record ToolDetails(LibraryTool Tool, string Source, int Revision, bool HasBackup, string? Script)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionGuide => Source == "official" ? AgentToolGuidance.ExecutionGuide(Tool.Id) : null;
}
public sealed record ToolCandidate(string Id, string Source, string Name, string Category, string Summary, string Runtime,
    int Revision, bool HasBackup, double Score, string[] Reasons, string Applicability = "unknown",
    string[]? MissingConditions = null, string[]? Mismatches = null);
public sealed record ToolQuery(string? Query = null, string? Category = null, string? Extension = null,
    string? Magic = null, string? Engine = null, string? Runtime = null, string? Source = null, int Limit = 5,
    bool Semantic = true, int Offset = 0, string? Stage = null, string? InputKind = null,
    string? RecipeKind = null, bool? HasProject = null, bool? HasDialogue = null, bool? HasReference = null, bool? HasPatch = null);
public sealed record ToolResults(IReadOnlyList<ToolCandidate> Items, int Total, string SemanticStatus, string? Guidance = null);
