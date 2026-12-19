// Adapted from morkt/GARbro, ArcFormats/KiriKiri/{ChainReactionCrypt,CryptAlgorithms,MoreCrypt}.cs.
// GARbro2 v148 companion names and field layouts were checked against static metadata.
// Copyright (C) 2016-2018 by morkt
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to
// deal in the Software without restriction, including without limitation the
// rights to use, copy, modify, merge, publish, distribute, sublicense, and/or
// sell copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS
// IN THE SOFTWARE.

using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using static BlueBox.Core.Xp3ClassicKind;

namespace BlueBox.Core;

internal sealed partial record Xp3ClassicParameters
{
    public string? ListBin { get; init; }
    public string? FileListName { get; init; }
    public string? CharMap { get; init; }
    public string? LayerNameSuffix { get; init; }

    // Never carry a previous archive's names or thresholds into the catalog.
    [JsonIgnore] internal IReadOnlyDictionary<uint, uint>? Thresholds { get; init; }
    [JsonIgnore] internal IReadOnlyDictionary<string, string>? CompanionMap { get; init; }
    [JsonIgnore] internal bool HasCompanion => Thresholds is { Count: > 0 } || CompanionMap is { Count: > 0 };
    [JsonIgnore] internal bool HasCompanionParameters => Kind is ChainReactionCrypt or HachukanoCrypt or
        ChocolatCrypt or XanaduCrypt or SisMikoCrypt or PureMoreCrypt or RhapsodyCrypt;
}

internal static class Xp3ClassicCompanions
{
    internal const int MaxBytes = 4 * 1024 * 1024;
    internal const int MaxRecords = 100_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static bool InvalidNameChar(char c) =>
        char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|';

    private static bool IsLeaf(string? name) =>
        name is { Length: > 0 and <= 255 } && name[^1] is not (' ' or '.') && !name.Any(InvalidNameChar);

    internal static bool Valid(Xp3ClassicParameters p) => p.Kind switch
    {
        ChainReactionCrypt or HachukanoCrypt or ChocolatCrypt or XanaduCrypt or SisMikoCrypt =>
            p.FileListName == null && p.CharMap == null && p.LayerNameSuffix == null &&
            (p.ListBin is null or "plugin/list.bin" or "plugins/list.txt" || IsLeaf(p.ListBin)),
        RhapsodyCrypt => IsLeaf(p.FileListName) && p.ListBin == null && p.CharMap == null && p.LayerNameSuffix == null,
        PureMoreCrypt => IsLeaf(p.FileListName) && p.ListBin == null &&
            p.CharMap is { Length: 256 } map && !map.Any(InvalidNameChar) &&
            !map.Any(char.IsSurrogate) && map.Distinct().Count() == 256 &&
            (p.LayerNameSuffix == null || p.LayerNameSuffix.Length <= 128 && !p.LayerNameSuffix.Any(char.IsControl)),
        _ => p.ListBin == null && p.FileListName == null && p.CharMap == null && p.LayerNameSuffix == null
    };

    // Directory components in GARbro's m_list_bin are archive paths only. Loose
    // lookup always receives a validated leaf, even for the two built-in paths.
    internal static IEnumerable<string> CompanionNames(Xp3ClassicParameters p)
    {
        if (!p.HasCompanionParameters) yield break;
        if (p.Kind is PureMoreCrypt or RhapsodyCrypt)
        {
            if (IsLeaf(p.FileListName)) yield return p.FileListName!;
            yield break;
        }
        if (p.Kind is XanaduCrypt or SisMikoCrypt) yield return "list2.txt";
        string name = p.ListBin ?? (p.Kind == ChainReactionCrypt ? "plugin/list.bin" : "plugins/list.txt");
        if (name is "plugin/list.bin" or "plugins/list.txt")
        {
            yield return name;
            yield return name[(name.IndexOf('/') + 1)..];
        }
        else if (IsLeaf(name)) yield return name;
    }

    internal static bool IsCompanion(Xp3ClassicParameters p, string name) =>
        CompanionNames(p).Contains(name.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);

    internal static Xp3ClassicParameters Bind(Xp3ClassicParameters p, Func<string, int, byte[]?> readLoose,
        Func<string, int, byte[]?> readEmbedded, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (p.HasCompanion) p = p with { Thresholds = null, CompanionMap = null };
        if (!Valid(p)) return p;
        try
        {
            // Read the embedded table with the *default* limits, before binding.
            // Never mix records from more than one source.
            var names = CompanionNames(p).ToArray();
            byte[]? bytes = null;
            foreach (string name in names)
                if ((bytes = readEmbedded(name, MaxBytes)) != null) break;
            if (bytes == null)
                foreach (string name in names)
                    if (IsLeaf(name) && (bytes = readLoose(name, MaxBytes)) != null) break;
            if (bytes is not { Length: > 0 and <= MaxBytes }) return p;
            if (p.Kind is PureMoreCrypt or RhapsodyCrypt)
                return p with { CompanionMap = ReadNames(p, bytes, token) };
            if (bytes.Length <= 48 && p.Kind is not (XanaduCrypt or SisMikoCrypt)) return p;
            return p with { Thresholds = ReadThresholds(bytes, token) };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return p;
        }
    }

    internal static void Decrypt(Xp3ClassicParameters p, uint hash, long offset, Span<byte> data,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (p.Kind == PureMoreCrypt) return;
        if (p.Kind == RhapsodyCrypt)
        {
            Span<byte> key = stackalloc byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(key, hash);
            BinaryPrimitives.WriteUInt32LittleEndian(key[4..], 0x6E1DA9B2);
            BinaryPrimitives.WriteUInt32LittleEndian(key[8..], 0x0040C800);
            int cursor = (int)(offset % 12);
            for (int i = 0; i < data.Length; i++)
            {
                if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
                data[i] ^= key[cursor++];
                if (cursor == 12) cursor = 0;
            }
            return;
        }

        uint mode = p.Thresholds?.GetValueOrDefault(hash, 512u) ?? 512u;
        uint limit = p.Kind switch
        {
            HachukanoCrypt => mode switch { 1 => 256, 2 => 512, 3 => uint.MaxValue, _ => mode },
            ChocolatCrypt or XanaduCrypt or SisMikoCrypt => mode switch { 0 => 0u, 2 => uint.MaxValue, _ => 256u },
            _ => mode
        };
        if (offset >= limit) return;
        int count = (int)Math.Min(limit - offset, data.Length);
        uint key32 = p.Kind switch
        {
            XanaduCrypt => hash ^ 0xFCFDFEFF,
            SisMikoCrypt => ~BitOperations.RotateRight(hash, 16),
            _ => hash
        };
        int mask = p.Kind switch { XanaduCrypt => 0xFC, SisMikoCrypt => 0, _ => 0xFF };
        for (int i = 0; i < count; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            int pos = unchecked((int)offset + i);
            data[i] ^= (byte)((byte)(key32 >> ((pos & 3) * 8)) ^ (pos & mask));
        }
    }

    internal static uint NameHash(string name)
    {
        uint hash = 0;
        foreach (char c in name)
        {
            int lower = char.ToLowerInvariant(c);
            hash = unchecked(0x1000193u * hash) ^ (byte)lower;
            hash = unchecked(0x1000193u * hash) ^ (byte)(lower >> 8);
        }
        return hash;
    }

    // In the absence of a known extension, the name list must independently
    // corroborate the name hash. An arbitrary 12-byte string is not a fingerprint.
    internal static string? RhapsodyName(ReadOnlySpan<byte> raw, Xp3ClassicParameters? p = null)
    {
        if (raw.Length != 12) return null;
        uint key = BinaryPrimitives.ReadUInt32LittleEndian(raw);
        uint hash = BinaryPrimitives.ReadUInt32LittleEndian(raw[4..]) ^ key;
        uint extension = BinaryPrimitives.ReadUInt32LittleEndian(raw[8..]) ^ key;
        string? suffix = extension switch
        {
            0x01854675 => ".png", 0x03D435DE => ".map", 0x2D1F13E0 => ".asd",
            0x482F4319 => ".tjs", 0x58924012 => ".txt", 0xB01C48CA => ".ks",
            0xC0F7DFB2 => ".wav", 0xE3A31D19 => ".jpg", 0xE7F3FEEB => ".ogg",
            // The v148 name list also contains two .tft files and one .cur file.
            0x74000458 => ".tft", 0x2832B826 => ".cur",
            _ => null
        };
        string id = hash.ToString("X8", CultureInfo.InvariantCulture);
        if (p?.CompanionMap?.TryGetValue(id, out var mapped) == true && NameHash(Path.GetExtension(mapped)) == extension)
            return mapped;
        return suffix == null ? null : id + suffix;
    }

    internal static string MapName(Xp3ClassicParameters p, string name)
    {
        if (p.CompanionMap == null) return name;
        if (p.Kind == PureMoreCrypt && name.Length == 36)
            return p.CompanionMap.GetValueOrDefault(name, name);
        if (p.Kind == RhapsodyCrypt && name.Length > 9 && name[8] == '.' &&
            p.CompanionMap.TryGetValue(name[..8], out string? mapped) &&
            name.AsSpan(8).Equals(Path.GetExtension(mapped), StringComparison.OrdinalIgnoreCase)) return mapped;
        return name;
    }

    internal static string PureMoreName(Xp3ClassicParameters p, string line)
    {
        int comma = line.IndexOf(',');
        string stem = comma < 0 ? line : line[..comma];
        if (stem.LastIndexOf('.') is >= 0 and var dot) stem = stem[..dot];
        if (comma >= 0) stem += p.LayerNameSuffix;
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.Unicode.GetBytes(stem), digest);
        Span<char> encoded = stackalloc char[36];
        for (int i = 0; i < digest.Length; i++) encoded[i] = p.CharMap![digest[i]];
        ".tlg".CopyTo(encoded[32..]);
        return new string(encoded);
    }

    private static Dictionary<string, string>? ReadNames(Xp3ClassicParameters p, byte[] data, CancellationToken token)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in Lines(data, token))
        {
            if (line.Length == 0) continue;
            int comma = p.Kind == PureMoreCrypt ? line.IndexOf(',') : -1;
            string name = comma < 0 ? line : line[..comma];
            if (name.Length > 1024 || !name.Split('/').All(IsLeaf)) return null;
            string id = p.Kind == PureMoreCrypt ? PureMoreName(p, line) : NameHash(name).ToString("X8", CultureInfo.InvariantCulture);
            if (!names.TryAdd(id, name) && names[id] != name) return null;
        }
        return names.Count == 0 ? null : names;
    }

    private static IEnumerable<string> Lines(byte[] bytes, CancellationToken token)
    {
        using var input = new StringReader(StrictUtf8.GetString(bytes).TrimStart('\uFEFF'));
        int count = 0;
        while (input.ReadLine() is string line)
        {
            token.ThrowIfCancellationRequested();
            if (++count > MaxRecords || line.Length > 2048 || line.Contains('\0'))
                throw new InvalidDataException("Invalid XP3 companion record.");
            yield return line;
        }
    }

    private static Dictionary<uint, uint>? ReadThresholds(byte[] data, CancellationToken token)
    {
        if (!data.AsSpan().StartsWith("\"\r\n"u8))
            for (int i = 0; i < 3; i++)
                data = DecodeLayer(data, token);
        var limits = new Dictionary<uint, uint>();
        foreach (string line in Lines(data, token))
        {
            if (line.Length == 0 || line[0] != '0') continue;
            var row = line.AsSpan();
            int sep = row.IndexOf(',');
            if (sep < 1 || !Number(row[..sep], out uint hash)) return null;
            row = row[(sep + 1)..];
            int end = row.IndexOf(',');
            if (!Number(end < 0 ? row : row[..end], out uint limit)) return null;
            if (!limits.TryAdd(hash, limit) && limits[hash] != limit) return null;
        }
        return limits.Count == 0 ? null : limits;

        static bool Number(ReadOnlySpan<char> text, out uint value)
        {
            text = text.Trim();
            bool hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            return uint.TryParse(hex ? text[2..] : text, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out value);
        }
    }

    private static byte[] DecodeLayer(ReadOnlySpan<byte> data, CancellationToken token)
    {
        const int headerSize = 48;
        if (data.Length <= headerSize) throw new InvalidDataException();
        Span<byte> header = stackalloc byte[headerSize];
        DecodeDpd(data[..headerSize], header, token);
        int packed = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header[16..]);
        if (packed <= 0 || packed > data.Length - headerSize) throw new InvalidDataException();
        var input = data.Slice(headerSize, packed);
        if (header.StartsWith("DPDC"u8))
        {
            byte[] clear = new byte[packed];
            DecodeDpd(input, clear, token);
            return clear;
        }
        if (size is <= 0 or > MaxBytes) throw new InvalidDataException();
        if (header.StartsWith("SZLC"u8))
            return LegacyCompression.Lzss(input, token, size, budget: MaxBytes, completeStream: true);
        if (!header.StartsWith("ELRC"u8)) throw new InvalidDataException();
        int minimum = BinaryPrimitives.ReadInt32LittleEndian(header[28..]);
        if (minimum <= 0) throw new InvalidDataException();
        var output = new byte[size];
        int dst = 0, src = 0;
        while (src < packed)
        {
            token.ThrowIfCancellationRequested();
            byte b = input[src++];
            int count = 1;
            while (count < minimum && src < packed && input[src] == b) { count++; src++; }
            if (count == minimum)
            {
                if (src == packed) throw new InvalidDataException();
                int ctl = input[src++];
                if (ctl > 127 && src == packed) throw new InvalidDataException();
                count += ctl < 128 ? ctl : 128 + ((ctl & 127) << 8) + input[src++];
            }
            if (count > size - dst) throw new InvalidDataException();
            output.AsSpan(dst, count).Fill(b);
            dst += count;
        }
        if (dst != size) throw new InvalidDataException();
        return output;
    }

    private static void DecodeDpd(ReadOnlySpan<byte> source, Span<byte> output, CancellationToken token)
    {
        if (source.Length < 8) throw new InvalidDataException();
        int last = (source.Length & ~3) - 4;
        for (int i = 0; i < last; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            output[i] = (byte)(source[i] ^ source[i + 4]);
        }
        for (int i = 0; i < 4; i++) output[last + i] = (byte)(source[last + i] ^ output[i]);
        source[(last + 4)..].CopyTo(output[(last + 4)..]);
    }
}
