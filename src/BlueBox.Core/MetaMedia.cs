using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class MetaMedia
{
    internal const int CarrierLimit = 64 * 1024 * 1024;
    private static readonly byte[] PngHeader = [137, 80, 78, 71, 13, 10, 26, 10];

    internal static string Format(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith(PngHeader)) return ".png";
        if (header.StartsWith(new byte[] { 255, 216, 255 })) return ".jpg";
        if (header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8)) return ".gif";
        if (header.StartsWith("BM"u8)) return ".bmp";
        if (header.StartsWith("OggS"u8)) return ".ogg";
        if (header.Length >= 12 && header.StartsWith("RIFF"u8))
        {
            if (header[8..].StartsWith("WEBP"u8)) return ".webp";
            if (header[8..].StartsWith("WAVE"u8)) return ".wav";
        }
        return "";
    }

    internal static int End(Stream input, string format, ReadOnlySpan<byte> prefix, CancellationToken token)
    {
        if (format == ".png") return PngEnd(input, token);
        if (format == ".ogg") return OggEnd(input, token);
        long length = format switch
        {
            ".wav" or ".webp" when prefix.Length >= 12 => BinaryPrimitives.ReadUInt32LittleEndian(prefix[4..]) + 8L,
            ".bmp" when prefix.Length >= 14 => BinaryPrimitives.ReadUInt32LittleEndian(prefix[2..]),
            _ => 0
        };
        return length > 0 && length <= input.Length ? (int)length : 0;
    }

    private static int PngEnd(Stream input, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[8];
        input.Position = 8;
        for (int chunks = 0; chunks < 131072 && input.Length - input.Position >= 12; chunks++)
        {
            token.ThrowIfCancellationRequested();
            input.ReadExactly(header);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size + 4 > input.Length - input.Position) break;
            input.Position += size + 4;
            if (header[4..].SequenceEqual("IEND"u8))
                return size == 0 ? (int)input.Position : 0;
        }
        return 0;
    }

    private static int OggEnd(Stream input, CancellationToken token)
    {
        Span<byte> head = stackalloc byte[27], lacing = stackalloc byte[255];
        input.Position = 0;
        for (int pages = 0; pages < 100_000 && input.Length - input.Position >= head.Length; pages++)
        {
            token.ThrowIfCancellationRequested();
            input.ReadExactly(head);
            if (!head.StartsWith("OggS"u8) || head[4] != 0 || head[26] > input.Length - input.Position) return 0;
            int length = 0;
            input.ReadExactly(lacing[..head[26]]);
            foreach (byte value in lacing[..head[26]]) length += value;
            if (length > input.Length - input.Position) return 0;
            input.Position += length;
            if ((head[5] & 4) != 0) return (int)input.Position;
        }
        return 0;
    }

    internal static int BufferedEnd(byte[] bytes, string format, CancellationToken token)
    {
        if (format == ".jpg") return JpegEnd(bytes, token);
        if (format == ".gif") return GifEnd(bytes, token);
        using var input = new MemoryStream(bytes, writable: false);
        return End(input, format, bytes, token);
    }

    private static int JpegEnd(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        int p = 2;
        bool seenScan = false, entropy = false;
        while (p < bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            if (entropy)
            {
                int marker = bytes[p..].IndexOf((byte)255);
                if (marker < 0) return 0;
                p += marker;
            }
            if (bytes[p++] != 255) return 0;
            while (p < bytes.Length && bytes[p] == 255) p++;
            if (p == bytes.Length) return 0;
            byte code = bytes[p++];
            if (entropy && (code == 0 || code is >= 0xd0 and <= 0xd7)) continue;
            if (code == 0xd9) return seenScan ? p : 0;
            if (code is 0 or 0xd8 or >= 0xd0 and <= 0xd7 || p > bytes.Length - 2) return 0;
            int size = BinaryPrimitives.ReadUInt16BigEndian(bytes[p..]);
            if (size < 2 || size > bytes.Length - p) return 0;
            p += size;
            entropy = code == 0xda;
            seenScan |= entropy;
        }
        return 0;
    }

    private static int GifEnd(ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        if (bytes.Length < 14) return 0;
        int width = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]);
        int height = BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..]);
        if (!ValidPixels(width, height)) return 0;
        int p = 13 + TableSize(bytes[10]), frames = 0;
        while (p < bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            byte tag = bytes[p++];
            if (tag == 0x3b) return frames == 0 ? 0 : p;
            if (tag == 0x21 && p < bytes.Length) p++;
            else if (tag == 0x2c && p <= bytes.Length - 10)
            {
                int frameWidth = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(p + 4)..]);
                int frameHeight = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(p + 6)..]);
                if (!ValidPixels(frameWidth, frameHeight) || ++frames > 4096) return 0;
                p += 9 + TableSize(bytes[p + 8]);
                if (p >= bytes.Length || bytes[p++] is < 2 or > 8) return 0;
            }
            else return 0;
            while (p < bytes.Length && bytes[p] != 0)
            {
                int size = bytes[p++];
                if (size > bytes.Length - p) return 0;
                p += size;
            }
            if (p == bytes.Length) return 0;
            p++;
        }
        return 0;

        static int TableSize(byte flag) => (flag & 0x80) == 0 ? 0 : 3 << ((flag & 7) + 1);
    }

    private static bool ValidPixels(int width, int height) =>
        width > 0 && height > 0 && (long)width * height <= 16 * 1024 * 1024;

    internal static bool Verify(byte[] bytes, string format, CancellationToken token, out byte[]? preview)
    {
        preview = null;
        if (bytes.Length > CarrierLimit) return false;
        try
        {
            if (BufferedEnd(bytes, format, token) != bytes.Length) return false;
            switch (format)
            {
                case ".png": return MappedPngRepair.Validate(bytes, token);
                case ".jpg": return HgJpeg.CheckStandalone(bytes);
                case ".bmp": return IndependentResources.ValidBitmap(bytes);
                case ".gif":
                    int width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6));
                    int height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8));
                    return HgJpeg.Decode(bytes, width, height).Length == width * height * 4;
                case ".webp":
                    preview = WebpImages.PreviewEmbedded(bytes, token);
                    return true;
                case ".ogg":
                case ".wav":
                    using (var stream = new MemoryStream(bytes, writable: false))
                        return ScriptAudioProof.VerifiedDigest(stream, token) != null;
                default: return false;
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or NotSupportedException or OverflowException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
