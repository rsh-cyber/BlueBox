namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? MinkHyperWorksCandidate(ReadOnlySpan<byte> head, string extension, long size)
    {
        if (size > 16 && MinkFdHeader(head)) return "BMP/FD";
        if (size >= 66 && HyperWorksGHeader(head) && (U(head, 0) == 0x7d00 || extension == ".g")) return "G";
        if (size > 24 && HyperWorksI24Header(head)) return "I24";
        if (PaprikaNpHeader(head, size)) return "PIC/NP";
        return SarangAbcHeader(head, size) ? "ABC" : null;
    }

    private static bool HyperWorksGHeader(ReadOnlySpan<byte> head) =>
        head.Length >= 12 && U(head, 2) == 0x1a47 && U(head, 8) > 0 && U(head, 10) > 0;

    private static bool HyperWorksI24Header(ReadOnlySpan<byte> head) =>
        head.Length >= 24 && (head.StartsWith("I24 "u8) || head.StartsWith("I24A"u8)) &&
        U(head, 12) > 0 && U(head, 14) > 0 && U(head, 16) == 24;

    internal static (byte[] Body, string Ext) ReadHyperWorksG(ReadOnlySpan<byte> data, CancellationToken token,
        out int x, out int y)
    {
        Need(data.Length >= 66 && HyperWorksGHeader(data));
        x = (short)U(data, 4); y = (short)U(data, 6);
        int width = U(data, 8), height = U(data, 10), count = PixelCount(width, height);
        int groupColumns = ((width + 7) & -8) / 2, groupRows = (height + 1) / 2;
        int pitch = Math.Max(0x142, groupColumns + 2);
        var blocks = new ushort[pitch * 3 + 1];
        Span<int> rows = stackalloc int[3] { 1, 1 + pitch, 1 + 2 * pitch };
        Span<byte> colorRanks = stackalloc byte[256];
        for (int n = 0; n < colorRanks.Length; n++) colorRanks[n] = (byte)((n + (n >> 4) + 1) & 15);
        var codebooks = HyperWorksGCodebooks.Value;
        var bits = new BurikoBits(data[64..]);
        var indices = new byte[count];

        for (int by = 0; by < groupRows; by++)
        {
            token.ThrowIfCancellationRequested();
            (rows[0], rows[1], rows[2]) = (rows[2], rows[0], rows[1]);
            int start = rows[0];
            for (int bx = 0; bx < groupColumns;)
            {
                if (bits.Take(1) != 0)
                {
                    blocks[start + bx] = ReadHyperGColor(ref bits, colorRanks, codebooks[2],
                        blocks[rows[1] + bx], blocks[rows[1] + bx - 1], blocks[start + bx - 1]);
                    bx++;
                    continue;
                }
                int run = codebooks[0].Read(ref bits);
                if (run >= 64) run += codebooks[0].Read(ref bits);
                int move = 2 * codebooks[1].Read(ref bits);
                var neighbors = HyperGNeighbors;
                int src = rows[neighbors[move + 1]] + neighbors[move] + bx;
                Need(run > 0 && run <= groupColumns - bx && src >= 0 && src <= blocks.Length - run);
                for (int end = bx + run; bx < end; bx++)
                    blocks[start + bx] = blocks[src++];
            }

            for (int bx = 0; bx * 2 < width; bx++)
            {
                int word = blocks[start + bx], srcY = by * 2, px = bx * 2;
                indices[srcY * width + px] = (byte)HyperNib(word, 1);
                if (srcY + 1 < height) indices[(srcY + 1) * width + px] = (byte)HyperNib(word, 3);
                if (px + 1 < width)
                {
                    indices[srcY * width + px + 1] = (byte)HyperNib(word, 0);
                    if (srcY + 1 < height) indices[(srcY + 1) * width + px + 1] = (byte)HyperNib(word, 2);
                }
            }
        }

        ReadOnlySpan<byte> paletteOrder = [0,1,4,5,2,3,6,7,8,9,12,13,10,11,14,15];
        Span<byte> palette = stackalloc byte[64];
        for (int i = 0; i < 16; i++)
        {
            int at = 12 + paletteOrder[i] * 3;
            for (int c = 0; c < 3; c++)
            {
                int value = data[at + c];
                palette[4 * i + 2 - c] = (byte)(value | (value << 4));
            }
        }
        return FromPalette(width, height, indices, palette, width, token, bottomUp: false);
    }

    private static ReadOnlySpan<sbyte> HyperGNeighbors =>
        [0,1,1,1,-1,0,-1,1,-4,0,-2,0,2,1,-2,1,4,1,0,2,1,2,-1,2,-8,0,-4,1,8,1,-2,2,2,2,
         -4,2,4,2,8,2,-8,1,-16,0,-8,2,16,1,16,2,-16,1,-16,2];

    private static int HyperNib(int word, int plane) => (word >> (4 * plane)) & 15;

    private static ushort ReadHyperGColor(ref BurikoBits bits, scoped Span<byte> ranks, HyperWorksCodebook codes,
        int north, int diagonal, int west)
    {
        int n0 = HyperNib(north, 0), n1 = HyperNib(north, 1), n2 = HyperNib(north, 2), n3 = HyperNib(north, 3);
        int m0 = HyperNib(diagonal, 0), m1 = HyperNib(diagonal, 1), m2 = HyperNib(diagonal, 2), m3 = HyperNib(diagonal, 3);
        int p0 = HyperNib(west, 0), p1 = HyperNib(west, 1), p2 = HyperNib(west, 2), p3 = HyperNib(west, 3);

        int r1 = n1 != n3 && (n1 != m1 || n1 != p1) ? (p0 == p1 ? p0 : m2) : n1;
        r1 = ReadHyperGIndex(ref bits, ranks, codes, r1);
        int r0 = n0 != n2 && (n0 != m0 || n0 != p0) ? (r1 == p1 ? p1 : n3) : n0;
        r0 = ReadHyperGIndex(ref bits, ranks, codes, r0);
        int r3 = r1 != n3 && (n3 != m3 || n3 != p3) ? (p2 == p3 ? p2 : p0) : n3;
        r3 = ReadHyperGIndex(ref bits, ranks, codes, r3);
        int r2 = n2 != r0 && (n2 != m2 || n2 != p2) ? (p3 == r3 ? p3 : r1) : n2;
        r2 = ReadHyperGIndex(ref bits, ranks, codes, r2);
        return (ushort)((r3 << 12) | (r2 << 8) | (r1 << 4) | r0);
    }

    private static int ReadHyperGIndex(ref BurikoBits bits, scoped Span<byte> ranks, HyperWorksCodebook codes, int predicted)
    {
        if (bits.Take(1) == 0) return predicted;
        int position = codes.Read(ref bits);
        Need(position < 16);
        var context = ranks.Slice(16 * predicted, 16);
        byte value = context[position];
        context[..position].CopyTo(context[1..]);
        return context[0] = value;
    }

    private static readonly Lazy<HyperWorksCodebook[]> HyperWorksGCodebooks = new(() =>
    [
        HyperGCodebook(
            "0000030002002008000d004209001202180c003502190c0030010d0b0024010e0b0025021e0c002f021f0c0039" +
            "0044090013008a0a001a01160b0026022e0c0031022f0c0033002308000e00090600070005050005001807000a" +
            "006409001400ca0a001d00cb0a001b03300c003403310c003601990b002700cd0a001c03380c003c0ce40e0040" +
            "0ce50e00003398100100339910014019cd0f00c00ce70e0080019d0b0028033c0c003a033d0c0032033e0c0037" +
            "033f0c003b001a07000b003608000f006e09001501bc0b002b01bd0b002c00df0a001e000e060008003c080010" +
            "007a09001601ec0b002903da0c003d03db0c003800f70a001f007c090017007d090018003f0800110004040004" +
            "000a050006002c07000c01680a002001690a002202d40b002a02d50b002d016b0a0021016c0a002305b40c003f" +
            "05b50c003e02db0b002e00b7090019001706000900030300030001010001"),
        HyperGCodebook(
            "000005000400040700170005070016000306000e0001040003000806000d000906000c00050500060006050007" +
            "000705000500080500080024070014002507001800130600100014060011001506000f000b05000a0003030001" +
            "00200600130021060012001105000b0048070019004907001a0025060015001305000900050300020003020000"),
        HyperGCodebook(
            "000004000200020500040006060006000e070008001e08000a001f08000b00020400030006050005000e060007" +
            "001e070009007c09000d007d09000e003f08000c00010200010001010000"),
    ]);

    private static HyperWorksCodebook HyperGCodebook(string packed)
    {
        var data = Convert.FromHexString(packed);
        var book = new HyperWorksCodebook(data.Length / 5 * 16 + 1);
        for (int i = 0; i < data.Length; i += 5)
            book.Add((data[i] << 8) | data[i + 1], data[i + 2], (data[i + 3] << 8) | data[i + 4]);
        return book;
    }

    private static (byte[] Body, string Ext) ReadHyperWorksI24(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(data.Length > 24 && HyperWorksI24Header(data));
        int width = U(data, 12), height = U(data, 14), count = PixelCount(width, height);
        int pitch = width * 3;
        var output = new byte[count * 3];
        var rows = new byte[][] { new byte[pitch], new byte[pitch], new byte[pitch] };
        Span<sbyte> neighbors = stackalloc sbyte[] { -1,0,0,1,1,1,-1,1,2,1,-2,1,-2,0,0,2,1,2,-1,2,-3,0 };
        bool moveFirst = data[3] == 'A';
        var bits = new BurikoBits(data[24..]);
        HyperWorksCodebook? colors = null, positions = null, deltas = null;
        int remaining = 0;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            var line = rows[2];
            (rows[1], rows[2], rows[0]) = (rows[0], rows[1], line);
            for (int x = 0; x < width;)
            {
                if (remaining == 0)
                {
                    colors = I24Codebook(ref bits, 342);
                    positions = I24Codebook(ref bits, 11);
                    deltas = I24Codebook(ref bits, 251);
                    remaining = 0x4000;
                }
                remaining--;

                int command = colors!.Read(ref bits);
                int rank = 2 * positions!.Read(ref bits);
                sbyte dx = neighbors[rank], dy = neighbors[rank + 1];
                if (rank > 0)
                {
                    if (moveFirst)
                    {
                        neighbors[..rank].CopyTo(neighbors[2..]);
                        neighbors[0] = dx; neighbors[1] = dy;
                    }
                    else
                    {
                        neighbors[rank] = neighbors[rank - 2];
                        neighbors[rank + 1] = neighbors[rank - 1];
                        neighbors[rank - 2] = dx; neighbors[rank - 1] = dy;
                    }
                }

                int src = 3 * (x + dx), dst = 3 * x;
                if (command >= 216)
                {
                    int run = command - 214;
                    Need(run <= width - x && src >= 0 && src <= pitch - 3 * run);
                    var input = rows[dy];
                    for (int i = 0; i < run * 3; i++) line[dst + i] = input[src + i];
                    x += run;
                    continue;
                }
                Need(src >= 0 && src <= pitch - 3);
                int place = 36;
                for (int c = 2; c >= 0; c--, place /= 6)
                {
                    int delta = command / place % 6 - 3;
                    if (delta == -3) delta = deltas!.Read(ref bits) + 3;
                    line[dst + c] = (byte)(rows[dy][src + c] - delta);
                }
                x++;
            }
            line.CopyTo(output, y * pitch);
        }
        return Raster(width, height, output, 3, false, false, token);
    }

    private static HyperWorksCodebook I24Codebook(ref BurikoBits bits, int alphabet)
    {
        int entries = Math.Max(0, I24Number(ref bits) - 1);
        Need(entries <= alphabet);
        var lengths = new byte[alphabet];
        if (entries != 0)
        {
            int width = bits.Take(3), cursor = 0;
            while (entries > 0)
            {
                Need(cursor < alphabet);
                if (bits.Take(1) != 0)
                {
                    int length = bits.Take(width);
                    Need(length <= 24);
                    lengths[cursor++] = (byte)length;
                    entries--;
                }
                else
                    cursor += Math.Max(I24Number(ref bits), 1);
            }
        }

        int capacity = 1;
        foreach (int length in lengths) capacity += length;
        var result = new HyperWorksCodebook(capacity);
        int code = 0;
        for (int width = 1; width <= 24; width++)
        {
            code <<= 1;
            for (int i = 0; i < lengths.Length; i++)
            {
                if (lengths[i] != width) continue;
                Need(code < (1 << width));
                result.Add(code++, width, i);
            }
        }
        return result;
    }

    private static int I24Number(ref BurikoBits bits)
    {
        if (bits.Take(1) != 0) return 0;
        int length = 1;
        while (bits.Take(1) == 0) Need(++length <= 10);
        return (1 << length) | bits.Take(length);
    }

    private sealed class HyperWorksCodebook(int capacity)
    {
        private readonly int[] next = new int[2 * capacity];
        private int count = 1;

        internal void Add(int code, int length, int symbol)
        {
            int node = 0;
            for (int at = length - 1; at >= 0; at--)
            {
                int edge = node * 2 + ((code >> at) & 1);
                if (at == 0)
                {
                    Need(next[edge] == 0);
                    next[edge] = ~symbol;
                }
                else
                {
                    if (next[edge] == 0) next[edge] = count++;
                    node = next[edge];
                    Need(node > 0);
                }
            }
        }

        internal int Read(ref BurikoBits bits)
        {
            int node = 0;
            do
            {
                node = next[2 * node + bits.Take(1)];
                Need(node != 0);
            }
            while (node > 0);
            return ~node;
        }
    }
}
