using System.Buffers;
using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal static class GodotFormats
{
    internal const string PckTag = "GODOT-PCK";
    internal const string StexTag = "GODOT-STEX";
    internal const string CtexTag = "GODOT-CTEX";
    internal const string OggTag = "GODOT-OGG";

    private const int MaxEntries = 200000;
    private const int MaxDirectoryBytes = 64 * 1024 * 1024;
    private const int MaxNameBytes = 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private sealed record Entry(string Name, long Offset, long Size, byte[] Md5, uint Flags);
    private sealed record Pack(uint Version, bool Embedded, Entry[] Entries);
    private readonly record struct Body(long Offset, long Length, string Extension, int Width = 0, int Height = 0);

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head)
    {
        string? tag = Signature(head, Path.GetExtension(file.Path));
        if (tag != null) return tag;
        if (head.AsSpan().StartsWith("MZ"u8) && file.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
            file.Length >= 12 && scan.Read(file, file.Length - 4, 4).AsSpan().SequenceEqual("GDPC"u8))
            return PckTag;
        return null;
    }

    private static string? Signature(ReadOnlySpan<byte> header, string extension)
    {
        if (header.StartsWith("GDPC"u8)) return PckTag;
        if (header.StartsWith("GDST"u8)) return StexTag;
        if (header.StartsWith("GST2"u8)) return CtexTag;
        if ((header.StartsWith("RSRC"u8) || header.StartsWith("RSCC"u8)) && IsOggExtension(extension)) return OggTag;
        return null;
    }

    private static bool IsOggExtension(string extension) =>
        extension.Equals(".oggstr", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".oggvorbisstr", StringComparison.OrdinalIgnoreCase);

    internal static (int Count, string? Detail) InspectDetail(Stream input, string path, string tag, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (tag == PckTag)
        {
            Pack pack = ReadPack(input, token);
            string location = pack.Embedded ? "PE 尾部" : "独立包";
            int protectedCount = pack.Entries.Count(entry => (entry.Flags & 1) != 0);
            string locked = protectedCount == 0 ? "" : $"，其中 {protectedCount:N0} 个加密成员";
            return (pack.Entries.Length, $"Godot PCK v{pack.Version} {location}目录已核对，共 {pack.Entries.Length:N0} 个成员{locked}。");
        }
        var bodies = ReadBodies(input, 0, input.Length, tag, token, verify: false);
        Body first = bodies[0];
        string detail = tag == OggTag ? "Godot 3 RSRC AudioStreamOGGVorbis 字节数组已定位。" :
            $"{tag} {first.Width}×{first.Height} {first.Extension[1..].ToUpperInvariant()}，共 {bodies.Count} 层 mipmap。";
        return (bodies.Count, detail);
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string, string, string>? reject)
    {
        using var input = File.OpenRead(path);
        if (tag != PckTag)
        {
            string name = Path.GetFileName(path);
            List<Body>? bodies = TryBodies(input, path, name, 0, input.Length, tag, token, reject);
            if (bodies != null)
                foreach (var slice in Slices(path, name, tag, bodies, null, tag)) yield return slice;
            yield break;
        }

        Pack pack = ReadPack(input, token);
        string layout = $"Godot PCK v{pack.Version}";
        for (int i = 0; i < pack.Entries.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Entry entry = pack.Entries[i];
            if (entry.Flags != 0)
            {
                string reason = (entry.Flags & 1) != 0 ? "加密成员需要原始项目密钥，无法读取。" :
                    $"不支持的 PCK 成员标记 0x{entry.Flags:X}。";
                reject?.Invoke(path, entry.Name, $"{layout} 条目 #{i}，偏移 0x{entry.Offset:X}。{reason}");
                continue;
            }

            if (!DigestMatches(input, entry, token))
            {
                reject?.Invoke(path, entry.Name, $"{layout} 条目 #{i} 在 0x{entry.Offset:X} 处 MD5 校验失败。");
                continue;
            }

            byte[] header = new byte[Math.Min(4, entry.Size)];
            ArchiveMedia.Read(input, entry.Offset, entry.Offset + entry.Size, header, "PCK 成员");
            string extension = Path.GetExtension(entry.Name);
            string? wrapper = Signature(header, extension);
            if (wrapper is StexTag or CtexTag or OggTag || IsOggExtension(extension) ||
                extension.Equals(".stex", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".ctex", StringComparison.OrdinalIgnoreCase))
            {
                wrapper = wrapper is StexTag or CtexTag or OggTag ? wrapper :
                    IsOggExtension(extension) ? OggTag :
                    extension.Equals(".stex", StringComparison.OrdinalIgnoreCase) ? StexTag : CtexTag;
                List<Body>? bodies = TryBodies(input, path, entry.Name, entry.Offset, entry.Size, wrapper, token, reject);
                if (bodies != null)
                    foreach (var slice in Slices(path, entry.Name, wrapper, bodies, i, layout)) yield return slice;
                continue;
            }

            yield return new(path, entry.Name, entry.Offset, entry.Size, Decoder: PckTag)
            {
                ArchiveIndex = i,
                ArchiveLayout = layout,
                OriginalName = entry.Name
            };
        }
    }

    private static IEnumerable<ResourceSlice> Slices(string path, string name, string decoder, List<Body> bodies,
        int? archiveIndex, string layout)
    {
        for (int i = 0; i < bodies.Count; i++)
        {
            Body body = bodies[i];
            string suffix = i == 0 ? body.Extension : $".mip{i}{body.Extension}";
            yield return new(path, Path.ChangeExtension(name, suffix), body.Offset, body.Length, Decoder: decoder)
            {
                ArchiveIndex = archiveIndex ?? i,
                ArchiveLayout = layout,
                OriginalName = name,
                W = body.Width,
                H = body.Height
            };
        }
    }

    private static List<Body>? TryBodies(Stream input, string path, string name, long offset, long length,
        string tag, CancellationToken token, Action<string, string, string>? reject)
    {
        try { return ReadBodies(input, offset, length, tag, token, verify: true); }
        catch (Exception error) when (reject != null && error is InvalidDataException or NotSupportedException)
        {
            reject(path, name, $"{tag} 偏移 0x{offset:X}。{error.Message}");
            return null;
        }
    }

    // PCK 3.5 and 4.3 export layouts. Embedded v1 saves absolute offsets.
    // Embedded v2 uses an absolute base or a base relative to the PCK signature, as indicated by bit 1.
    private static Pack ReadPack(Stream input, CancellationToken token)
    {
        var (origin, end) = LocatePack(input);
        using var reader = new BinaryReader(input, Utf8, leaveOpen: true);
        Span<byte> header = stackalloc byte[100];
        ArchiveMedia.Read(input, origin, end, header[..8], "Godot PCK 头");
        if (!header.StartsWith("GDPC"u8)) throw new InvalidDataException("Godot PCK 签名无效。");
        uint version = U32(header[4..]);
        if (version is not (1 or 2)) throw new NotSupportedException($"不支持 Godot PCK v{version} 目录。");
        int headerSize = version == 1 ? 88 : 100;
        ArchiveMedia.Read(input, origin, end, header[..headerSize], $"Godot PCK v{version} 头");
        uint flags = version == 1 ? 0 : U32(header[20..]);
        if ((flags & 1) != 0) throw new NotSupportedException($"Godot PCK v{version} 加密目录需要原始项目密钥。");
        if ((flags & ~3u) != 0) throw new NotSupportedException($"Godot PCK v{version} 目录标记 0x{flags:X} 未支持。");
        uint count = U32(header[(headerSize - 4)..]);
        int tail = version == 1 ? 32 : 36;
        long directoryStart = origin + headerSize;
        if (count > MaxEntries || count * (tail + 5L) > end - directoryStart)
            throw new InvalidDataException($"Godot PCK v{version} 目录条目数量超限或目录截断。");

        long baseOffset = version == 2 ? ToOffset(U64(header[24..]), (flags & 2) != 0 ? origin : 0, end, "PCK 文件基址") : 0;
        long directoryLimit = version == 2 ? baseOffset : end;
        if (directoryLimit < directoryStart) throw new InvalidDataException("PCK 文件基址落入封包头。");
        var entries = new Entry[count];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        byte[] nameBuffer = new byte[MaxNameBytes];
        for (int i = 0; i < entries.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            long at = input.Position;
            if (at - directoryStart > MaxDirectoryBytes) throw new InvalidDataException("Godot PCK 目录超过 64 MiB 预算。");
            if (at > directoryLimit - 4) throw new InvalidDataException($"PCK 条目 #{i} 名称长度截断。");
            uint nameLength = reader.ReadUInt32();
            if (nameLength is 0 or > MaxNameBytes || nameLength + tail > directoryLimit - input.Position)
                throw new InvalidDataException($"PCK 条目 #{i} 在 0x{at:X} 处名称或记录长度越界。");
            var nameBytes = nameBuffer.AsSpan(0, (int)nameLength);
            input.ReadExactly(nameBytes);
            string name;
            try
            {
                name = Utf8.GetString(nameBytes.TrimEnd((byte)0));
                if (name.StartsWith("res://", StringComparison.Ordinal)) name = name[6..];
                name = CatalogArchives.SafeName(name);
            }
            catch (Exception error) when (error is DecoderFallbackException or InvalidDataException or ArgumentException)
            {
                throw new InvalidDataException($"PCK 条目 #{i} 在 0x{at:X} 处名称无效。", error);
            }
            if (!names.Add(name)) throw new InvalidDataException($"PCK 条目 #{i} 名称重复。{name}");
            long offset = ToOffset(reader.ReadUInt64(), baseOffset, end, $"PCK 条目 #{i} 偏移");
            long size = ToOffset(reader.ReadUInt64(), 0, end - offset, $"PCK 条目 #{i} 长度");
            byte[] md5 = reader.ReadBytes(16);
            uint entryFlags = version == 1 ? 0 : reader.ReadUInt32();
            entries[i] = new(name, offset, size, md5, entryFlags);
        }

        long directoryEnd = version == 2 ? baseOffset : input.Position;
        long previousEnd = directoryEnd;
        foreach (var entry in entries.OrderBy(entry => entry.Offset).ThenBy(entry => entry.Size))
        {
            token.ThrowIfCancellationRequested();
            if (entry.Offset < directoryEnd || entry.Size > 0 && entry.Offset < previousEnd)
                throw new InvalidDataException($"PCK 条目 {entry.Name} 在 0x{entry.Offset:X} 处与目录或其他成员重叠。");
            if (entry.Size > 0) previousEnd = entry.Offset + entry.Size;
        }
        return new(version, origin != 0, entries);
    }

    private static (long Origin, long End) LocatePack(Stream input)
    {
        Span<byte> header = stackalloc byte[12];
        ArchiveMedia.Read(input, 0, input.Length, header[..4], "PCK 签名");
        if (header.StartsWith("GDPC"u8)) return (0, input.Length);
        if (!header.StartsWith("MZ"u8) || input.Length < 12)
            throw new InvalidDataException("PCK 签名无效。");
        long end = input.Length - 12;
        ArchiveMedia.Read(input, end, input.Length, header, "PE 尾部 PCK 定位表");
        if (!header[8..].SequenceEqual("GDPC"u8)) throw new InvalidDataException("PE 尾部 PCK 定位签名缺失。");
        ulong length = U64(header);
        if (length < 88 || length > (ulong)end) throw new InvalidDataException("PE 尾部 PCK 偏移或长度越界。");
        long origin = end - (long)length;
        if (!PeImageLayout.Inspect(input).HasValidHeader)
            throw new InvalidDataException("PCK 所在 PE 文件头无效。");
        input.Position = 0;
        try
        {
            using var pe = new PEReader(input, PEStreamOptions.LeaveOpen, (int)Math.Min(input.Length, int.MaxValue));
            var headers = pe.PEHeaders;
            if (headers.PEHeader is not { } optional || origin < (uint)optional.SizeOfHeaders)
                throw new InvalidDataException("PE 尾部 PCK 偏移落入 PE 头。");
            foreach (var section in headers.SectionHeaders)
            {
                long start = (uint)section.PointerToRawData;
                long stop = start + (uint)section.SizeOfRawData;
                if (start == stop) continue;
                if (section.Name == "pck" && start <= origin && stop >= end && stop <= input.Length) continue;
                if (stop > origin) throw new InvalidDataException($"PE 尾部 PCK 偏移与 {section.Name} 节相交。");
            }
        }
        catch (BadImageFormatException error)
        {
            throw new InvalidDataException("PCK 所在 PE 文件头无效。", error);
        }
        return (origin, end);
    }

    private static bool DigestMatches(Stream input, Entry entry, CancellationToken token)
    {
        if (entry.Md5.All(b => b == 0)) return true;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            input.Position = entry.Offset;
            long remaining = entry.Size;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int count = (int)Math.Min(remaining, buffer.Length);
                int read = input.Read(buffer, 0, count);
                if (read == 0) return false;
                hash.AppendData(buffer, 0, read);
                remaining -= read;
            }
            return hash.GetHashAndReset().AsSpan().SequenceEqual(entry.Md5);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static List<Body> ReadBodies(Stream input, long origin, long length, string tag, CancellationToken token,
        bool verify)
    {
        if (tag == OggTag)
        {
            Body body = ReadOggWrapper(input, origin, length, token);
            if (verify) ArchiveMedia.VerifyOgg(input, body.Offset, body.Length, token);
            else
            {
                using var audio = new ArchiveWindow(input, body.Offset, body.Length);
                if (!AudioProof.HasSupportedHeader(audio))
                    throw new InvalidDataException("Godot Ogg 载荷的 Vorbis 或 Opus 标识无效。");
            }
            return [body];
        }

        long end = origin + length;
        Span<byte> header = stackalloc byte[52];
        bool stex = tag == StexTag;
        int headerSize = stex ? 24 : 52;
        ArchiveMedia.Read(input, origin, end, header[..headerSize], tag);
        if (!header.StartsWith(stex ? "GDST"u8 : "GST2"u8))
            throw new InvalidDataException($"{tag} 纹理签名无效。");
        if (!stex && U32(header[4..]) > 1)
            throw new NotSupportedException($"CTEX 版本 {U32(header[4..])} 未支持。");
        uint width = U16(header[(stex ? 4 : 40)..]);
        uint height = U16(header[(stex ? 8 : 42)..]);
        ArchiveMedia.CheckImageDimensions(width, height, tag);
        uint format = U32(header[(stex ? 16 : 36)..]);
        bool png = stex ? (format & (1u << 20)) != 0 : format == 1;
        bool webp = stex ? (format & (1u << 21)) != 0 : format == 2;
        if (png == webp) throw new NotSupportedException($"{tag} 编码 0x{format:X} 未支持。当前可提取 PNG 和 WebP。");
        long levels = U32(header[(stex ? 20 : 44)..]) + (stex ? 0L : 1L);
        if (levels is < 1 or > 16) throw new InvalidDataException($"{tag} mipmap 数量超出范围。");
        long position = origin + headerSize;
        var bodies = new List<Body>((int)levels);
        for (int i = 0; i < levels; i++)
        {
            token.ThrowIfCancellationRequested();
            ArchiveMedia.Read(input, position, end, header[..4], $"{tag} mipmap #{i} 长度");
            long size = U32(header);
            position += 4;
            if (size > end - position || size > LegacyCompression.MaxOutput)
                throw new InvalidDataException($"{tag} mipmap #{i} 在 0x{position:X} 处长度越界。");
            if (png)
            {
                var image = ArchiveMedia.Png(input, position, position + size, token, verify);
                if (image.Length != size || image.Width != width || image.Height != height)
                    throw new InvalidDataException($"{tag} mipmap #{i} PNG 尺寸或长度不符。");
                bodies.Add(new(position, size, ".png", image.Width, image.Height));
            }
            else
            {
                Body image = Webp(input, position, size, token);
                if (image.Width != width || image.Height != height)
                    throw new InvalidDataException($"{tag} mipmap #{i} WebP 尺寸不符。");
                bodies.Add(image);
            }
            position += size;
            width = Math.Max(1, width / 2);
            height = Math.Max(1, height / 2);
        }
        if (position != end) throw new InvalidDataException($"{tag} 纹理存在未声明的尾部数据。");
        return bodies;
    }

    private static Body Webp(Stream input, long offset, long length, CancellationToken token)
    {
        long end = offset + length;
        Span<byte> header = stackalloc byte[4];
        ArchiveMedia.Read(input, offset, end, header, "WebP 签名");
        if (header.StartsWith("WEBP"u8)) offset += 4;
        using var payload = new ArchiveWindow(input, offset, end - offset);
        var info = WebpImages.ReadInfo(payload, token);
        if (info.Animated) throw new NotSupportedException("Godot 纹理中的动画 WebP 未支持。");
        return new(offset, end - offset, ".webp", info.Width, info.Height);
    }

    private static Body ReadOggWrapper(Stream input, long offset, long length, CancellationToken token)
    {
        long end = offset + length;
        Span<byte> header = stackalloc byte[24];
        ArchiveMedia.Read(input, offset, end, header[..4], "Godot Ogg 包装头");
        if (header.StartsWith("RSCC"u8)) throw new NotSupportedException("Godot Ogg 的 RSCC 压缩资源未支持。");
        if (!header.StartsWith("RSRC"u8)) throw new InvalidDataException("Godot Ogg 的 RSRC 签名无效。");
        ArchiveMedia.Read(input, end - 4, end, header[..4], "Godot Ogg 包装尾");
        if (!header.StartsWith("RSRC"u8)) throw new InvalidDataException("Godot Ogg 的 RSRC 结束标记无效。");

        // Godot 3 binary resources can store the Ogg stream in the main object's PoolByteArray data property.
        ArchiveMedia.Read(input, offset, end, header, "Godot Ogg RSRC 头");
        if (U32(header[4..]) != 0 || U32(header[8..]) != 0 || U32(header[12..]) != 3 ||
            U32(header[20..]) is < 1 or > 3)
            throw new NotSupportedException("Godot Ogg 仅支持小端 Godot 3 AudioStreamOGGVorbis 字节数组。");
        using var window = new ArchiveWindow(input, offset, length - 4);
        using var reader = new BinaryReader(window, Utf8);
        window.Position = 24;
        string rootType = ReadString(reader, window);
        if (rootType != "AudioStreamOGGVorbis") throw new NotSupportedException($"Godot Ogg 资源类型 {rootType} 未支持。");
        Skip(window, 64);
        int count = TableCount(reader, window, 4);
        var strings = new string[count];
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            strings[i] = ReadString(reader, window);
        }
        int externals = TableCount(reader, window, 8);
        for (int i = 0; i < externals; i++)
        {
            token.ThrowIfCancellationRequested();
            _ = ReadString(reader, window);
            _ = ReadString(reader, window);
        }
        int internals = TableCount(reader, window, 12);
        long first = -1, main = -1;
        for (int i = 0; i < internals; i++)
        {
            token.ThrowIfCancellationRequested();
            _ = ReadString(reader, window);
            long resource = ToOffset(Read64(reader, window), 0, window.Length, "RSRC 对象位置");
            if (resource <= main) throw new InvalidDataException("Godot Ogg 对象位置重叠。");
            if (i == 0) first = resource;
            main = resource;
        }
        if (first < window.Position) throw new InvalidDataException("Godot Ogg 主对象指针越界。");
        window.Position = main;
        if (ReadString(reader, window) != rootType) throw new InvalidDataException("Godot Ogg 主对象类型不符。");
        int properties = TableCount(reader, window, 8);
        Body? payload = null;
        for (int i = 0; i < properties; i++)
        {
            token.ThrowIfCancellationRequested();
            uint key = Read32(reader, window);
            string name = (key & 0x80000000) != 0 ? ReadString(reader, window, key & 0x7FFFFFFF) :
                key < strings.Length ? strings[key] : throw new InvalidDataException("Godot Ogg 属性名索引越界。");
            uint type = Read32(reader, window);
            if (type == 31)
            {
                uint size = Read32(reader, window);
                long data = window.Position;
                Skip(window, (size + 3L) & ~3L);
                if (name == "data")
                {
                    if (payload != null) throw new InvalidDataException("Godot Ogg 资源的 data 属性重复。");
                    payload = new(offset + data, size, ".ogg");
                }
                continue;
            }
            if (name == "data") throw new InvalidDataException("Godot Ogg 的 data 属性类型不是字节数组。");
            if (type == 5) _ = ReadString(reader, window);
            else Skip(window, type switch
            {
                1 => 0,
                2 or 3 or 4 => 4,
                40 or 41 => 8,
                _ => throw new NotSupportedException($"Godot Ogg 属性 {name} 使用未支持的 Variant 类型 {type}。")
            });
        }
        if (window.Position != window.Length) throw new InvalidDataException("Godot Ogg 主对象存在未声明的尾部。");
        return payload ?? throw new InvalidDataException("Godot Ogg 资源没有已验证的 data 字节数组。");
    }

    private static int TableCount(BinaryReader reader, Stream window, int minimumSize)
    {
        uint count = Read32(reader, window);
        if (count > 8192 || count * minimumSize > window.Length - window.Position)
            throw new InvalidDataException("Godot RSRC 表数量越界。");
        return (int)count;
    }

    private static string ReadString(BinaryReader reader, Stream window, uint? length = null)
    {
        uint size = length ?? Read32(reader, window);
        if (size > MaxNameBytes || size > window.Length - window.Position)
            throw new InvalidDataException("Godot RSRC 字符串长度越界。");
        byte[] bytes = reader.ReadBytes((int)size);
        try { return Utf8.GetString(bytes.AsSpan().TrimEnd((byte)0)); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("Godot RSRC 字符串不是有效 UTF-8。", error); }
    }

    private static uint Read32(BinaryReader reader, Stream window)
    {
        if (window.Position > window.Length - 4) throw new InvalidDataException("Godot RSRC 字段截断。");
        return reader.ReadUInt32();
    }

    private static ulong Read64(BinaryReader reader, Stream window)
    {
        if (window.Position > window.Length - 8) throw new InvalidDataException("Godot RSRC 字段截断。");
        return reader.ReadUInt64();
    }

    private static void Skip(Stream window, long bytes)
    {
        if (bytes > window.Length - window.Position) throw new InvalidDataException("Godot RSRC 字段截断。");
        window.Position += bytes;
    }

    private static long ToOffset(ulong value, long basis, long end, string field)
    {
        if (end < basis || value > (ulong)(end - basis)) throw new InvalidDataException($"{field}越界（0x{value:X}）。");
        return basis + (long)value;
    }

    private static ushort U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    private static ulong U64(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt64LittleEndian(bytes);
}
