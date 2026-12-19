namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? DescriptorRasterCandidate(ReadOnlySpan<byte> head, string extension, long length)
    {
        if (length >= 28 && (head.StartsWith("dcf "u8) || head.StartsWith("pcf "u8))) return "DCF";
        if (head.Length >= 36 && head.StartsWith("CRXD"u8) && head[32..].StartsWith("CRXG"u8)) return "CRXD";
        if (length >= 48 && head.StartsWith("ISM IMAGEFILE\0"u8)) return "ISG";
        if (LooksLikeEushullyAgf(head, extension, length)) return "AGF";
        if (extension == ".ipt" && length <= 128 * 1024 && ArtemisDescriptorHeader(head)) return "IPT";
        return null;
    }

    private static bool LooksLikeEushullyAgf(ReadOnlySpan<byte> head, string extension, long length)
    {
        if (head.Length < 24 || I(head, 4) is not (1 or 2) ||
            (!head.StartsWith("ACGF"u8) && (extension != ".agf" || I(head, 0) != 0)))
            return false;
        int expanded = I(head, 12), packed = I(head, 20);
        return expanded is >= 32 and <= MaxBytes && packed > 0 && 36L + packed < length;
    }

    private static byte[] ReadEushullyAgfSection(ReadOnlySpan<byte> data, int pos, int packed, int expanded,
        CancellationToken token)
    {
        Need(packed > 0 && expanded is > 0 and <= MaxBytes && pos <= data.Length - packed);
        var source = data.Slice(pos, packed);
        return packed == expanded ? source.ToArray() :
            LegacyCompression.Lzss(source, token, expanded, budget: MaxBytes);
    }

    private static (byte[] Body, string Ext) ReadEushullyAgf(ReadOnlySpan<byte> data, string extension, CancellationToken token)
    {
        Need(LooksLikeEushullyAgf(data, extension, data.Length));
        int kind = I(data, 4), headerLength = I(data, 20);
        var header = ReadEushullyAgfSection(data, 24, headerLength, I(data, 12), token);
        int width = I(header, 20), height = I(header, 24), depth = U(header, 30);
        int count = PixelCount(width, height);
        Need(depth is 4 or 8 or 24 or 32);
        int rowBytes = (width * depth + 7) / 8;
        int pitch = (rowBytes + 3) & ~3;
        int pos = 24 + headerLength;
        int bitmapBytes = I(data, pos + 4), bitmapPacked = I(data, pos + 8);
        Need(bitmapBytes == (long)pitch * height);
        pos += 12;
        var source = ReadEushullyAgfSection(data, pos, bitmapPacked, bitmapBytes, token);
        pos += bitmapPacked;

        byte[]? alpha = null;
        if (kind == 2 && pos < data.Length)
        {
            Need(pos <= data.Length - 36 && data[pos..].StartsWith("ACIF"u8) && I(data, pos + 28) == count);
            int packed = I(data, pos + 32);
            pos += 36;
            alpha = ReadEushullyAgfSection(data, pos, packed, count, token);
            pos += packed;
        }
        Need(pos == data.Length);
        int channels = depth / 8;
        int paletteColors = depth < 16 ? 1 << depth : 0;
        if (paletteColors != 0)
            Need(header.Length >= 56 + paletteColors * 4);
        var output = new byte[count * 4];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = source.AsSpan((height - 1 - y) * pitch, rowBytes);
            for (int x = 0; x < width; x++)
            {
                int index = y * width + x;
                var pixel = output.AsSpan(index * 4, 4);
                if (paletteColors != 0)
                {
                    int color = depth == 8 ? row[x] : (row[x >> 1] >> (4 * (1 - (x & 1)))) & 15;
                    header.AsSpan(56 + color * 4, 3).CopyTo(pixel);
                }
                else
                {
                    row.Slice(x * channels, 3).CopyTo(pixel);
                }
                pixel[3] = alpha != null ? alpha[index] : (byte)255;
            }
        }
        return Encode(width, height, output, token);
    }

    private static (byte[] Body, string Ext) ReadIsmIsg(ReadOnlySpan<byte> input, CancellationToken token)
    {
        const int start = 48 + 1024;
        Need(input.Length > start && input.StartsWith("ISM IMAGEFILE\0"u8));
        int flavor = input[16], packed = I(input, 17);
        int width = U(input, 29), height = U(input, 31), count = PixelCount(width, height);
        Need(flavor is 0x10 or 0x21 && packed == input.Length - start && I(input, 21) == count);
        var indexes = new byte[count];
        var source = input[start..];
        var dictionary = new byte[2048];
        int pos = 0, written = 0, window = 2039;
        while (pos < source.Length)
        {
            token.ThrowIfCancellationRequested();
            int flags = DescriptorByte(source, ref pos);
            for (int bit = 0; bit < 8 && pos < source.Length; bit++)
            {
                Need(written < indexes.Length);
                if (flavor == 0x10)
                {
                    byte value = DescriptorByte(source, ref pos);
                    int repeat = (flags & (1 << bit)) == 0 ? 1 : DescriptorByte(source, ref pos) + 2;
                    Need(repeat <= indexes.Length - written);
                    indexes.AsSpan(written, repeat).Fill(value);
                    written += repeat;
                }
                else if ((flags & (0x80 >> bit)) == 0)
                {
                    byte value = DescriptorByte(source, ref pos);
                    indexes[written++] = value;
                    dictionary[window++ & 2047] = value;
                }
                else
                {
                    int hi = DescriptorByte(source, ref pos);
                    int slot = ((hi & 7) << 8) | DescriptorByte(source, ref pos);
                    int repeat = (hi >> 3) + 3;
                    Need(repeat <= indexes.Length - written);
                    for (int j = 0; j < repeat; j++)
                    {
                        byte value = dictionary[slot++ & 2047];
                        dictionary[window++ & 2047] = value;
                        indexes[written++] = value;
                    }
                }
            }
        }
        Need(written == count);
        var palette = input.Slice(48, 1024).ToArray();
        for (int i = 3; i < palette.Length; i += 4) palette[i] = 255;
        return FromPalette(width, height, indexes, palette, width, token, true);
    }

    internal static (byte[] Body, string Ext) ReadAliceDcf(byte[] data, string? directory, CancellationToken token)
    {
        var span = data.AsSpan();
        bool canvas = span.StartsWith("pcf "u8);
        Need(data.Length >= 28 && (canvas || span.StartsWith("dcf "u8)) && I(data, 8) == 1);
        int width = I(data, 12), height = I(data, 16), count = PixelCount(width, height);
        int nameLength = I(data, 24), header = I(data, 4);
        Need(nameLength is > 0 and <= 1024 && header >= 20 + nameLength && header <= data.Length - 16);
        int start = 8 + header, x = 0, y = 0;
        PgdRaster? overlay = null;
        byte[]? mask = null;
        bool useAlpha = false;
        while (start < data.Length)
        {
            token.ThrowIfCancellationRequested();
            Need(start <= data.Length - 8);
            var tag = span.Slice(start, 4);
            int bytes = I(span, start + 4);
            start += 8;
            Need(bytes >= 0 && bytes <= data.Length - start);
            var block = span.Slice(start, bytes);
            if (tag.SequenceEqual("dfdl"u8))
            {
                Need(mask == null && block.Length >= 5);
                int expanded = I(block, 0);
                int slots = (width / 16) * (height / 16);
                Need(expanded == 4 + slots);
                mask = LegacyCompression.Inflate(block[4..], token, expanded);
            }
            else if (tag.SequenceEqual("ptdl"u8))
            {
                Need(block.Length == 8);
                x = I(block, 0); y = I(block, 4);
            }
            else if (tag.SequenceEqual("dcgd"u8) || tag.SequenceEqual("pcgd"u8))
            {
                overlay = ReadDescriptorQnt(block, token, out useAlpha);
                break;
            }
            start += bytes;
        }
        Need(overlay != null);
        var layer = overlay!;
        if (!canvas && mask == null)
        {
            Need(layer.Width == width && layer.Height == height);
            return Encode(width, height, layer.Bgra, token);
        }

        if (directory == null) throw new InvalidDataException("DCF 差分或画布图像需要核对伴随基底。");
        var name = span.Slice(28, nameLength).ToArray();
        int shift = nameLength % 7 + 1;
        for (int i = 0; i < name.Length; i++) name[i] = (byte)((name[i] << shift) | (name[i] >> (8 - shift)));
        string filename = DataJson.Japanese.GetString(name).TrimEnd('\0');
        Need(filename.Length != 0 && !filename.Contains('/') && !filename.Contains('\\'));
        string basePath = SafeFiles.Child(directory, Path.ChangeExtension(filename, ".qnt"));
        PgdRaster? baseImage = null;
        if (File.Exists(basePath))
        {
            baseImage = ReadDescriptorQnt(ReadDescriptorPeer(directory, Path.GetFileName(basePath), token),
                token, out bool baseAlpha);
            Need(baseImage.Width == width && baseImage.Height == height && (!canvas || baseAlpha));
        }

        if (canvas)
        {
            Need(useAlpha && x >= 0 && y >= 0 && layer.Width <= width - x && layer.Height <= height - y);
            var pixels = baseImage?.Bgra ?? new byte[count * 4];
            CopyDescriptorLayer(pixels, width, height, layer, x, y, true, true, token);
            return Encode(width, height, pixels, token);
        }

        Need(baseImage != null && mask != null && layer.Width == width && layer.Height == height);
        int pos = 4;
        for (int by = 0; by <= height - 16; by += 16)
        {
            token.ThrowIfCancellationRequested();
            for (int bx = 0; bx <= width - 16; bx += 16)
            {
                if (mask![pos++] == 0) continue;
                for (int row = 0; row < 16; row++)
                {
                    int at = 4 * ((by + row) * width + bx);
                    var target = layer.Bgra.AsSpan(at, 64);
                    baseImage!.Bgra.AsSpan(at, 64).CopyTo(target);
                    if (!useAlpha)
                        for (int i = 3; i < target.Length; i += 4) target[i] = 255;
                }
            }
        }
        return Encode(width, height, layer.Bgra, token);
    }

    private static PgdRaster ReadDescriptorQnt(ReadOnlySpan<byte> data, CancellationToken token, out bool alpha)
    {
        Need(data.Length >= 48 && data.StartsWith("QNT\0"u8));
        int version = I(data, 4);
        Need(version is 0 or 1 or 2);
        alpha = I(data, version == 0 ? 36 : 40) > 0;
        var (png, _) = AliceQuantized(data.ToArray(), token);
        return WrappedPictures.DecodePngPixels(png, token);
    }

    internal static (byte[] Body, string Ext) ReadCircusCrxd(byte[] input, string directory,
        CancellationToken token, out int x, out int y)
    {
        Need(input.Length >= 52 && input.AsSpan().StartsWith("CRXD"u8) && input.AsSpan(32).StartsWith("CRXG"u8));
        var field = input.AsSpan(12, 20);
        int end = field.IndexOf((byte)0);
        string basename = DataJson.Japanese.GetString(end < 0 ? field : field[..end]);
        var source = ReadDescriptorPeer(directory, basename, token);
        Need(source.Length >= 20 && source.AsSpan().StartsWith("CRXG"u8));
        int depth = U(source, 16);
        Need(depth is 0 or 1 && depth == U(input, 48));
        var (basePng, _) = ReadCircusCrx(source, token, out x, out y);
        var (diffPng, _) = ReadCircusCrx(input[32..], token, out int dx, out int dy);
        var image = WrappedPictures.DecodePngPixels(basePng, token);
        var overlay = WrappedPictures.DecodePngPixels(diffPng, token);
        int right = Math.Min(x + image.Width, dx + overlay.Width), bottom = Math.Min(y + image.Height, dy + overlay.Height);
        for (int row = Math.Max(y, dy); row < bottom; row++)
        {
            token.ThrowIfCancellationRequested();
            for (int col = Math.Max(x, dx); col < right; col++)
            {
                int dest = 4 * ((row - y) * image.Width + col - x);
                int src = 4 * ((row - dy) * overlay.Width + col - dx);
                for (int i = 0; i < 3; i++) image.Bgra[dest + i] = (byte)(image.Bgra[dest + i] + overlay.Bgra[src + i]);
                if (depth == 1) image.Bgra[dest + 3] = (byte)(image.Bgra[dest + 3] - overlay.Bgra[src + 3]);
            }
        }
        return Encode(image.Width, image.Height, image.Bgra, token);
    }

    private static byte[] ReadDescriptorPeer(string directory, string name, CancellationToken token)
    {
        Need(!name.Contains('/') && !name.Contains('\\'));
        string path = SafeFiles.Child(directory, name);
        ProjectOrganizer.CheckPath(directory, path);
        using var file = File.OpenRead(path);
        Need(file.Length is > 0 and <= MaxBytes);
        token.ThrowIfCancellationRequested();
        var data = new byte[(int)file.Length];
        file.ReadExactly(data);
        return data;
    }

    private static byte DescriptorByte(ReadOnlySpan<byte> data, ref int pos)
    {
        Need(pos < data.Length);
        return data[pos++];
    }

    private static void CopyDescriptorLayer(byte[] canvas, int width, int height, PgdRaster tile, int x, int y,
        bool blend, bool keepLargerAlpha, CancellationToken token)
    {
        int columns = Math.Min(tile.Width, width - x), rows = Math.Min(tile.Height, height - y);
        for (int ty = 0; ty < rows; ty++)
        {
            token.ThrowIfCancellationRequested();
            var source = tile.Bgra.AsSpan(4 * tile.Width * ty, columns * 4);
            var target = canvas.AsSpan(4 * (width * (y + ty) + x), columns * 4);
            if (!blend)
            {
                source.CopyTo(target);
                continue;
            }
            for (int i = 0; i < source.Length; i += 4)
            {
                int alpha = source[i + 3], current = target[i + 3];
                if (alpha == 0) continue;
                for (int c = 0; c < 3; c++)
                    target[i + c] = alpha == 255 || current == 0 ? source[i + c] :
                        (byte)((source[i + c] * alpha + target[i + c] * (255 - alpha)) / 255);
                target[i + 3] = (byte)(keepLargerAlpha ? Math.Max(current, alpha) : alpha);
            }
        }
    }
}
