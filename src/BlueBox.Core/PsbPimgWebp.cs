using System.Buffers.Binary;

namespace BlueBox.Core;

// Static WebP only. RFC 9649 sections 2 and 3, https://www.rfc-editor.org/rfc/rfc9649.html
// Decode in memory; the ordinary WebP preview service uses an external program.
internal static class PsbPimgWebp
{
    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException("decode-failed");
    }

    internal static PgdRaster Decode(byte[] data, CancellationToken token)
    {
        using var file = new MemoryStream(data, writable: false);
        var (width, height, animated) = WebpImages.ReadInfo(file, token);
        Require(!animated && width is > 0 and <= 16384 && height is > 0 and <= 16384 &&
            (long)width * height <= PgdDecoder.MaxPixels);
        ReadOnlyMemory<byte> alpha = default;
        for (int pos = 12; pos <= data.Length - 8;)
        {
            token.ThrowIfCancellationRequested();
            int size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 4));
            Require(size >= 0 && size <= data.Length - pos - 8);
            var tag = data.AsSpan(pos, 4);
            var payload = data.AsMemory(pos + 8, size);
            if (tag.SequenceEqual("ALPH"u8))
            {
                Require(size >= 2 && alpha.IsEmpty);
                alpha = payload;
            }
            if (tag.SequenceEqual("VP8 "u8))
            {
                var pixels = PsbPimgVp8.Decode(payload.Span, width, height, token);
                Require(pixels.Length == width * height * 4);
                if (!alpha.IsEmpty) ApplyAlpha(alpha, pixels, width, height, token);
                return new() { Width = width, Height = height, Bgra = pixels };
            }
            if (tag.SequenceEqual("VP8L"u8))
            {
                Require(size > 5 && alpha.IsEmpty);
                uint[] argb = new Lossless(payload[5..], token).Decode(width, height);
                byte[] pixels = GC.AllocateUninitializedArray<byte>(argb.Length * 4);
                for (int i = 0; i < argb.Length; ++i)
                {
                    if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
                    BinaryPrimitives.WriteUInt32LittleEndian(pixels.AsSpan(i * 4), argb[i]);
                }
                return new() { Width = width, Height = height, Bgra = pixels };
            }
            pos += 8 + size + (size & 1);
        }
        throw new InvalidDataException("decode-failed");
    }

    // ALPH contains a raw plane or a headerless VP8L image whose green plane holds the filtered alpha.
    private static void ApplyAlpha(ReadOnlyMemory<byte> alpha, byte[] pixels, int width, int height, CancellationToken token)
    {
        int flags = alpha.Span[0], filter = (flags >> 2) & 3;
        uint[]? image = (flags & 3) == 1 ? new Lossless(alpha[1..], token).Decode(width, height) : null;
        for (int y = 0; y < height; ++y)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; ++x)
            {
                int i = y * width + x, at = 4 * i + 3;
                int delta = image == null ? alpha.Span[i + 1] : (byte)(image[i] >> 8);
                int predictor = 0;
                if (filter != 0 && i != 0)
                {
                    if (x == 0) predictor = pixels[at - 4 * width];
                    else if (y == 0 || filter == 1) predictor = pixels[at - 4];
                    else if (filter == 2) predictor = pixels[at - 4 * width];
                    else predictor = Math.Clamp(pixels[at - 4] + pixels[at - 4 * width] -
                        pixels[at - 4 * width - 4], 0, 255);
                }
                pixels[at] = unchecked((byte)(predictor + delta));
            }
        }
    }

    // Fig. 20 distance ordering: smallest squared distance first, then top before left before right.
    private static readonly (int X, int Y)[] Neighborhood = (
        from y in Enumerable.Range(0, 8)
        from x in Enumerable.Range(-7, 16)
        where y > 0 || x > 0
        orderby x * x + y * y, y descending, x descending
        select (x, y)).ToArray();

    private sealed class Bits(ReadOnlyMemory<byte> data)
    {
        private int next, buffered;
        private uint word;

        internal int Read(int count)
        {
            while (buffered < count)
            {
                Require(next < data.Length);
                word |= (uint)data.Span[next++] << buffered;
                buffered += 8;
            }
            int result = (int)(word & ((1u << count) - 1));
            word >>= count;
            buffered -= count;
            return result;
        }

        internal int Length(int code)
        {
            if (code < 4) return code + 1;
            int n = (code >> 1) - 1;
            return ((2 + (code & 1)) << n) + 1 + Read(n);
        }
    }

    private sealed class Tree
    {
        private readonly int[] counts = new int[16];
        private readonly int[] symbols;

        private Tree(int[] lengths)
        {
            foreach (int n in lengths)
                if (n != 0) counts[n]++;
            symbols = new int[counts.Sum()];
            Require(symbols.Length > 0);
            Span<int> offsets = stackalloc int[16];
            int available = 1, cumulative = 0;
            for (int i = 1; i <= 15; i++)
            {
                available = 2 * available - counts[i];
                Require(available >= 0);
                offsets[i] = cumulative;
                cumulative += counts[i];
            }
            Require(available == 0 || symbols.Length == 1);
            for (int i = 0; i < lengths.Length; ++i)
                if (lengths[i] > 0) symbols[offsets[lengths[i]]++] = i;
        }

        internal int Next(Bits bits)
        {
            if (symbols.Length == 1) return symbols[0];
            int code = 0, offset = 0;
            for (int i = 1; i <= 15; ++i)
            {
                code = 2 * code + bits.Read(1);
                if (code < counts[i]) return symbols[offset + code];
                code -= counts[i];
                offset += counts[i];
            }
            throw new InvalidDataException();
        }

        internal static Tree Read(Bits bits, int alphabet)
        {
            int[] lengths = new int[alphabet];
            if (bits.Read(1) != 0)
            {
                int count = 1 + bits.Read(1);
                for (int i = 0; i < count; ++i)
                {
                    int symbol = bits.Read(i == 0 && bits.Read(1) == 0 ? 1 : 8);
                    Require(symbol < alphabet);
                    lengths[symbol] = 1;
                }
                return new(lengths);
            }
            ReadOnlySpan<byte> order = [17, 18, 0, 1, 2, 3, 4, 5, 16, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15];
            int[] codes = new int[19];
            int encoded = 4 + bits.Read(4);
            for (int i = 0; i < encoded; ++i) codes[order[i]] = bits.Read(3);
            var prefix = new Tree(codes);
            int limit = bits.Read(1) == 0 ? alphabet : 2 + bits.Read(2 + 2 * bits.Read(3));
            Require(limit <= alphabet);
            int last = 8;
            for (int i = 0; i < alphabet && limit-- > 0;)
            {
                int n = prefix.Next(bits);
                if (n < 16)
                {
                    if (n != 0) last = n;
                    lengths[i++] = n;
                    continue;
                }
                int repeat = n switch { 16 => 3 + bits.Read(2), 17 => 3 + bits.Read(3), _ => 11 + bits.Read(7) };
                Require(repeat <= alphabet - i);
                if (n == 16) lengths.AsSpan(i, repeat).Fill(last);
                i += repeat;
            }
            return new(lengths);
        }
    }

    private sealed record Transform(int Kind, int Width, int Shift = 0, uint[]? Map = null);

    private sealed class Lossless(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        private readonly Bits bits = new(data);
        private static int Reduced(int size, int shift) => (size + (1 << shift) - 1) >> shift;

        internal uint[] Decode(int width, int height)
        {
            var transforms = new Stack<Transform>();
            while (bits.Read(1) != 0)
            {
                int kind = bits.Read(2);
                Require(!transforms.Any(t => t.Kind == kind));
                if (kind < 2)
                {
                    int shift = bits.Read(3) + 2;
                    var map = Image(Reduced(width, shift), Reduced(height, shift), false);
                    transforms.Push(new(kind, width, shift, map));
                }
                else if (kind == 2) transforms.Push(new(kind, width));
                else
                {
                    int count = 1 + bits.Read(8);
                    uint[] palette = Image(count, 1, false);
                    for (int i = 1; i < count; ++i) palette[i] = Add(palette[i - 1], palette[i]);
                    int shift = count > 16 ? 0 : count > 4 ? 1 : count > 2 ? 2 : 3;
                    transforms.Push(new(kind, width, shift, palette));
                    width = Reduced(width, shift);
                }
            }
            uint[] image = Image(width, height, true);
            foreach (var t in transforms)
            {
                if (t.Kind == 3)
                {
                    uint[] expanded = new uint[t.Width * height];
                    int indexSize = 8 >> t.Shift;
                    for (int y = 0; y < height; ++y)
                    {
                        token.ThrowIfCancellationRequested();
                        for (int x = 0; x < t.Width; ++x)
                        {
                            int packed = (byte)(image[y * width + (x >> t.Shift)] >> 8);
                            int idx = packed >> (x * indexSize % 8) & ((1 << indexSize) - 1);
                            if (idx < t.Map!.Length) expanded[y * t.Width + x] = t.Map[idx];
                        }
                    }
                    image = expanded;
                    width = t.Width;
                    continue;
                }
                int columns = Reduced(width, t.Shift);
                for (int y = 0; y < height; ++y)
                {
                    token.ThrowIfCancellationRequested();
                    for (int x = 0; x < width; ++x)
                    {
                        int i = x + y * width;
                        uint code = t.Map?[(y >> t.Shift) * columns + (x >> t.Shift)] ?? 0;
                        uint pixel = image[i];
                        if (t.Kind == 0)
                            image[i] = Add(pixel, Predict(image, i, x, width, (byte)(code >> 8)));
                        else if (t.Kind == 1)
                        {
                            int g = (sbyte)(pixel >> 8);
                            int r = (byte)(pixel >> 16) + ((sbyte)code * g >> 5);
                            int b = (byte)pixel + ((sbyte)(code >> 8) * g >> 5) + ((sbyte)(code >> 16) * (sbyte)r >> 5);
                            image[i] = (pixel & 0xff00ff00) | (uint)(byte)r << 16 | (byte)b;
                        }
                        else image[i] = Add(pixel, (uint)(byte)(pixel >> 8) * 0x10001);
                    }
                }
            }
            return image;
        }

        private uint[] Image(int width, int height, bool primary)
        {
            bool hasCache = bits.Read(1) == 1;
            int cacheBits = hasCache ? bits.Read(4) : 0;
            Require(!hasCache || cacheBits is >= 1 and <= 11);
            uint[] cache = cacheBits == 0 ? [] : new uint[1 << cacheBits];
            int shift = 0, columns = 0, groupCount = 1;
            uint[]? groupIndex = null;
            if (primary && bits.Read(1) == 1)
            {
                shift = bits.Read(3) + 2;
                columns = Reduced(width, shift);
                groupIndex = Image(columns, Reduced(height, shift), false);
                foreach (uint value in groupIndex) groupCount = Math.Max(groupCount, 1 + (ushort)(value >> 8));
                Require(groupCount <= 2048);
            }
            var trees = new Tree[groupCount][];
            for (int i = 0; i < groupCount; ++i)
            {
                token.ThrowIfCancellationRequested();
                trees[i] = [Tree.Read(bits, 280 + cache.Length), Tree.Read(bits, 256), Tree.Read(bits, 256),
                    Tree.Read(bits, 256), Tree.Read(bits, 40)];
            }

            var result = new uint[width * height];
            int cursor = 0;
            while (cursor < result.Length)
            {
                token.ThrowIfCancellationRequested();
                int group = groupIndex == null ? 0 :
                    (ushort)(groupIndex[(cursor / width >> shift) * columns + (cursor % width >> shift)] >> 8);
                var tree = trees[group];
                int value = tree[0].Next(bits);
                int start = cursor;
                if (value < 256)
                {
                    int red = tree[1].Next(bits), blue = tree[2].Next(bits), alpha = tree[3].Next(bits);
                    result[cursor++] = (uint)(alpha << 24 | red << 16 | value << 8 | blue);
                }
                else if (value >= 280) result[cursor++] = cache[value - 280];
                else
                {
                    int count = bits.Length(value - 256);
                    int code = bits.Length(tree[4].Next(bits));
                    int distance = code - 120;
                    if (code <= 120)
                    {
                        var (x, y) = Neighborhood[code - 1];
                        distance = Math.Max(1, y * width + x);
                    }
                    Require(distance <= cursor && count <= result.Length - cursor);
                    for (int n = 0; n < count; ++n)
                    {
                        result[cursor] = result[cursor - distance];
                        ++cursor;
                    }
                }
                if (cacheBits != 0)
                    for (int i = start; i < cursor; ++i)
                        cache[unchecked(result[i] * 0x1e35a7bdu) >> (32 - cacheBits)] = result[i];
            }
            return result;
        }
    }

    private static uint Add(uint a, uint b) =>
        (((a & 0xff00ff) + (b & 0xff00ff)) & 0xff00ff) | (((a & 0xff00ff00) + (b & 0xff00ff00)) & 0xff00ff00);

    private static uint Average(uint a, uint b) => (a & b) + (((a ^ b) & 0xfefefefe) >> 1);

    private static uint Predict(uint[] image, int i, int x, int width, int mode)
    {
        if (i == 0) return 0xff000000;
        if (i < width) return image[i - 1];
        if (x == 0) return image[i - width];
        uint left = image[i - 1], top = image[i - width], tl = image[i - width - 1], tr = image[i - width + 1];
        return mode switch
        {
            0 => 0xff000000, 1 => left, 2 => top, 3 => tr, 4 => tl,
            5 => Average(Average(left, tr), top), 6 => Average(left, tl), 7 => Average(left, top),
            8 => Average(tl, top), 9 => Average(top, tr), 10 => Average(Average(left, tl), Average(top, tr)),
            11 => Delta(top, tl) < Delta(left, tl) ? left : top,
            12 => Clamp(left, top, tl, false), 13 => Clamp(left, top, tl, true),
            _ => throw new InvalidDataException()
        };

        static int Delta(uint a, uint b)
        {
            int sum = 0;
            for (int n = 0; n < 32; n += 8) sum += Math.Abs((byte)(a >> n) - (byte)(b >> n));
            return sum;
        }

        static uint Clamp(uint a, uint b, uint c, bool half)
        {
            uint value = 0;
            for (int n = 0; n < 32; n += 8)
            {
                int sum = (byte)(a >> n) + (byte)(b >> n), diag = (byte)(c >> n);
                int channel = half ? sum / 2 + (sum / 2 - diag) / 2 : sum - diag;
                value |= (uint)Math.Clamp(channel, 0, 255) << n;
            }
            return value;
        }
    }
}
