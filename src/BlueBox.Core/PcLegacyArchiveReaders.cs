using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadEllefinEpk(DirectoryReader reader)
    {
        var header = reader.Read(0, 8);
        int flags = header[3];
        Check((flags & 2) != 0);
        bool aligned = (flags & 1) != 0;
        bool encrypted = (flags & 0xf0) != 0;
        uint entryKey = 0xa6bd375e, indexKey = 0x375d916b;
        uint sizeField = U32(header.AsSpan(4));
        if (encrypted)
        {
            byte[] name = Japanese.GetBytes(reader.Stem.ToUpperInvariant());
            for (int i = 0; i < name.Length; i++)
            {
                entryKey = BitOperations.RotateRight(entryKey ^ name[name.Length - 1 - i], 8);
                indexKey = BitOperations.RotateLeft(indexKey ^ name[i], 8);
            }
            sizeField ^= indexKey;
        }

        long scale = aligned ? 2048 : 1;
        long indexSize = sizeField * scale;
        if (!encrypted || aligned) indexSize -= 8;
        Check(indexSize is >= 4 and <= 32 * 1024 * 1024 && indexSize <= reader.Length - 8);
        byte[] index = reader.Read(8, (int)indexSize);
        if (encrypted) ApplyEllefinWords(index, indexKey, directory: true, reader.Cancellation);
        int count = Count(U32(index));

        if (!encrypted)
        {
            int cursor = 4;
            for (int i = 0; i < count; i++)
            {
                Check(cursor < index.Length);
                int width = index[cursor++];
                Check(width > 0 && width <= index.Length - cursor);
                string name = CString(index.AsSpan(cursor, width));
                cursor += width;
                Add(name, cursor, null);
                cursor += 12;
            }
            return;
        }

        Check(index.Length >= 10);
        int prefixSize = index[4];
        int fields = 5 + prefixSize;
        Check(fields <= index.Length - 5);
        int branchLength = index[fields] == 0 ? 3 : 5;
        int treeStart = fields + 5;
        int treeSize = checked((int)U32(index.AsSpan(fields + 1)));
        Check(treeSize > 0 && treeSize <= index.Length - treeStart);
        int entries = treeStart + treeSize;
        Check(count * 12L <= index.Length - entries);
        byte[]? transform = null;
        if ((flags & 12) != 0 || prefixSize != 0)
        {
            transform = new byte[4 + prefixSize];
            BinaryPrimitives.WriteUInt32LittleEndian(transform, entryKey);
            index.AsSpan(5, prefixSize).CopyTo(transform.AsSpan(4));
        }

        var nameBytes = new byte[0x110];
        var active = new HashSet<int>();
        int visitsLeft = treeSize;
        Visit(treeStart, 0);
        Check(reader.Rows.Count == count);

        void Visit(int node, int depth)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(depth < nameBytes.Length && node >= treeStart && node < entries && visitsLeft-- > 0 && active.Add(node));
            int start = node;
            int branches = index[node++];
            Check(branches * branchLength <= entries - node);
            for (int i = 0; i < branches; i++)
            {
                byte letter = index[node];
                var value = index.AsSpan(node + 1, branchLength - 1);
                int delta = branchLength == 3 ? U16(value) : BinaryPrimitives.ReadInt32LittleEndian(value);
                node += branchLength;
                if (letter == 0)
                {
                    Check(depth != 0 && delta >= 0 && delta < count && reader.Rows.Count < count);
                    Add(Japanese.GetString(nameBytes, 0, depth), entries + 12 * delta, transform);
                }
                else
                {
                    nameBytes[depth] = letter;
                    Visit(checked(node + delta), depth + 1);
                }
            }
            active.Remove(start);
        }

        void Add(string name, int offset, byte[]? transformation)
        {
            Check(offset >= 4 && offset <= index.Length - 12);
            var row = index.AsSpan(offset, 12);
            long position = U32(row) * scale;
            long length = U32(row[4..]) * scale;
            int expanded = checked((int)U32(row[8..]));
            Check(position >= 8 + index.Length && expanded <= LegacyCompression.MaxOutput);
            var method = transformation != null ? Storage.EllefinPayload : expanded > 0 ? Storage.Lzss : Storage.Plain;
            reader.Add(name, position, length, method, expanded, (byte)flags, mask: transformation);
        }
    }

    private static void ApplyEllefinWords(Span<byte> bytes, uint key, bool directory, CancellationToken token)
    {
        uint pattern = 0x17236351;
        for (int i = 0; i <= bytes.Length - 4; i += 4)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            var word = bytes[i..];
            BinaryPrimitives.WriteUInt32LittleEndian(word, U32(word) ^ key);
            pattern = directory ? BitOperations.RotateLeft(pattern, 4) : BitOperations.RotateRight(pattern, 4);
            int rotation = (int)(pattern & 31);
            key = directory ? BitOperations.RotateRight(key, rotation) : BitOperations.RotateLeft(key, rotation);
        }
    }

    private static byte[] RestoreEllefin(byte[] input, Entry entry, CancellationToken token)
    {
        var data = entry.Expanded == 0 ? input : LegacyCompression.Lzss(input, token, entry.Expanded, stopAtExpected: true);
        if ((entry.Key & 4) != 0)
        {
            for (int i = 0; i < data.Length; i++)
            {
                if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
                int value = data[i] ^ 0xd9;
                data[i] = (byte)(value << 4 | value >> 4);
            }
        }
        byte[] transformation = entry.Buffer!;
        if ((entry.Key & 8) != 0)
            ApplyEllefinWords(data.AsSpan(0, Math.Min(data.Length, 16)), U32(transformation), directory: false, token);
        if (transformation.Length - 4 <= data.Length) transformation.AsSpan(4).CopyTo(data);
        return data;
    }

    private static void ReadFrontWingVav(DirectoryReader reader)
    {
        int version = checked((int)reader.Dword(4));
        Check(version is 100 or 200 or 201);
        int count = Count(reader.Dword(8));
        int width = version == 100 ? 16 : 32;
        const int fields = 24;
        long tableOffset = reader.Dword(12);
        Check(tableOffset >= 16);
        byte[] table = reader.Read(tableOffset, (width + fields) * count);
        long tableEnd = tableOffset + table.Length;
        string role = reader.Stem.Equals("voice", StringComparison.OrdinalIgnoreCase) ? "语音" : "";
        for (int i = 0; i < count; i++)
        {
            var row = table.AsSpan(i * (width + fields), width + fields);
            string name = CString(row[..width]);
            var info = row[width..];
            long offset = U32(info[8..]);
            long length = U32(info);
            byte flags = (byte)U32(info[12..]);
            int expanded = (flags & 0x90) == 0 ? 0 : checked((int)U32(info[4..]));
            Check(offset >= 16 && (offset >= tableEnd || offset + length <= tableOffset) && expanded <= LegacyCompression.MaxOutput);
            reader.Add(name, offset, length, Storage.FrontWingVav, expanded, flags, bits: version, role: role);
        }
    }

    private static byte[] RestoreFrontWingVav(byte[] data, Entry entry, CancellationToken token)
    {
        int active = data.Length;
        if ((entry.Key & 0x80) != 0)
        {
            Check(data.Length >= 256 && entry.Expanded > 0);
            byte[] huffman = new byte[entry.Expanded];
            active = DecodeVavHuffman(data, huffman, token);
            Check(active == huffman.Length || (entry.Key & 0x10) != 0);
            data = huffman;
        }
        if ((entry.Key & 0x10) != 0)
        {
            Check(entry.Expanded > 0);
            var expanded = new byte[entry.Expanded];
            int source = 0, destination = 0;
            while (destination < expanded.Length)
            {
                token.ThrowIfCancellationRequested();
                Check(source < active);
                byte marker = data[source++];
                int count = Math.Min(marker & 127, expanded.Length - destination);
                var output = expanded.AsSpan(destination, count);
                if ((marker & 128) == 0)
                {
                    Check(count <= active - source);
                    data.AsSpan(source, count).CopyTo(output);
                    source += count;
                }
                else
                {
                    Check(source < active);
                    output.Fill(data[source++]);
                }
                destination += count;
            }
            data = expanded;
        }

        int stride = entry.Key & 15;
        int bytes = stride == 0 && entry.Bits == 100 ? Math.Min(1, data.Length) : data.Length;
        for (int i = stride; i < bytes; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            data[i] ^= stride == 0 ? (byte)0x55 : data[i - stride];
        }
        return data;
    }

    private static int DecodeVavHuffman(byte[] data, byte[] expanded, CancellationToken token)
    {
        const int end = 256, total = 513;
        Span<int> weights = stackalloc int[total];
        Span<ushort> zero = stackalloc ushort[total], one = stackalloc ushort[total];
        for (int i = 0; i < end; i++) weights[i] = data[i] ^ 0x55;
        weights[end] = 1;
        int root = end;
        while (root < total - 1)
        {
            int first = -1, second = -1, limit = 65536;
            for (int i = 0; i <= root; i++)
            {
                int weight = weights[i];
                if (weight == 0 || weight >= limit) continue;
                second = first;
                first = i;
                if (second >= 0) limit = weights[second];
            }
            if (second < 0) break;
            root++;
            weights[root] = weights[first] + weights[second];
            zero[root] = (ushort)first;
            one[root] = (ushort)second;
            weights[first] = weights[second] = 0;
        }

        int bit = 256 * 8, written = 0;
        while (true)
        {
            if ((written & 65535) == 0) token.ThrowIfCancellationRequested();
            int symbol = root;
            while (symbol > end)
            {
                Check(bit / 8 < data.Length);
                symbol = (data[bit / 8] & (128 >> (bit % 8))) != 0 ? one[symbol] : zero[symbol];
                bit++;
            }
            if (symbol == end) return written;
            Check(written < expanded.Length);
            expanded[written++] = (byte)symbol;
        }
    }

    private static readonly Lazy<uint[][]> PineSoftOffsets = new(() =>
    {
        using var source = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.PineSoftCloseUpOffsets")
            ?? throw new InvalidDataException("PineSoft CMB 卷目录缺失。");
        using var input = new BinaryReader(source);
        var volumes = new uint[8][];
        for (int volume = 0; volume < volumes.Length; volume++)
        {
            int count = input.ReadUInt16();
            var positions = new uint[count];
            for (int i = 0; i < count; i++) positions[i] = input.ReadUInt32();
            volumes[volume] = positions;
        }
        return volumes;
    });

    private static uint[]? PineSoftCmbLayout(string stem, long length)
    {
        if (!int.TryParse(stem, NumberStyles.Integer, CultureInfo.InvariantCulture, out int volume) ||
            volume is < 0 or > 7) return null;
        var offsets = PineSoftOffsets.Value[volume];
        return offsets[^1] == length ? offsets : null;
    }

    private static void ReadPineSoftCmb(DirectoryReader reader)
    {
        var offsets = PineSoftCmbLayout(reader.Stem, reader.Length)
            ?? throw new InvalidDataException("PineSoft CMB 卷名称或长度与目录不符。");
        bool confirmed = false;
        for (int i = 0; i < offsets.Length - 1; i++)
        {
            if (offsets[i] == uint.MaxValue) continue;
            int next = i + 1;
            while (offsets[next] == uint.MaxValue) next++;
            long start = offsets[i], length = offsets[next] - start;
            Check(length > 0);
            string name = i.ToString("D5", CultureInfo.InvariantCulture);
            var head = reader.Read(start, (int)Math.Min(length, 44));
            if (head.Length >= 27 && head[4] == 0 && At(head, "OggS"u8))
            {
                reader.Add(name + ".ogg", start, length);
                confirmed = true;
                continue;
            }
            if (head.Length >= 8 && (U32(head.AsSpan(4)) & 0xffffff0f) == 0x4450420f)
            {
                int expanded = checked((int)U32(head));
                Check(expanded >= 8 && expanded <= LegacyCompression.MaxOutput);
                reader.Add(name + ".bpd", start + 4, length - 4, Storage.Lzss, expanded);
                confirmed = true;
                continue;
            }
            bool pcm = head.Length >= 24 && U32(head.AsSpan(4)) == 16 && U32(head) + 24L == length &&
                U16(head.AsSpan(8)) == 1 && U16(head.AsSpan(10)) is 1 or 2;
            if (pcm || head.Length >= 44 && (U32(head.AsSpan(36)) + 1L) * 4 + 40 == U32(head))
                confirmed = true;
            reader.Add(name, start, length, role: pcm ? "音频" : "");
        }
        Check(confirmed);
    }
}
