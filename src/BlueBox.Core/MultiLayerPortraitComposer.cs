using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

public sealed record PortraitStackLayer(string Key, string Name, string ImagePath, int Left, int Top,
    int Opacity = 255, string? AssetId = null, string? LayerId = null);

public readonly record struct PortraitCanvas(int Left, int Top, int Width, int Height);

public static class MultiLayerPortraitComposer
{
    public const int MaxOffset = 32768;
    private const int MaxImageBytes = 128 * 1024 * 1024;
    private const int MaxNameLength = 70;
    private static ReadOnlySpan<byte> PngSignature => [137, 80, 78, 71, 13, 10, 26, 10];
    private static ReadOnlySpan<byte> PngEnd => [0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130];

    public static PortraitCanvas GetCanvas(IEnumerable<(int Left, int Top, int Width, int Height)> layers)
    {
        int minLeft = int.MaxValue, minTop = int.MaxValue;
        long maxRight = long.MinValue, maxBottom = long.MinValue;
        foreach (var (left, top, width, height) in layers)
        {
            ValidateOffset(left, top);
            if (width < 1 || height < 1) throw new InvalidDataException("图层宽高必须大于零。");
            minLeft = Math.Min(minLeft, left);
            minTop = Math.Min(minTop, top);
            maxRight = Math.Max(maxRight, (long)left + width);
            maxBottom = Math.Max(maxBottom, (long)top + height);
        }
        if (maxRight == long.MinValue) throw new InvalidDataException("请至少添加一个图层。");
        long canvasWidth = maxRight - minLeft, canvasHeight = maxBottom - minTop;
        if (canvasWidth * canvasHeight > PgdDecoder.MaxPixels)
            throw new InvalidDataException("联合画布超过 3200 万像素。");
        return new(minLeft, minTop, (int)canvasWidth, (int)canvasHeight);
    }

    internal enum LayerFormat { Png, Jpeg, Bitmap, Webp, AnimatedWebp, Fallback }
    internal readonly record struct LayerHeader(int Width, int Height, LayerFormat Format);

    /// <summary>Renders supported raster layers to PNG in stack order, from bottom to top.</summary>
    public static byte[] RenderPng(IReadOnlyList<PortraitStackLayer> layers, CancellationToken token = default) =>
        RenderPng(layers, ReadHeader, ReadLayer, token);

    internal static byte[] RenderPng(IReadOnlyList<PortraitStackLayer> layers,
        Func<string, CancellationToken, LayerHeader> readHeader,
        Func<string, LayerHeader, CancellationToken, PgdRaster> readLayer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Determine the union canvas, then blend layers in stack order.
        var rectangles = new (int Left, int Top, int Width, int Height)[layers.Count];
        var headers = new LayerHeader[layers.Count];
        for (int i = 0; i < layers.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var layer = layers[i];
            ValidateLayer(layer.Left, layer.Top, layer.Opacity);
            var header = readHeader(layer.ImagePath, token);
            headers[i] = header;
            rectangles[i] = (layer.Left, layer.Top, header.Width, header.Height);
        }
        var canvas = GetCanvas(rectangles);
        var result = new PgdRaster
        {
            Width = canvas.Width, Height = canvas.Height, Bgra = new byte[canvas.Width * canvas.Height * 4]
        };
        for (int i = 0; i < layers.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var layer = layers[i];
            if (layer.Opacity == 0) continue;
            var source = readLayer(layer.ImagePath, headers[i], token);
            DrawLayer(result, canvas, layer, headers[i], source, token);
        }
        return PgdPng.Encode(result, token);
    }

    public static long ComputeOpaqueWeight(PgdRaster raster) => ComputeOpaqueWeight(raster.Bgra);

    public static long ComputeOpaqueWeight(ReadOnlySpan<byte> bgra) => ComputeOpaqueWeight(bgra, CancellationToken.None);

    internal static long ComputeOpaqueWeight(ReadOnlySpan<byte> bgra, CancellationToken token)
    {
        if (bgra.Length % 4 != 0) throw new InvalidDataException("BGRA 像素数据不完整。");
        long weight = 0;
        const int blockBytes = 128 * 1024;
        while (!bgra.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            var block = bgra[..Math.Min(blockBytes, bgra.Length)];
            for (int at = 3; at < block.Length; at += 4) weight += block[at];
            bgra = bgra[block.Length..];
        }
        return weight;
    }

    public static IReadOnlyList<PortraitStackLayer> AutoSortLayers(IReadOnlyList<PortraitStackLayer> layers,
        Func<PortraitStackLayer, long> opaqueWeight) => layers.OrderByDescending(opaqueWeight).ToArray();

    public static string BuildSuggestedFileName(string characterName, IReadOnlyList<PortraitStackLayer> layers)
    {
        var name = new StringBuilder(Component(string.IsNullOrWhiteSpace(characterName) ? "立绘" : characterName));
        foreach (var layer in layers)
        {
            if (name.Length >= MaxNameLength) break;
            name.Append('_').Append(Component(string.IsNullOrWhiteSpace(layer.LayerId) ? layer.Name : layer.LayerId));
        }
        string stem = name.ToString(0, Math.Min(name.Length, MaxNameLength)).TrimEnd();
        if (stem.Length > 0 && char.IsHighSurrogate(stem[^1])) stem = stem[..^1].TrimEnd();
        if (stem.Length == 0) stem = "立绘";
        if (IsDeviceName(stem.ToUpperInvariant())) stem = "_" + stem;
        return stem + ".png";

        static string Component(string value) => SafeFiles.Slug(value).Replace('.', '_');
        static bool IsDeviceName(string upper) => upper is "CON" or "PRN" or "AUX" or "NUL" ||
            (upper.Length == 4 && (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal)) &&
                (char.IsDigit(upper[3]) || upper[3] is '¹' or '²' or '³'));
    }

    internal static void ValidateLayer(int left, int top, int opacity)
    {
        ValidateOffset(left, top);
        if (opacity is < 0 or > 255) throw new InvalidDataException("图层不透明度必须在 0 到 255 之间。");
    }

    private static void ValidateOffset(int left, int top)
    {
        if (left is < -MaxOffset or > MaxOffset || top is < -MaxOffset or > MaxOffset)
            throw new InvalidDataException("偏移超出当前支持范围。");
    }

    internal static LayerHeader ReadHeader(string path, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        Span<byte> buffer = stackalloc byte[26];
        if (input.Length is < 8 or > MaxImageBytes) throw new InvalidDataException("合成图层长度超出范围。");
        var header = buffer[..input.ReadAtLeast(buffer, buffer.Length, false)];
        if (header.StartsWith(PngSignature)) return ReadPngHeader(header);
        if (header.Length >= 3 && header[0] == 0xff && header[1] == 0xd8 && header[2] == 0xff)
        {
            var (width, height) = HgJpeg.Dimensions(ReadLayerBytes(input, token));
            return new(width, height, LayerFormat.Jpeg);
        }
        if (header.StartsWith("BM"u8))
        {
            if (header.Length < 26) throw new InvalidDataException("合成图层 BMP 文件头不完整。");
            int dibSize = BinaryPrimitives.ReadInt32LittleEndian(header[14..]);
            if (dibSize == 12)
                return new(BinaryPrimitives.ReadUInt16LittleEndian(header[18..]), BinaryPrimitives.ReadUInt16LittleEndian(header[20..]), LayerFormat.Bitmap);
            if (dibSize < 40 || dibSize > input.Length - 14) throw new NotSupportedException("此 BMP 头布局需要使用桌面图像解码器。");
            int bitmapHeight = BinaryPrimitives.ReadInt32LittleEndian(header[22..]);
            if (bitmapHeight == int.MinValue) throw new InvalidDataException("合成图层 BMP 高度无效。");
            return new(BinaryPrimitives.ReadInt32LittleEndian(header[18..]), Math.Abs(bitmapHeight), LayerFormat.Bitmap);
        }
        if (header.StartsWith("RIFF"u8) && header.Length >= 12 && header[8..12].SequenceEqual("WEBP"u8))
        {
            var (width, height, animated) = WebpImages.ReadInfo(path, token);
            return new(width, height, animated ? LayerFormat.AnimatedWebp : LayerFormat.Webp);
        }
        throw new NotSupportedException("无头合成支持 PNG、BMP、JPEG 和 WebP。此图层可尝试在桌面端合成。");
    }

    private static LayerHeader ReadPngHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 24 || BinaryPrimitives.ReadInt32BigEndian(header[8..]) != 13 || !header[12..16].SequenceEqual("IHDR"u8))
            throw new InvalidDataException("合成图层 PNG 文件头无效。");
        return new(BinaryPrimitives.ReadInt32BigEndian(header[16..]), BinaryPrimitives.ReadInt32BigEndian(header[20..]), LayerFormat.Png);
    }

    internal static void ValidateRenderedPng(ReadOnlySpan<byte> data)
    {
        const int minimumFramingBytes = 8 + 25 + 12 + 12;
        if (data.Length < minimumFramingBytes || !data.StartsWith(PngSignature) || !data.EndsWith(PngEnd))
            throw new InvalidDataException("渲染器未返回完整的 PNG 文件。");
        var header = ReadPngHeader(data);
        if (header.Width < 1 || header.Height < 1 || (long)header.Width * header.Height > PgdDecoder.MaxPixels)
            throw new InvalidDataException("输出 PNG 尺寸无效或超过 3200 万像素。");
    }

    internal static PgdRaster ReadPng(string path, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[8];
        ValidatePngLength(input.Length);
        input.ReadExactly(magic);
        RequirePngSignature(magic);
        token.ThrowIfCancellationRequested();
        var bytes = new byte[(int)input.Length];
        input.Position = 0;
        input.ReadExactly(bytes);
        return WrappedPictures.DecodePngPixels(bytes, token);
    }

    private static void ValidatePngLength(long length)
    {
        if (length is < 33 or > MaxImageBytes) throw new InvalidDataException("合成图层长度超出范围。");
    }

    private static void RequirePngSignature(ReadOnlySpan<byte> magic)
    {
        if (!magic.SequenceEqual(PngSignature))
            throw new NotSupportedException("无头合成配方使用 PNG 图层；其他图层可在桌面端合成。");
    }

    private static byte[] ReadLayerBytes(FileStream input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (input.Length is < 8 or > MaxImageBytes) throw new InvalidDataException("合成图层长度超出范围。");
        input.Position = 0;
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    internal static PgdRaster ReadLayer(string path, LayerHeader header, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        byte[] data = ReadLayerBytes(input, token);
        return header.Format switch
        {
            LayerFormat.Png => WrappedPictures.DecodePngPixels(data, token, allowAlignedZeroPadding: true),
            LayerFormat.Webp => KirikiriMedia.DecodeStaticWebp(data, (header.Width, header.Height), token),
            LayerFormat.AnimatedWebp => WrappedPictures.DecodePngPixels(WebpImages.PreviewEmbedded(data, token), token),
            LayerFormat.Jpeg or LayerFormat.Bitmap => new()
            {
                Width = header.Width, Height = header.Height,
                Bgra = header.Format == LayerFormat.Jpeg ? HgJpeg.Read(data, header.Width, header.Height) :
                    HgJpeg.Decode(data, header.Width, header.Height)
            },
            _ => throw new NotSupportedException("此图层需要使用桌面图像解码器。")
        };
    }

    private static void DrawLayer(PgdRaster result, PortraitCanvas canvas, PortraitStackLayer layer, LayerHeader header,
        PgdRaster source, CancellationToken token)
    {
        var (width, height) = (header.Width, header.Height);
        if (source.Width != width || source.Height != height) throw new IOException("合成图层尺寸已变化，请重新加载图层。");
        int left = layer.Left - canvas.Left, top = layer.Top - canvas.Top;
        for (int row = 0; row < height; row++)
        {
            token.ThrowIfCancellationRequested();
            int src = row * width * 4;
            int at = ((top + row) * canvas.Width + left) * 4;
            for (int column = 0; column < width; column++, src += 4, at += 4)
            {
                int alpha = (source.Bgra[src + 3] * layer.Opacity + 127) / 255;
                if (alpha > 0) BlendPixel(result.Bgra, at, source.Bgra, src, alpha);
            }
        }
    }

    internal static void BlendPixel(byte[] destination, int at, byte[] source, int src, int sourceAlpha)
    {
        int destinationAlpha = destination[at + 3];
        if (sourceAlpha == 255 || destinationAlpha == 0)
        {
            destination[at] = source[src];
            destination[at + 1] = source[src + 1];
            destination[at + 2] = source[src + 2];
            destination[at + 3] = (byte)sourceAlpha;
            return;
        }
        // The color channels are stored as straight BGRA, so divide by the combined alpha weight.
        int sourceWeight = sourceAlpha * 255;
        int destinationWeight = destinationAlpha * (255 - sourceAlpha);
        int total = sourceWeight + destinationWeight;
        for (int channel = 0; channel < 3; channel++)
            destination[at + channel] = (byte)((source[src + channel] * sourceWeight +
                destination[at + channel] * destinationWeight + total / 2) / total);
        destination[at + 3] = (byte)((total + 127) / 255);
    }
}
