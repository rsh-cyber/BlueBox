namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? PurpleAndSviuCandidate(ReadOnlySpan<byte> data, long length)
    {
        if (length >= 0x134 && data.StartsWith("JBP1"u8)) return "JBP";
        if (length >= 0x20 + 27 && data.StartsWith("PB2A"u8)) return "PB2";
        if (length > 0x34 && data.StartsWith("PB3B"u8)) return "PB3";
        if (length > 0x14 + 19 && data.StartsWith("GYBP"u8)) return "GBP";
        return null;
    }

    private static (byte[] Body, string Ext) ReadSviuJbp(ReadOnlySpan<byte> data, CancellationToken token)
    {
        var image = DecodeJbp1(data, token);
        return Encode(image.Width, image.Height, image.Bgra, token);
    }

    private static (byte[] Body, string Ext) ReadPurplePb2(ReadOnlySpan<byte> data, CancellationToken token)
    {
        const int size = 32, keySize = 27;
        Need(data.Length >= size + keySize && data.StartsWith("PB2A"u8));
        Span<byte> header = stackalloc byte[size];
        data[..size].CopyTo(header);
        int end = data.Length - keySize;
        var key = data[end..];
        for (int i = 8; i < size; i++)
            header[i] = unchecked((byte)((header[i] ^ key[24 + (i & 1)]) - key[i - 8]));
        Need(I(header, 4) >= size && I(header, 4) <= data.Length && I(header, 8) == 1);
        int kind = U(header, 16), width = U(header, 18), height = U(header, 20), depth = U(header, 22);
        int count = PixelCount(width, height), offset = I(header, 24);
        Need(depth is 24 or 32);
        if (kind is 3 or 4)
        {
            Need(depth == 32);
            return ReadPurpleJbp(data[..end], size, offset, width, height, token);
        }

        int dataOffset = I(header, 28), channels = depth / 8;
        Need(kind == 1 && offset >= size && dataOffset > offset && dataOffset < end);
        var planes = SplitTextureDictionary(data[offset..dataOffset], data[dataOffset..end],
            count * channels, 5, 0x7DE, false, token);
        var pixels = new byte[count * 4];
        int pos = 0;
        for (int c = 0; c < channels; c++)
        {
            for (int y = 0; y < height; y += 8)
            {
                for (int x = 0; x < width; x += 8)
                {
                    token.ThrowIfCancellationRequested();
                    int bottom = Math.Min(y + 8, height), right = Math.Min(x + 8, width);
                    for (int row = y; row < bottom; row++)
                    for (int column = x; column < right; column++)
                        pixels[4 * (row * width + column) + c] = planes[pos++];
                }
            }
        }
        if (depth == 24) FillTextureAlpha(pixels, token);
        return Encode(width, height, pixels, token);
    }

    private static (byte[] Body, string Ext) ReadPurplePb3(ReadOnlySpan<byte> data, CancellationToken token)
    {
        const int start = 0x34;
        Need(data.Length >= start && data.StartsWith("PB3B"u8));
        int marker = I(data, 4), type = U(data, 28), width = U(data, 30), height = U(data, 32), depth = U(data, 34);
        int alpha = I(data, 44);
        Need(marker >= start && marker <= data.Length && type is 2 or 3 &&
            (depth == 32 || depth == 24 && alpha == 0));
        return ReadPurpleJbp(data, start, alpha, width, height, token);
    }

    private static (byte[] Body, string Ext) ReadPurpleJbp(ReadOnlySpan<byte> data, int start, int alpha,
        int width, int height, CancellationToken token)
    {
        int end = alpha == 0 ? data.Length : alpha;
        Need(end > start && end <= data.Length && (alpha == 0 || alpha < data.Length));
        var image = DecodeJbp1(data[start..end], token);
        Need(image.Width == width && image.Height == height);
        if (alpha != 0) ReadTextureAlpha(image.Bgra, data[alpha..], false, token);
        return Encode(width, height, image.Bgra, token);
    }

    private static (byte[] Body, string Ext) ReadSviuGbp(ReadOnlySpan<byte> data, CancellationToken token)
    {
        const int size = 20, tail = 19;
        Need(data.Length >= size + tail && data.StartsWith("GYBP"u8));
        Span<byte> header = stackalloc byte[size];
        data[..size].CopyTo(header);
        int end = data.Length - tail;
        var key = data[end..];
        for (int i = 4; i < size; i++)
            header[i] = unchecked((byte)((header[i] ^ key[16 + (i & 1)]) - key[i - 4]));
        int method = U(header, 12), width = U(header, 14), height = U(header, 16), depth = U(header, 18);
        int count = PixelCount(width, height), channels = depth / 8;
        int controlOffset = I(header, 4), dataOffset = I(header, 8);
        Need(method is 1 or 2 && depth is 24 or 32 &&
            controlOffset >= size && controlOffset < dataOffset && dataOffset < end);
        Span<int> control = stackalloc int[channels + 1];
        Span<int> payload = stackalloc int[channels + 1];
        TexturePlaneBounds(data, controlOffset, dataOffset, control);
        TexturePlaneBounds(data, dataOffset, end, payload);

        var pixels = new byte[count * 4];
        for (int i = 0; i < 3; i++)
        {
            var raw = SplitTextureDictionary(data[control[i]..control[i + 1]], data[payload[i]..payload[i + 1]],
                count, 4, 0xFEE, method == 1, token);
            int color = 0;
            for (int n = 0; n < count; n++)
            {
                if ((n & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
                color = (color + raw[n]) & 255;
                pixels[n * 4 + i] = (byte)color;
            }
        }
        if (channels == 4)
            ReadTextureAlpha(pixels, data[payload[3]..payload[4]], true, token);
        else
            FillTextureAlpha(pixels, token);
        return Encode(width, height, pixels, token);
    }

    private static void TexturePlaneBounds(ReadOnlySpan<byte> data, int start, int end, Span<int> bounds)
    {
        int channels = bounds.Length - 1, pos = start + 4 * channels;
        Need(pos <= end);
        bounds[0] = pos;
        for (int i = 0; i < channels; i++)
        {
            int length = I(data, start + 4 * i);
            Need(length >= 0 && length <= end - pos);
            bounds[i + 1] = pos += length;
        }
        Need(pos == end);
    }

    private static byte[] SplitTextureDictionary(ReadOnlySpan<byte> control, ReadOnlySpan<byte> source,
        int length, int lengthBits, int cursor, bool relative, CancellationToken token)
    {
        var output = new byte[length];
        int mask = (1 << (16 - lengthBits)) - 1;
        byte[] ring = new byte[mask + 1];
        int bit = 0, pos = 0, written = 0;
        while (written < length)
        {
            if ((bit & 7) == 0) token.ThrowIfCancellationRequested();
            Need((bit >> 3) < control.Length);
            bool copy = (control[bit >> 3] & (0x80 >> (bit & 7))) != 0;
            bit++;
            if (!copy)
            {
                Need(pos < source.Length);
                byte value = source[pos++];
                output[written++] = value;
                ring[cursor++ & mask] = value;
                continue;
            }

            Need(pos <= source.Length - 2);
            int word = U(source, pos); pos += 2;
            int run = (word & ((1 << lengthBits) - 1)) + 3;
            int slot = word >> lengthBits;
            Need(run <= length - written);
            if (relative)
            {
                int distance = slot + 1;
                Need(distance <= written);
                for (int i = 0; i < run; i++, written++) output[written] = output[written - distance];
            }
            else
            {
                for (int i = 0; i < run; i++)
                {
                    byte value = ring[slot++ & mask];
                    output[written++] = value;
                    ring[cursor++ & mask] = value;
                }
            }
        }
        Need(pos == source.Length && (bit + 7) / 8 == control.Length);
        return output;
    }

    private static void ReadTextureAlpha(byte[] pixels, ReadOnlySpan<byte> data,
        bool countsExcludeFirst, CancellationToken token)
    {
        int start = 0, dst = 0, count = pixels.Length / 4;
        while (dst < count)
        {
            if ((dst & 0xFFFF) < 256) token.ThrowIfCancellationRequested();
            Need(start < data.Length);
            byte alpha = data[start++];
            int run = 1;
            if (alpha is 0 or 255)
            {
                Need(start < data.Length);
                run = data[start++] + (countsExcludeFirst ? 1 : 0);
            }
            Need(run > 0 && run <= count - dst);
            for (int i = 0; i < run; i++, dst++) pixels[4 * dst + 3] = alpha;
        }
        Need(start == data.Length);
    }

    private static void FillTextureAlpha(byte[] pixels, CancellationToken token)
    {
        for (int i = 3; i < pixels.Length; i += 4)
        {
            if ((i & 0xFFFF) == 3) token.ThrowIfCancellationRequested();
            pixels[i] = 255;
        }
    }
}
