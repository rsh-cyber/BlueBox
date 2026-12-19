using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static class Jpeg2000Formats
{
    internal const string BoxedTag = "JP2", CodestreamTag = "J2K";
    private static ReadOnlySpan<byte> Jp2Magic => [0, 0, 0, 12, 106, 80, 32, 32, 13, 10, 135, 10];
    private static ReadOnlySpan<byte> J2kMagic => [255, 79, 255, 81];
    private const int MaxBoxes = 16384, MaxComponents = 256, MaxMarkers = 262144;
    private const int MaxPreviewPixels = 16_000_000;
    private const long MaxPreviewBytes = 128L * 1024 * 1024;

    private sealed record Box(string Kind, long Data, long End, bool ExtendsToEnd)
    {
        internal long Length => End - Data;
    }

    private sealed record Component(byte Format, byte XStep, byte YStep);
    private sealed record Codestream(int Width, int Height, ushort Profile, Component[] Components, bool BoundedPreviewGrid);
    private sealed record Colour(byte Method, uint Code);
    private sealed record Channel(ushort Index, ushort Type, ushort Association);
    private sealed record ImageHeader(int Width, int Height, int Count, byte[] Formats, Colour? Colour,
        Channel[]? Channels, bool Complex);

    private sealed record Preview(string PixelFormat, byte BitDepth, byte PngColor);
    internal sealed record ImageInfo(int Width, int Height, int Components, string Depth, string Extension,
        string? PixelFormat, byte BitDepth, byte PngColor, string? Issue);

    internal static string? Signature(ReadOnlySpan<byte> head)
    {
        if (head.StartsWith(Jp2Magic))
            return BoxedTag;
        return head.StartsWith(J2kMagic) ? CodestreamTag : null;
    }

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head) => file.Extension switch
    {
        ".jp2" or ".jpx" => Signature(head) == BoxedTag ? BoxedTag : null,
        ".j2k" or ".j2c" or ".jpc" => Signature(head) == CodestreamTag ? CodestreamTag : null,
        _ => null
    };

    internal static (int Count, string? Detail) Inspect(Stream input, string path, string tag, CancellationToken token)
    {
        var image = Parse(input, tag, token);
        string description = $"{tag} · {image.Width}×{image.Height} · {image.Components} 组件 · {image.Depth} 位";
        return (1, image.Issue == null ? description + "，提取时尝试生成 PNG"
            : description + $"，保留原件：{image.Issue}");
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string, string, string>? reject)
    {
        using var input = File.OpenRead(path);
        var image = Parse(input, tag, token);
        string name = Path.GetFileName(path);
        byte[]? preview = null;
        string? issue = image.Issue;
        if (issue == null)
        {
            try
            {
                preview = Decode(path, image, token);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                issue = error.Message;
            }
        }
        if (issue != null) reject?.Invoke(path, name, "JPEG 2000 原件已保留，PNG 预览未生成：" + issue);
        yield return new(path, name, 0, input.Length, null, tag)
        {
            OriginalName = name,
            ArchiveIndex = 0,
            W = image.Width,
            H = image.Height,
            Role = "image",
            FrameInfo = $"{tag} · {image.Width}×{image.Height} · {image.Components} 组件 · {image.Depth} 位",
            Issue = issue ?? "",
            PreviewPng = preview
        };
    }

    internal static ImageInfo Parse(Stream input, string tag, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Codestream data;
        ImageHeader? header = null;
        string extension = ".j2k";
        string? issue = null;
        if (tag == BoxedTag)
        {
            (data, header, bool part2) = ReadJp2(input, token);
            extension = part2 ? ".jpx" : ".jp2";
            if (part2) issue = "JPX 扩展容器。";
        }
        else
        {
            data = ReadCodestream(input, 0, input.Length, token);
        }

        int count = data.Components.Length;
        string depth = string.Join("/", data.Components.Select(component => (component.Format & 0x7f) + 1).Distinct());
        Preview? preview = null;
        if (issue == null)
            (preview, issue) = PreviewProfile(data, header);
        return new(data.Width, data.Height, count, depth, extension, preview?.PixelFormat,
            preview?.BitDepth ?? 0, preview?.PngColor ?? 0, issue);
    }

    private static (Codestream Data, ImageHeader Header, bool Part2) ReadJp2(Stream input, CancellationToken token)
    {
        Span<byte> signature = stackalloc byte[12];
        ArchiveMedia.Read(input, 0, input.Length, signature, "JP2 签名");
        if (Signature(signature) != BoxedTag) throw new InvalidDataException("JP2 签名无效。");
        long position = signature.Length;
        Box type = ReadBox(input, ref position, input.Length);
        bool part2 = ReadFileType(input, type, token);
        ImageHeader? header = null;
        Codestream? data = null;
        int count = 0;
        while (position < input.Length)
        {
            token.ThrowIfCancellationRequested();
            if (++count > MaxBoxes) throw new InvalidDataException("JP2 box 数量超出预算。");
            Box box = ReadBox(input, ref position, input.Length);
            switch (box.Kind)
            {
                case "jp2h" when header == null && data == null:
                    header = ReadImageHeader(input, box, token);
                    break;
                case "jp2c" when header != null && (data == null || part2):
                    var codestream = ReadCodestream(input, box.Data, box.End, token);
                    if (data == null)
                    {
                        CrossCheck(header, codestream);
                        data = codestream;
                    }
                    break;
                case "jp2h" or "jp2c" or "ftyp" or "jP  ":
                    throw new InvalidDataException($"JP2 {box.Kind} box 重复或顺序不正确。");
            }
        }
        if (header == null || data == null) throw new InvalidDataException("JP2 缺少 jp2h 或 jp2c box。");
        return (data, header, part2);
    }

    private static bool ReadFileType(Stream input, Box box, CancellationToken token)
    {
        if (box.Kind != "ftyp" || box.Length < 12 || (box.Length & 3) != 0 || box.Length > 4096)
            throw new InvalidDataException("JP2 ftyp box 缺失或长度无效。");
        Span<byte> word = stackalloc byte[4];
        ArchiveMedia.Read(input, box.Data, box.End, word, "JP2 品牌");
        bool part2 = word.SequenceEqual("jpx "u8) || word.SequenceEqual("jpxb"u8);
        bool recognized = part2 || word.SequenceEqual("jp2 "u8);
        bool compatibility = false;
        for (long offset = box.Data + 8; offset < box.End; offset += 4)
        {
            token.ThrowIfCancellationRequested();
            ArchiveMedia.Read(input, offset, box.End, word, "JP2 兼容品牌");
            compatibility |= word.SequenceEqual("jp2 "u8) || part2 &&
                (word.SequenceEqual("jpx "u8) || word.SequenceEqual("jpxb"u8));
        }
        if (!recognized || !compatibility) throw new NotSupportedException("JPEG 2000 容器品牌尚未验证。");
        return part2;
    }

    private static ImageHeader ReadImageHeader(Stream input, Box parent, CancellationToken token)
    {
        long position = parent.Data;
        Box ihdr = ReadBox(input, ref position, parent.End, parent.ExtendsToEnd);
        if (ihdr.Kind != "ihdr" || ihdr.Length != 14)
            throw new InvalidDataException("JP2 ihdr box 缺失或长度无效。");
        Span<byte> header = stackalloc byte[14];
        ArchiveMedia.Read(input, ihdr.Data, ihdr.End, header, "JP2 ihdr");
        uint height = U32(header), width = U32(header[4..]);
        int components = U16(header[8..]);
        byte format = header[10];
        ArchiveMedia.CheckImageDimensions(width, height, "JP2");
        if (components is < 1 or > MaxComponents || header[11] != 7 || header[12] > 1 || header[13] > 1)
            throw new InvalidDataException("JP2 ihdr 的组件、压缩类型或标志无效。");
        bool unknownColor = header[12] != 0;
        byte[]? formats = null;
        Colour? colour = null;
        Channel[]? channels = null;
        bool complex = false;
        int count = 0;
        while (position < parent.End)
        {
            token.ThrowIfCancellationRequested();
            if (++count > MaxBoxes) throw new InvalidDataException("JP2 头部 box 数量超出预算。");
            Box box = ReadBox(input, ref position, parent.End, parent.ExtendsToEnd);
            switch (box.Kind)
            {
                case "bpcc" when format == 255 && formats == null && box.Length == components:
                    formats = new byte[components];
                    ArchiveMedia.Read(input, box.Data, box.End, formats, "JP2 bpcc");
                    break;
                case "bpcc" or "ihdr":
                    throw new InvalidDataException($"JP2 {box.Kind} box 重复或尺寸不正确。");
                case "colr":
                    Colour value = ReadColour(input, box);
                    complex |= colour != null;
                    colour ??= value;
                    break;
                case "cdef" when channels == null:
                    channels = ReadChannels(input, box);
                    break;
                case "cdef":
                    throw new InvalidDataException("JP2 cdef box 重复。");
                case "res ":
                    CheckResolution(input, box, token);
                    break;
                default:
                    complex = true;
                    break;
            }
        }
        if (format == 255 && formats == null || colour == null && !unknownColor)
            throw new InvalidDataException("JP2 缺少 bpcc 或 colr box。");
        formats ??= Enumerable.Repeat(format, components).ToArray();
        return new((int)width, (int)height, components, formats, colour, channels, complex || unknownColor);
    }

    private static void CheckResolution(Stream input, Box box, CancellationToken token)
    {
        long position = box.Data;
        int count = 0;
        while (position < box.End)
        {
            token.ThrowIfCancellationRequested();
            if (++count > MaxBoxes) throw new InvalidDataException("JP2 分辨率 box 数量超出预算。");
            Box item = ReadBox(input, ref position, box.End, box.ExtendsToEnd);
            if (item.Kind is "resc" or "resd" && item.Length != 10)
                throw new InvalidDataException("JP2 分辨率 box 长度无效。");
        }
    }

    private static Colour ReadColour(Stream input, Box box)
    {
        Span<byte> data = stackalloc byte[7];
        ArchiveMedia.Read(input, box.Data, box.End, data[..3], "JP2 colr");
        if (data[0] != 1) return new(data[0], 0);
        if (box.Length != data.Length) throw new InvalidDataException("JP2 枚举色彩 box 长度无效。");
        ArchiveMedia.Read(input, box.Data, box.End, data, "JP2 colr");
        return new(data[0], U32(data[3..]));
    }

    private static Channel[] ReadChannels(Stream input, Box box)
    {
        Span<byte> bytes = stackalloc byte[6];
        ArchiveMedia.Read(input, box.Data, box.End, bytes[..2], "JP2 cdef");
        int count = U16(bytes);
        if (count is < 1 or > MaxComponents || box.Length != 2 + 6L * count)
            throw new InvalidDataException("JP2 cdef 通道记录数量无效。");
        var result = new Channel[count];
        for (int i = 0; i < count; i++)
        {
            ArchiveMedia.Read(input, box.Data + 2 + 6L * i, box.End, bytes, "JP2 cdef 通道");
            result[i] = new(U16(bytes), U16(bytes[2..]), U16(bytes[4..]));
        }
        return result;
    }

    private static void CrossCheck(ImageHeader header, Codestream data)
    {
        if (header.Width != data.Width || header.Height != data.Height || header.Count != data.Components.Length ||
            !header.Formats.SequenceEqual(data.Components.Select(component => component.Format)))
            throw new InvalidDataException("JP2 ihdr/bpcc 与码流 SIZ 尺寸、组件或位深不一致。");
    }

    private static Box ReadBox(Stream input, ref long position, long limit, bool allowEndOfFile = true)
    {
        Span<byte> data = stackalloc byte[8];
        long start = position;
        ArchiveMedia.Read(input, start, limit, data, "JP2 box 头");
        ulong size = U32(data);
        bool extendsToEnd = size == 0;
        string type = Encoding.ASCII.GetString(data[4..]);
        int headerLength = 8;
        if (size == 1)
        {
            ArchiveMedia.Read(input, start + 8, limit, data, "JP2 XLBox");
            size = BinaryPrimitives.ReadUInt64BigEndian(data);
            headerLength = 16;
        }
        else if (extendsToEnd && allowEndOfFile)
        {
            size = (ulong)(limit - start);
        }
        if (size < (ulong)headerLength || size > (ulong)(limit - start))
            throw new InvalidDataException($"JP2 box 在 0x{start:X} 处超出范围。");
        position = start + (long)size;
        return new(type, start + headerLength, position, extendsToEnd);
    }

    private static Codestream ReadCodestream(Stream input, long begin, long limit, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[42];
        ArchiveMedia.Read(input, begin, limit, header, "J2K SIZ");
        if (Signature(header) != CodestreamTag) throw new InvalidDataException("J2K SOC/SIZ 签名无效。");
        int size = U16(header[4..]), components = U16(header[40..]);
        if (components is < 1 or > MaxComponents || size != 38 + 3 * components || size > limit - begin - 4)
            throw new InvalidDataException("J2K SIZ 的组件数量或段长度无效。");
        uint xEnd = U32(header[8..]), yEnd = U32(header[12..]);
        uint xOrigin = U32(header[16..]), yOrigin = U32(header[20..]);
        uint tileWidth = U32(header[24..]), tileHeight = U32(header[28..]);
        uint tileX = U32(header[32..]), tileY = U32(header[36..]);
        if (xEnd <= xOrigin || yEnd <= yOrigin || xEnd > int.MaxValue || yEnd > int.MaxValue)
            throw new InvalidDataException("J2K SIZ 图像坐标无效。");
        uint width = xEnd - xOrigin, height = yEnd - yOrigin;
        ArchiveMedia.CheckImageDimensions(width, height, "J2K SIZ");
        if (tileX > xOrigin || tileY > yOrigin || tileWidth <= xOrigin - tileX || tileHeight <= yOrigin - tileY)
            throw new InvalidDataException("J2K SIZ 图块范围或数量无效。");
        ulong tiles = DivideUp(xEnd - tileX, tileWidth) * DivideUp(yEnd - tileY, tileHeight);
        if (tiles > 65535) throw new InvalidDataException("J2K SIZ 图块数量无效。");
        var declarations = new Component[components];
        Span<byte> bytes = stackalloc byte[MaxComponents * 3];
        ArchiveMedia.Read(input, begin + header.Length, limit, bytes[..(components * 3)], "J2K SIZ 组件");
        for (int i = 0; i < declarations.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var component = bytes.Slice(3 * i, 3);
            byte dx = component[1], dy = component[2];
            if (dx == 0 || dy == 0 || DivideUp(xEnd, dx) <= DivideUp(xOrigin, dx) ||
                DivideUp(yEnd, dy) <= DivideUp(yOrigin, dy))
                throw new InvalidDataException("J2K SIZ 组件采样无效。");
            if ((component[0] & 0x7f) >= 38) throw new InvalidDataException("J2K SIZ 组件位深无效。");
            declarations[i] = new(component[0], dx, dy);
        }
        if (limit - begin - size - 4 < 16) throw new InvalidDataException("J2K 缺少 SIZ 后的图块载荷或 EOC。");
        ArchiveMedia.Read(input, limit - 2, limit, bytes[..2], "J2K EOC");
        if (U16(bytes) != 0xffd9) throw new InvalidDataException("J2K 缺少终止 EOC 标记。");
        ValidateTileParts(input, begin + 4 + size, limit - 2, (int)tiles, token);
        bool boundedGrid = xEnd <= 32768 && yEnd <= 32768 && tileWidth <= 32768 && tileHeight <= 32768;
        return new((int)width, (int)height, U16(header[6..]), declarations, boundedGrid);
    }

    // Follow marker lengths and Psot instead of searching entropy-coded packet bytes.
    private static void ValidateTileParts(Stream input, long position, long end, int tiles, CancellationToken token)
    {
        int budget = MaxMarkers;
        bool coding = false, quantization = false;
        ushort marker = ReadMarker(input, ref position, end, ref budget, token);
        while (marker != 0xff90)
        {
            coding |= marker == 0xff52;
            quantization |= marker == 0xff5c;
            SkipMarkerSegment(input, marker, ref position, end);
            marker = ReadMarker(input, ref position, end, ref budget, token);
        }
        if (!coding || !quantization) throw new InvalidDataException("J2K 主头缺少 COD 或 QCD。");

        Span<byte> sot = stackalloc byte[10];
        while (true)
        {
            long first = position - 2;
            ArchiveMedia.Read(input, position, end, sot, "J2K SOT");
            uint psot = U32(sot[4..]);
            if (U16(sot) != 10 || U16(sot[2..]) >= tiles || sot[9] != 0 && sot[8] >= sot[9])
                throw new InvalidDataException("J2K SOT 长度、图块编号或分段编号无效。");
            if (psot != 0 && (psot < 14 || psot > end - first))
                throw new InvalidDataException("J2K SOT Psot 超出图块数据范围。");
            long tileEnd = psot == 0 ? end : first + psot;
            position += sot.Length;
            while ((marker = ReadMarker(input, ref position, tileEnd, ref budget, token)) != 0xff93)
                SkipMarkerSegment(input, marker, ref position, tileEnd);

            if (tileEnd == end) return;
            position = tileEnd;
            if (ReadMarker(input, ref position, end, ref budget, token) != 0xff90)
                throw new InvalidDataException("J2K Psot 指向的位置缺少下一图块 SOT。");
        }
    }

    private static ushort ReadMarker(Stream input, ref long position, long end, ref int budget, CancellationToken token)
    {
        Span<byte> bytes = stackalloc byte[2];
        while (budget-- > 0)
        {
            token.ThrowIfCancellationRequested();
            ArchiveMedia.Read(input, position, end, bytes, "J2K 标记");
            if (bytes[0] != 255 || bytes[1] == 0) throw new InvalidDataException("J2K 标记签名无效。");
            if (bytes[1] != 255)
            {
                position += 2;
                return U16(bytes);
            }
            position++;
        }
        throw new InvalidDataException("J2K 标记数量超出预算。");
    }

    private static void SkipMarkerSegment(Stream input, ushort marker, ref long position, long end)
    {
        if (marker is >= 0xff30 and <= 0xff3f) return;
        if (marker is 0xff4f or 0xff51 or 0xff90 or 0xff93 or 0xffd9)
            throw new InvalidDataException($"J2K 标记 0x{marker:X4} 位于无效位置。");
        Span<byte> word = stackalloc byte[2];
        ArchiveMedia.Read(input, position, end, word, "J2K 标记段长度");
        ushort size = U16(word);
        if (size < 2 || size > end - position)
            throw new InvalidDataException($"J2K 标记段 0x{marker:X4} 超出范围。");
        position += size;
    }

    private static ulong DivideUp(uint n, uint d) => ((ulong)n + d - 1) / d;
    private static uint U32(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32BigEndian(data);
    private static ushort U16(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt16BigEndian(data);

    private static (Preview? Preview, string? Issue) PreviewProfile(Codestream data, ImageHeader? header)
    {
        if (!data.BoundedPreviewGrid || (long)data.Width * data.Height > MaxPreviewPixels)
            return (null, "图像坐标或像素数量超出 PNG 预览预算。");
        if (data.Profile > 2)
            return (null, "JPEG 2000 SIZ 配置不在 PNG 预览验证范围内。");
        if (data.Components.Any(component => component.XStep != 1 || component.YStep != 1))
            return (null, "组件采样布局尚未验证。");
        int count = data.Components.Length;
        byte format = data.Components[0].Format;
        if (format is not (7 or 15) || data.Components.Any(component => component.Format != format))
            return (null, "组件位深、有符号样本或混合位深尚未验证。");

        if (header == null && count != 1)
            return (null, "裸码流多组件的色彩空间与通道含义尚未验证。");
        if (header != null)
        {
            if (header.Complex || header.Colour is not { Method: 1, Code: 16 or 17 })
                return (null, "色彩配置、调色板或组件映射尚未验证。");
            int colorComponents = header.Colour.Code == 16 ? 3 : 1;
            if (count < colorComponents || count > colorComponents + 1 ||
                !CheckChannels(header.Channels, colorComponents, count))
                return (null, "通道定义尚未验证，带透明度图像需要明确的非预乘 alpha。");
        }
        Preview? profile = (count, format) switch
        {
            (1, 7) => new("gray", 8, 0),
            (1, 15) => new("gray16be", 16, 0),
            (2, 7) => new("ya8", 8, 4),
            (3, 7) => new("rgb24", 8, 2),
            (3, 15) => new("rgb48be", 16, 2),
            (4, 7) => new("rgba", 8, 6),
            (4, 15) => new("rgba64be", 16, 6),
            _ => null
        };
        return (profile, profile == null ? "通道和位深组合尚未验证。" : null);
    }

    private static bool CheckChannels(Channel[]? channels, int colorComponents, int count)
    {
        if (channels == null) return count == colorComponents;
        if (channels.Length != count) return false;
        for (ushort i = 0; i < count; i++)
        {
            bool alpha = i == colorComponents;
            if (!channels.Contains(new(i, alpha ? (ushort)1 : (ushort)0, alpha ? (ushort)0 : (ushort)(i + 1))))
                return false;
        }
        return true;
    }

    private static byte[] Decode(string path, ImageInfo expected, CancellationToken token)
    {
        if (new FileInfo(path).Length > MaxPreviewBytes)
            throw new InvalidDataException("JPEG 2000 输入超过 PNG 预览预算。");
        string ffmpeg = VideoConversionService.Tool("ffmpeg") ?? throw new IOException("缺少 FFmpeg。");
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ffmpeg)!
        };
        string[] args = ["-nostdin", "-hide_banner", "-loglevel", "error", "-xerror", "-max_alloc",
            MaxPreviewBytes.ToString(CultureInfo.InvariantCulture), "-protocol_whitelist", "file", "-threads", "1",
            "-max_pixels", MaxPreviewPixels.ToString(CultureInfo.InvariantCulture), "-c:v", "jpeg2000", "-f", "j2k_pipe",
            "-i", Path.GetFullPath(path), "-map", "0:v:0", "-map_metadata", "-1", "-frames:v", "1",
            "-c:v", "png", "-threads", "1", "-pix_fmt", expected.PixelFormat!, "-f", "image2pipe", "pipe:1"];
        foreach (string argument in args) start.ArgumentList.Add(argument);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        byte[] png;
        try
        {
            png = MediaToolProcess.Run(start, timeout.Token, CapturePng);
        }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        {
            throw new IOException("JPEG 2000 PNG 预览转换超时。", error);
        }
        using var input = new MemoryStream(png, false);
        var (width, height, length) = ArchiveMedia.Png(input, 0, input.Length, token, checkCrc: true);
        if (width != expected.Width || height != expected.Height || length != png.Length ||
            png[24] != expected.BitDepth || png[25] != expected.PngColor)
            throw new InvalidDataException("JPEG 2000 PNG 预览尺寸、位深或通道与输入不符。");
        return png;
    }

    private static async Task<byte[]> CapturePng(Process process, CancellationToken token)
    {
        Task errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
        try
        {
            using var output = new MemoryStream();
            byte[] buffer = new byte[65536];
            var stream = process.StandardOutput.BaseStream;
            int count;
            while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                if (output.Length + count > MaxPreviewBytes)
                    throw new InvalidDataException("JPEG 2000 PNG 预览超出内存预算。");
                output.Write(buffer, 0, count);
            }
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            if (process.ExitCode != 0 || output.Length < 33)
                throw new InvalidDataException("FFmpeg JPEG 2000 载荷未通过解码。");
            return output.ToArray();
        }
        finally
        {
            if (!errors.IsCompletedSuccessfully) MediaToolProcess.ObserveFault(errors);
        }
    }
}
