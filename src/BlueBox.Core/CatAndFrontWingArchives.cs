namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const string FrontWingTlpMarker = "data/ajfkur3h45n56d7u78a7nh9u7iI8ny0fau6i4al27we4hfuelnrg";
    private static ReadOnlySpan<byte> TimeLeapByteKeys => [0xff, 0xff, 0xff, 1, 0x9c, 0xaa, 0xa5, 0, 0x30, 0xff, 0x77];

    internal static bool IsCatAndFrontWingArchive(string tag) => tag is
        "BinV1/CSPACK" or "ZT/PACK" or "DAT/IRIS" or "DAT/TIMELEAP" or "PAC/TLP";

    private static bool CatAndFrontWingCandidate(ReadOnlySpan<byte> header, ScanFile file, string tag) => tag switch
    {
        "ZT/PACK" => header.Length >= 16 && U32(header[8..]) >= 0x110 && 12L + U32(header[8..]) <= file.Length && U32(header[12..]) <= 1,
        "DAT/TIMELEAP" => file.Length > 84,
        _ => true
    };

    private static void ReadCatAndFrontWingArchive(DirectoryReader reader, string tag)
    {
        switch (tag)
        {
            case "BinV1/CSPACK": ReadCatBinV1(reader); break;
            case "ZT/PACK": ReadCatZt(reader); break;
            case "DAT/IRIS": ReadCatIris(reader); break;
            case "DAT/TIMELEAP": ReadTimeLeapDat(reader); break;
            case "PAC/TLP": ReadTimeLeapParadise(reader); break;
            default: throw new InvalidDataException("未支持的 CatSystem 或 FrontWing 封包目录");
        }
    }

    private static void ReadCatBinV1(DirectoryReader reader)
    {
        long cursor = 8, firstPayload = reader.Length;
        var entries = new List<(string Name, long Position)>();
        while (true)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int nameSize = ReadCatBinNameSize(reader, ref cursor, firstPayload);
            if (nameSize == 0) break;
            Check(entries.Count < 200000 && (nameSize & 1) == 0 && cursor + nameSize + 4 <= firstPayload);
            string name = Unicode.GetString(reader.Read(cursor, nameSize));
            cursor += nameSize;
            long position = reader.Dword(cursor);
            cursor += 4;
            Check(position >= cursor && position <= reader.Length);
            if (entries.Count == 0) firstPayload = position;
            else Check(position >= entries[^1].Position);
            entries.Add((name, position));
        }
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            long end = i + 1 < entries.Count ? entries[i + 1].Position : reader.Length;
            reader.Add(entry.Name, entry.Position, end - entry.Position, Storage.CatBinV1);
        }
    }

    private static int ReadCatBinNameSize(DirectoryReader reader, ref long cursor, long end)
    {
        int value = 0;
        for (int shift = 0; shift < 21; shift += 7)
        {
            Check(cursor < end);
            int part = reader.Byte(cursor++);
            value |= (part & 127) << shift;
            if (part < 128)
            {
                Check(value <= 2048);
                return value;
            }
        }
        throw new InvalidDataException("CSPACK 的名称长度无效");
    }

    private static byte[] RestoreCatBinV1(byte[] data, long offset, CancellationToken token)
    {
        int firstKey = unchecked((byte)(offset * 0x9d));
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            data[i] = unchecked((byte)(data[i] - firstKey - ((i & 15) << 4)));
        }
        return data;
    }

    private static void ReadCatZt(DirectoryReader reader)
    {
        const int headerSize = 0x11c, recordBase = 0x110;
        var pending = new Queue<(long Position, string Prefix)>();
        var seen = new Dictionary<long, long>();
        pending.Enqueue((0, ""));
        while (pending.TryDequeue(out var directory))
        {
            long position = directory.Position;
            while (true)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                var header = reader.Read(position, headerSize).AsSpan();
                long next = U32(header), child = U32(header[4..]), size = U32(header[8..]);
                uint type = U32(header[12..]);
                long recordLength = 12 + size;
                Check(size >= recordBase && type <= 1 && recordLength <= reader.Length - position &&
                    seen.Count < 200000 && seen.TryAdd(position, position + recordLength));
                string name = CatalogArchives.SafeName(directory.Prefix + CString(header.Slice(16, 0x104)));
                if (type == 0)
                {
                    long packed = U32(header[0x114..]);
                    uint unpacked = U32(header[0x118..]);
                    Check(size == recordBase + packed);
                    if (unpacked == 0) reader.Add(name, position + headerSize, 0);
                    else
                    {
                        Check(packed > 0);
                        reader.Add(name, position + headerSize, packed, Storage.Zlib, OutputLength(unpacked));
                    }
                }
                else if (child != 0)
                {
                    Check(child >= recordLength && child <= reader.Length - position - headerSize);
                    pending.Enqueue((position + child, name + "/"));
                }
                if (next == 0) break;
                Check(next >= recordLength && next <= reader.Length - position - headerSize);
                position += next;
            }
        }
        long previousEnd = 0;
        foreach (var record in seen.OrderBy(entry => entry.Key))
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(record.Key >= previousEnd);
            previousEnd = record.Value;
        }
    }

    private static void ReadCatIris(DirectoryReader reader)
    {
        long cursor = 0x18;
        int groups = 0;
        while (cursor < reader.Length)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(groups++ < 200000);
            uint directoryNameSize = reader.Dword(cursor + 8);
            cursor += 16;
            string directoryName = ReadCatIrisName(reader, ref cursor, directoryNameSize).Replace('\\', '/');
            Check(!directoryName.StartsWith('/'));
            directoryName = directoryName.TrimEnd('/');
            if (directoryName.Length > 0) directoryName = CatalogArchives.SafeName(directoryName) + "/";
            uint count = reader.Dword(cursor + 4);
            Check(count <= 200000 - reader.Rows.Count);
            cursor += 16;
            var entries = new List<(string Name, long Offset, long Length)>((int)count);
            long occupied = 0;
            for (int i = 0; i < count; i++)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                var header = reader.Read(cursor, 32).AsSpan();
                long length = U32(header[8..]), padded = U32(header[12..]);
                uint nameSize = U32(header[16..]);
                cursor += 32;
                string name = ReadCatIrisName(reader, ref cursor, nameSize);
                Check(name.Length > 0 && padded >= length);
                entries.Add((directoryName + name, occupied, length));
                occupied += padded;
            }
            Check(cursor <= reader.Length && occupied <= reader.Length - cursor);
            foreach (var entry in entries)
                reader.Add(entry.Name, cursor + entry.Offset, entry.Length);
            cursor += occupied;
        }
        Check(cursor == reader.Length);
    }

    private static string ReadCatIrisName(DirectoryReader reader, ref long cursor, uint bytes)
    {
        Check(bytes <= 2050 && (bytes & 1) == 0);
        ReadOnlySpan<byte> encoded = reader.Read(cursor, (int)bytes);
        cursor += bytes;
        int end = 0;
        while (end < encoded.Length && U16(encoded[end..]) != 0) end += 2;
        return Unicode.GetString(encoded[..end]);
    }

    private static void ReadTimeLeapDat(DirectoryReader reader)
    {
        const int recordSize = 80;
        int count = Count(reader.Dword(reader.Length - 4));
        long tableAt = reader.Length - 4 - count * (long)recordSize;
        Check(tableAt > 0);
        var table = reader.Read(tableAt, count * recordSize);
        var headName = table.AsSpan(0, 64);
        int end = headName.IndexOf((byte)0);
        bool encrypted = headName[..(end >= 0 ? end : headName.Length)].IndexOfAnyExceptInRange((byte)0x20, (byte)0x7e) >= 0;
        if (encrypted)
        {
            for (int i = 0; i < table.Length; i++)
            {
                if ((i & 0xffff) == 0) reader.Cancellation.ThrowIfCancellationRequested();
                table[i] = SwapNibbles(table[i]);
            }
        }
        bool hasData = false;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = table.AsSpan(recordSize * i, recordSize);
            long position = U32(row[64..]), length = U32(row[72..]);
            Check(position <= tableAt && length <= tableAt - position);
            hasData |= length != 0;
            reader.Add(CString(row[..64]), position, length, encrypted ? Storage.FrontWingTimeLeap : Storage.Plain);
        }
        Check(hasData);
    }

    private static byte[] RestoreTimeLeapDat(byte[] data, CancellationToken token)
    {
        var keys = TimeLeapByteKeys;
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            byte value = data[i];
            if ((i & 3) == 1) value = unchecked((byte)-value);
            if (i % 3 == 0) value ^= keys[i / 5 % 5 + i % 6];
            if (i % 6 == 2) value = SwapNibbles(value);
            data[i] = value;
        }
        return data;
    }

    private static void ReadTimeLeapParadise(DirectoryReader reader)
    {
        const int headerSize = 32, recordSize = 0x110;
        int count = Count(reader.Dword(16));
        Check(count > 1 && reader.Byte(24) == 0);
        int prefix = reader.Byte(25) >> 1;
        byte[] table = reader.Read(headerSize, count * recordSize, LegacyCompression.MaxOutput);
        DecodeTimeLeapParadiseMask(table, reader.Cancellation);
        Check(CString(table.AsSpan(0, 0x104)) == FrontWingTlpMarker);
        long firstPayload = headerSize + table.Length;
        for (int i = 1; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = table.AsSpan(recordSize * i, recordSize);
            long position = U32(row[0x104..]), packed = U32(row[0x10c..]);
            uint unpacked = U32(row[0x108..]);
            Check(position >= firstPayload && packed > 0 && unpacked <= LegacyCompression.MaxOutput);
            reader.Add(CString(row[..0x104]), position, packed, Storage.FrontWingTimeLeapParadise, (int)unpacked, (byte)prefix);
        }
    }

    private static void DecodeTimeLeapParadiseMask(Span<byte> buffer, CancellationToken token)
    {
        for (int i = 0; i < buffer.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int value = buffer[i] ^ (i == 0 ? 0xcb : 1);
            buffer[i] = (byte)((value >> 1) | ((value & 1) << 7));
        }
    }

    private static byte[] RestoreTimeLeapParadise(byte[] data, Entry entry, CancellationToken token)
    {
        DecodeTimeLeapParadiseMask(data.AsSpan(0, Math.Min(entry.Key, data.Length)), token);
        return LegacyCompression.Inflate(data, token, entry.Expanded == 0 ? null : entry.Expanded);
    }
}
