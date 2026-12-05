namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    internal readonly record struct AgsCgLayout(int Type, int Width, int Height, int X, int Y, int Right, int Bottom);

    internal static bool AgsCgHeader(ReadOnlySpan<byte> data, out AgsCgLayout layout)
    {
        layout = default;
        if (data.Length < 5 || data[0] >= 0x20) return false;
        int width = U(data, 1), height = U(data, 3);
        if (width is <= 0 or > 4096 || height is <= 0 or > 4096) return false;
        int left = 0, top = 0, right = width, bottom = height;
        if ((data[0] & 7) != 0)
        {
            if (data.Length < 13) return false;
            left = U(data, 5); top = U(data, 7);
            right = U(data, 9); bottom = U(data, 11);
            if (left > right || top > bottom || right > width || bottom > height) return false;
            if (right == 0) right = width;
            if (bottom == 0) bottom = height;
        }
        layout = new(data[0],width,height,left,top,right,bottom);
        return true;
    }

    internal static (byte[] Body, string Ext) ReadAgsCg(ReadOnlySpan<byte> data, CancellationToken token,
        out int x, out int y)
    {
        Need(AgsCgHeader(data, out var layout));
        x = layout.X; y = layout.Y;
        var raster = DecodeAgsCgRaster(data, layout, null, false, token);
        return Raster(layout.Width, layout.Height, raster, 3, false, false, token);
    }

    internal static byte[] ReadAgsCgFrame(ReadOnlySpan<byte> data, byte[]? previous, CancellationToken token,
                                         out byte[] raster)
    {
        Need(AgsCgHeader(data, out var layout));
        raster = DecodeAgsCgRaster(data, layout, previous, true, token);
        return Raster(layout.Width, layout.Height, raster, 3, false, false, token).Body;
    }

    private static byte[] DecodeAgsCgRaster(ReadOnlySpan<byte> data, AgsCgLayout layout, byte[]? previous,
                                            bool allowTrailing, CancellationToken token)
    {
        int width = layout.Width, height = layout.Height;
        int pos = (layout.Type & 7) == 0 ? 5 : 13;
        bool indexed = (layout.Type & 0x10) == 0;
        ReadOnlySpan<byte> palette = default;
        if (indexed)
        {
            Need(pos <= data.Length - 384);
            palette = data.Slice(pos, 384);
            pos += 384;
        }
        int count = PixelCount(width, height);
        Need(previous == null || previous.Length == count * 3);
        var raster = previous ?? new byte[count * 3];
        if (previous == null)
            for (int i = 1; i < raster.Length; i += 3) raster[i] = 255;
        ReadOnlySpan<int> shifts = [0,-3,-3*(width+3),-3*(width+2),-3*(width+1),-3*width,3*(1-width),3*(2-width)];
        for (int row = layout.Y; row < layout.Bottom; row++)
        {
            token.ThrowIfCancellationRequested();
            int at = 3 * (row * width + layout.X), right = 3 * (row * width + layout.Right);
            while (at < right)
            {
                int code = ReadByte(data, ref pos);
                if ((code & 0x80) != 0)
                {
                    if (indexed)
                    {
                        palette.Slice((code & 127) * 3, 3).CopyTo(raster.AsSpan(at, 3));
                    }
                    else if ((code & 0x40) != 0)
                    {
                        Need(at >= 3);
                        raster[at] = unchecked((byte)(raster[at - 3] + ((code >> 3) & 6) - 2));
                        raster[at + 1] = unchecked((byte)(raster[at - 2] + ((code >> 1) & 6) - 2));
                        raster[at + 2] = unchecked((byte)(raster[at - 1] + 2 * (code & 3) - 2));
                    }
                    else
                    {
                        int second = ReadByte(data, ref pos);
                        raster[at] = unchecked((byte)((code << 2) | ((second & 1) << 1)));
                        raster[at + 1] = (byte)(second & 0xFE);
                        raster[at + 2] = ReadByte(data, ref pos);
                    }
                    at += 3;
                    continue;
                }
                int run = code & 15, remaining = (right - at) / 3;
                if (run == 0)
                {
                    run = 15 + ReadByte(data, ref pos);
                    if (run == 270)
                    {
                        int extra;
                        do
                        {
                            extra = ReadByte(data, ref pos);
                            run += extra;
                            Need(run <= remaining);
                        } while (extra == 255);
                    }
                }
                Need(run <= remaining);
                int shift = code >> 4, bytes = run * 3;
                if (shift != 0)
                {
                    int src = at + shifts[shift];
                    Need(src >= 0 && src < at);
                    for (int i = 0; i < bytes; i++) raster[at + i] = raster[src + i];
                }
                at += bytes;
            }
        }
        Need(allowTrailing || pos == data.Length);
        return raster;
    }

    private static bool LeafPxHeader(ReadOnlySpan<byte> head, string extension, long length)
    {
        if (head.Length < 32) return false;
        int type = U(head, 16);
        if (type == 0x90 && head[20..].StartsWith("Leaf"u8))
            return length > 64 && I(head, 4) is > 0 and <= 1024;
        if (extension != ".px") return false;
        if (type == 1)
        {
            int width = I(head, 20), height = I(head, 24), bits = U(head, 18);
            return width > 0 && height > 0 && width == I(head, 0) && height == I(head, 4) &&
                bits is 8 or 32 && (long)width * height <= MaxPixels &&
                (long)width * height * (bits / 8) == length - 32;
        }
        return type == 0x0C && I(head, 0) is > 0 and <= 1024 && I(head, 4) is > 0 and <= 253 &&
            U(head, 18) == 32 && U(head, 20) > 0 && U(head, 22) > 0 && U(head, 28) > 0 && U(head, 30) > 0;
    }

    private static (byte[] Body, string Ext) ReadLeafPx(ReadOnlySpan<byte> input, string extension, CancellationToken token)
    {
        Need(LeafPxHeader(input, extension, input.Length));
        int type = U(input, 16);
        if (type == 0x0C) return ReadLeafPxTiles(input, token);
        if (type == 0x90)
        {
            Need(input.Length >= 64 && U(input, 48) == 0x0A && U(input, 50) is 8 or 32);
            int pxWidth = I(input, 32), pxHeight = I(input, 36), pxCount = PixelCount(pxWidth, pxHeight);
            int unit = U(input, 50) / 8;
            Need(pxCount * unit <= input.Length - 64);
            var source = input.Slice(64, pxCount * unit);
            return unit == 1 ? Gray(pxWidth, pxHeight, source, false, token) :
                Encode(pxWidth, pxHeight, source.ToArray(), token);
        }
        int width = I(input, 20), height = I(input, 24), count = PixelCount(width, height);
        if (U(input, 18) == 8) return Gray(width, height, input[32..], false, token);
        var pixels = input[32..].ToArray();
        for (int i = 0; i < count; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            int p = 4 * i + 3, alpha = pixels[p];
            pixels[p] = alpha == 0 ? (byte)255 :
                unchecked((byte)(((alpha << 1) | (pixels[p - 1] >> 7)) - 1));
        }
        return Encode(width, height, pixels, token);
    }

    private static (byte[] Body, string Ext) ReadLeafPxTiles(ReadOnlySpan<byte> data, CancellationToken token)
    {
        int width = U(data, 20), height = U(data, 22), count = PixelCount(width, height);
        int size = I(data, 4), frames = I(data, 0), columns = U(data, 28), rows = U(data, 30);
        Need(columns == (width + size - 1) / size && rows == (height + size - 1) / size);
        long palette = 32 + 2L * frames * rows * columns;
        int span = size + 2, tileLength = 2 + span * span * 4;
        Need(palette <= data.Length && (data.Length - palette) % tileLength == 0);
        int path = (int)palette, tiles = (data.Length - path) / tileLength;
        var pixels = new byte[count * 4];
        for (int y = 0; y < rows; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < columns; x++)
            {
                int index = U(data, 32 + 2 * (y * columns + x));
                if (index == 0) continue;
                Need(index <= tiles);
                int pos = path + (index - 1) * tileLength;
                int w = data[pos] - 2, h = data[pos + 1] - 2;
                int dest = 4 * (y * size * width + x * size);
                Need(w > 0 && w <= size && w <= width - x * size &&
                    h > 0 && h <= size && h <= height - y * size);
                pos += 2;
                for (int row = 0; row < h; row++, pos += w * 4 + 8)
                    data.Slice(pos, w * 4).CopyTo(pixels.AsSpan(dest + 4 * row * width, w * 4));
            }
        }
        return Encode(width, height, pixels, token);
    }

    private static (byte[] Body, string Ext) ReadLiarLim(ReadOnlySpan<byte> input, CancellationToken token)
    {
        Need(input.Length >= 16 && input.StartsWith("LM"u8) && (U(input, 2) & 15) is 2 or 3);
        int flags = U(input, 2), depth = U(input, 4);
        int width = I(input, 8), height = I(input, 12), count = PixelCount(width, height);
        Need(depth is 16 or 32);
        int pos = 16;
        if (depth == 32)
        {
            var pixels = new byte[count * 4];
            for (int channel = 3; channel >= 0; channel--)
            {
                var data = ReadLimIndexPlane(input, ref pos, count, 1, token);
                for (int i = 0; i < count; i++)
                {
                    if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
                    pixels[i * 4 + channel] = channel == 3 ? (byte)(255 - data[i]) : data[i];
                }
            }
            Need(pos == input.Length);
            return Encode(width, height, pixels, token);
        }

        byte[] color;
        if ((flags & 0x10) == 0) color = new byte[count * 2];
        else if ((flags & 0xE0) != 0) color = ReadLimIndexPlane(input, ref pos, count, 2, token);
        else
        {
            Need(2L * count <= input.Length - pos);
            color = input.Slice(pos, count * 2).ToArray();
            pos += color.Length;
        }
        if ((flags & 0x100) == 0)
        {
            Need(pos == input.Length);
            return Rgb16(width, height, color, false, token);
        }
        byte[] alpha;
        if ((flags & 0xE00) != 0) alpha = ReadLimIndexPlane(input, ref pos, count, 1, token);
        else
        {
            Need(count == input.Length - pos);
            alpha = input[pos..].ToArray();
            pos = input.Length;
        }
        Need(pos == input.Length);
        var output = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            int word = U(color, 2 * i), at = 4 * i;
            output[at] = (byte)((word & 31) * 255 / 31);
            output[at + 1] = (byte)((word >> 5 & 63) * 255 / 63);
            output[at + 2] = (byte)((word >> 11) * 255 / 31);
            output[at + 3] = (byte)(255 - alpha[i]);
        }
        return Encode(width, height, output, token);
    }

    private static byte[] ReadLimIndexPlane(ReadOnlySpan<byte> data, ref int pos, int count,
        int unit, CancellationToken token)
    {
        Need(pos <= data.Length - 12);
        int bytes = I(data, pos + 4), entries = U(data, pos + 8), tableSize = entries * unit;
        Need(I(data, pos) == count * unit && bytes > 0 && entries > 0 &&
            tableSize + (long)bytes <= data.Length - pos - 12);
        var table = data.Slice(pos + 12, tableSize);
        pos += 12 + tableSize;
        var bits = new BurikoBits(data.Slice(pos, bytes));
        pos += bytes;
        bool large = unit == 2 && tableSize > 8192;
        int tagWidth = large ? 4 : 3;
        var output = new byte[count * unit];
        for (int i = 0; i < count;)
        {
            token.ThrowIfCancellationRequested();
            int tag = bits.Take(tagWidth), run = 1;
            if (tag == 0)
            {
                run = 2 + bits.Take(4);
                tag = bits.Take(tagWidth);
            }
            int index = LimDictionaryIndex(ref bits, tag, large ? 14 : 6, large ? 16 : 12);
            Need(index < entries && run <= count - i);
            var value = table.Slice(index * unit, unit);
            for (int r = 0; r < run; r++, i++) value.CopyTo(output.AsSpan(i * unit, unit));
        }
        return output;
    }

    private static int LimDictionaryIndex(ref BurikoBits bits, int tag, int bound, int limit)
    {
        Need(tag != 0);
        if (tag == 1) return bits.Take(1);
        if (tag <= bound) return (1 << (tag - 1)) | bits.Take(tag - 1);
        for (int i = bound; i < limit; i++)
            if (bits.Take(1) == 0) return (1 << i) | bits.Take(i);
        throw new InvalidDataException("LIM 调色表索引超出位宽。");
    }
}
