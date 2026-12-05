using System.Buffers.Binary;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    internal static bool IsExtendedConsoleArchive(string tag) => tag is
        "LAY/MAGES" or "MZP" or "PacV1/Entergram" or "BIN/LoveOnce" or
        "GTF/Rozen Maiden PS3 Image archive" or "P2T";

    private static void ReadExtendedConsoleArchive(DirectoryReader reader, string tag)
    {
        switch (tag)
        {
            case "LAY/MAGES": ReadMagesLay(reader); break;
            case "MZP": ReadHunexMzp(reader); break;
            case "PacV1/Entergram": ReadEntergramPac(reader); break;
            case "BIN/LoveOnce": ReadLoveOnce(reader); break;
            case "GTF/Rozen Maiden PS3 Image archive": ReadMagesGtf(reader); break;
            case "P2T": ReadKidP2t(reader); break;
            default: throw new InvalidDataException("未支持的主机封包目录");
        }
    }

    private static bool ExtendedConsoleCandidate(ReadOnlySpan<byte> header, ScanFile file, string tag) => tag switch
    {
        "LAY/MAGES" => U32(header) is > 0 and <= 4096 && U32(header[4..]) is > 0 and <= 200000 &&
            8 + 12L * U32(header) + 16L * U32(header[4..]) <= file.Length && File.Exists(ConsoleAtlasPath(file.Path)),
        "BIN/LoveOnce" => File.Exists(ConsoleLoveOnceIndex(file.Path)),
        "P2T" => header.Length >= 20 && U32(header[12..]) is > 0 and <= 65535 && U32(header[8..]) >= 32 &&
            U32(header[8..]) + 64L * U32(header[12..]) <= U32(header[16..]) && U32(header[16..]) < file.Length,
        _ => true
    };

    private static string ConsoleAtlasPath(string path) => Path.Combine(Path.GetDirectoryName(path)!,
        Path.GetFileNameWithoutExtension(path).TrimEnd('_') + ".png");

    private static string ConsoleLoveOnceIndex(string path) => Path.Combine(Path.GetDirectoryName(path)!, "list.bin");

    private static void ReadLoveOnce(DirectoryReader reader)
    {
        string indexPath = ConsoleLoveOnceIndex(reader.PathName);
        ProjectOrganizer.CheckPath(reader.Root, indexPath);
        using var index = File.OpenRead(indexPath);
        const int recordSize = 80;
        int count = Whole(index.Length, recordSize);
        var row = new byte[recordSize];
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            index.ReadExactly(row);
            reader.Add(CString(row.AsSpan(16, 64)), U32(row.AsSpan(8)), U32(row));
        }
    }

    private static void ReadMagesGtf(DirectoryReader reader)
    {
        const int headerSize = 12, recordSize = 36;
        int count = Count(U32Be(reader.Read(8, 4)));
        byte[] directory = reader.Read(headerSize, count * recordSize);
        long directoryEnd = headerSize + directory.Length;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * recordSize, recordSize);
            long position = U32Be(row[4..]), length = U32Be(row[8..]);
            int width = BinaryPrimitives.ReadUInt16BigEndian(row[20..]), height = BinaryPrimitives.ReadUInt16BigEndian(row[22..]);
            var frame = new FrameGeometry(0, 0, width, height, 4);
            Check(position >= directoryEnd && length == frame.ByteCount && width <= short.MaxValue && height <= short.MaxValue);
            var header = new byte[8];
            BinaryPrimitives.WriteUInt16LittleEndian(header, (ushort)width);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2), (ushort)height);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 32);
            reader.Add(reader.Stem + "_" + i.ToString(CultureInfo.InvariantCulture), position, length,
                Storage.PrefixedFrame, mask: header, frame: frame, role: "image");
        }
    }

    private static void ReadKidP2t(DirectoryReader reader)
    {
        const int recordSize = 64;
        long tableAt = reader.Dword(8), dataAt = reader.Dword(16);
        int count = Count(reader.Dword(12));
        Check(count <= ushort.MaxValue && tableAt >= 32 && tableAt + count * (long)recordSize <= dataAt && dataAt < reader.Length);
        var table = reader.Read(tableAt, count * recordSize);
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = table.AsSpan(i * recordSize, recordSize);
            Check(U32(row[48..]) == uint.MaxValue);
            long at = dataAt + U32(row[52..]), length = U32(row[60..]);
            int unpacked = OutputLength(reader.Dword(at));
            Check(length > 0);
            var header = new byte[64];
            "TIM2\x04\0\x01\0"u8.CopyTo(header);
            row[..48].CopyTo(header.AsSpan(16));
            reader.Add(i.ToString("D4", CultureInfo.InvariantCulture) + ".tm2", at + 4, length,
                Storage.KidP2t, unpacked, mask: header, role: "image");
        }
    }

    private sealed record EntergramMember(string Name, long Position, long Length);

    private static void ReadEntergramPac(DirectoryReader reader)
    {
        var compact = EntergramDirectory(reader, 8);
        var wide = EntergramDirectory(reader, 10);
        Check((compact == null) != (wide == null));
        var entries = compact ?? wide!;
        Storage method = reader.Stem.EndsWith("_c", StringComparison.Ordinal) ? Storage.EntergramQuickLz : Storage.Plain;
        foreach (var entry in entries)
            reader.Add(entry.Name, entry.Position, entry.Length, method);
    }

    private static List<EntergramMember>? EntergramDirectory(DirectoryReader reader, int fieldSize)
    {
        const int nameSize = 32;
        long cursor = 16;
        var entries = new List<EntergramMember>();
        try
        {
            while (cursor < reader.Length)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                Check(entries.Count < 200000);
                var row = reader.Read(cursor, nameSize + 2 * fieldSize);
                string name = CatalogArchives.SafeName(CString(row.AsSpan(0, nameSize), true, Utf8));
                long position = checked(BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(nameSize)) + 2L * fieldSize);
                long length = BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(nameSize + fieldSize));
                cursor += row.Length;
                Check(position == cursor && length is >= 0 and <= uint.MaxValue && length <= reader.Length - cursor);
                entries.Add(new(name, cursor, length));
                cursor += length;
            }
            return entries.Count > 0 ? entries : null;
        }
        catch (Exception e) when (e is InvalidDataException or System.Text.DecoderFallbackException or OverflowException)
        {
            return null;
        }
    }

    private static byte[] RestoreEntergramQuickLz(ReadOnlySpan<byte> data, CancellationToken token)
    {
        const int headerSize = 9;
        Check(data.Length >= headerSize && data[0] is 0x5e or 0x5f && U32(data[1..]) == data.Length);
        uint rawSize = U32(data[5..]);
        if (rawSize == 0) return [];
        int size = OutputLength(rawSize);
        if (data[0] == 0x5e)
        {
            Check(data.Length - headerSize == size);
            return data[headerSize..].ToArray();
        }

        var output = new byte[size];
        int cursor = headerSize, written = 0;
        uint control = 1;
        while (written < size)
        {
            if (control == 1)
            {
                token.ThrowIfCancellationRequested();
                Check(cursor <= data.Length - 4);
                control = U32(data[cursor..]);
                Check((control & 0x80000000) != 0);
                cursor += 4;
            }
            Check(cursor < data.Length);
            bool reference = (control & 1) != 0;
            control >>= 1;
            if (!reference)
            {
                output[written++] = data[cursor++];
                continue;
            }

            Check(written <= size - 11);
            var match = EntergramMatch(data[cursor..]);
            Check(match.Distance > 0 && match.Distance <= written && match.Length <= size - written);
            cursor += match.Width;
            for (int i = 0; i < match.Length; i++, written++)
                output[written] = output[written - match.Distance];
        }
        return output;
    }

    private static (int Width, int Distance, int Length) EntergramMatch(ReadOnlySpan<byte> bytes)
    {
        int first = bytes[0];
        if ((first & 3) == 0) return (1, first >> 2, 3);
        Check(bytes.Length >= 2);
        int pair = U16(bytes);
        if ((first & 2) == 0) return (2, pair >> 2, 3);
        if ((first & 1) == 0) return (2, pair >> 6, ((first >> 2) & 15) + 3);
        if ((first & 0x7f) != 3)
        {
            Check(bytes.Length >= 3);
            return (3, (pair | bytes[2] << 16) >> 7, ((first >> 2) & 31) + 2);
        }
        Check(bytes.Length >= 4);
        uint word = U32(bytes);
        return (4, (int)(word >> 15), (int)((word >> 7) & 255) + 3);
    }
}
