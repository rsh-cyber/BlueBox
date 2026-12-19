using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace BlueBox.Core;

internal static class ClickteamFormats
{
    private const int MaxChunk = 64 * 1024 * 1024;
    private const int MaxText = 1024 * 1024;
    private const int Images = 0x6666, Sounds = 0x6668, Music = 0x6669;
    private sealed record Chunk(int Id, int Mode, long Offset, int Length);
    private sealed record Layout(string Version, int Build, bool Unicode, Chunk[] Chunks);

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head)
    {
        if (file.Extension == ".ccn" && HasMarker(head)) return "CCN";
        if (file.Extension != ".exe" || !head.AsSpan().StartsWith("MZ"u8)) return null;
        var exe = scan.Executables.FirstOrDefault(item => item.Path == file.Path);
        return exe is { ValidPe: true, OverlayBytes: >= 16 } && HasMarker(scan.Read(file, exe.OverlayOffset, 4))
            ? "CCN" : null;
    }

    internal static (int Count, string Detail) Inspect(Stream input, string path, string tag, CancellationToken token)
    {
        Layout layout = Directory(input, path, token);
        int count = 0;
        int locked = 0;
        int unknown = 0;
        Span<byte> bankCount = stackalloc byte[4];
        foreach (var chunk in layout.Chunks)
        {
            if (chunk.Mode is 2 or 3) { locked++; continue; }
            if (!Supported(chunk.Id) || chunk.Mode > 1) { unknown++; continue; }
            if (chunk.Mode == 1 || TextName(chunk.Id) != null) { count++; continue; }
            ArchiveMedia.Read(input, chunk.Offset, chunk.Offset + chunk.Length, bankCount, "CCN 资源库计数");
            count = checked(count + BankCount(bankCount));
        }
        if (count == 0 && locked > 0) throw new NotSupportedException("Clickteam Fusion 已识别的资源块采用加密模式 2/3。");
        if (count == 0) throw new NotSupportedException("Clickteam Fusion 缺少受支持的文本、图像或音频块。");
        return (count, $"Clickteam Fusion {layout.Version} / Build {layout.Build}，{count} 个待验资源或压缩块，{locked} 个加密块，{unknown} 个其他块。");
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string, string, string>? reject)
    {
        using var source = File.OpenRead(path);
        Layout layout = Directory(source, path, token);
        int index = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Chunk chunk in layout.Chunks)
        {
            token.ThrowIfCancellationRequested();
            string label = $"chunk-0x{chunk.Id:X4}@0x{chunk.Offset:X}";
            if (chunk.Mode is 2 or 3)
            {
                reject?.Invoke(path, label, "Clickteam Fusion 资源块加密，需要授权的明文资源。");
                continue;
            }
            if (!Supported(chunk.Id) || chunk.Mode > 1) continue;
            byte[] data;
            try
            {
                data = new byte[chunk.Length];
                ArchiveMedia.Read(source, chunk.Offset, chunk.Offset + chunk.Length, data, "CCN 资源块");
                if (chunk.Mode == 1) data = InflateFramed(data, TextName(chunk.Id) != null ? MaxText : MaxChunk, token);
            }
            catch (Exception error) when (error is IOException or InvalidDataException)
            {
                reject?.Invoke(path, label, error.Message);
                continue;
            }

            if (TextName(chunk.Id) is string textName)
            {
                byte[]? text = null;
                try
                {
                    if (data.Length > MaxText) throw new InvalidDataException("Clickteam Fusion 文本块超出预算。");
                    text = Encoding.UTF8.GetBytes(ReadText(data, layout.Unicode));
                }
                catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
                { reject?.Invoke(path, textName, error.Message); }
                if (text is { Length: > 0 } && names.Add(textName))
                    yield return Row(textName, text, chunk, index++);
                continue;
            }

            using var stream = new MemoryStream(data, writable: false);
            using var reader = new BinaryReader(stream);
            int count = BankCount(data);
            stream.Position = 4;
            for (int member = 0; member < count; member++)
            {
                token.ThrowIfCancellationRequested();
                var (name, bytes, boundaryKnown) = ReadMember(reader, layout, chunk.Id, member, token,
                    (memberName, error) => reject?.Invoke(path, memberName, error));
                if (name != null && bytes != null)
                {
                    if (names.Add(name)) yield return Row(name, bytes, chunk, index++);
                    else reject?.Invoke(path, name, "Clickteam Fusion 资源条目重复。");
                }
                if (!boundaryKnown) break;
            }
        }

        ResourceSlice Row(string name, byte[] bytes, Chunk chunk, int entryIndex) =>
            new(path, name, chunk.Offset, chunk.Length, bytes, tag) { OriginalName = name, ArchiveIndex = entryIndex };
    }

    private static (string? Name, byte[]? Bytes, bool BoundaryKnown) ReadMember(BinaryReader reader, Layout layout,
        int kind, int index, CancellationToken token, Action<string, string> reject)
    {
        bool boundaryKnown = false;
        string name = $"{kind:X4}-{index}";
        try
        {
            bool minusOne = layout.Build >= (kind == Images ? 284 : 280);
            uint handle = reader.ReadUInt32();
            if (minusOne && handle == 0) throw new InvalidDataException("Clickteam Fusion 资源句柄无效。");
            if (minusOne) handle--;
            if (kind == Images)
            {
                name = $"Images/img_{handle:D5}.png";
                int expandedSize = reader.ReadInt32();
                byte[] packed = Take(reader, reader.ReadInt32());
                boundaryKnown = true;
                return (name, Image(Inflate(packed, expandedSize, MaxChunk, token), token), true);
            }

            string folder = kind == Sounds ? "Sounds" : "Music";
            name = $"{folder}/{handle:D5}";
            byte[] data;
            int units;
            if (kind == Sounds)
            {
                reader.ReadUInt32(); // checksum
                reader.ReadUInt32(); // references
                int expanded = reader.ReadInt32();
                uint flags = reader.ReadUInt32();
                reader.ReadUInt32(); // frequency
                units = reader.ReadInt32();
                bool compressed = (flags & 0x20) == 0;
                data = Take(reader, compressed ? reader.ReadInt32() : expanded);
                boundaryKnown = true;
                if (compressed) data = Inflate(data, expanded, MaxChunk, token);
            }
            else
            {
                int expanded = reader.ReadInt32();
                byte[] packed = Take(reader, reader.ReadInt32());
                boundaryKnown = true;
                data = Inflate(packed, expanded, MaxChunk, token);
                if (data.Length < 24) throw new InvalidDataException("CCN 音乐头截断。");
                units = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(20));
                data = data[24..];
            }
            if (units < 0 || units > 240 || units * 2 >= data.Length)
                throw new InvalidDataException("Clickteam Fusion 音频名称长度无效。");
            string title = ReadText(data.AsSpan(0, units * 2), unicode: true);
            if (title.Length != 0)
            {
                if (title.Contains('/') || title.Contains('\\')) throw new InvalidDataException("CCN 音频条目路径不安全。");
                name = CatalogArchives.SafeName(folder + "/" + title);
            }
            byte[] payload = data[(units * 2)..];
            return (name + AudioExtension(payload, token), payload, true);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException or DecoderFallbackException)
        {
            reject(name, error.Message);
            return (null, null, boundaryKnown);
        }
    }

    private static Layout Directory(Stream input, string path, CancellationToken token)
    {
        long offset = 0;
        if (Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
        {
            var pe = PeImageLayout.Inspect(input);
            if (!pe.HasValidHeader || pe.RawSectionEnd <= 0) throw new InvalidDataException("Clickteam Fusion 所需 PE 布局无效。");
            offset = pe.RawSectionEnd;
        }
        Span<byte> header = stackalloc byte[16];
        ArchiveMedia.Read(input, offset, input.Length, header, "CCN 文件头");
        if (!HasMarker(header)) throw new InvalidDataException("Clickteam Fusion CCN 标识无效。");
        int runtime = BinaryPrimitives.ReadUInt16LittleEndian(header[4..]);
        int build = BinaryPrimitives.ReadInt32LittleEndian(header[12..]);
        int product = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        if (runtime == 769 || header.StartsWith("CRUF"u8))
            throw new NotSupportedException("Clickteam Fusion MMF 1.5 / CRUF 布局尚未验证。");
        if (runtime <= 0 || build <= 0 || product < 0) throw new InvalidDataException("Clickteam Fusion 版本字段无效。");
        string version = build >= 280 ? "2.5" : product == 1 ? "2.1" : "2.0";
        bool unicode = header.StartsWith("PAMU"u8);
        var chunks = new List<Chunk>();
        for (long pos = offset + 16; chunks.Count < 4096;)
        {
            token.ThrowIfCancellationRequested();
            if (pos > input.Length - 8) throw new InvalidDataException("CCN 分块或终止标记截断。");
            ArchiveMedia.Read(input, pos, input.Length, header[..8], "CCN 分块头");
            int id = BinaryPrimitives.ReadUInt16LittleEndian(header);
            int mode = BinaryPrimitives.ReadUInt16LittleEndian(header[2..]);
            int length = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            long start = pos + 8;
            if (length < 0 || length > input.Length - start)
                throw new InvalidDataException($"CCN 分块 0x{id:X4} 的长度越界或已截断。");
            if (id == 0x7f7f)
            {
                if (mode != 0 || length != 0) throw new InvalidDataException("CCN 终止标记字段无效。");
                return new(version, build, unicode, chunks.ToArray());
            }
            if (Supported(id) && mode <= 1 && length > MaxChunk)
                throw new InvalidDataException($"CCN 分块 0x{id:X4} 超出内存预算。");
            chunks.Add(new(id, mode, start, length));
            pos = start + length;
        }
        throw new InvalidDataException("CCN 分块个数超出预算。");
    }

    private static bool HasMarker(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith("PAME"u8) || bytes.StartsWith("PAMU"u8) || bytes.StartsWith("CRUF"u8);

    private static bool Supported(int id) => id is Images or Sounds or Music || TextName(id) != null;

    private static string? TextName(int id) => id switch
    {
        0x2224 => "AppName.txt", 0x2225 => "Author.txt", 0x2230 => "HelpFile.txt",
        0x223a => "About.txt", 0x223b => "Copyright.txt", _ => null
    };

    private static string ReadText(ReadOnlySpan<byte> text, bool unicode)
    {
        if (!unicode) return DataJson.Japanese.GetString(text).Split('\0', 2)[0];
        if (text.Length % 2 != 0) throw new InvalidDataException("CCN UTF-16 文本截断。");
        return new UnicodeEncoding(false, false, true).GetString(text).Split('\0', 2)[0];
    }

    private static int BankCount(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) throw new InvalidDataException("CCN 资源库计数截断。");
        int count = BinaryPrimitives.ReadInt32LittleEndian(data);
        return count is >= 0 and <= 20000 ? count : throw new InvalidDataException("CCN 资源库计数无效。");
    }

    private static byte[] Take(BinaryReader reader, int length)
    {
        if (length <= 0 || length > MaxChunk || length > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("CCN 资源条目长度越界或已截断。");
        return reader.ReadBytes(length);
    }

    private static byte[] InflateFramed(byte[] data, int limit, CancellationToken token)
    {
        if (data.Length >= 14 && BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4)) == data.Length - 8)
            return Inflate(data[8..], BinaryPrimitives.ReadInt32LittleEndian(data), limit, token);
        return Inflate(data, null, limit, token);
    }

    private static byte[] Inflate(byte[] data, int? expected, int limit, CancellationToken token)
    {
        if (data.Length < 6 || expected is <= 0 || expected > limit)
            throw new InvalidDataException("CCN zlib 长度无效。");
        using var input = new MemoryStream(data, writable: false);
        using var deflate = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        byte[] buffer = new byte[65536];
        for (int read; (read = deflate.Read(buffer)) != 0;)
        {
            token.ThrowIfCancellationRequested();
            if (read > (expected ?? limit) - output.Length) throw new InvalidDataException("CCN zlib 解压超出预算。");
            output.Write(buffer, 0, read);
        }
        byte[] bytes = output.ToArray();
        if ((expected.HasValue && bytes.Length != expected) ||
            MappedPayload.Adler(bytes) != BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(data.Length - 4)))
            throw new InvalidDataException("CCN zlib 长度或 Adler32 校验失败。");
        return bytes;
    }

    private static byte[] Image(byte[] entry, CancellationToken token)
    {
        if (entry.Length < 32) throw new InvalidDataException("CCN 图像头截断。");
        int size = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(8));
        int width = BinaryPrimitives.ReadInt16LittleEndian(entry.AsSpan(12));
        int height = BinaryPrimitives.ReadInt16LittleEndian(entry.AsSpan(14));
        ArchiveMedia.CheckImageDimensions(unchecked((uint)width), unchecked((uint)height), "CCN");
        if (entry[16] != 8 || (entry[17] & ~0x20) != 0)
            throw new NotSupportedException($"CCN 图像模式 {entry[16]} / 标志 0x{entry[17]:X2} 尚未验证。");
        if (size != (long)width * height * 4 || size != entry.Length - 32)
            throw new InvalidDataException("CCN RGBA 像素长度不符。");
        byte[] pixels = entry[32..];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        }
        return PgdPng.Encode(new PgdRaster { Width = width, Height = height, Bgra = pixels }, token);
    }

    private static string AudioExtension(byte[] payload, CancellationToken token)
    {
        using var stream = new MemoryStream(payload, writable: false);
        if (payload.AsSpan().StartsWith("OggS"u8))
        {
            ArchiveMedia.VerifyOgg(stream, 0, payload.Length, token);
            return ".ogg";
        }
        if (AudioProof.CompletePcm(stream, token)) return ".wav";
        if (MpegAudioFrames.Valid(payload, token)) return ".mp3";
        throw new InvalidDataException("Clickteam Fusion 音频载荷未通过 WAV、Ogg 或 MP3 数据校验。");
    }
}
