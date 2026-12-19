using System.Numerics;

namespace BlueBox.Core;

internal static class Bzip2Payload
{
    private const int HuffmanWidth = 20;
    private const int SelectorGroupSize = 50;
    private static readonly uint[] CrcTable = CreateCrcTable();

    internal static byte[] Decode(ReadOnlySpan<byte> data, CancellationToken token, int? expected = null,
        bool requireExactStream = false, int maxOutput = LegacyCompression.MaxOutput)
    {
        Require(data.Length >= 4 && data.StartsWith("BZh"u8) &&
            data[3] is >= (byte)'1' and <= (byte)'9', "流头");
        Require(maxOutput is >= 0 and <= LegacyCompression.MaxOutput && (!expected.HasValue || expected.Value >= 0 && expected.Value <= maxOutput), "输出尺寸");
        int limit = (data[3] - '0') * 100_000;
        var bits = new BurikoBits(data[4..]);
        byte[] symbols = new byte[limit];
        int[] permutation = new int[limit];
        using var output = new MemoryStream(Math.Min(expected ?? data.Length, 65536));
        uint combined = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int markerHigh = bits.Take(24), markerLow = bits.Take(24);
            uint crc = ((uint)bits.Take(16) << 16) | (uint)bits.Take(16);
            if (markerHigh == 0x177245 && markerLow == 0x385090)
            {
                Require(crc == combined, "流校验");
                Require(!expected.HasValue || output.Length == expected.Value, "展开长度");
                if (requireExactStream) Require(bits.Remaining <= 7 && bits.Take((int)bits.Remaining) == 0, "流尾");
                return output.ToArray();
            }
            Require(markerHigh == 0x314159 && markerLow == 0x265359, "块标记");
            bool randomized = bits.Take(1) != 0;
            int start = bits.Take(24);
            int size = ReadSymbols(ref bits, symbols, token);
            Require(start < size, "排序起点");
            uint computed = InvertBlock(symbols.AsSpan(0, size), permutation, start, randomized,
                output, expected ?? maxOutput, token);
            Require(crc == computed, "块校验");
            combined = BitOperations.RotateLeft(combined, 1) ^ crc;
        }
    }

    private static int ReadSymbols(ref BurikoBits bits, Span<byte> output, CancellationToken token)
    {
        Span<byte> alphabet = stackalloc byte[256];
        int used = 0;
        int mapped = bits.Take(16);
        for (int group = 0; group < 16; group++)
        {
            if ((mapped & (0x8000 >> group)) == 0) continue;
            int groupMap = bits.Take(16);
            for (int i = 0; i < 16; i++)
                if ((groupMap & (0x8000 >> i)) != 0)
                    alphabet[used++] = (byte)(16 * group + i);
        }
        Require(used > 0, "字节表");
        int groupCount = bits.Take(3);
        int selectorCount = bits.Take(15);
        Require(groupCount is >= 2 and <= 6 && selectorCount > 0, "编码表数量");
        byte[] selectors = new byte[selectorCount];
        Span<byte> ranks = stackalloc byte[6];
        for (int i = 0; i < groupCount; i++) ranks[i] = (byte)i;
        for (int i = 0; i < selectorCount; i++)
        {
            int index = 0;
            while (bits.Take(1) != 0)
                Require(++index < groupCount, "编码表序号");
            selectors[i] = MoveToFront(ranks, index);
        }

        var tables = new Codebook[groupCount];
        Span<byte> lengths = stackalloc byte[258];
        for (int group = 0; group < groupCount; group++)
        {
            int width = bits.Take(5);
            for (int i = 0; i < used + 2; i++)
            {
                Require(width is >= 1 and <= HuffmanWidth, "码长");
                while (bits.Take(1) != 0)
                {
                    width += bits.Take(1) == 0 ? 1 : -1;
                    Require(width is >= 1 and <= HuffmanWidth, "码长增量");
                }
                lengths[i] = (byte)width;
            }
            tables[group] = new Codebook(lengths[..(used + 2)]);
        }

        var coded = new SelectedCodes(tables, selectors);
        int write = 0;
        int symbol = coded.Read(ref bits);
        while (symbol != used + 1)
        {
            if ((write & 0xFFF) == 0) token.ThrowIfCancellationRequested();
            if (symbol >= 2)
            {
                Require(write < output.Length, "字典输出范围");
                output[write++] = MoveToFront(alphabet, symbol - 1);
                symbol = coded.Read(ref bits);
                continue;
            }

            int length = 0, place = 1;
            do
            {
                length += (symbol + 1) * place;
                Require(length <= output.Length - write, "重复字段范围");
                place <<= 1;
                symbol = coded.Read(ref bits);
            } while (symbol < 2);
            output.Slice(write, length).Fill(alphabet[0]);
            write += length;
        }
        return write;
    }

    private static byte MoveToFront(Span<byte> table, int at)
    {
        byte value = table[at];
        table[..at].CopyTo(table[1..]);
        table[0] = value;
        return value;
    }

    private static uint InvertBlock(ReadOnlySpan<byte> last, Span<int> next, int start, bool randomized,
        MemoryStream output, int budget, CancellationToken token)
    {
        Span<int> position = stackalloc int[256];
        position.Clear();
        foreach (byte value in last) position[value]++;
        for (int i = 0, sum = 0; i < position.Length; i++)
        {
            int count = position[i];
            position[i] = sum;
            sum += count;
        }
        for (int i = 0; i < last.Length; i++) next[position[last[i]]++] = i;

        int entry = next[start], repeats = 0, remaining = 0, randomIndex = 0;
        byte previous = 0;
        uint crc = uint.MaxValue;
        for (int i = 0; i < last.Length; i++)
        {
            if ((i & 0xFFF) == 0) token.ThrowIfCancellationRequested();
            byte value = last[entry];
            entry = next[entry];
            if (randomized)
            {
                if (remaining == 0) remaining = RandomIntervals[randomIndex++ & 511];
                if (--remaining == 1) value ^= 1;
            }

            if (repeats == 4)
            {
                Require(value <= budget - output.Length, "重复输出范围");
                for (int n = 0; n < value; n++) Write(previous);
                repeats = 0;
            }
            else
            {
                Require(output.Length < budget, "输出范围");
                Write(value);
                repeats = value == previous ? repeats + 1 : 1;
                previous = value;
            }
        }
        Require(repeats != 4, "重复字段截断");
        return ~crc;

        void Write(byte value)
        {
            output.WriteByte(value);
            crc = (crc << 8) ^ CrcTable[(crc >> 24) ^ value];
        }
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (int i = 0; i < table.Length; i++)
        {
            uint value = (uint)i << 24;
            for (int bit = 0; bit < 8; bit++)
                value = (value << 1) ^ ((value & 0x80000000u) != 0 ? 0x04C11DB7u : 0);
            table[i] = value;
        }
        return table;
    }

    private sealed class Codebook
    {
        private readonly int[] count = new int[HuffmanWidth + 1];
        private readonly int[] first = new int[HuffmanWidth + 1];
        private readonly int[] start = new int[HuffmanWidth + 1];
        private readonly int[] symbols;

        internal Codebook(ReadOnlySpan<byte> lengths)
        {
            symbols = new int[lengths.Length];
            foreach (byte length in lengths) count[length]++;
            for (int length = 1; length <= HuffmanWidth; length++)
            {
                first[length] = (first[length - 1] + count[length - 1]) << 1;
                Require(first[length] + count[length] <= 1 << length, "码表形状");
                start[length] = start[length - 1] + count[length - 1];
            }
            Span<int> slot = stackalloc int[HuffmanWidth + 1];
            start.CopyTo(slot);
            for (int symbol = 0; symbol < lengths.Length; symbol++)
                symbols[slot[lengths[symbol]]++] = symbol;
        }

        internal int Read(ref BurikoBits bits)
        {
            for (int length = 1, code = 0; length <= HuffmanWidth; length++)
            {
                code = (code << 1) | bits.Take(1);
                int index = code - first[length];
                if ((uint)index < (uint)count[length]) return symbols[start[length] + index];
            }
            throw new InvalidDataException("BZip2 编码不在字典中");
        }
    }

    private struct SelectedCodes(Codebook[] groups, byte[] selectors)
    {
        private int index;
        private int remaining;
        private Codebook? active;
        internal int Read(ref BurikoBits bits)
        {
            if (remaining == 0)
            {
                Require(index < selectors.Length, "编码表序列截断");
                active = groups[selectors[index++]];
                remaining = SelectorGroupSize;
            }
            remaining--;
            return active!.Read(ref bits);
        }
    }

    private static void Require(bool condition, string field)
    {
        if (!condition) throw new InvalidDataException("BZip2 " + field + "无效");
    }

    // Compatibility constants for the randomized block variant. Source: bzip2 randtable.c.
    // Copyright (C) 1996-2010 Julian Seward, bzip2/libbzip2 License.
    private static ReadOnlySpan<ushort> RandomIntervals => [
        619,720,127,481,931,816,813,233,566,247,985,724,205,454,863,491,741,242,949,214,
        733,859,335,708,621,574,73,654,730,472,419,436,278,496,867,210,399,680,480,51,
        878,465,811,169,869,675,611,697,867,561,862,687,507,283,482,129,807,591,733,623,
        150,238,59,379,684,877,625,169,643,105,170,607,520,932,727,476,693,425,174,647,
        73,122,335,530,442,853,695,249,445,515,909,545,703,919,874,474,882,500,594,612,
        641,801,220,162,819,984,589,513,495,799,161,604,958,533,221,400,386,867,600,782,
        382,596,414,171,516,375,682,485,911,276,98,553,163,354,666,933,424,341,533,870,
        227,730,475,186,263,647,537,686,600,224,469,68,770,919,190,373,294,822,808,206,
        184,943,795,384,383,461,404,758,839,887,715,67,618,276,204,918,873,777,604,560,
        951,160,578,722,79,804,96,409,713,940,652,934,970,447,318,353,859,672,112,785,
        645,863,803,350,139,93,354,99,820,908,609,772,154,274,580,184,79,626,630,742,
        653,282,762,623,680,81,927,626,789,125,411,521,938,300,821,78,343,175,128,250,
        170,774,972,275,999,639,495,78,352,126,857,956,358,619,580,124,737,594,701,612,
        669,112,134,694,363,992,809,743,168,974,944,375,748,52,600,747,642,182,862,81,
        344,805,988,739,511,655,814,334,249,515,897,955,664,981,649,113,974,459,893,228,
        433,837,553,268,926,240,102,654,459,51,686,754,806,760,493,403,415,394,687,700,
        946,670,656,610,738,392,760,799,887,653,978,321,576,617,626,502,894,679,243,440,
        680,879,194,572,640,724,926,56,204,700,707,151,457,449,797,195,791,558,945,679,
        297,59,87,824,713,663,412,693,342,606,134,108,571,364,631,212,174,643,304,329,
        343,97,430,751,497,314,983,374,822,928,140,206,73,263,980,736,876,478,430,305,
        170,514,364,692,829,82,855,953,676,246,369,970,294,750,807,827,150,790,288,923,
        804,378,215,828,592,281,565,555,710,82,896,831,547,261,524,462,293,465,502,56,
        661,821,976,991,658,869,905,758,745,193,768,550,608,933,378,286,215,979,792,961,
        61,688,793,644,986,403,106,366,905,644,372,567,466,434,645,210,389,550,919,135,
        780,773,635,389,707,100,626,958,165,504,920,176,193,713,857,265,203,50,668,108,
        645,990,626,197,510,357,358,850,858,364,936,638,
    ];
}
