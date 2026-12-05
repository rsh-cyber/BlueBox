using System.Text.Json;

namespace BlueBox.Core;

// Historical project data. Current review decisions come from project evidence.
public sealed class StudentProjectReview
{
    public string Status { get; init; } = "";
    public string EvidenceKey { get; init; } = "";
    public string Weights { get; init; } = "";
    public Dictionary<string, string[]> Reviews { get; init; } = [];
    public List<JsonElement> Catalog { get; init; } = [];
}
