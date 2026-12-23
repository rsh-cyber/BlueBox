using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record CoTaskCommand(string Action, string? TaskId = null, string? CallId = null,
    string? PackageId = null, string? ToolId = null, int? Limit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Scope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MemberIndex = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FileHash = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StoredName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxMembers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? UseHxNames = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? CandidateNames = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ContainerPath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DiffName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxImages = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ExportLayers = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CgListPath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DiffMapPath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? LayerId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxScripts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxVoices = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VoicePackageId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? VoiceScope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TraceTimeoutMs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TraceMaxEvents = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoEmuRequestSpec? EmuRequest = null)
{
    // Limits apply to new targeted output files only, not the subsequent audit of published tracks.
    internal const int MaxVoiceBatch = 10000;
    internal const int DefaultVoiceBatch = 16;
    // Set only on the scheduler's local copy. Never accept callbacks from a client.
    internal Action<CoStepProgress>? ReportProgress { get; init; }

    // Check both at MCP bind time and again inside the host. Names are only hash inputs / table selectors.
    public bool ValidExtractionOptions()
    {
        bool trace = Action == "invoke" && ToolId == CoTraceContract.Action;
        bool emu = Action == "invoke" && ToolId == CoEmuContract.Action;
        if (!trace && (TraceTimeoutMs != null || TraceMaxEvents != null)) return false;
        if (!emu && EmuRequest != null) return false;
        if (trace || emu)
            return PackageId == null && Limit == null && Scope == null && MemberIndex == null &&
                FileHash == null && StoredName == null && MaxMembers == null && UseHxNames == null &&
                CandidateNames == null && ContainerPath == null && DiffName == null && MaxImages == null &&
                ExportLayers == null && CgListPath == null && DiffMapPath == null && LayerId == null &&
                MaxScripts == null && MaxVoices == null && VoicePackageId == null && VoiceScope == null &&
                TraceTimeoutMs is null or (>= 500 and <= 15000) && TraceMaxEvents is null or (>= 16 and <= 8192) &&
                (!emu || EmuRequest?.IsValid() == true);
        if (VoiceScope != null && (Action != "invoke" || ToolId != CoHxPlan.Extract || Scope != "package" ||
            VoiceScope is not ("targeted" or "full") || MaxVoices != null &&
            (VoiceScope != "targeted" || MaxMembers != null || MaxVoices is < 1 or > MaxVoiceBatch))) return false;
        if (Action == "invoke" && ToolId is CoHxPlan.Audit or CoHxPlan.Pipeline)
        {
            if (MaxScripts is < 1 or > 200000 || MaxVoices is < 1 or > MaxVoiceBatch ||
                VoicePackageId is { } voice && (voice.Length is 0 or > 64 ||
                    !voice.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) ||
                Scope != null || ContainerPath != null || LayerId != null || DiffName != null || Limit != null ||
                MemberIndex != null || FileHash != null || StoredName != null || UseHxNames != null ||
                CandidateNames != null) return false;
            if (ToolId == CoHxPlan.Audit)
                return PackageId == null && MaxMembers == null && MaxImages == null && ExportLayers == null &&
                    CgListPath == null && DiffMapPath == null;
            return MaxMembers is not (< 1 or > 1000000) && MaxImages is not (< 1 or > 10000) &&
                (PackageId == null || PackageId != VoicePackageId) && Csv(CgListPath) && Csv(DiffMapPath) &&
                (CgListPath?.Length ?? 0) + (DiffMapPath?.Length ?? 0) <= 480;
        }
        if (MaxScripts != null || MaxVoices != null && VoiceScope != "targeted" || VoicePackageId != null) return false;
        static bool Csv(string? path) => path == null ||
            Name(path) && (path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase));
        if (Action == "invoke" && ToolId == CoHxPlan.Compose)
        {
            if (PackageId != null || Limit != null || MemberIndex != null || StoredName != null || FileHash != null ||
                UseHxNames != null || CandidateNames != null || MaxMembers != null ||
                !Csv(CgListPath) || !Csv(DiffMapPath) || MaxImages is < 1 or > 10000 ||
                (ContainerPath?.Length ?? 0) + (DiffName?.Length ?? 0) +
                (CgListPath?.Length ?? 0) + (DiffMapPath?.Length ?? 0) > 480) return false;
            if (Scope == "catalog") return ContainerPath == null && DiffName == null && LayerId == null &&
                MaxImages == null && ExportLayers == null && CgListPath == null && DiffMapPath == null;
            if (Scope == "staged") return ContainerPath == null && DiffName == null && LayerId == null;
            return Scope == "single" && MaxImages == null && Name(ContainerPath) &&
                Path.GetExtension(ContainerPath)!.ToLowerInvariant() is ".psb" or ".pimg" && LayerId is not < 0 &&
                (DiffName == null || LayerId == null && Name(DiffName) && !DiffName.Contains('/'));
        }
        if (ContainerPath != null || DiffName != null || MaxImages != null || ExportLayers != null ||
            CgListPath != null || DiffMapPath != null || LayerId != null) return false;
        if (Action != "invoke" || ToolId != CoHxPlan.Extract)
            return Scope == null && MemberIndex == null && FileHash == null && StoredName == null &&
                MaxMembers == null && UseHxNames == null && CandidateNames == null;

        static bool Name(string? text) => text is { Length: >= 1 and <= 255 } &&
            text.All(c => char.IsLetterOrDigit(c) || " ._+-@()[]!#%~/".Contains(c)) &&
            Xp3HxNameResolver.IsSafePath(text);
        if (Scope is not ("member" or "package" or "edition") || Limit != null ||
            (Scope == "edition") != (PackageId == null) || MaxMembers is < 1 or > 1_000_000 ||
            MemberIndex is < 0 or > 1_000_000 ||
            FileHash != null && (FileHash.Length != 64 || !FileHash.All(char.IsAsciiHexDigit)) ||
            StoredName != null && !Name(StoredName)) return false;
        int selectors = (MemberIndex != null ? 1 : 0) + (FileHash != null ? 1 : 0) + (StoredName != null ? 1 : 0);
        if (Scope == "member" ? selectors != 1 || MaxMembers != null : selectors != 0) return false;
        // Bound escaped Unicode plus all other fields inside the existing 4 KiB wire envelope.
        return CandidateNames == null || (CandidateNames.Length is >= 1 and <= 16 &&
            CandidateNames.All(Name) && CandidateNames.Sum(c => c.Length) + (StoredName?.Length ?? 0) <= 480);
    }
}
public sealed record CoTaskReply(bool Ok, string Code, CoTaskSnapshot? Task = null, CoStepSnapshot? Step = null)
{
    // Only an authenticated client receives a snapshot, including while the card is undecided.
    public bool Paired => Task != null;
    public bool Authorized => Task is { State: CoTaskState.Active, HostSecondsLeft: null, SecondsLeft: > 0 };
    public string EffectiveMode => Task?.EffectiveMode ?? "denied";
    public bool CanCommit => Task?.CanCommit == true;
    public int AllowedPackageCount => Task?.AllowedPackageCount ?? 0;
    public string[] MissingRequirements => Task?.MissingRequirements ?? ["请先连接桌面并完成本次任务配对。"];
    public bool Retryable => Task?.State == CoTaskState.PendingDecision || Code is "task-busy" or "registration-pending" ||
        Task is { State: CoTaskState.Active, HxCommit.RetryClass: "retry-now" or "free-space-first" or "unlock-or-retry" };
    public string? NextAction => Task?.State == CoTaskState.PendingDecision
        ? "已配对，等待用户在桌面勾选范围并点击「授权并开始共解」。用同一会话和 taskId 轮询 bluebox_co_status，不要重复索取配对码。"
        : Task?.State == CoTaskState.Active ? Task.HxCommit?.Advice() :
            Task?.HxCommit is { Written: false, FailedStage: not "none" } && Task.State is CoTaskState.Expired or CoTaskState.Stopped
                ? "任务已结束，保留暂存并从桌面重新验真恢复建库。" : null;
}
public sealed record CoEndpoint(string PipeName, int ProcessId);
public sealed record CoRequest(int ProcessId, string ClientSessionId, CoTaskCommand Command);
public sealed record CoEnvelope<T>(T Body, byte[] Proof);

public static class CoTaskWire
{
    public const int RequestBytes = 4096;
    public const int ReplyBytes = 4 * 1024 * 1024;
    public static JsonSerializerOptions Json { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 16,
        Converters =
        {
            new JsonStringEnumConverter<CoWritePolicy>(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false),
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
        }
    };

    public static string Discovery(string root) => Path.Combine(root, "Data", "co-task-broker.json");
    public static string Prefix(string root)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).ToUpperInvariant();
        return "bluebox-co-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..32] + "-";
    }

    // One challenge per connection. Bind both directions to the host and the exact typed message.
    public static byte[] Sign<T>(byte[] key, CoEndpoint endpoint, byte[] challenge, T body) =>
        HMACSHA256.HashData(key, JsonSerializer.SerializeToUtf8Bytes(new { endpoint, challenge, body }, Json));

    public static bool FitsRequest(CoRequest request) =>
        JsonSerializer.SerializeToUtf8Bytes(new CoEnvelope<CoRequest>(request, new byte[32]), Json).Length <= RequestBytes;

    // Never let a long history of per-package reports crowd the requested step out of its signed frame.
    // The policy keeps all reports. co_result with a call ID always returns that full report in reply.Step.
    internal static CoTaskReply BoundHistory(CoTaskReply reply, int maximum = ReplyBytes)
    {
        static bool Detailed(CoStepSnapshot s) => s.HxExtract != null || s.HxCompose != null ||
            s.HxScriptVoice != null || s.HxPipeline != null || s.TraceReport != null || s.EmuReport != null;
        if (reply.Task is not { } task || !task.Steps.Any(Detailed)) return reply;
        var history = task.Steps.Select(s => s with
            { HxExtract = null, HxCompose = null, HxScriptVoice = null, HxPipeline = null, TraceReport = null, EmuReport = null }).ToArray();
        var result = reply with { Task = task with { Steps = history, HasCondensedHistory = true } };
        int remaining = maximum - JsonSerializer.SerializeToUtf8Bytes(result, Json).Length - 128; // envelope and HMAC
        for (int i = history.Length - 1; i >= 0; --i)
        {
            var step = task.Steps[i];
            if (!Detailed(step)) continue;
            remaining -= JsonSerializer.SerializeToUtf8Bytes(step, Json).Length -
                         JsonSerializer.SerializeToUtf8Bytes(history[i], Json).Length;
            if (remaining < 0) return result;
            history[i] = task.Steps[i];
        }
        return reply;
    }

    public static async Task WriteAsync<T>(Stream stream, T value, int maximum, CancellationToken token)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > maximum) throw new InvalidDataException();
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, token).ConfigureAwait(false);
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
    }

    public static async Task<T> ReadAsync<T>(Stream stream, int maximum, CancellationToken token) where T : class
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 1 || length > maximum) throw new InvalidDataException();
        byte[] bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new JsonException();
    }
}
