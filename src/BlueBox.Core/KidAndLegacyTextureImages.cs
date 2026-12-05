using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private const string ArtemisPngTag = "PNG/ARTEMIS";
    private const int BipPictureHeader = 0x94;
    private const int ArtemisSliceCount = 8;

    private static string? KidAndLegacyTextureCandidate(ReadOnlySpan<byte> head, string extension, long length)
    {
        if (extension == ".bip")
        {
            if (KidBipHeader(head, length)) return "BIP/PS2";
            if (head.Length >= 6 && I(head, 0) is > BipPictureHeader and <= MaxBytes &&
                (head[4] & 1) != 0 && head[5] == 5)
                return "BIP/PS2 compressed";
        }
        if (extension == ".png" && head.Length >= 80 && I(head, 0) == 64)
        {
            Span<byte> signature = stackalloc byte[16];
            head.Slice(64, 16).CopyTo(signature);
            ArtemisUnmask(signature);
            if (signature.StartsWith("RIFF"u8) && signature[8..].StartsWith("WEBP"u8))
                return ArtemisPngTag;
        }
        if (head.StartsWith("GGA00000"u8)) return "GG2";
        if (head.Length >= 28 && I(head, 0) == unchecked((int)0xB8C9CACD)) return "GGD";
        if (TechnoIphSignature(head)) return "IPH";
        return null;
    }

    private static (byte[] Body, string Ext) ReadKidAndLegacyTexture(byte[] input, string tag, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return tag switch
        {
            "BIP/PS2" => ReadKidBip(input, token),
            "BIP/PS2 compressed" => ReadKidBip(ExpandConsoleLzss(input, 4, token), token),
            ArtemisPngTag => ReadArtemisPng(input, token),
            "GGD" => ReadIkuraGgd(input, token),
            "GG2" => ReadIkuraGg2(input, token),
            "IPH" => ReadTechnoIph(input, token),
            _ => throw new InvalidDataException("没有相应的主机或旧式图像读取器。"),
        };
    }

    private static bool KidBipHeader(ReadOnlySpan<byte> head, long length)
    {
        if (head.Length < 0x18 || I(head, 0) != 5) return false;
        int start = U(head, 0x10), palette = U(head, 0x0C);
        return start is >= BipPictureHeader and < 0x4000 && start < length &&
            (U(head, 0x14) & 0x3FFF) == start &&
            (start - palette != 1024 || palette >= BipPictureHeader);
    }

    private static (byte[] Body, string Ext) ReadKidBip(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(data.Length >= BipPictureHeader && KidBipHeader(data, data.Length));
        int width = U(data, 0x88), height = U(data, 0x8A), lengthStamp = U(data, 0x92);
        Need(width is >= 16 and <= 2560 && height is >= 16 and <= 1440 && U(data, 0x90) == 0 && lengthStamp != 0);

        int start = U(data, 0x10), palette = U(data, 0x0C), count = width * height;
        bool indexed = start - palette == 1024;
        bool tiled = indexed || count * 400L <= 87L * data.Length;
        int bandHeight = 16;
        int format = U(data, 0x16);
        if (tiled)
        {
            Need(format <= 0x50 || indexed && count * 400L > 87L * data.Length);
            if (indexed)
            {
                bool small = count * 100L > 85L * (data.Length - start) || width == 480 || height == 360;
                bandHeight = small ? 16 : 32;
            }
            else if ((lengthStamp & 255) * 65536L * 1000 <= 1045L * data.Length && format is not (0x2E or 0x33))
            {
                bandHeight = 32;
            }
        }
        bool splitTile = indexed && bandHeight == 16;
        int storedTile = splitTile ? 32 : bandHeight;
        int cell = storedTile - 2;
        int columns = bandHeight * 32;
        int gridWidth = tiled ? (width + cell - 1) / cell * storedTile : width;
        int gridHeight = tiled ? (height + cell - 1) / cell * storedTile : height;
        int rowsPerStrip = tiled ? storedTile : bandHeight;
        int pixelsPerStrip = columns * rowsPerStrip;
        int strips = (gridWidth * gridHeight + pixelsPerStrip - 1) / pixelsPerStrip;
        int unit = indexed ? 1 : 4;
        Need((long)strips * pixelsPerStrip * unit <= data.Length - start);
        var pixels = new byte[count * 4];
        int at = start;
        int trim = splitTile ? 1 : 0;
        for (int strip = 0; strip < strips; strip++)
        {
            for (int row = 0; row < rowsPerStrip; row++)
            {
                token.ThrowIfCancellationRequested();
                for (int col = 0; col < columns; col++, at += unit)
                {
                    int linear = columns * strip + col;
                    int column = linear % gridWidth, blockRow = linear / gridWidth;
                    int y = blockRow * (tiled ? cell : bandHeight) + row - trim;
                    int x = tiled ? column / storedTile * cell + column % storedTile - trim : column;
                    if ((uint)x >= width || (uint)y >= height) continue;
                    int colorOffset = indexed ? palette + data[at] * 4 : at;
                    var pixel = pixels.AsSpan(4 * (y * width + x), 4);
                    ToBgra(data.Slice(colorOffset, 4), pixel, true);
                    if (!splitTile) pixel[3] = pixel[3] >= 127 ? (byte)255 : (byte)(pixel[3] * 2);
                }
            }
        }
        return Encode(width, height, pixels, token);
    }

    private static void ArtemisUnmask(Span<byte> data)
    {
        for (int i = 1; i < 16; i++)
            data[i] = unchecked((byte)(data[i] - 0x77 * i));
    }

    private static (byte[] Body, string Ext) ReadArtemisPng(ReadOnlySpan<byte> input, CancellationToken token)
    {
        const int headerLength = 64;
        Need(input.Length > headerLength && I(input, 0) == headerLength);
        var offsets = new int[ArtemisSliceCount];
        var slices = new byte[ArtemisSliceCount][];
        var frameSizes = new (int Width, int Height)[ArtemisSliceCount];
        int width = 0, height = 0;
        for (int i = 0; i < slices.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            int offset = I(input, 4 * i), length = I(input, 32 + 4 * i);
            Need(offset >= headerLength && length >= 32 && length <= input.Length - offset);
            for (int j = 0; j < i; j++)
                Need(offset + length <= offsets[j] || offsets[j] + slices[j].Length <= offset);
            offsets[i] = offset;
            var slice = input.Slice(offset, length).ToArray();
            ArtemisUnmask(slice);
            slices[i] = slice;
            var size = KirikiriMedia.StaticWebpSize(slice);
            frameSizes[i] = size;
            width = Math.Max(width, size.Width);
            height += size.Height;
            Need((long)width * height <= MaxPixels);
        }

        var pixels = new byte[width * height * 4];
        int firstRow = 0;
        for (int i = 0; i < slices.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var frame = KirikiriMedia.DecodeStaticWebp(slices[i], frameSizes[i], token);
            int line = 4 * frame.Width;
            for (int y = 0; y < frame.Height; y++)
                frame.Bgra.AsSpan(y * line, line).CopyTo(pixels.AsSpan((firstRow + y) * width * 4, line));
            firstRow += frame.Height;
        }
        return Encode(width, height, pixels, token);
    }

    private static (byte[] Body, string Ext) ReadIkuraGgd(ReadOnlySpan<byte> input, CancellationToken token)
    {
        Need(input.Length >= 28 && I(input, 0) == unchecked((int)0xB8C9CACD));
        int header = I(input, 4), width = I(input, 8), height = I(input, 12);
        Need(height != int.MinValue && header >= 24 && header <= input.Length - 1033);
        height = Math.Abs(height);
        int count = PixelCount(width, height), pitch = (width + 3) & ~3;
        int stored = I(input, 24), start = header + 4;
        Need(stored == (long)pitch * height && stored <= MaxBytes);
        var indexes = LegacyCompression.Lzss(input[(start + 1028)..], token, stored, budget: MaxBytes);
        var pixels = new byte[count * 4];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int color = start + indexes[y * pitch + x] * 4;
                int at = (y * width + x) * 4;
                input.Slice(color, 3).CopyTo(pixels.AsSpan(at, 3));
                pixels[at + 3] = 255;
            }
        }
        return Encode(width, height, pixels, token);
    }

    private static (byte[] Body, string Ext) ReadIkuraGg2(ReadOnlySpan<byte> input, CancellationToken token)
    {
        Need(input.Length >= 24 && input.StartsWith("GGA00000"u8));
        int width = U(input, 8), height = U(input, 10), count = PixelCount(width, height);
        int start = I(input, 16), packed = I(input, 20);
        Need(input[14] is 24 or 32 && start >= 24 && packed > 0 && start <= input.Length - packed);
        var source = input.Slice(start, packed);
        var pixels = new byte[count * 4];
        int pos = 0, written = 0;
        while (pos < source.Length)
        {
            token.ThrowIfCancellationRequested();
            int code = TakeTextureByte(source, ref pos);
            if (code >= 12)
            {
                int bytes = 4 * (code - 11);
                Need(bytes <= source.Length - pos && bytes <= pixels.Length - written);
                source.Slice(pos, bytes).CopyTo(pixels.AsSpan(written, bytes));
                pos += bytes;
                written += bytes;
                continue;
            }
            int distance = code switch
            {
                2 or 4 or 5 => TakeTextureByte(source, ref pos),
                3 or 6 or 7 => TakeTextureWord(source, ref pos),
                9 => width,
                10 => width + 1,
                11 => width - 1,
                _ => 1,
            };
            int length = code switch
            {
                0 or 4 or 6 => TakeTextureByte(source, ref pos),
                1 or 5 or 7 => TakeTextureWord(source, ref pos),
                _ => 1,
            };
            Need(distance > 0 && distance <= written / 4 && length <= (pixels.Length - written) / 4);
            int bytesToCopy = length * 4, distanceBytes = distance * 4;
            for (int i = 0; i < bytesToCopy; i++, written++) pixels[written] = pixels[written - distanceBytes];
        }
        Need(written == pixels.Length);
        if ((input[15] & 1) == 0)
        {
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if ((i & 0xFFFF) == 3) token.ThrowIfCancellationRequested();
                pixels[i] = 255;
            }
        }
        return Encode(width, height, pixels, token);
    }

    private static bool TechnoIphSignature(ReadOnlySpan<byte> head) =>
        head.Length >= 16 && head.StartsWith("RIFF"u8) && I(head, 4) == 0x38 &&
        (head[8..].StartsWith("IPH "u8) || head[8..].StartsWith("IPH\0"u8)) &&
        head[12..].StartsWith("fmt "u8);

    private static int TakeTextureByte(ReadOnlySpan<byte> source, ref int pos)
    {
        Need(pos < source.Length);
        return source[pos++];
    }

    private static int TakeTextureWord(ReadOnlySpan<byte> source, ref int pos)
    {
        Need(pos <= source.Length - 2);
        int value = U(source, pos);
        pos += 2;
        return value;
    }

    private static (byte[] Body, string Ext) ReadTechnoIph(ReadOnlySpan<byte> input, CancellationToken token)
    {
        Need(input.Length >= 0x58 && TechnoIphSignature(input) && input[0x38..].StartsWith("bmp "u8) &&
            U(input, 0x50) == 16);
        int width = U(input, 0x40), height = U(input, 0x42), count = PixelCount(width, height);
        var source = input[0x58..];
        if (U(input, 0x52) == 0)
        {
            Need(source.Length == count * 2);
            return Rgb16(width, height, source, false, token, false);
        }
        var raster = new byte[count * 2];
        int pos = 0, stride = width * 2;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = raster.AsSpan(y * stride, stride);
            if (TakeTextureByte(source, ref pos) == 0)
            {
                Need(stride < source.Length - pos);
                source.Slice(pos, stride).CopyTo(row);
                pos += stride + 1;
            }
            else
            {
                ReadIphCommands(source, ref pos, row);
            }
            SkipIphMask(source, ref pos, (width + 5) / 6);
        }
        Need(pos == source.Length);
        return Rgb16(width, height, raster, false, token, false);
    }

    private static void ReadIphCommands(ReadOnlySpan<byte> source, ref int pos, Span<byte> row)
    {
        int written = 0, color = 0;
        while (true)
        {
            int code = TakeTextureByte(source, ref pos);
            if (code == 0xFF) break;
            int repeat = 1;
            if (code == 0xFE)
            {
                repeat += TakeTextureByte(source, ref pos);
                color = TakeTextureWord(source, ref pos);
            }
            else if (code < 0x80)
            {
                color = (code << 8) | TakeTextureByte(source, ref pos);
            }
            else
            {
                int delta = code & 0x7F;
                int blue = (color & 31) + delta / 25 % 5 - 2;
                int green = ((color >> 5) & 31) + delta / 5 % 5 - 2;
                int red = ((color >> 10) & 31) + delta % 5 - 2;
                Need((uint)blue < 32 && (uint)green < 32 && (uint)red < 32);
                color = blue | (green << 5) | (red << 10);
            }
            Need(repeat <= (row.Length - written) / 2);
            for (int i = 0; i < repeat; i++, written += 2)
                BinaryPrimitives.WriteUInt16LittleEndian(row[written..], (ushort)color);
        }
        Need(written == row.Length);
    }

    private static void SkipIphMask(ReadOnlySpan<byte> source, ref int pos, int expected)
    {
        if (TakeTextureByte(source, ref pos) == 0)
        {
            TakeTextureByte(source, ref pos);
            return;
        }
        // The original returns opaque Bgr555. Consume the mask to locate the next color row.
        int written = 0;
        while (true)
        {
            int flag = TakeTextureByte(source, ref pos);
            if (flag == 0xFF) break;
            written += flag < 0x80 ? 1 : TakeTextureByte(source, ref pos) + 1;
            Need(written <= expected);
        }
        Need(written == expected);
    }
}
