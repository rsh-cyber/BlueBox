using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private sealed record GaleLayout(int Width, int Height, int Depth, int Compression,
        int BlockWidth, int BlockHeight, byte[] Palette);

    internal sealed record GaleXFrame(int Offset, int Length, int Width, int Height, int Depth,
        int Compression, int BlockWidth, int BlockHeight, byte[] Palette, bool HasAlpha);

    private static string? LiveMakerImageCandidate(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith("GaleX200"u8)) return "GAL/X200";
        if (header.Length >= 11 && header.StartsWith("Gale10"u8) && header[6] is >= (byte)'3' and <= (byte)'7')
            return "GAL";
        return null;
    }

    private static (byte[] Body, string Ext) ReadLiveMakerGal(byte[] input, CancellationToken token, bool singleRaster = false)
    {
        Need(LiveMakerImageCandidate(input) == "GAL");
        int headerSize = I(input, 7), version = input[6] - '0' + 100;
        Need(headerSize is >= 40 and <= 256 && headerSize <= input.Length - 11 && I(input, 11) == version &&
            I(input, 27) > 0 && input[32] == 0);
        int compression = input[33], blockWidth = I(input, 39), blockHeight = I(input, 43);
        var frame = new PictureCommands(input.AsSpan(11 + headerSize));
        _ = frame.Read(frame.Int32());
        _ = frame.Read(13);
        int layers = frame.Int32();
        int width = frame.Int32(), height = frame.Int32(), depth = frame.Int32();
        Need(layers is > 0 and <= 1024 && width == I(input, 15) && height == I(input, 19) && depth == I(input, 23));
        if (singleRaster && (I(input, 27) != 1 || layers != 1)) throw MultipleRasters();
        Need(depth is 8 or 24 or 32);
        byte[] palette = [];
        if (depth == 8)
        {
            // Binary Gale uses a complete BGRX table. The shared pixel reader takes an RGB table.
            var bgrx = frame.Read(256 * 4);
            palette = new byte[256 * 3];
            for (int i = 0; i < 256; i++)
            {
                palette[i * 3] = bgrx[i * 4 + 2];
                palette[i * 3 + 1] = bgrx[i * 4 + 1];
                palette[i * 3 + 2] = bgrx[i * 4];
            }
        }
        var layout = new GaleLayout(width, height, depth, compression, blockWidth, blockHeight, palette);
        PgdRaster? image = null;
        for (int i = 0; i < layers; i++)
        {
            token.ThrowIfCancellationRequested();
            _ = frame.Read(18);
            _ = frame.Read(frame.Int32());
            if (version >= 107) _ = frame.Byte();
            var plane = frame.Read(frame.Int32());
            var alpha = frame.Read(frame.Int32());
            if (image == null) image = DecodeGalePixels(layout, plane, alpha, token);
        }
        return Encode(width, height, image!.Bgra, token);
    }

    internal static GaleXFrame[] ReadGaleXFrames(ReadOnlySpan<byte> input, CancellationToken token, bool singleRaster = false)
    {
        Need(input.Length > 12 && input.StartsWith("GaleX200"u8));
        int headerSize = I(input, 8);
        Need(headerSize is > 0 and <= 2 * 1024 * 1024 && headerSize <= input.Length - 12);
        byte[] header;
        using (var compressed = new MemoryStream(input.Slice(12, headerSize).ToArray(), false))
        using (var zlib = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionMode.Decompress))
        {
            using var sink = new MemoryStream();
            var chunk = new byte[32768];
            int read;
            while ((read = zlib.Read(chunk, 0, chunk.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                Need(read <= 2 * 1024 * 1024 - sink.Length);
                sink.Write(chunk, 0, read);
            }
            header = sink.ToArray();
        }
        string xml = Encoding.UTF8.GetString(header).TrimStart('\ufeff');
        xml = Regex.Replace(xml, @"<Frame\s+[^>]*>", "<Frame>",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        XElement root;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 2 * 1024 * 1024
            });
            root = XElement.Load(reader);
        }
        catch (XmlException e) { throw new InvalidDataException("GaleX 帧索引 XML 无效。", e); }
        Need(root.Name == "Frames" && GaleAttribute(root, "Version") >= 103 && GaleAttribute(root, "Randomized") == 0);
        int count = GaleAttribute(root, "Count"), compression = GaleAttribute(root, "CompType");
        int blockWidth = GaleAttribute(root, "BlockWidth"), blockHeight = GaleAttribute(root, "BlockHeight");
        int w = GaleAttribute(root, "Width"), h = GaleAttribute(root, "Height"), depth = GaleAttribute(root, "Bpp");
        _ = PixelCount(w, h);
        Need(count is > 0 and <= 4096 && compression is 0 or 1 && depth is 8 or 24 or 32);
        if (singleRaster && count != 1) throw MultipleRasters();
        var frames = new GaleXFrame[count];
        int cursor = 12 + headerSize, at = 0;
        foreach (var frame in root.Elements("Frame"))
        {
            token.ThrowIfCancellationRequested();
            var layers = frame.Element("Layers") ?? throw new InvalidDataException("GaleX 帧没有图层。");
            int layerCount = GaleAttribute(layers, "Count");
            Need(at < count && layerCount is > 0 and <= 1024 && GaleAttribute(layers, "Width") == w &&
                GaleAttribute(layers, "Height") == h && GaleAttribute(layers, "Bpp") == depth);
            if (singleRaster && layerCount != 1) throw MultipleRasters();
            byte[] palette = [];
            if (depth == 8)
            {
                var rgb = layers.Element("RGB")?.Value.Trim();
                Need(rgb is { Length: > 0 and <= 1536 } && rgb.Length % 6 == 0);
                try { palette = Convert.FromHexString(rgb!); }
                catch (FormatException e) { throw new InvalidDataException("GaleX 调色板无效。", e); }
            }
            int offset = cursor, layerNumber = 0;
            bool hasAlpha = false;
            foreach (var layer in layers.Elements("Layer"))
            {
                token.ThrowIfCancellationRequested();
                bool alpha = GaleAttribute(layer, "AlphaOn") != 0;
                cursor = GaleLayerEnd(input, cursor);
                if (alpha) cursor = GaleLayerEnd(input, cursor);
                if (layerNumber++ == 0) hasAlpha = alpha;
            }
            Need(layerNumber == layerCount);
            frames[at++] = new(offset, cursor - offset, w, h, depth, compression, blockWidth, blockHeight, palette, hasAlpha);
        }
        Need(at == count);
        return frames;
    }

    private static int GaleAttribute(XElement element, string name)
    {
        if (!int.TryParse(element.Attribute(name)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            throw new InvalidDataException("GaleX 帧字段无效 " + name);
        return value;
    }

    private static int GaleLayerEnd(ReadOnlySpan<byte> input, int at)
    {
        Need(at <= input.Length - 4);
        int size = I(input, at);
        Need(size > 0 && size <= input.Length - at - 4);
        return at + 4 + size;
    }

    private static (byte[] Body, string Ext) ReadLiveMakerGalX(byte[] input, CancellationToken token, bool singleRaster = false)
    {
        var frame = ReadGaleXFrames(input, token, singleRaster)[0];
        var image = DecodeGaleXFrame(input.AsSpan(frame.Offset, frame.Length), frame, token);
        return Encode(image.Width, image.Height, image.Bgra, token);
    }

    internal static PgdRaster DecodeGaleXFrame(ReadOnlySpan<byte> data, GaleXFrame frame, CancellationToken token)
    {
        var source = new PictureCommands(data);
        var colors = source.Read(source.Int32());
        var alpha = frame.HasAlpha ? source.Read(source.Int32()) : ReadOnlySpan<byte>.Empty;
        return DecodeGalePixels(new(frame.Width, frame.Height, frame.Depth, frame.Compression,
            frame.BlockWidth, frame.BlockHeight, frame.Palette), colors, alpha, token);
    }

    private static PgdRaster DecodeGalePixels(GaleLayout layout, ReadOnlySpan<byte> color,
        ReadOnlySpan<byte> alpha, CancellationToken token)
    {
        int w = layout.Width, h = layout.Height, scale = layout.Depth / 8;
        int count = PixelCount(w, h), stride = (w * scale + 3) & ~3, alphaStride = (w + 3) & ~3;
        var main = ReadGalePlane(layout, color, scale, stride, token);
        ReadOnlySpan<byte> mask = alpha.IsEmpty ? [] : ReadGalePlane(layout, alpha, 1, alphaStride, token);
        var pixels = new byte[count * 4];
        for (int row = 0; row < h; row++)
        {
            token.ThrowIfCancellationRequested();
            for (int col = 0; col < w; col++)
            {
                int from = row * stride + col * scale, to = (row * w + col) * 4;
                if (scale == 1)
                {
                    int entry = main[from] * 3;
                    Need(entry <= layout.Palette.Length - 3);
                    pixels[to] = layout.Palette[entry + 2];
                    pixels[to + 1] = layout.Palette[entry + 1];
                    pixels[to + 2] = layout.Palette[entry];
                }
                else
                    main.Slice(from, 3).CopyTo(pixels.AsSpan(to));
                pixels[to + 3] = mask.IsEmpty ? (byte)255 : mask[row * alphaStride + col];
            }
        }
        return new() { Width = w, Height = h, Bgra = pixels };
    }

    private static ReadOnlySpan<byte> ReadGalePlane(GaleLayout layout, ReadOnlySpan<byte> color, int scale, int stride,
        CancellationToken token)
    {
        Need(!color.IsEmpty && layout.Compression is 0 or 1);
        int height = layout.Height, width = layout.Width, size = checked(stride * height);
        int bw = layout.BlockWidth, bh = layout.BlockHeight;
        bool blocked = bw > 0 && bh > 0;
        if (layout.Compression == 0)
            color = LegacyCompression.Inflate(color, token, blocked ? null : size);
        if (!blocked)
        {
            Need(color.Length == size);
            return color;
        }

        Need(bw <= 65536 && bh <= 65536);
        int columns = (width + bw - 1) / bw, rows = (height + bh - 1) / bh;
        int blocks = checked(columns * rows);
        Need(blocks <= color.Length / 8);
        var entries = color[..(blocks * 8)];
        var literals = new PictureCommands(color[(blocks * 8)..]);
        var restored = new byte[size];
        for (int i = 0; i < blocks; i++)
        {
            token.ThrowIfCancellationRequested();
            int x = (i % columns) * bw, y = (i / columns) * bh;
            int w = Math.Min(bw, width - x), h = Math.Min(bh, height - y);
            int fromX = 0, fromY = 0, mode = I(entries, i * 8), block = I(entries, i * 8 + 4);
            Need(mode == -1 || mode == -2 && block >= 0 && block < i);
            if (mode == -2)
            {
                fromX = (block % columns) * bw;
                fromY = (block / columns) * bh;
                Need(w <= width - fromX && h <= height - fromY);
            }
            for (int row = 0; row < h; row++)
            {
                var source = mode == -1 ? literals.Read(w * scale) :
                    restored.AsSpan((fromY + row) * stride + fromX * scale, w * scale);
                source.CopyTo(restored.AsSpan((y + row) * stride + x * scale));
            }
        }
        return restored;
    }
}
