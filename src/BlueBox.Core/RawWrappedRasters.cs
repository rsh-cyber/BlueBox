namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? RawWrapperCandidate(ReadOnlySpan<byte> head, string extension, long length)
    {
        if (extension == ".pxl" && head.Length >= 8)
        {
            int w = I(head, 0), h = I(head, 4);
            long pixels = (long)w * h;
            if (w > 0 && h > 0 && pixels <= MaxPixels && length == 8 + 3 * pixels) return "PXL";
        }
        if (head.Length >= 37 && head.StartsWith("EXT0"u8) && length > 256 &&
            head[36] == 32 && I(head, 12) is > 0 and <= 4096 && I(head, 16) is > 0 and <= 4096)
            return "EXT";
        if (head.Length >= 48 && head.StartsWith("nismultitexform"u8) && length > 48)
            return "NMT";
        if (extension == ".kbm" && head.StartsWith("KBM"u8) && length >= 310 &&
            (head.Length < 258 || head[256..].StartsWith("BM"u8)))
            return "KBM";
        return null;
    }

    private static (byte[] Body, string Ext) ReadRawWrapper(byte[] data, string tag, CancellationToken token)
    {
        string extension = tag == "PXL" ? ".pxl" : tag == "KBM" ? ".kbm" : "";
        Need(RawWrapperCandidate(data, extension, data.Length) == tag);
        if (tag == "KBM")
        {
            Need(I(data, 258) == data.Length - 256);
            return (data[256..], ".bmp");
        }
        if (tag == "PXL")
            return Raster(I(data, 0), I(data, 4), data.AsSpan(8), 3, true, false, token);

        bool ext = tag == "EXT";
        int w = ext ? I(data, 12) : U(data, 38), h = ext ? I(data, 16) : U(data, 40);
        int at = ext ? 256 : 48, bytes = checked(4 * PixelCount(w, h));
        Need(bytes <= data.Length - at);
        return Raster(w, h, data.AsSpan(at, bytes), 4, false, true, token);
    }

    private static bool EushullyGpHeader(ReadOnlySpan<byte> head, string extension, long length)
    {
        if (extension is not ("" or ".gpcf") || head.Length < 13 ||
            head[0] > 1 || head[1] > 2 || head[2] > 4 || head[3] > 4)
            return false;

        int width = U(head, 9), height = U(head, 11), colors = I(head, 5), bits = head[4];
        long pixels = (long)width * height;
        if (pixels is <= 0 or > MaxPixels || colors is <= 0 or > 65536)
            return false;
        if (head[1] == 0)
            return bits is 0 or 24 && length >= 13 + 3 * pixels + (head[0] == 1 ? 10 : 0);
        bool simple = head[1] == 1 && bits == 8 && head[0] == 0;
        return bits is > 0 and <= 16 && colors <= (1 << bits) &&
            (simple || head[2] > 0 && head[3] > 0 && head[3] * bits <= head[2] * 8) &&
            length > 13 + 3 * colors;
    }

    private static (byte[] Body, string Ext) ReadEushullyGp(byte[] data, CancellationToken token)
    {
        Need(EushullyGpHeader(data, "", data.Length));
        int w = U(data, 9), h = U(data, 11), count = PixelCount(w, h);
        int method = data[1], bits = data[4], size = data[2], group = data[3], colors = I(data, 5);
        bool hasAlpha = data[0] == 1;
        var source = new PictureCommands(data.AsSpan(13));
        byte[] pixels = new byte[count * 4];
        if (method == 0)
        {
            var rows = source.Read(count * 3);
            for (int i = 0; i < count; i++)
            {
                if ((i & 0x3fff) == 0) token.ThrowIfCancellationRequested();
                WriteEushullyColor(rows, i, pixels.AsSpan(i * 4, 4));
            }
        }
        else
        {
            var palette = source.Read(colors * 3);
            if (method == 1 && bits == 8 && !hasAlpha)
                size = group = 1;
            int first = 0, second = 0;
            if (method == 2)
            {
                first = source.Int32();
                second = source.Int32();
                if (second < 0) second += colors;
                _ = source.Int32();
                Need(first >= 0 && first < colors && second >= 0 && second < colors);
            }
            for (int y = 0; y < h; y++)
            {
                token.ThrowIfCancellationRequested();
                int x = 0;
                while (x < w)
                {
                    int foreground = w - x;
                    if (method == 2)
                    {
                        int background = source.Word();
                        foreground = source.Word();
                        int color = (background & 0x8000) == 0 ? first : second;
                        background &= 0x7fff;
                        Need(background + foreground > 0 && background + foreground <= w - x);
                        for (int i = 0; i < background; i++, x++)
                            WriteEushullyColor(palette, color, pixels.AsSpan(4 * (y * w + x), 4));
                    }
                    int end = x + foreground;
                    while (x < end)
                    {
                        var packed = source.Read(size);
                        uint number = 0;
                        for (int i = 0; i < packed.Length; i++) number |= (uint)packed[i] << (8 * i);
                        for (int i = 0; i < group && x < end; i++, x++, number >>= bits)
                        {
                            int color = (int)(number & ((1u << bits) - 1));
                            WriteEushullyColor(palette, color, pixels.AsSpan(4 * (y * w + x), 4));
                        }
                    }
                }
            }
        }
        if (hasAlpha)
        {
            Need(source.Int32() == w && source.Int32() == h);
            int i = 0;
            while (i < count)
            {
                token.ThrowIfCancellationRequested();
                byte alpha = (byte)source.Byte();
                int run = source.Byte();
                Need(run > 0 && run <= count - i);
                for (int end = i + run; i < end; i++) pixels[4 * i + 3] = alpha;
            }
        }
        Need(source.AtEnd);
        return Encode(w, h, pixels, token);
    }

    private static void WriteEushullyColor(ReadOnlySpan<byte> rgb, int index, Span<byte> pixel)
    {
        int c = index * 3;
        Need(c <= rgb.Length - 3);
        pixel[0] = rgb[c + 2];
        pixel[1] = rgb[c + 1];
        pixel[2] = rgb[c];
        pixel[3] = 255;
    }
}
