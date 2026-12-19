using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;

namespace BlueBox.Core;

internal static class GameCreatorFormats
{
    private const int MaxDirectory = 8 * 1024 * 1024;
    private const int MaxMember = 128 * 1024 * 1024;

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head)
    {
        if (!head.AsSpan().StartsWith("PK\x03\x04"u8)) return null;
        return file.Extension switch
        {
            ".json" => "GC/JSON",
            ".ogg" or ".mp3" => "GC/AUDIO",
            ".mp4" => "ZIP/GC",
            _ => null
        };
    }

    internal static int Inspect(Stream input, string path, string tag, CancellationToken token)
    {
        int count = CheckZipDirectory(input);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        return Members(zip, path, count, token).Length;
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string, string, string>? reject)
    {
        using var file = File.OpenRead(path);
        int count = CheckZipDirectory(file);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        var members = Members(zip, path, count, token);
        var budget = new LocalArchiveReadBudget();
        for (int index = 0; index < members.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var (entry, safeName) = members[index];
            byte[] bytes;
            try
            {
                if (entry.IsEncrypted) throw new NotSupportedException("GameCreator 条目已加密，需要授权的明文资源。");
                string extension = Path.GetExtension(safeName).ToLowerInvariant();
                budget.Add(entry.CompressedLength, entry.Length);
                bytes = CatalogArchives.ReadZipEntry(entry, extension == ".json" ? 8 * 1024 * 1024 : MaxMember, token);
                Validate(bytes, extension, token);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException or JsonException)
            {
                reject?.Invoke(path, entry.FullName, error.Message);
                continue;
            }

            string name = members.Length == 1 ? Path.ChangeExtension(Path.GetFileName(path), Path.GetExtension(safeName)) : safeName;
            yield return new(path, name, 0, entry.CompressedLength, bytes, tag)
            {
                OriginalName = entry.FullName, ArchiveIndex = index, Role = tag == "GC/JSON" ? "script" : ""
            };
        }
    }

    private static (ZipArchiveEntry Entry, string SafeName)[] Members(ZipArchive zip, string path, int count,
        CancellationToken token)
    {
        if (zip.Entries.Count != count) throw new InvalidDataException("GameCreator ZIP 目录条数不一致。");
        string extension = Path.GetExtension(path);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<(ZipArchiveEntry Entry, string SafeName)>();
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            bool directory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            string name;
            try { name = CatalogArchives.SafeName(directory ? entry.FullName[..^1] : entry.FullName); }
            catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException)
            { throw new InvalidDataException("GameCreator ZIP 条目路径不安全。", error); }
            if (!names.Add(name)) throw new InvalidDataException("GameCreator ZIP 目录含重复条目路径。");
            if (directory) continue;
            if (!Path.GetExtension(name).Equals(extension, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("GameCreator ZIP 内资源类型与外层名称不符。");
            files.Add((entry, name));
        }
        if (files.Count == 0) throw new InvalidDataException("GameCreator ZIP 目录没有有效文件。");
        if (files.All(file => file.Entry.IsEncrypted))
            throw new NotSupportedException("GameCreator ZIP 载荷均已加密，需要授权的明文资源。");
        return files.ToArray();
    }

    private static int CheckZipDirectory(Stream input)
    {
        // Bound the allocation ZipArchive may make when it materializes the central directory.
        int size = (int)Math.Min(input.Length, ushort.MaxValue + 22);
        byte[] tail = new byte[size];
        input.Position = input.Length - size;
        input.ReadExactly(tail);
        input.Position = 0;
        for (int at = size - 22; at >= 0; at--)
        {
            ReadOnlySpan<byte> row = tail.AsSpan(at);
            if (!row.StartsWith("PK\x05\x06"u8) || BinaryPrimitives.ReadUInt16LittleEndian(row[20..]) != row.Length - 22)
                continue;
            int count = BinaryPrimitives.ReadUInt16LittleEndian(row[10..]);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(row[12..]);
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(row[16..]);
            if (count is < 1 or > 10000 || length is 0 or > MaxDirectory || start < 30 ||
                (long)start + length != input.Length - size + at ||
                BinaryPrimitives.ReadUInt32LittleEndian(row[4..]) != 0 ||
                BinaryPrimitives.ReadUInt16LittleEndian(row[8..]) != count)
                throw new InvalidDataException("GameCreator ZIP 目录范围、卷编号或条数无效。");
            return count;
        }
        throw new InvalidDataException("GameCreator ZIP 缺少有效目录尾部，文件可能截断。");
    }

    private static void Validate(byte[] bytes, string extension, CancellationToken token)
    {
        switch (extension)
        {
            case ".json":
                using (JsonDocument.Parse(bytes.AsSpan().StartsWith("\uFEFF"u8) ? bytes.AsMemory(3) : bytes)) { }
                break;
            case ".ogg":
                using (var stream = new MemoryStream(bytes, writable: false))
                    ArchiveMedia.VerifyOgg(stream, 0, bytes.Length, token);
                break;
            case ".mp3":
                if (!MpegAudioFrames.Valid(bytes, token)) throw new InvalidDataException("GameCreator MP3 帧结构无效。");
                break;
            case ".mp4":
                if (bytes.Length < 16 || !bytes.AsSpan(4).StartsWith("ftyp"u8) ||
                    BinaryPrimitives.ReadUInt32BigEndian(bytes) is < 16 || BinaryPrimitives.ReadUInt32BigEndian(bytes) > bytes.Length)
                    throw new InvalidDataException("GameCreator MP4 文件类型块无效。");
                break;
        }
    }
}
