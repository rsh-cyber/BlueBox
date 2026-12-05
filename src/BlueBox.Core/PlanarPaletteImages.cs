using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? PlanarPaletteCandidate(ReadOnlySpan<byte> input, string extension, long length)
    {
        if (input.StartsWith("LEAFCODE"u8)) return "LFG";
        if (input.Length >= 13 && input[4..].StartsWith("TPGF"u8) && input[12] is 8 or 24) return "TPGF";
        if (extension is "" or ".grd" && input.Length >= 32 &&
            input[0] is 1 or 2 && input[1] is 1 or 0xa1 or 0xa2 && U(input, 6) is 24 or 32 &&
            (long)I(input, 16) + I(input, 20) + I(input, 24) + I(input, 28) + 32 == length)
            return "GRD/TMR-HIRO";
        return null;
    }

    internal static (byte[] Body, string Ext) ReadLeafLfg(byte[] input, CancellationToken token, out int x, out int y)
    {
        Need(input.Length >= 50 && input.AsSpan().StartsWith("LEAFCODE"u8));
        x = (short)U(input, 32);
        y = (short)U(input, 34);
        int width = (((short)U(input, 36)) - x + 1) * 8;
        int height = (short)U(input, 38) - y + 1;
        int count = PixelCount(width, height);
        int length = I(input, 44);
        Need(length > 0 && length <= count / 2);

        var source = new PictureCommands(input.AsSpan(48));
        var pairs = new byte[count / 2];
        var window = new byte[4096];
        int written = 0, head = 0xfee;
        while (written < length)
        {
            token.ThrowIfCancellationRequested();
            int flags = source.Byte();
            for (int i = 7; i >= 0 && written < length; i--)
            {
                if ((flags & (1 << i)) != 0)
                {
                    byte literal = (byte)source.Byte();
                    window[head++ & 4095] = pairs[written++] = literal;
                }
                else
                {
                    int descriptor = source.Word();
                    int read = descriptor >> 4;
                    int repeat = Math.Min((descriptor & 15) + 3, length - written);
                    for (int j = 0; j < repeat; j++)
                        window[head++ & 4095] = pairs[written++] = window[read++ & 4095];
                }
            }
        }

        Span<byte> palette = stackalloc byte[64];
        for (int i = 0; i < 16; i++)
        {
            int r = LfgNibble(input, i * 3), g = LfgNibble(input, i * 3 + 1), b = LfgNibble(input, i * 3 + 2);
            palette[4 * i] = (byte)(b * 17);
            palette[4 * i + 1] = (byte)(g * 17);
            palette[4 * i + 2] = (byte)(r * 17);
            palette[4 * i + 3] = i == input[41] ? (byte)0 : (byte)255;
        }
        var output = new byte[count * 4];
        bool horizontal = input[40] == 1;
        int stride = width / 2;
        for (int line = 0; line < height; line++)
        {
            token.ThrowIfCancellationRequested();
            for (int col = 0; col < stride; col++)
            {
                int pair = pairs[horizontal ? line * stride + col : col * height + line];
                int left = 0, right = 0;
                for (int plane = 0; plane < 4; plane++)
                {
                    right |= ((pair >> (2 * plane)) & 1) << plane;
                    left |= ((pair >> (2 * plane + 1)) & 1) << plane;
                }
                int to = 4 * (line * width + 2 * col);
                palette.Slice(left * 4, 4).CopyTo(output.AsSpan(to));
                palette.Slice(right * 4, 4).CopyTo(output.AsSpan(to + 4));
            }
        }
        return Encode(width, height, output, token);
    }

    private static int LfgNibble(ReadOnlySpan<byte> input, int index) =>
        (input[8 + index / 2] >> ((1 - (index & 1)) * 4)) & 15;

    internal static (byte[] Body, string Ext) ReadTmrGrd(byte[] input, CancellationToken token, out int x, out int y)
    {
        Need(PlanarPaletteCandidate(input, ".grd", input.Length) == "GRD/TMR-HIRO");
        x = U(input, 8);
        y = U(input, 4) - U(input, 14);
        int w = Math.Abs(U(input, 10) - x), h = Math.Abs(U(input, 14) - U(input, 12));
        int count = PixelCount(w, h);
        var pixels = new byte[count * 4];
        var source = new PictureCommands(input.AsSpan(32));
        int alpha = I(input, 16);
        Need(alpha >= 0 && (alpha == 0 || U(input, 6) == 32));
        for (int dest = 3; dest >= 0; dest--)
        {
            token.ThrowIfCancellationRequested();
            int size = I(input, dest == 3 ? 16 : 28 - 4 * dest);
            if (dest == 3 && size == 0)
            {
                for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
                continue;
            }
            var packed = source.Read(size);
            int method = input[1];
            var first = method == 1 ? packed : ReadGrdHuffman(packed, token);
            var plane = method == 0xa2 ? ReadGrdDistances(first, count, token) :
                ReadMaiPlane(first, count, 1, true, token);
            for (int row = 0; row < h; row++)
            {
                token.ThrowIfCancellationRequested();
                for (int col = 0; col < w; col++)
                    pixels[4 * (row * w + col) + dest] = plane[(h - 1 - row) * w + col];
            }
        }
        return Encode(w, h, pixels, token);
    }

    private static byte[] ReadGrdHuffman(ReadOnlySpan<byte> input, CancellationToken token)
    {
        const int stamp = 8 + 256 * 4;
        Need(input.Length > stamp);
        int expanded = I(input, 0);
        Need(expanded is > 0 and <= MaxBytes);
        var queue = new PriorityQueue<int, (long Weight, int Sequence)>();
        var children = new (int Left, int Right)[255];
        for (int i = 0; i < 256; i++)
            queue.Enqueue(i, (BinaryPrimitives.ReadUInt32LittleEndian(input[(8 + 4 * i)..]), i));
        for (int i = 0; i < children.Length; i++)
        {
            queue.TryDequeue(out int left, out var first);
            queue.TryDequeue(out int right, out var second);
            children[i] = (left, right);
            queue.Enqueue(256 + i, (first.Weight + second.Weight, 256 + i));
        }
        var result = new byte[expanded];
        var bits = new ArchiveLittleBits(input[stamp..]);
        for (int i = 0; i < result.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int node = 510;
            while (node >= 256)
            {
                var branch = children[node - 256];
                node = bits.Take(1) == 0 ? branch.Left : branch.Right;
            }
            result[i] = (byte)node;
        }
        return result;
    }

    private static byte[] ReadGrdDistances(ReadOnlySpan<byte> input, int count, CancellationToken token)
    {
        Need(input.Length > 12);
        int marker = input[8];
        var source = new PictureCommands(input[12..]);
        var output = new byte[count];
        int at = 0;
        while (at < count)
        {
            if ((at & 0x3fff) < 256) token.ThrowIfCancellationRequested();
            int value = source.Byte();
            if (value != marker)
            {
                output[at++] = (byte)value;
                continue;
            }
            int distance = source.Byte();
            if (distance == marker)
            {
                output[at++] = (byte)marker;
                continue;
            }
            if (distance > marker) distance--;
            int length = source.Byte();
            Need(distance > 0 && distance <= at && length > 0 && length <= count - at);
            for (int end = at + length; at < end; at++) output[at] = output[at - distance];
        }
        return output;
    }

    private static (byte[] Body, string Ext) ReadTypesTpg(byte[] input, CancellationToken token)
    {
        Need(input.Length >= 14 && PlanarPaletteCandidate(input, "", input.Length) == "TPGF");
        int w = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(8));
        int h = BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(10));
        bool grayscale = input[12] == 8;
        var buffer = new byte[4 * PixelCount(w, h)];
        var line = new byte[w];
        var source = new BurikoBits(input.AsSpan(13));
        for (int y = 0; y < h; y++)
        {
            token.ThrowIfCancellationRequested();
            int row = 4 * w * y;
            for (int channel = 0; channel < (grayscale ? 1 : 3); channel++)
            {
                ReadTpgLine(ref source, line);
                for (int x = 0; x < w; x++)
                {
                    int at = row + x * 4;
                    buffer[at + channel] = line[x];
                    if (grayscale) buffer[at + 1] = buffer[at + 2] = line[x];
                    buffer[at + 3] = 255;
                }
            }
        }
        int colorEnd = 13 + (source.Consumed + 7) / 8;
        if (!grayscale && colorEnd < input.Length && input[colorEnd] == 1)
        {
            var mask = input.AsSpan(colorEnd + 1);
            Need(mask.Length >= 14 && mask[4..].StartsWith("TPGF"u8) && mask[12] == 8 &&
                BinaryPrimitives.ReadUInt16BigEndian(mask[8..]) == w &&
                BinaryPrimitives.ReadUInt16BigEndian(mask[10..]) == h);
            var alphaSource = new BurikoBits(mask[13..]);
            for (int y = 0; y < h; y++)
            {
                token.ThrowIfCancellationRequested();
                ReadTpgLine(ref alphaSource, line);
                for (int x = 0; x < w; x++) buffer[4 * (y * w + x) + 3] = (byte)(255 - line[x]);
            }
        }
        return Encode(w, h, buffer, token);
    }

    private static void ReadTpgLine(ref BurikoBits bits, scoped Span<byte> line)
    {
        int written = 0;
        while (written < line.Length)
        {
            int width = bits.Take(3) + 1;
            int exponent = 1;
            while (bits.Take(1) == 0) Need(++exponent <= 16);
            int count = (1 << exponent) - 1 + bits.Take(exponent);
            Need(count <= line.Length - written);
            for (int end = written + count; written < end; written++)
                line[written] = width == 1 ? (byte)0 : (byte)bits.Take(width);
        }
        for (int i = 1; i < line.Length; i++)
        {
            int delta = line[i], previous = line[i - 1];
            int value = Math.Min(previous, 255 - previous);
            if (delta > 2 * value)
                value = delta;
            else
                value += (delta & 1) != 0 ? (delta + 1) / 2 : -delta / 2;
            line[i] = (byte)(previous < 128 ? value : 255 - value);
        }
    }
}
