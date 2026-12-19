using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

// Kept immutable and created only from the saved local revision. The displayed wire JSON
// and the protected outbox item are byte-identical, including line endings in the script.
public sealed class CommunityToolPreview
{
    internal CommunityToolPreview(TelemetryEventEnvelope envelope, byte[] bytes)
    {
        Envelope = envelope;
        Json = Encoding.UTF8.GetString(bytes);
        SizeBytes = bytes.Length;
    }

    internal TelemetryEventEnvelope Envelope { get; }
    public string Json { get; }
    public string EventId => Envelope.EventId;
    public int SizeBytes { get; }
    public bool CanQueue => SizeBytes <= TelemetrySanitizer.MaxEventBytes;
}

public sealed class CommunityToolSubmission(string portableRoot)
{
    public const string Kind = "community-tool";
    private readonly string root = Path.GetFullPath(portableRoot);

    public CommunityToolPreview Preview(string id, int revision, CancellationToken token = default)
    {
        using var gate = ProjectMutationGate.Enter(Path.Combine(root, "Data", "tool-library"), token);
        var details = new ToolLibrary(root).Get(id, token);
        if (details.Source != "local" || string.IsNullOrWhiteSpace(details.Script))
            throw new InvalidDataException("只能投稿本机保存的工具脚本。");
        if (details.Revision != revision)
            throw new InvalidDataException("工具修订已变更，请重新预览。");
        string scriptPath = AgentPaths.Input(Path.Combine(root, "Data", "tool-library", "scripts", id + ".txt"), false);
        byte[] expected = Encoding.UTF8.GetBytes(details.Script);
        using var stream = new FileStream(scriptPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length != expected.Length)
            throw new InvalidDataException("工具脚本在库外发生了变化，请先核对本机工具。");
        byte[] current = new byte[expected.Length];
        stream.ReadExactly(current);
        if (!expected.AsSpan().SequenceEqual(current))
            throw new InvalidDataException("工具脚本在库外发生了变化，请先核对本机工具。");
        return TelemetrySanitizer.PreviewToolPost(details);
    }

    public bool Confirm(CommunityToolPreview preview, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!preview.CanQueue)
            throw new InvalidDataException("工具投稿超过 32 KiB，不能入队。请离线导出或精简后重新预览。");
        using var gate = ProjectMutationGate.Enter(Path.Combine(root, "Data", "tool-library"), token);
        CheckCurrent(preview, token);
        token.ThrowIfCancellationRequested();
        return new TelemetryOutbox(root).EnqueueReviewedTool(preview.Envelope);
    }

    public void Export(CommunityToolPreview preview, string destinationPath, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        using var gate = ProjectMutationGate.Enter(Path.Combine(root, "Data", "tool-library"), token);
        CheckCurrent(preview, token);
        token.ThrowIfCancellationRequested();
        ExportJson(root, destinationPath, preview.Json);
    }

    public static void ExportJson(string portableRoot, string destinationPath, string json)
    {
        string destination = AgentPaths.Output(destinationPath, directory: false);
        if (!string.Equals(Path.GetExtension(destination), ".json", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请将投稿明文导出为 JSON 文件。");
        if (File.Exists(destination)) throw new IOException("投稿导出文件已存在，请选择新的文件名。");
        string root = Path.GetFullPath(portableRoot);
        AgentPaths.KeepDisjoint(Path.Combine(root, "Data"), destination);
        AgentPaths.KeepDisjoint(Path.Combine(root, "工具库"), destination);
        using var writes = SafeFiles.ProtectProjectWrites(Path.GetPathRoot(destination)!);
        SafeFiles.WriteNew(destination, Encoding.UTF8.GetBytes(json));
    }

    private void CheckCurrent(CommunityToolPreview preview, CancellationToken token)
    {
        JsonElement reviewed = preview.Envelope.Payload;
        var actual = Preview(reviewed.GetProperty("id").GetString()!, reviewed.GetProperty("revision").GetInt32(), token);
        if (actual.EventId != preview.EventId || !JsonElement.DeepEquals(actual.Envelope.Payload, reviewed))
            throw new InvalidDataException("工具内容已改变，请重新预览确认。");
    }
}

public static partial class TelemetrySanitizer
{
    // Reject rather than edit script literals. Rewriting them would change the submitted code.
    private static readonly Regex ToolPrivateText = new(
        """[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f\u202a-\u202e\u2066-\u2069]|(?:^|[\s"'(=])(?:~/|/[^/\s]+/|\\\\)|(?:api[_-]?key|access[_-]?key|token|secret|pass(?:word|wd)|authorization|cookie|connectionstring)["']?\s*[:=]|-----BEGIN [^-\n]*PRIVATE KEY-----|data:[^;\s]*;base64,|(?:\\x[0-9a-f]{2}){16,}|[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly string[] ToolPostFields =
        ["id", "revision", "name", "category", "summary", "runtime", "usage", "lastVerifiedNote", "script", "dependencies"];

    internal static CommunityToolPreview PreviewToolPost(ToolDetails details)
    {
        LibraryTool tool = details.Tool;
        var payload = new
        {
            tool.Id, details.Revision, tool.Name, tool.Category, tool.Summary, tool.Runtime,
            tool.Usage, tool.LastVerifiedNote, details.Script, tool.Dependencies
        };
        var envelope = BuildEnvelope(CommunityToolSubmission.Kind, payload, null, payload, "manual");
        string hash = ToolPostHash(envelope.Payload);
        envelope = envelope with { FingerprintHash = hash, EventId = hash[..32] };
        ValidateEnvelope(envelope);
        ValidateToolPost(envelope);
        // Oversized previews are offline-only. Never trim a script to fit the wire limit.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, WireJson);
        if (bytes.Length <= MaxEventBytes) bytes = ValidateAndSerialize(envelope);
        return new CommunityToolPreview(envelope, bytes);
    }

    private static void ValidateToolPost(TelemetryEventEnvelope envelope)
    {
        if (envelope.SubmissionMode != "manual" || envelope.UserNote != null) throw InvalidEvent();
        var payload = envelope.Payload;
        RequireFields(payload, ToolPostFields);
        if (NonNegativeInteger(payload.GetProperty("revision")) is < 1 or > int.MaxValue) throw InvalidEvent();
        CheckField("id", 128);
        if (!Regex.IsMatch(payload.GetProperty("id").GetString()!, @"\A[a-z0-9][a-z0-9._-]*\z")) throw InvalidEvent();
        CheckField("name", 256);
        CheckField("category", 128);
        CheckField("summary", 4096);
        CheckField("runtime", 128);
        CheckField("usage", 8192);
        CheckField("lastVerifiedNote", 4096);
        CheckField("script", 256 * 1024);
        foreach (var item in ArrayItems(payload.GetProperty("dependencies"), 64))
            Check("dependencies", ShortString(item, 256));

        if (envelope.FingerprintHash != ToolPostHash(payload) || envelope.EventId != envelope.FingerprintHash[..32])
            throw InvalidEvent();

        void CheckField(string key, int length) => Check(key, ShortString(payload.GetProperty(key), length));

        static void Check(string key, string value)
        {
            if (key != "lastVerifiedNote" && string.IsNullOrWhiteSpace(value)) throw InvalidEvent();
            if (ContainsPrivateText(value) || ToolPrivateText.IsMatch(value) || HasEncodedBlob(value))
                throw new InvalidDataException($"「{key}」可能包含本机路径、凭据、私有配置或二进制数据。请清理后重新预览。");
        }
    }

    private static bool HasEncodedBlob(string value)
    {
        int run = 0;
        foreach (char c in value)
        {
            run = char.IsAsciiLetterOrDigit(c) || c is '+' or '/' ? run + 1 : 0;
            if (run >= 512) return true;
        }
        return false;
    }

    // Fixed field order and NUL-separated UTF-8 match the Worker. All fields reject NUL;
    // dependencies are last, one component each. Timestamps are deliberately excluded.
    private static string ToolPostHash(JsonElement payload)
    {
        IEnumerable<string> fields = ToolPostFields.SkipLast(1).Select(key => payload.GetProperty(key).ToString())
            .Concat(payload.GetProperty("dependencies").EnumerateArray().Select(item => item.GetString()!));
        string canonical = CommunityToolSubmission.Kind + "\0" + string.Join('\0', fields);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}
