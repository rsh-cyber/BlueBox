using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;

namespace BlueBox.Core;

internal static partial class Xp3CxGarbroProfiles
{
    internal const int MaxExpandedBytes = 16 * 1024 * 1024;
    private const string KiriKiri = "GameRes.Formats.KiriKiri.";
    private const string CxEncryption = KiriKiri + "CxEncryption";
    private const string CxScheme = KiriKiri + "CxScheme";
    private const string NekoWorksCrypt = KiriKiri + "NekoWorksCrypt";

    internal static Xp3CxCatalog.SourceProfiles Read(byte[] container, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Require(container.Length is >= 18 and <= Xp3CxCatalog.MaxFormatsBytes &&
            container.AsSpan(0, 8).SequenceEqual("GARbroDB"u8), "GARbroDB 文件头无效。");
        int version = BinaryPrimitives.ReadInt32LittleEndian(container.AsSpan(8));
        Require(version > 0, "GARbroDB 版本号无效。");
        var reader = new NrbfReader(Expand(container, token), token);
        if (reader.Read() is not ClassNode root || root.Layout.Name != "GameRes.SchemeDataBase" ||
            !reader.HasLibrary(root, "GameRes") || !root.TryGet("Version", out var dbVersion) ||
            dbVersion.Primitive != 8 || dbVersion.Data != (uint)version)
            throw new InvalidDataException("GARbroDB 根记录或版本号无效。");

        var profiles = new List<IXp3PayloadProfile>();
        ClassNode? xp3 = null;
        foreach (var (tag, value) in StringDictionary(reader, root, "SchemeMap", "GameRes.ResourceScheme", 1024))
        {
            token.ThrowIfCancellationRequested();
            if (tag != "XP3") continue;
            if (reader.Resolve(value) is not ClassNode xp3Node || xp3Node.Layout.Name != KiriKiri + "Xp3Scheme" ||
                !reader.HasLibrary(xp3Node, "ArcFormats"))
                throw new InvalidDataException("GARbroDB XP3 配置组结构无效。");
            xp3 = xp3Node;
        }
        if (xp3 == null) return new(profiles, 0);

        int rejected = 0;
        var byteXorProfiles = new List<IXp3PayloadProfile>();
        foreach (var (title, value) in StringDictionary(reader, xp3, "KnownSchemes", KiriKiri + "ICrypt", 4096))
        {
            token.ThrowIfCancellationRequested();
            if (reader.Resolve(value) is not ClassNode profile) { rejected++; continue; }
            Xp3ByteXorKind? kind = profile.Layout.Name switch
            {
                KiriKiri + "XorCrypt" => Xp3ByteXorKind.XorCrypt,
                KiriKiri + "HashCrypt" => Xp3ByteXorKind.HashCrypt,
                KiriKiri + "HybridCrypt" => Xp3ByteXorKind.HybridCrypt,
                KiriKiri + "FestivalCrypt" => Xp3ByteXorKind.FestivalCrypt,
                _ => null
            };
            if (kind is { } xor)
            {
                if (ReadByteXorProfile(reader, profile, title, xor) is { } usableXor) byteXorProfiles.Add(usableXor);
                else rejected++;
            }
            else if (profile.Layout.Name is not (CxEncryption or CxScheme or NekoWorksCrypt)) continue;
            else if (ReadProfile(reader, profile, title) is { } usable) profiles.Add(usable);
            else rejected++;
        }
        // Keep admission order for the existing families when the external catalog reaches its limit.
        profiles.AddRange(byteXorProfiles);
        return new(profiles, rejected);
    }

    private static Xp3ByteXorProfile? ReadByteXorProfile(NrbfReader reader, ClassNode profile, string title, Xp3ByteXorKind kind)
    {
        if (!reader.HasLibrary(profile, "ArcFormats") || !Xp3CxCatalog.ValidTitle(title) ||
            profile.TryGet("ICrypt+<ObfuscatedIndex>k__BackingField", out var index) && (index.Primitive != 1 || index.Data != 0))
            return null;

        byte key = 0;
        if (kind == Xp3ByteXorKind.XorCrypt)
        {
            if (!profile.TryGet("m_key", out var field) || field.Primitive != 2) return null;
            key = (byte)field.Data;
        }
        return new(kind, key, title);
    }

    private static IXp3PayloadProfile? ReadProfile(NrbfReader reader, ClassNode profile, string title)
    {
        if (!reader.HasLibrary(profile, "ArcFormats") || !Xp3CxCatalog.ValidTitle(title)) return null;
        if (profile.Layout.Name == NekoWorksCrypt)
        {
            var key = ArrayBytes(reader, profile, "DefaultKey", 2);
            if (key.Length is not (31 or 32)) return null;
            // Legacy records sometimes include an unused 32nd byte.
            return new Xp3NekoProfile { Seed = key[..31].ToArray(), Titles = [title] };
        }

        bool scheme = profile.Layout.Name == CxScheme;
        if (!profile.TryGet(scheme ? "Mask" : "m_mask", out var mask) ||
            !profile.TryGet(scheme ? "Offset" : "m_offset", out var offset) ||
            mask.Primitive != 15 || offset.Primitive != 15 || mask.Data > int.MaxValue || offset.Data > int.MaxValue)
            return null;
        var table = ArrayBytes(reader, profile, "ControlBlock", 15);
        var leaves = ArrayBytes(reader, profile, "PrologOrder", 2);
        var pairs = ArrayBytes(reader, profile, "OddBranchOrder", 2);
        var singles = ArrayBytes(reader, profile, "EvenBranchOrder", 2);
        if (table.Length != 4096 || leaves.Length != 3 || pairs.Length != 6 || singles.Length != 8)
            return null;
        return Xp3CxCatalog.CreateCx((int)mask.Data, (int)offset.Data, leaves.ToArray(),
            pairs.ToArray(), singles.ToArray(), table.ToArray(), [title]);
    }

    private static ReadOnlyMemory<byte> ArrayBytes(NrbfReader reader, ClassNode entry, string field, byte primitive) =>
        entry.TryGet(field, out var value) && reader.Resolve(value) is ArrayNode array &&
        array.IsVector && array.Element.Kind == 0 && array.Element.Primitive == primitive ? array.Data : default;

    private static IEnumerable<(string Key, Value Value)> StringDictionary(NrbfReader reader, ClassNode owner,
        string field, string itemType, int maxItems)
    {
        if (!owner.TryGet(field, out var objectValue) || reader.Resolve(objectValue) is not ClassNode dictionary ||
            dictionary.Layout.Library != 0 || !StringKeyedType(dictionary.Layout.Name, "Dictionary", itemType) ||
            !dictionary.TryGet("HashSize", out var hashSize) || hashSize.Primitive != 8 || hashSize.Data > int.MaxValue)
            throw new InvalidDataException("GARbroDB 字典结构无效。");
        if (!dictionary.TryGet("KeyValuePairs", out var pairs) || pairs.IsNull)
        {
            Require(hashSize.Data == 0, "GARbroDB 字典项缺失。");
            yield break;
        }
        if (reader.Resolve(pairs) is not ArrayNode { IsVector: true, Items: { } items, Element: { Kind: 3, Name: { } type } } ||
            !StringKeyedType(type, "KeyValuePair", itemType) || items.Length > maxItems || items.Length > hashSize.Data)
            throw new InvalidDataException("GARbroDB 字典项超出范围或类型无效。");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (reader.Resolve(item) is not ClassNode pair || pair.Layout.Library != 0 ||
                !StringKeyedType(pair.Layout.Name, "KeyValuePair", itemType) ||
                !pair.TryGet("key", out var keyValue) || reader.Resolve(keyValue) is not StringNode key ||
                key.Text.Length == 0 || !keys.Add(key.Text) || !pair.TryGet("value", out var value))
                throw new InvalidDataException("GARbroDB 字典键值对无效或重复。");
            yield return (key.Text, value);
        }
    }

    private static bool StringKeyedType(string name, string generic, string valueType)
    {
        string start = $"System.Collections.Generic.{generic}`2[[System.String, ";
        if (!name.StartsWith(start, StringComparison.Ordinal) || !name.EndsWith("]]", StringComparison.Ordinal))
            return false;
        var arguments = name.AsSpan(start.Length, name.Length - start.Length - 2);
        int separator = arguments.IndexOf("],[", StringComparison.Ordinal);
        if (separator <= 0 || arguments[..separator].IndexOfAny('[', ']') >= 0) return false;
        var value = arguments[(separator + 3)..];
        return value.Length > valueType.Length + 2 && value.StartsWith(valueType, StringComparison.Ordinal) &&
            value[valueType.Length..].StartsWith(", ", StringComparison.Ordinal) && value.IndexOfAny('[', ']') < 0;
    }

    private static ReadOnlyMemory<byte> Expand(byte[] container, CancellationToken token)
    {
        using var input = new ZlibInput(container);
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(input, CompressionMode.Decompress, leaveOpen: true))
        {
            var buffer = new byte[64 * 1024];
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int count;
                try { count = zlib.Read(buffer); }
                catch (InvalidDataException ex) { throw new InvalidDataException("GARbroDB zlib 数据无效。", ex); }
                if (count == 0) break;
                Require(output.Length + count <= MaxExpandedBytes, $"GARbroDB 展开数据超过 {MaxExpandedBytes} 字节。");
                output.Write(buffer, 0, count);
            }
        }
        var payload = output.GetBuffer().AsMemory(0, (int)output.Length);
        uint checksum = BinaryPrimitives.ReadUInt32BigEndian(container.AsSpan(container.Length - 4));
        Require(input.Position == input.Length && Checksum(payload.Span, token) == checksum,
            "GARbroDB zlib 数据截断、校验失败或包含多余数据。");
        return payload;
    }

    private static uint Checksum(ReadOnlySpan<byte> payload, CancellationToken token)
    {
        uint a = 1, b = 0;
        while (!payload.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(5552, payload.Length);
            foreach (byte value in payload[..count])
            {
                a += value;
                b += a;
            }
            a %= 65521;
            b %= 65521;
            payload = payload[count..];
        }
        return (b << 16) | a;
    }

    // Reserve the last byte so inflater read-ahead cannot hide data after the zlib member.
    private sealed class ZlibInput(byte[] container) : MemoryStream(container, 12, container.Length - 12, writable: false)
    {
        private int ReadLimit(int requested) => (int)Math.Min(requested, Math.Max(1, Length - Position - 1));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..ReadLimit(buffer.Length)]);
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, ReadLimit(count));
    }

    private static void Require([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
