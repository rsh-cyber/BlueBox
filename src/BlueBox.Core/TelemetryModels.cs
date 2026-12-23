using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record TelemetryEventEnvelope(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("eventId")] string EventId,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("appVersion")] string AppVersion,
    [property: JsonPropertyName("osVersion")] string OsVersion,
    [property: JsonPropertyName("createdUtc")] string CreatedUtc,
    [property: JsonPropertyName("fingerprintHash")] string FingerprintHash,
    [property: JsonPropertyName("payload")] JsonElement Payload,
    [property: JsonPropertyName("userNote"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UserNote = null,
    [property: JsonPropertyName("submissionMode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SubmissionMode = null)
{
    [JsonIgnore]
    internal string? LocalRecipeReceipt { get; init; }
}

public enum TelemetryErrorCategory
{
    Unknown, InvalidData, UnsupportedFormat, NotFound, AccessDenied, IoError, DecodeError,
    OutOfBounds, Truncated, CorruptData, Encrypted, Budget, MissingDependency, Rejected
}

public enum TelemetryErrorStage { Directory, Entry, Image, Script, Extract }

public enum TelemetryRecipePreviewFailure { RecordUnavailable, RedactionRejected }

public sealed record RecipePreflightIssue(string Field, string Rule, string Stage)
{
    public string Message => Rule == "size-limit"
        ? "「投稿给蓝匣」配方超过 32 KiB 上限。请精简 algorithmNotes 或 summary，再复用同一 lineageId 修订待确认草稿。"
        : $"未通过「投稿给蓝匣」脱敏格式预检。阶段 {Stage}，字段 {Field}，规则 {Rule}。{Explanation}请按 skill/SKILL.md 核对该字段，复用同一 lineageId 修订。";

    private string Explanation => Rule switch
    {
        "signature-content" => "指纹含无法确认为公开格式标识的文本或受限制的样本内容。",
        "single-token" => "伴随提示必须是单段标识。",
        "private-value" => Field is "declarativeSpec.directoryTransforms" or "declarativeSpec.payloadTransforms"
            ? "含 256 字节专用密钥表（S-Box）或私密内容，仅限本地使用，不纳入社区遥测上报。"
            : "字段中含有本地路径、凭据或其他私密内容。",
        "text-safety" => "说明含本地路径、脚本代码块或受限控制字符。",
        "hex-format" => "十六进制字段长度或字符格式无效。",
        _ => "字段与公开投稿格式不符。"
    };
}

public sealed record TelemetryXp3Evidence(string Status, int ProtectedEntries, int VoteSamples, int MatchingSamples);

public sealed record TelemetryPackageTarget(string? RelativeNameSha256, string SelectionReason, bool Attempted,
    string Role, bool BlindTest, string? CoreSha256);

public sealed record TelemetryExtractFailure
{
    public string EngineId { get; init; } = "";
    public string? GameTitle { get; init; }
    public string Format { get; init; } = "";
    public string ReaderKey { get; init; } = "";
    public TelemetryErrorCategory ErrorCategory { get; init; }
    public TelemetryErrorStage ErrorStage { get; init; } = TelemetryErrorStage.Extract;
    public long TotalEntries { get; init; }
    public long ExportedEntries { get; init; }
    public long RejectedEntries { get; init; }
    public long UnexportedEntries { get; init; }
    public IReadOnlyDictionary<string, int>? RejectedByExt { get; init; }
    public IReadOnlyDictionary<TelemetryErrorCategory, int>? ErrorReasons { get; init; }
    public ArchiveDiagnostic[]? Diagnostics { get; init; }
    public TelemetryXp3Evidence? Xp3 { get; init; }
    public string? DiagnosticSignature => Diagnostics is { Length: > 0 }
        ? string.Join("|", Diagnostics.Select(d => $"{d.Stage}/{d.Reason}/{d.Extension}")) : null;
    public string? PackagePath { get; init; }
    public TelemetryPackageTarget? Target { get; init; }
}
