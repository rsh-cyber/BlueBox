namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? MaiRasterCandidate(ReadOnlySpan<byte> header, string extension, long length)
    {
        if (header.Length >= 32 && header.StartsWith("CM"u8) && I(header, 2) == length &&
            header[14] == 1 && header[12] is 8 or 24 or 32)
            return "CM/MAI";
        if (header.Length >= 48 && header.StartsWith("AM"u8) && I(header, 2) == length &&
            header[24] == 1 && header[22] is 1 or 2 && header[20] is 8 or 24 or 32)
            return "AM/MAI";
        if (extension == ".msk" && length > 0x410 && header.Length >= 16 && I(header, 0) == length)
        {
            int width = I(header, 4), height = I(header, 8), packed = I(header, 12);
            long pixels = (long)width * height;
            if (width > 0 && height > 0 && pixels <= MaxPixels &&
                (packed == 1 || packed == 0 && pixels == length - 0x410))
                return "MSK/MAI";
        }
        return null;
    }

    private static (byte[] Body, string Ext) ReadMaiRaster(byte[] input, string tag, CancellationToken token)
    {
        Need(MaiRasterCandidate(input, ".msk", input.Length) == tag);
        if (tag == "MSK/MAI")
        {
            int maskWidth = I(input, 4), maskHeight = I(input, 8);
            var index = ReadMaiPlane(input.AsSpan(0x410), PixelCount(maskWidth, maskHeight), 1, I(input, 12) == 1, token);
            return FromPalette(maskWidth, maskHeight, index, input.AsSpan(16, 1024), maskWidth, token, false);
        }

        bool hasAlpha = tag == "AM/MAI";
        int width = U(input, 6), height = U(input, 8);
        int pixels = PixelCount(width, height);
        int paletteStart = hasAlpha ? 48 : 32;
        int colors = U(input, hasAlpha ? 18 : 10);
        int stride = input[hasAlpha ? 20 : 12] / 8;
        int dataAt = I(input, hasAlpha ? 26 : 16);
        int dataSize = I(input, hasAlpha ? 30 : 20);
        Need(colors <= 256 && (stride != 1 || colors != 0) && dataAt >= paletteStart + colors * 3 &&
            dataAt <= input.Length && dataSize > 0 && dataSize <= input.Length - dataAt);

        var palette = input.AsSpan(paletteStart, colors * 3);
        var color = ReadMaiPlane(input.AsSpan(dataAt, dataSize), pixels, stride, input[hasAlpha ? 21 : 13] != 0, token);
        if (!hasAlpha && stride != 1)
            return Raster(width, height, color, stride, true, false, token);

        ReadOnlySpan<byte> alpha = default;
        if (hasAlpha)
        {
            Need(U(input, 10) == width && U(input, 12) == height);
            int maskAt = I(input, 34), maskSize = I(input, 38);
            Need(maskAt >= paletteStart + colors * 3 && maskAt <= input.Length &&
                maskSize > 0 && maskSize <= input.Length - maskAt &&
                (maskAt >= dataAt + dataSize || dataAt >= maskAt + maskSize));
            alpha = ReadMaiPlane(input.AsSpan(maskAt, maskSize), pixels, 1, input[42] != 0, token);
        }

        var bgra = new byte[pixels * 4];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int src = (height - 1 - y) * width * stride;
            for (int x = 0; x < width; x++, src += stride)
            {
                int index = y * width + x, target = index * 4;
                byte opacity = hasAlpha ? alpha[index] : (byte)255;
                if (stride == 1)
                {
                    int slot = color[src] * 3;
                    Need(slot <= palette.Length - 3);
                    var entry = palette.Slice(slot, 3);
                    entry.CopyTo(bgra.AsSpan(target));
                    if (hasAlpha)
                        opacity = entry[0] == 0 && entry[1] == 254 && entry[2] == 0 ? (byte)0 :
                            opacity == 0 ? (byte)255 : unchecked((byte)(opacity * 17));
                }
                else
                    color.Slice(src, 3).CopyTo(bgra.AsSpan(target));
                bgra[target + 3] = opacity;
            }
        }
        return Encode(width, height, bgra, token);
    }

    private static ReadOnlySpan<byte> ReadMaiPlane(ReadOnlySpan<byte> source, int pixels, int stride,
        bool packed, CancellationToken token)
    {
        int decodedLength = checked(pixels * stride);
        if (!packed)
        {
            Need(source.Length == decodedLength);
            return source;
        }

        var output = new byte[decodedLength];
        int input = 0, written = 0;
        while (written < output.Length)
        {
            token.ThrowIfCancellationRequested();
            Need(input < source.Length);
            int command = source[input++];
            bool repeat = (command & 128) != 0;
            int count = (command & 127) * stride;
            int consumed = repeat ? stride : count;
            Need(count <= output.Length - written && consumed <= source.Length - input && command != 128);
            if (repeat)
            {
                var pixel = source.Slice(input, stride);
                for (int i = 0; i < count; i += stride) pixel.CopyTo(output.AsSpan(written + i));
            }
            else
                source.Slice(input, count).CopyTo(output.AsSpan(written));
            input += consumed;
            written += count;
        }
        return output;
    }
}
