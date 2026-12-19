using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

/// <summary>Ephemeral, edition-bound data. Deliberately not an IXp3PayloadProfile or a serializable catalog entry.</summary>
internal sealed class Xp3Hxv4CompatProfile(string source, string editionId, string bootstrapSha256, string jsonSha256,
    byte[] key, byte[] nonce0, byte[] nonce1, Xp3DripProgram program)
{
    internal string Source { get; } = source;
    internal string EditionId { get; } = editionId;
    internal string BootstrapSha256 { get; } = bootstrapSha256;
    internal string JsonSha256 { get; } = jsonSha256;
    internal byte[] Key { get; } = key;
    internal byte[] Nonce0 { get; } = nonce0;
    internal byte[] Nonce1 { get; } = nonce1;

    internal void Transform(Span<byte> data, ulong key, int filterFlag, CancellationToken token = default) =>
        program.Transform(data, key, filterFlag, token);

    internal Xp3DripProgram.ChunkTransform Prepare(ulong key, int filterFlag) => program.Prepare(key, filterFlag);
}

internal static class Xp3CoCompatProfile
{
    internal const string External = "external-drip-json";
    internal const string Worker = "isolated-worker-derived";
    internal const int MaxJsonBytes = 2 * 1024 * 1024;

    internal static Xp3Hxv4CompatProfile ReadExternal(string path, string editionId, string bootstrapSha256)
    {
        string input = AgentPaths.Input(path, directory: false);
        BlindRoundPaths.Current?.CheckInput(input);
        using var stream = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read);
        long size = stream.Length;
        CheckSize(size);
        var bytes = new byte[(int)size];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Drip 配置读取期间发生变化。");
        return Parse(bytes, editionId, bootstrapSha256, External);
    }

    internal static Xp3Hxv4CompatProfile Parse(byte[] json, string editionId, string bootstrapSha256, string source)
    {
        CheckSize(json.Length);
        if (source is not (External or Worker)) throw new InvalidDataException("Drip 配置来源无效。");
        // Only the caller's verified edition and bootstrap digest bind this conversion.
        if (!IsHex(editionId, 32) || !IsHex(bootstrapSha256, 64))
            throw new InvalidDataException("Drip 配置缺少有效发行版或组件摘要。");
        try
        {
            var utf8 = json.AsMemory(json.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0);
            _ = new UTF8Encoding(false, true).GetCharCount(utf8.Span);
            using var doc = JsonDocument.Parse(utf8, new() { MaxDepth = 6, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            CheckFields(root, lane: false);
            byte[] key = Bytes(root, "hxv4_key", 32);
            byte[] nonce0 = Bytes(root, "hxv4_nonce0", 24);
            byte[] nonce1 = Bytes(root, "hxv4_nonce1", 24);
            var holder = Words(root, "holder_words", 6, 64);
            var context = Words(root, "context_u32", 1, 65536);
            var array = ArrayField(root, "lanes", 128, 128);
            var lanes = new Xp3DripProgram.Instruction[128][];
            int index = 0;
            foreach (var lane in array.EnumerateArray())
            {
                CheckFields(lane, lane: true);
                if (lane.TryGetProperty("index", out var label) && Word(label) != index)
                    throw new InvalidDataException("Drip lane 序号重复、越界或错位。");
                var rows = ArrayField(lane, "records", 1, Xp3DripProgram.MaxSteps);
                var instructions = new Xp3DripProgram.Instruction[rows.GetArrayLength()];
                int position = 0;
                foreach (var row in rows.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 2)
                        throw new InvalidDataException("Drip 操作记录必须为两个无符号整数。");
                    instructions[position++] = new(Word(row[0]), (Xp3DripProgram.Op)Word(row[1]));
                }
                Xp3DripProgram.Validate(instructions, context.Length);
                lanes[index++] = instructions;
            }
            return new(source, editionId.ToUpperInvariant(), bootstrapSha256.ToUpperInvariant(),
                Convert.ToHexString(SHA256.HashData(json)), key, nonce0, nonce1, new(holder, context, lanes));
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            throw new InvalidDataException("Drip 配置的 UTF-8、JSON 结构或字段无效。", error);
        }
    }

    private static void CheckSize(long size)
    {
        if (size is <= 0 or > MaxJsonBytes) throw new InvalidDataException("Drip 配置为空或超过 2 MiB。");
    }

    // Exporters may include diagnostic addresses. They are never dereferenced or used for opcode resolution.
    private static void CheckFields(JsonElement obj, bool lane)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Drip 配置或 lane 必须为对象。");
        foreach (var property in obj.EnumerateObject())
        {
            if (lane)
            {
                if (property.Name is "index" or "records") continue;
                if (property.Name is "begin_va" or "end_va" or "current_va" or "ctx_va")
                {
                    _ = Word(property.Value);
                    continue;
                }
            }
            else
            {
                if (property.Name is "holder_words" or "context_u32" or "lanes" or "hxv4_key" or "hxv4_nonce0" or "hxv4_nonce1") continue;
                if (property.Name == "version" && Word(property.Value) == 1) continue;
                if (property.Name == "source_module" && property.Value.ValueKind == JsonValueKind.String &&
                    property.Value.GetString() is { Length: <= 1024 }) continue;
                if (property.Name is "source_module_base" or "manager_va" or "drip_impl_va" or "context_va" or "callback_rva_base")
                {
                    _ = Word(property.Value);
                    continue;
                }
            }
            throw new InvalidDataException("Drip 配置含未知字段、版本或元数据。");
        }
    }

    private static bool IsHex(string? text, int length) => text?.Length == length && text.All(char.IsAsciiHexDigit);

    private static byte[] Bytes(JsonElement root, string name, int count)
    {
        if (!root.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.String ||
            field.GetString() is not string hex || !IsHex(hex, count * 2))
            throw new InvalidDataException($"Drip {name} 必须为 {count} 字节十六进制字符串。");
        return Convert.FromHexString(hex);
    }

    private static JsonElement ArrayField(JsonElement parent, string name, int min, int max)
    {
        if (!parent.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array ||
            array.GetArrayLength() < min || array.GetArrayLength() > max)
            throw new InvalidDataException($"Drip {name} 长度必须在 {min} 至 {max} 之间。");
        return array;
    }

    private static uint Word(JsonElement field) => field.ValueKind == JsonValueKind.Number && field.TryGetUInt32(out uint word)
        ? word : throw new InvalidDataException("Drip 操作数或上下文不是 32 位无符号整数。");

    private static uint[] Words(JsonElement root, string name, int min, int max) =>
        ArrayField(root, name, min, max).EnumerateArray().Select(Word).ToArray();
}
