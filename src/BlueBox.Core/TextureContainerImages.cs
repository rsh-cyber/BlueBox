using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? TextureContainerCandidate(ReadOnlySpan<byte> head, string extension)
    {
        if (head.StartsWith("YDG\0YU-RIS"u8)) return "YDG";
        if (extension == ".atx" && head.StartsWith("PK\x03\x04"u8)) return "ATX";
        return null;
    }

    private static int BroccoliGrpStream(ReadOnlySpan<byte> head)
    {
        int end = Math.Min(2048, head.Length) - 1;
        for (int i = 0; i < end; i++)
            if (head[i] == 0x78 && head[i + 1] is 0x01 or 0x9c or 0xda)
                return i;
        return -1;
    }

    private static (byte[] Body, string Ext) ReadBroccoliGrp(byte[] input, CancellationToken token)
    {
        int at = BroccoliGrpStream(input);
        Need(at >= 0);
        var raw = LegacyCompression.Inflate(input.AsSpan(at), token);
        if (raw.Length == 307200)
        {
            var bgra = new byte[raw.Length * 4];
            for (int i = 0; i < raw.Length; i++)
            {
                if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                bgra[4 * i] = bgra[4 * i + 1] = bgra[4 * i + 2] = raw[i];
                bgra[4 * i + 3] = 255;
            }
            return Encode(640, 480, bgra, token);
        }
        (int width, int height) = raw.Length switch
        {
            1920000 => (800, 600),
            1228800 => (640, 480),
            1536000 => (800, 480),
            768000 => (640, 400),
            96000 => (200, 120),
            _ => (0, 0),
        };
        ReadOnlySpan<byte> pixels = raw;
        if (width == 0)
        {
            Need(raw.Length >= 8);
            width = U(raw, 0);
            height = U(raw, 2);
            pixels = pixels[4..];
        }
        return Raster(width, height, pixels, 4, false, false, token);
    }

    private static (byte[] Body, string Ext) ReadCatSystemAtlas(byte[] input, CancellationToken token)
    {
        using var zip = new ZipArchive(new MemoryStream(input, false), ZipArchiveMode.Read);
        Need(zip.Entries.Count is > 1 and <= 4096);
        byte[] layout = AtlasEntry(zip.GetEntry("atlas.json"), 2 * 1024 * 1024);
        JsonDocument document;
        try { document = JsonDocument.Parse(layout); }
        catch (JsonException e) { throw new InvalidDataException("ATX 图集目录无效。", e); }
        using (document)
        {
            var canvas = AtlasProperty(document.RootElement, "Canvas");
            int width = AtlasInteger(canvas, "Width"), height = AtlasInteger(canvas, "Height");
            byte[] output = new byte[PixelCount(width, height) * 4];
            var blocks = AtlasProperty(document.RootElement, "Block");
            Need(blocks.ValueKind == JsonValueKind.Array && blocks.GetArrayLength() > 0);
            var meshes = AtlasProperty(blocks[0], "Mesh");
            Need(meshes.ValueKind == JsonValueKind.Array && meshes.GetArrayLength() is > 0 and <= 16384);
            var textures = new Dictionary<int, PgdRaster>();
            long texturePixels = 0;
            foreach (var mesh in meshes.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                int tex = AtlasInteger(mesh, "texNo");
                Need(tex >= 0);
                if (!textures.TryGetValue(tex, out var texture))
                {
                    var png = zip.GetEntry(FormattableString.Invariant($"tex{tex}.png"));
                    if (png != null)
                    {
                        texture = WrappedPictures.DecodePngPixels(AtlasEntry(png, MaxBytes), token);
                    }
                    else
                    {
                        var jpeg = AtlasEntry(zip.GetEntry(FormattableString.Invariant($"tex{tex}.jpg")), MaxBytes);
                        var (w, h) = HgJpeg.Dimensions(jpeg);
                        _ = PixelCount(w, h);
                        texture = new PgdRaster { Width = w, Height = h, Bgra = HgJpeg.Decode(jpeg, w, h) };
                    }
                    texturePixels += (long)texture.Width * texture.Height;
                    Need(texturePixels <= MaxPixels);
                    textures.Add(tex, texture);
                }
                int x = AtlasInteger(mesh, "viewX"), y = AtlasInteger(mesh, "viewY");
                int destX = AtlasInteger(mesh, "srcOffsetX"), destY = AtlasInteger(mesh, "srcOffsetY");
                int cols = AtlasInteger(mesh, "width"), rows = AtlasInteger(mesh, "height");
                Need(x >= 0 && y >= 0 && destX >= 0 && destY >= 0 && cols > 0 && rows > 0 &&
                    cols <= texture.Width - x && rows <= texture.Height - y && cols <= width - destX && rows <= height - destY);
                for (int i = 0; i < rows; i++)
                {
                    token.ThrowIfCancellationRequested();
                    texture.Bgra.AsSpan(4 * ((y + i) * texture.Width + x), 4 * cols)
                        .CopyTo(output.AsSpan(4 * ((destY + i) * width + destX), 4 * cols));
                }
            }
            return Encode(width, height, output, token);
        }
    }

    private static JsonElement AtlasProperty(JsonElement item, string name)
    {
        if (item.ValueKind == JsonValueKind.Object)
            foreach (var property in item.EnumerateObject())
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        throw new InvalidDataException("ATX 图集缺少字段 " + name);
    }

    private static int AtlasInteger(JsonElement item, string name)
    {
        var value = AtlasProperty(item, name);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double number) ||
            !double.IsFinite(number) || number < int.MinValue || number > int.MaxValue)
            throw new InvalidDataException("ATX 图集坐标超出范围。");
        return (int)number;
    }

    private static byte[] AtlasEntry(ZipArchiveEntry? entry, int limit)
    {
        if (entry == null || entry.Length <= 0 || entry.Length > limit)
            throw new InvalidDataException("ATX 图集条目缺失或超出范围。");
        using var stream = entry.Open();
        var bytes = new byte[(int)entry.Length];
        stream.ReadExactly(bytes);
        Need(stream.ReadByte() == -1);
        return bytes;
    }

    private static (byte[] Body, string Ext) ReadYuRisYdg(byte[] input, CancellationToken token)
    {
        Need(input.Length >= 68 && input.AsSpan().StartsWith("YDG\0YU-RIS"u8));
        int width = U(input, 32), height = U(input, 34);
        int start = I(input, 16);
        Need(start >= 48 && start <= input.Length - 20);
        int count = I(input, start);
        Need(count is > 0 and <= 65536 && (long)count * 16 <= input.Length - start - 4);
        int dataStarts = start + 4 + count * 16;
        var output = new byte[PixelCount(width, height) * 4];
        long decodedPixels = 0;
        int y = 0;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = input.AsSpan(start + 4 + i * 16, 16);
            int pos = I(row, 0), size = I(row, 4), x = U(row, 8), rows = U(row, 10);
            Need(pos >= dataStarts && pos <= input.Length && size >= 14 && size <= input.Length - pos &&
                rows > 0 && rows <= height - y && x < width);
            var data = input.AsSpan(pos, size);
            PgdRaster tile;
            if (data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8))
            {
                var webp = data.ToArray();
                var shape = KirikiriMedia.StaticWebpSize(webp);
                Need(shape.Height <= rows && (long)shape.Width * shape.Height <= MaxPixels - decodedPixels);
                tile = KirikiriMedia.DecodeStaticWebp(webp, shape, token);
            }
            else
            {
                Need(data.StartsWith("qoif"u8));
                int w = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                int h = BinaryPrimitives.ReadInt32BigEndian(data[8..]);
                Need(h <= rows && PixelCount(w, h) <= MaxPixels - decodedPixels);
                tile = ReadYdgQoi(data, w, h, token);
            }
            decodedPixels += (long)tile.Width * tile.Height;
            int cols = Math.Min(tile.Width, width - x);
            for (int rowNumber = 0; rowNumber < tile.Height; rowNumber++)
            {
                token.ThrowIfCancellationRequested();
                tile.Bgra.AsSpan(4 * rowNumber * tile.Width, cols * 4)
                    .CopyTo(output.AsSpan(4 * ((y + rowNumber) * width + x), cols * 4));
            }
            y += rows;
        }
        return Encode(width, height, output, token);
    }

    private readonly record struct QoiColor(byte R, byte G, byte B, byte A)
    {
        internal int Slot => (R * 3 + G * 5 + B * 7 + A * 11) & 63;
        internal QoiColor Delta(int r, int g, int b) => new(
            unchecked((byte)(R + r)), unchecked((byte)(G + g)), unchecked((byte)(B + b)), A);
    }

    private static PgdRaster ReadYdgQoi(ReadOnlySpan<byte> input, int width, int height, CancellationToken token)
    {
        Need(input.Length >= 22 && input[12] is 3 or 4 && input[13] <= 1 &&
            input[^8..].SequenceEqual("\0\0\0\0\0\0\0\x01"u8));
        var reader = new PictureCommands(input[14..^8]);
        int count = PixelCount(width, height);
        var result = new byte[count * 4];
        var index = new QoiColor[64];
        QoiColor color = new(0, 0, 0, 255);
        for (int written = 0; written < count;)
        {
            if ((written & 0x3fff) < 64) token.ThrowIfCancellationRequested();
            int op = reader.Byte();
            int run = 1;
            if (op == 0xfe)
                color = new((byte)reader.Byte(), (byte)reader.Byte(), (byte)reader.Byte(), color.A);
            else if (op == 0xff)
                color = new((byte)reader.Byte(), (byte)reader.Byte(), (byte)reader.Byte(), (byte)reader.Byte());
            else
            {
                switch (op >> 6)
                {
                    case 0: color = index[op]; break;
                    case 1: color = color.Delta(((op >> 4) & 3) - 2, ((op >> 2) & 3) - 2, (op & 3) - 2); break;
                    case 2:
                        int green = (op & 63) - 32, pair = reader.Byte();
                        color = color.Delta(green + (pair >> 4) - 8, green, green + (pair & 15) - 8);
                        break;
                    case 3: run += op & 63; break;
                }
            }
            index[color.Slot] = color;
            Need(run <= count - written);
            for (int end = written + run; written < end; written++)
            {
                result[4 * written] = color.B;
                result[4 * written + 1] = color.G;
                result[4 * written + 2] = color.R;
                result[4 * written + 3] = color.A;
            }
        }
        Need(reader.AtEnd);
        return new() { Width = width, Height = height, Bgra = result };
    }
}
