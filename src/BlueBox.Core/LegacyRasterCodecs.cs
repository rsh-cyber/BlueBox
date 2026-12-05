namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static ReadOnlySpan<byte> Ed8Magic =>
        [0x2E,0x38,0x42,0x69,0x74,0x8D,0x5D,0x8C,0xCB,0];

    private static ReadOnlySpan<byte> EdtMagic =>
        [0x2E,0x54,0x52,0x55,0x45,0x8D,0x5D,0x8C,0xCB,0];

    private static readonly byte[] PtDictionary = CreatePtDictionary();

    private static string? RasterCodecCandidate(ReadOnlySpan<byte> head, string extension, long length)
    {
        if (extension == ".pt1" && PtHeader(head, length)) return "PT1";
        if (head.StartsWith("ELG"u8) && head.Length >= 8 && head[3] is 1 or 2 or 8 or 24 or 32) return "ELG";
        if (DrgDepth(head) != 0) return "DRG";
        if (head.StartsWith(Ed8Magic)) return "ED8";
        if (head.StartsWith(EdtMagic)) return "EDT";
        return null;
    }

    private static bool PtHeader(ReadOnlySpan<byte> input, long length)
    {
        if (input.Length < 32 || I(input, 0) is < 0 or > 1 || I(input, 4) != -1) return false;
        int width = I(input, 16), height = I(input, 20), packed = I(input, 24);
        long count = (long)width * height;
        return width > 0 && height > 0 && count <= MaxPixels && packed > 0 && packed == length - 32 &&
            I(input, 28) == count * 3;
    }

    private static byte[] CreatePtDictionary()
    {
        var result = new byte[4096];
        for (int i = 0; i < 256; i++)
        {
            result.AsSpan(i * 13, 13).Fill((byte)i);
            result[0xD00 + i] = (byte)i;
            result[0xE00 + i] = (byte)(255 - i);
        }
        result.AsSpan(0xF80, 0x6E).Fill(32);
        return result;
    }

    internal static (byte[] Body, string Ext) ReadFfaPt1(
        ReadOnlySpan<byte> data, CancellationToken token, out int x, out int y)
    {
        Need(PtHeader(data, data.Length));
        int width = I(data, 16), height = I(data, 20), count = width * height;
        x = I(data, 8); y = I(data, 12);
        bool grayscale = I(data, 0) == 1;
        int bytes = grayscale ? count : 3 * count;
        var raster = LegacyCompression.Lzss(data[32..], token, bytes, budget: MaxBytes, preset: PtDictionary);
        return grayscale ? Gray(width, height, raster, false, token) :
            Raster(width, height, raster, 3, false, false, token);
    }

    internal static (byte[] Body, string Ext) ReadLucifenElg(
        ReadOnlySpan<byte> input, CancellationToken token, out int x, out int y)
    {
        Need(input.Length >= 8 && input.StartsWith("ELG"u8));
        int type = input[3] is 1 or 2 ? input[3] : 0;
        int pos = type == 0 ? 8 : 13;
        Need(input.Length > pos);
        int depth = input[type == 0 ? 3 : 4];
        Need(depth is 8 or 24 or 32);
        int at = type == 0 ? 4 : type == 1 ? 9 : 5;
        int width = U(input, at), height = U(input, at + 2), count = PixelCount(width, height);
        int xy = type == 1 ? 5 : 9;
        x = type == 0 ? 0 : (short)U(input, xy);
        y = type == 0 ? 0 : (short)U(input, xy + 2);
        if (type == 2)
        {
            while (RasterCodecByte(input, ref pos) != 0)
            {
                token.ThrowIfCancellationRequested();
                Need(pos <= input.Length - 4);
                int size = I(input, pos);
                Need(size >= 4 && size <= input.Length - pos);
                pos += size;
            }
        }

        if (depth == 8)
        {
            var palette = DecodeElgPlane(input, ref pos, 1024, 1, width, token);
            var indexes = DecodeElgPlane(input, ref pos, count, 1, width, token);
            Need(pos == input.Length);
            var pixels = new byte[count * 4];
            for (int i = 0; i < count; i++)
            {
                if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
                palette.AsSpan(indexes[i] * 4, 3).CopyTo(pixels.AsSpan(4 * i, 3));
                pixels[4 * i + 3] = 255;
            }
            return Encode(width, height, pixels, token);
        }

        var color = DecodeElgPlane(input, ref pos, count, 3, width, token);
        if (depth == 24)
        {
            Need(pos == input.Length);
            return Raster(width, height, color, 3, false, false, token);
        }
        var alpha = DecodeElgPlane(input, ref pos, count, 1, width, token);
        Need(pos == input.Length);
        var output = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            color.AsSpan(i * 3, 3).CopyTo(output.AsSpan(i * 4, 3));
            output[i * 4 + 3] = alpha[i];
        }
        return Encode(width, height, output, token);
    }

    private static byte[] DecodeElgPlane(ReadOnlySpan<byte> input, ref int pos, int count, int unit,
        int width, CancellationToken token)
    {
        var output = new byte[count * unit];
        int written = 0;
        bool scalar = unit == 1;
        for (;;)
        {
            token.ThrowIfCancellationRequested();
            int opcode = RasterCodecByte(input, ref pos);
            if (opcode == 255) break;
            int n, slots = opcode & 31;
            if (opcode < 0x80)
            {
                bool repeated = (opcode & 64) != 0, extended = (opcode & 32) != 0;
                int initial = repeated ? scalar ? 3 : 2 : 1;
                n = extended ? 32 + initial + (slots << 8) + RasterCodecByte(input, ref pos) : initial + slots;
                int bytes = n * unit, stored = repeated ? unit : bytes;
                Need(bytes <= output.Length - written && stored <= input.Length - pos);
                var value = input.Slice(pos, stored);
                if (repeated)
                {
                    for (int i = 0; i < bytes; i += unit)
                        value.CopyTo(output.AsSpan(written + i, unit));
                }
                else
                {
                    value.CopyTo(output.AsSpan(written, bytes));
                }
                pos += stored;
                written += bytes;
                continue;
            }

            int distance;
            if (opcode < 0xC0)
            {
                (distance, n) = ElgOffsetBlock(input, ref pos, opcode, scalar);
            }
            else if (scalar)
            {
                n = (opcode & 32) == 0 ? 1 : 2;
                distance = slots + n;
            }
            else
            {
                n = 1;
                distance = ElgPreviousLine(input, ref pos, opcode, width);
            }
            int back = distance * unit, length = n * unit;
            Need(back > 0 && back <= written && length <= output.Length - written);
            for (int i = 0; i < length; i++, written++) output[written] = output[written - back];
        }
        Need(written == output.Length);
        return output;
    }

    private static (int Distance, int Count) ElgOffsetBlock(ReadOnlySpan<byte> input, ref int pos, int opcode,
        bool scalar)
    {
        int field = opcode & 15, family = (opcode >> 4) & 3;
        if (family == 0) return (2 + RasterCodecByte(input, ref pos), field + (scalar ? 2 : 1));
        if (scalar)
        {
            int distance = (field << 8) + RasterCodecByte(input, ref pos) + 3;
            int n = family == 1 ? RasterCodecByte(input, ref pos) + 4 : family + 1;
            return (distance, n);
        }
        return family switch
        {
            1 => ((field << 8) + RasterCodecByte(input, ref pos) + 2, RasterCodecByte(input, ref pos) + 1),
            2 => ((field << 16) + (RasterCodecByte(input, ref pos) << 8) +
                RasterCodecByte(input, ref pos) + 4098, RasterCodecByte(input, ref pos) + 1),
            _ => ((field & 8) == 0 ? (field & 7) + 2 : ((field & 7) << 8) +
                RasterCodecByte(input, ref pos) + 10, 1),
        };
    }

    private static int ElgPreviousLine(ReadOnlySpan<byte> input, ref int pos, int opcode, int width)
    {
        int family = (opcode >> 4) & 3;
        if (family != 0)
        {
            int x = family == 1 ? 0 : family == 2 ? -1 : 1;
            return ((opcode & 15) + 1) * width - x;
        }
        int field = ((opcode & 3) << 8) + RasterCodecByte(input, ref pos);
        return (opcode & 12) switch
        {
            0 => (field + 16) * width,
            4 => (field + 16) * width + 1,
            8 => (field + 16) * width - 1,
            _ => field + 2058,
        };
    }

    private static int DrgDepth(ReadOnlySpan<byte> input) => (~I(input, 0)) switch
    {
        0x4C4C5546 or 0x45555254 => 24,
        0x48474948 => 16,
        _ => 0,
    };

    private static (byte[] Body, string Ext) ReadIkuraDrg(ReadOnlySpan<byte> input, CancellationToken token)
    {
        Need(input.Length > 8);
        int depth = DrgDepth(input), width = U(input, 4), height = U(input, 6);
        Need(depth != 0);
        PixelCount(width, height);
        int pitch = (width * (depth / 8) + 3) & ~3;
        Need((long)pitch * height <= MaxBytes);
        var raster = new byte[pitch * height];
        int written = 0, pos = 8;
        while (written < raster.Length)
        {
            token.ThrowIfCancellationRequested();
            int op = RasterCodecByte(input, ref pos);
            int groups = op >= 5 ? op - 4 : op < 3 ? RasterCodecByte(input, ref pos) : 1;
            int size = Math.Min(3 * groups, raster.Length - written);
            if (op >= 5)
            {
                Need(size <= input.Length - pos);
                input.Slice(pos, size).CopyTo(raster.AsSpan(written, size));
                pos += size;
                written += size;
                continue;
            }
            int distance = op switch
            {
                0 => 1,
                1 or 3 => RasterCodecByte(input, ref pos),
                _ => RasterCodecWord(input, ref pos),
            };
            int back = distance * 3;
            Need(back > 0 && back <= written);
            for (int i = 0; i < size; i++, written++) raster[written] = raster[written - back];
        }
        Need(pos == input.Length);
        return depth == 16 ? Rgb16(width, height, raster, false, token, true, pitch) :
            Raster(width, height, raster, 3, false, false, token, pitch);
    }

    private static (byte[] Body, string Ext) ReadAdPackEd8(ReadOnlySpan<byte> input, CancellationToken token)
    {
        Need(input.Length >= 26 && input.StartsWith(Ed8Magic));
        int width = U(input, 14), height = U(input, 16), count = PixelCount(width, height);
        int colors = I(input, 18), packed = I(input, 22);
        Need(colors is > 0 and <= 256 && packed > 0 && 26 + 3 * colors + (long)packed == input.Length);
        var palette = input.Slice(26, 3 * colors);
        var bits = new PdtLsb(input[(26 + 3 * colors)..]);
        var indexes = new byte[count];
        ReadOnlySpan<(int X, int Y)> neighbors =
            [(-1,0),(0,1),(-2,0),(-1,1),(1,1),(0,2),(-2,1),(2,1),(-2,2),(-1,2),(1,2),(2,2),(0,3),(-1,3)];
        for (int written = 0; written < count;)
        {
            token.ThrowIfCancellationRequested();
            indexes[written++] = (byte)EdTake(ref bits, 8);
            if (written == count || bits.Next() != 0) continue;
            int previous = -1;
            while (written < count)
            {
                token.ThrowIfCancellationRequested();
                int code = 0;
                if (bits.Next() != 0)
                {
                    if (bits.Next() != 0) code = bits.Next() + 1;
                    code = code * 2 + bits.Next() + 1;
                }
                code = code * 2 + bits.Next();
                if (code == previous) break;
                previous = code;
                int run = EdRun(ref bits) + (code >= 2 ? 1 : 0);
                var neighbor = neighbors[code];
                int distance = neighbor.Y * width - neighbor.X;
                Need(run <= count - written && distance > 0 && distance <= written);
                for (int n = 0; n < run; n++, written++) indexes[written] = indexes[written - distance];
            }
        }
        var output = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            int color = indexes[i];
            Need(color < colors);
            palette.Slice(3 * color, 3).CopyTo(output.AsSpan(i * 4, 3));
            output[i * 4 + 3] = 255;
        }
        return Encode(width, height, output, token);
    }

    private static (byte[] Body, string Ext) ReadAdPackEdt(ReadOnlySpan<byte> input, CancellationToken token)
    {
        Need(input.Length >= 34 && input.StartsWith(EdtMagic));
        int width = U(input, 14), height = U(input, 16), count = PixelCount(width, height);
        int packed = I(input, 26), dataSize = I(input, 30);
        Need(packed >= 0 && dataSize > 0 && dataSize % 3 == 0 && 34L + packed + dataSize == input.Length);
        var bits = new PdtLsb(input.Slice(34, packed));
        var literals = input[(34 + packed)..];
        var pixels = new byte[count * 3];
        literals[..3].CopyTo(pixels);
        int consumed = 3, written = 1;
        ReadOnlySpan<int> predictor = [24,23,25,17];
        while (written < count)
        {
            token.ThrowIfCancellationRequested();
            int dest = 3 * written;
            if (bits.Next() == 0)
            {
                Need(consumed <= literals.Length - 3);
                literals.Slice(consumed, 3).CopyTo(pixels.AsSpan(dest, 3));
                consumed += 3; written++;
            }
            else if (bits.Next() == 0)
            {
                int distance = EdtDistance(EdTake(ref bits, 5), width);
                int run = EdRun(ref bits);
                Need(distance > 0 && distance <= written && run <= count - written);
                for (int i = 0; i < run * 3; i++)
                    pixels[dest + i] = pixels[dest + i - 3 * distance];
                written += run;
            }
            else
            {
                int distance = bits.Next() == 0 ? 1 : EdtDistance(predictor[EdTake(ref bits, 2)], width);
                Need(distance > 0 && distance <= written);
                for (int k = 0; k < 3; k++)
                {
                    int value = Math.Clamp((int)pixels[dest - 3 * distance + k], 2, 253);
                    if (bits.Next() != 0)
                    {
                        int delta = 1 + bits.Next();
                        value += bits.Next() == 0 ? -delta : delta;
                    }
                    pixels[dest + k] = (byte)value;
                }
                written++;
            }
        }
        Need(consumed == literals.Length);
        return Raster(width, height, pixels, 3, false, false, token);
    }

    private static int EdtDistance(int index, int width) =>
        index >= 28 ? 32 - index : (4 - index / 7) * width + 3 - index % 7;

    private static int EdTake(ref PdtLsb bits, int count)
    {
        int n = 0;
        for (int i = 0; i < count; i++) n = (n << 1) | bits.Next();
        return n;
    }

    private static int EdRun(ref PdtLsb bits)
    {
        int width = 0;
        while (bits.Next() != 0) Need(++width <= 24);
        return (1 << width) | EdTake(ref bits, width);
    }

    private static byte RasterCodecByte(ReadOnlySpan<byte> input, ref int pos)
    {
        Need(pos < input.Length);
        return input[pos++];
    }

    private static int RasterCodecWord(ReadOnlySpan<byte> input, ref int pos)
    {
        Need(pos <= input.Length - 2);
        int n = U(input, pos);
        pos += 2;
        return n;
    }
}
