using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static class UnrealFormats
{
    internal const string PakTag = "PAK/UE";
    internal const string AssetTag = "UEXP/UE";
    private const uint PakMagic = 0x5A6F12E1, AssetMagic = 0x9E2A83C1, SwappedAssetMagic = 0xC1832A9E;
    private const int FixedFooterBytes = 44, MaxFooterBytes = 222, MaxCompressionBlocks = 65_535;
    private const int MaxDirectoryBytes = LocalArchiveReadBudget.MaxDirectoryBytes;
    private const int MaxEntries = LocalArchiveReadBudget.MaxEntries;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private static readonly string[] LegacyMethods = ["Zlib", "Gzip", "Oodle"];

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head)
    {
        if (file.Extension == ".uasset" && head.Length >= 4 &&
            BinaryPrimitives.ReadUInt32LittleEndian(head) is AssetMagic or SwappedAssetMagic)
            return AssetTag;
        if (file.Extension != ".pak" || file.Length < FixedFooterBytes) return null;
        int length = (int)Math.Min(MaxFooterBytes, file.Length);
        byte[] tail = scan.Read(file, file.Length - length, length);
        return FindFooter(tail) is null ? null : PakTag;
    }

    internal static int Inspect(Stream input, string path, string tag, CancellationToken token) =>
        InspectDetail(input, path, tag, token).Count;

    internal static (int Count, string Detail) InspectDetail(Stream input, string path, string tag, CancellationToken token)
    {
        if (tag == AssetTag)
        {
            var package = ReadAsset(input, path, token);
            string layout = $"Unreal 包静态摘要 legacy {package.LegacyVersion} / UE4 {package.FileVersionUE4} / UE5 {package.FileVersionUE5}";
            string pair = package.ExportPath == null ? "独立 .uasset" : "同目录同名 .uexp 已配对，保留原始导出数据";
            if (package.ExportIssue is { } reason) pair += $"，配对受限：{reason}";
            return (package.ExportPath == null ? 1 : 2, $"{layout}，{pair}。");
        }

        var pak = ReadPak(input, token);
        string restricted = string.Join("；", pak.Members.Where(row => row.Failure != null)
            .GroupBy(row => row.Failure).OrderByDescending(group => group.Count()).Take(8)
            .Select(group => $"{group.Count():N0} 项 {group.Key}"));
        int count = pak.Members.Count;
        string detail = $"Unreal PAK {pak.Footer.Layout.Label} {pak.Footer.Layout.IndexName}，已校验所读目录的 SHA-1，核对 {count:N0} 项";
        if (restricted.Length > 0) detail += $"。受限或无效条目：{restricted}";
        if (count > 0 && pak.Members.All(row => row.Failure != null)) throw new NotSupportedException(detail);
        return (count, detail);
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string, string, string>? reject)
    {
        using var input = File.OpenRead(path);
        if (tag == AssetTag)
        {
            var package = ReadAsset(input, path, token);
            string[]? companions = package.ExportPath is { } export ? [export] : null;
            string layout = $"Unreal package legacy {package.LegacyVersion}";
            string sourceName = Path.GetFileName(path);
            string name = CatalogArchives.SafeName(sourceName + ".metadata.json");
            byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(new
            {
                legacyVersion = package.LegacyVersion,
                fileVersionUE3 = package.FileVersionUE3,
                fileVersionUE4 = package.FileVersionUE4,
                fileVersionUE5 = package.FileVersionUE5,
                licenseeVersion = package.LicenseeVersion,
                customVersionCount = package.CustomVersionCount,
                headerBytes = package.HeaderBytes,
                packageName = package.PackageName,
                packageFlags = package.PackageFlags,
                nameCount = package.NameCount,
                nameOffset = package.NameOffset,
                exportFile = package.ExportPath == null ? null : Path.GetFileName(package.ExportPath),
                exportBytes = package.ExportBytes,
                exportIssue = package.ExportIssue
            });
            yield return new ResourceSlice(path, name, 0, package.HeaderBytes, metadata, AssetTag)
            {
                ArchiveLayout = layout, ArchiveIndex = 0, OriginalName = sourceName, RequiredSourcePaths = companions
            };
            if (package.ExportPath is { } exportPath)
            {
                string exportName = CatalogArchives.SafeName(Path.GetFileName(exportPath));
                yield return new ResourceSlice(path, exportName, 0, package.ExportBytes, Decoder: AssetTag)
                {
                    ArchiveLayout = layout, ArchiveIndex = 1, OriginalName = exportName,
                    RequiredSourcePaths = companions, Regions = [new(exportPath, 0, package.ExportBytes)]
                };
            }
            else if (package.ExportIssue is { } issue)
                reject?.Invoke(path, Path.ChangeExtension(sourceName, ".uexp"), issue);
            yield break;
        }

        var pak = ReadPak(input, token);
        var budget = new LocalArchiveReadBudget();
        for (int index = 0; index < pak.Members.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var member = pak.Members[index];
            if (member.Failure is { } issue)
            {
                reject?.Invoke(path, member.Name, issue);
                continue;
            }

            var entry = member.Entry;
            byte[]? decoded;
            try
            {
                budget.Add(entry.Stored, entry.Expanded);
                VerifyPayloadHeader(input, pak.Footer, entry, token);
                decoded = member.Method == "Store" ? null : Decode(input, member, token);
            }
            catch (Exception e) when (e is InvalidDataException or IOException or OverflowException)
            {
                reject?.Invoke(path, member.Name, e.Message);
                continue;
            }
            yield return new ResourceSlice(path, member.Name, entry.Offset + entry.HeaderLength, entry.Stored, decoded, PakTag)
            {
                ArchiveIndex = index, ArchiveLayout = $"Unreal PAK {pak.Footer.Layout.Label}",
                ArchiveMember = member.Name, OriginalName = member.OriginalName
            };
        }
    }

    private static PakDirectory ReadPak(Stream input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int tailBytes = (int)Math.Min(input.Length, MaxFooterBytes);
        byte[] tail = ReadAt(input, input.Length - tailBytes, tailBytes, token);
        var layout = FindFooter(tail) ?? throw new InvalidDataException("未找到 Unreal PAK 版本对应的页脚。");
        long footerAt = input.Length - layout.FooterLength;
        var footer = ReadFooter(tail.AsSpan(tail.Length - layout.FooterLength), footerAt, layout);
        if (footer.Encrypted)
            throw Unsupported(footer, "索引使用 AES 加密，需要合法密钥与解密支持。");
        if (footer.Frozen)
            throw Unsupported(footer, "Frozen 内存映射索引布局尚未验证。");

        var reader = new Buffer(ReadIndexBuffer(input, footer.Index, token, "主索引"));
        string mount = NormalizeMount(reader.FString());
        int count = reader.Count(MaxEntries, "文件");
        var result = new List<NamedMember>(count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (layout.Version < 10)
        {
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                string name = reader.FString();
                AddMember(name, "", ReadEntry(reader, layout, token));
            }
            reader.Finish("主索引");
        }
        else
        {
            reader.Skip(8); // Path-hash seed affects lookup, while the named directory carries the actual paths.
            IndexRegion? pathHash = ReadSecondary(reader, footer, "PathHash");
            IndexRegion? directory = ReadSecondary(reader, footer, "完整目录");
            if (pathHash is { } hashes && directory is { } full &&
                hashes.Offset < full.End && full.Offset < hashes.End)
                throw Invalid(footer, "两个辅助索引的范围重叠。");
            if (directory == null)
                throw Unsupported(footer, "PathHash 索引没有可验证的完整文件名目录。");
            if (directory.Value.Length > MaxDirectoryBytes - footer.Index.Length)
                throw Invalid(footer, "主索引和完整目录超过读取预算。");

            var encoded = reader.Section(reader.Count(MaxDirectoryBytes, "编码条目字节"));
            int plainCount = reader.Count(count, "未编码条目");
            var plain = new Entry[plainCount];
            for (int i = 0; i < plain.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                plain[i] = ReadEntry(reader, layout, token);
            }
            reader.Finish("主索引");

            var named = new Buffer(ReadIndexBuffer(input, directory.Value, token, "完整目录"));
            int folders = named.Count(MaxEntries, "文件夹");
            int visited = 0;
            var locations = new HashSet<int>();
            var encodedRanges = new List<(int Start, int End)>();
            for (int i = 0; i < folders; i++)
            {
                token.ThrowIfCancellationRequested();
                string folder = named.FString().Replace('\\', '/');
                if (folder.StartsWith('/')) folder = folder[1..];
                if (folder.Length > 0)
                {
                    if (!folder.EndsWith('/')) throw Invalid(footer, "完整目录的文件夹名称缺少分隔符。");
                    folder = CatalogArchives.SafeName(folder[..^1]) + "/";
                }
                int files = named.Count(count - visited, "目录成员");
                visited += files;
                for (int j = 0; j < files; j++)
                {
                    token.ThrowIfCancellationRequested();
                    string name = named.FString();
                    int location = named.Int32();
                    if (location == int.MinValue) continue; // The engine's invalid location identifies a delete record.
                    if (!locations.Add(location)) throw Invalid(footer, "完整目录重复引用同一条目。");
                    Entry entry;
                    if (location < 0)
                    {
                        int row = -location - 1;
                        if (row >= plain.Length) throw Invalid(footer, "未编码条目的索引超出范围。");
                        entry = plain[row];
                    }
                    else
                    {
                        encoded.Seek(location);
                        entry = ReadEncodedEntry(encoded, layout, token);
                        encodedRanges.Add((location, encoded.Position));
                    }
                    AddMember(name, folder, entry);
                }
            }
            if (visited != count) throw Invalid(footer, "完整目录的文件数与主索引声明不符。");
            named.Finish("完整目录");
            int previous = 0;
            foreach (var interval in encodedRanges.OrderBy(range => range.Start))
            {
                if (interval.Start < previous) throw Invalid(footer, "编码条目的范围重叠。");
                previous = interval.End;
            }
        }
        return new(footer, result);

        void AddMember(string name, string folder, Entry entry)
        {
            if (layout.Version >= 6 && (entry.Flags & 2) != 0) return;
            string original = folder + name;
            string safeName = original;
            try
            {
                // Validate the member on its own before prepending the mount point.
                string relative = CatalogArchives.SafeName(name);
                safeName = CatalogArchives.SafeName(mount + folder + relative);
                if (!names.Add(safeName)) throw new InvalidDataException("重复条目路径。");
                if ((entry.Flags & 1) != 0) throw new InvalidDataException("成员使用 AES 加密，需要合法密钥与解密支持。");
                if (entry.Flags != 0) throw new InvalidDataException("未知条目标记。");
                string method = MethodFor(footer, entry.Compression);
                var blocks = PayloadBlocks(footer, entry);
                result.Add(new(safeName, original, entry, method, blocks, null));
            }
            catch (InvalidDataException error)
            {
                result.Add(new(safeName, original, entry, "", [], error.Message));
            }
        }
    }

    private static Layout? FindFooter(ReadOnlySpan<byte> tail)
    {
        // The two v8 layouts use the same serialized version and different method-table lengths.
        foreach (var layout in Layouts)
        {
            if (tail.Length < layout.FooterLength) continue;
            var magic = tail.Slice(tail.Length - layout.FooterLength + layout.PrefixLength, 8);
            if (BinaryPrimitives.ReadUInt32LittleEndian(magic) == PakMagic &&
                BinaryPrimitives.ReadInt32LittleEndian(magic[4..]) == layout.Version)
                return layout;
        }
        return null;
    }

    private static Footer ReadFooter(ReadOnlySpan<byte> bytes, long offset, Layout layout)
    {
        var core = bytes[layout.PrefixLength..];
        long indexAt = BinaryPrimitives.ReadInt64LittleEndian(core[8..]);
        long indexLength = BinaryPrimitives.ReadInt64LittleEndian(core[16..]);
        if (indexLength is < 8 or > MaxDirectoryBytes || !InRange(indexAt, indexLength, offset))
            throw new InvalidDataException($"Unreal PAK {layout.Label} 主索引范围无效或超出读取预算。");
        bool encrypted = false, frozen = false;
        if (layout.Version >= 4) encrypted = Flag(bytes[layout.PrefixLength - 1], "索引加密");
        if (layout.Version == 9) frozen = Flag(core[FixedFooterBytes], "Frozen");
        string[] methods = LegacyMethods;
        if (layout.MethodCount != 0)
        {
            methods = new string[layout.MethodCount];
            var names = bytes[^checked(layout.MethodCount * 32)..];
            for (int i = 0; i < methods.Length; i++)
            {
                var field = names.Slice(i * 32, 32);
                int end = field.IndexOf((byte)0);
                if (end >= 0) field = field[..end];
                foreach (byte value in field)
                    if (value is < 0x20 or > 0x7e)
                        throw new InvalidDataException($"Unreal PAK {layout.Label} 压缩方法名称无效。");
                methods[i] = Encoding.ASCII.GetString(field);
            }
        }
        return new(layout, offset, new(indexAt, (int)indexLength, core.Slice(24, 20).ToArray()),
            encrypted, frozen, methods);
    }

    private static IndexRegion? ReadSecondary(Buffer reader, Footer footer, string name)
    {
        if (!Flag(reader.UInt32(), name)) return null;
        long offset = reader.Int64(), size = reader.Int64();
        byte[] hash = reader.Bytes(20).ToArray();
        if (offset < footer.Index.End || size is < 4 or > MaxDirectoryBytes || !InRange(offset, size, footer.Offset))
            throw Invalid(footer, $"{name} 辅助索引范围无效或超过读取预算。");
        return new(offset, (int)size, hash);
    }

    private static byte[] ReadIndexBuffer(Stream input, IndexRegion region, CancellationToken token, string name)
    {
        byte[] bytes = ReadAt(input, region.Offset, region.Length, token);
        token.ThrowIfCancellationRequested();
        if (!SHA1.HashData(bytes).AsSpan().SequenceEqual(region.Hash))
            throw new InvalidDataException($"Unreal PAK {name} SHA-1 不符。");
        return bytes;
    }

    private static Entry ReadEntry(Buffer reader, Layout layout, CancellationToken token)
    {
        int beginning = reader.Position;
        long offset = reader.Int64(), stored = reader.Int64(), expanded = reader.Int64();
        uint compression = layout.ByteCompression ? reader.Byte() : reader.UInt32();
        if (layout.Version == 1) reader.Skip(8);
        byte[] hash = reader.Bytes(20).ToArray();
        var blocks = Array.Empty<Block>();
        if (layout.Version >= 3 && compression != 0)
        {
            int count = reader.Count(MaxCompressionBlocks, "压缩分块");
            reader.Require(16 * count);
            blocks = new Block[count];
            for (int i = 0; i < count; i++)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                blocks[i] = new(reader.Int64(), reader.Int64());
            }
        }
        byte flags = 0;
        uint blockSize = 0;
        if (layout.Version >= 3)
        {
            flags = reader.Byte();
            blockSize = reader.UInt32();
        }
        return new(offset, stored, expanded, compression, flags, blockSize, blocks, reader.Position - beginning, hash);
    }

    private static Entry ReadEncodedEntry(Buffer reader, Layout layout, CancellationToken token)
    {
        uint bits = reader.UInt32();
        uint compression = (bits >> 23) & 63;
        bool encrypted = (bits & (1 << 22)) != 0;
        int blockCount = (int)((bits >> 6) & 65535);
        uint sizeCode = bits & 63;
        uint blockSize = sizeCode == 63 ? reader.UInt32() : sizeCode << 11;
        long offset = (bits & (1u << 31)) != 0 ? reader.UInt32() : reader.Int64();
        long expanded = (bits & (1u << 30)) != 0 ? reader.UInt32() : reader.Int64();
        long stored = compression == 0 ? expanded : (bits & (1u << 29)) != 0 ? reader.UInt32() : reader.Int64();
        int headerLength = layout.MinimumEntryLength + (compression == 0 ? 0 : 4 + 16 * blockCount);
        if (compression == 0 && blockCount != 0)
            throw new InvalidDataException("Unreal PAK 未压缩编码条目声明了压缩分块。");
        var blocks = new Block[blockCount];
        long start = headerLength;
        if (blockCount == 1 && !encrypted)
        {
            blocks[0] = new(start, checked(start + stored));
        }
        else
        {
            reader.Require(4 * blockCount);
            for (int i = 0; i < blocks.Length; i++)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                long length = reader.UInt32();
                blocks[i] = new(start, start + length);
                start += encrypted ? (length + 15) & ~15L : length;
            }
        }
        return new(offset, stored, expanded, compression, encrypted ? (byte)1 : (byte)0, blockSize, blocks, headerLength, null);
    }

    private static Block[] PayloadBlocks(Footer footer, Entry entry)
    {
        if (!InRange(entry.Offset, entry.HeaderLength, footer.Index.Offset) || entry.Stored < 0 || entry.Expanded < 0)
            throw Invalid(footer, "条目头或载荷范围无效。");
        long payload = entry.Offset + entry.HeaderLength;
        if (entry.Compression == 0 || footer.Layout.Version < 3)
        {
            if (!InRange(payload, entry.Stored, footer.Index.Offset))
                throw Invalid(footer, "条目载荷范围超出索引前区域。");
            if (entry.Compression == 0 && entry.Stored != entry.Expanded)
                throw Invalid(footer, "直存条目的长度不一致。");
            if (entry.Compression != 0 && (entry.Stored == 0 || entry.Expanded == 0))
                throw Invalid(footer, "压缩条目的长度无效。");
            return entry.Compression == 0 ? [] : [new(payload, payload + entry.Stored)];
        }

        if (entry.BlockSize == 0 || entry.Expanded == 0 || entry.Blocks.Length == 0 ||
            (entry.Expanded - 1) / entry.BlockSize + 1 != entry.Blocks.Length)
            throw Invalid(footer, "压缩分块的数量与展开长度不符。");

        long relativeBase = footer.Layout.Version < 5 ? 0 : entry.Offset;
        long previousEnd = payload, total = 0;
        var blocks = new Block[entry.Blocks.Length];
        for (int i = 0; i < blocks.Length; i++)
        {
            var block = entry.Blocks[i];
            if (block.Start < 0 || block.End <= block.Start || block.End > footer.Index.Offset - relativeBase)
                throw Invalid(footer, "压缩分块范围越界。");
            long start = relativeBase + block.Start, end = relativeBase + block.End;
            if (start < previousEnd || end - start > entry.Stored - total)
                throw Invalid(footer, "压缩分块范围重叠或超出条目大小。");
            blocks[i] = new(start, end);
            previousEnd = end;
            total += end - start;
        }
        if (total != entry.Stored) throw Invalid(footer, "压缩分块与条目声明的存储长度不符。");
        return blocks;
    }

    private static void VerifyPayloadHeader(Stream input, Footer footer, Entry entry, CancellationToken token)
    {
        var bytes = new Buffer(ReadAt(input, entry.Offset, entry.HeaderLength, token));
        var local = ReadEntry(bytes, footer.Layout, token);
        bytes.Finish("载荷头");
        if ((local.Offset != 0 && local.Offset != entry.Offset) || local.Stored != entry.Stored ||
            local.Expanded != entry.Expanded || local.Flags != entry.Flags || local.Compression != entry.Compression ||
            (entry.Compression != 0 && local.BlockSize != entry.BlockSize) ||
            !local.Blocks.AsSpan().SequenceEqual(entry.Blocks) ||
            (entry.Hash is { } hash && !local.Hash.AsSpan().SequenceEqual(hash)))
            throw Invalid(footer, "载荷头与索引元数据不一致。");
    }

    private static byte[] Decode(Stream input, NamedMember member, CancellationToken token)
    {
        var entry = member.Entry;
        byte[] result = new byte[(int)entry.Expanded];
        int done = 0;
        foreach (var block in member.Payloads)
        {
            token.ThrowIfCancellationRequested();
            int expected = (int)Math.Min(result.Length - done, entry.BlockSize == 0 ? result.Length : entry.BlockSize);
            byte[] bytes = ReadAt(input, block.Start, checked((int)(block.End - block.Start)), token);
            bool gzip = member.Method == "Gzip";
            try
            {
                if (bytes.Length < (gzip ? 18 : 6)) throw new InvalidDataException("压缩流过短。");
                using var bounded = new MemoryStream(bytes, writable: false);
                using Stream codec = gzip
                    ? new GZipStream(bounded, CompressionMode.Decompress)
                    : new ZLibStream(bounded, CompressionMode.Decompress);
                int written = 0;
                while (written < expected)
                {
                    token.ThrowIfCancellationRequested();
                    int read = codec.Read(result.AsSpan(done + written, Math.Min(64 * 1024, expected - written)));
                    if (read == 0) throw new InvalidDataException("展开长度不足。");
                    written += read;
                }
                if (codec.ReadByte() >= 0) throw new InvalidDataException("超出声明的展开长度。");
                var plain = result.AsSpan(done, expected);
                bool valid = gzip
                    ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4)) == (uint)expected &&
                        BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 8)) == CatalogArchives.Crc32(plain, 0)
                    : BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(bytes.Length - 4)) == MappedPayload.Adler(plain);
                if (!valid) throw new InvalidDataException("压缩块校验和或长度无效。");
            }
            catch (InvalidDataException error)
            {
                throw new InvalidDataException($"Unreal PAK {(gzip ? "gzip" : "zlib")} 压缩块无效：{error.Message}", error);
            }
            done += expected;
        }
        return result;
    }

    private static string MethodFor(Footer footer, uint compression)
    {
        if (compression == 0) return "Store";
        string method = compression <= (uint)footer.Methods.Length ? footer.Methods[compression - 1] : "";
        if (method.Equals("Zlib", StringComparison.OrdinalIgnoreCase)) return "Zlib";
        if (method.Equals("Gzip", StringComparison.OrdinalIgnoreCase)) return "Gzip";
        if (method.Equals("Oodle", StringComparison.OrdinalIgnoreCase))
            throw Invalid(footer, "Oodle 压缩需要独立解码器。");
        throw Invalid(footer, method.Length == 0
            ? $"未知压缩方法槽位 {compression}。"
            : $"暂不支持压缩方法 {method}。");
    }

    private static AssetPackage ReadAsset(Stream input, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var prefix = new Buffer(ReadAt(input, 0, (int)Math.Min(input.Length, 28), token));
        uint magic = prefix.UInt32();
        if (magic == SwappedAssetMagic) throw new NotSupportedException("Unreal 大端字节序 .uasset 暂未验证。");
        if (magic != AssetMagic) throw new InvalidDataException("不是 Unreal .uasset 包头。");

        int legacyVersion = prefix.Int32();
        if (legacyVersion is not (-6 or -7 or -8))
            throw new NotSupportedException($"Unreal .uasset legacy {legacyVersion} 摘要布局暂未验证。");
        int version3 = prefix.Int32(), version4 = prefix.Int32();
        int version5 = legacyVersion <= -8 ? prefix.Int32() : 0;
        int licenseeVersion = prefix.Int32();
        if (version3 < 0 || version4 < 0 || version5 < 0 || licenseeVersion < 0)
            throw new InvalidDataException("Unreal .uasset 的版本字段无效。");
        // UE5's PackageSavedHash layout moves HeaderSize before CustomVersions.
        if (version5 >= 1016) throw new NotSupportedException("Unreal .uasset PackageSavedHash 摘要布局暂未验证。");
        int customVersions = prefix.Count(4096, "自定义版本");
        long headerAt = prefix.Position + 20L * customVersions;
        byte[] summary = ReadAt(input, headerAt, 8, token);
        int headerBytes = BinaryPrimitives.ReadInt32LittleEndian(summary);
        int textBytes = Buffer.FStringByteLength(BinaryPrimitives.ReadInt32LittleEndian(summary.AsSpan(4)));
        long summaryEnd = headerAt + 20 + textBytes;
        if (headerBytes < summaryEnd || headerBytes > input.Length)
            throw new InvalidDataException("Unreal .uasset 摘要范围无效。");
        var buffer = new Buffer(ReadAt(input, headerAt + 4, 16 + textBytes, token));
        string packageName = buffer.FString();
        uint packageFlags = buffer.UInt32();
        int nameCount = buffer.Count(MaxEntries, "名称表");
        int nameOffset = buffer.Int32();
        if (nameOffset < 0 || nameOffset > headerBytes ||
            (nameCount != 0 && (nameOffset < summaryEnd || nameCount > (headerBytes - nameOffset) / 4)))
            throw new InvalidDataException("Unreal .uasset 摘要或名称表范围无效。");

        string? exportPath = null, exportIssue = null;
        long exportBytes = 0;
        string? parent = Path.GetDirectoryName(path);
        if (headerBytes == input.Length && parent != null)
        {
            string sibling = Path.ChangeExtension(path, ".uexp");
            if (File.Exists(sibling))
            {
                try
                {
                    sibling = SafeFiles.CheckProjectPath(parent, sibling);
                    long length = new FileInfo(sibling).Length;
                    if (length <= 0 || length > LocalArchiveReadBudget.MaxEntryBytes)
                        throw new InvalidDataException("Unreal .uexp 长度无效或超出配对载荷读取预算。");
                    exportPath = sibling;
                    exportBytes = length;
                }
                catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    exportIssue = error.Message;
                }
            }
        }
        return new(legacyVersion, version3, version4, version5, licenseeVersion, customVersions,
            headerBytes, packageName, packageFlags, nameCount, nameOffset, exportPath, exportBytes, exportIssue);
    }

    private static string NormalizeMount(string mount)
    {
        mount = mount.Replace('\\', '/');
        // UnrealPak serializes mount points relative to its virtual root.
        for (int i = 0; i < 3 && mount.StartsWith("../", StringComparison.Ordinal); i++)
            mount = mount[3..];
        if (mount is "" or "/") return "";
        if (mount.EndsWith('/')) mount = mount[..^1];
        return CatalogArchives.SafeName(mount) + "/";
    }

    private static bool Flag(uint value, string name) => value switch
    {
        0 => false,
        1 => true,
        _ => throw new InvalidDataException($"Unreal PAK {name} 标记无效。")
    };

    private static bool InRange(long offset, long length, long limit) =>
        offset >= 0 && length >= 0 && offset <= limit && length <= limit - offset;

    private static byte[] ReadAt(Stream input, long offset, int length, CancellationToken token)
    {
        if (!InRange(offset, length, input.Length)) throw new InvalidDataException("Unreal 数据范围越界。");
        byte[] buffer = new byte[length];
        input.Position = offset;
        for (int read = 0; read < length;)
        {
            token.ThrowIfCancellationRequested();
            int count = Math.Min(length - read, 64 * 1024);
            input.ReadExactly(buffer.AsSpan(read, count));
            read += count;
        }
        return buffer;
    }

    private static InvalidDataException Invalid(Footer footer, string message) =>
        new($"Unreal PAK {footer.Layout.Label} {message}");

    private static NotSupportedException Unsupported(Footer footer, string message) =>
        new($"Unreal PAK {footer.Layout.Label} {message}");

    private sealed record AssetPackage(int LegacyVersion, int FileVersionUE3, int FileVersionUE4, int FileVersionUE5,
        int LicenseeVersion, int CustomVersionCount, int HeaderBytes, string PackageName, uint PackageFlags,
        int NameCount, int NameOffset, string? ExportPath, long ExportBytes, string? ExportIssue);
    private sealed record Layout(int Version, int MethodCount = 0, bool ByteCompression = false)
    {
        public int PrefixLength => (Version >= 7 ? 16 : 0) + (Version >= 4 ? 1 : 0);
        public int FooterLength => PrefixLength + FixedFooterBytes + 32 * MethodCount + (Version == 9 ? 1 : 0);
        public int MinimumEntryLength => 24 + (ByteCompression ? 1 : 4) + (Version == 1 ? 8 : 0) + 20 + (Version >= 3 ? 5 : 0);
        public string Label => Version == 8 ? (ByteCompression ? "v8A" : "v8B") : $"v{Version}";
        public string IndexName => Version >= 10 ? "完整目录索引" : "传统文件名索引";
    }
    private static readonly Layout[] Layouts =
    [
        new(11, 5), new(10, 5), new(9, 5), new(8, 5), new(8, 4, true),
        new(7), new(6), new(5), new(4), new(3), new(2), new(1)
    ];

    private readonly record struct IndexRegion(long Offset, int Length, byte[] Hash)
    {
        public long End => Offset + Length;
    }
    private readonly record struct Block(long Start, long End);
    private sealed record Entry(long Offset, long Stored, long Expanded, uint Compression, byte Flags,
        uint BlockSize, Block[] Blocks, int HeaderLength, byte[]? Hash);
    private sealed record Footer(Layout Layout, long Offset, IndexRegion Index, bool Encrypted, bool Frozen, string[] Methods);
    private sealed record NamedMember(string Name, string OriginalName, Entry Entry, string Method, Block[] Payloads, string? Failure);
    private sealed record PakDirectory(Footer Footer, List<NamedMember> Members);

    private sealed class Buffer(ReadOnlyMemory<byte> storage)
    {
        public int Position { get; private set; }
        public void Require(int length)
        {
            if (length < 0 || length > storage.Length - Position) throw new InvalidDataException("Unreal 索引或包头截断。");
        }

        public ReadOnlySpan<byte> Bytes(int length)
        {
            Require(length);
            var result = storage.Span.Slice(Position, length);
            Position += length;
            return result;
        }

        public void Skip(int length)
        {
            Require(length);
            Position += length;
        }

        public void Seek(int position)
        {
            if (position < 0 || position >= storage.Length)
                throw new InvalidDataException("Unreal PAK 编码条目位移超出范围。");
            Position = position;
        }

        public Buffer Section(int length)
        {
            Require(length);
            var slice = storage.Slice(Position, length);
            Position += length;
            return new(slice);
        }

        public void Finish(string name)
        {
            if (Position != storage.Length) throw new InvalidDataException($"Unreal PAK {name} 长度与声明不符。");
        }

        public byte Byte() => Bytes(1)[0];
        public int Int32() => BinaryPrimitives.ReadInt32LittleEndian(Bytes(4));
        public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Bytes(4));
        public long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Bytes(8));

        public int Count(int max, string field)
        {
            int count = Int32();
            if (count < 0 || count > max) throw new InvalidDataException($"Unreal {field}数量超出范围。");
            return count;
        }

        public string FString()
        {
            int count = Int32();
            if (count == 0) return "";
            var field = Bytes(FStringByteLength(count));
            try
            {
                if (count > 0)
                {
                    if (field[^1] != 0 || field[..^1].Contains((byte)0))
                        throw new InvalidDataException("Unreal 字符串缺少终止符或内含 NUL。");
                    return Utf8.GetString(field[..^1]);
                }
                string value = Utf16.GetString(field[..^2]);
                if (field[^1] != 0 || field[^2] != 0 || value.Contains('\0'))
                    throw new InvalidDataException("Unreal UTF-16 字符串缺少终止符或内含 NUL。");
                return value;
            }
            catch (DecoderFallbackException error)
            {
                throw new InvalidDataException("Unreal 字符串编码无效。", error);
            }
        }

        public static int FStringByteLength(int count)
        {
            if (count is < -1025 or > 4097) throw new InvalidDataException("Unreal 字符串长度超出读取预算。");
            return count < 0 ? -2 * count : count;
        }
    }
}
