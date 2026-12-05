using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private const string MagesConsoleTexture = "MAGES PS3/PSV Image Format";
    private const int KidKlzBlockSize = 0x4000;
    private static ReadOnlySpan<byte> Ktx1Identifier =>
        [0xAB,0x4B,0x54,0x58,0x20,0x31,0x31,0xBB,0x0D,0x0A,0x1A,0x0A];

    private static string? ConsoleTextureCandidate(ReadOnlySpan<byte> head, string extension, long size)
    {
        if (size >= 68 && head.StartsWith(Ktx1Identifier)) return "KTX";
        if (size >= 64 && (head.StartsWith("MIG."u8) || head.StartsWith("GIM."u8))) return "GIM";
        if (TrySonyTimLayout(head, size, out _)) return "TIM";
        if (head.Length >= 13 && head.StartsWith("LZS\0"u8) &&
            I(head, 4) is >= 64 and <= MaxBytes && (head[8] & 15) == 15 &&
            head[9..].StartsWith("TIM2"u8))
            return "TIM2/PS2 compressed";
        if (extension == ".klz" && head.Length >= 11 && ConsoleI32(head, 0, false) is >= 64 and <= MaxBytes)
        {
            int firstBlock = ConsoleU16(head, 4, false);
            if (firstBlock > KidKlzBlockSize && size >= 6 + KidKlzBlockSize && head[6..].StartsWith("TIM2"u8) ||
                firstBlock is >= 5 and <= KidKlzBlockSize && firstBlock <= size - 6 &&
                (head[6] & 15) == 0 && head[7..].StartsWith("TIM2"u8))
                return "KLZ/KID PS2 compressed TIM2";
        }
        if ((head.StartsWith("LBG "u8) || extension is ".lbg" or "") &&
            TryKidLbgLayout(head, size, out _))
            return "LBG/PS2-SPC";
        if (extension == ".spc" && IsKidSpc(head)) return "SPC/PS2";
        return null;
    }

    private static (byte[] Body, string Ext) ReadConsoleTexture(byte[] input, string tag, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return tag switch
        {
            "TIM" => ReadSonyTim(input, token),
            "KTX" => ReadKtx1(input, token),
            "GIM" => ReadGim(input, token),
            "TIM2/PS2 compressed" => ReadTim2(ExpandConsoleLzss(input, 8, token), token),
            "KLZ/KID PS2 compressed TIM2" => ReadTim2(ExpandKidKlz(input, token), token),
            "LBG/PS2-SPC" => ReadKidLbg(input, token),
            "SPC/PS2" => ReadKidLbg(ExpandConsoleLzss(input, 4, token), token),
            MagesConsoleTexture => ReadMagesConsoleTexture(input, token),
            _ => throw new InvalidDataException("没有相应的主机纹理读取器。"),
        };
    }

    private static int ConsoleI32(ReadOnlySpan<byte> data, int pos, bool little) =>
        little ? I(data, pos) : BinaryPrimitives.ReadInt32BigEndian(data[pos..]);

    private static int ConsoleU16(ReadOnlySpan<byte> data, int pos, bool little) =>
        little ? U(data, pos) : BinaryPrimitives.ReadUInt16BigEndian(data[pos..]);

    private readonly record struct SonyTimLayout(int Mode, int Width, int Height, int Pitch, int Colors, int ImageOffset);

    private static bool TrySonyTimLayout(ReadOnlySpan<byte> head, long length, out SonyTimLayout layout)
    {
        layout = default;
        if (head.Length < 20 || I(head, 0) != 0x10) return false;
        int flags = I(head, 4), mode = flags & 3;
        bool indexed = mode < 2;
        if ((flags & ~0xB) != 0 || indexed != ((flags & 8) != 0)) return false;
        int image = 8, colors = 0;
        if (indexed)
        {
            int clutSize = I(head, 8);
            long entries = (long)U(head, 16) * U(head, 18);
            if (entries is <= 0 or > 256 || clutSize != 12 + 2 * entries || clutSize > length - 20) return false;
            colors = (int)entries;
            image += clutSize;
        }
        if (image > head.Length - 12) return true;
        int words = U(head, image + 8), height = U(head, image + 10);
        int pitch = 2 * words;
        int width = mode switch { 0 => words * 4, 1 => words * 2, 2 => words, _ => pitch / 3 };
        long imageBytes = (long)pitch * height;
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels ||
            (mode == 3 && pitch != width * 3) || I(head, image) != 12L + imageBytes ||
            image + 12L + imageBytes != length) return false;
        layout = new(mode, width, height, pitch, colors, image);
        return true;
    }

    private static (byte[] Body, string Ext) ReadSonyTim(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(TrySonyTimLayout(data, data.Length, out var layout) && layout.Width > 0);
        int mode = layout.Mode, width = layout.Width, height = layout.Height, pitch = layout.Pitch;
        var source = data[(layout.ImageOffset + 12)..];
        if (mode == 2) return Rgb16(width, height, source, false, token, false);
        if (mode == 3) return Raster(width, height, source, 3, false, false, token);

        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            var row = source.Slice(y * pitch, pitch);
            for (int x = 0; x < width; x++)
            {
                int color = mode == 0 ? (row[x / 2] >> (4 * (x & 1))) & 15 : row[x];
                Need(color < layout.Colors);
                int word = U(data, 20 + 2 * color);
                int outPos = 4 * (y * width + x);
                pixels[outPos] = (byte)(((word >> 10) & 31) << 3);
                pixels[outPos + 1] = (byte)(((word >> 5) & 31) << 3);
                pixels[outPos + 2] = (byte)((word & 31) << 3);
                pixels[outPos + 3] = word == 0 ? (byte)0 : (byte)255;
            }
        }
        return Encode(width, height, pixels, token);
    }

    private static (byte[] Body, string Ext) ReadKtx1(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(data.Length >= 68 && data.StartsWith(Ktx1Identifier));
        int byteOrder = I(data, 12);
        Need(byteOrder is 0x04030201 or 0x01020304);
        bool little = byteOrder == 0x04030201;
        int glType = ConsoleI32(data, 16, little), glTypeSize = ConsoleI32(data, 20, little);
        int format = ConsoleI32(data, 24, little), internalFormat = ConsoleI32(data, 28, little);
        int width = ConsoleI32(data, 36, little), height = ConsoleI32(data, 40, little);
        int count = PixelCount(width, height);
        Need(glTypeSize == 1 && ConsoleI32(data, 44, little) == 0 && ConsoleI32(data, 48, little) == 0 &&
            ConsoleI32(data, 52, little) == 1);
        int blockMode = internalFormat switch { 0x83F0 or 0x83F1 => 1, 0x83F2 => 3, 0x83F3 => 5, _ => 0 };
        int channels = internalFormat switch { 0x8051 when format == 0x1907 => 3, 0x8058 when format == 0x1908 => 4, _ => 0 };
        Need(blockMode != 0 ? glType == 0 && format == 0 : glType == 0x1401 && channels != 0);

        int mips = ConsoleI32(data, 56, little), metadata = ConsoleI32(data, 60, little);
        Need(mips >= 0 && mips <= 32 && metadata >= 0 && (metadata & 3) == 0 && metadata <= data.Length - 68);
        int endMetadata = 64 + metadata;
        for (int pos = 64; pos < endMetadata;)
        {
            token.ThrowIfCancellationRequested();
            int bytes = ConsoleI32(data, pos, little);
            pos += 4;
            Need(bytes > 1 && bytes <= endMetadata - pos);
            Need(data.Slice(pos, bytes).IndexOf((byte)0) > 0);
            int padding = (-bytes) & 3;
            Need(padding <= endMetadata - pos - bytes &&
                data.Slice(pos + bytes, padding).IndexOfAnyExcept((byte)0) < 0);
            pos += bytes + padding;
        }

        int image = endMetadata;
        int start = image + 4;
        int firstLength = ConsoleI32(data, image, little);
        for (int mip = 0; mip < Math.Max(1, mips); mip++)
        {
            Need(image <= data.Length - 4);
            int w = Math.Max(1, width >> mip), h = Math.Max(1, height >> mip);
            int bytes = ConsoleI32(data, image, little);
            long required = blockMode == 0 ? (long)((w * channels + 3) & ~3) * h :
                (long)((w + 3) / 4) * ((h + 3) / 4) * (blockMode == 1 ? 8 : 16);
            Need(bytes == required && bytes <= data.Length - image - 4);
            image += 4 + bytes;
        }
        Need(image == data.Length);
        var payload = data.Slice(start, firstLength);
        var pixels = new byte[count * 4];
        if (blockMode != 0)
        {
            DdsBlocks(payload, width, height, blockMode, pixels, token);
            if (internalFormat == 0x83F0)
            {
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    if ((i & 0xFFFF) == 3) token.ThrowIfCancellationRequested();
                    pixels[i] = 255;
                }
            }
        }
        else
        {
            int pitch = (width * channels + 3) & ~3;
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                var row = payload.Slice(y * pitch, width * channels);
                for (int x = 0; x < width; x++)
                    ToBgra(row.Slice(x * channels, channels), pixels.AsSpan(4 * (y * width + x), 4), channels == 4);
            }
        }
        return Encode(width, height, pixels, token);
    }

    private static (byte[] Body, string Ext) ReadGim(ReadOnlySpan<byte> data, CancellationToken token)
    {
        bool little = data.StartsWith("MIG."u8);
        Need(data.Length >= 64 && (little || data.StartsWith("GIM."u8)));
        ReadOnlySpan<byte> image = default, palette = default;
        int offset = 16, sections = 0;
        while (offset < data.Length)
        {
            token.ThrowIfCancellationRequested();
            Need(offset <= data.Length - 16 && ++sections <= 128);
            int id = ConsoleU16(data, offset, little);
            if (id == 0xFF) break;
            int size = ConsoleI32(data, offset + 4, little), next = ConsoleI32(data, offset + 8, little);
            int header = ConsoleI32(data, offset + 12, little);
            if (next == 0) next = size;
            Need(size >= 16 && size <= data.Length - offset && header >= 16 && header <= size &&
                next >= 16 && next <= data.Length - offset);
            if (id == 4 && image.IsEmpty) image = data.Slice(offset + header, size - header);
            if (id == 5 && palette.IsEmpty) palette = data.Slice(offset + header, size - header);
            offset += next;
        }
        Need(image.Length >= 32);
        int format = ConsoleU16(image, 4, little), order = ConsoleU16(image, 6, little);
        int width = ConsoleU16(image, 8, little), height = ConsoleU16(image, 10, little);
        int count = PixelCount(width, height);
        int depth = ConsoleU16(image, 12, little);
        int expectedDepth = format switch { 0 or 1 or 2 => 16, 3 => 32, 4 => 4, 5 => 8, _ => 0 };
        Need(expectedDepth != 0 && depth == expectedDepth && order is 0 or 1);
        var source = GimPixelData(image, little);
        int pitch = ((width * depth + 127) / 128) * 16;
        int tileWidth = depth >= 16 ? 32 : 16;
        int tileHeight = depth >= 16 ? 4 : 8;
        Need((long)pitch * height <= source.Length &&
            (order == 0 || pitch % tileWidth == 0 && height % tileHeight == 0 &&
                (depth != 4 || (width & 1) == 0)));

        int paletteFormat = -1, paletteUnit = 0, colors = 0;
        ReadOnlySpan<byte> paletteData = default;
        if (depth <= 8)
        {
            Need(palette.Length >= 32);
            paletteFormat = ConsoleU16(palette, 4, little);
            Need(paletteFormat is >= 0 and <= 3);
            paletteUnit = paletteFormat == 3 ? 4 : 2;
            paletteData = GimPixelData(palette, little);
            colors = Math.Min(1 << depth, paletteData.Length / paletteUnit);
            Need(colors > 0);
        }

        var pixels = new byte[count * 4];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int column = x * depth / 8;
                int at = order == 0 ? y * pitch + column :
                    ((y / tileHeight) * pitch / tileWidth + column / tileWidth) * tileWidth * tileHeight +
                    (y % tileHeight) * tileWidth + column % tileWidth;
                var pixel = pixels.AsSpan(4 * (y * width + x), 4);
                switch (depth)
                {
                    case 32:
                        source.Slice(at, 4).CopyTo(pixel);
                        break;
                    case 16:
                        ReadGim16(ConsoleU16(source, at, little), format, pixel);
                        break;
                    default:
                        int index = depth == 4 ? (source[at] >> (4 * (x & 1))) & 15 : source[at];
                        Need(index < colors);
                        int color = paletteUnit * index;
                        if (paletteUnit == 4) ToBgra(paletteData.Slice(color, 4), pixel, true);
                        else ReadGim16(ConsoleU16(paletteData, color, little), paletteFormat, pixel);
                        break;
                }
            }
        }
        return Encode(width, height, pixels, token);
    }

    private static ReadOnlySpan<byte> GimPixelData(ReadOnlySpan<byte> part, bool little)
    {
        int start = ConsoleI32(part, 28, little);
        Need(start >= 32 && start <= part.Length);
        return part[start..];
    }

    private static void ReadGim16(int color, int format, Span<byte> bgra)
    {
        if (format == 2)
        {
            for (int i = 0; i < 4; i++) bgra[i] = (byte)(((color >> (4 * i)) & 15) << 4);
            return;
        }
        bgra[0] = (byte)((color & 31) << 3);
        bgra[1] = format == 0 ? (byte)(((color >> 5) & 63) << 2) : (byte)(((color >> 5) & 31) << 3);
        bgra[2] = (byte)(((color >> (format == 0 ? 11 : 10)) & 31) << 3);
        bgra[3] = format == 0 || (color & 0x8000) != 0 ? (byte)255 : (byte)0;
    }

    private static byte[] ExpandConsoleLzss(ReadOnlySpan<byte> input, int start, CancellationToken token)
    {
        Need(input.Length > start && (start == 4 || input.StartsWith("LZS\0"u8)));
        int length = I(input, start - 4);
        Need(length is > 32 and <= MaxBytes);
        return LegacyCompression.Lzss(input[start..], token, length, budget: MaxBytes);
    }

    internal static byte[] ExpandKidKlz(ReadOnlySpan<byte> input, CancellationToken token)
    {
        Need(input.Length >= 6);
        int length = ConsoleI32(input, 0, false);
        Need(length is >= 64 and <= MaxBytes);
        var output = new byte[length];
        int readAt = 4, written = 0;
        byte previousFirst = 0;
        while (written < length)
        {
            token.ThrowIfCancellationRequested();
            Need(readAt <= input.Length - 2);
            int packed = ConsoleU16(input, readAt, false);
            readAt += 2;
            int needed = Math.Min(KidKlzBlockSize, length - written);
            var block = output.AsSpan(written, needed);
            if (packed > KidKlzBlockSize)
            {
                Need(KidKlzBlockSize <= input.Length - readAt);
                input.Slice(readAt, needed).CopyTo(block);
                readAt += KidKlzBlockSize;
            }
            else
            {
                Need(packed > 0 && packed <= input.Length - readAt);
                DecodeKidKlzBlock(input.Slice(readAt, packed), block, previousFirst);
                previousFirst = block[0];
                readAt += packed;
            }
            written += needed;
        }
        Need(readAt == input.Length);
        return output;
    }

    // The KLZ match word contains an 11-bit distance minus one and a 5-bit length minus three.
    private static void DecodeKidKlzBlock(ReadOnlySpan<byte> source, Span<byte> output, byte previousFirst)
    {
        int input = 0, written = 0;
        while (input < source.Length && written < output.Length)
        {
            int flags = source[input++];
            for (int bit = 0; bit < 8 && input < source.Length && written < output.Length; bit++)
            {
                if ((flags & (1 << bit)) == 0)
                {
                    output[written++] = source[input++];
                    continue;
                }
                Need(input <= source.Length - 2);
                int word = ConsoleU16(source, input, false);
                input += 2;
                int distance = (word >> 5) + 1, length = (word & 31) + 3;
                Need(length <= output.Length - written);
                for (int i = 0; i < length; i++, written++)
                    output[written] = written >= distance ? output[written - distance] :
                        written != 0 ? output[0] : previousFirst;
            }
        }
        Need(input == source.Length && written == output.Length);
    }

    private readonly record struct KidLbgLayout(int Offset, int Width, int Height, int RowPadding);

    private static bool TryKidLbgLayout(ReadOnlySpan<byte> head, long length, out KidLbgLayout layout)
    {
        layout = default;
        if (head.Length < 8) return false;
        int offset = head.StartsWith("LBG "u8) ? 0 : I(head, 0);
        if (offset != 0 && (offset < 8 || offset > 0x50)) return false;
        if (offset > head.Length - 8 || !head[offset..].StartsWith("LBG "u8)) return false;
        int width = (short)U(head, offset + 4), height = (short)U(head, offset + 6);
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels) return false;
        long pixels = (long)width * height * 4;
        int rows = height * (width / 126 + 1), padding = 0;
        if (offset != 0)
        {
            int declared = I(head, 4);
            long extra = declared - 16L - pixels;
            if (declared != 0 && (extra < 0 || extra % rows != 0)) return false;
            padding = declared == 0 ? 8 : (int)(extra / rows);
        }
        if (offset + 16L + pixels + (long)rows * padding > length) return false;
        layout = new(offset, width, height, padding);
        return true;
    }

    private static bool IsKidSpc(ReadOnlySpan<byte> head)
    {
        int length = I(head, 0);
        if (length is <= 32 or > MaxBytes) return false;
        Span<byte> decoded = stackalloc byte[0x50 + 8];
        int read = 4, written = 0;
        // At this length a dictionary slot either refers to this prefix or contains its initial zero.
        while (read < head.Length && written < decoded.Length)
        {
            int flags = head[read++];
            for (int bit = 0; bit < 8 && read < head.Length && written < decoded.Length; bit++)
            {
                if ((flags & (1 << bit)) != 0)
                {
                    decoded[written++] = head[read++];
                    continue;
                }
                if (head.Length - read < 2) break;
                int lo = head[read++], hi = head[read++];
                int slot = lo | ((hi & 0xF0) << 4);
                int count = Math.Min(3 + (hi & 15), decoded.Length - written);
                for (int i = 0; i < count; i++, written++)
                {
                    int previous = (slot + i - 0xFEE) & 0xFFF;
                    decoded[written] = previous < written ? decoded[previous] : (byte)0;
                }
            }
        }
        return TryKidLbgLayout(decoded[..written], length, out _);
    }

    private static (byte[] Body, string Ext) ReadKidLbg(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(TryKidLbgLayout(data, data.Length, out var layout));
        int width = layout.Width, height = layout.Height;
        int pos = layout.Offset + 16;
        var pixels = new byte[width * height * 4];
        for (int x = 0; x <= width; x += 126)
        {
            int cols = Math.Min(126, width - x);
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int column = 0; column < cols; column++, pos += 4)
                {
                    var pixel = pixels.AsSpan(4 * (y * width + x + column), 4);
                    ToBgra(data.Slice(pos, 4), pixel, true);
                    pixel[3] = pixel[3] >= 127 ? (byte)255 : (byte)(pixel[3] * 2);
                }
                pos += layout.RowPadding;
            }
        }
        return Encode(width, height, pixels, token);
    }

    private static bool MagesConsoleHeader(ReadOnlySpan<byte> head, string extension, long length)
    {
        if (extension.Length != 0 || head.Length < 8) return false;
        int width = (short)U(head, 0), height = (short)U(head, 2), depth = U(head, 4);
        long count = (long)width * height;
        return width > 0 && height > 0 && count <= MaxPixels &&
            (depth == 32 && length == 8 + 4 * count || depth == 8 && length == 264 + count);
    }

    private static (byte[] Body, string Ext) ReadMagesConsoleTexture(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(MagesConsoleHeader(data, "", data.Length));
        int width = U(data, 0), height = U(data, 2), depth = U(data, 4), count = width * height;
        var pixels = new byte[count * 4];
        for (int i = 0; i < count; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            var pixel = pixels.AsSpan(i * 4, 4);
            if (depth == 32)
            {
                data.Slice(8 + 4 * i, 4).CopyTo(pixel);
                pixel.Reverse();
            }
            else
            {
                int color = data[264 + i];
                Need(color < 64);
                data.Slice(8 + 4 * color, 4).CopyTo(pixel);
            }
        }
        return Encode(width, height, pixels, token);
    }
}
