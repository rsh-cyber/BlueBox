using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace BlueBox.Core;

internal static class SrpgStudioFormats
{
    internal const string DtsTag = "DTS/SRPG";
    internal const string SrkTag = "SRK/SRPG";
    private const int MaximumItems = 200_000;
    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private static readonly ConditionalWeakTable<ScanInventory, Dictionary<string, bool>> ProjectMarkers = new();

    // Directory order and the 1.140 header boundary follow GARbro2's DtsOpener and SRPGUtils.
    private static readonly string[] Sections =
    [
        "Graphics/mapchip", "Graphics/charchip", "Graphics/face", "Graphics/icon", "Graphics/motion",
        "Graphics/effect", "Graphics/weapon", "Graphics/bow", "Graphics/thumbnail", "Graphics/battleback",
        "Graphics/eventback", "Graphics/screenback", "Graphics/worldmap", "Graphics/eventstill", "Graphics/charillust",
        "Graphics/picture", "UI/menuwindow", "UI/textwindow", "UI/title", "UI/number", "UI/bignumber", "UI/gauge",
        "UI/line", "UI/risecursor", "UI/mapcursor", "UI/pagecursor", "UI/selectcursor", "UI/scrollcursor",
        "UI/panel", "UI/faceframe", "UI/screenframe", "Audio/music", "Audio/sound", "Fonts", "Video", "Script"
    ];

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head)
    {
        if (head.AsSpan().StartsWith("SDTS"u8)) return DtsTag;
        if (file.Extension != ".srk") return null;
        var markers = ProjectMarkers.GetValue(scan, _ => new(StringComparer.OrdinalIgnoreCase));
        for (var directory = new DirectoryInfo(file.Directory); directory != null && scan.Inside(directory.FullName);
             directory = directory.Parent)
        {
            if (!markers.TryGetValue(directory.FullName, out bool present))
            {
                present = scan.DirectFiles(directory.FullName).Any(sibling =>
                    sibling.Name.Equals("data.dts", StringComparison.OrdinalIgnoreCase) &&
                        scan.Read(sibling, 0, 4).AsSpan().SequenceEqual("SDTS"u8) ||
                    sibling.Name.Equals("runtime.rts", StringComparison.OrdinalIgnoreCase) &&
                        scan.Read(sibling, 0, 4).AsSpan().SequenceEqual("SRTS"u8));
                markers.Add(directory.FullName, present);
            }
            if (present) return SrkTag;
        }
        return null;
    }

    internal static int Inspect(Stream input, string path, string tag, CancellationToken token) =>
        Parse(input, path, tag, token, null, verifyPayloads: false).Count;

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string, string, string>? reject)
    {
        using var input = File.OpenRead(path);
        return Parse(input, path, tag, token, reject, verifyPayloads: true);
    }

    private static List<ResourceSlice> Parse(Stream input, string path, string tag, CancellationToken token,
        Action<string, string, string>? reject, bool verifyPayloads)
    {
        token.ThrowIfCancellationRequested();
        if (tag == SrkTag)
            throw input.Length < 8 ? Invalid("SRK 载荷头截断。") :
                Unsupported("SRK 是依赖项目参数的加密资源，无法读取载荷。", verifyPayloads);
        if (tag != DtsTag) throw Invalid("未知的 SRPG Studio 读取类型。");

        input.Position = 0;
        using var reader = new BinaryReader(input, Encoding.UTF8, leaveOpen: true);
        if (input.Length < 24) throw Invalid("DTS 包头截断。");
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("SDTS"u8)) throw Invalid("DTS 缺少 SDTS 签名。");
        uint protection = reader.ReadUInt32();
        uint version = reader.ReadUInt32();
        uint format = reader.ReadUInt32();
        reader.ReadUInt32(); // Archive flags, independent of the clear/encrypted marker.
        uint relativeProject = reader.ReadUInt32();
        if (protection == 1) throw Unsupported($"DTS v{version} 内容已加密，无法读取载荷。", verifyPayloads);
        if (protection != 0 || version is < 1000 or > 1328)
            throw Unsupported($"DTS v{version} 格式 {format} 的包头布局未验证（标志 {protection}）。", verifyPayloads);

        int count = version >= 1140 ? 36 : 35;
        int headerSize = 24 + count * 4;
        if (input.Length < headerSize) throw Invalid($"DTS v{version} 分区表截断。");
        long projectStart = headerSize + (long)relativeProject;
        if (projectStart > input.Length) throw Invalid($"DTS v{version} 项目段偏移越界。");
        long[] offsets = new long[count + 1];
        offsets[count] = projectStart;
        long previous = headerSize;
        for (int i = 0; i < count; i++)
        {
            long offset = headerSize + (long)reader.ReadUInt32();
            if (offset < previous || offset > projectStart) throw Invalid($"DTS {Sections[i]} 分区偏移无序或越界。");
            offsets[i] = previous = offset;
        }

        string layout = $"DTS clear v{version}, format {format}, {count} sections";
        var members = new List<ResourceSlice>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int items = 0;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            long start = offsets[i], end = offsets[i + 1];
            if (start == end) continue;
            string section = Sections[i];
            input.Position = start;
            int groupCount = ReadCount(reader, end, 10_000, section);
            CountItems(groupCount);
            if (section == "Script")
            {
                ReadInline(groupCount, end, "Script", script: true);
                if (input.Position < end)
                {
                    int materials = ReadCount(reader, end, 10_000, "Materials");
                    CountItems(materials);
                    ReadInline(materials, end, "Materials", script: false);
                }
                if (input.Position != end) throw Invalid("DTS Script/Materials 数据长度与分区不一致。");
                continue;
            }

            Need(input, end, groupCount * 4L, section + " 资源组索引");
            long tableEnd = input.Position + groupCount * 4L;
            long[] groupStarts = new long[groupCount + 1];
            groupStarts[groupCount] = end;
            for (int group = 0; group < groupCount; group++)
            {
                long groupStart = start + reader.ReadUInt32();
                if (groupStart < tableEnd || groupStart >= end || group > 0 && groupStart <= groupStarts[group - 1])
                    throw Invalid($"DTS {section} 资源组 #{group} 偏移无序或越界。");
                groupStarts[group] = groupStart;
            }

            for (int group = 0; group < groupCount; group++)
            {
                token.ThrowIfCancellationRequested();
                long groupEnd = groupStarts[group + 1];
                input.Position = groupStarts[group];
                string originalName = ReadName(reader, groupEnd, section);
                Need(input, groupEnd, 8, section + " 资源组标识");
                reader.ReadUInt64();
                int resourceCount = ReadCount(reader, groupEnd, 1_000, section + " 资源长度表");
                CountItems(resourceCount);
                Need(input, groupEnd, resourceCount * 4L, section + " 资源长度表");
                var sizes = new uint[resourceCount];
                for (int member = 0; member < resourceCount; member++) sizes[member] = reader.ReadUInt32();

                for (int member = 0; member < resourceCount; member++)
                {
                    token.ThrowIfCancellationRequested();
                    long size = sizes[member], offset = input.Position;
                    Need(input, groupEnd, size, section + " 资源载荷");
                    string name = resourceCount <= 1 ? originalName :
                        originalName + "-" + (member + 1).ToString(CultureInfo.InvariantCulture)
                            .PadLeft(resourceCount.ToString(CultureInfo.InvariantCulture).Length, '0');
                    if (size > 0) AddMember(section, name, originalName, offset, size, grouped: true);
                    input.Position = offset + size;
                }
            }
        }

        if (projectStart < input.Length)
            members.Add(new(path, "project.no-srpgs", projectStart, input.Length - projectStart, Decoder: DtsTag)
            {
                ArchiveLayout = layout
            });
        return members;

        void CountItems(int count)
        {
            items += count;
            if (items > MaximumItems) throw Invalid("DTS 资源条目数量超过上限。");
        }

        void ReadInline(int rows, long end, string section, bool script)
        {
            for (int i = 0; i < rows; i++)
            {
                token.ThrowIfCancellationRequested();
                string name = ReadName(reader, end, section);
                Need(input, end, 4, section + " 载荷长度");
                uint size = reader.ReadUInt32();
                long offset = input.Position;
                Need(input, end, size, section + " 载荷");
                if (size > 0) AddMember(section, name, name, offset, size, grouped: false, script);
                input.Position = offset + size;
            }
        }

        void AddMember(string section, string name, string originalName, long offset, long size, bool grouped, bool script = false)
        {
            string entry = section + "/" + name;
            try
            {
                // Validate the original field before adding the section or a detected extension.
                _ = CatalogArchives.SafeName(originalName);
                if (grouped)
                {
                    string? extension = ProjectAssetMedia.Extension(input, offset, size, token, verifyPayloads);
                    string expectedKind = section.StartsWith("Audio/", StringComparison.Ordinal) ? "audio" :
                        section.StartsWith("Graphics/", StringComparison.Ordinal) || section.StartsWith("UI/", StringComparison.Ordinal)
                            ? "image" : section == "Video" ? "video" : "";
                    if (extension == null || expectedKind.Length > 0 && AssetKinds.Classify("member" + extension).Kind != expectedKind)
                        throw Invalid("DTS 资源类型与分区不匹配，或载荷没有可验证的文件头。");
                    if (!Path.GetExtension(entry).Equals(extension, StringComparison.OrdinalIgnoreCase)) entry += extension;
                }
                else if (!script && Path.GetExtension(entry).Length == 0)
                {
                    entry += ProjectAssetMedia.Extension(input, offset, size, token, verifyPayloads) ?? ".bin";
                }

                _ = CatalogArchives.SafeName(entry);
                if (!names.Add(entry)) throw Invalid("DTS 资源名称重复。");
                members.Add(new(path, entry, offset, size, Decoder: DtsTag)
                {
                    OriginalName = originalName,
                    ArchiveLayout = layout,
                    Role = script ? "script" : ""
                });
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            {
                reject?.Invoke(path, entry, ex.Message);
            }
        }
    }

    private static int ReadCount(BinaryReader reader, long end, int maximum, string context)
    {
        Need(reader.BaseStream, end, sizeof(uint), context + " 数量");
        uint count = reader.ReadUInt32();
        if (count > maximum) throw Invalid($"DTS {context} 数量超过上限。");
        return (int)count;
    }

    private static string ReadName(BinaryReader reader, long end, string context)
    {
        Need(reader.BaseStream, end, sizeof(uint), context + " 名称长度");
        uint bytes = reader.ReadUInt32();
        if (bytes is < 2 or > 1000 || (bytes & 1) != 0) throw Invalid($"DTS {context} UTF-16LE 名称长度无效。");
        Need(reader.BaseStream, end, bytes, context + " 名称");
        byte[] field = reader.ReadBytes((int)bytes);
        if (field.Length != bytes || field[^1] != 0 || field[^2] != 0)
            throw Invalid($"DTS {context} 名称的终止符缺失。");
        try { return Utf16.GetString(field.AsSpan(0, field.Length - 2)).Replace('\\', '/'); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException($"DTS {context} 名称不是有效的 UTF-16LE。", ex); }
    }

    private static void Need(Stream input, long end, long length, string context)
    {
        if (length > end - input.Position) throw Invalid($"DTS {context} 截断或越过分区边界。");
    }

    private static InvalidDataException Invalid(string message) => new(message);

    private static Exception Unsupported(string message, bool extracting) =>
        extracting ? new InvalidDataException(message) : new NotSupportedException(message);
}

internal static class ProjectAssetMedia
{
    internal static string? Extension(Stream input, long offset, long size, CancellationToken token, bool verifyPayloads)
    {
        Span<byte> prefix = stackalloc byte[64];
        var header = prefix[..(int)Math.Min(prefix.Length, size)];
        input.Position = offset;
        input.ReadExactly(header);
        if (header.StartsWith(ArchiveMedia.PngMagic[..4]))
        {
            if (header.Length < 33 || !header.Slice(4, 4).SequenceEqual("\r\n\u001a\n"u8) ||
                BinaryPrimitives.ReadUInt32BigEndian(header[8..]) != 13 || !header.Slice(12, 4).SequenceEqual("IHDR"u8))
                throw new InvalidDataException("PNG 文件头截断或 IHDR 无效。");
            if (CatalogArchives.Crc32(header.Slice(12, 17), 0) != BinaryPrimitives.ReadUInt32BigEndian(header[29..]))
                throw new InvalidDataException("PNG IHDR CRC 校验失败。");
            ArchiveMedia.CheckImageDimensions(BinaryPrimitives.ReadUInt32BigEndian(header[16..]),
                BinaryPrimitives.ReadUInt32BigEndian(header[20..]), "PNG");
            if (verifyPayloads && ArchiveMedia.Png(input, offset, offset + size, token, checkCrc: true).Length != size)
                throw new InvalidDataException("PNG 结束块位置与载荷长度不符。");
            return ".png";
        }
        if (header.Length >= 12 && header.StartsWith("RIFF"u8))
        {
            if (8L + BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != size)
                throw new InvalidDataException("RIFF 声明长度与载荷长度不符。");
            if (header.Slice(8, 4).SequenceEqual("WAVE"u8) && header.Length >= 44)
            {
                using var window = new ArchiveWindow(input, offset, size);
                if (!AudioProof.HasSupportedHeader(window, out string? issue))
                    throw new InvalidDataException(issue ?? "WAV 音频头无效。");
                return ".wav";
            }
            if (header.Slice(8, 4).SequenceEqual("WEBP"u8) && header.Length >= 20) return ".webp";
            if (header.Slice(8, 4).SequenceEqual("AVI "u8)) return ".avi";
        }
        if (header.StartsWith("OggS"u8))
        {
            if (header.Length < 28 || header[4] != 0 || (header[5] & 2) == 0 || header[26] == 0 ||
                27 + header[26] >= size)
                throw new InvalidDataException("Ogg 首个页面截断或页头无效。");
            if (verifyPayloads) ArchiveMedia.VerifyOgg(input, offset, size, token);
            return ".ogg";
        }
        if (header.Length >= 16 && header[..3].SequenceEqual(new byte[] { 0xff, 0xd8, 0xff })) return ".jpg";
        if (header.Length >= 26 && header.StartsWith("BM"u8) && BinaryPrimitives.ReadUInt32LittleEndian(header[2..]) == size) return ".bmp";
        if (header.Length >= 14 && (header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8))) return ".gif";
        if (header.Length >= 10 && header.StartsWith("ID3"u8)) return ".mp3";
        if (header.Length >= 12 && header[..4].SequenceEqual(new byte[] { 0, 1, 0, 0 })) return ".ttf";
        if (header.Length >= 12 && header.StartsWith("OTTO"u8)) return ".otf";
        if (header.Length >= 16 && header.Slice(4, 4).SequenceEqual("ftyp"u8)) return ".mp4";
        if (header.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(header) == 0x75B22630) return ".wmv";
        return null;
    }
}
