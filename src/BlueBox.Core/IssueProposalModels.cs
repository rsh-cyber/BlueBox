using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record IssueFact(string Id, string Name, string Value);

public sealed record IssueEvidence(int SchemaVersion, string EvidenceId, string Command, string? AppVersion,
    string Origin, IssueFact[] Facts, string[] Missing);

public sealed record IssueDraft
{
    public string EvidenceId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Category { get; init; } = "";
    public string Reproduction { get; init; } = "";
    public string Actual { get; init; } = "";
    public string Expected { get; init; } = "";
    public string Impact { get; init; } = "";
    public string ProposedChange { get; init; } = "";
    public string Acceptance { get; init; } = "";
    public string Inference { get; init; } = "";
    public string MissingEvidence { get; init; } = "";
    public string[] EvidenceRefs { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Revision { get; init; }
}

public sealed record IssueProposal(string ProposalId, int Revision, string Status, IssueEvidence Evidence,
    IssueDraft Draft, DateTimeOffset UpdatedUtc, long? IssueNumber = null, DateTimeOffset? ExportedUtc = null);

public sealed partial class AgentCommands
{
    public IssueProposalStore IssueProposals => new(portableRoot);
}

public static partial class TelemetrySanitizer
{
    // These checks apply to public narrative and facts only. Protocol identifiers and
    // reviewed SHA-256 diagnostics are not pairing codes. Keep in sync with the relay.
    private static readonly System.Text.RegularExpressions.Regex PrivateIssueShape = new(
        @"(?<![0-9a-f])[0-9a-f]{32}(?![0-9a-f])|[＠@][\p{L}\p{N}_]|[：:，,；;（【“‘＝=](?:\.{0,2}|~)[\\/]\S|" +
        @"[\p{L}\p{N}_.-]\\[\p{L}\p{N}_.-]|[\p{L}\p{N}_.-]/[\p{L}\p{N}_.-]{1,255}(?:/|\.[a-z0-9]{1,16}(?![a-z0-9]))",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    internal static bool IsPrivateIssueText(string value, bool historical = false) =>
        ContainsPrivateText(value) || !historical && PrivateIssueShape.IsMatch(value);
    internal static bool IsIssueVersion(string value) => value.Length <= 32 && VersionPattern.IsMatch(value);
}
