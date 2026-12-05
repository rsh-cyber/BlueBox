using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    internal const string HibikiDatArchive = "DAT/hibiki";
    private const string HibikiSystemDat = "system.dat";
    private const int HibikiNameLength = 256;
    private const int HibikiRowLength = HibikiNameLength + 10;

    private sealed record HibikiRow(string Name, uint Offset, uint Size);
    private sealed record HibikiDirectory(HibikiRow[] Rows, string[] SourcePaths);
    private sealed record HibikiProfile(string Name, byte[] ContentKey, Dictionary<string, HibikiRow[]> ArcMap);

    // Data exported from the pinned GARbro hibiki_works.dat as typed NRBF records.
    // Only system.dat has a verified fixed catalogue here. Other archives use their stored directories.
    private static readonly Lazy<HibikiProfile> HibikiDefaultProfile = new(() =>
    {
        using var resource = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.HibikiWorksProfiles")
            ?? throw new InvalidDataException("Hibiki Works 缺少内置封包配置。");
        using var json = new GZipStream(resource, CompressionMode.Decompress);
        var profiles = JsonSerializer.Deserialize<HibikiProfile[]>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (profiles is not [var profile] || profile.ContentKey.Length == 0)
            throw new InvalidDataException("Hibiki Works 内置封包配置无效。");
        return profile;
    });

    private static int HibikiCount(ReadOnlySpan<byte> header) => unchecked((short)(U16(header) ^ 0x8080));
    private static int HibikiDirectoryEnd(int count) => 2 + HibikiRowLength * count;

    private static bool LooksLikeHibikiDat(ReadOnlySpan<byte> header, long length)
    {
        if (header.Length < 2) return false;
        int count = HibikiCount(header);
        return count > 0 && HibikiDirectoryEnd(count) <= length;
    }

    private static string? HibikiInitPath(string archive)
    {
        if (Path.GetFileName(archive).Equals("init.dat", StringComparison.OrdinalIgnoreCase)) return null;
        string directory = Path.GetDirectoryName(archive)!;
        string sibling = Path.Combine(directory, "init.dat");
        if (File.Exists(sibling)) return sibling;
        string underArc = Path.Combine(directory, "arc", "init.dat");
        return File.Exists(underArc) ? underArc : null;
    }

    private static string? HibikiCompanion(string path, string root)
    {
        if (!File.Exists(path)) return null;
        try
        {
            ProjectOrganizer.CheckPath(root, path);
            return path;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void ReadHibikiDat(DirectoryReader reader)
    {
        var profile = HibikiDefaultProfile.Value;
        var directory = ReadHibikiDirectory(reader.SourceStream, profile, reader.Root, reader.Cancellation);
        reader.RequiredSourcePaths = directory.SourcePaths;
        foreach (var row in directory.Rows)
        {
            // Leave large payloads on disk so only the encrypted prefix is transformed while copying.
            SourceRegion[]? regions = row.Size > LegacyCompression.MaxOutput
                ? [new(reader.PathName, row.Offset, row.Size) { PrefixXorMask = profile.ContentKey }]
                : null;
            reader.Add(row.Name, row.Offset, row.Size, Storage.HibikiPrefix, mask: profile.ContentKey, regions: regions);
        }
    }

    private static HibikiDirectory ReadHibikiDirectory(FileStream archive, HibikiProfile profile, string root,
        CancellationToken token, bool useInit = true)
    {
        Span<byte> encodedCount = stackalloc byte[2];
        archive.Position = 0;
        archive.ReadExactly(encodedCount);
        int count = HibikiCount(encodedCount);
        Check(count > 0 && HibikiDirectoryEnd(count) <= archive.Length);
        string path = archive.Name;
        string fileName = Path.GetFileName(path);
        if (HibikiCompanion(Path.ChangeExtension(path, ".lst"), root) is {} companion)
        {
            using var index = File.OpenRead(companion);
            return new(ParseHibikiIndex(archive, index, count, fileName, profile, token), [companion]);
        }
        if (useInit && HibikiInitPath(path) is {} init && HibikiCompanion(init, root) is {} initPath)
        {
            if (ReadHibikiInitList(initPath, Path.GetFileName(Path.ChangeExtension(path, ".lst")),
                HibikiDirectoryEnd(count), profile, root, token) is {} unpacked)
            {
                using var index = new MemoryStream(unpacked.Bytes, writable: false);
                return new(ParseHibikiIndex(archive, index, count, fileName, profile, token), unpacked.SourcePaths);
            }
        }
        return new(ParseHibikiIndex(archive, archive, count, fileName, profile, token), []);
    }

    private static (byte[] Bytes, string[] SourcePaths)? ReadHibikiInitList(string path, string listName,
        int indexLength, HibikiProfile profile,
        string root, CancellationToken token)
    {
        try
        {
            using var archive = File.OpenRead(path);
            var directory = ReadHibikiDirectory(archive, profile, root, token, useInit: false);
            var row = directory.Rows.FirstOrDefault(r => r.Name == listName);
            if (row == null) return null;
            var bytes = new byte[Math.Min(row.Size, (uint)indexLength)];
            archive.Position = row.Offset;
            archive.ReadExactly(bytes);
            return (DecodeHibikiPrefix(bytes, profile.ContentKey), [path, ..directory.SourcePaths]);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or DecoderFallbackException or UnauthorizedAccessException)
        {
            // The original falls back to the DAT's inline table if init.dat cannot supply the requested member.
            return null;
        }
    }

    private static HibikiRow[] ParseHibikiIndex(FileStream archive, Stream index, int count, string fileName,
        HibikiProfile profile, CancellationToken token)
    {
        int directoryEnd = HibikiDirectoryEnd(count);
        long archiveLength = archive.Length;
        Check(index.Length >= directoryEnd);
        try
        {
            var rows = new HibikiRow[count];
            index.Position = 2;
            Span<byte> record = stackalloc byte[HibikiRowLength];
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                index.ReadExactly(record);
                for (int j = 0; j < record.Length; j++) record[j] ^= 0x80;
                var row = new HibikiRow(CString(record[..HibikiNameLength]), U32(record[(HibikiNameLength + 6)..]),
                    U32(record[(HibikiNameLength + 2)..]));
                Check(HibikiRowFits(row, directoryEnd, archiveLength));
                rows[i] = row with { Name = CatalogArchives.SafeName(row.Name) };
            }
            return rows;
        }
        catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
        {
            if (ReferenceEquals(index, archive) && fileName.Equals(HibikiSystemDat, StringComparison.OrdinalIgnoreCase) &&
                profile.ArcMap.TryGetValue(HibikiSystemDat, out var catalogue) && catalogue.Length == count &&
                catalogue.All(row => HibikiRowFits(row, directoryEnd, archiveLength)) &&
                ConfirmsHibikiSystemCatalogue(archive, catalogue, profile.ContentKey, token))
                return catalogue;
            throw;
        }
    }

    private static bool HibikiRowFits(HibikiRow row, int directoryEnd, long fileLength) =>
        row.Offset >= directoryEnd && row.Offset <= fileLength && row.Size <= fileLength - row.Offset;

    private static bool ConfirmsHibikiSystemCatalogue(FileStream archive, HibikiRow[] catalogue, byte[] key,
        CancellationToken token)
    {
        if (key.Length < 33) return false;
        Span<byte> header = stackalloc byte[33];
        int matches = 0;
        var samples = catalogue.Where(row => row.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(row => row.Offset).Take(6);
        foreach (var sample in samples)
        {
            token.ThrowIfCancellationRequested();
            if (sample.Size < 45) continue;
            archive.Position = sample.Offset;
            archive.ReadExactly(header);
            XorHibikiPrefix(header, key);
            if (IsHibikiPngHeader(header) && ++matches == 3) return true;
        }
        return false;
    }

    private static bool IsHibikiPngHeader(ReadOnlySpan<byte> header)
    {
        if (header[0] != 0x89 || !header[1..].StartsWith("PNG\r\n\x1a\n\0\0\0\rIHDR"u8) ||
            BinaryPrimitives.ReadInt32BigEndian(header[16..]) <= 0 ||
            BinaryPrimitives.ReadInt32BigEndian(header[20..]) <= 0 ||
            header[26] != 0 || header[27] != 0 || header[28] > 1)
            return false;
        bool depthMatches = header[25] switch
        {
            0 => header[24] is 1 or 2 or 4 or 8 or 16,
            3 => header[24] is 1 or 2 or 4 or 8,
            2 or 4 or 6 => header[24] is 8 or 16,
            _ => false,
        };
        return depthMatches &&
            CatalogArchives.Crc32(header[12..29], 0) == BinaryPrimitives.ReadUInt32BigEndian(header[29..]);
    }

    private static byte[] DecodeHibikiPrefix(byte[] bytes, byte[] key)
    {
        XorHibikiPrefix(bytes, key);
        return bytes;
    }

    private static void XorHibikiPrefix(Span<byte> bytes, ReadOnlySpan<byte> key)
    {
        for (int i = 0; i < Math.Min(bytes.Length, key.Length); i++) bytes[i] ^= key[i];
    }

    internal static (string Kind, string Category) ClassifyHibikiDat(string package,
        (string Kind, string Category) fallback)
    {
        string stem = Path.GetFileNameWithoutExtension(package).ToLowerInvariant();
        return (fallback.Kind, stem) switch
        {
            ("image", "alpha" or "rule") => ("image", "蒙版"),
            ("image", "bgimage" or "bgimage_l") => ("image", "背景"),
            ("image", "evimage" or "evimage_l") => ("image", "CG"),
            ("audio", "sound" or "system") => ("audio", "音效"),
            ("script", _) => ("script", "脚本与配置"),
            _ => fallback,
        };
    }
}
