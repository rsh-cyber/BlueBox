using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class AgentBinaryProbe
{
    private const int ScanBlockBytes = 64 * 1024;
    private const int SignatureOverlapBytes = 11; // The longest signature is 12 bytes.
    private const int XorPreviewBytes = 64;
    private const int XorScoreThreshold = 10;
    private const int StrongXorEvidence = 12;
    private const int CorroboratingXorEvidence = 6;
    private static readonly string[] ResourceExtensions = [
        ".png", ".jpg", ".bmp", ".wav", ".ogg", ".opus", ".mp3", ".txt", ".ks", ".scn", ".tlg", ".gal",
    ];

    internal static AgentResult Probe(string path, string mode, string anchor, long offset, int length,
        int scanBytes, int maxHits, int sampleBytes, bool structHint, CancellationToken token, ProbeOptions options,
        IProgress<WorkProgress>? progress)
    {
        int limit = mode switch
        {
            "slice" => length,
            "signatures" => options.TotalBytes ?? scanBytes,
            "xor-scan" => sampleBytes,
            _ => throw new ArgumentException($"mode 必须为 slice、signatures、xor-scan、range、pixels、manifest、audio、ranges、script 或 script-map，收到 {mode}。"),
        };
        if (anchor is not ("head" or "tail" or "pe-overlay"))
            throw new ArgumentException($"anchor 必须为 head、tail 或 pe-overlay，收到 {anchor}。");
        if (offset < 0) throw new ArgumentException("offset 必须为非负整数。");
        if (length is < 1 or > 4096) throw new ArgumentException("length 必须为 1–4096。");
        if (scanBytes is < 1 or > 67_108_864) throw new ArgumentException("scan-bytes 必须为 1–67108864。");
        if (options.TotalBytes is < 1 or > 134_217_728) throw new ArgumentException("total-bytes 必须为 1–134217728。");
        if (maxHits is < 1 or > 256) throw new ArgumentException("max-hits 必须为 1–256。");
        if (sampleBytes is < 16 or > 65_536) throw new ArgumentException("sample-bytes 必须为 16–65536。");

        token.ThrowIfCancellationRequested();
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
        long fileBytes = input.Length;
        long anchorStart = 0;
        if (anchor == "pe-overlay")
        {
            var layout = PeImageLayout.Inspect(input);
            if (!layout.HasValidHeader || layout.RawSectionEnd <= 0 || layout.RawSectionEnd >= fileBytes)
                throw new InvalidDataException("pe-overlay 锚点需要文件包含有效的 PE Overlay。");
            anchorStart = layout.RawSectionEnd;
        }

        long anchorBytes = fileBytes - anchorStart;
        if (offset > anchorBytes) throw new ArgumentException($"offset 超出锚点的 {anchorBytes} 字节范围。");
        long available = anchorBytes - offset;
        int count = (int)Math.Min(available, limit);
        long start = anchor == "tail" ? available - count : anchorStart + offset;
        input.Position = start;
        return mode switch
        {
            "slice" => Slice(input, path, fileBytes, anchor, offset, start, count, length, structHint),
            "signatures" => ScanSignatures(input, path, fileBytes, anchor, offset, start, count, scanBytes, available > count,
                maxHits, options, token, progress),
            _ => ScanXor(input, path, fileBytes, start, count, token),
        };
    }

    private static AgentResult Slice(FileStream input, string path, long fileBytes, string anchor,
        long requestedOffset, long absoluteOffset, int count, int requestedLength, bool structHint)
    {
        var bytes = new byte[count];
        input.ReadExactly(bytes);
        return new(new
        {
            mode = "slice", path, fileBytes, anchor, requestedOffset, absoluteOffset,
            readBytes = count, truncated = count < requestedLength,
            hex = Convert.ToHexString(bytes), ascii = AgentInspector.PreviewAscii(bytes),
            structHint = structHint ? StructureHints(bytes.AsSpan(0, Math.Min(64, bytes.Length))) : null,
        });
    }

    private static object StructureHints(ReadOnlySpan<byte> prefix)
    {
        var u32Le = new uint[prefix.Length / sizeof(uint)];
        var u32Be = new uint[u32Le.Length];
        var u64Le = new ulong[prefix.Length / sizeof(ulong)];
        for (int i = 0; i < u32Le.Length; i++)
        {
            var value = prefix[(i * sizeof(uint))..];
            u32Le[i] = BinaryPrimitives.ReadUInt32LittleEndian(value);
            u32Be[i] = BinaryPrimitives.ReadUInt32BigEndian(value);
        }
        for (int i = 0; i < u64Le.Length; i++)
            u64Le[i] = BinaryPrimitives.ReadUInt64LittleEndian(prefix[(i * sizeof(ulong))..]);
        return new { u32Le, u32Be, u64Le };
    }

    private static string? MatchSignature(ReadOnlySpan<byte> bytes, long fileBytesRemaining)
    {
        if (MatchXorMagic(bytes) is { } shared) return shared;
        return bytes[0] switch
        {
            0xFF when bytes is [0xFF, 0xD8, 0xFF, 0xE0 or 0xE1 or 0xDB or 0xEE, ..] => "JPEG",
            (byte)'B' when IsBitmap(bytes, fileBytesRemaining) => "BMP",
            (byte)'T' when bytes.StartsWith("TLG0.0"u8) => "TLG",
            (byte)'F' when bytes.StartsWith("FSB5"u8) => "FSB5",
            (byte)'R' when IsRiff(bytes) && bytes[8..].StartsWith("AVI "u8) => "AVI",
            0x04 when bytes is [0x04, 0x22, 0x4D, 0x18, ..] => "LZ4",
            0x78 when IsZlib(bytes) => "ZLIB",
            _ when IsMp4(bytes) => "MP4",
            _ => null,
        };
    }

    private static string? MatchXorMagic(ReadOnlySpan<byte> bytes) => bytes[0] switch
    {
        0x89 when bytes is [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] => "PNG",
        (byte)'O' when bytes.StartsWith("OggS\0\x02"u8) => "OGG",
        (byte)'R' when IsRiff(bytes) && bytes[8..].StartsWith("WAVE"u8) => "WAV",
        (byte)'R' when IsRiff(bytes) && bytes[8..].StartsWith("WEBP"u8) => "WebP",
        (byte)'P' when bytes.StartsWith("PK\x03\x04"u8) => "ZIP",
        (byte)'C' when bytes.StartsWith("CRILAYLA"u8) => "CRILAYLA",
        (byte)'T' when bytes.StartsWith("TLG5.0"u8) || bytes.StartsWith("TLG6.0"u8) => "TLG",
        (byte)'P' when bytes.StartsWith("PSB\0"u8) => "PSB",
        0x28 when bytes is [0x28, 0xB5, 0x2F, 0xFD, ..] => "ZSTD",
        (byte)'G' when bytes.StartsWith("GaleX200"u8) ||
            (bytes.Length >= 7 && bytes.StartsWith("Gale10"u8) && bytes[6] is >= (byte)'3' and <= (byte)'7') => "Gale",
        _ => null,
    };

    private static bool IsRiff(ReadOnlySpan<byte> bytes) => bytes.Length >= 12 && bytes.StartsWith("RIFF"u8);

    private static bool IsBitmap(ReadOnlySpan<byte> bytes, long fileBytesRemaining)
    {
        if (bytes.Length < 10 || !bytes.StartsWith("BM"u8)) return false;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[2..]);
        return size >= 26 && size <= fileBytesRemaining && BinaryPrimitives.ReadUInt32LittleEndian(bytes[6..]) == 0;
    }

    private static bool IsMp4(ReadOnlySpan<byte> bytes) => bytes.Length >= 12 && bytes[4..].StartsWith("ftyp"u8) &&
        char.IsAsciiLetterOrDigit((char)bytes[8]) && char.IsAsciiLetterOrDigit((char)bytes[9]) &&
        char.IsAsciiLetterOrDigit((char)bytes[10]) && char.IsAsciiLetterOrDigit((char)bytes[11]);

    private static bool IsZlib(ReadOnlySpan<byte> bytes) => bytes.Length >= 3 && bytes[1] is 0x01 or 0x9C or 0xDA &&
        ((bytes[0] << 8) + bytes[1]) % 31 == 0 && (bytes[2] & 0b110) != 0b110;

    private static AgentResult ScanXor(FileStream input, string path, long fileBytes, long sampleOffset,
        int sampleBytes, CancellationToken token)
    {
        var raw = new byte[sampleBytes];
        input.ReadExactly(raw);
        var decoded = new byte[raw.Length];
        var candidates = new List<XorCandidate>();
        for (int key = 1; raw.Length >= 4 && key <= byte.MaxValue; key++)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < raw.Length; i++) decoded[i] = (byte)(raw[i] ^ key);

            int score = 0;
            int firstStrongHeader = -1;
            int firstContext = -1;
            var markers = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < decoded.Length; i++)
            {
                if (MatchXorMagic(decoded.AsSpan(i)) is { } signature)
                {
                    markers.Add(signature);
                    // A single short magic inside the sample needs corroboration because of the 255 trials.
                    if (i == 0 || signature is not ("ZIP" or "PSB" or "ZSTD"))
                    {
                        score += StrongXorEvidence;
                        if (firstStrongHeader < 0) firstStrongHeader = i;
                    }
                    else
                    {
                        score += CorroboratingXorEvidence;
                        if (firstContext < 0) firstContext = i;
                    }
                }
                else if (decoded[i] == (byte)'.' && MatchResourcePath(decoded, i) is { } match)
                {
                    markers.Add(match.Extension);
                    score += match.HasDirectory ? StrongXorEvidence : CorroboratingXorEvidence;
                    if (firstContext < 0) firstContext = match.Start;
                }
            }

            if (score <= XorScoreThreshold) continue;
            int start = firstStrongHeader >= 0 ? firstStrongHeader : firstContext;
            var preview = decoded.AsSpan(start, Math.Min(XorPreviewBytes, decoded.Length - start));
            candidates.Add(new(key, score, markers.Order(StringComparer.Ordinal).ToArray(), sampleOffset + start,
                AgentInspector.PreviewAscii(preview)));
        }

        return new(new
        {
            mode = "xor-scan", path, fileBytes, sampleOffset, sampleBytes,
            candidates = candidates.OrderByDescending(item => item.Score).ThenBy(item => item.Key).Take(8)
                .Select(item => new
                {
                    keyHex = item.Key.ToString("X2", CultureInfo.InvariantCulture), item.Score, item.MatchedMarkers,
                    item.PreviewOffset, item.PreviewAscii,
                }).ToArray(),
        });
    }

    private sealed record XorCandidate(int Key, int Score, string[] MatchedMarkers, long PreviewOffset, string PreviewAscii);

    private static (string Extension, int Start, bool HasDirectory)? MatchResourcePath(ReadOnlySpan<byte> bytes, int dot)
    {
        if (dot == 0 || !IsResourcePathByte(bytes[dot - 1])) return null;
        foreach (string extension in ResourceExtensions)
        {
            int end = dot + extension.Length;
            if (end > bytes.Length || !Ascii.EqualsIgnoreCase(bytes[dot..end], extension) ||
                (end < bytes.Length && IsPathContinuation(bytes[end]))) continue;

            int start = dot - 1;
            int floor = Math.Max(0, end - XorPreviewBytes);
            while (start > floor && IsResourcePathByte(bytes[start - 1])) start--;
            var prefix = bytes[start..dot];
            int separator = prefix.LastIndexOfAny((byte)'/', (byte)'\\');
            if (!HasAsciiName(prefix[(separator + 1)..]) || !HasPrintableContext(bytes, start, end)) continue;
            bool directory = separator > 0 && end - start >= 10 && HasAsciiName(prefix[..separator]);
            return (extension, start, directory);
        }
        return null;
    }

    private static bool HasAsciiName(ReadOnlySpan<byte> bytes)
    {
        foreach (byte value in bytes)
            if (char.IsAsciiLetterOrDigit((char)value)) return true;
        return false;
    }

    private static bool HasPrintableContext(ReadOnlySpan<byte> bytes, int start, int end)
    {
        const int surroundingBytes = 4;
        var context = bytes[Math.Max(0, start - surroundingBytes)..Math.Min(bytes.Length, end + surroundingBytes)];
        int printable = 0;
        foreach (byte value in context)
            if (value is >= 32 and <= 126) printable++;
        return printable * 3 >= context.Length * 2;
    }

    private static bool IsResourcePathByte(byte value) => IsPathContinuation(value) ||
        value is (byte)' ' or (byte)'(' or (byte)')' or (byte)'[' or (byte)']';

    private static bool IsPathContinuation(byte value) => char.IsAsciiLetterOrDigit((char)value) ||
        value is (byte)'/' or (byte)'\\' or (byte)'_' or (byte)'-' or (byte)'.';
}
