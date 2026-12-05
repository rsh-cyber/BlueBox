using System.Buffers.Binary;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const string EdoireArchive = "ARC/EDOIRE";
    private const string KbmArchive = "KBM/ARCHIVE";
    private const uint DukeHeaderMask = 0xfa261efb;

    internal static bool IsClassicDirectoryArchive(string tag) =>
        tag is "DAT/PENGUIN" or KbmArchive or "PAK/DATATOP" or EdoireArchive or "DAT/DUKE" or "DAT/FOG";

    private static bool ClassicDirectoryCandidate(ReadOnlySpan<byte> header, ScanFile file, string tag) => tag switch
    {
        "DAT/PENGUIN" => U32(header) is > 0 and <= 200000 && 4 + 24L * U32(header) < file.Length,
        "DAT/DUKE" => (U32(header) ^ DukeHeaderMask) is > 0 and <= 200000 &&
            4 + 40L * (U32(header) ^ DukeHeaderMask) < file.Length,
        KbmArchive => header[3] > 0 && 32 + 16L * header[3] < file.Length,
        "DAT/FOG" => KnownFogAnchor(file.Path),
        _ => true,
    };

    private static void ReadClassicDirectory(DirectoryReader reader, string tag)
    {
        switch (tag)
        {
            case "DAT/PENGUIN": ReadRelativeClassicDirectory(reader, false); break;
            case "PAK/DATATOP": ReadRelativeClassicDirectory(reader, true); break;
            case KbmArchive: ReadRuriKbmDirectory(reader); break;
            case EdoireArchive: ReadEdoireDirectory(reader); break;
            case "DAT/DUKE": ReadDukeDirectory(reader); break;
            case "DAT/FOG": ReadFogDirectory(reader); break;
        }
    }

    private static void ReadRelativeClassicDirectory(DirectoryReader reader, bool moonstone)
    {
        int first = moonstone ? 64 : 4;
        int width = moonstone ? 64 : 24;
        int count = Count(moonstone ? reader.Dword(56) - 1L : reader.Dword(0));
        int nameLength = moonstone ? 48 : 16;
        int offsetField = moonstone ? 52 : 20, sizeField = moonstone ? 56 : 16;
        var directory = reader.Read(first, width * count);
        long dataStart = first + directory.Length;
        for (int i = 0; i < count; i++)
        {
            var row = directory.AsSpan(i * width, width);
            reader.Add(CString(row[..nameLength]), dataStart + U32(row[offsetField..]), U32(row[sizeField..]));
        }
    }

    private static void ReadRuriKbmDirectory(DirectoryReader reader)
    {
        int count = Count(reader.Byte(3));
        var bytes = reader.Read(32, 16 * count);
        long endOfDirectory = 32 + bytes.Length;
        for (int i = 0; i < count; i++)
        {
            var row = bytes.AsSpan(i * 16, 16);
            long offset = U32(row), size = U32(row[4..]);
            Check(offset >= endOfDirectory && size >= 54 && offset <= reader.Length && size <= reader.Length - offset);
            var stamp = reader.Read(offset, 6);
            Check(stamp.AsSpan().StartsWith("BM"u8) && U32(stamp.AsSpan(2)) == size);
            reader.Add(reader.Stem + "#" + i.ToString("D3", CultureInfo.InvariantCulture) + ".bmp", offset, size);
        }
    }

    private static void ReadEdoireDirectory(DirectoryReader reader)
    {
        long end = reader.Length - 8;
        long table = BinaryPrimitives.ReadInt64LittleEndian(reader.Read(end, 8));
        Check(table >= 8 && table <= end - 4);
        int count = Count(reader.Dword(table));
        long cursor = table + 4;
        for (int i = 0; i < count; i++)
        {
            string name = ReadText();
            Check(name.Length != 0 && cursor <= end - 18);
            var fields = reader.Read(cursor, 17);
            long pos = BinaryPrimitives.ReadInt64LittleEndian(fields);
            long length = BinaryPrimitives.ReadInt64LittleEndian(fields.AsSpan(8));
            cursor += 17;
            string path = ReadText();
            if (path.StartsWith('/')) path = path[1..];
            if (path.Length != 0 && !path.EndsWith('/')) path += "/";
            Check(pos >= 8 && pos <= table && length is >= 0 and <= uint.MaxValue && length <= table - pos);
            reader.Add(path + name, pos, length);
        }

        string ReadText()
        {
            Check(cursor < end);
            int length = reader.Byte(cursor++);
            Check(length <= end - cursor);
            if (length == 0) return "";
            string value = CString(reader.Read(cursor, length), encoding: Utf8);
            cursor += length;
            return value;
        }
    }

    private static void ReadDukeDirectory(DirectoryReader reader)
    {
        int count = Count(reader.Dword(0) ^ DukeHeaderMask);
        var table = reader.Read(4, count * 40);
        long tableEnd = 4 + table.Length;
        for (int i = 0; i < count; i++)
        {
            var record = table.AsSpan(i * 40, 40);
            for (int j = 0; j < 32; j++) record[j] ^= unchecked((byte)(172 + j * 5));
            string name = CString(record[..32]);
            long pos = U32(record[36..]), size = U32(record[32..]) ^ DukeHeaderMask;
            Check(pos >= tableEnd && !string.IsNullOrWhiteSpace(name));
            reader.Add(name, pos, size, Storage.DukePrefix, mask: Japanese.GetBytes(name));
        }
    }

    private static byte[] RestoreDukeMember(byte[] body, byte[] name, CancellationToken token)
    {
        Check(name.Length > 0);
        int end = Math.Min(body.Length, ((0x2c00 + name.Length - 1) / name.Length) * name.Length);
        for (int i = 0; i < end; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            body[i] ^= unchecked((byte)(name[i % name.Length] + i));
        }
        return body;
    }

    private static string FogRootName(string path) => Path.GetFileNameWithoutExtension(path).Split('_', 2)[0];

    private static string FogIndex(string path) =>
        Path.Combine(Path.GetDirectoryName(path)!, FogRootName(path) + "File.dat");

    private static string FogVolume(string path, uint part) => Path.Combine(Path.GetDirectoryName(path)!,
        FogRootName(path) + "_" + part.ToString("D2", CultureInfo.InvariantCulture) + ".dat");

    private static bool KnownFogAnchor(string path)
    {
        if (!File.Exists(FogIndex(path))) return false;
        string name = Path.GetFileNameWithoutExtension(path);
        if (!name.Contains('_')) return true;
        var suffix = name.AsSpan(FogRootName(path).Length + 1);
        if (suffix.Length is < 2 or > 3 || !uint.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out uint part) ||
            !string.Equals(FogVolume(path, part), path, StringComparison.OrdinalIgnoreCase))
            return false;
        for (uint i = 0; i < part; i++)
            if (File.Exists(FogVolume(path, i))) return false;
        return true;
    }

    private static IEnumerable<string> FogCompanions(string path)
    {
        yield return FogIndex(path);
        if (!Path.GetFileNameWithoutExtension(path).Contains('_')) yield break;
        string prefix = FogRootName(path) + "_";
        foreach (string part in Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "*.dat"))
        {
            string stem = Path.GetFileNameWithoutExtension(part);
            if (stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                uint.TryParse(stem.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out uint volume) &&
                string.Equals(FogVolume(path, volume), part, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(path, part, StringComparison.OrdinalIgnoreCase))
                yield return part;
        }
    }

    private static void ReadFogDirectory(DirectoryReader reader)
    {
        string indexPath = FogIndex(reader.PathName);
        ProjectOrganizer.CheckPath(reader.Root, indexPath);
        using var stream = File.OpenRead(indexPath);
        Check(stream.Length is > 20 and <= 32 * 1024 * 1024);
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        for (int i = 0; i < bytes.Length; i++)
        {
            if ((i & 65535) == 0) reader.Cancellation.ThrowIfCancellationRequested();
            bytes[i] ^= 255;
        }
        var dir = new SasCursor(bytes);
        bool multipart = reader.Stem.Contains('_');
        var lengths = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        while (dir.Remaining > 0)
        {
            int size = checked((int)U32Be(dir.Bytes(4)));
            Check(size is > 0 and <= 2048);
            string name = CString(dir.Bytes(size));
            string source = multipart ? FogVolume(reader.PathName, U32Be(dir.Bytes(4))) : reader.PathName;
            var fields = dir.Bytes(16);
            long offset = U32Be(fields[4..]), length = U32Be(fields[12..]);
            if (!lengths.TryGetValue(source, out long fileSize))
            {
                ProjectOrganizer.CheckPath(reader.Root, source);
                lengths.Add(source, fileSize = new FileInfo(source).Length);
            }
            Check(offset <= fileSize && length <= fileSize - offset);
            reader.Add(name, offset, length, Storage.Xor, key: 255, regions: [new(source, offset, length)]);
        }
    }
}
