// Format reference: GARbro2 v2.0.0, GameRes.Formats.Solfa and GameRes.Formats.PlanTech (MIT).
using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static bool TrySolfaSgfLayout(ReadOnlySpan<byte> source, long length, out (int Width, int Height,
        int Channels, int Pitch, int Size, int Start, int Type) layout)
    {
        layout = default;
        if (source.Length < 48 || source.StartsWith("SGF0"u8)) return false;
        int width = I(source, 28), height = I(source, 32);
        int type = U(source, 36), channels = U(source, 38), pitch = I(source, 40);
        int size = I(source, 8), skip = I(source, 12);
        bool packed = (source[0] & 2) != 0;
        if (width is <= 0 or > 32768 || height is <= 0 or > 32768 || (long)width * height > MaxPixels ||
            type is not (1 or 2 or 5 or 6) || channels is not (3 or 4) || pitch < width * channels ||
            (long)pitch * height > size || size > MaxBytes - 48 || skip < 0 || skip > MaxBytes - 48 ||
            48L + skip + (packed ? 3 : size) > length)
            return false;
        layout = (width, height, channels, pitch, size, 48 + skip, type);
        return true;
    }

    internal static bool SolfaSgfHeader(ReadOnlySpan<byte> source, long length) =>
        TrySolfaSgfLayout(source, length, out _);

    internal static (byte[] Body, string Ext) ReadSolfaSgf(byte[] source, CancellationToken token)
    {
        Need(TrySolfaSgfLayout(source, source.Length, out var image));
        bool packed = (source[0] & 2) != 0;
        if (packed) source = LegacyArchives.ExpandSolfaSgf(source, token);
        var body = source.AsSpan(packed ? 48 : image.Start, image.Pitch * image.Height);
        if (image.Channels == 3 && image.Type != 2)
        {
            body = body.ToArray();
            for (int y = 0; y < image.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                int row = y * image.Pitch;
                for (int x = 0; x < image.Width; x++, row += 3) (body[row], body[row + 2]) = (body[row + 2], body[row]);
            }
        }
        return Raster(image.Width, image.Height, body, image.Channels, false,
            image.Channels == 4 && image.Type == 6, token, image.Pitch);
    }

    private static bool TryPlanTechPacLayout(ReadOnlySpan<byte> source, long length,
        out (int Width, int Height, int Bits, int Pitch, int Start) layout)
    {
        layout = default;
        if (source.Length < 34 || I(source, 0) != 0 || !source[8..].StartsWith("BM"u8))
            return false;
        uint fileSize = BinaryPrimitives.ReadUInt32LittleEndian(source[4..]);
        uint dib = BinaryPrimitives.ReadUInt32LittleEndian(source[22..]);
        uint start = BinaryPrimitives.ReadUInt32LittleEndian(source[18..]);
        if (fileSize != BinaryPrimitives.ReadUInt32LittleEndian(source[10..]) || fileSize > length - 8 ||
            start < 14L + dib || start > fileSize)
            return false;

        int width, height, bits;
        if (dib == 12)
        {
            width = U(source, 26);
            height = U(source, 28);
            if (U(source, 30) != 1) return false;
            bits = U(source, 32);
        }
        else
        {
            if (dib < 40 || source.Length < 42 || U(source, 34) != 1) return false;
            width = I(source, 26);
            int storedHeight = I(source, 30);
            if (storedHeight == int.MinValue) return false;
            height = Math.Abs(storedHeight);
            bits = U(source, 36);
            int compression = I(source, 38);
            if (compression != 0 && !(compression == 3 && bits is 16 or 32)) return false;
        }
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels || bits is not (8 or 16 or 24 or 32))
            return false;
        int pitch = (width * (bits / 8) + 3) & ~3;
        if ((long)pitch * height > fileSize - start || 8L + start > int.MaxValue) return false;
        layout = (width, height, bits, pitch, 8 + (int)start);
        return true;
    }

    internal static bool PlanTechPacHeader(ReadOnlySpan<byte> source, long length) =>
        TryPlanTechPacLayout(source, length, out _);

    internal static (byte[] Body, string Ext) ReadPlanTechPac(byte[] source, CancellationToken token)
    {
        Need(TryPlanTechPacLayout(source, source.Length, out var image));
        var data = source.AsSpan(image.Start, image.Pitch * image.Height);
        return image.Bits switch
        {
            8 => EncodeGray(),
            16 => Rgb16(image.Width, image.Height, data, false, token, pitch: image.Pitch),
            _ => Raster(image.Width, image.Height, data, image.Bits / 8, false, false, token, image.Pitch)
        };

        (byte[] Body, string Ext) EncodeGray()
        {
            var bgra = new byte[4 * image.Width * image.Height];
            for (int y = 0; y < image.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < image.Width; x++)
                {
                    byte value = source[image.Start + y * image.Pitch + x];
                    int pixel = (y * image.Width + x) * 4;
                    bgra[pixel] = bgra[pixel + 1] = bgra[pixel + 2] = value;
                    bgra[pixel + 3] = 255;
                }
            }
            return Encode(image.Width, image.Height, bgra, token);
        }
    }
}
