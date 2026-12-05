using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static ReadOnlySpan<sbyte> MajiroRctNeighbors =>
        [-16, -32, -48, -64, -80, -96, 49, 33, 17, 1, -15, -31, -47, 50, 34, 18,
         2, -14, -30, -46, 51, 35, 19, 3, -13, -29, -45, 36, 20, 4, -12, -28];

    private static string? PackedRasterCandidate(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 5 && I(head, 0) == unchecked((int)0x9a925a98) && head[4] == 'T') return "RCT";
        if (head.StartsWith("\x01\x10LA"u8)) return "LAG";
        if (head.StartsWith("K4\x01\x02"u8)) return "K4";
        return null;
    }

    private static (byte[] Body, string Ext) ReadMajiroRct(byte[] input, CancellationToken token)
    {
        Need(input.Length >= 23 && PackedRasterCandidate(input) == "RCT" &&
            input[5] == 'C' && input[6] == '0' && input[7] is (byte)'0' or (byte)'1');
        bool version1 = input[7] == '1';
        int start = version1 ? 22 : 20, size = I(input, 16);
        Need(size >= 3 && size <= input.Length - start && (!version1 || U(input, 20) == 0));
        int w = I(input, 8), h = I(input, 12);
        var pixels = new byte[3 * PixelCount(w, h)];
        var source = new PictureCommands(input.AsSpan(start, size));
        source.Read(3).CopyTo(pixels);
        int written = 3;
        while (written < pixels.Length)
        {
            token.ThrowIfCancellationRequested();
            int command = source.Byte();
            if (command < 128)
            {
                int count = (1 + command + (command == 127 ? source.Word() : 0)) * 3;
                Need(count <= pixels.Length - written);
                source.Read(count).CopyTo(pixels.AsSpan(written));
                written += count;
                continue;
            }
            int code = MajiroRctNeighbors[(command >> 2) & 31];
            int distance = 3 * ((code & 15) * w - (code >> 4));
            int length = command & 3;
            length = (length + 1 + (length == 3 ? source.Word() : 0)) * 3;
            Need(distance > 0 && distance <= written && length <= pixels.Length - written);
            for (int end = written + length; written < end; written++)
                pixels[written] = pixels[written - distance];
        }
        return Raster(w, h, pixels, 3, false, false, token);
    }

    private static (byte[] Body, string Ext) ReadStrikesLag(byte[] input, CancellationToken token)
    {
        Need(input.Length > 36 && PackedRasterCandidate(input) == "LAG" && (input[10] & 31) == 24);
        int w = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(4));
        int h = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(6));
        int count = PixelCount(w, h), lineLimit = 2 * BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(8));
        bool hasAlpha = (input[10] & 32) != 0;
        int lineBytes = w * (hasAlpha ? 4 : 3);
        Need(lineLimit >= lineBytes);
        int last = BinaryPrimitives.ReadInt32BigEndian(input.AsSpan(20));
        int chunks = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(24));
        long length = chunks * 65536L + last;
        Need(last is > 0 and <= 65536 && length is > 0 and <= MaxBytes);

        var blocks = new PictureCommands(input.AsSpan((input[10] & 128) == 0 ? 32 : 800));
        var expanded = new byte[(int)length];
        for (int i = 0, at = 0; i <= chunks; i++)
        {
            token.ThrowIfCancellationRequested();
            uint flag = BinaryPrimitives.ReadUInt32BigEndian(blocks.Read(4));
            int stored = (int)(flag & int.MaxValue);
            int expected = i == chunks ? last : 65536;
            var body = blocks.Read(stored);
            if ((flag & 0x80000000) != 0) body = LegacyCompression.Inflate(body, token, expected);
            Need(body.Length == expected);
            body.CopyTo(expanded.AsSpan(at));
            at += expected;
        }
        var lines = new PictureCommands(expanded);
        var pixels = new byte[count * 4];
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            int marker = BinaryPrimitives.ReadInt32BigEndian(lines.Read(4));
            int flags = marker & 255, stored = (int)((uint)marker >> 8);
            Need((flags & ~7) == 0 && stored > 0 && stored <= lineLimit);
            var body = lines.Read(stored);
            if ((flags & 4) != 0) body = LegacyCompression.Lzss(body, token, budget: lineLimit);
            byte[] line = (flags & 2) != 0 ? ReadLagRuns(body, lineLimit) : body.ToArray();
            Need(line.Length >= lineBytes);
            if ((flags & 1) != 0)
                for (int i = 1; i < line.Length; i++) line[i] = unchecked((byte)(line[i] + line[i - 1]));

            for (int x = 0, dst = y * w * 4; x < w; x++, dst += 4)
            {
                pixels[dst] = line[x + 2 * w];
                pixels[dst + 1] = line[x + w];
                pixels[dst + 2] = line[x];
                pixels[dst + 3] = hasAlpha ? line[x + 3 * w] : (byte)255;
            }
        }
        return Encode(w, h, pixels, token);
    }

    private static byte[] ReadLagRuns(ReadOnlySpan<byte> input, int limit)
    {
        var source = new PictureCommands(input);
        var output = new byte[limit];
        int dst = 0;
        while (!source.AtEnd)
        {
            int command = source.Byte();
            int count = (command & 63) + 1, bits = ((command >> 6) + 1) * 2;
            Need(count <= limit - dst);
            var body = source.Read((count * bits + 7) / 8);
            if (bits == 8)
                body.CopyTo(output.AsSpan(dst));
            else
            {
                var fields = new BurikoBits(body);
                int sign = 1 << (bits - 1);
                for (int i = 0; i < count; i++)
                {
                    int value = fields.Take(bits);
                    output[dst + i] = unchecked((byte)((value ^ sign) - sign));
                }
            }
            dst += count;
        }
        return output[..dst];
    }

    private static (byte[] Body, string Ext) ReadGsxK4(byte[] input, CancellationToken token)
    {
        Need(input.Length > 89 && PackedRasterCandidate(input) == "K4" && U(input, 12) is > 0 and < 32768);
        int w = U(input, 48), h = U(input, 50), bits = U(input, 60);
        int count = PixelCount(w, h), channels = bits / 8;
        Need(bits is 24 or 32);
        bool delta = (U(input, 62) & 1) != 0;
        int storedAlpha = I(input, 68), controlSize = I(input, 84);
        Need(controlSize > 16 && controlSize <= input.Length - 72 && storedAlpha >= 0 &&
            (storedAlpha == 0 || storedAlpha <= input.Length - 48));
        int pitch = (w * channels + 3) & ~3;
        var packed = new BurikoBits(input.AsSpan(88, controlSize - 16));
        int start = 72 + controlSize, end = storedAlpha == 0 ? input.Length : 48 + storedAlpha;
        Need(start < end);
        var source = new BurikoBits(input.AsSpan(start, end - start));
        var plane = new byte[pitch * h];
        int written = 0;
        while (written < plane.Length)
        {
            if ((written & 0x3fff) < 32) token.ThrowIfCancellationRequested();
            if (packed.Take(1) == 1)
            {
                int literal = source.Take(delta ? 9 : 8);
                if (delta && written >= channels) literal += plane[written - channels] + 1;
                plane[written++] = unchecked((byte)literal);
                continue;
            }
            bool far = packed.Take(1) == 1;
            int distance = 1 + source.Take(far ? 14 : 9);
            int copy = Math.Min(source.Take(far ? 4 : 3) + (far ? 3 : 2), plane.Length - written);
            int at = written - distance;
            Need(at >= 0);
            bool predict = delta && written >= channels;
            if (predict) Need(at >= channels);
            for (int i = 0; i < copy; i++, at++, written++)
            {
                int value = plane[at];
                if (predict) value += plane[written - channels] - plane[at - channels];
                plane[written] = unchecked((byte)value);
            }
        }
        if (storedAlpha == 0)
            return Raster(w, h, plane, channels, true, false, token, pitch);

        var alpha = input.AsSpan(end);
        byte mode = input[11];
        Need(mode is 0xfe or 0xff);
        int maskPitch = (w + 7) / 8;
        Need(mode == 0xff ? alpha.Length >= h * 4 : alpha.Length >= h * maskPitch);
        var pixels = new byte[count * 4];
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            int src = (h - 1 - y) * pitch;
            int dst = y * w * 4;
            for (int x = 0; x < w; x++)
                plane.AsSpan(src + x * channels, 3).CopyTo(pixels.AsSpan(dst + x * 4));
            if (mode == 0xfe)
            {
                for (int x = 0; x < w; x++)
                    pixels[dst + x * 4 + 3] = (alpha[y * maskPitch + x / 8] & (1 << (x & 7))) != 0 ? (byte)255 : (byte)0;
                continue;
            }
            int offset = I(alpha, y * 4);
            Need(offset >= h * 4 && offset < alpha.Length);
            var runs = new PictureCommands(alpha[offset..]);
            for (int x = 0; x < w;)
            {
                byte opacity = unchecked((byte)(runs.Byte() * 255 >> 7));
                int run = runs.Byte();
                Need(run > 0);
                int stop = Math.Min(w, x + run);
                for (; x < stop; x++) pixels[dst + x * 4 + 3] = opacity;
            }
        }
        return Encode(w, h, pixels, token);
    }
}
