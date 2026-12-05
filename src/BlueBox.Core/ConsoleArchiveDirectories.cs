using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    internal static bool IsConsoleArchive(string tag) => tag is
        "DAT/GPDA" or "ARC/Princess Soft ARC20" or "DAT/FARC Rozen Maiden PS3 archive" or
        "DAT/CASN ShinHayarigami" or "DAT/PS_FS ShinHayarigami2" or "HFA" or "PAC/PS2";

    private static void ReadConsoleArchive(DirectoryReader reader, string tag)
    {
        switch (tag)
        {
            case "DAT/GPDA": ReadGpda(reader); break;
            case "ARC/Princess Soft ARC20": ReadPrincessArc20(reader); break;
            case "DAT/FARC Rozen Maiden PS3 archive": ReadMagesFarc(reader); break;
            case "DAT/CASN ShinHayarigami": ReadCasn(reader); break;
            case "DAT/PS_FS ShinHayarigami2": ReadPsfs(reader); break;
            case "HFA": ReadHfa(reader); break;
            case "PAC/PS2": ReadDigitalPs2Pac(reader); break;
            default: throw new InvalidDataException("未支持的主机封包目录");
        }
    }

    private static void ReadGpda(DirectoryReader reader)
    {
        const int headerSize = 16, recordSize = 16;
        int count = Count(reader.Dword(12));
        byte[] directory = reader.Read(headerSize, count * recordSize);
        long directoryEnd = headerSize + directory.Length;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * recordSize, recordSize);
            long position = U32(row), length = U32(row[8..]), nameAt = U32(row[12..]);
            Check(position >= directoryEnd && nameAt >= directoryEnd);
            uint nameSize = reader.Dword(nameAt);
            Check(nameSize is >= 2 and <= 2049);
            var name = reader.Read(nameAt + 4, (int)nameSize);
            Check(name[^1] == 0);
            reader.Add(CString(name, true), position, length);
        }
    }

    private static void ReadPrincessArc20(DirectoryReader reader)
    {
        const int headerSize = 16, recordSize = 16, sectorSize = 2048;
        int count = Count(reader.Dword(4));
        long declaredNameEnd = reader.Dword(8);
        byte[] directory = reader.Read(headerSize, count * recordSize);
        long namesAt = headerSize + directory.Length;
        Check(declaredNameEnd >= namesAt && declaredNameEnd <= reader.Length);
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * recordSize, recordSize);
            long position = sectorSize * (long)U32(row[4..]), length = U32(row[8..]);
            long nameAt = U32(row);
            Check(position >= declaredNameEnd && nameAt >= namesAt && nameAt <= declaredNameEnd);
            long namesEnd = Math.Min(Math.Min(declaredNameEnd + 2, position), reader.Length);
            reader.Add(reader.CString(nameAt, namesEnd, 2049), position, length);
        }
    }

    private static void ReadMagesFarc(DirectoryReader reader)
    {
        const int headerSize = 36, recordSize = 20;
        int count = Count(reader.Dword(20));
        byte[] directory = reader.Read(headerSize, count * recordSize);
        long nameBase = headerSize + directory.Length;
        long namesEnd = reader.Length;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * recordSize, recordSize);
            if (U32(row[4..]) != 0)
                namesEnd = Math.Min(namesEnd, U32(row));
        }
        Check(namesEnd >= nameBase);
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * recordSize, recordSize);
            long length = U32(row[4..]);
            if (length == 0) continue;
            long nameAt = nameBase + U32(row[16..]);
            reader.Add(reader.CString(nameAt, namesEnd, 2049), U32(row), length);
        }
    }

    private static void ReadCasn(DirectoryReader reader)
    {
        int count = Count(BinaryPrimitives.ReadUInt16BigEndian(reader.Read(6, 2)));
        long cursor = 30 + count * 10L;
        long payloadStart = reader.Length;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            byte[] row = reader.Read(cursor, 8);
            long position = U32Be(row), length = U32Be(row.AsSpan(4));
            payloadStart = Math.Min(payloadStart, position);
            cursor += 8;
            Check(cursor < payloadStart);
            byte[] name = reader.Read(cursor, (int)Math.Min(1025, payloadStart - cursor));
            int terminator = Array.IndexOf(name, (byte)0);
            Check(terminator > 0);
            cursor += terminator + 3;
            Check(cursor <= payloadStart);
            reader.Add(Encoding.ASCII.GetString(name, 0, terminator), position, length);
        }
    }

    private static void ReadPsfs(DirectoryReader reader)
    {
        const int headerSize = 16, recordSize = 64, prefixSize = 16;
        int count = Count(U32Be(reader.Read(8, 4)));
        byte[] directory = reader.Read(headerSize, count * recordSize);
        long directoryEnd = headerSize + directory.Length;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * recordSize, recordSize);
            long position = U32Be(row[60..]), length = U32Be(row[52..]);
            Check(position >= directoryEnd && position <= reader.Length && length <= reader.Length - position);
            if (length > 0 && reader.Byte(position) == 0)
            {
                Check(length >= prefixSize);
                position += prefixSize;
                length -= prefixSize;
            }
            reader.Add(CString(row[..48]), position, length);
        }
    }

    private static void ReadHfa(DirectoryReader reader)
    {
        const int headerSize = 16, recordSize = 128;
        int count = Count(reader.Dword(12));
        byte[] directory = reader.Read(headerSize, count * recordSize);
        long payloadStart = headerSize + directory.Length;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * recordSize, recordSize);
            long position = payloadStart + U32(row[96..]), length = U32(row[100..]);
            Check(position <= reader.Length && length <= reader.Length - position);
            var prefix = reader.Read(position, (int)Math.Min(16, length)).AsSpan();
            Storage storage = prefix.StartsWith("LenZuCompressor"u8) ? Storage.HfaLenZu :
                length > 0x220 && prefix.StartsWith("DSC FORMAT 1.00\0"u8) ? Storage.HfaDsc :
                length >= 0x50 && prefix.StartsWith("BSE 1."u8) && U16(prefix[8..]) is 0x100 or 0x101 ? Storage.HfaBse :
                Storage.Plain;
            reader.Add(CString(row[..96]), position, length, storage);
        }
    }

    private static void ReadDigitalPs2Pac(DirectoryReader reader)
    {
        const int headerSize = 12, recordSize = 8, nameSize = 64;
        long namesAt = reader.Dword(4);
        int count = Count(reader.Dword(8));
        byte[] directory = reader.Read(headerSize, count * recordSize);
        long directoryEnd = headerSize + directory.Length;
        Check(namesAt >= directoryEnd);
        byte[] names = reader.Read(namesAt, count * nameSize);
        long namesEnd = namesAt + names.Length;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * recordSize, recordSize);
            long position = U32(row), length = U32(row[4..]);
            Check(position >= directoryEnd && position <= reader.Length && length <= reader.Length - position &&
                (position >= namesEnd || position + length <= namesAt));
            Storage storage = Storage.Plain;
            if (length >= 4 && reader.Read(position, 4).AsSpan().SequenceEqual("LZS\0"u8))
                storage = length >= 8 ? Storage.DigitalLz : Storage.Unsupported;
            reader.Add(CString(names.AsSpan(i * nameSize, nameSize)), position, length, storage);
        }
    }

    private static byte[] RestoreHfaPayload(byte[] packed, Entry entry, CancellationToken token) => entry.Method switch
    {
        Storage.HfaLenZu => RestoreLenZu(packed, token),
        Storage.HfaDsc => BurikoDsc.Decode(packed, token),
        Storage.HfaBse => RestoreHfaBse(packed),
        _ => throw new InvalidDataException("未支持的 HFA 条目编码")
    };

    private static byte[] RestoreLenZu(ReadOnlySpan<byte> packed, CancellationToken token)
    {
        Check(packed.Length >= 0x36);
        var data = packed[0x20..];
        int size = OutputLength(U32(data));
        int treeBits = Math.Max(data[0x11], data[0x12]);
        int distanceBits = data[0x14], baseDistance = data[0x15];
        Check(treeBits <= 16 && distanceBits <= 24);
        int slots = 1 << treeBits;
        int indexSize = treeBits == 0 ? 0 : 1;
        var weights = data[0x16..];
        Check(weights.Length >= indexSize);
        int used = indexSize == 0 ? 0 : weights[0];
        int indexCost = (treeBits + 7) / 8;
        if (used == 0) used = slots;
        bool dense = 4 * slots < (indexCost + 4) * used;
        int records = dense ? slots : used;
        int at = indexSize;
        Check(used <= slots && (long)records * (4 + (dense ? 0 : indexSize)) <= weights.Length - at);
        var frequencies = new uint[slots];
        for (int i = 0; i < records; i++)
        {
            int symbol = dense || indexSize == 0 ? i : weights[at++];
            uint frequency = U32(weights[at..]);
            Check(symbol < slots && frequency <= int.MaxValue);
            frequencies[symbol] = frequency;
            at += 4;
        }

        var queue = new PriorityQueue<int, (long Weight, int Index)>();
        for (int i = 0; i < slots; i++)
            if (frequencies[i] > 0) queue.Enqueue(i, (frequencies[i], i));
        Check(queue.Count > 0);
        // The smaller node is right of its sibling. Equal weights are taken in index order.
        var branches = new List<(int Left, int Right)>(queue.Count - 1);
        if (queue.Count == 1 && slots > 1)
        {
            branches.Add((-1, queue.Dequeue()));
            queue.Enqueue(slots, default);
        }
        while (queue.Count > 1)
        {
            token.ThrowIfCancellationRequested();
            queue.TryDequeue(out int right, out var rightPriority);
            queue.TryDequeue(out int left, out var leftPriority);
            int next = slots + branches.Count;
            branches.Add((left, right));
            queue.Enqueue(next, (leftPriority.Weight + rightPriority.Weight, next));
        }
        int root = queue.Dequeue();

        var bits = new BurikoBits(weights[at..]);
        var output = new byte[size];
        int written = 0;
        while (written < size)
        {
            token.ThrowIfCancellationRequested();
            bool copy = bits.Take(1) != 0;
            int length = ReadLenZuSymbol(ref bits, root, slots, branches) + (copy ? baseDistance : 1);
            Check(length > 0 && length <= size - written);
            if (!copy)
            {
                for (int i = 0; i < length; i++) output[written++] = (byte)bits.Take(8);
                continue;
            }
            long high = ReadLenZuSymbol(ref bits, root, slots, branches);
            long distance = (high << distanceBits) + bits.Take(distanceBits) + baseDistance;
            Check(distance > 0 && distance <= written);
            for (int i = 0; i < length; i++, written++) output[written] = output[written - (int)distance];
        }
        return output;
    }

    private static int ReadLenZuSymbol(ref BurikoBits bits, int node, int slots, List<(int Left, int Right)> branches)
    {
        while (node >= slots)
        {
            var branch = branches[node - slots];
            node = bits.Take(1) == 0 ? branch.Left : branch.Right;
        }
        Check(node >= 0);
        return node;
    }

    private static byte[] RestoreHfaBse(byte[] packed)
    {
        int version = U16(packed.AsSpan(8));
        int key = unchecked((int)U32(packed.AsSpan(12)));
        Span<byte> header = packed.AsSpan(16, 64);
        ulong visited = 0;
        for (int i = 0; i < header.Length; i++)
        {
            int position = NextHfaBseWord(ref key, version) & 63;
            while ((visited & (1UL << position)) != 0) position = (position + 1) & 63;
            visited |= 1UL << position;
            int shift = NextHfaBseWord(ref key, version) & 7;
            if ((NextHfaBseWord(ref key, version) & 1) == 0) shift = (8 - shift) & 7;
            int symbol = (header[position] - NextHfaBseWord(ref key, version)) & 255;
            header[position] = (byte)((symbol << shift) | (symbol >> (8 - shift)));
        }
        return packed[16..];
    }

    private static int NextHfaBseWord(ref int key, int version)
    {
        uint word = version == 0x100
            ? unchecked((uint)((key * 257 >> 8) + key * 97 + 23)) ^ 0xa6cd9b75u
            : unchecked((uint)((key * 127 >> 7) + key * 83 + 53)) ^ 0xb97a7e5cu;
        key = unchecked((int)BitOperations.RotateRight(word, 16));
        return key;
    }
}
