using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class CabinetArchives
{
    internal const string CabinetTag = "CAB";
    internal const string UpdateTag = "MSU";
    internal const string CabinetOwner = "ArcExtra|GameRes.Formats.Microsoft.CabOpener";
    internal const string UpdateOwner = "Microsoft|Windows Cabinet (MSU)";
    private const int MaxPackedSize = 256 * 1024 * 1024;
    private const int BlockSize = 32768;
    private const int MaxPackedBlockSize = BlockSize + 6144;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head) =>
        head.AsSpan().StartsWith("MSCF"u8) ? (file.Extension == ".msu" ? UpdateTag : CabinetTag) : null;

    internal static (int Count, string? Detail) Inspect(Stream source, string path, string tag, CancellationToken token)
    {
        var directory = Parse(source, token);
        int count = CollectNames(directory.Members, path, null).Count(item => item is not null);
        if (count == 0) throw new InvalidDataException($"{tag} 没有名称安全且可导出的成员。");
        string methods = string.Join(" / ", directory.Methods);
        return (count, $"{tag} 目录和 CFDATA 已验证，压缩方法 {methods}，可导出 {count:N0} 项");
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string,string,string>? reject)
    {
        using var source = File.OpenRead(path);
        var directory = Parse(source, token);
        var names = CollectNames(directory.Members, path, reject);
        byte[][] contents = WindowsCabinet.Expand(source, directory.Length,
            directory.Members.Select(member => new WindowsCabinet.CabinetItem(member.Name, member.Size)).ToArray(), token);
        for (int i = 0; i < contents.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (names[i] is not { } name) continue;
            var member = directory.Members[i];
            string layout = MethodName(member.Method);
            string issue = "";
            if (tag == UpdateTag && Path.GetExtension(name).Equals(".cab", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var nested = new MemoryStream(contents[i], writable: false);
                    Parse(nested, token);
                    layout += " / nested CAB";
                }
                catch (Exception error) when (error is IOException or InvalidDataException or DecoderFallbackException)
                {
                    layout += " / CAB directory unverified";
                    issue = "嵌套 CAB 目录未通过验证，原件已保留：" + error.Message;
                }
            }
            yield return new(path, name, member.RecordOffset, member.RecordLength, contents[i], tag)
            {
                ArchiveIndex = i, ArchiveLayout = layout, OriginalName = member.Name, Issue = issue
            };
        }
    }

    internal static CabinetDirectory Parse(Stream source, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidDataException("CAB 需要 Windows Cabinet 解码器。");
        Span<byte> header = stackalloc byte[36];
        source.Position = 0;
        if (source.ReadAtLeast(header, header.Length, false) != header.Length ||
            !header.StartsWith("MSCF"u8)) throw new InvalidDataException("CAB 文件头截断或签名无效。");
        long length = Dword(header[8..]), fileOffset = Dword(header[16..]);
        int folderCount = Word(header[26..]), fileCount = Word(header[28..]), flags = Word(header[30..]);
        if ((flags & 3) != 0 || Word(header[34..]) != 0)
            throw new InvalidDataException("CAB 依赖前后分卷，当前只读取独立 Cabinet。");
        if (length > MaxPackedSize) throw new InvalidDataException("CAB 文件超过输入上限。");
        if (length > source.Length || fileOffset < 36 || fileOffset >= length || folderCount == 0 || fileCount == 0 ||
            header[24] != 3 || header[25] != 1 || (flags & ~4) != 0)
            throw new InvalidDataException("CAB 版本、目录或文件范围无效。");

        long folderStart = 36;
        int folderReserve = 0, dataReserve = 0;
        if ((flags & 4) != 0)
        {
            Span<byte> reserve = stackalloc byte[4];
            source.ReadExactly(reserve);
            folderStart = 40 + Word(reserve);
            folderReserve = reserve[2];
            dataReserve = reserve[3];
        }
        if (folderStart + (8L + folderReserve) * folderCount > fileOffset)
            throw new InvalidDataException("CAB CFFOLDER 目录与 CFFILE 重叠。");
        var folders = new Folder[folderCount];
        Span<byte> folder = stackalloc byte[8];
        for (int i = 0; i < folders.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            source.Position = folderStart + (8L + folderReserve) * i;
            source.ReadExactly(folder);
            long blockOffset = Dword(folder);
            int blocks = Word(folder[4..]), compression = Word(folder[6..]);
            if (blockOffset < fileOffset || blockOffset > length || blocks > 0 && blockOffset > length - 8)
                throw new InvalidDataException("CAB CFDATA 起始位置越界。");
            ValidateMethod(compression);
            folders[i] = new(i, blockOffset, blocks, compression & 15);
        }

        var physicalFolders = folders.OrderBy(item => item.Offset).ThenBy(item => item.BlockCount).ToArray();
        long fileLimit = physicalFolders[0].Offset;
        var folderSizes = new long[folderCount];
        byte[] block = new byte[8 + dataReserve + MaxPackedBlockSize];
        long expandedFolders = 0;
        for (int i = 0; i < physicalFolders.Length; i++)
        {
            var current = physicalFolders[i];
            long limit = i + 1 == physicalFolders.Length ? length : physicalFolders[i + 1].Offset;
            source.Position = current.Offset;
            long expandedFolder = 0;
            for (int j = 0; j < current.BlockCount; j++)
            {
                token.ThrowIfCancellationRequested();
                int blockHeaderSize = 8 + dataReserve;
                if (source.Position > limit - blockHeaderSize)
                    throw new InvalidDataException("CAB CFDATA 头越出文件夹范围。");
                source.ReadExactly(block.AsSpan(0, blockHeaderSize));
                int packed = Word(block.AsSpan(4)), expanded = Word(block.AsSpan(6));
                if (expanded == 0) throw new InvalidDataException("CAB CFDATA 块依赖后续分卷。");
                if (packed is <= 0 or > MaxPackedBlockSize || expanded > BlockSize ||
                    packed > limit - source.Position || current.Method == 0 && packed != expanded)
                    throw new InvalidDataException("CAB CFDATA 压缩或展开长度越界。");
                expandedFolder += expanded;
                expandedFolders += expanded;
                if (expandedFolders > LegacyCompression.MaxOutput)
                    throw new InvalidDataException("CAB 文件夹总展开长度超过上限。");
                uint expected = Dword(block);
                if (expected != 0)
                {
                    source.ReadExactly(block.AsSpan(blockHeaderSize, packed));
                    uint payloadChecksum = Checksum(block.AsSpan(blockHeaderSize, packed));
                    if ((payloadChecksum ^ Checksum(block.AsSpan(4, 4 + dataReserve))) != expected)
                        throw new InvalidDataException("CAB CFDATA 校验和错误。");
                }
                else source.Position += packed;
            }
            folderSizes[current.Index] = expandedFolder;
        }

        var members = new Member[fileCount];
        byte[] row = new byte[16 + 1025];
        long expandedFiles = 0;
        var ansi = WindowsCabinet.AnsiEncoding();
        for (int i = 0; i < fileCount; i++)
        {
            token.ThrowIfCancellationRequested();
            if (fileOffset > fileLimit - 17) throw new InvalidDataException("CAB CFFILE 目录截断。");
            int read = (int)Math.Min(row.Length, fileLimit - fileOffset);
            source.Position = fileOffset;
            source.ReadExactly(row.AsSpan(0, read));
            long size = Dword(row), start = Dword(row.AsSpan(4));
            int folderIndex = Word(row.AsSpan(8)), attrs = Word(row.AsSpan(14));
            if (folderIndex >= 0xfffd) throw new InvalidDataException("CAB 成员依赖其他分卷。");
            if (folderIndex >= folders.Length || size > folderSizes[folderIndex] - start)
                throw new InvalidDataException("CAB 成员越出所属文件夹的展开数据。");
            expandedFiles += size;
            if (expandedFiles > LegacyCompression.MaxOutput)
                throw new InvalidDataException("CAB 成员总展开长度超过上限。");
            var raw = row.AsSpan(16, read - 16);
            int nameLength = raw.IndexOf((byte)0);
            if (nameLength <= 0) throw new InvalidDataException("CAB 成员名称为空或缺少结束符。");
            string name = ((attrs & 0x80) != 0 ? Utf8 : ansi).GetString(raw[..nameLength]).Replace('\\', '/');
            int recordLength = 17 + nameLength;
            members[i] = new(name, (int)size, fileOffset, recordLength, folders[folderIndex].Method);
            fileOffset += recordLength;
        }
        return new(length, members, folders.Select(item => MethodName(item.Method)).Distinct().ToArray());
    }

    private static void ValidateMethod(int compression)
    {
        int method = compression & 15, window = (compression >> 8) & 31, level = (compression >> 4) & 15;
        bool valid = method switch
        {
            0 or 1 => compression == method,
            2 => window is >= 10 and <= 21 && level is >= 1 and <= 7,
            3 => window is >= 15 and <= 21 && level == 0,
            _ => false
        };
        if (!valid || (compression & 0xe000) != 0)
            throw new InvalidDataException($"CAB 压缩参数 0x{compression:x4} 不受支持。");
    }

    private static string?[] CollectNames(Member[] items, string path, Action<string,string,string>? reject)
    {
        var names = new string?[items.Length];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < items.Length; i++)
        {
            string original = items[i].Name;
            try
            {
                string name = CatalogArchives.SafeName(original);
                if (!seen.Add(name)) throw new InvalidDataException("CAB 成员同名。");
                names[i] = name;
            }
            catch (InvalidDataException error) { reject?.Invoke(path, original, error.Message); }
        }
        return names;
    }

    private static uint Checksum(ReadOnlySpan<byte> bytes)
    {
        uint result = 0, tail = 0;
        while (bytes.Length >= 4)
        {
            result ^= Dword(bytes);
            bytes = bytes[4..];
        }
        foreach (byte value in bytes) tail = (tail << 8) | value;
        return result ^ tail;
    }

    private static string MethodName(int method) => method switch { 0 => "Copy", 1 => "MSZIP", 2 => "Quantum", 3 => "LZX", _ => "unknown" };
    private static ushort Word(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt16LittleEndian(value);
    private static uint Dword(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadUInt32LittleEndian(value);
    private sealed record Folder(int Index, long Offset, int BlockCount, int Method);
    internal sealed record CabinetDirectory(long Length, Member[] Members, string[] Methods);
    internal sealed record Member(string Name, int Size, long RecordOffset, int RecordLength, int Method);
}
