using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static class GameMakerFormats
{
    internal const string WinTag = "GAMEMAKER-WIN";
    internal const string QoiTag = "GAMEMAKER-QOI";

    private const int MaxRecords = 200000;
    private const int MaxStringBytes = 8 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly record struct Chunk(string Name, long Start, long End);
    private readonly record struct Record(long Start, long End);
    private sealed record General(byte BytecodeVersion, uint GameId, string? FileName, string? Config, string? Name,
        string? DisplayName, uint Major, uint Minor, uint Release, uint Build, uint Width, uint Height, string[] Chunks);
    private sealed record StringRow(int Index, long Offset, string Text);
    private sealed record Graphic(string Name, long Offset, long Length, uint Width, uint Height, string Encoding,
        int Prefix = 0, int? Expanded = null, bool HasExactLength = true);
    private sealed record Sound(string Name, long Offset, long Length, string Encoding);
    private sealed record TexturePage(int Page, int X, int Y, int Width, int Height, int TargetX, int TargetY,
        int TargetWidth, int TargetHeight, int BoundingWidth, int BoundingHeight);
    private sealed record Background(int Index, string? Name, bool Transparent, bool Smooth, bool Preload, TexturePage? Texture);
    private sealed record Sprite(int Index, string? Name, uint Width, uint Height, int OriginX, int OriginY, TexturePage?[] Frames, string? Detail);
    private readonly record struct Color(byte R, byte G, byte B, byte A)
    {
        internal Color Add(int r, int g, int b, int a = 0) =>
            new(unchecked((byte)(R + r)), unchecked((byte)(G + g)), unchecked((byte)(B + b)), unchecked((byte)(A + a)));
    }

    private sealed record Directory(General General, StringRow[]? Strings, Graphic[] Textures, Sound[] Audio,
        Background[]? Backgrounds, Sprite[]? Sprites)
    {
        internal int Entries => 1 + (Strings != null ? 1 : 0) + Textures.Length + Audio.Length +
            (Backgrounds != null ? 1 : 0) + (Sprites != null ? 1 : 0);
    }

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head)
    {
        ReadOnlySpan<byte> prefix = head;
        if (prefix.StartsWith("FORM"u8) && prefix.Length >= 12 && prefix[8..].StartsWith("GEN8"u8)) return WinTag;
        if (prefix.StartsWith("fioq"u8) || prefix.StartsWith("2zoq"u8)) return QoiTag;
        return null;
    }

    internal static (int Count, string? Detail) InspectDetail(Stream input, string path, string tag, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (tag == WinTag)
        {
            Directory directory = ReadDirectory(input, token);
            General version = directory.General;
            string detail = $"GameMaker FORM，GEN8 {version.Major}.{version.Minor}.{version.Release}.{version.Build}，" +
                $"字节码 v{version.BytecodeVersion}，TXTR {directory.Textures.Length:N0} 项，AUDO {directory.Audio.Length:N0} 项。";
            return (directory.Entries, detail);
        }
        Graphic image = ReadQoiHeader(input, new(0, input.Length), Path.GetFileName(path), exact: true);
        return (1, $"GameMaker QOI {image.Encoding}，{image.Width}×{image.Height}。");
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string, string, string>? reject)
    {
        using var input = File.OpenRead(path);
        token.ThrowIfCancellationRequested();
        if (tag == QoiTag)
        {
            var entry = ReadQoiHeader(input, new(0, input.Length), Path.ChangeExtension(Path.GetFileName(path), ".png"), exact: true);
            ResourceSlice? slice = TryTexture(input, path, entry, 0, QoiTag, token, reject);
            if (slice != null) yield return slice;
            yield break;
        }

        Directory directory = ReadDirectory(input, token);
        General general = directory.General;
        string layout = $"GameMaker FORM {general.Major}.{general.Minor}.{general.Release}.{general.Build}";
        yield return Metadata(path, "GEN8", general, layout);
        if (directory.Strings != null) yield return Metadata(path, "STRG", directory.Strings, layout);
        if (directory.Backgrounds != null) yield return Metadata(path, "BGND", directory.Backgrounds, layout);
        if (directory.Sprites != null)
        {
            foreach (Sprite sprite in directory.Sprites)
            {
                token.ThrowIfCancellationRequested();
                if (sprite.Detail is { } detail) reject?.Invoke(path, $"SPRT/{sprite.Index:D5}", detail);
            }
            yield return Metadata(path, "SPRT", directory.Sprites, layout);
        }

        for (int i = 0; i < directory.Textures.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var slice = TryTexture(input, path, directory.Textures[i], i, layout, token, reject);
            if (slice != null) yield return slice;
        }
        for (int i = 0; i < directory.Audio.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            Sound audio = directory.Audio[i];
            try
            {
                switch (audio.Encoding)
                {
                    case "ogg":
                        ArchiveMedia.VerifyOgg(input, audio.Offset, audio.Length, token);
                        break;
                    case "wav":
                        using (var region = new ArchiveWindow(input, audio.Offset, audio.Length))
                        {
                            if (!AudioProof.HasSupportedHeader(region, out string? reason))
                                throw new InvalidDataException(reason ?? "WAVE 音频头无效。");
                        }
                        break;
                    default:
                        throw new InvalidDataException("AUDO 音频格式未支持。");
                }
            }
            catch (InvalidDataException error) when (reject != null)
            {
                reject(path, audio.Name, $"AUDO 条目 #{i}，偏移 0x{audio.Offset:X}。{error.Message}");
                continue;
            }
            yield return new(path, audio.Name, audio.Offset, audio.Length, Decoder: WinTag)
            {
                ArchiveIndex = i,
                ArchiveLayout = layout,
                ArchiveMember = "AUDO"
            };
        }
    }

    private static ResourceSlice Metadata<T>(string path, string chunk, T data, string layout)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(data, Json);
        return new(path, $"{chunk}.json", 0, bytes.Length, bytes, WinTag)
        {
            ArchiveLayout = layout,
            ArchiveMember = chunk
        };
    }

    // FORM offsets are absolute, including the references across STRG and TPAG.
    // See GARbro2 WinOpener and the embedded texture layouts in UndertaleModLib.
    private static Directory ReadDirectory(Stream input, CancellationToken token)
    {
        var chunks = ReadChunks(input, token);
        StringRow[]? strings = chunks.TryGetValue("STRG", out var strg) ? ReadStrings(input, strg, token) : null;
        var stringReferences = strings?.ToDictionary(row => row.Offset, row => row.Text) ?? [];
        var gen = chunks["GEN8"];
        Span<byte> header = stackalloc byte[104];
        ArchiveMedia.Read(input, gen.Start, gen.End, header, "GameMaker GEN8");
        var info = new General(header[1], U32(header[20..]),
            StringReference(stringReferences, U32(header[4..]), "GEN8 文件名"),
            StringReference(stringReferences, U32(header[8..]), "GEN8 配置"),
            StringReference(stringReferences, U32(header[40..]), "GEN8 游戏名"),
            StringReference(stringReferences, U32(header[100..]), "GEN8 显示名"),
            U32(header[44..]), U32(header[48..]), U32(header[52..]), U32(header[56..]),
            U32(header[60..]), U32(header[64..]), chunks.Keys.ToArray());

        Graphic[] textures = chunks.TryGetValue("TXTR", out var txtr) ? ReadTextures(input, txtr, info, token) : [];
        Sound[] audio = chunks.TryGetValue("AUDO", out var audo) ? ReadAudio(input, audo, token) : [];
        var pages = chunks.TryGetValue("TPAG", out var tpag) ? ReadPages(input, tpag, textures, token) : [];
        Background[]? backgrounds = chunks.TryGetValue("BGND", out var bgnd) ?
            ReadBackgrounds(input, bgnd, stringReferences, pages, token) : null;
        Sprite[]? sprites = chunks.TryGetValue("SPRT", out var sprt) ?
            ReadSprites(input, sprt, info, stringReferences, pages, token) : null;
        return new(info, strings, textures, audio, backgrounds, sprites);
    }

    private static Dictionary<string, Chunk> ReadChunks(Stream input, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[8];
        ArchiveMedia.Read(input, 0, input.Length, header, "GameMaker FORM");
        long end = 8 + (long)U32(header[4..]);
        if (!header.StartsWith("FORM"u8) || end != input.Length)
            throw new InvalidDataException("GameMaker FORM 长度或签名无效。");
        var chunks = new Dictionary<string, Chunk>(StringComparer.Ordinal);
        for (long at = 8; at < end;)
        {
            token.ThrowIfCancellationRequested();
            ArchiveMedia.Read(input, at, end, header, "GameMaker 区块头");
            if (!IsFourCc(header[..4])) throw new InvalidDataException($"GameMaker 在 0x{at:X} 处区块名无效。");
            string name = Encoding.ASCII.GetString(header[..4]);
            long chunkEnd = at + 8 + U32(header[4..]);
            if (chunkEnd > end) throw new InvalidDataException($"GameMaker {name} 在 0x{at:X} 处区块长度越界。");
            if (chunks.Count >= 512 || !chunks.TryAdd(name, new(name, at + 8, chunkEnd)))
                throw new InvalidDataException($"GameMaker {name} 在 0x{at:X} 处区块重复或数量超限。");
            at = chunkEnd;
        }
        if (!chunks.ContainsKey("GEN8")) throw new InvalidDataException("GameMaker FORM 缺少 GEN8。");
        return chunks;
    }

    private static bool IsFourCc(ReadOnlySpan<byte> tag)
    {
        foreach (byte value in tag)
            if (value is not (>= (byte)'A' and <= (byte)'Z') and not (>= (byte)'0' and <= (byte)'9')) return false;
        return true;
    }

    private static Record[] Records(Stream input, Chunk chunk, int minimum, CancellationToken token)
    {
        uint count = Read32(input, chunk.Start, chunk.End, chunk.Name);
        long limit = chunk.Start + 4 + count * 4L;
        if (count > MaxRecords || limit > chunk.End || count * (long)minimum > chunk.End - limit)
            throw new InvalidDataException($"GameMaker {chunk.Name} 记录数量或指针表长度越界。");
        var records = new Record[count];
        long previous = limit - 1;
        for (int i = 0; i < records.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            long pointer = Read32(input, chunk.Start + 4 + i * 4L, limit, chunk.Name);
            if (pointer < limit || pointer > chunk.End - minimum || pointer <= previous ||
                i != 0 && pointer - previous < minimum)
                throw new InvalidDataException($"GameMaker {chunk.Name} 条目 #{i} 的指针 0x{pointer:X} 越界或重叠。");
            if (i != 0) records[i - 1] = new(previous, pointer);
            previous = pointer;
        }
        if (records.Length != 0) records[^1] = new(previous, chunk.End);
        return records;
    }

    private static StringRow[] ReadStrings(Stream input, Chunk chunk, CancellationToken token)
    {
        Record[] records = Records(input, chunk, 5, token);
        var rows = new StringRow[records.Length];
        int remaining = MaxStringBytes;
        for (int i = 0; i < rows.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = records[i];
            uint size = Read32(input, row.Start, row.End, "STRG");
            if (size > remaining || size > row.End - row.Start - 5)
                throw new InvalidDataException($"GameMaker STRG 条目 #{i} 的字符串长度越界。");
            byte[] bytes = new byte[(int)size + 1];
            ArchiveMedia.Read(input, row.Start + 4, row.End, bytes, "STRG 字符串");
            if (bytes[^1] != 0) throw new InvalidDataException($"GameMaker STRG 条目 #{i} 缺少结束符。");
            try { rows[i] = new(i, row.Start + 4, Utf8.GetString(bytes.AsSpan(0, (int)size))); }
            catch (DecoderFallbackException error)
            {
                throw new InvalidDataException($"GameMaker STRG 条目 #{i} 的 UTF-8 无效。", error);
            }
            remaining -= (int)size;
        }
        return rows;
    }

    private static string? StringReference(Dictionary<long, string> strings, uint pointer, string field)
    {
        if (pointer == 0) return null;
        return strings.TryGetValue(pointer, out string? value) ? value :
            throw new InvalidDataException($"GameMaker {field} 指针 0x{pointer:X} 未指向 STRG 条目。");
    }

    private static Graphic[] ReadTextures(Stream input, Chunk chunk, General info, CancellationToken token)
    {
        Record[] records = Records(input, chunk, 8, token);
        if (records.Length == 0) return [];
        int stride = TextureStride(info);
        if (records.Length >= 2)
        {
            long physicalStride = records[0].End - records[0].Start;
            if (physicalStride is not (8 or 12 or 16 or 28) ||
                records.Take(records.Length - 1).Any(row => row.End - row.Start != physicalStride))
                throw new InvalidDataException("GameMaker TXTR 纹理记录大小未支持。");
            stride = (int)physicalStride;
        }

        long minPayload = records[^1].Start + stride;
        var pointers = new (long Offset, uint Size, int Index)[records.Length];
        for (int i = 0; i < records.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = records[i];
            long pointer = Read32(input, row.Start + stride - 4, row.End, $"TXTR 条目 #{i}");
            uint size = stride >= 16 ? Read32(input, row.Start + 8, row.End, $"TXTR 条目 #{i} 数据长度") : 0;
            if (pointer != 0 && (pointer < minPayload || pointer > chunk.End - 4))
                throw new InvalidDataException($"GameMaker TXTR 条目 #{i} 的载荷指针 0x{pointer:X} 不在 TXTR 数据区内。");
            pointers[i] = (pointer, size, i);
        }
        var textures = new Graphic[records.Length];
        foreach (var item in pointers.Where(p => p.Offset == 0))
            textures[item.Index] = new($"TXTR/{item.Index:D5}.png", 0, 0, 0, 0, "external");

        var internalTextures = pointers.Where(pointer => pointer.Offset != 0).OrderBy(pointer => pointer.Offset).ToArray();
        Span<byte> header = stackalloc byte[8];
        for (int i = 0; i < internalTextures.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = internalTextures[i];
            long bound = i + 1 < internalTextures.Length ? internalTextures[i + 1].Offset : chunk.End;
            if (item.Size > bound - item.Offset) throw new InvalidDataException($"GameMaker TXTR 条目 #{item.Index} 声明的载荷长度越界。");
            long end = item.Size == 0 ? bound : item.Offset + item.Size;
            string name = $"TXTR/{item.Index:D5}.png";
            ArchiveMedia.Read(input, item.Offset, end, header[..4], $"TXTR 条目 #{item.Index}");
            if (header[..4].SequenceEqual(ArchiveMedia.PngMagic[..4]))
            {
                var png = ArchiveMedia.Png(input, item.Offset, end, token, checkCrc: false);
                if (item.Size != 0 && png.Length != item.Size)
                    throw new InvalidDataException($"GameMaker TXTR 条目 #{item.Index} 的 PNG 长度与记录不符。");
                textures[item.Index] = new(name, item.Offset, png.Length, (uint)png.Width, (uint)png.Height, "png");
            }
            else if (header.StartsWith("fioq"u8) || header.StartsWith("2zoq"u8) || header.StartsWith("qoif"u8))
                textures[item.Index] = ReadQoiHeader(input, new(item.Offset, end), name, exact: item.Size != 0);
            else
                textures[item.Index] = new(name, item.Offset, end - item.Offset, 0, 0, "unknown");
        }
        return textures;
    }

    private static int TextureStride(General info)
    {
        if (info.Major > 2022 || info.Major == 2022 && info.Minor >= 9) return 28;
        if (info.Major == 2022 && info.Minor >= 3) return 16;
        if (info.Major > 2 || info.Major == 2 && (info.Minor > 0 || info.Release >= 6)) return 12;
        return 8;
    }

    private static Sound[] ReadAudio(Stream input, Chunk chunk, CancellationToken token)
    {
        Record[] records = Records(input, chunk, 4, token);
        var audio = new Sound[records.Length];
        Span<byte> header = stackalloc byte[12];
        for (int i = 0; i < audio.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = records[i];
            uint size = Read32(input, row.Start, row.End, $"AUDO 条目 #{i}");
            long start = row.Start + 4;
            if (size > row.End - start)
                throw new InvalidDataException($"GameMaker AUDO 条目 #{i} 的载荷长度越界。");
            string kind = "bin";
            if (size >= 4)
            {
                ArchiveMedia.Read(input, start, start + size, header[..(int)Math.Min(header.Length, size)], "AUDO 头");
                if (header.StartsWith("OggS"u8)) kind = "ogg";
                if (size >= 12 && header.StartsWith("RIFF"u8) && header[8..].SequenceEqual("WAVE"u8))
                {
                    if (U32(header[4..]) + 8L != size) throw new InvalidDataException($"GameMaker AUDO 条目 #{i} 的 RIFF 长度不符。");
                    kind = "wav";
                }
            }
            audio[i] = new($"AUDO/{i:D5}.{kind}", start, size, kind);
        }
        return audio;
    }

    private static Dictionary<long, TexturePage> ReadPages(Stream input, Chunk chunk, Graphic[] textures, CancellationToken token)
    {
        Record[] records = Records(input, chunk, 22, token);
        var pages = new Dictionary<long, TexturePage>(records.Length);
        Span<byte> row = stackalloc byte[22];
        foreach (var record in records)
        {
            token.ThrowIfCancellationRequested();
            ArchiveMedia.Read(input, record.Start, record.End, row, "TPAG");
            int page = BinaryPrimitives.ReadInt16LittleEndian(row[20..]);
            int x = U16(row), y = U16(row[2..]), width = U16(row[4..]), height = U16(row[6..]);
            if (page < -1 || page >= textures.Length)
                throw new InvalidDataException($"GameMaker TPAG 0x{record.Start:X} 处的 TXTR 索引 {page} 越界。");
            if (page >= 0 && textures[page].Width != 0 &&
                (x + width > textures[page].Width || y + height > textures[page].Height))
                throw new InvalidDataException($"GameMaker TPAG 0x{record.Start:X} 处的区域超出 TXTR #{page}。");
            pages.Add(record.Start, new(page, x, y, width, height, U16(row[8..]), U16(row[10..]),
                U16(row[12..]), U16(row[14..]), U16(row[16..]), U16(row[18..])));
        }
        return pages;
    }

    private static TexturePage? TextureReference(Dictionary<long, TexturePage> pages, uint pointer, string field)
    {
        if (pointer == 0) return null;
        return pages.TryGetValue(pointer, out var page) ? page :
            throw new InvalidDataException($"GameMaker {field} 指针 0x{pointer:X} 未指向 TPAG 条目。");
    }

    private static Background[] ReadBackgrounds(Stream input, Chunk chunk, Dictionary<long, string> strings,
        Dictionary<long, TexturePage> pages, CancellationToken token)
    {
        Record[] records = Records(input, chunk, 20, token);
        var result = new Background[records.Length];
        Span<byte> row = stackalloc byte[20];
        for (int i = 0; i < records.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            ArchiveMedia.Read(input, records[i].Start, records[i].End, row, "BGND");
            result[i] = new(i, StringReference(strings, U32(row), $"BGND #{i} 名称"), U32(row[4..]) != 0,
                U32(row[8..]) != 0, U32(row[12..]) != 0, TextureReference(pages, U32(row[16..]), $"BGND #{i} 纹理"));
        }
        return result;
    }

    private static Sprite[] ReadSprites(Stream input, Chunk chunk, General info, Dictionary<long, string> strings,
        Dictionary<long, TexturePage> pages, CancellationToken token)
    {
        Record[] records = Records(input, chunk, 60, token);
        var result = new Sprite[records.Length];
        Span<byte> row = stackalloc byte[60];
        int framesLeft = MaxRecords;
        for (int i = 0; i < records.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var record = records[i];
            ArchiveMedia.Read(input, record.Start, record.End, row, "SPRT");
            string? name = StringReference(strings, U32(row), $"SPRT #{i} 名称");
            uint width = U32(row[4..]), height = U32(row[8..]);
            int originX = I32(row[48..]), originY = I32(row[52..]);
            uint frameCount = U32(row[56..]);
            long at = record.Start + 60;
            if (frameCount == uint.MaxValue)
            {
                uint version = Read32(input, at, record.End, $"SPRT #{i} 版本");
                uint spriteType = Read32(input, at + 4, record.End, $"SPRT #{i} 类型");
                if (spriteType != 0 || version is 0 or > 3)
                {
                    result[i] = new(i, name, width, height, originX, originY, [],
                        $"GameMaker SPRT #{i} 在 0x{record.Start:X} 处类型 {spriteType}、版本 {version} 的帧布局未支持。");
                    continue;
                }
                at += 8;
                if (info.Major >= 2) at += 8 + (version >= 2 ? 4 : 0) + (version >= 3 ? 4 : 0);
                frameCount = Read32(input, at, record.End, $"SPRT #{i} 帧数量");
                at += 4;
            }
            if (frameCount > framesLeft || frameCount * 4L > record.End - at)
                throw new InvalidDataException($"GameMaker SPRT 条目 #{i} 的帧表长度越界。");
            framesLeft -= (int)frameCount;
            var frames = new TexturePage?[frameCount];
            for (int frame = 0; frame < frames.Length; frame++)
            {
                token.ThrowIfCancellationRequested();
                frames[frame] = TextureReference(pages, Read32(input, at + frame * 4L, record.End, "SPRT 帧"),
                    $"SPRT #{i} 帧 #{frame}");
            }
            result[i] = new(i, name, width, height, originX, originY, frames, null);
        }
        return result;
    }

    private static Graphic ReadQoiHeader(Stream input, Record range, string name, bool exact)
    {
        Span<byte> header = stackalloc byte[16];
        ArchiveMedia.Read(input, range.Start, range.End, header[..12], name + " QOI 头");
        long length = range.End - range.Start;
        if (length > LegacyCompression.MaxOutput) throw new InvalidDataException($"{name} QOI 输入长度超出预算。");
        if (header.StartsWith("qoif"u8))
        {
            ArchiveMedia.Read(input, range.Start + 12, range.End, header[12..14], name + " QOI 通道");
            uint w = BinaryPrimitives.ReadUInt32BigEndian(header[4..]), h = BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
            ArchiveMedia.CheckImageDimensions(w, h, name + " QOI");
            if (header[12] is not (3 or 4) || header[13] > 1 || length < 23)
                throw new InvalidDataException($"{name} QOI 通道或长度无效。");
            return new(name, range.Start, length, w, h, "qoif", 14, HasExactLength: exact);
        }
        uint width = U16(header[4..]), height = U16(header[6..]);
        ArchiveMedia.CheckImageDimensions(width, height, name + " GMQoi");
        if (header.StartsWith("fioq"u8))
        {
            long stored = U32(header[8..]) + 12L;
            if (stored <= 12 || stored > length || exact && stored != length)
                throw new InvalidDataException($"{name} GMQoi 码流长度无效。");
            return new(name, range.Start, stored, width, height, "fioq", 12);
        }
        if (!header.StartsWith("2zoq"u8)) throw new InvalidDataException($"{name} GMQoi 签名无效。");
        if (header[8..].StartsWith("BZh"u8))
        {
            if (header[11] is < (byte)'1' or > (byte)'9') throw new InvalidDataException($"{name} BZip2 头无效。");
            return new(name, range.Start, length, width, height, "2zoq", 8, HasExactLength: exact);
        }

        ArchiveMedia.Read(input, range.Start + 12, range.End, header[12..], name + " BZip2 头");
        uint expanded = U32(header[8..]);
        if (!header[12..].StartsWith("BZh"u8) || header[15] is < (byte)'1' or > (byte)'9' ||
            expanded is < 13 or > LegacyCompression.MaxOutput || expanded > 12 + (ulong)width * height * 5)
            throw new InvalidDataException($"{name} BZip2 头或展开长度无效。");
        return new(name, range.Start, length, width, height, "2zoq", 12, (int)expanded, exact);
    }

    private static ResourceSlice? TryTexture(Stream input, string path, Graphic image, int index, string layout,
        CancellationToken token, Action<string, string, string>? reject)
    {
        try
        {
            byte[]? decoded = null;
            if (image.Encoding == "png")
                _ = ArchiveMedia.Png(input, image.Offset, image.Offset + image.Length, token, checkCrc: true);
            else if (image.Encoding is "fioq" or "qoif" or "2zoq")
                decoded = DecodeTexture(input, image, token);
            else
                throw new InvalidDataException(image.Encoding == "external" ?
                    "TXTR 纹理在外部资源组，当前包内没有图像。" : "TXTR 纹理编码未支持。");
            return new(path, image.Name, image.Offset, image.Length, decoded, image.Encoding == "png" ? WinTag : QoiTag)
            {
                ArchiveIndex = index, ArchiveLayout = layout, ArchiveMember = "TXTR", W = (int)image.Width, H = (int)image.Height
            };
        }
        catch (InvalidDataException error) when (reject != null)
        {
            reject(path, image.Name, $"TXTR 条目 #{index}，偏移 0x{image.Offset:X}。{error.Message}");
            return null;
        }
    }

    private static byte[] DecodeTexture(Stream input, Graphic image, CancellationToken token)
    {
        byte[] stored = new byte[(int)image.Length - image.Prefix];
        ArchiveMedia.Read(input, image.Offset + image.Prefix, image.Offset + image.Length, stored, image.Name + " QOI");
        bool standard = image.Encoding == "qoif";
        var commands = stored.AsSpan();
        if (image.Encoding == "2zoq")
        {
            int limit = (int)Math.Min(LegacyCompression.MaxOutput, 12L + image.Width * (long)image.Height * 5);
            byte[] expanded = Bzip2Payload.Decode(commands, token, image.Expanded,
                requireExactStream: image.HasExactLength, maxOutput: limit);
            if (expanded.Length < 13 || !expanded.AsSpan().StartsWith("fioq"u8) ||
                U16(expanded.AsSpan(4)) != image.Width || U16(expanded.AsSpan(6)) != image.Height ||
                12L + U32(expanded.AsSpan(8)) != expanded.Length)
                throw new InvalidDataException("BZip2 解压后的 GMQoi 尺寸、签名或长度与外层头不符。");
            commands = expanded.AsSpan(12);
        }
        int pixels = (int)(image.Width * image.Height);
        if (commands.Length == 0 || pixels > commands.Length * (standard ? 62L : 8224L))
            throw new InvalidDataException("QOI 码流不足以覆盖声明像素数。");
        byte[] bgra = new byte[pixels * 4];
        Span<Color> table = stackalloc Color[64];
        table.Clear();
        Color color = new(0, 0, 0, 255);
        int offset = 0, nextCancellation = 0;
        for (int written = 0; written < pixels;)
        {
            if (written >= nextCancellation)
            {
                token.ThrowIfCancellationRequested();
                nextCancellation = written + 16384;
            }
            int opcode = Next(commands, ref offset);
            int run = standard
                ? StandardCommand(commands, ref offset, opcode, table, ref color)
                : GameMakerCommand(commands, ref offset, opcode, table, ref color);
            if (run > pixels - written) throw new InvalidDataException($"QOI 在码流 0x{offset:X} 处的颜色重复次数越界。");
            int end = written + run;
            for (; written < end; written++)
            {
                bgra[4 * written] = color.B;
                bgra[4 * written + 1] = color.G;
                bgra[4 * written + 2] = color.R;
                bgra[4 * written + 3] = color.A;
            }
        }
        ReadOnlySpan<byte> after = commands[offset..];
        if (standard)
        {
            if (!after.StartsWith("\0\0\0\0\0\0\0\x01"u8))
                throw new InvalidDataException("QOI 结束标记无效。");
            after = after[8..];
        }
        if (!after.IsEmpty && (!standard || image.HasExactLength || after.Length > 127 || after.ContainsAnyExcept((byte)0)))
            throw new InvalidDataException("QOI 码流存在未声明的尾部。");
        return PgdPng.Encode(new() { Width = (int)image.Width, Height = (int)image.Height, Bgra = bgra }, token);
    }

    // fioq stores signed channel deltas, an XOR cache index, and separate short and long repeat codes.
    private static int GameMakerCommand(ReadOnlySpan<byte> data, ref int offset, int opcode, Span<Color> table, ref Color color)
    {
        if (opcode < 0x40) { color = table[opcode]; return 1; }
        if (opcode < 0x60) return (opcode & 31) + 1;
        if (opcode < 0x80) return ((opcode & 31) << 8 | Next(data, ref offset)) + 33;
        if (opcode < 0xc0)
            color = color.Add(Signed(opcode >> 4, 2), Signed(opcode >> 2, 2), Signed(opcode, 2));
        else if (opcode < 0xe0)
        {
            int tail = Next(data, ref offset);
            color = color.Add(Signed(opcode, 5), Signed(tail >> 4, 4), Signed(tail, 4));
        }
        else if (opcode < 0xf0)
        {
            int tail = (Next(data, ref offset) << 8) | Next(data, ref offset);
            int deltas = (opcode << 16) | tail;
            color = color.Add(Signed(deltas >> 15, 5), Signed(deltas >> 10, 5), Signed(deltas >> 5, 5), Signed(deltas, 5));
        }
        else
            color = new(Channel(data, ref offset, opcode, 8, color.R), Channel(data, ref offset, opcode, 4, color.G),
                Channel(data, ref offset, opcode, 2, color.B), Channel(data, ref offset, opcode, 1, color.A));
        table[(color.R ^ color.G ^ color.B ^ color.A) & 63] = color;
        return 1;
    }

    private static int StandardCommand(ReadOnlySpan<byte> data, ref int offset, int opcode, Span<Color> table, ref Color color)
    {
        int run = 1;
        if (opcode >= 0xfe)
            color = new((byte)Next(data, ref offset), (byte)Next(data, ref offset), (byte)Next(data, ref offset),
                opcode == 0xfe ? color.A : (byte)Next(data, ref offset));
        else if (opcode < 0x40) color = table[opcode];
        else if (opcode < 0x80)
            color = color.Add((opcode >> 4 & 3) - 2, (opcode >> 2 & 3) - 2, (opcode & 3) - 2);
        else if (opcode < 0xc0)
        {
            int delta = (opcode & 63) - 32, pair = Next(data, ref offset);
            color = color.Add(delta + (pair >> 4) - 8, delta, delta + (pair & 15) - 8);
        }
        else run = (opcode & 63) + 1;
        table[(color.R * 3 + color.G * 5 + color.B * 7 + color.A * 11) & 63] = color;
        return run;
    }

    private static int Signed(int packed, int bits)
    {
        int sign = 1 << (bits - 1);
        return ((packed & ((sign << 1) - 1)) ^ sign) - sign;
    }

    private static byte Channel(ReadOnlySpan<byte> data, ref int offset, int opcode, int mask, byte before) =>
        (opcode & mask) == 0 ? before : (byte)Next(data, ref offset);

    private static int Next(ReadOnlySpan<byte> commands, ref int offset) =>
        offset < commands.Length ? commands[offset++] : throw new InvalidDataException($"QOI 在 0x{offset:X} 处码流截断。");

    private static uint Read32(Stream input, long offset, long limit, string field)
    {
        Span<byte> buffer = stackalloc byte[4];
        ArchiveMedia.Read(input, offset, limit, buffer, "GameMaker " + field);
        return U32(buffer);
    }

    private static ushort U16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
    private static uint U32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    private static int I32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadInt32LittleEndian(bytes);
}
