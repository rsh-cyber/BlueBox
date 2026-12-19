using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class IcnsFormats
{
    internal const string Tag = "ICNS";
    private const int MaxChunks = 8192;

    private sealed record Icon(int PointSize, int Scale = 1, string? Mask = null, int AlternateSize = 0)
    {
        internal bool Matches(int pixels) => pixels == PointSize * Scale || AlternateSize > 0 && pixels == AlternateSize;
    }

    private static readonly IReadOnlyDictionary<string, Icon> Icons = new Dictionary<string, Icon>(StringComparer.Ordinal)
    {
        ["is32"] = new(16, Mask: "s8mk"), ["il32"] = new(32, Mask: "l8mk"),
        ["ih32"] = new(48, Mask: "h8mk"), ["it32"] = new(128, Mask: "t8mk"),
        ["icp4"] = new(16), ["icp5"] = new(32), ["icp6"] = new(64, AlternateSize: 48),
        ["ic04"] = new(16), ["ic05"] = new(32), ["icsb"] = new(18),
        ["icsB"] = new(18, 2), ["sb24"] = new(24), ["SB24"] = new(24, 2),
        ["ic07"] = new(128), ["ic08"] = new(256), ["ic09"] = new(512), ["ic10"] = new(512, 2),
        ["ic11"] = new(16, 2), ["ic12"] = new(32, 2), ["ic13"] = new(128, 2), ["ic14"] = new(256, 2),
    };

    private sealed record Chunk(string Code, long Offset, long Length, int Index);
    private sealed record Picture(int Width, int Height, string Extension, string Encoding, byte[]? Png = null);

    internal static string? Candidate(ScanInventory scan, ScanFile file, byte[] head) =>
        file.Extension == ".icns" && head.AsSpan().StartsWith("icns"u8) ? Tag : null;

    internal static (int Count, string? Detail) Inspect(Stream input, string path, string tag, CancellationToken token)
    {
        int limited = 0;
        string? firstIssue = null;
        int count = Images(input, path, token, false, (_, _, issue) =>
        {
            limited++;
            firstIssue ??= issue;
        }).Count();
        if (count == 0)
            throw new NotSupportedException(firstIssue ?? "ICNS 没有可导出的图像分块。");
        string description = $"ICNS 已核对 {count:N0} 幅图像的分块范围";
        return (count, limited == 0 ? description : $"{description}；{limited:N0} 项限制，首项：{firstIssue}");
    }

    internal static IEnumerable<ResourceSlice> Read(string path, string tag, CancellationToken token,
        Action<string, string, string>? reject)
    {
        using var input = File.OpenRead(path);
        foreach (var image in Images(input, path, token, true, reject)) yield return image;
    }

    private static IEnumerable<ResourceSlice> Images(Stream input, string path, CancellationToken token, bool extract,
        Action<string, string, string>? reject)
    {
        var chunks = ReadDirectory(input, token);
        var masks = chunks.Where(chunk => IsMask(chunk.Code)).ToLookup(chunk => chunk.Code, StringComparer.Ordinal);
        var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in chunks)
        {
            token.ThrowIfCancellationRequested();
            if (IsMask(chunk.Code) || chunk.Code is "TOC " or "icnV" or "name" or "info") continue;
            if (!Icons.TryGetValue(chunk.Code, out var icon))
            {
                reject?.Invoke(path, $"{chunk.Code}@{chunk.Index}", $"ICNS {chunk.Code} 分块类型尚未支持。");
                continue;
            }

            Picture picture;
            try
            {
                picture = ReadPicture(input, chunk, icon, masks, path, token, extract, reject);
            }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException)
            {
                reject?.Invoke(path, $"{chunk.Code}@{chunk.Index}", error.Message);
                continue;
            }

            string stem = $"{chunk.Code}_{picture.Width / icon.Scale}x{picture.Height / icon.Scale}";
            if (icon.Scale > 1) stem += $"@{icon.Scale}x";
            int ordinal = names.GetValueOrDefault(stem) + 1;
            names[stem] = ordinal;
            string name = (ordinal == 1 ? stem : $"{stem}_{ordinal}") + picture.Extension;
            yield return new(path, name, chunk.Offset, chunk.Length, picture.Png, Tag)
            {
                OriginalName = chunk.Code,
                ArchiveIndex = chunk.Index,
                W = picture.Width,
                H = picture.Height,
                Role = "image",
                FrameInfo = $"{chunk.Code} · {icon.Scale}x · {picture.Encoding}"
            };
        }
    }

    private static List<Chunk> ReadDirectory(Stream input, CancellationToken token)
    {
        Span<byte> header = stackalloc byte[8];
        ArchiveMedia.Read(input, 0, input.Length, header, "ICNS 文件头");
        if (!header.StartsWith("icns"u8) || BinaryPrimitives.ReadUInt32BigEndian(header[4..]) != input.Length)
            throw new InvalidDataException("ICNS 文件签名或声明长度无效。");

        var result = new List<Chunk>();
        for (long position = 8; position < input.Length;)
        {
            token.ThrowIfCancellationRequested();
            if (result.Count == MaxChunks) throw new InvalidDataException("ICNS 分块数量超出预算。");
            ArchiveMedia.Read(input, position, input.Length, header, "ICNS 分块头");
            uint length = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
            if (length < 8 || length > input.Length - position)
                throw new InvalidDataException($"ICNS 分块在 0x{position:X} 处超出范围。");
            ReadOnlySpan<byte> rawCode = header[..4];
            string code = rawCode.IndexOfAnyExceptInRange((byte)32, (byte)126) < 0
                ? Encoding.ASCII.GetString(rawCode)
                : Convert.ToHexString(rawCode);
            result.Add(new(code, position + 8, length - 8, result.Count));
            position += length;
        }
        return result;
    }

    private static bool IsMask(string code) => code is "s8mk" or "l8mk" or "h8mk" or "t8mk";

    private static Picture ReadPicture(Stream input, Chunk chunk, Icon icon, ILookup<string, Chunk> masks,
        string path, CancellationToken token, bool extract, Action<string, string, string>? reject)
    {
        using var payload = new ArchiveWindow(input, chunk.Offset, chunk.Length);
        Span<byte> head = stackalloc byte[(int)Math.Min(26, payload.Length)];
        ArchiveMedia.Read(payload, 0, payload.Length, head, "ICNS 图像载荷");
        if (head.StartsWith(ArchiveMedia.PngMagic))
        {
            var (width, height, length) = ArchiveMedia.Png(payload, 0, payload.Length, token, checkCrc: extract);
            if (length != payload.Length || !ValidPngMode(head[24], head[25]))
                throw new InvalidDataException("ICNS PNG 的 IEND 范围或 IHDR 像素格式无效。");
            CheckSize(icon, width, height);
            return new(width, height, ".png", "原始 PNG");
        }
        if (Jpeg2000Formats.Signature(head) is { } jpegTag)
        {
            var jpeg = Jpeg2000Formats.Parse(payload, jpegTag, token);
            CheckSize(icon, jpeg.Width, jpeg.Height);
            return new(jpeg.Width, jpeg.Height, jpeg.Extension, "原始 JPEG 2000");
        }
        if (icon.Mask is not { } maskName)
            throw new NotSupportedException($"ICNS {chunk.Code} 的像素编码尚未支持。");

        int size = icon.PointSize;
        int pixels = size * size;
        int prefix = chunk.Code == "it32" ? 4 : 0;
        if (payload.Length < prefix + 1 || payload.Length > prefix + 6L * pixels)
            throw new InvalidDataException($"ICNS {chunk.Code} RGB RLE 长度无效。");
        byte[] data = new byte[(int)payload.Length];
        ArchiveMedia.Read(payload, 0, payload.Length, data, "ICNS RGB RLE");
        byte[] bgra = new byte[pixels * 4];
        if (data.Length == pixels * 4)
        {
            for (int i = 0; i < bgra.Length; i += 4)
            {
                bgra[i] = data[i + 3];
                bgra[i + 1] = data[i + 2];
                bgra[i + 2] = data[i + 1];
            }
        }
        else
        {
            DecodePlanes(data.AsSpan(prefix), bgra, pixels, token);
        }

        var mask = masks[maskName].Take(2).ToArray();
        bool alpha = mask.Length == 1 && mask[0].Length == pixels;
        if (!alpha)
            reject?.Invoke(path, $"{chunk.Code}@{chunk.Index}/{maskName}",
                $"ICNS {maskName} alpha 掩码缺失、重复或长度无效，已使用不透明 alpha。");
        if (alpha)
        {
            Span<byte> values = new byte[pixels];
            ArchiveMedia.Read(input, mask[0].Offset, input.Length, values, "ICNS alpha 掩码");
            for (int i = 0; i < pixels; i++) bgra[i * 4 + 3] = values[i];
        }
        else
        {
            for (int i = 0; i < pixels; i++) bgra[i * 4 + 3] = 255;
        }
        byte[]? png = extract ? PgdPng.Encode(new PgdRaster { Width = size, Height = size, Bgra = bgra }, token) : null;
        return new(size, size, ".png", alpha ? "经典 RGB + 8 位 alpha" : "经典 RGB + 不透明 alpha", png);
    }

    private static void CheckSize(Icon icon, int width, int height)
    {
        if (width != height || !icon.Matches(width))
            throw new InvalidDataException($"ICNS 图像尺寸 {width}×{height} 与分块类型不符。");
    }

    private static bool ValidPngMode(byte depth, byte color) => color switch
    {
        0 => depth is 1 or 2 or 4 or 8 or 16,
        3 => depth is 1 or 2 or 4 or 8,
        2 or 4 or 6 => depth is 8 or 16,
        _ => false
    };

    private static void DecodePlanes(ReadOnlySpan<byte> packed, Span<byte> bgra, int pixels, CancellationToken token)
    {
        int offset = 0;
        for (int channel = 2; channel >= 0; channel--)
        {
            int written = 0;
            while (written < pixels)
            {
                token.ThrowIfCancellationRequested();
                if (offset >= packed.Length) throw new InvalidDataException("ICNS RGB RLE 色平面截断。");
                byte lead = packed[offset++];
                bool repeated = lead >= 128;
                int count = repeated ? lead - 125 : lead + 1;
                int stored = repeated ? 1 : count;
                if (count > pixels - written || stored > packed.Length - offset)
                    throw new InvalidDataException("ICNS RGB RLE 游程超出色平面或载荷范围。");
                for (int i = 0; i < count; i++)
                    bgra[(written + i) * 4 + channel] = packed[offset + (repeated ? 0 : i)];
                offset += stored;
                written += count;
            }
        }
        if (offset != packed.Length) throw new InvalidDataException("ICNS RGB RLE 色平面后仍有多余载荷。");
    }
}
