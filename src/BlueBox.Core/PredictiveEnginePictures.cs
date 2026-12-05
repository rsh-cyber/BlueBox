namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static bool IsAbogadoKg(ReadOnlySpan<byte> head) =>
        head.StartsWith("KG"u8) && head[2] is 1 or 2 && head[3] is 0 or 2;

    private static (byte[] Body, string Ext) ReadAbogadoKg(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(data.Length >= 0x30 && IsAbogadoKg(data));
        int width = U(data, 4), height = U(data, 6), count = PixelCount(width, height);
        Need(count >= 2);
        int components = data[3] == 2 ? 3 : 1;
        int paletteOffset = components == 1 ? I(data, 12) : 0;
        int colorOffset = I(data, 16), alphaOffset = data[2] == 2 ? I(data, 44) : 0;
        Need(colorOffset is >= 0x30 && colorOffset < data.Length);
        Need(alphaOffset == 0 || (alphaOffset >= 0x30 && alphaOffset < data.Length && alphaOffset != colorOffset));

        ReadOnlySpan<byte> palette = default;
        if (components == 1)
        {
            Need(paletteOffset is >= 0x30 && paletteOffset <= data.Length - 1024);
            Need(colorOffset < paletteOffset || colorOffset >= paletteOffset + 1024);
            Need(alphaOffset < paletteOffset || alphaOffset >= paletteOffset + 1024);
            palette = data.Slice(paletteOffset, 1024);
        }

        int colorEnd = KgStreamEnd(colorOffset, data.Length, paletteOffset, alphaOffset);
        var bits = new BurikoBits(data[colorOffset..colorEnd]);
        var color = new byte[count * components];
        Span<byte> dictionary = stackalloc byte[2048];
        ResetKgDictionary(dictionary);
        for (int channel = 0; channel < components; channel++)
            DecodeKgChannel(ref bits, color, width, components, channel, dictionary, token);
        if (alphaOffset == 0)
            return components == 1 ? FromPalette(width, height, color, palette, width, token) :
                Raster(width, height, color, 3, true, false, token);

        int alphaEnd = KgStreamEnd(alphaOffset, data.Length, paletteOffset, colorOffset);
        bits = new BurikoBits(data[alphaOffset..alphaEnd]);
        var alpha = new byte[count];
        ResetKgDictionary(dictionary);
        DecodeKgChannel(ref bits, alpha, width, 1, 0, dictionary, token);
        var bgra = new byte[4 * count];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int src = (height - 1 - y) * width;
            for (int x = 0, dst = 4 * y * width; x < width; x++, src++, dst += 4)
            {
                if (components == 1)
                    palette.Slice(4 * color[src], 3).CopyTo(bgra.AsSpan(dst));
                else
                    color.AsSpan(3 * src, 3).CopyTo(bgra.AsSpan(dst));
                bgra[dst + 3] = alpha[src];
            }
        }
        return Encode(width, height, bgra, token);
    }

    private static int KgStreamEnd(int start, int length, int palette, int other)
    {
        if (palette > start) length = Math.Min(palette, length);
        if (other > start) length = Math.Min(other, length);
        return length;
    }

    private static void ResetKgDictionary(Span<byte> dictionary)
    {
        for (int i = 0; i < dictionary.Length; i++) dictionary[i] = (byte)(i & 7);
    }

    private static void DecodeKgChannel(ref BurikoBits bits, Span<byte> raster, int width, int step, int channel,
        scoped Span<byte> dictionary, CancellationToken token)
    {
        raster[channel] = (byte)bits.Take(8);
        raster[channel + step] = (byte)bits.Take(8);
        for (int dst = channel + 2 * step; dst < raster.Length;)
        {
            if ((dst & 0x3ff) < step) token.ThrowIfCancellationRequested();
            if (bits.Take(1) == 0)
            {
                var symbols = dictionary.Slice(raster[dst - step] * 8, 8);
                byte value = bits.Take(1) != 0 ? (byte)bits.Take(8) : symbols[bits.Take(3)];
                raster[dst] = value;
                dst += step;
                int index = symbols.IndexOf(value);
                if (index < 0) index = symbols.Length - 1;
                symbols[..index].CopyTo(symbols[1..]);
                symbols[0] = value;
                continue;
            }

            int pixelsBack = 1;
            if (bits.Take(1) != 0)
            {
                pixelsBack = bits.Take(2) switch
                {
                    0 => width,
                    1 => width - 1,
                    2 => width + 1,
                    _ => 2,
                };
            }
            int distance = pixelsBack * step;
            long run = ReadKgRun(ref bits);
            Need(run > 0 && run <= 1 + (raster.Length - 1 - dst) / step && distance > 0 && dst - distance >= channel);
            for (int end = dst + (int)run * step; dst < end; dst += step)
                raster[dst] = raster[dst - distance];
        }
    }

    private static long ReadKgRun(ref BurikoBits bits)
    {
        int run = bits.Take(2);
        if (run != 0) return run;
        run = bits.Take(4);
        if (run != 0) return run + 3;
        run = bits.Take(8);
        if (run != 0) return run;
        run = bits.Take(16);
        return run != 0 ? run : ((long)bits.Take(16) << 16) + bits.Take(16);
    }

    private static bool KaasPicHeader(ReadOnlySpan<byte> head, long length)
    {
        if (head.Length < 18 || head[0] is not (5 or 6 or 8 or 9)) return false;
        int width = U(head, 2), height = U(head, 4), control = I(head, 8), data = I(head, 12);
        if (width is < 1 or > 4096 || height is < 1 or > 4096 || control < 0 || data < 0 ||
            (long)control + data > length - 18) return false;
        return head[0] == 6 ? 18L + width * height * 3 == length : control > 0 && data > 0;
    }

    private static (byte[] Body, string Ext) ReadKaasPic(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(KaasPicHeader(data, data.Length));
        int width = U(data, 2), height = U(data, 4), expected = 3 * PixelCount(width, height);
        int mode = data[0];
        if (mode == 6)
        {
            int key = data[1] & 63;
            var raw = data[18..].ToArray();
            // The KAAS table is the low byte of successive MSVCRT rand() values with seed 1.
            Span<byte> mask = stackalloc byte[320];
            uint state = 1;
            for (int i = 0; i < mask.Length; i++)
            {
                state = unchecked(state * 214013u + 2531011u);
                mask[i] = (byte)(state >> 16);
            }
            for (int i = 0; i < raw.Length; i++)
                raw[i] -= mask[key + (i & 255)];
            return Raster(width, height, raw, 3, false, false, token);
        }

        int controls = I(data, 8), literals = I(data, 12);
        var operations = new KaasPackedFields(data.Slice(18, controls), 2);
        var payload = data.Slice(18 + controls, literals);
        var extra = new KaasPackedFields(data[(18 + controls + literals)..], 4);
        // Compression can extend writes by up to 96 pixels past the visible rectangle.
        var output = new byte[expected + 96 * 3];
        int src = 0, dst = 0;
        while (mode != 5 || operations.More)
        {
            if ((dst & 0xfff) == 0) token.ThrowIfCancellationRequested();
            int operation = operations.Next();
            if (operation == 0)
            {
                int bytes = mode == 5 ? 1 : mode == 8 ? 3 : 3 * (operations.Next() + 1);
                Need(bytes <= payload.Length - src && bytes <= output.Length - dst);
                payload.Slice(src, bytes).CopyTo(output.AsSpan(dst));
                src += bytes;
                dst += bytes;
                continue;
            }

            int run, distance;
            if (mode == 5)
            {
                if (operation == 1)
                {
                    run = extra.Next() + 2;
                    distance = ReadByte(payload, ref src) + 2;
                }
                else if (operation == 2)
                {
                    int code = ReadKaasWord(payload, ref src);
                    if (code == 0) break;
                    run = (code >> 12) + 2;
                    distance = (code & 0xfff) + 2;
                }
                else
                {
                    distance = ((extra.Next() << 8) | ReadByte(payload, ref src)) + 2;
                    run = ReadByte(payload, ref src) + 18;
                }
            }
            else
            {
                int code;
                if (operation == 1)
                {
                    code = (extra.Next() << 8) | ReadByte(payload, ref src);
                    run = (code >> 10) + 1;
                    distance = (code & 0x3ff) + 1;
                }
                else
                {
                    code = ReadKaasWord(payload, ref src);
                    if (operation == 3)
                    {
                        code |= extra.Next() << 16;
                        if (code == 0) break;
                    }
                    run = (code >> 14) + (operation == 2 ? 1 : 5);
                    distance = (code & 0x3fff) + 1;
                }
                run *= 3;
                distance *= 3;
            }
            Need(distance <= dst && run <= output.Length - dst);
            for (int end = dst + run; dst < end; dst++) output[dst] = output[dst - distance];
        }
        Need(dst >= expected);
        return Raster(width, height, output.AsSpan(0, expected), 3, false, false, token);
    }

    private static int ReadKaasWord(ReadOnlySpan<byte> data, ref int src)
    {
        Need(src <= data.Length - 2);
        int word = U(data, src);
        src += 2;
        return word;
    }

    private ref struct KaasPackedFields(ReadOnlySpan<byte> source, int width)
    {
        private readonly ReadOnlySpan<byte> data = source;
        private int bit;
        internal bool More => bit / 8 < data.Length;
        internal int Next()
        {
            Need(More);
            int value = (data[bit / 8] >> (bit & 7)) & ((1 << width) - 1);
            bit += width;
            return value;
        }
    }

    private static ReadOnlySpan<byte> GbcZigzag =>
        [0,1,8,16,9,2,3,10,17,24,32,25,18,11,4,5,
         12,19,26,33,40,48,41,34,27,20,13,6,7,14,21,28,
         35,42,49,56,57,50,43,36,29,22,15,23,30,37,44,51,
         58,59,52,45,38,31,39,46,53,60,61,54,47,55,62,63];

    private static (byte[] Body, string Ext) ReadPrimelGbc(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(data.Length > 48 && data.StartsWith("GBCF"u8));
        int width = I(data, 8), height = I(data, 12), count = PixelCount(width, height);
        int depth = U(data, 16);
        Need(depth is 8 or 24 or 32);
        int components = depth / 8;
        bool v2 = (U(data, 18) & 0xff00) == 0x800;
        var output = new byte[count * components];
        Span<byte> block = stackalloc byte[64 * components];
        var bits = new BurikoBits(data[48..]);
        for (int by = 0; by < height; by += 8)
        for (int bx = 0; bx < width; bx += 8)
        {
            token.ThrowIfCancellationRequested();
            for (int channel = 0; channel < components; channel++)
            {
                var plane = block.Slice(64 * channel, 64);
                if (v2) RestoreGbcV2(plane, ref bits);
                else RestoreGbcV1(plane, ref bits, channel == 0);
            }

            for (int y = 0; y < 8 && by + y < height; y++)
            for (int x = 0; x < 8 && bx + x < width; x++)
            {
                int dst = ((by + y) * width + bx + x) * components;
                int pixel = y * 8 + x;
                if (v2 && components > 1)
                {
                    output[dst] = block[128 + pixel];
                    output[dst + 1] = block[64 + pixel];
                    output[dst + 2] = block[pixel];
                    if (components == 4) output[dst + 3] = block[192 + pixel];
                }
                else
                {
                    int bias = v2 ? 0 : 128;
                    for (int channel = 0; channel < components; channel++)
                        output[dst + components - 1 - channel] = (byte)(block[64 * channel + pixel] - bias);
                }
            }
        }
        return components == 1 ? Gray(width, height, output, false, token) :
            Raster(width, height, output, components, false, components == 4, token);
    }

    private static void RestoreGbcV1(scoped Span<byte> plane, ref BurikoBits bits, bool serial)
    {
        int last = 0;
        foreach (int index in GbcZigzag)
        {
            int value = ReadGbcCoefficient(ref bits, bits.Take(4));
            if (serial)
            {
                last += value;
                value = last;
            }
            plane[index] = (byte)value;
        }
        if (serial) return;
        for (int i = 1; i < 8; i++)
        {
            plane[i] += plane[i - 1];
            plane[i * 8] += plane[i * 8 - 8];
        }
        for (int row = 8; row < 64; row += 8)
        for (int x = 1; x < 8; x++)
            plane[row + x] += plane[row + x - 9];
    }

    private static void RestoreGbcV2(scoped Span<byte> plane, ref BurikoBits bits)
    {
        plane.Clear();
        for (int index = 0; index < 64;)
        {
            int size = bits.Take(4);
            if (size != 0)
            {
                plane[GbcZigzag[index++]] = (byte)ReadGbcCoefficient(ref bits, size);
                continue;
            }
            int zeros = 1;
            while (zeros < 16 && bits.Take(1) != 0) zeros++;
            if (zeros == 16) break;
            index += zeros;
        }
        for (int row = 0; row < 64; row += 8)
        for (int x = 1; x < 8; x++)
            plane[row + x] += plane[row + x - 1];
        for (int i = 8; i < 64; i++)
            plane[i] += plane[i - 8];
    }

    private static int ReadGbcCoefficient(ref BurikoBits bits, int size) =>
        size switch
        {
            0 or 1 => size,
            <= 7 => bits.Take(size - 1) + (1 << (size - 1)),
            8 or 9 => 7 - size,
            _ => bits.Take(size - 9) - (2 << (size - 9)),
        };
}
