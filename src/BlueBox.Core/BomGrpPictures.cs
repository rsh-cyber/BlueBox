namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static bool BomGrpHeader(ReadOnlySpan<byte> data, long length) =>
        data.Length >= 36 && data.StartsWith("RG\0\u0001"u8) && (data[6] & 0x80) != 0 &&
        data[4] is >= 1 and <= 5 && U(data, 8) > 0 && U(data, 10) > 0 && I(data, 24) > 0 &&
        U(data, 34) >= 36 && U(data, 34) < length - 4;

    private static (byte[] Body, string Ext) ReadBomGrp(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(BomGrpHeader(data, data.Length));
        int width = U(data, 8), height = U(data, 10), count = PixelCount(width, height);
        int components = data[4] <= 3 ? 5 - data[4] : 1;
        int stride = I(data, 24), start = U(data, 34);
        Need(stride >= width * components && (long)stride * height <= MaxBytes);
        int size = stride * height;
        bool raw = I(data, start) < 0;
        var payload = data[(start + 4)..];
        byte[]? expanded = null;
        if (raw)
        {
            Need(payload.Length >= size);
            payload = payload[..size];
        }
        else
        {
            expanded = DecodeBomGrp(payload, size, token);
            payload = expanded;
        }

        if (components > 2)
            return Raster(width, height, payload, components, false, components == 4, token, stride);
        if (components == 2)
            return Rgb16(width, height, payload, false, token, use565: false, pitch: stride);

        var gray = new byte[count];
        for (int y = 0; y < height; y++)
            payload.Slice(y * stride, width).CopyTo(gray.AsSpan(y * width));
        return Gray(width, height, gray, false, token);
    }

    private static byte[] DecodeBomGrp(ReadOnlySpan<byte> data, int size, CancellationToken token)
    {
        var bits = new BurikoBits(data);
        var codes = new BomGrpCodes();
        var output = new GrpByteRuns(size);
        Span<byte> window = stackalloc byte[4096];
        window[..0xfc0].Fill(0x20);
        window[0xfc0..].Clear();
        int frame = 0xfc0;
        for (int packets = 0; !output.Complete; packets++)
        {
            if ((packets & 0xfff) == 0) token.ThrowIfCancellationRequested();
            int symbol = codes.Next(ref bits);
            if (symbol < 256)
            {
                output.Put((byte)symbol);
                window[frame++ & 4095] = (byte)symbol;
                continue;
            }
            int count = symbol - 0xfd;
            int src = frame - 1 - ReadBomGrpPosition(ref bits);
            while (count-- > 0 && !output.Complete)
            {
                byte value = window[src++ & 4095];
                output.Put(value);
                window[frame++ & 4095] = value;
            }
        }
        return output.Data;
    }

    private static int ReadBomGrpPosition(ref BurikoBits bits)
    {
        // Canonical codes for the six high distance bits, followed by six literal bits.
        ReadOnlySpan<byte> counts = [1, 3, 8, 12, 24, 16];
        int code = bits.Take(3), first = 0, symbol = 0;
        foreach (int count in counts)
        {
            if (code - first < count) return 64 * (symbol + code - first) + bits.Take(6);
            symbol += count;
            first = (first + count) << 1;
            code = (code << 1) | bits.Take(1);
        }
        throw new InvalidDataException("GRP 回引位置码超出范围。");
    }

    private sealed class GrpByteRuns(int size)
    {
        private int at, pending = -1, shift = -1;
        private long run;
        internal byte[] Data { get; } = new byte[size];
        internal bool Complete => at == Data.Length;

        internal void Put(byte value)
        {
            if (shift >= 0)
            {
                run |= (long)(value & 127) << shift;
                if (value >= 128)
                {
                    Need(shift < 28);
                    shift += 7;
                    return;
                }
                int length = (int)Math.Min(run, Data.Length - at);
                Data.AsSpan(at, length).Fill((byte)pending);
                at += length;
                pending = -1;
                shift = -1;
                return;
            }

            if (pending == value)
            {
                run = 0;
                shift = 0;
                return;
            }
            if (pending >= 0) Data[at++] = (byte)pending;
            pending = value;
        }
    }

    private sealed class BomGrpCodes
    {
        private const int Symbols = 318, Nodes = 2 * Symbols - 1, Root = Nodes - 1;
        private readonly int[] frequency = new int[Nodes + 1];
        private readonly int[] links = new int[Nodes];
        private readonly int[] parents = new int[Nodes + Symbols];

        internal BomGrpCodes()
        {
            for (int i = 0; i < Symbols; i++)
            {
                frequency[i] = 1;
                links[i] = i + Nodes;
                parents[i + Nodes] = i;
            }
            for (int node = Symbols, child = 0; node <= Root; node++, child += 2)
            {
                links[node] = child;
                frequency[node] = frequency[child] + frequency[child + 1];
                SetParent(child, node);
            }
            frequency[Nodes] = 0xffff;
        }

        internal int Next(ref BurikoBits bits)
        {
            int leaf = links[Root];
            while (leaf < Nodes) leaf = links[leaf + bits.Take(1)];
            Update(leaf);
            return leaf - Nodes;
        }

        private void Update(int leaf)
        {
            if (frequency[Root] == 0x8000) Rescale();
            int node = parents[leaf];
            do
            {
                int weight = ++frequency[node], next = node + 1;
                if (weight > frequency[next])
                {
                    while (weight > frequency[next + 1]) next++;
                    (frequency[node], frequency[next]) = (frequency[next], weight);
                    (links[node], links[next]) = (links[next], links[node]);
                    SetParent(links[node], node);
                    SetParent(links[next], next);
                    node = next;
                }
                node = parents[node];
            }
            while (node != 0);
        }

        private void Rescale()
        {
            for (int next = 0, i = 0; i < Nodes; i++)
            {
                if (links[i] < Nodes) continue;
                links[next] = links[i];
                frequency[next] = (frequency[i] + 1) >> 1;
                next++;
            }
            for (int i = Symbols, child = 0; i < Nodes; i++, child += 2)
            {
                int weight = frequency[child] + frequency[child + 1];
                int at = i;
                while (at > 0 && weight < frequency[at - 1]) at--;
                if (at != i)
                {
                    Array.Copy(frequency, at, frequency, at + 1, i - at);
                    Array.Copy(links, at, links, at + 1, i - at);
                }
                frequency[at] = weight;
                links[at] = child;
            }
            for (int i = 0; i < Nodes; i++) SetParent(links[i], i);
        }

        private void SetParent(int child, int parent)
        {
            parents[child] = parent;
            if (child < Nodes) parents[child + 1] = parent;
        }
    }
}
