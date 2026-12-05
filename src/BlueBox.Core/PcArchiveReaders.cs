using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadAoiBox(DirectoryReader reader)
    {
        var header = reader.Read(0, 12);
        var version = header.AsSpan(4, 4);
        bool offsetsOnly = version.SequenceEqual("OX4 "u8) || version.SequenceEqual("OX5 "u8);
        byte mask = offsetsOnly ? (byte)0xad :
            version.SequenceEqual("OX6\0"u8) || version.SequenceEqual("OX7\0"u8) ? (byte)0xb4 :
            version.StartsWith("X10"u8) ? (byte)0xb2 :
            version.StartsWith("X12"u8) ? (byte)0xa5 : (byte)0;
        Check(mask != 0);
        int count = Count(U32(header.AsSpan(8)));
        if (offsetsOnly)
        {
            var offsets = reader.Read(12, 4 * count);
            long start = 12L + offsets.Length;
            Check(reader.Length <= uint.MaxValue);
            for (int i = 0; i < count; i++)
            {
                long position = U32(offsets.AsSpan(4 * i));
                long next = i + 1 < count ? U32(offsets.AsSpan(4 * (i + 1))) : reader.Length;
                Check(position >= start && next >= position);
                string name = reader.Stem + "#" + i.ToString("D2", CultureInfo.InvariantCulture) + ".evt";
                reader.Add(name, position, next - position, Storage.Xor, key: mask);
            }
            return;
        }

        const int rowLength = 24;
        byte[] table = reader.Read(16, rowLength * count);
        long data = 16L + table.Length;
        for (int i = 0; i < count; i++)
        {
            var row = table.AsSpan(rowLength * i, rowLength);
            long position = U32(row[16..]);
            Check(position >= data);
            reader.Add(CString(row[..16]), position, U32(row[20..]), Storage.Xor, key: mask);
        }
    }

    private static void ReadPcArc(DirectoryReader reader)
    {
        const int tableStart = 0x190, rowLength = 0x50;
        int directories = checked((int)reader.Dword(4));
        long data = BinaryPrimitives.ReadInt64LittleEndian(reader.Read(8, 8));
        Check(directories is > 0 and <= 32 && data >= tableStart && data <= reader.Length);
        byte[] table = reader.Read(16, directories * 8);
        var sections = new List<(long Start, long End)>(directories);
        for (int i = 0; i < directories; i++)
        {
            long start = BinaryPrimitives.ReadInt64LittleEndian(table.AsSpan(8 * i));
            if (start == 0) break;
            Check(start >= tableStart && start <= data - rowLength);
            var directory = reader.Read(start, rowLength);
            var folder = directory[0] == 0 ? "" : CString(directory.AsSpan(0, 64)).TrimEnd('/', '\\');
            if (folder.Length > 0) folder = CatalogArchives.SafeName(folder) + "/";
            int count = checked((int)U32(directory.AsSpan(64)));
            Check(count >= 0 && count <= 200000 - reader.Rows.Count);
            long end = start + rowLength * (1L + count);
            Check(end <= data && !sections.Any(section => section.Start < end && start < section.End));
            sections.Add((start, end));
            byte[] entries = reader.Read(start + rowLength, count * rowLength);
            for (int j = 0; j < count; j++)
            {
                var row = entries.AsSpan(j * rowLength, rowLength);
                string name = folder + CString(row[..64]);
                long relative = BinaryPrimitives.ReadInt64LittleEndian(row[64..]);
                long length = U32(row[72..]);
                Check(relative >= 0 && relative <= reader.Length - data && length <= reader.Length - data - relative);
                long position = data + relative;
                bool gzip = name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
                if (gzip)
                {
                    _ = CatalogArchives.SafeName(name[..^3]);
                    Check(length >= 18);
                    var gzipHeader = reader.Read(position, 3);
                    Check(gzipHeader[0] == 0x1f && gzipHeader[1] == 0x8b && gzipHeader[2] == 8);
                }
                reader.Add(name, position, length, gzip ? Storage.PcArcGzip : Storage.Plain);
            }
        }
    }

    private static byte[] RestorePcArcGzip(byte[] data, CancellationToken token)
    {
        using var input = new MemoryStream(data, false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream(Math.Min(data.Length, 65536));
        var buffer = new byte[65536];
        int read;
        while ((read = gzip.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            Check(read <= LegacyCompression.MaxOutput - output.Length);
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static void ReadGuyzwareGdp(DirectoryReader reader)
    {
        int count = Count(reader.Dword(0));
        bool variable = reader.Byte(4) < 64;
        long cursor = 4;
        long payload = reader.Length;
        for (int i = 0; i < count; i++)
        {
            string name;
            if (variable)
            {
                cursor++;
                byte[] characters = reader.Read(cursor, (int)Math.Min(1024, payload - cursor));
                int zero = characters.AsSpan().IndexOf((byte)0);
                Check(zero > 0);
                name = CString(characters.AsSpan(0, zero));
                cursor += zero + 1;
            }
            else
            {
                name = CString(reader.Read(cursor, 32)).TrimEnd(' ');
                cursor += 32;
            }
            Check(cursor <= payload - 8);
            var entry = reader.Read(cursor, 8);
            long offset = U32(entry);
            long length = U32(entry.AsSpan(4));
            cursor += 8;
            payload = Math.Min(payload, offset);
            Check(cursor <= payload);
            reader.Add(name, offset, length);
        }
    }

    private static void ReadNekoNovelPack(DirectoryReader reader)
    {
        const int header = 19;
        long end = reader.Length - 4;
        long cursor = ~reader.Dword(end);
        long table = cursor;
        Check(cursor >= header && cursor <= end - 8);
        _ = ReadPackText(); // The first length-prefixed string belongs to the index itself.
        Check(cursor <= end - 4);
        int count = Count(reader.Dword(cursor));
        cursor += 4;
        for (int i = 0; i < count; i++)
        {
            string name = ReadPackText();
            Check(cursor <= end - 12);
            var row = reader.Read(cursor, 12);
            cursor += 12;
            long position = ~U32(row);
            int expanded = checked((int)U32(row.AsSpan(4)));
            long length = ~U32(row.AsSpan(8));
            Check(position >= header && position <= table && length >= 8 && length <= table - position &&
                expanded <= LegacyCompression.MaxOutput);
            var zlib = reader.Read(position, 2);
            Check((zlib[0] & 15) == 8 && (zlib[0] >> 4) <= 7 && (zlib[0] * 256 + zlib[1]) % 31 == 0);
            reader.Add(name, position, length, Storage.Zlib, expanded);
        }

        string ReadPackText()
        {
            Check(cursor <= end - 4);
            int size = checked((int)reader.Dword(cursor));
            cursor += 4;
            Check(size <= 4096 && size <= end - cursor);
            string value = Utf8.GetString(reader.Read(cursor, size));
            cursor += size;
            return value;
        }
    }

    private static void ReadPidaV1(DirectoryReader reader)
    {
        var entries = new List<(string Name, long Offset, FrameGeometry Frame)>();
        long cursor = 8;
        while (true)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int size = reader.Byte(cursor++);
            if ((size & 128) != 0) size = (size & 127) | (reader.Byte(cursor++) << 7);
            if (size == 0) break;
            Check(size <= 2048 && size % 2 == 0 && entries.Count < 200000);
            string name = Unicode.GetString(reader.Read(cursor, size));
            cursor += size;
            var row = reader.Read(cursor, 12);
            cursor += 12;
            var frame = new FrameGeometry(BinaryPrimitives.ReadInt16LittleEndian(row.AsSpan(8)),
                BinaryPrimitives.ReadInt16LittleEndian(row.AsSpan(10)), U16(row.AsSpan(4)), U16(row.AsSpan(6)), 4);
            entries.Add((name, U32(row), frame));
        }

        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            long position = cursor + entry.Offset;
            long end = i + 1 < entries.Count ? cursor + entries[i + 1].Offset : reader.Length;
            Check(end <= reader.Length && end - position >= 33);
            var png = reader.Read(position, 16);
            Check(png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
                png.AsSpan(12, 4).SequenceEqual("IHDR"u8));
            reader.Add(entry.Name, position, end - position, frame: entry.Frame);
        }
    }
}
