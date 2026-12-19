using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static byte[]? SwfMemberPreview(Entry entry, byte[] raw, CancellationToken token, out string issue)
    {
        issue = "";
        if (entry.Role == "unsupported-swf-audio")
            issue = "保留了 SWF 原始音频载荷，该音频编码尚未验证转换。";
        if (entry.Bits is not (20 or 35 or 36 or 90)) return null;
        try
        {
            return entry.Bits is 35 or 90 ? SwfJpegAlpha(raw, entry.Bits == 90, token) :
                SwfLossless(raw, entry.Bits == 36, token);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or OverflowException or NotSupportedException)
        {
            issue = error.Message;
            return null;
        }
    }

    private static byte[] SwfJpegAlpha(byte[] raw, bool jpeg4, CancellationToken token)
    {
        int header = jpeg4 ? 8 : 6;
        SwfCheck(raw.Length > header, "JPEG Alpha 标签头截断");
        uint jpegBytes = U32(raw.AsSpan(2));
        SwfCheck(jpegBytes > 0 && jpegBytes <= raw.Length - header, "JPEG Alpha 图像或遮罩范围越界");
        var image = TrimSwfJpeg(raw.AsMemory(header, (int)jpegBytes));
        var packedAlpha = raw.AsSpan(header + (int)jpegBytes);
        if (image.Span.StartsWith(ArchiveMedia.PngMagic))
        {
            SwfCheck(packedAlpha.IsEmpty, "PNG 标签含独立 JPEG Alpha 数据");
            var payload = image.ToArray();
            using var png = new MemoryStream(payload, false);
            var info = ArchiveMedia.Png(png, 0, png.Length, token, checkCrc: true);
            SwfCheck(info.Length == png.Length, "PNG Alpha 标签边界无效");
            return payload;
        }
        var (width, height) = HgJpeg.Dimensions(image.Span);
        ArchiveMedia.CheckImageDimensions((uint)width, (uint)height, "SWF JPEG Alpha");
        int pixels = checked(width * height);
        byte[] bgra = HgJpeg.Decode(image.Span, width, height);
        if (!packedAlpha.IsEmpty)
        {
            byte[] opacity = LegacyCompression.Inflate(packedAlpha, token, pixels);
            for (int i = 0; i < pixels; i++)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                int index = 4 * i;
                SwfPixel(bgra.AsSpan(index, 4), bgra[index + 2], bgra[index + 1], bgra[index], opacity[i]);
            }
        }
        return PgdPng.Encode(new PgdRaster { Width = width, Height = height, Bgra = bgra }, token);
    }

    private static byte[] SwfLossless(byte[] raw, bool alpha, CancellationToken token)
    {
        SwfCheck(raw.Length >= 8, "无损位图标签头截断");
        int format = raw[2], width = U16(raw.AsSpan(3)), height = U16(raw.AsSpan(5));
        ArchiveMedia.CheckImageDimensions((uint)width, (uint)height, "SWF 无损位图");
        SwfCheck(format is 3 or 4 or 5 && (!alpha || format != 4), "无损位图像素格式无效");
        int step = format == 3 ? 1 : format == 4 ? 2 : 4;
        int stride = (width * step + 3) & ~3;
        int colors = format == 3 ? raw[7] + 1 : 0;
        int paletteWidth = alpha ? 4 : 3;
        int paletteBytes = colors * paletteWidth;
        byte[] data = LegacyCompression.Inflate(raw.AsSpan(format == 3 ? 8 : 7), token, checked(stride * height + paletteBytes));
        var output = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            var source = data.AsSpan(paletteBytes + y * stride, stride);
            var row = output.AsSpan(y * width * 4, width * 4);
            for (int x = 0; x < width; x++)
            {
                Span<byte> pixel = row.Slice(x * 4, 4);
                switch (format)
                {
                    case 3:
                        int index = source[x];
                        SwfCheck(index < colors, "位图颜色索引越界");
                        var rgb = data.AsSpan(index * paletteWidth, paletteWidth);
                        SwfPixel(pixel, rgb[0], rgb[1], rgb[2], alpha ? rgb[3] : 255);
                        break;
                    case 4:
                        int packed = BinaryPrimitives.ReadUInt16BigEndian(source[(x * 2)..]);
                        SwfPixel(pixel, Scale5(packed >> 10 & 31), Scale5(packed >> 5 & 31), Scale5(packed & 31), 255);
                        break;
                    default:
                        var argb = source[(x * 4)..];
                        SwfPixel(pixel, argb[1], argb[2], argb[3], alpha ? argb[0] : 255);
                        break;
                }
            }
        }
        return PgdPng.Encode(new PgdRaster { Width = width, Height = height, Bgra = output }, token);
    }

    private static int Scale5(int value) => value << 3 | value >> 2;

    private static void SwfPixel(Span<byte> destination, int red, int green, int blue, int alpha)
    {
        destination[0] = Restore(blue, alpha);
        destination[1] = Restore(green, alpha);
        destination[2] = Restore(red, alpha);
        destination[3] = (byte)alpha;

        static byte Restore(int color, int a) => a == 0 ? (byte)0 : (byte)Math.Min(255, (color * 255 + a / 2) / a);
    }
}
