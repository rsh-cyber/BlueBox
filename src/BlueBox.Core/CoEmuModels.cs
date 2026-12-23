using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public static class CoEmuContract
{
    public const string Action = "sandbox-cpu-emu";
    public const string Component = "emu-target";
    public const int DefaultMaxEmuAttempts = 16, MaxAllowedEmuAttempts = 32;
    public const long MaxTargetPeBytes = 64L << 20;
    public const int MaxInlineHexBytes = 1024, MaxSliceBytes = 65536, MaxReadbackBytes = 32768;
    public const int MaxNativeResponseBytes = 256 * 1024;
}

public sealed record CoEmuLimits(int MaxInstructions = 5_000_000, int MaxMemOps = 20_000_000,
    int TimeoutMs = 3000, long MemoryLimitBytes = 256L << 20,
    long MaxTargetPeBytes = CoEmuContract.MaxTargetPeBytes, long FreeDiskFloor = 512L << 20)
{
    public void Validate()
    {
        if (MaxInstructions is < 1 or > 5_000_000 || MaxMemOps is < 1 or > 20_000_000 ||
            TimeoutMs is < 50 or > 3000 || MemoryLimitBytes is < (128L << 20) or > (512L << 20) ||
            MaxTargetPeBytes is < 1 or > CoEmuContract.MaxTargetPeBytes || FreeDiskFloor < (512L << 20))
            throw new InvalidDataException("invalid-emu-limits");
    }
}

public sealed record CoEmuSampleFile(string RelativePath, [property: JsonIgnore] string SourcePath,
    long Bytes, string Sha256, string Kind);
public sealed record CoEmuPlan([property: JsonIgnore] string SourceRoot, CoEmuSampleFile[] Files, string[] Warnings)
{
    [JsonIgnore]
    internal IReadOnlyDictionary<string, CoPackageProof>? InitialProofs { get; init; }
}

public sealed record CoEmuLimitOverrides(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxInstructions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaxMemOps = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TimeoutMs = null);
public sealed record CoEmuInput([property: JsonRequired] string Id, [property: JsonRequired] string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Hex = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RelPath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Offset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Length = null);
public sealed record CoEmuBuffer([property: JsonRequired] int Size,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InitHex = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? InitFromInput = null);
public sealed record CoEmuArgument([property: JsonRequired] string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? Offset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? Rva = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? Value = null);
public sealed record CoEmuCall([property: JsonRequired] uint EntryRva, [property: JsonRequired] string CallingConvention,
    [property: JsonRequired] CoEmuArgument[] Args,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoEmuArgument? ThisArg = null);
public sealed record CoEmuMemoryWrite([property: JsonRequired] uint Rva, [property: JsonRequired] string Hex);
public sealed record CoEmuReadback([property: JsonRequired] string Kind, [property: JsonRequired] int Length,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? Rva = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] uint? Offset = null);

public sealed record CoEmuRequestSpec([property: JsonRequired] string TargetPe,
    [property: JsonRequired] CoEmuCall[] Calls,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoEmuLimitOverrides? Limits = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? AllowMemoryCrt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoEmuInput[]? Inputs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoEmuBuffer? Output = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoEmuBuffer? Scratch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoEmuMemoryWrite[]? MemoryWrites = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CoEmuReadback[]? Readbacks = null)
{
    public bool IsValid()
    {
        if (!CoEmuPlanBuilder.IsRelative(TargetPe) || Calls is not { Length: >= 1 and <= 3 } ||
            Inputs is { Length: > 2 } || MemoryWrites is { Length: > 8 } || Readbacks is { Length: > 4 } ||
            Limits?.MaxInstructions is < 1 or > 5_000_000 || Limits?.MaxMemOps is < 1 or > 20_000_000 ||
            Limits?.TimeoutMs is < 50 or > 3000) return false;
        int hexLeft = CoEmuContract.MaxInlineHexBytes;
        bool Hex(string? value, int max, bool empty = true)
        {
            if (value == null || (!empty && value.Length == 0) || value.Length % 2 != 0 ||
                value.Length / 2 > Math.Min(hexLeft, max) || !value.All(char.IsAsciiHexDigit)) return false;
            hexLeft -= value.Length / 2;
            return true;
        }
        var lengths = new Dictionary<string, int>(StringComparer.Ordinal);
        var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in Inputs ?? [])
        {
            if (input == null || input.Id is not { Length: >= 1 and <= 16 } ||
                !input.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') || !identifiers.Add(input.Id))
                return false;
            if (input.Kind == "hex")
            {
                if (input.RelPath != null || input.Offset != null || input.Length != null ||
                    !Hex(input.Hex, CoEmuContract.MaxInlineHexBytes)) return false;
                lengths.Add(input.Id, input.Hex!.Length / 2);
            }
            else if (input.Kind == "file-slice")
            {
                if (input.Hex != null || !CoEmuPlanBuilder.IsRelative(input.RelPath) || input.Offset is not >= 0 ||
                    input.Length is not (>= 1 and <= CoEmuContract.MaxSliceBytes) ||
                    input.Offset > long.MaxValue - input.Length) return false;
                lengths.Add(input.Id, input.Length.Value);
            }
            else return false;
        }
        bool Buffer(CoEmuBuffer? buffer, int max, bool output)
        {
            if (buffer == null) return true;
            if (buffer.Size < 0 || buffer.Size > max) return false;
            if (buffer.InitFromInput != null)
                return output && buffer.InitHex == null && lengths.ContainsKey(buffer.InitFromInput);
            return buffer.InitHex == null || Hex(buffer.InitHex, buffer.Size);
        }
        if (!Buffer(Output, 65536, true) || !Buffer(Scratch, 4096, false)) return false;
        foreach (var write in MemoryWrites ?? [])
            if (write == null || !Hex(write.Hex, 4096, false) ||
                (ulong)write.Rva + (uint)(write.Hex.Length / 2) > (1UL << 32)) return false;
        bool Arg(CoEmuArgument? a, bool isThis)
        {
            if (a == null) return false;
            if (a.Kind == "const") return a.Value != null && a.Id == null && a.Offset == null && a.Rva == null;
            if (a.Kind == "image-rva") return a.Rva != null && a.Id == null && a.Offset == null && a.Value == null;
            if (a.Rva != null || a.Value != null) return false;
            if (isThis) return a.Kind == "scratch" && a.Id == null && (a.Offset ?? 0) < (Scratch?.Size ?? 0);
            if (a.Kind is "input-ptr" or "input-len")
                return a.Id != null && lengths.TryGetValue(a.Id, out int length) &&
                    (a.Kind == "input-len" ? a.Offset == null : (a.Offset ?? 0) < length);
            if (a.Id != null) return false;
            return a.Kind switch
            {
                "output-ptr" => (a.Offset ?? 0) < (Output?.Size ?? 0),
                "scratch-ptr" => (a.Offset ?? 0) < (Scratch?.Size ?? 0),
                "output-len" or "scratch-len" => a.Offset == null,
                _ => false
            };
        }
        foreach (var call in Calls)
        {
            if (call == null || call.CallingConvention is not ("cdecl" or "stdcall" or "thiscall") ||
                call.Args is not { Length: <= 8 } ||
                (call.CallingConvention == "thiscall" ? !Arg(call.ThisArg, true) : call.ThisArg != null) ||
                !call.Args.All(a => Arg(a, false))) return false;
        }
        int readLeft = CoEmuContract.MaxReadbackBytes;
        foreach (var read in Readbacks ?? [])
        {
            if (read == null || read.Length < 1 || read.Length > readLeft) return false;
            readLeft -= read.Length;
            ulong end = (ulong)(read.Offset ?? 0) + (uint)read.Length;
            if (read.Kind == "image-rva")
            {
                if (read.Id != null || read.Rva == null || read.Rva.Value + end > (1UL << 32)) return false;
                continue;
            }
            if (read.Rva != null) return false;
            int size = read.Kind switch
            {
                "input" when read.Id != null && lengths.TryGetValue(read.Id, out int n) => n,
                "output" when read.Id == null => Output?.Size ?? 0,
                "scratch" when read.Id == null => Scratch?.Size ?? 0,
                _ => -1
            };
            if (size < 0 || end > (uint)size) return false;
        }
        return true;
    }

    public CoEmuLimits EffectiveLimits(CoEmuLimits approved)
    {
        approved.Validate();
        var effective = approved with
        {
            MaxInstructions = Limits?.MaxInstructions ?? approved.MaxInstructions,
            MaxMemOps = Limits?.MaxMemOps ?? approved.MaxMemOps,
            TimeoutMs = Limits?.TimeoutMs ?? approved.TimeoutMs
        };
        effective.Validate();
        if (effective.MaxInstructions > approved.MaxInstructions || effective.MaxMemOps > approved.MaxMemOps ||
            effective.TimeoutMs > approved.TimeoutMs) throw new InvalidDataException("invalid-request");
        return effective;
    }

    public string? ValidateAgainst(CoEmuPlan plan, CoEmuLimits approved)
    {
        if (!IsValid()) return "invalid-request";
        try { EffectiveLimits(approved); }
        catch (InvalidDataException) { return "invalid-request"; }
        CoEmuSampleFile? Find(string path) => plan.Files.FirstOrDefault(f =>
            string.Equals(f.RelativePath, path.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
        var target = Find(TargetPe);
        if (target == null) return "out-of-scope";
        if (target.Kind == "pe-x64") return "unsupported-arch";
        if (target.Kind != "pe-x86" || target.Bytes <= 0 || target.Bytes > approved.MaxTargetPeBytes) return "invalid-pe";
        foreach (var input in Inputs ?? [])
        {
            if (input.Kind != "file-slice") continue;
            var file = Find(input.RelPath!);
            if (file == null) return "out-of-scope";
            if (input.Offset > file.Bytes || input.Length > file.Bytes - input.Offset) return "input-range";
        }
        return null;
    }
}

public sealed record CoEmuTarget(string RelativePath, string Sha256Prefix, string Arch = "x86");
public sealed record CoEmuEffectiveLimits(int MaxInstructions, int MaxMemOps, int TimeoutMs);
public sealed record CoEmuCallResult(uint EntryRva, uint Eax, uint Edx, uint Esp, long InsnCount, long MemOps, string StopReason);
public sealed record CoEmuReadbackResult(int Index, int Length, string Hex, string Sha256);

public sealed record CoEmuReport(bool Ok, string Code, string StopReason, string StopDetail, long ElapsedMs,
    long InsnCount, long MemOps, bool AllowMemoryCrt, CoEmuTarget Target, CoEmuEffectiveLimits EffectiveLimits,
    CoEmuCallResult[] Calls, CoEmuReadbackResult[] Readbacks, string[] Warnings)
{
    public int SchemaVersion => 1;
    public string Mode => CoEmuContract.Action;
    public string IsolationMode => "appcontainer-zero-cap";

    private static readonly HashSet<string> FailureCodes = new(StringComparer.Ordinal)
    {
        "invalid-request", "invalid-pe", "invalid-entry", "invalid-path", "input-range", "input-read-failed",
        "path-open-failed", "path-name-failed", "path-name-mismatch", "unsafe-path", "import-hit", "wx-violation",
        "unmapped-read", "unmapped-write", "unmapped-fetch", "privileged-insn", "int-denied", "syscall-denied",
        "mem-op-limit", "insn-limit", "timeout", "stack-imbalance", "rwx-section-unsupported", "heap-invalid-free",
        "heap-limit", "image-base-conflict", "cpu-fault", "response-too-large", "internal-error", "sha256-self-test"
    };

    public static CoEmuReport ParseNative(ReadOnlyMemory<byte> raw, int exitCode, CoEmuSampleFile target,
        CoEmuRequestSpec request, CoEmuLimits effectiveLimits)
    {
        static InvalidDataException Invalid() => new("invalid-emu-report");
        static void Shape(JsonElement value, params string[] keys)
        {
            if (value.ValueKind != JsonValueKind.Object || value.GetPropertyCount() != keys.Length ||
                keys.Any(k => !value.TryGetProperty(k, out _))) throw Invalid();
        }
        static string Text(JsonElement value, string key) => value.GetProperty(key).GetString() ?? throw Invalid();
        static long Number(JsonElement value, string key, long limit)
        {
            long n = value.GetProperty(key).GetInt64();
            return n >= 0 && n <= limit ? n : throw Invalid();
        }
        try
        {
            if (raw.Length is < 2 or > CoEmuContract.MaxNativeResponseBytes || raw.Span[^1] != (byte)'\n' ||
                raw.Span[..^1].Contains((byte)'\n') || raw.Span[..^1].Contains((byte)'\r')) throw Invalid();
            using var doc = JsonDocument.Parse(raw[..^1], new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            var v = doc.RootElement;
            Shape(v, "ok", "code", "stopReason", "stopDetail", "elapsedMs", "insnCount", "memOps", "calls", "readbacks");
            bool ok = v.GetProperty("ok").GetBoolean();
            string code = Text(v, "code"), stop = Text(v, "stopReason"), detail = Text(v, "stopDetail");
            if (exitCode == 0 ? !ok || code != "ok" || stop != "returned" :
                exitCode != 3 || ok || code != stop || !FailureCodes.Contains(code)) throw Invalid();
            // Diagnostic text is never a source of file paths or arbitrary native messages.
            if (detail.Length > 256 || detail.Any(c => c < 32 || c > 126 || c is ':' or '/' or '\\') ||
                !string.IsNullOrEmpty(detail) && !string.IsNullOrEmpty(Environment.UserName) &&
                System.Text.RegularExpressions.Regex.IsMatch(detail,
                    @"(?<![A-Za-z0-9_])" + System.Text.RegularExpressions.Regex.Escape(Environment.UserName) + @"(?![A-Za-z0-9_])",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)) throw Invalid();
            long elapsed = Number(v, "elapsedMs", int.MaxValue);
            long instructions = Number(v, "insnCount", effectiveLimits.MaxInstructions);
            long memOps = Number(v, "memOps", effectiveLimits.MaxMemOps);
            var calls = new List<CoEmuCallResult>();
            foreach (var c in v.GetProperty("calls").EnumerateArray())
            {
                Shape(c, "entryRva", "eax", "edx", "esp", "insnCount", "memOps", "stopReason");
                if (calls.Count >= request.Calls.Length || calls.Count > 0 && calls[^1].StopReason != "returned") throw Invalid();
                uint entry = c.GetProperty("entryRva").GetUInt32();
                if (entry != request.Calls[calls.Count].EntryRva) throw Invalid();
                string reason = Text(c, "stopReason");
                if (reason != "returned" && (ok || reason != code || !FailureCodes.Contains(reason))) throw Invalid();
                long ci = Number(c, "insnCount", instructions), cm = Number(c, "memOps", memOps);
                if (calls.Count > 0 && (ci < calls[^1].InsnCount || cm < calls[^1].MemOps)) throw Invalid();
                calls.Add(new(entry, c.GetProperty("eax").GetUInt32(), c.GetProperty("edx").GetUInt32(),
                    c.GetProperty("esp").GetUInt32(), ci, cm, reason));
            }
            if (ok && calls.Count != request.Calls.Length) throw Invalid();
            var readbacks = new List<CoEmuReadbackResult>();
            foreach (var r in v.GetProperty("readbacks").EnumerateArray())
            {
                Shape(r, "index", "length", "hex", "sha256");
                int index = r.GetProperty("index").GetInt32(), length = r.GetProperty("length").GetInt32();
                string hex = Text(r, "hex"), sha = Text(r, "sha256");
                if (!ok || index != readbacks.Count || request.Readbacks == null || index >= request.Readbacks.Length ||
                    length != request.Readbacks[index].Length || length < 1 || length > CoEmuContract.MaxReadbackBytes ||
                    hex.Length != 2 * length || !hex.All(char.IsAsciiHexDigit) || sha.Length != 64 ||
                    !sha.Equals(Convert.ToHexStringLower(SHA256.HashData(Convert.FromHexString(hex))), StringComparison.OrdinalIgnoreCase))
                    throw Invalid();
                readbacks.Add(new(index, length, hex, sha.ToLowerInvariant()));
            }
            if (ok && readbacks.Count != (request.Readbacks?.Length ?? 0)) throw Invalid();
            if (!CoEmuPlanBuilder.IsRelative(target.RelativePath) || target.Sha256.Length != 64 ||
                !target.Sha256.All(char.IsAsciiHexDigit)) throw Invalid();
            return new(ok, code, stop, detail, elapsed, instructions, memOps, request.AllowMemoryCrt == true,
                new(target.RelativePath, target.Sha256[..16].ToLowerInvariant()),
                new(effectiveLimits.MaxInstructions, effectiveLimits.MaxMemOps, effectiveLimits.TimeoutMs),
                calls.ToArray(), readbacks.ToArray(), []);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException
            or ArgumentException or OverflowException) { throw Invalid(); }
    }
}
