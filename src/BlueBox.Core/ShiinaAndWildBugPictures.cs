namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body, string Ext) ReadShiinaMi4(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(data.Length > 16 && data.StartsWith("MAI4"u8));
        int width = I(data, 8), height = I(data, 12);
        var rgb = new byte[3 * PixelCount(width, height)];
        try
        {
            DecodeMi4(data[16..], rgb, width * 3, secondVariant: true, token);
        }
        catch (InvalidDataException)
        {
            DecodeMi4(data[16..], rgb, width * 3, secondVariant: false, token);
        }
        return Raster(width, height, rgb, 3, false, false, token);
    }

    private static void DecodeMi4(ReadOnlySpan<byte> packed, byte[] raster, int stride, bool secondVariant,
        CancellationToken token)
    {
        var input = new Mi4Input(packed);
        int b = 0, g = 0, r = 0;
        for (int dst = 0; dst < raster.Length; dst += 3)
        {
            if ((dst & 0xfff) < 3) token.ThrowIfCancellationRequested();
            if (input.Take(1) == 0)
            {
                if (input.Take(1) != 0)
                {
                    b = input.Literal(); g = input.Literal(); r = input.Literal();
                }
                else
                {
                    int length = 2;
                    while (length < 5 && input.Take(1) == 0) length++;
                    int first = input.Take(length);
                    int bias = (1 << (length - 1)) - 1;
                    int maximum = (1 << length) - 1;
                    if (first == maximum && (length == 2 || length == 3 || (length == 4 && !secondVariant)))
                    {
                        int distance = stride;
                        if (!secondVariant && length == 3) distance -= 3;
                        if (!secondVariant && length == 4) distance += 3;
                        ReadMi4Reference(raster, dst, distance, out b, out g, out r);
                        if (secondVariant && length == 3)
                        {
                            b += input.Take(3) - 3;
                            g += input.Take(3) - 3;
                            r += input.Take(3) - 3;
                        }
                    }
                    else
                    {
                        int second = input.Take(length);
                        if (secondVariant && length == 2 && second == maximum)
                        {
                            int distance = stride + (input.Take(1) != 0 ? 3 : -3);
                            ReadMi4Reference(raster, dst, distance, out b, out g, out r);
                        }
                        else
                        {
                            b += first - bias;
                            g += second - bias;
                            r += input.Take(length) - bias;
                        }
                    }
                }
            }
            raster[dst] = (byte)b;
            raster[dst + 1] = (byte)g;
            raster[dst + 2] = (byte)r;
        }
    }

    private static void ReadMi4Reference(ReadOnlySpan<byte> raster, int dst, int distance,
        out int b, out int g, out int r)
    {
        Need(distance > 0 && distance <= dst);
        int src = dst - distance;
        b = raster[src]; g = raster[src + 1]; r = raster[src + 2];
    }

    private ref struct Mi4Input
    {
        private readonly ReadOnlySpan<byte> data;
        private int cursor;
        private uint control;
        private int remaining;

        internal Mi4Input(ReadOnlySpan<byte> packed)
        {
            data = packed;
            Refill();
        }

        private void Refill()
        {
            control = 0;
            int bytes = Math.Min(4, data.Length - cursor);
            for (int i = 0; i < bytes; i++)
                control |= (uint)data[cursor++] << (32 - 8 * (bytes - i));
            remaining = bytes * 8;
        }

        internal int Take(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++)
            {
                Need(remaining != 0);
                value = (value << 1) | (int)(control >> 31);
                control <<= 1;
                if (--remaining == 0) Refill();
            }
            return value;
        }

        internal byte Literal() => ReadByte(data, ref cursor);
    }

    private readonly record struct WildWpxSection(int Flags, int Start, int Size, int Packed);

    private static bool WildWbmHeader(ReadOnlySpan<byte> head, long size) =>
        head.Length >= 16 && head.StartsWith("WPX\u001aBMP"u8) && head[12] == 1 && head[14] > 0 &&
        head[15] >= 16 && 16 + head[14] * head[15] <= size;

    private static (byte[] Body, string Ext) ReadWildWbm(ReadOnlySpan<byte> file, CancellationToken token)
    {
        Need(WildWbmHeader(file, file.Length));
        int entrySize = file[15], directoryEnd = 16 + file[14] * entrySize;
        var directory = file[16..directoryEnd];
        var meta = FindWildSection(directory, entrySize, 0x10);
        Need(meta.HasValue && meta.Value.Size >= 16);
        var header = WildSectionBytes(file, directoryEnd, meta!.Value, raw: true);
        int width = U(header, 4), height = U(header, 6), depth = header[12];
        int count = PixelCount(width, height);
        Need(depth is 8 or 16 or 24 or 32);
        int components = depth / 8, stride = (width * components + 3) & -4;
        var colors = FindWildSection(directory, entrySize, 0x11);
        Need(colors.HasValue && colors.Value.Size >= (long)stride * height);
        var pixels = DecodeWildSection(file, directoryEnd, colors!.Value, stride, components, token);
        var visible = pixels.AsSpan(0, stride * height);

        if (depth == 8)
        {
            var palette = FindWildSection(directory, entrySize, 0x12);
            if (!palette.HasValue)
            {
                var gray = new byte[count];
                for (int y = 0; y < height; y++)
                    visible.Slice(y * stride, width).CopyTo(gray.AsSpan(y * width));
                return Gray(width, height, gray, false, token);
            }
            byte[] rgb = DecodeWildSection(file, directoryEnd, palette.Value, 48, 3, token);
            int n = Math.Min(256, rgb.Length / 3);
            Need(n > 0);
            Span<byte> table = stackalloc byte[4 * n];
            for (int i = 0; i < n; i++)
            {
                table[4 * i] = rgb[3 * i + 2];
                table[4 * i + 1] = rgb[3 * i + 1];
                table[4 * i + 2] = rgb[3 * i];
            }
            return FromPalette(width, height, visible, table, stride, token, bottomUp: false);
        }
        if (depth == 16)
            return Rgb16(width, height, visible, false, token, use565: false, pitch: stride);

        var alpha = FindWildSection(directory, entrySize, 0x13);
        if (!alpha.HasValue)
            return Raster(width, height, visible, components, false, false, token, stride);

        int alphaStride = (width + 3) & -4;
        Need(alpha.Value.Size >= (long)alphaStride * height);
        byte[] opacity = DecodeWildSection(file, directoryEnd, alpha.Value, alphaStride, 1, token);
        var bgra = new byte[4 * count];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int dst = 4 * (y * width + x);
                visible.Slice(y * stride + x * components, 3).CopyTo(bgra.AsSpan(dst));
                bgra[dst + 3] = opacity[y * alphaStride + x];
            }
        }
        return Encode(width, height, bgra, token);
    }

    private static WildWpxSection? FindWildSection(ReadOnlySpan<byte> directory, int entrySize, byte kind)
    {
        for (int row = 0; row < directory.Length; row += entrySize)
            if (directory[row] == kind)
                return new(directory[row + 1], I(directory, row + 4), I(directory, row + 8), I(directory, row + 12));
        return null;
    }

    private static ReadOnlySpan<byte> WildSectionBytes(ReadOnlySpan<byte> file, int directoryEnd,
        WildWpxSection section, bool raw)
    {
        int size = raw ? section.Size : section.Packed;
        Need(section.Start >= directoryEnd && section.Start <= file.Length && size > 0 &&
             size <= file.Length - section.Start && section.Size is > 0 and <= MaxBytes);
        return file.Slice(section.Start, size);
    }

    private static byte[] DecodeWildSection(ReadOnlySpan<byte> file, int directoryEnd, WildWpxSection section,
        int stride, int components, CancellationToken token)
    {
        bool raw = (section.Flags & 0x80) != 0 || section.Packed == 0;
        var packed = WildSectionBytes(file, directoryEnd, section, raw);
        if (raw) return packed.ToArray();
        var raster = new byte[section.Size];
        for (int version = 2; version >= 0; version--)
        {
            try
            {
                DecodeWildWpx(packed, raster, section.Flags, stride, components, version, token);
                return raster;
            }
            catch (InvalidDataException) when (version != 0)
            {
                // Older WPX revisions invert literals and reorder the neighborhood distances.
            }
        }
        throw new InvalidDataException("WPX 压缩版本无效。");
    }

    private static void DecodeWildWpx(ReadOnlySpan<byte> packed, byte[] output, int flags, int stride,
        int components, int version, CancellationToken token)
    {
        bool adaptive = (flags & 4) != 0, entropy = (flags & 6) != 0;
        bool explicitDistance = (flags & 1) != 0, compactDistance = (flags & 9) == 9;
        int start = (components + 3) & -4, words = entropy ? 128 : 0;
        Need(packed.Length >= start + words && output.Length >= components);
        packed[..components].CopyTo(output);
        var input = new WildWpxInput(packed[(start + words)..]);
        WildWpxCodes? codes = entropy ? new(packed.Slice(start, 128), ref input) : null;
        byte[]? dictionary = adaptive ? new byte[65536] : null;
        if (dictionary != null)
        {
            for (int color = 0; color < 256; color++)
            for (int rank = 0; rank < 256; rank++)
                dictionary[color * 256 + rank] = (byte)(255 - color - rank);
        }
        Span<int> neighbors = stackalloc int[8];
        WildOffsets(neighbors, stride, components, version);
        int minimum = components == 1 ? 2 : 1;
        for (int dst = components; dst < output.Length;)
        {
            if ((dst & 0xfff) == 0) token.ThrowIfCancellationRequested();
            if (input.Bits(1) == (version == 0 ? 0 : 1))
            {
                int symbol = codes == null ? input.Byte() : codes.Next(ref input);
                if (dictionary != null)
                {
                    var ranks = dictionary.AsSpan(256 * output[dst - components], 256);
                    byte value = ranks[symbol];
                    ranks[..symbol].CopyTo(ranks[1..]);
                    ranks[0] = value;
                    symbol = value;
                }
                output[dst++] = (byte)symbol;
                continue;
            }

            int count = minimum, distance;
            if (!explicitDistance)
                distance = neighbors[input.Bits(3)];
            else if (compactDistance || version == 2)
            {
                if (input.Bits(1) == 0)
                    distance = neighbors[input.Bits(3)];
                else
                {
                    count = compactDistance || input.Bits(1) != 0 ? 2 : 3;
                    distance = 1 + input.Byte();
                    if (count == 3) distance += input.Byte() << 8;
                }
            }
            else if (input.Bits(1) != 0)
                distance = neighbors[input.Bits(3)];
            else
            {
                count = 2;
                distance = 1 + input.Byte();
            }
            if (input.Bits(1) == 0) count += input.ExtendedCount();
            Need(count <= output.Length - dst && distance > 0 && distance <= dst);
            for (int stop = dst + count; dst < stop; dst++)
                output[dst] = output[dst - distance];
        }
    }

    private static void WildOffsets(Span<int> distances, int stride, int components, int version)
    {
        bool spatial = 5 * components < stride;
        int above = spatial ? stride : 5 * components;
        int aboveLeft = spatial ? stride - components : 4 * components;
        int aboveRight = spatial ? stride + components : 6 * components;
        int aboveRightTwo = spatial ? stride + 2 * components : 7 * components;
        int twoLines = spatial ? 2 * stride : 8 * components;
        if (version == 0)
        {
            distances[0] = above;
            distances[1] = twoLines;
            distances[2] = components * 2;
            distances[3] = aboveRightTwo;
            distances[4] = components;
            distances[5] = components * 3;
            distances[6] = aboveLeft;
            distances[7] = aboveRight;
        }
        else
        {
            distances[0] = components;
            distances[1] = components * 2;
            distances[2] = components * 3;
            distances[3] = aboveLeft;
            distances[4] = above;
            distances[5] = aboveRight;
            distances[6] = aboveRightTwo;
            distances[7] = twoLines;
        }
    }

    private sealed class WildWpxCodes
    {
        private readonly int[] links = new int[2 * (256 * 15 + 1)];

        internal WildWpxCodes(ReadOnlySpan<byte> lengths, ref WildWpxInput input)
        {
            int next = 1;
            for (int symbol = 0; symbol < 256; symbol++)
            {
                int width = (lengths[symbol / 2] >> (4 * (symbol & 1))) & 15;
                if (width == 0) continue;
                int code = input.Bits(width), node = 0;
                for (int bit = width - 1; bit >= 0; bit--)
                {
                    int edge = 2 * node + ((code >> bit) & 1);
                    if (bit == 0)
                    {
                        Need(links[edge] == 0);
                        links[edge] = -1 - symbol;
                    }
                    else
                    {
                        if (links[edge] == 0) links[edge] = next++;
                        node = links[edge];
                        Need(node > 0);
                    }
                }
            }
        }

        internal int Next(ref WildWpxInput input)
        {
            int node = 0;
            do
            {
                node = links[2 * node + input.Bits(1)];
                Need(node != 0);
            }
            while (node > 0);
            return -1 - node;
        }
    }

    private ref struct WildWpxInput(ReadOnlySpan<byte> source)
    {
        private readonly ReadOnlySpan<byte> data = source;
        private int cursor, remaining, control;

        internal int Byte() => ReadByte(data, ref cursor);

        internal int Bits(int count)
        {
            int value = 0;
            while (count-- > 0)
            {
                if (remaining == 0)
                {
                    control = Byte();
                    remaining = 8;
                }
                value = (value << 1) | ((control >> --remaining) & 1);
            }
            return value;
        }

        internal int ExtendedCount()
        {
            int width = 1;
            while (Bits(1) == 0) Need(++width <= 26);
            return (1 << width) + Bits(width) - 1;
        }
    }
}
