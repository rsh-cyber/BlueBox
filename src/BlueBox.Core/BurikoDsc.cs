using System.Buffers.Binary;

namespace BlueBox.Core;

internal ref struct BurikoBits(ReadOnlySpan<byte> source)
{
    private readonly ReadOnlySpan<byte> data = source;
    private int bit;
    internal int Take(int count)
    {
        if (count < 0 || count > 24 || (long)bit + count > (long)data.Length * 8)
            throw new InvalidDataException("位流截断。");
        int value = 0;
        while (count > 0)
        {
            int shift = bit & 7;
            int n = Math.Min(count, 8 - shift);
            value = (value << n) | ((data[bit >> 3] >> (8 - shift - n)) & ((1 << n) - 1));
            bit += n; count -= n;
        }
        return value;
    }
    internal int Consumed => bit;
    internal long Remaining => (long)data.Length*8-bit;
    internal void Align() => bit = (bit + 7) & ~7;
}

internal static class BurikoDsc
{
    internal static byte RestoreByte(byte value, ref uint key)
    {
        // The two 16-bit factors form a single 32-bit linear recurrence.
        uint product = unchecked(key * 0x015A4E35u);
        key = unchecked(product + 1);
        return unchecked((byte)(value - (product >> 16)));
    }

    internal static byte[] Decode(byte[] input, CancellationToken token)
    {
        if (input.Length < 544 || !input.AsSpan().StartsWith("DSC FORMAT 1.00\0"u8))
            throw new InvalidDataException("DSC 文件头截断。");
        uint key = BinaryPrimitives.ReadUInt32LittleEndian(input.AsSpan(16));
        int length = BinaryPrimitives.ReadInt32LittleEndian(input.AsSpan(20));
        int tokens = BinaryPrimitives.ReadInt32LittleEndian(input.AsSpan(24));
        if (length < 1 || length > 64*1024*1024 || tokens < 1 || tokens > length)
            throw new InvalidDataException("DSC 输出尺寸或符号数无效。");
        var ordered = new List<(int Depth, int Symbol)>();
        for (int i = 0; i < 512; i++)
        {
            int depth = RestoreByte(input[32+i], ref key);
            if (depth != 0) ordered.Add((depth, i));
        }
        ordered.Sort();
        // Canonical prefix codes in (length, symbol) order. Build the tree with a
        // queue so there is no dependence on machine-word-sized Huffman codes.
        var children = new List<(int Left,int Right)> {default};
        var leaves = new Dictionary<int,int>();
        var level = new Queue<int>(); level.Enqueue(0);
        int placed = 0;
        for (int depth=1; placed<ordered.Count; depth++)
        {
            int parents=level.Count;
            if (parents==0 || parents>512) throw new InvalidDataException("DSC 码表无效。");
            for (int i=0; i<parents; i++)
            {
                int parent=level.Dequeue(), left=children.Count;
                children[parent]=(left,left+1);
                children.Add(default); children.Add(default);
                level.Enqueue(left); level.Enqueue(left+1);
            }
            while (placed<ordered.Count && ordered[placed].Depth==depth)
            {
                if (!level.TryDequeue(out int node)) throw new InvalidDataException("DSC 码表重叠。");
                leaves[node]=ordered[placed++].Symbol;
            }
        }
        if (leaves.Count==0) throw new InvalidDataException("DSC 空码表。");
        var bits = new BurikoBits(input.AsSpan(544));
        byte[] plain = new byte[length];
        int pos = 0;
        for (int i=0; i<tokens; i++)
        {
            if ((i & 4095)==0) token.ThrowIfCancellationRequested();
            int node=0, symbol;
            while (!leaves.TryGetValue(node,out symbol))
            {
                var pair=children[node];
                if (pair.Left==0) throw new InvalidDataException("DSC 未定义码字。");
                node=bits.Take(1)==0 ? pair.Left : pair.Right;
            }
            if (symbol<256 && pos<length) { plain[pos++]=(byte)symbol; continue; }
            int run=symbol-254, distance=bits.Take(12)+2;
            if (symbol<256 || distance>pos || run>length-pos)
                throw new InvalidDataException("DSC 回指或输出边界无效。");
            for (int j=0;j<run;j++,pos++) plain[pos]=plain[pos-distance];
        }
        if (pos!=length) throw new InvalidDataException("DSC 展开长度不符。");
        return plain;
    }
}
