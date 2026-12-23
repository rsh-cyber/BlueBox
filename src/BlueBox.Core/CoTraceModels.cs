using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public static class CoTraceContract
{
    public const string Action = "sandbox-io-trace";
    public const string Component = "trace-target";
    public const int DefaultMaxTraceAttempts = 5;
    public const int MaxAllowedTraceAttempts = 10;
}

[JsonConverter(typeof(JsonStringEnumConverter<CoTraceArch>))]
public enum CoTraceArch
{
    [JsonStringEnumMemberName("x86")] X86,
    [JsonStringEnumMemberName("x64")] X64
}

public sealed record CoTraceLimits(int TimeoutMs = 15000, int MemoryLimitMb = 512, int MaxEvents = 4096,
    long MaxSampleBytes = 2L << 30, int MaxReportBytes = 131072, long FreeDiskFloor = 512L << 20)
{
    public void Validate()
    {
        if (TimeoutMs is < 500 or > 15000 || MemoryLimitMb is < 64 or > 1024 || MaxEvents is < 16 or > 8192 ||
            MaxSampleBytes is < (1L << 20) or > (4L << 30) || MaxReportBytes is < 4096 or > 131072 ||
            FreeDiskFloor < (64L << 20)) throw new ArgumentOutOfRangeException(nameof(CoTraceLimits));
    }
}

public sealed record CoTraceSampleFile(string RelativePath, [property: JsonIgnore] string SourcePath,
    long Bytes, string Sha256, string Kind);
public sealed record CoTracePlan([property: JsonIgnore] string SourceRoot, string ExecutableRelativePath,
    string ExecutableSha256, CoTraceArch Arch, CoTraceSampleFile[] Files, long TotalBytes, string[] Warnings)
{
    [JsonIgnore]
    internal IReadOnlyDictionary<string, CoPackageProof>? InitialProofs { get; init; }
}

public sealed record CoTraceTargetInfo(string Executable, string Sha256Prefix, string Arch, long? ExitCode);
public sealed record CoTraceModuleInfo(string Name, long Size, bool IsSystem);
public sealed record CoTraceMissingFile(string RelativePath, int OpenAttempts, string NtStatus);
public sealed record CoTraceArchiveRead(string RelativePath, long FileSize, int TotalReadCalls, long TotalBytesRead,
    CoTraceReadCluster[] Clusters);
public sealed record CoTraceReadCluster(int Index, long Offset, long EndOffset, int ReadCount, long TotalBytes,
    string Pattern, string Mode, string Caller, string? FilePrefixHex);
public sealed record CoTraceDiagnostics(string? UnhandledException, int TotalRawEvents, int TotalRawReads,
    int TruncatedEvents, int FilteredOutEvents);
public sealed record CoTraceReport(string StopReason, long ElapsedMs, CoTraceTargetInfo Target,
    CoTraceModuleInfo[] LoadedModules, CoTraceMissingFile[] MissingFiles, CoTraceArchiveRead[] ArchiveReads,
    CoTraceDiagnostics Diagnostics, string[] Warnings)
{
    public int SchemaVersion => 1;
    public string Mode => "sandbox-io-trace";
    public string IsolationMode => "appcontainer-zero-cap";
    public byte[] ToUtf8() => JsonSerializer.SerializeToUtf8Bytes(this, JsonSerializerOptions.Web);
}
public sealed record CoTraceRunResult(bool Ok, string Code, CoTraceReport? Report = null,
    string IsolationMode = "none", int ProcessId = 0, string? Detail = null);

// The native wire is a closed union. Validate field presence and types before
// reading values so that e.g. a missing false/zero cannot become a valid summary.
public sealed record CoTraceRawEvent(string Type, string? Name = null, long Size = 0, bool IsSystem = false,
    string? RelPath = null, string? Handle = null, uint Status = 0, string? Caller = null, long Offset = 0,
    long Length = 0, string? Mode = null, string? Code = null, string? Module = null, string? Rva = null,
    bool FirstChance = false, bool Ok = false, string? StopReason = null, long ElapsedMs = 0,
    uint ExitCode = 0, int Events = 0, bool Truncated = false)
{
    internal static InvalidDataException Invalid() => new("invalid-trace-stream");

    public static CoTraceRawEvent Parse(ReadOnlyMemory<byte> line)
    {
        if (line.Length is 0 or > 2047) throw Invalid();
        try
        {
            using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 2, AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Invalid();
            string Text(string key)
            {
                var s = root.GetProperty(key).GetString();
                return string.IsNullOrEmpty(s) || s.Any(char.IsControl) ? throw Invalid() : s;
            }
            string Hex(string key, bool handle = false)
            {
                string value = Text(key);
                if (!value.StartsWith("0x", StringComparison.Ordinal) || value.Length is < 3 or > 18 ||
                    !handle && value.Length != 10 || !value.Skip(2).All(char.IsAsciiHexDigit)) throw Invalid();
                return value;
            }
            long Number(string key) => root.GetProperty(key).GetInt64();
            uint Unsigned(string key) => root.GetProperty(key).GetUInt32();
            bool Flag(string key) => root.GetProperty(key).GetBoolean();
            var type = Text("type");
            var result = (type, root.GetPropertyCount()) switch
            {
                ("module", 4) => new CoTraceRawEvent(type, Text("name"), Unsigned("size"), Flag("isSystem")),
                ("open", 5) => new(type, RelPath: Text("relPath"), Handle: Hex("handle", true),
                    Status: Unsigned("status"), Caller: Text("caller")),
                ("missing", 4) => new(type, RelPath: Text("relPath"), Status: Unsigned("status"), Caller: Text("caller")),
                ("read", 6) => new(type, RelPath: Text("relPath"), Offset: Number("offset"), Length: Number("length"),
                    Caller: Text("caller"), Mode: Text("mode")),
                ("exception", 5) => new(type, Code: Hex("code"), Module: Text("module"), Rva: Hex("rva"),
                    FirstChance: Flag("firstChance")),
                ("summary", 8) => new(type, Ok: Flag("ok"), Code: Text("code"), StopReason: Text("stopReason"),
                    ElapsedMs: Number("elapsedMs"), ExitCode: Unsigned("exitCode"),
                    Events: root.GetProperty("events").GetInt32(), Truncated: Flag("truncated")),
                _ => throw Invalid()
            };
            result.Validate();
            return result;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { throw Invalid(); }
    }

    internal void Validate()
    {
        bool valid = Type switch
        {
            "module" => Name is { Length: > 0 } && Size is > 0 and <= uint.MaxValue,
            "open" => RelPath != null && Handle != null && Caller != null && Status <= int.MaxValue,
            "missing" => RelPath != null && Caller != null && Status is 0xc0000034 or 0xc000003a,
            "read" => RelPath != null && Caller != null && Mode is "file" or "map" && Offset >= 0 &&
                Length > 0 && Length <= long.MaxValue - Offset,
            "exception" => Code != null && Rva != null && Module != null,
            "summary" => Code is { Length: > 0 and <= 96 } && Code.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') &&
                ElapsedMs is >= 0 and <= int.MaxValue && Events is >= 0 and <= 8192 &&
                Truncated == (StopReason == "max-events") &&
                (Ok ? Code == "ok" && StopReason is "exited" or "timeout" or "max-events"
                    : Code != "ok" && StopReason is "error" or "exception"),
            _ => false
        };
        if (!valid) throw Invalid();
    }
}
