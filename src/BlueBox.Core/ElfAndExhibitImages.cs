namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? ElfLeafEngineCandidate(ReadOnlySpan<byte> head, string extension, long length)
    {
        if (head.Length >= 20 && ElfGccMagic(head)) return "GCC";
        if (length > 36 && head.StartsWith("GYU\u001A"u8)) return "GYU";
        if (extension == ".cg" && AgsCgHeader(head, out _)) return "CG";
        if (LeafPxHeader(head, extension, length)) return "PX";
        if (head.Length >= 16 && head.StartsWith("LM"u8) && (U(head, 2) & 15) is 2 or 3 &&
            U(head, 4) is 16 or 32 && I(head, 8) > 0 && I(head, 12) > 0)
            return "LIM";
        return null;
    }

    private static bool ElfGccMagic(ReadOnlySpan<byte> source) =>
        source.StartsWith("G24n"u8) || source.StartsWith("G24m"u8) ||
        source.StartsWith("R24n"u8) || source.StartsWith("R24m"u8);

    internal static (byte[] Body, string Ext) ReadElfGcc(ReadOnlySpan<byte> data, CancellationToken token,
        out int x, out int y)
    {
        Need(data.Length >= 20 && ElfGccMagic(data));
        int width = U(data, 8), height = U(data, 10), count = PixelCount(width, height);
        x = (short)U(data, 4); y = (short)U(data, 6);
        bool masked = data[3] == (byte)'m';
        int start = masked ? 32 : 20;
        int packed = masked ? I(data, 12) : data.Length - start;
        Need(packed > 0 && packed <= data.Length - start);
        var color = data.Slice(start, packed);
        var raster = data[0] == (byte)'G'
            ? LegacyCompression.Lzss(color, token, 3 * count, budget: MaxBytes)
            : ReadGccRawBlocks(color, I(data, 16), count, token);
        if (!masked) return Raster(width, height, raster, 3, true, false, token);

        int aw = U(data, 24), ah = U(data, 26), alphaCount = PixelCount(aw, ah);
        int control = I(data, 28), header = start + packed;
        Need(control > 0 && control <= data.Length - header);
        var bits = new PdtLsb(data.Slice(header, control));
        var alpha = new byte[alphaCount];
        int pos = header + control;
        for (int index = 0; index < alpha.Length;)
        {
            token.ThrowIfCancellationRequested();
            int run = bits.Next() == 0 ? 1 : GccReadRun(ref bits);
            Need(run <= alpha.Length - index);
            alpha.AsSpan(index, run).Fill(ReadByte(data, ref pos));
            index += run;
        }
        Need(pos == data.Length);
        if (x < 0 || y < 0 || width > aw - x || height > ah - y)
            return Raster(width, height, raster, 3, true, false, token);
        var pixels = new byte[count * 4];
        for (int row = 0; row < height; row++)
        {
            token.ThrowIfCancellationRequested();
            int source = (height - 1 - row) * width * 3;
            int a = (ah - 1 - (row + y)) * aw + x;
            for (int col = 0; col < width; col++)
            {
                int at = 4 * (row * width + col);
                raster.AsSpan(source + 3 * col, 3).CopyTo(pixels.AsSpan(at, 3));
                pixels[at + 3] = alpha[a + col];
            }
        }
        return Encode(width, height, pixels, token);
    }

    private static byte[] ReadGccRawBlocks(ReadOnlySpan<byte> data, int control, int count, CancellationToken token)
    {
        Need(control > 0 && control < data.Length);
        var bits = new PdtLsb(data[..control]);
        var pixels = new byte[3 * count];
        int pos = control, written = 0;
        while (written < count)
        {
            token.ThrowIfCancellationRequested();
            Need(bits.Next() == 0);
            int boundary = written + Math.Min(0xFFFF / 3, count - written);
            while (written < boundary)
            {
                int run = bits.Next() == 0 ? 1 : GccReadRun(ref bits);
                Need(run <= boundary - written && pos <= data.Length - 3);
                for (int i = 0; i < run; i++, written++)
                    data.Slice(pos, 3).CopyTo(pixels.AsSpan(3 * written, 3));
                pos += 3;
            }
        }
        Need(pos == data.Length);
        return pixels;
    }

    private static int GccReadRun(ref PdtLsb bits)
    {
        int n = bits.CountZeros(24);
        int value = 1;
        for (int i = 0; i < n; i++) value = (value << 1) | bits.Next();
        return value;
    }

    private static (byte[] Body, string Ext) ReadExhibitGyu(ReadOnlySpan<byte> input, CancellationToken token)
    {
        Need(input.Length >= 36 && input.StartsWith("GYU\u001A"u8));
        int flags = U(input, 4), mode = U(input, 6), depth = I(input, 12);
        uint key = (uint)I(input, 8);
        int width = I(input, 16), height = I(input, 20), count = PixelCount(width, height);
        int body = I(input, 24), alphaSize = I(input, 28), colors = I(input, 32);
        Need(flags != 0x80 && key != 0 && depth is 8 or 24 or 32 && body > 0 &&
            alphaSize >= 0 && (depth != 32 || alphaSize == 0) && colors is >= 0 and <= 256 &&
            (depth != 8 || colors > 0) && 36L + 4 * colors + body + alphaSize == input.Length);
        int unit = depth / 8, pitch = (width * unit + 3) & ~3;
        Need((long)pitch * height <= MaxBytes);
        int start = 36 + 4 * colors;
        var packed = input.Slice(start, body).ToArray();
        if (key != uint.MaxValue) UnscrambleGyu(packed, key);
        int size = pitch * height;
        var raster = mode switch
        {
            0x100 => packed,
            0x800 => ExpandGyuStream(packed, size, token),
            _ => LegacyCompression.Lzss(packed, token, size, budget: MaxBytes),
        };
        Need(raster.Length == size);
        byte[]? alpha = null;
        int alphaPitch = (width + 3) & ~3;
        if (alphaSize != 0)
        {
            var source = input.Slice(start + body, alphaSize);
            int expanded = alphaPitch * height;
            alpha = alphaSize == expanded ? source.ToArray() :
                LegacyCompression.Lzss(source, token, expanded, budget: MaxBytes);
        }
        var pixels = new byte[count * 4];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int row = height - 1 - y;
            for (int x = 0; x < width; x++)
            {
                int p = 4 * (y * width + x);
                if (unit == 1)
                {
                    int color = raster[row * pitch + x];
                    Need(color < colors);
                    input.Slice(36 + 4 * color, 3).CopyTo(pixels.AsSpan(p, 3));
                }
                else raster.AsSpan(row * pitch + x * unit, 3).CopyTo(pixels.AsSpan(p, 3));
                if (alpha == null) pixels[p + 3] = 255;
                else
                {
                    int level = alpha[row * alphaPitch + x];
                    pixels[p + 3] = flags == 3 ? (byte)level : (byte)Math.Min(255, level * 16);
                }
            }
        }
        return Encode(width, height, pixels, token);
    }

    private static void UnscrambleGyu(Span<byte> packed, uint key)
    {
        Span<uint> state = stackalloc uint[624];
        for (int i = 0; i < state.Length; i++)
        {
            uint high = key & 0xFFFF0000;
            key = unchecked(key * 69069 + 1);
            state[i] = high | key >> 16;
            key = unchecked(key * 69069 + 1);
        }
        // The ten swaps consume twenty values from the first MT19937 twist.
        for (int i = 0; i < 20; i += 2)
        {
            int a = (int)(GyuNextSeed(state, i) % (uint)packed.Length);
            int b = (int)(GyuNextSeed(state, i + 1) % (uint)packed.Length);
            (packed[a], packed[b]) = (packed[b], packed[a]);
        }
    }

    private static uint GyuNextSeed(ReadOnlySpan<uint> state, int index)
    {
        uint mix = (state[index] & 0x80000000) | (state[index + 1] & 0x7FFFFFFF);
        uint result = state[index + 397] ^ (mix >> 1) ^ ((mix & 1) == 0 ? 0u : 0x9908B0DF);
        result ^= result >> 11;
        result ^= (result << 7) & 0x9D2C5680;
        result ^= (result << 15) & 0xEFC60000;
        return result ^ (result >> 18);
    }

    private static byte[] ExpandGyuStream(ReadOnlySpan<byte> packed, int count, CancellationToken token)
    {
        Need(packed.Length >= 5);
        var input = new GyuControlStream(packed[4..]);
        var output = new byte[count];
        output[0] = input.Byte();
        int written = 1;
        while (written < count)
        {
            token.ThrowIfCancellationRequested();
            if (input.Bit() == 1)
            {
                output[written++] = input.Byte();
                continue;
            }
            int distance, repeat;
            if (input.Bit() == 1)
            {
                int word = (input.Byte() << 8) | input.Byte();
                int countCode = word & 7;
                repeat = countCode == 0 ? input.Byte() + 1 : countCode + 2;
                Need(repeat > 1);
                distance = 8192 - (word >> 3);
            }
            else
            {
                repeat = 2 + (input.Bit() << 1) + input.Bit();
                distance = 256 - input.Byte();
            }
            Need(distance <= written && repeat <= count - written);
            for (int i = 0; i < repeat; i++, written++) output[written] = output[written - distance];
        }
        return output;
    }

    private ref struct GyuControlStream(ReadOnlySpan<byte> body)
    {
        private readonly ReadOnlySpan<byte> source = body;
        private int at, control, mask;

        internal byte Byte() => ReadByte(source, ref at);

        internal int Bit()
        {
            if (mask == 0)
            {
                control = Byte();
                mask = 0x80;
            }
            int bit = (control & mask) == 0 ? 0 : 1;
            mask >>= 1;
            return bit;
        }
    }
}
