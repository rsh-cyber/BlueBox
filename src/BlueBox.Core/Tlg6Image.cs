using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

public static partial class TlgImage
{
    // TLG6 wire format defined by W.Dee and the Kirikiri contributors.
    // https://github.com/krkrz/krkrz/blob/master/visual/SaveTLG6.cpp
    private const int Tlg6TileSize = 8;
    private static readonly byte[][] RiceWidths = BuildRiceWidths();

    private static PgdRaster Decode6(ReadOnlySpan<byte> data, int maxPixels, CancellationToken token)
    {
        var input = new Reader(data);
        int channels = input.Byte();
        if (channels is not (1 or 3 or 4) || input.Take(3).IndexOfAnyExcept((byte)0) >= 0)
            throw BadTlg6("通道数、数据标志、颜色类型或外部 Golomb 表待支持。");

        int width = input.Number(), height = input.Number(), maxBits = input.Number();
        if (width is < 1 or > 32768 || height is < 1 or > 32768 || (long)width * height > maxPixels ||
            maxBits is < 1 or > 0x3fffffff || (long)maxBits > 8L * input.Remaining)
            throw BadTlg6("画布尺寸或位流长度上限无效。");

        int columns = (width + Tlg6TileSize - 1) / Tlg6TileSize;
        int strips = (height + Tlg6TileSize - 1) / Tlg6TileSize;
        byte[] filters = new byte[columns * strips];
        var encodedFilters = input.Take(input.Number());
        byte[] dictionary = new byte[4096];
        for (int i = 0; i < 512; i++)
        {
            dictionary.AsSpan(i * 8, 4).Fill((byte)(i / 16));
            dictionary.AsSpan(i * 8 + 4, 4).Fill((byte)(i % 16));
        }
        int cursor = 0;
        Expand(encodedFilters, filters, dictionary, ref cursor, token, "TLG6 颜色滤波表");
        if (filters.AsSpan().IndexOfAnyInRange((byte)(channels == 1 ? 2 : 32), byte.MaxValue) >= 0)
            throw BadTlg6("颜色滤波标记无效。");

        var planes = new byte[channels][];
        for (int c = 0; c < planes.Length; c++) planes[c] = new byte[width * Math.Min(height, Tlg6TileSize)];
        var pixels = new byte[width * height * 4];
        for (int strip = 0; strip < strips; strip++)
        {
            token.ThrowIfCancellationRequested();
            int first = strip * Tlg6TileSize, rows = Math.Min(height - first, Tlg6TileSize);
            foreach (byte[] plane in planes)
            {
                int bits = input.Number();
                if (bits < 1 || bits > maxBits) throw BadTlg6("通道熵编码或位流长度无效。");
                var payload = input.Take((bits + 7) / 8);
                DecodeResiduals(payload, bits, plane.AsSpan(0, rows * width), token);
            }
            PaintStrip(pixels, width, first, rows, planes, filters.AsSpan(columns * strip, columns), token);
        }

        if (input.Remaining != 0) throw BadTlg6("原始流含未解析尾部。");
        return new() { Width = width, Height = height, Bgra = pixels, Variant = "TLG6" };
    }

    private static void DecodeResiduals(ReadOnlySpan<byte> payload, int bits, Span<byte> values, CancellationToken token)
    {
        var stream = new Tlg6Bits(payload, bits);
        bool nonzero = stream.Read(1) != 0;
        int phase = 3, magnitude = 0, pixel = 0;
        while (pixel < values.Length)
        {
            token.ThrowIfCancellationRequested();
            int end = pixel + stream.ReadRun(values.Length - pixel);
            if (nonzero)
            {
                while (pixel < end)
                {
                    if ((pixel & 4095) == 0) token.ThrowIfCancellationRequested();
                    int width = RiceWidths[phase][magnitude];
                    int code = (stream.ReadQuotient() << width) | stream.Read(width);
                    if (code > 254) throw BadTlg6("Golomb 残差超出有符号字节范围。");
                    int half = code >> 1;
                    values[pixel++] = unchecked((byte)((code & 1) == 0 ? -half - 1 : half + 1));
                    magnitude += half;
                    if (phase-- == 0)
                    {
                        phase = 3;
                        magnitude >>= 1;
                    }
                }
            }
            else
            {
                values[pixel..end].Clear();
                pixel = end;
            }
            nonzero = !nonzero;
        }
        if (!stream.Complete) throw BadTlg6("通道位流含未消费的位。");
    }

    private static void PaintStrip(byte[] pixels, int width, int firstRow, int rows, byte[][] planes,
        ReadOnlySpan<byte> filters, CancellationToken token)
    {
        int stride = width * 4;
        for (int row = 0; row < rows; row++)
        {
            token.ThrowIfCancellationRequested();
            int y = firstRow + row;
            bool reverse = (y & 1) != 0;
            for (int block = 0; block < filters.Length; block++)
            {
                int left = block * Tlg6TileSize, count = Math.Min(width - left, Tlg6TileSize);
                // Odd tiles store rows bottom-to-top. Odd image rows store each tile right-to-left.
                int storedRow = (block & 1) == 0 ? row : rows - 1 - row;
                int offset = left * rows + storedRow * count;
                int filter = filters[block] >> 1;
                bool average = (filters[block] & 1) != 0;
                for (int i = 0; i < count; i++)
                {
                    int x = left + i, residual = offset + (reverse ? count - 1 - i : i);
                    int pos = y * stride + x * 4;
                    int b = planes[0][residual];
                    if (planes.Length == 1)
                    {
                        byte gray = Restore(pixels, pos, x, y, stride, b, average);
                        pixels[pos] = pixels[pos + 1] = pixels[pos + 2] = gray;
                    }
                    else
                    {
                        var (blue, green, red) = RestoreColor(filter, b, planes[1][residual], planes[2][residual]);
                        pixels[pos] = Restore(pixels, pos, x, y, stride, blue, average);
                        pixels[pos + 1] = Restore(pixels, pos + 1, x, y, stride, green, average);
                        pixels[pos + 2] = Restore(pixels, pos + 2, x, y, stride, red, average);
                    }
                    pixels[pos + 3] = planes.Length == 4
                        ? Restore(pixels, pos + 3, x, y, stride, planes[3][residual], average) : byte.MaxValue;
                }
            }
        }
    }

    private static byte Restore(byte[] pixels, int position, int x, int y, int stride, int residual, bool average)
    {
        int left = x == 0 ? 0 : pixels[position - 4];
        int up = y == 0 ? 0 : pixels[position - stride];
        int upperLeft = x == 0 || y == 0 ? 0 : pixels[position - stride - 4];
        int prediction = average ? (left + up + 1) / 2 :
            Math.Clamp(left + up - upperLeft, Math.Min(left, up), Math.Max(left, up));
        return unchecked((byte)(prediction + residual));
    }

    // Inverse color decorrelation. Restore applies arithmetic modulo 256 to each channel.
    private static (int Blue, int Green, int Red) RestoreColor(int filter, int b, int g, int r) => filter switch
    {
        0 => (b, g, r),
        1 => (b + g, g, r + g),
        2 => (b, g + b, r + b + g),
        3 => (b + g + r, g + r, r),
        4 => (b + r, g + b + r, 2 * r + b + g),
        5 => (b + r, g + b + r, r),
        6 => (b + g, g, r),
        7 => (b, g + b, r),
        8 => (b, g, r + g),
        9 => (2 * b + g + r, g + b + r, r + b),
        10 => (b + r, g + r, r),
        11 => (b, g + b, r + b),
        12 => (b, g + b + r, r + b),
        13 => (b + g, 2 * g + b + r, r + b + g),
        14 => (b + g + r, g + r, 2 * r + b + g),
        15 => (b, g + 2 * b, r + 2 * b),
        _ => throw BadTlg6("颜色滤波标记无效。"),
    };

    private static byte[][] BuildRiceWidths()
    {
        // Each count defines the number of successive magnitudes that share the same Rice width.
        int[][] runs =
        [
            [3, 7, 15, 27, 63, 108, 223, 448, 130],
            [3, 5, 13, 24, 51, 95, 192, 384, 257],
            [2, 5, 12, 21, 39, 86, 155, 320, 384],
            [2, 3, 9, 18, 33, 61, 129, 258, 511],
        ];
        var widths = new byte[runs.Length][];
        for (int phase = 0; phase < runs.Length; phase++)
        {
            widths[phase] = new byte[1024];
            int position = 0;
            for (byte width = 0; width < runs[phase].Length; width++)
            {
                int count = runs[phase][width];
                widths[phase].AsSpan(position, count).Fill(width);
                position += count;
            }
        }
        return widths;
    }

    private static InvalidDataException BadTlg6(string reason) => new("TLG6 " + reason);

    private ref struct Tlg6Bits(ReadOnlySpan<byte> bytes, int length)
    {
        private readonly ReadOnlySpan<byte> data = bytes;
        private int position;
        internal bool Complete => position == length;

        private uint Peek()
        {
            var tail = data[(position >> 3)..];
            uint word = 0;
            if (tail.Length >= 4) word = BinaryPrimitives.ReadUInt32LittleEndian(tail);
            else for (int i = 0; i < tail.Length; i++) word |= (uint)tail[i] << (8 * i);
            return word >> (position & 7);
        }

        private void Advance(int count)
        {
            if (count > length - position) throw BadTlg6("位流被截断。");
            position += count;
        }

        internal int Read(int count)
        {
            if (count == 0) return 0;
            uint word = Peek();
            Advance(count);
            return (int)(word & ((1u << count) - 1));
        }

        internal int ReadRun(int remaining)
        {
            int zeros = BitOperations.TrailingZeroCount(Peek());
            if (zeros > 18) throw BadTlg6("位流游程长度无效。");
            Advance(zeros + 1);
            int size = (1 << zeros) | Read(zeros);
            if (size > remaining) throw BadTlg6("位流游程超过通道边界。");
            return size;
        }

        internal int ReadQuotient()
        {
            int zeros = BitOperations.TrailingZeroCount(Peek());
            int toEscape = 32 - (position & 7);
            if (zeros < toEscape)
            {
                Advance(zeros + 1);
                return zeros;
            }
            Advance(toEscape);
            int escaped = Read(8);
            if (escaped < toEscape) throw BadTlg6("Golomb 转义商无效。");
            return escaped;
        }
    }
}
