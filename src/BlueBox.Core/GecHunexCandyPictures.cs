using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? LegacyCompressedPictureCandidate(ReadOnlySpan<byte> head, string extension, long size)
    {
        if (head.Length >= 16 && size > 16 && head.StartsWith("MAI4"u8) && I(head, 8) > 0 && I(head, 12) > 0)
            return "MI4";
        if (WildWbmHeader(head, size)) return "WBM";
        if (HunexCbgHeader(head, size)) return "CompressedBG_MT";
        if (extension == ".gec" && YellowPigGecHeader(head, size)) return "GEC";
        if (head.Length >= 14 && (extension == ".epf" || I(head, 0) is 0x0e00 or unchecked((int)0x80020a00)) &&
            CandyEpfHeader(head, size)) return "EPF";
        return null;
    }

    private static bool YellowPigGecHeader(ReadOnlySpan<byte> head, long size)
    {
        if (head.Length < 17 || head[0] > 1 || (short)U(head, 1) < 0 || (short)U(head, 3) < 0 ||
            U(head, 5) == 0 || U(head, 7) == 0) return false;
        int offset = I(head, 13), start = head[0] == 1 ? 29 : 17;
        if (offset < 4 || offset > size - start) return false;
        if (head[0] == 0) return true;
        if (head.Length < 29 || U(head, 21) == 0 || U(head, 23) == 0) return false;
        int alpha = I(head, 9), alphaData = I(head, 25);
        return alpha >= offset && alphaData >= 4 && (long)start + alpha + alphaData < size;
    }

    internal static (byte[] Body, string Ext) ReadYellowPigGec(ReadOnlySpan<byte> file, CancellationToken token,
        out int x, out int y)
    {
        Need(YellowPigGecHeader(file, file.Length));
        x = U(file, 1); y = U(file, 3);
        int width = U(file, 5), height = U(file, 7), count = PixelCount(width, height);
        bool masked = file[0] == 1;
        int start = masked ? 29 : 17, colorData = start + I(file, 13);
        int alpha = masked ? start + I(file, 9) : file.Length;
        var rgb = new byte[3 * count];
        DecodeGecColor(file[start..colorData], file[colorData..alpha], rgb, token);
        if (!masked)
            return Raster(width, height, rgb, 3, true, false, token);

        int alphaWidth = U(file, 21), alphaHeight = U(file, 23), alphaData = alpha + I(file, 25);
        Need(x <= alphaWidth - width && y <= alphaHeight - height);
        var opacity = new byte[PixelCount(alphaWidth, alphaHeight)];
        var abits = new PdtLsb(file[alpha..alphaData]);
        int src = alphaData;
        for (int dst = 0; dst < opacity.Length;)
        {
            if ((dst & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int run = abits.Next() == 0 ? 1 : GecPositive(ref abits);
            Need(run <= opacity.Length - dst);
            opacity.AsSpan(dst, run).Fill(ReadByte(file, ref src));
            dst += run;
        }

        var bgra = new byte[4 * count];
        for (int row = 0; row < height; row++)
        {
            token.ThrowIfCancellationRequested();
            int colorAt = (height - 1 - row) * width * 3;
            int alphaAt = (alphaHeight - 1 - y - row) * alphaWidth + x;
            for (int col = 0, dst = row * width * 4; col < width; col++, dst += 4, colorAt += 3)
            {
                rgb.AsSpan(colorAt, 3).CopyTo(bgra.AsSpan(dst));
                bgra[dst + 3] = opacity[alphaAt + col];
            }
        }
        return Encode(width, height, bgra, token);
    }

    private static void DecodeGecColor(ReadOnlySpan<byte> control, ReadOnlySpan<byte> data, Span<byte> output,
        CancellationToken token)
    {
        var bits = new PdtLsb(control);
        Span<byte> ranks = stackalloc byte[256];
        for (int i = 0; i < ranks.Length; i++) ranks[i] = (byte)i;
        byte[]? transform = null;
        ushort[]? mapping = null;
        int src = 0, dst = 0;
        while (dst < output.Length)
        {
            token.ThrowIfCancellationRequested();
            int block = Math.Min(output.Length - dst, 0xffff);
            if (bits.Next() != 0)
            {
                transform ??= new byte[Math.Min(output.Length, 0xffff) + 2];
                mapping ??= new ushort[transform.Length - 2];
                var frame = transform.AsSpan(0, block + 2);
                ReadGecFrame(ref bits, ranks, frame);
                RestoreGecTransform(frame[2..], U(frame, 0), mapping.AsSpan(0, block), output.Slice(dst, block));
                dst += block;
                continue;
            }

            int until = dst + block;
            while (dst < until)
            {
                int run = bits.Next() == 0 ? 1 : GecPositive(ref bits);
                Need(src <= data.Length - 3 && run <= (output.Length - dst) / 3);
                data.Slice(src, 3).CopyTo(output[dst..]);
                src += 3;
                for (int i = 3; i < 3 * run; i++) output[dst + i] = output[dst + i - 3];
                dst += 3 * run;
            }
        }
    }

    private static void ReadGecFrame(ref PdtLsb bits, scoped Span<byte> ranks, scoped Span<byte> frame)
    {
        int prior = 1;
        for (int dst = 0; dst < frame.Length;)
        {
            int literal = bits.Next();
            int value = GecPositive(ref bits);
            if (literal == 0)
            {
                Need(value <= frame.Length - dst);
                frame.Slice(dst, value).Fill(ranks[0]);
                dst += value;
                prior = 0;
                continue;
            }

            Need(value < ranks.Length);
            byte symbol = ranks[value];
            frame[dst++] = symbol;
            if (value == 1 && prior != 0)
                (ranks[0], ranks[1]) = (ranks[1], ranks[0]);
            else if (value > 1)
            {
                ranks.Slice(1, value - 1).CopyTo(ranks[2..]);
                ranks[1] = symbol;
            }
            prior = value;
        }
    }

    private static void RestoreGecTransform(ReadOnlySpan<byte> lastColumn, int primary, Span<ushort> mapping,
        Span<byte> output)
    {
        Need(primary < mapping.Length);
        Span<int> frequencies = stackalloc int[256];
        frequencies.Clear();
        foreach (byte value in lastColumn) frequencies[value]++;
        for (int i = 0, next = 0; i < frequencies.Length; i++)
        {
            int current = frequencies[i];
            frequencies[i] = next;
            next += current;
        }
        for (int i = 0; i < lastColumn.Length; i++)
            mapping[frequencies[lastColumn[i]]++] = (ushort)i;
        for (int dst = 0, at = primary; dst < output.Length; dst++)
        {
            at = mapping[at];
            output[dst] = lastColumn[at];
        }
    }

    private static int GecPositive(ref PdtLsb bits)
    {
        int count = bits.CountZeros(30), value = 1;
        while (count-- > 0) value = (value << 1) | bits.Next();
        return value;
    }

    private static bool HunexCbgHeader(ReadOnlySpan<byte> head, long size)
    {
        if (head.Length < 48 || !head.StartsWith("CompressedBG_MT"u8) || I(head, 28) is not (8 or 24 or 32))
            return false;
        int width = I(head, 16), height = I(head, 20), stripe = I(head, 24);
        return width > 0 && height > 0 && stripe > 0 && (long)width * height <= MaxPixels &&
            48 + 4L * (1 + (height - 1) / stripe) + 260 <= size;
    }

    private static (byte[] Body, string Ext) ReadHunexCbg(ReadOnlySpan<byte> file, CancellationToken token)
    {
        Need(HunexCbgHeader(file, file.Length));
        int width = I(file, 16), height = I(file, 20), stripeHeight = I(file, 24), components = I(file, 28) / 8;
        int count = PixelCount(width, height), stripes = 1 + (height - 1) / stripeHeight;
        int directoryEnd = 48 + 4 * stripes, stride = width * components;
        var offsets = new int[stripes];
        for (int i = 0; i < stripes; i++)
        {
            int offset = I(file, 48 + 4 * i);
            Need(offset >= directoryEnd && offset <= file.Length - 260);
            offsets[i] = offset;
        }
        // Preserve the logical order in the directory and bound each stream by its physical successor.
        Array.Sort(offsets);
        int distinct = 1;
        for (int i = 1; i < offsets.Length; i++)
            if (offsets[i] != offsets[distinct - 1]) offsets[distinct++] = offsets[i];

        var output = new byte[count * components];
        for (int i = 0, top = 0; i < stripes; i++, top += stripeHeight)
        {
            token.ThrowIfCancellationRequested();
            int rows = Math.Min(stripeHeight, height - top);
            int offset = I(file, 48 + 4 * i);
            int next = Array.BinarySearch(offsets, 0, distinct, offset) + 1;
            int stop = next == distinct ? file.Length : offsets[next];
            DecodeHunexStripe(file[offset..stop], output.AsSpan(top * stride, rows * stride), width, rows, components, token);
        }
        return components == 1 ? Gray(width, height, output, false, token) :
            Raster(width, height, output, components, false, components == 4, token);
    }

    private static void DecodeHunexStripe(ReadOnlySpan<byte> packed, Span<byte> output, int width, int rows,
        int components, CancellationToken token)
    {
        Need(packed.Length >= 260);
        int count = I(packed, 0), cursor = 4;
        Need(count is > 0 and <= MaxBytes);
        var queue = new PriorityQueue<int, (long Weight, int Index)>();
        for (int i = 0; i < 256; i++)
        {
            int weight = ReadHunexWeight(packed, ref cursor);
            if (weight != 0) queue.Enqueue(i, (weight, i));
        }
        Need(queue.Count > 0);
        var children = new (int Left, int Right)[Math.Max(1, queue.Count - 1)];
        if (queue.Count == 1)
        {
            // The reference tree still creates a root and reads one zero bit per symbol.
            children[0] = (queue.Dequeue(), -1);
            queue.Enqueue(256, (1, 256));
        }
        else
        {
            int node = 256;
            while (queue.Count > 1)
            {
                queue.TryDequeue(out int left, out var a);
                queue.TryDequeue(out int right, out var b);
                children[node - 256] = (left, right);
                queue.Enqueue(node, (a.Weight + b.Weight, node));
                node++;
            }
        }

        var symbols = new HunexCbgSymbols(packed[cursor..], children, queue.Dequeue(), count);
        int dst = 0;
        bool literal = true;
        while (dst < output.Length)
        {
            if ((dst & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int run = symbols.Number();
            Need(run <= output.Length - dst);
            if (literal)
                for (int i = 0; i < run; i++) output[dst + i] = symbols.Next();
            literal = !literal;
            dst += run;
        }
        Need(symbols.Complete);

        int stride = width * components;
        for (int y = 0; y < rows; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int pixel = y * stride + x * components;
                for (int c = 0; c < components; c++)
                {
                    int left = x == 0 ? 0 : output[pixel + c - components];
                    int above = y == 0 ? 0 : output[pixel + c - stride];
                    output[pixel + c] += (byte)((left + above) >> (x > 0 && y > 0 ? 1 : 0));
                }
            }
        }
    }

    private static int ReadHunexWeight(ReadOnlySpan<byte> data, ref int cursor)
    {
        int value = 0;
        for (int shift = 0; shift <= 28; shift += 7)
        {
            int digit = ReadByte(data, ref cursor);
            Need(shift != 28 || digit <= 7);
            value |= (digit & 127) << shift;
            if (digit < 128) return value;
        }
        throw new InvalidDataException("HuneX 权重字段无效。");
    }

    private ref struct HunexCbgSymbols(ReadOnlySpan<byte> data, (int Left, int Right)[] children, int root, int remaining)
    {
        private PdtLsb bits = new(data);

        internal bool Complete => remaining == 0;

        internal byte Next()
        {
            Need(remaining > 0);
            remaining--;
            int node = root;
            while (node >= 256)
            {
                var branch = children[node - 256];
                node = bits.Next() == 0 ? branch.Left : branch.Right;
            }
            Need(node >= 0);
            return (byte)node;
        }

        internal int Number()
        {
            int value = 0;
            for (int shift = 0; shift <= 28; shift += 7)
            {
                int digit = Next();
                Need(shift != 28 || digit <= 7);
                value |= (digit & 127) << shift;
                if (digit < 128) return value;
            }
            throw new InvalidDataException("HuneX 游程长度无效。");
        }
    }

    private static int CandyWord(ReadOnlySpan<byte> source, int at) => BinaryPrimitives.ReadUInt16BigEndian(source[at..]);

    private static bool CandyEpfHeader(ReadOnlySpan<byte> head, long size)
    {
        if (head.Length < 14) return false;
        int header = CandyWord(head, 0);
        if (header is not (10 or 14)) return false;
        int at = header - 8, colors = CandyWord(head, at + 6), depth = head[at + 4];
        bool indexed = depth is not (24 or 32);
        return CandyWord(head, at) != 0 && CandyWord(head, at + 2) != 0 &&
            depth is >= 1 and <= 32 && head[at + 5] is 1 or 2 &&
            colors <= (depth == 1 ? 2 : 256) && (!indexed || colors != 0) && header + 4 * colors < size;
    }

    internal static (byte[] Body, string Ext) ReadCandyEpf(ReadOnlySpan<byte> source, CancellationToken token,
        out int x, out int y)
    {
        Need(CandyEpfHeader(source, source.Length));
        int header = CandyWord(source, 0), at = header - 8;
        int width = CandyWord(source, at), height = CandyWord(source, at + 2), count = PixelCount(width, height);
        int depth = source[at + 4], version = source[at + 5], colors = CandyWord(source, at + 6);
        x = header == 14 ? (short)CandyWord(source, 2) : 0;
        y = header == 14 ? (short)CandyWord(source, 4) : 0;
        int components = depth == 32 && version == 2 ? 4 : depth is 24 or 32 ? 3 : 1;
        int stride = depth == 1 ? (width + 7) / 8 : width * components;
        var linear = new byte[stride * height];
        DecodeCandyLz(source[(header + 4 * colors)..], linear, token);

        if (components == 1)
        {
            Span<byte> palette = stackalloc byte[4 * colors];
            for (int i = 0; i < colors; i++)
            {
                int color = header + 4 * i;
                palette[4 * i] = source[color + 3];
                palette[4 * i + 1] = source[color + 2];
                palette[4 * i + 2] = source[color + 1];
            }
            var indices = new byte[count];
            if (depth == 1)
            {
                for (int row = 0; row < height; row++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int col = 0; col < width; col++)
                        indices[row * width + col] = (byte)((linear[row * stride + col / 8] >> (7 - (col & 7))) & 1);
                }
            }
            else
                RestoreCandyTile(linear, indices, width, height, depth, 1, token);
            return FromPalette(width, height, indices, palette, width, token, bottomUp: false);
        }

        var raster = new byte[linear.Length];
        RestoreCandyTile(linear, raster, width, height, depth, components, token);
        return Raster(width, height, raster, components, false, components == 4, token);
    }

    private static void DecodeCandyLz(ReadOnlySpan<byte> source, Span<byte> output, CancellationToken token)
    {
        Span<byte> window = stackalloc byte[4096];
        window.Clear();
        int cursor = 0, dst = 0;
        while (dst < output.Length)
        {
            if ((dst & 0xfff) == 0) token.ThrowIfCancellationRequested();
            int flags = ReadByte(source, ref cursor);
            for (int bit = 0; bit < 8 && dst < output.Length; bit++)
            {
                if ((flags & (1 << bit)) != 0)
                {
                    output[dst] = window[dst & 4095] = ReadByte(source, ref cursor);
                    dst++;
                }
                else
                {
                    int match = ReadWord(source, ref cursor);
                    int from = match >> 4, run = Math.Min((match & 15) + 3, output.Length - dst);
                    for (int end = dst + run; dst < end; dst++)
                        output[dst] = window[dst & 4095] = window[from++ & 4095];
                }
            }
        }
    }

    private static void RestoreCandyTile(ReadOnlySpan<byte> linear, Span<byte> raster, int width, int height,
        int depth, int components, CancellationToken token)
    {
        int block = depth == 8 ? 144 : 80, src = 0;
        for (int row = 0; row < height; row += block)
        for (int col = 0; col < width; col += block)
        {
            token.ThrowIfCancellationRequested();
            int right = Math.Min(col + block, width), bottom = Math.Min(row + block, height);
            for (int x = col; x < right; x++)
            for (int y = row; y < bottom; y++)
            {
                int dst = (y * width + x) * components;
                for (int c = components - 1; c >= 0; c--) raster[dst + c] = linear[src++];
            }
        }
    }
}
