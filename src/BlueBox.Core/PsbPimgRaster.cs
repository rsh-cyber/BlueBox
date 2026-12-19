using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;

namespace BlueBox.Core;

// The general preview path uses OS image codecs. The stage-only path must also work without them.
internal static class PsbPimgRaster
{
    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("decode-failed");
    }

    internal static PgdRaster Png(byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Require(data.Length >= 45);
        int width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16));
        int height = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20));
        Require(width is > 0 and <= 32768 && height is > 0 and <= 32768 && (long)width * height <= PgdDecoder.MaxPixels);
        // Validate all PNG chunks/CRCs, IDAT order, scanline lengths, filter types and the zlib trailer.
        Require(MappedPngRepair.ValidatedLength(data, token) == data.Length);
        int depth = data[24], type = data[25];
        int channels = type switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => throw new InvalidDataException() };
        int bits = depth * channels;
        int pixelStride = (bits + 7) / 8;
        byte[]? palette = null, transparency = null;
        using var idat = new MemoryStream();
        for (int pos = 8; pos <= data.Length - 12;)
        {
            token.ThrowIfCancellationRequested();
            int size = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(pos));
            var tag = data.AsSpan(pos + 4, 4);
            if (tag.SequenceEqual("IDAT"u8)) idat.Write(data, pos + 8, size);
            else if (tag.SequenceEqual("PLTE"u8)) palette = data.AsSpan(pos + 8, size).ToArray();
            else if (tag.SequenceEqual("tRNS"u8))
            {
                Require(transparency == null && idat.Length == 0 &&
                    (type == 0 && size == 2 || type == 2 && size == 6 ||
                     type == 3 && palette != null && size > 0 && size <= palette.Length / 3));
                transparency = data.AsSpan(pos + 8, size).ToArray();
            }
            else Require(!tag.SequenceEqual("acTL"u8));
            pos += size + 12;
        }

        byte[] pixels = new byte[width * height * 4];
        idat.Position = 0;
        using var zip = new ZLibStream(idat, CompressionMode.Decompress);
        if (data[28] == 0) Pass(0, 0, 1, 1);
        else
        {
            Pass(0, 0, 8, 8); Pass(4, 0, 8, 8); Pass(0, 4, 4, 8);
            Pass(2, 0, 4, 4); Pass(0, 2, 2, 4); Pass(1, 0, 2, 2); Pass(0, 1, 1, 2);
        }
        Require(zip.ReadByte() == -1);
        return new() { Width = width, Height = height, Bgra = pixels };

        void Pass(int x0, int y0, int dx, int dy)
        {
            if (width <= x0 || height <= y0) return;
            int columns = (width - x0 + dx - 1) / dx;
            int size = (columns * bits + 7) / 8;
            byte[] row = new byte[size], prev = new byte[size];
            for (int y = y0; y < height; y += dy)
            {
                token.ThrowIfCancellationRequested();
                int filter = zip.ReadByte();
                zip.ReadExactly(row);
                for (int i = 0; i < size; ++i)
                {
                    int left = i >= pixelStride ? row[i - pixelStride] : 0;
                    int up = prev[i];
                    int delta = filter switch
                    {
                        0 => 0, 1 => left, 2 => up, 3 => (left + up) >> 1,
                        4 => Paeth(left, up, i >= pixelStride ? prev[i - pixelStride] : 0),
                        _ => throw new InvalidDataException()
                    };
                    row[i] = unchecked((byte)(row[i] + delta));
                }
                for (int col = 0, at = (y * width + x0) * 4; col < columns; ++col, at += dx * 4)
                {
                    int start = col * channels;
                    if (depth == 8 && type == 6)
                    {
                        pixels[at] = row[start + 2]; pixels[at + 1] = row[start + 1];
                        pixels[at + 2] = row[start]; pixels[at + 3] = row[start + 3];
                        continue;
                    }
                    int first = Sample(row, start, depth);
                    if (type == 3)
                    {
                        int idx = first * 3;
                        Require(idx + 2 < palette!.Length);
                        pixels[at] = palette[idx + 2]; pixels[at + 1] = palette[idx + 1]; pixels[at + 2] = palette[idx];
                        pixels[at + 3] = transparency != null && first < transparency.Length ? transparency[first] : (byte)255;
                        continue;
                    }
                    bool gray = type is 0 or 4;
                    int green = gray ? first : Sample(row, start + 1, depth);
                    int blue = gray ? first : Sample(row, start + 2, depth);
                    bool chroma = transparency != null && first == BinaryPrimitives.ReadUInt16BigEndian(transparency) &&
                        (gray || green == BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(2)) &&
                        blue == BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(4)));
                    pixels[at] = Scale(blue, depth); pixels[at + 1] = Scale(green, depth);
                    pixels[at + 2] = Scale(first, depth);
                    pixels[at + 3] = type is 4 or 6 ? Scale(Sample(row, start + channels - 1, depth), depth)
                        : chroma ? (byte)0 : (byte)255;
                }
                (row, prev) = (prev, row);
            }
        }
    }

    private static int Paeth(int left, int up, int diagonal)
    {
        int a = Math.Abs(up - diagonal), b = Math.Abs(left - diagonal);
        int c = Math.Abs(left + up - 2 * diagonal);
        return a <= b && a <= c ? left : b <= c ? up : diagonal;
    }

    private static int Sample(ReadOnlySpan<byte> row, int index, int bits)
    {
        if (bits == 16) return BinaryPrimitives.ReadUInt16BigEndian(row[(index * 2)..]);
        if (bits == 8) return row[index];
        int bit = index * bits;
        return (row[bit / 8] >> (8 - bits - (bit & 7))) & ((1 << bits) - 1);
    }

    private static byte Scale(int value, int depth) => (byte)(value * 255 / ((1 << depth) - 1));

    internal static PgdRaster Bitmap(byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int I32(int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset));
        ushort U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
        Require(data.Length >= 54 && data.AsSpan().StartsWith("BM"u8) && I32(2) == data.Length);
        int at = I32(10), dib = I32(14), width = I32(18), rawHeight = I32(22), bits = U16(28), codec = I32(30);
        Require(dib is 40 or 52 or 56 or 108 or 124 && at >= 14 + dib && at <= data.Length &&
            U16(26) == 1 && width is > 0 and <= 32768 && rawHeight is >= -32768 and <= 32768 and not 0 &&
            width * Math.Abs((long)rawHeight) <= PgdDecoder.MaxPixels &&
            (codec == 0 && bits is 1 or 4 or 8 or 16 or 24 or 32 || codec is 3 or 6 && bits is 16 or 32));
        int height = Math.Abs(rawHeight);
        int stride = (width * bits + 31) / 32 * 4;
        Require((long)stride * height <= data.Length - at);
        int colors = bits <= 8 ? (I32(46) == 0 ? 1 << bits : I32(46)) : 0;
        Require(colors is >= 0 and <= 256 && 14 + dib + colors * 4 <= at);
        uint[] masks = [31u, 31u << 5, 31u << 10, 0u];
        if (codec is 3 or 6)
        {
            bool hasAlpha = dib >= 56 || codec == 6;
            Require(at >= (hasAlpha ? 70 : 66));
            masks = [(uint)I32(62), (uint)I32(58), (uint)I32(54), hasAlpha ? (uint)I32(66) : 0];
            uint used = 0;
            for (int i = 0; i < 4; ++i)
            {
                uint mask = masks[i], shifted = mask >> BitOperations.TrailingZeroCount(mask);
                Require((mask != 0 || i == 3 && codec != 6) && (used & mask) == 0 &&
                    (shifted & unchecked(shifted + 1)) == 0 && (bits == 32 || mask <= ushort.MaxValue));
                used |= mask;
            }
        }
        byte[] pixels = new byte[width * height * 4];
        bool reservedAlpha = codec == 0 && bits == 32;
        for (int y = 0; y < height; ++y)
        {
            token.ThrowIfCancellationRequested();
            var row = data.AsSpan(at + (rawHeight < 0 ? y : height - 1 - y) * stride, stride);
            for (int x = 0, dst = y * width * 4; x < width; ++x, dst += 4)
            {
                if (bits <= 8)
                {
                    int index = Sample(row, x, bits);
                    Require(index < colors);
                    data.AsSpan(14 + dib + index * 4, 3).CopyTo(pixels.AsSpan(dst));
                    pixels[dst + 3] = 255;
                }
                else if (codec == 0 && bits >= 24)
                {
                    int count = bits / 8;
                    row.Slice(x * count, count).CopyTo(pixels.AsSpan(dst));
                    if (count == 3) pixels[dst + 3] = 255;
                    if (pixels[dst + 3] != 0) reservedAlpha = false;
                }
                else
                {
                    uint value = bits == 16 ? BinaryPrimitives.ReadUInt16LittleEndian(row[(x * 2)..])
                        : BinaryPrimitives.ReadUInt32LittleEndian(row[(x * 4)..]);
                    for (int i = 0; i < 4; ++i)
                    {
                        uint mask = masks[i];
                        int shift = BitOperations.TrailingZeroCount(mask);
                        uint max = mask >> shift;
                        pixels[dst + i] = mask == 0 ? (byte)255 :
                            (byte)((((value & mask) >> shift) * 255UL + max / 2) / max);
                    }
                }
            }
        }
        // In an unmasked 32-bit DIB an entirely unused fourth byte is padding.
        if (reservedAlpha)
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        return new() { Width = width, Height = height, Bgra = pixels };
    }
}
