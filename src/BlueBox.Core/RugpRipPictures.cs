using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static bool RugpRipHeader(ReadOnlySpan<byte> head, long length, out int record, out bool later)
    {
        record = 0;
        later = false;
        if (head.Length < 10 || I(head, 0) != 0x29f6cba4) return false;
        int at = 4, schema = U(head, at);
        if (schema is >= 0x10 and <= 0x3fff) at += schema >= 0x11 ? 4 : 2;
        if (at > head.Length - 6 || U(head, at) != 0xffff) return false;
        int nameLength = U(head, at + 4);
        if (nameLength is not (4 or 7) || nameLength > head.Length - at - 6) return false;
        var name = head.Slice(at + 6, nameLength);
        later = name.SequenceEqual("CRip007"u8);
        if (!later && !name.SequenceEqual("CRip"u8)) return false;
        record = at + 6 + nameLength;
        if (record > head.Length - 20 || record + (later ? 35 : 28) >= length) return false;
        int mode = head[record + 16];
        return later ? mode is 2 or 3 : mode is >= 1 and <= 3;
    }

    internal static (byte[] Body, string Ext) ReadRugpRip(ReadOnlySpan<byte> data, CancellationToken token,
        out int x, out int y)
    {
        Need(RugpRipHeader(data, data.Length, out int record, out bool later));
        var fields = data[record..];
        int flags = I(fields, 16), mode = flags & 255;
        int sizeAt = later ? 27 : 20, payloadAt = sizeAt + 8;
        int size = I(fields, sizeAt);
        Need(size > 0 && size <= fields.Length - payloadAt);
        var payload = fields.Slice(payloadAt, size);
        x = 0;
        y = 0;
        if (later)
        {
            int width = U(fields, 4), height = U(fields, 6), count = PixelCount(width, height);
            var options = new RipQuantization(fields[20], fields[23] != 0, fields[24], fields[25], fields[26]);
            Need(options.Quantizer < 6 && options.Blue is >= 1 and <= 8 && options.Green is >= 1 and <= 8 &&
                 options.Red is >= 1 and <= 8);
            var bytes = new byte[4 * count];
            if (mode == 3)
            {
                int left = U(fields, 8), top = U(fields, 10), activeWidth = U(fields, 12), activeHeight = U(fields, 14);
                Need(activeWidth > 0 && activeHeight > 0 && left <= width - activeWidth && top <= height - activeHeight);
                ReadRip007Alpha(payload, bytes, width, left, top, activeWidth, activeHeight, options, token);
                return Encode(width, height, bytes, token);
            }
            ReadRip007Rgb(payload, bytes, width, height, options, token);
            return Raster(width, height, bytes, 4, false, false, token);
        }

        x = U(fields, 4);
        y = U(fields, 6);
        int w = U(fields, mode == 3 ? 12 : 8), h = U(fields, mode == 3 ? 14 : 10);
        int pixels = PixelCount(w, h);
        if (mode == 1)
        {
            var plane = new byte[pixels];
            int cursor = 0;
            for (int row = 0; row < h; row++)
            {
                token.ThrowIfCancellationRequested();
                byte shade = 0;
                for (int at = row * w, end = at + w; at < end;)
                {
                    int count = ReadByte(payload, ref cursor);
                    Need(count <= end - at);
                    plane.AsSpan(at, count).Fill(shade);
                    at += count;
                    if (at < end) shade = ReadByte(payload, ref cursor);
                }
            }
            return Gray(w, h, plane, false, token);
        }

        var output = new byte[4 * pixels];
        int strategy = (flags >> 16) & 255;
        if (mode == 3)
        {
            Need(strategy == 2);
            ReadOldRipAlpha(payload, output, w, h, token);
            return Encode(w, h, output, token);
        }
        Need(strategy is 1 or 3);
        var bits = new BurikoBits(payload);
        int rgb = 0;
        for (int row = h - 1; row >= 0; row--)
        {
            token.ThrowIfCancellationRequested();
            for (int column = 0, at = row * w * 4; column < w; column++, at += 4)
            {
                if (bits.Take(1) != 0)
                {
                    int b = ReadRipLong(ref bits, rgb), r, g;
                    if (strategy == 3)
                    {
                        b += 3;
                        g = ReadRipInterior(ref bits, rgb >> 8, 2) + 1;
                        r = ReadRipLong(ref bits, rgb >> 16) + 3;
                    }
                    else
                    {
                        g = ReadRipLong(ref bits, rgb >> 8);
                        r = ReadRipLong(ref bits, rgb >> 16);
                    }
                    rgb = b | (g << 8) | (r << 16);
                }
                BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(at), rgb);
            }
        }
        return Raster(w, h, output, 4, false, false, token);
    }

    private static int ReadRipLong(ref BurikoBits bits, int previous)
    {
        int prior = previous & 0xfc;
        if (prior is not (0 or 4 or 252)) return ReadRipInterior(ref bits, prior, 4);
        if (bits.Take(1) == 0) return prior == 4 ? bits.Take(1) * 4 : prior;
        if (bits.Take(1) == 0) return bits.Take(6) * 4;
        if (bits.Take(1) == 0) return prior == 252 ? 248 : prior + 4;
        if (prior == 252) return 244 + (-bits.Take(1) & 252);
        return prior + (bits.Take(1) != 0 ? 12 : 8);
    }

    private static int ReadRipInterior(ref BurikoBits bits, int previous, int step)
    {
        int highest = 256 - step, prior = previous & highest;
        if (bits.Take(1) == 0) return bits.Take(1) == 0 ? prior : bits.Take(6) * 4;
        if (bits.Take(1) == 0) return prior + (bits.Take(1) == 0 ? step : -step);
        if (bits.Take(1) == 0) return prior + (bits.Take(1) == 0 ? 2 * step : -2 * step);
        int range = bits.Take(2);
        int delta = ((range & 2) == 0 ? 4 : 6) * step;
        return Math.Clamp(prior + ((range & 1) == 0 ? delta : -delta), 0, highest);
    }

    private static void ReadOldRipAlpha(ReadOnlySpan<byte> payload, byte[] output, int width, int height,
        CancellationToken token)
    {
        Need(payload.Length >= 4);
        int first = I(payload, 0);
        Need(first >= 4 && first < payload.Length);
        int controlAt = first;
        var bits = new BurikoBits(payload[4..first]);
        for (int row = 0; row < height; row++)
        {
            token.ThrowIfCancellationRequested();
            int rgb = 0, alpha = 0, x = 0;
            while (x < width)
            {
                int count = ReadByte(payload, ref controlAt);
                Need(count <= width - x);
                if (alpha == 0) x += count;
                else
                {
                    for (int end = x + count; x < end; x++)
                    {
                        if (bits.Take(1) != 0)
                        {
                            int b = ReadRipInterior(ref bits, rgb, 4) + 3;
                            int g = ReadRipInterior(ref bits, rgb >> 8, 4) + 3;
                            int r = ReadRipInterior(ref bits, rgb >> 16, 4) + 3;
                            rgb = b | (g << 8) | (r << 16);
                        }
                        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4 * (row * width + x)), rgb | alpha << 24);
                    }
                }
                if (x < width)
                    alpha = bits.Take(1) != 0 ? (bits.Take(7) << 1) + 1 : bits.Take(1) != 0 ? 255 : 0;
            }
        }
    }

    private readonly record struct RipQuantization(int Quantizer, bool Clamp, int Blue, int Green, int Red)
    {
        internal int BlueShift => 8 - Blue;
        internal int GreenShift => 16 - Green;
        internal int RedShift => 24 - Red;
        internal int BlueMask => 255 >> BlueShift;
        internal int RedMask => 0xff0000 >> RedShift;
        internal int Bias => (255 >> Blue) | ((255 >> Green) << 8) | ((255 >> Red) << 16);
    }

    private static void ReadRip007Rgb(ReadOnlySpan<byte> payload, byte[] output, int width, int height,
        RipQuantization quant, CancellationToken token)
    {
        var bits = new BurikoBits(payload);
        int bias = quant.Bias | unchecked((int)0xff000000), stride = 4 * width;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int rgb = 0, encoded = 0;
            for (int x = 0, at = y * stride; x < width;)
            {
                int count = ReadRipNumber(ref bits);
                Need(count <= width - x);
                for (int end = x + count; x < end; x++, at += 4)
                {
                    if (bits.Take(1) != 0)
                    {
                        Need(y > 0);
                        rgb = I(output, at - stride);
                        if (rgb != 0) rgb -= bias;
                    }
                    else
                        rgb += ReadRipDelta(ref bits, rgb, quant, alpha: false);
                    encoded = rgb != 0 ? rgb + bias : 0;
                    BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(at), encoded);
                }
                if (x == width) break;
                count = ReadRipNumber(ref bits);
                Need(count <= width - x);
                for (int end = x + count; x < end; x++, at += 4)
                    BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(at), encoded);
            }
        }
    }

    private static void ReadRip007Alpha(ReadOnlySpan<byte> payload, byte[] output, int stride, int left, int top,
        int width, int height, RipQuantization quant, CancellationToken token)
    {
        var bits = new BurikoBits(payload);
        var previous = new int[width];
        int bias = quant.Bias;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int alpha = 0, rgb = 0, colorCount = 0, chunk = 0;
            bool repeat = true;
            for (int x = 0; x < width;)
            {
                if (chunk == 0)
                {
                    if (bits.Take(1) != 0) alpha += ReadRipSigned(ref bits);
                    Need(alpha is >= 0 and <= 31);
                    if (alpha is 0 or 31)
                    {
                        chunk = ReadRipNumber(ref bits);
                        Need(chunk <= width - x);
                    }
                }
                if (alpha == 0)
                {
                    x += chunk;
                    chunk = 0;
                    continue;
                }
                if (alpha == 31) chunk--;
                if (colorCount == 0)
                {
                    colorCount = ReadRipNumber(ref bits);
                    repeat = !repeat;
                }
                colorCount--;
                if (!repeat)
                    rgb = bits.Take(1) != 0 ? previous[x] : rgb + ReadRipDelta(ref bits, rgb, quant, alpha: true);
                int opacity = alpha == 31 ? 255 : alpha << 3;
                int pixel = (rgb + bias) | (opacity << 24);
                BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4 * ((y + top) * stride + x + left)), pixel);
                previous[x++] = rgb;
            }
        }
    }

    private static int ReadRipDelta(ref BurikoBits bits, int previous, RipQuantization quant, bool alpha)
    {
        int green = bits.Take(1) != 0 ? ReadRipSigned(ref bits) : 0;
        int blueBias = ReadRipQuantStep(ref bits, quant.Quantizer);
        int redBias = ReadRipQuantStep(ref bits, quant.Quantizer);
        int common = !alpha && quant.Blue == 6 && quant.Green == 7 && quant.Red == 6 ? green >> 1 : green;
        int blue = common, red = common;
        if (alpha || quant.Clamp)
        {
            int b = (previous >> quant.BlueShift) & quant.BlueMask;
            int r = (previous >> quant.RedShift) & quant.RedMask;
            blue = Math.Clamp(common, -b, quant.BlueMask - b);
            red = Math.Clamp(common, -r, quant.RedMask - r);
        }
        return ((blue + blueBias) << quant.BlueShift) + ((red + redBias) << quant.RedShift) + (green << quant.GreenShift);
    }

    private static int ReadRipQuantStep(ref BurikoBits bits, int quantizer)
    {
        if (bits.Take(1) == 0) return 0;
        bool negative = bits.Take(1) != 0;
        int index = ReadRipNumber(ref bits);
        Need(index < 256);
        int value = RipQuantTable[(quantizer << 8) + index];
        return negative ? -value : value;
    }

    private static int ReadRipNumber(ref BurikoBits bits)
    {
        int value = 1;
        while (bits.Take(1) != 0)
        {
            Need(value < 1 << 23);
            value = (value << 1) | bits.Take(1);
        }
        return value;
    }

    private static int ReadRipSigned(ref BurikoBits bits)
    {
        bool negative = bits.Take(1) != 0;
        int value = ReadRipNumber(ref bits);
        return negative ? -value : value;
    }

    private static readonly byte[] RipQuantTable = Convert.FromHexString(
        "000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F202122232425262728292A2B2C2D2E2F" +
        "303132333435363738393A3B3C3D3E3F404142434445464748494A4B4C4D4E4F505152535455565758595A5B5C5D5E5F" +
        "606162636465666768696A6B6C6D6E6F707172737475767778797A7B7C7D7E7F000102030405060708090A0B0C0D0E0F" +
        "101112131415161718191A1B1C1D1E1F202122232425262728292A2B2C2D2E2F303132333435363738393A3B3C3D3E3F" +
        "404142434445464748494A4B4C4D4E4F505152535455565758595A5B5C5D5E5F606162636465666768696A6B6C6D6E6F" +
        "707172737475767778797A7B7C7D7E7F" +
        "0001020406090C0F1316191C1F23272B3034383C4044484C5054585C6064686C707172737475767778797A7B7C7D7E7F" +
        "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000" +
        "000000000000000000000000000000000000000000000000000000000000000000010202030304040405050506060607" +
        "0707070808080909090A0A0A0B0B0B0C0C0C0C0D0D0D0D0E0E0E0E0F0F0F0F0F10101010111111111212121213131313" +
        "1414141415151515161616161717171718181818191919191A1A1A1A1B1B1B1B1C1C1C1C1D1D1D1D1E1E1E1E1F1F1F1F" +
        "202122232425262728292A2B2C2D2E2F" +
        "00010204080C1014181B1E22262A2E32363A3E42464B50555A5F64696E73787D00000000000000000000000000000000" +
        "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000" +
        "000000000000000000000000000000000000000000000000000000000000000000010202030303030404040405050505" +
        "06060606070707070808080909090A0A0A0A0B0B0B0B0C0C0C0C0D0D0D0D0E0E0E0E0F0F0F0F10101010111111111212" +
        "1212131313131414141414151515151516161616161717171717181818181819191919191A1A1A1A1A1B1B1B1B1B1C1C" +
        "1C1C1C1D1D1D1D1D1E1E1E1E1E1F1F1F" +
        "000103070C10151A20252A30363C42485054585C6064686C7074787B7C7D7E7F00000000000000000000000000000000" +
        "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000" +
        "000000000000000000000000000000000000000000000000000000000000000000010102020202030303030304040404" +
        "05050505050606060606070707070707080808080809090909090A0A0A0A0A0A0B0B0B0B0B0B0C0C0C0C0C0C0D0D0D0D" +
        "0D0D0E0E0E0E0E0E0F0F0F0F0F0F0F0F1010101011111111121212121313131314141414151515151616161617171717" +
        "18181818191919191A1A1A1B1C1D1E1F" +
        "000103070D131A21282F363E464E565E686A6C6E7072747678797A7B7C7D7E7F00000000000000000000000000000000" +
        "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000" +
        "000000000000000000000000000000000000000000000000000000000000000000010102020202030303030303040404" +
        "04040405050505050505060606060606060707070707070708080808080808090909090909090A0A0A0A0A0A0A0A0B0B" +
        "0B0B0B0B0B0B0C0C0C0C0C0C0C0C0D0D0D0D0D0D0D0D0E0E0E0E0E0E0E0E0F0F0F0F0F0F0F0F0F0F1010111112121313" +
        "141415151616171718191A1B1C1D1E1F" +
        "0001040A11182028323C46505A646E780000000000000000000000000000000000000000000000000000000000000000" +
        "000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000" +
        "000000000000000000000000000000000000000000000000000000000000000000010101020202020202030303030303" +
        "030404040404040405050505050505050606060606060606070707070707070707070808080808080808080809090909" +
        "0909090909090A0A0A0A0A0A0A0A0A0A0B0B0B0B0B0B0B0B0B0B0C0C0C0C0C0C0C0C0C0C0D0D0D0D0D0D0D0D0D0D0E0E" +
        "0E0E0E0E0E0E0E0E0F0F0F0F0F0F0F0F");
}
