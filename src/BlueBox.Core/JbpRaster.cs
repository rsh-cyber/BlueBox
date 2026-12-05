namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static ReadOnlySpan<byte> JbpZigzag =>
        [1,8,16,9,2,3,10,17,24,32,25,18,11,4,5,12,
         19,26,33,40,48,41,34,27,20,13,6,7,14,21,28,35,
         42,49,56,57,50,43,36,29,22,15,23,30,37,44,51,58,
         59,52,45,38,31,39,46,53,60,61,54,47,55,62,63];

    private static PgdRaster DecodeJbp1(ReadOnlySpan<byte> data, CancellationToken token)
    {
        const int tablesLength = 0x110;
        Need(data.Length >= 0x24 + tablesLength && data.StartsWith("JBP1"u8));
        int width = U(data, 16), height = U(data, 18), count = PixelCount(width, height);
        int tables = I(data, 4), dcSize = I(data, 28), acSize = I(data, 32);
        uint flags = (uint)I(data, 8);
        int alignment = (int)((flags >> 28) & 3);
        Need(alignment != 3 && tables >= 0x24 && dcSize >= 0 && acSize >= 0 &&
            tables + (long)tablesLength + dcSize + acSize == data.Length);
        int widthAlign = alignment == 0 ? 8 : alignment == 1 ? 16 : 32;
        int heightAlign = alignment == 0 ? 8 : 16;
        int paddedWidth = (width + widthAlign - 1) & ~(widthAlign - 1);
        int paddedHeight = (height + heightAlign - 1) & ~(heightAlign - 1);
        PixelCount(paddedWidth, paddedHeight);
        int blocksX = paddedWidth / 16, blocksY = paddedHeight / 16;
        var dcTree = new JbpEntropyTree(data.Slice(tables, 64));
        var acTree = new JbpEntropyTree(data.Slice(tables + 64, 64));
        var runs = data.Slice(tables + 128, 16);
        ReadOnlySpan<byte> quant = data.Slice(tables + 144, 128);
        if ((flags & 0x08000000) == 0) quant = new byte[128];
        int stream = tables + tablesLength;
        var dc = new PdtLsb(data.Slice(stream, dcSize));
        var ac = new PdtLsb(data.Slice(stream + dcSize, acSize));

        var baseline = new short[blocksX * blocksY * 6];
        int prior = 0;
        for (int i = 0; i < baseline.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            prior += JbpValue(ref dc, dcTree.Next(ref dc));
            baseline[i] = unchecked((short)prior);
        }
        var pixels = new byte[count * 4];
        if (blocksX * 16 < width || blocksY * 16 < height)
        {
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if ((i & 65535) == 3) token.ThrowIfCancellationRequested();
                pixels[i] = 255;
            }
        }
        Span<short> samples = stackalloc short[6 * 64];
        for (int blockY = 0; blockY < blocksY; blockY++)
        {
            for (int blockX = 0; blockX < blocksX; blockX++)
            {
                token.ThrowIfCancellationRequested();
                samples.Clear();
                int dcIndex = 6 * (blockY * blocksX + blockX);
                for (int plane = 0; plane < 6; plane++)
                {
                    var patch = samples.Slice(plane * 64, 64);
                    patch[0] = baseline[dcIndex + plane];
                    for (int index = 0; index < 63;)
                    {
                        int symbol = acTree.Next(ref ac);
                        if (symbol == 15) break;
                        if (symbol == 0)
                        {
                            int run = 0;
                            while (ac.Next() != 0) Need(++run < runs.Length);
                            int step = runs[run] + 1;
                            Need(step <= 63 - index);
                            index += step;
                        }
                        else
                        {
                            patch[JbpZigzag[index++]] = (short)JbpValue(ref ac, symbol);
                        }
                    }
                    JbpInverseTransform(patch, plane < 4 ? quant[..64] : quant[64..]);
                }
                JbpWriteMacroblock(samples, pixels, width, height, blockX * 16, blockY * 16);
            }
        }
        return new() {Width = width, Height = height, Bgra = pixels};
    }

    private static int JbpValue(ref PdtLsb bits, int length)
    {
        if (length == 0) return 0;
        int value = 0;
        for (int i = 0; i < length; i++) value = (value << 1) | bits.Next();
        return value >= (1 << (length - 1)) ? value : value - ((1 << length) - 1);
    }

    private sealed class JbpEntropyTree
    {
        private readonly int[] children = new int[30];

        internal JbpEntropyTree(ReadOnlySpan<byte> data)
        {
            const uint max = 2_099_999_999;
            var weights = new uint[31];
            var queue = new PriorityQueue<int, (uint Weight,int Index)>();
            for (int i = 0; i < 16; i++)
            {
                weights[i] = (uint)I(data, i * 4);
                Need(weights[i] < max);
                queue.Enqueue(i, (weights[i],i));
            }
            for (int node = 16; node < 31; node++)
            {
                int left = queue.Dequeue(), right = queue.Dequeue();
                ulong weight = (ulong)weights[left] + weights[right];
                Need(weight < max);
                int index = (node - 16) * 2;
                children[index] = left;
                children[index + 1] = right;
                weights[node] = (uint)weight;
                queue.Enqueue(node, (weights[node],node));
            }
        }

        internal int Next(ref PdtLsb input)
        {
            int node = 30;
            while (node >= 16) node = children[2 * (node - 16) + input.Next()];
            return node;
        }
    }

    // JBP uses its integer inverse DCT before 4:2:0 chroma expansion.
    private static void JbpInverseTransform(Span<short> block, ReadOnlySpan<byte> quant)
    {
        Span<int> input = stackalloc int[8], output = stackalloc int[8];
        for (int x = 0; x < 8; x++)
        {
            for (int y = 0; y < 8; y++) input[y] = block[8 * y + x] * quant[8 * y + x];
            JbpInversePass(input, output);
            for (int y = 0; y < 8; y++) block[8 * y + x] = unchecked((short)output[y]);
        }
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++) input[x] = block[8 * y + x];
            JbpInversePass(input, output);
            for (int x = 0; x < 8; x++) block[8 * y + x] = unchecked((short)(output[x] >> 3));
        }
    }

    private static void JbpInversePass(ReadOnlySpan<int> input, Span<int> output)
    {
        unchecked
        {
            int phase = ((input[2] + input[6]) * 35467) >> 16;
            int evenHigh = ((input[2] * 50159) >> 16) + phase;
            int evenLow = ((input[6] * -121094) >> 16) + phase;
            int sum = input[0] + input[4], diff = input[0] - input[4];

            int a = input[3], b = input[1], c = input[7], d = input[5];
            int mix = ((a + b + c + d) * 77062) >> 16;
            int ac = ((a + c) * -128553) >> 16;
            int ad = ((a + d) * -167963) >> 16;
            int bc = ((b + c) * -58980) >> 16;
            int bd = ((b + d) * -25570) >> 16;
            int odd1 = mix + ((b * 98390) >> 16) + bc + bd;
            int odd3 = mix + ((a * 201373) >> 16) + ac + ad;
            int odd5 = mix + ((d * 134553) >> 16) + ad + bd;
            int odd7 = mix + ((c * 19571) >> 16) + ac + bc;

            output[0] = sum + evenHigh + odd1;
            output[7] = sum + evenHigh - odd1;
            output[1] = diff + evenLow + odd3;
            output[6] = diff + evenLow - odd3;
            output[2] = diff - evenLow + odd5;
            output[5] = diff - evenLow - odd5;
            output[3] = sum - evenHigh + odd7;
            output[4] = sum - evenHigh - odd7;
        }
    }

    private static void JbpWriteMacroblock(ReadOnlySpan<short> source, Span<byte> pixels,
        int width, int height, int left, int top)
    {
        int rows = Math.Min(16, height - top), columns = Math.Min(16, width - left);
        for (int y = 0; y < rows; y++)
        {
            for (int x = 0; x < columns; x++)
            {
                int tile = (y / 8) * 2 + x / 8;
                int chroma = (y / 2) * 8 + x / 2;
                int lum = source[tile * 64 + (y & 7) * 8 + (x & 7)] + 128;
                int cb = source[4 * 64 + chroma], cr = source[5 * 64 + chroma];
                int at = 4 * ((top + y) * width + left + x);
                pixels[at] = (byte)Math.Clamp(lum + ((cb * 0x1C590) >> 16), 0, 255);
                pixels[at + 1] = (byte)Math.Clamp(lum - ((cb * 0x5810) >> 16) - ((cr * 0xB6C0) >> 16), 0, 255);
                pixels[at + 2] = (byte)Math.Clamp(lum + ((cr * 0x166F0) >> 16), 0, 255);
                pixels[at + 3] = 255;
            }
        }
    }
}
