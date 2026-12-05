using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? QuickDrawAndEngineCandidate(ReadOnlySpan<byte> head, string extension, long size)
    {
        if (head.StartsWith("PICT"u8) && QuickDrawHeader(head, 4))
            return "PICT/MAC";
        if (extension is ".pict" or ".pct" or ".pic" && QuickDrawHeader(head, 512))
            return "PICT/MAC";
        if (size >= 12 && MinkFcHeader(head)) return "BMP/FC";
        if (size > 64 && PearlPl4Header(head)) return "PL4";
        return BomGrpHeader(head, size) ? "GRP/RG" : null;
    }

    private static bool QuickDrawHeader(ReadOnlySpan<byte> source, int start) =>
        start <= source.Length - 14 && PictU16(source, start + 10) == 0x11 &&
        PictU16(source, start + 12) == 0x2ff && PictCoordinate(source, start + 6) > PictCoordinate(source, start + 2) &&
        PictCoordinate(source, start + 8) > PictCoordinate(source, start + 4);

    internal static (byte[] Body, string Ext) ReadQuickDraw(ReadOnlySpan<byte> source, CancellationToken token,
        out int x, out int y)
    {
        int header = source.StartsWith("PICT"u8) ? 4 : 512;
        Need(QuickDrawHeader(source, header));
        int at = header + 14;
        PictRaster? raster = null;
        while (at < source.Length)
        {
            token.ThrowIfCancellationRequested();
            at += at & 1;
            if (at == source.Length) break;
            int command = PictWord(source, ref at);
            if (command is 0xff or 0xffff) break;
            switch (command)
            {
                case 0:
                case 0x1e:
                    break;
                case 1:
                    ReadPictRegion(source, ref at);
                    break;
                case 0x0c00:
                    SkipPict(source, ref at, 24);
                    break;
                case 0x00a1:
                    SkipPict(source, ref at, 2);
                    int commentLength = PictWord(source, ref at);
                    SkipPict(source, ref at, commentLength);
                    break;
                case 0x90: case 0x91: case 0x98: case 0x99: case 0x9a: case 0x9b:
                    raster = ReadPictBitmap(source, ref at, command, token);
                    break;
                default:
                    throw new InvalidDataException("PICT v2 包含未支持的绘图命令。");
            }
        }
        var image = raster ?? throw new InvalidDataException("PICT v2 缺少位图。");
        x = image.Left;
        y = image.Top;
        return Encode(image.Width, image.Height, image.Pixels, token);
    }

    private sealed record PictRaster(int Width, int Height, int Left, int Top, byte[] Pixels);

    private static PictRaster ReadPictBitmap(ReadOnlySpan<byte> data, ref int at, int command, CancellationToken token)
    {
        bool direct = command is 0x9a or 0x9b;
        int stride = 0;
        if (direct) SkipPict(data, ref at, 6);
        else stride = PictWord(data, ref at);
        Need(direct || (stride & 0x8000) != 0);
        Need(at <= data.Length - 44);
        int top = PictCoordinate(data, at), left = PictCoordinate(data, at + 2);
        int height = PictCoordinate(data, at + 4) - top, width = PictCoordinate(data, at + 6) - left;
        int count = PixelCount(width, height);
        at += 8;
        int depth = PictU16(data, at + 18), components = PictU16(data, at + 20);
        Need(depth is 8 or 16 or 32 && components is >= 1 and <= 4 && PictU16(data, at + 22) > 0);
        Need(depth != 32 || components is 3 or 4);
        at += 36;

        byte[]? palette = direct ? null : ReadPictPalette(data, ref at);
        SkipPict(data, ref at, 18);
        if (command is 0x91 or 0x99 or 0x9b) ReadPictRegion(data, ref at);

        int visible = width * (depth == 8 ? 1 : depth == 16 ? 2 : components);
        int declared = stride & 0x7fff;
        int encoded = stride == 0 ? visible : depth <= 8 ? declared : stride;
        var scanline = new byte[Math.Max(visible, declared)];
        var output = new byte[4 * count];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            if (encoded < 8)
            {
                Need(encoded >= visible && encoded <= data.Length - at);
                data.Slice(at, encoded).CopyTo(scanline);
                at += encoded;
            }
            else
            {
                int bytes = encoded > 200 ? PictWord(data, ref at) : ReadByte(data, ref at);
                Need(bytes > 0 && bytes <= data.Length - at);
                int unpacked = ReadPictPackBits(data.Slice(at, bytes), scanline, depth == 16 ? 2 : 1);
                Need(unpacked >= visible);
                at += bytes;
            }
            StorePictRow(scanline, output.AsSpan(4 * y * width, 4 * width), width, depth, components, palette);
        }
        return new(width, height, left, top, output);
    }

    private static byte[] ReadPictPalette(ReadOnlySpan<byte> data, ref int at)
    {
        SkipPict(data, ref at, 4);
        int flags = PictWord(data, ref at), colors = PictWord(data, ref at) + 1;
        Need(colors <= 256 && colors <= (data.Length - at) / 8);
        var palette = new byte[4 * colors];
        for (int i = 0; i < colors; i++)
        {
            int target = PictWord(data, ref at) % colors;
            if ((flags & 0x8000) != 0) target = i;
            palette[4 * target + 2] = (byte)(PictWord(data, ref at) / 257);
            palette[4 * target + 1] = (byte)(PictWord(data, ref at) / 257);
            palette[4 * target] = (byte)(PictWord(data, ref at) / 257);
            palette[4 * target + 3] = 255;
        }
        return palette;
    }

    private static int ReadPictPackBits(ReadOnlySpan<byte> packed, Span<byte> output, int unit)
    {
        int dst = 0, src = 0;
        while (src < packed.Length)
        {
            int ctl = packed[src++];
            if (ctl < 128)
            {
                int size = (ctl + 1) * unit;
                Need(size <= packed.Length - src && size <= output.Length - dst);
                packed.Slice(src, size).CopyTo(output[dst..]);
                dst += size;
                src += size;
            }
            else
            {
                int count = 257 - ctl;
                Need(unit <= packed.Length - src && count <= (output.Length - dst) / unit);
                while (count-- > 0)
                {
                    packed.Slice(src, unit).CopyTo(output[dst..]);
                    dst += unit;
                }
                src += unit;
            }
        }
        return dst;
    }

    private static void StorePictRow(ReadOnlySpan<byte> input, Span<byte> output, int width, int depth,
        int components, byte[]? palette)
    {
        for (int x = 0, dst = 0; x < width; x++, dst += 4)
        {
            if (depth == 8)
            {
                if (palette != null)
                {
                    int index = 4 * input[x];
                    Need(index <= palette.Length - 4);
                    palette.AsSpan(index, 4).CopyTo(output[dst..]);
                }
                else
                {
                    output[dst] = output[dst + 1] = output[dst + 2] = input[x];
                    output[dst + 3] = 255;
                }
            }
            else if (depth == 16)
            {
                int pixel = PictU16(input, 2 * x);
                output[dst] = Pict5To8(pixel & 31);
                output[dst + 1] = Pict5To8((pixel >> 5) & 31);
                output[dst + 2] = Pict5To8((pixel >> 10) & 31);
                output[dst + 3] = 255;
            }
            else
            {
                output[dst] = input[x + (components - 1) * width];
                output[dst + 1] = input[x + (components - 2) * width];
                output[dst + 2] = input[x + (components - 3) * width];
                output[dst + 3] = components == 4 ? input[x] : (byte)255;
            }
        }
    }

    private static byte Pict5To8(int value) => (byte)((value << 3) | (value >> 2));

    private static int PictU16(ReadOnlySpan<byte> source, int at) => BinaryPrimitives.ReadUInt16BigEndian(source[at..]);

    private static int PictCoordinate(ReadOnlySpan<byte> source, int at) => (short)PictU16(source, at);

    private static int PictWord(ReadOnlySpan<byte> source, ref int at)
    {
        Need(at <= source.Length - 2);
        int value = PictU16(source, at);
        at += 2;
        return value;
    }

    private static void ReadPictRegion(ReadOnlySpan<byte> source, ref int at)
    {
        int bytes = PictWord(source, ref at);
        Need(bytes >= 2);
        SkipPict(source, ref at, bytes - 2);
    }

    private static void SkipPict(ReadOnlySpan<byte> source, ref int at, int length)
    {
        Need(length <= source.Length - at);
        at += length;
    }
}
