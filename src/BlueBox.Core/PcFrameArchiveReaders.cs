using System.Buffers.Binary;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadNekoWorksExfs(DirectoryReader reader)
    {
        const int headerLength = 0x50, rowLength = 32;
        byte[] header = reader.Read(0, headerLength);
        int count = Count(U32(header.AsSpan(12)));
        long table = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(16));
        long tableSize = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(24));
        int pathSize = checked((int)BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(32)));
        long resource = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(40));
        int needed = count * rowLength;
        Check(table >= headerLength && table <= reader.Length && tableSize >= needed && tableSize <= reader.Length - table);
        long pathStart = table + tableSize;
        Check(pathSize > 0 && pathSize <= reader.Length - pathStart && resource >= pathStart + pathSize && resource <= reader.Length);
        byte[] paths = reader.Read(pathStart, pathSize);
        byte[] rows = reader.Read(table, needed);
        bool lineSeparated = paths.AsSpan().Contains((byte)10);
        Check(lineSeparated || U32(header.AsSpan(4)) != 0);
        int lineAt = 0;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = rows.AsSpan(i * rowLength, rowLength);
            string name;
            if (lineSeparated)
            {
                while (lineAt < paths.Length && paths[lineAt] == 10) lineAt++;
                int size = paths.AsSpan(lineAt).IndexOf((byte)10);
                Check(size is > 0 and <= 4096);
                name = Utf8.GetString(paths, lineAt, size);
                lineAt += size + 1;
            }
            else
            {
                int position = checked((int)BinaryPrimitives.ReadInt64LittleEndian(row));
                int size = checked((int)BinaryPrimitives.ReadInt64LittleEndian(row[8..]));
                Check(position >= 0 && size is > 0 and <= 4096 && position <= paths.Length - size);
                name = Utf8.GetString(paths, position, size);
            }
            long offset = BinaryPrimitives.ReadInt64LittleEndian(row[16..]);
            long length = BinaryPrimitives.ReadInt64LittleEndian(row[24..]);
            Check(offset >= 0 && offset <= reader.Length - resource);
            reader.Add(name, resource + offset, length);
        }
    }

    private static void ReadKaguyaPl00(DirectoryReader reader)
    {
        int count = Count(reader.Word(4));
        long position = 22;
        for (int i = 0; i < count; i++)
        {
            var frame = ReadFrameGeometry(reader, position, 0);
            position += 20;
            int length = frame.ByteCount;
            string name = reader.Stem + "#" + i.ToString("D2", CultureInfo.InvariantCulture);
            reader.Add(name, position, length, Storage.RasterFrame, frame: frame);
            position += length;
        }
    }

    private static void ReadKaguyaAf01(DirectoryReader reader)
    {
        long index = 8L + reader.Dword(8);
        Check(index >= 12 && index < reader.Length);
        long payload = 12;
        for (long cursor = index; cursor < reader.Length; )
        {
            int width = checked((int)reader.Dword(cursor));
            cursor += 4;
            Check(width is > 0 and <= 256);
            var record = reader.Read(cursor, width + 10);
            cursor += record.Length;
            for (int i = 0; i < width; i++) record[i] ^= 255;
            string name = Japanese.GetString(record, 0, width).TrimStart('\\', '/');
            var fields = record.AsSpan(width);
            bool packed = U16(fields) == 1;
            long expanded = U32(fields[6..]);
            long stored = packed ? U32(fields[2..]) : expanded;
            payload += 4 + width + (packed ? 10 : 6);
            Check(payload <= index && stored <= index - payload && (!packed || expanded <= LegacyCompression.MaxOutput));
            reader.Add(name, payload, stored, packed ? Storage.Af01Lz : Storage.Plain, packed ? (int)expanded : 0);
            payload += stored;
        }
    }

    private static byte[] RestoreKaguyaAf01(byte[] stored, int length, CancellationToken token)
    {
        Check(length >= 0 && length <= LegacyCompression.MaxOutput);
        var bits = new BurikoBits(stored);
        var result = new byte[length];
        var dictionary = new byte[4096];
        int write = 0, window = 1;
        while (write < result.Length)
        {
            if ((write & 65535) < 17) token.ThrowIfCancellationRequested();
            if (bits.Take(1) == 1)
            {
                Append((byte)bits.Take(8));
                continue;
            }
            int offset = bits.Take(12);
            int count = bits.Take(4) + 2;
            Check(count <= length - write);
            for (int i = 0; i < count; i++) Append(dictionary[(offset + i) & 4095]);
        }
        return result;

        void Append(byte value)
        {
            dictionary[window++ & 4095] = value;
            result[write++] = value;
        }
    }
}
