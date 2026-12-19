using System.Buffers.Binary;

namespace BlueBox.Core;

// Static WebP uses one VP8 keyframe. RFC 6386 §§7–15, https://www.rfc-editor.org/rfc/rfc6386.html
// Entropy state, predictors, quantizers and filtering are local to this frame.
internal static partial class PsbPimgVp8
{
    private static InvalidDataException Bad() => new("decode-failed");

    internal static byte[] Decode(ReadOnlySpan<byte> payload, int width, int height, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (payload.Length < 11 || payload.Length > KirikiriMedia.MaxWebpBytes ||
            width <= 0 || height <= 0 || (long)width * height > PgdDecoder.MaxPixels ||
            payload[3..6] is not [0x9d, 0x01, 0x2a] ||
            (BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]) & 0x3fff) != width ||
            (BinaryPrimitives.ReadUInt16LittleEndian(payload[8..]) & 0x3fff) != height) throw Bad();
        int tag = BinaryPrimitives.ReadUInt16LittleEndian(payload) | payload[2] << 16;
        int size = tag >> 5;
        if ((tag & 25) != 16 || size > payload.Length - 10) throw Bad();
        var data = new ReadOnlyMemory<byte>(payload[10..].ToArray());
        var frame = new Frame(width, height, token);
        return frame.Read(new Bits(data[..size]), data[size..]);
    }

    // Binary arithmetic reader, keeping an eight-bit window over the encoded fraction.
    private sealed class Bits(ReadOnlyMemory<byte> data)
    {
        private int range = 255, offset = 0, window = 0;

        public int Bit(int probability = 128)
        {
            if (offset == 0)
            {
                if (data.IsEmpty) throw Bad();
                window = data.Span[0];
                offset = 8;
            }
            int split = 1 + (((range - 1) * probability) >> 8);
            int result = window >= split ? 1 : 0;
            if (result == 0) range = split;
            else { range -= split; window -= split; }
            while (range < 128)
            {
                range <<= 1;
                window <<= 1;
                int at = offset >> 3;
                if (at < data.Length) window |= data.Span[at] >> (7 - (offset & 7)) & 1;
                else if (at > data.Length) throw Bad(); // at most one zero-padded look-ahead byte
                offset++;
            }
            return result;
        }

        public int Read(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++) value = value * 2 + Bit();
            return value;
        }

        public int Delta(int count)
        {
            if (Bit() == 0) return 0;
            int value = Read(count);
            return Bit() == 0 ? value : -value;
        }
    }

    private readonly record struct Quant(int Ydc, int Yac, int Y2dc, int Y2ac, int Uvdc, int Uvac);
    private readonly record struct Filter(int Level, bool Interior);

    private sealed class Frame(int width, int height, CancellationToken token)
    {
        private readonly int cols = (width + 15) / 16, rows = (height + 15) / 16;
        private readonly byte[] probabilities = Default.ToArray();
        private readonly int[] segment = [255, 255, 255];
        private readonly Quant[] quant = new Quant[4];
        private readonly int[] levels = new int[4];
        private bool segmentMap, simple;
        private int sharpness, modeDelta, referenceDelta, skipProb = -1;

        public byte[] Read(Bits header, ReadOnlyMemory<byte> data)
        {
            if (header.Bit() != 0) throw Bad(); // reserved color space
            header.Bit();
            int[] steps = new int[4];
            bool absolute = false;
            if (header.Bit() != 0)
            {
                segmentMap = header.Bit() != 0;
                if (header.Bit() != 0)
                {
                    absolute = header.Bit() != 0;
                    for (int i = 0; i < 4; i++) steps[i] = header.Delta(7);
                    for (int i = 0; i < 4; i++) levels[i] = header.Delta(6);
                }
                if (segmentMap)
                    for (int i = 0; i < 3; i++) if (header.Bit() != 0) segment[i] = header.Read(8);
            }

            simple = header.Bit() != 0;
            int strength = header.Read(6);
            sharpness = header.Read(3);
            if (header.Bit() != 0 && header.Bit() != 0)
            {
                for (int i = 0; i < 8; i++)
                {
                    int delta = header.Delta(6);
                    if (i == 0) referenceDelta = delta;
                    if (i == 4) modeDelta = delta;
                }
            }
            int count = 1 << header.Read(2);
            int q = header.Read(7);
            int ydc = header.Delta(4), y2dc = header.Delta(4), y2ac = header.Delta(4);
            int udc = header.Delta(4), uac = header.Delta(4);
            for (int i = 0; i < 4; i++)
            {
                int baseQ = steps[i] + (absolute ? 0 : q);
                levels[i] += absolute ? 0 : strength;
                int Index(int delta) => Math.Clamp(baseQ + delta, 0, 127);
                quant[i] = new(Dc[Index(ydc)], Ac[Index(0)], Dc[Index(y2dc)] * 2,
                    Math.Max(8, Ac[Index(y2ac)] * 155 / 100), Math.Min(132, (int)Dc[Index(udc)]), Ac[Index(uac)]);
            }
            header.Bit(); // refresh entropy
            for (int i = 0; i < probabilities.Length; i++)
                if (header.Bit(Update[i]) != 0) probabilities[i] = (byte)header.Read(8);
            if (header.Bit() != 0) skipProb = header.Read(8);

            var partitions = new Bits[count];
            int offset = (count - 1) * 3;
            if (offset > data.Length) throw Bad();
            for (int i = 0; i < count; i++)
            {
                int n = i == count - 1 ? data.Length - offset :
                    BinaryPrimitives.ReadUInt16LittleEndian(data.Span[(i * 3)..]) | data.Span[i * 3 + 2] << 16;
                if (n > data.Length - offset) throw Bad();
                partitions[i] = new(data.Slice(offset, n));
                offset += n;
            }

            var yuv = new[] { new byte[cols * rows * 256], new byte[cols * rows * 64], new byte[cols * rows * 64] };
            var filters = new Filter[cols * rows];
            var modes = new int[cols * 4];
            var above = new int[cols * 9];
            Span<int> left = stackalloc int[9], side = stackalloc int[4];
            for (int y = 0; y < rows; y++)
            {
                token.ThrowIfCancellationRequested();
                left.Clear();
                side.Clear();
                for (int x = 0; x < cols; x++)
                    filters[y * cols + x] = Macroblock(header, partitions[y % count], x, y, yuv,
                        modes.AsSpan(4 * x, 4), side, above.AsSpan(9 * x, 9), left);
            }

            // Intra prediction references unfiltered edges. Apply the loop filter only after reconstruction.
            for (int y = 0; y < rows; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < cols; x++)
                {
                    var filter = filters[y * cols + x];
                    if (filter.Level == 0) continue;
                    for (int plane = 0; plane < (simple ? 1 : 3); plane++)
                    {
                        int size = plane == 0 ? 16 : 8;
                        Smooth(yuv[plane], cols * size, x * size, y * size, size, filter, simple, sharpness);
                    }
                }
            }
            return ConvertPlanes(yuv, cols * 16, width, height, token);
        }

        private Filter Macroblock(Bits header, Bits residue, int x, int y, byte[][] yuv,
            Span<int> top, Span<int> side, Span<int> above, Span<int> left)
        {
            int group = 0;
            if (segmentMap)
            {
                int branch = header.Bit(segment[0]);
                group = branch * 2 + header.Bit(segment[1 + branch]);
            }
            bool skip = skipProb >= 0 && header.Bit(skipProb) != 0;
            bool small = header.Bit(145) == 0;
            Span<int> modes = stackalloc int[16];
            int mode = 0;
            if (small)
            {
                for (int i = 0; i < 16; i++)
                {
                    int row = i >> 2, col = i & 3;
                    var p = BMode[((top[col] * 10 + side[row]) * 9)..];
                    modes[i] = top[col] = side[row] = header.Bit(p[0]) == 0 ? 0 : header.Bit(p[1]) == 0 ? 1 :
                        header.Bit(p[2]) == 0 ? 2 : header.Bit(p[3]) == 0 ?
                        (header.Bit(p[4]) == 0 ? 3 : 5 + header.Bit(p[5])) :
                        header.Bit(p[6]) == 0 ? 4 : header.Bit(p[7]) == 0 ? 7 : 8 + header.Bit(p[8]);
                }
            }
            else
            {
                mode = header.Bit(156) == 0 ? header.Bit(163) : 2 + header.Bit();
                int neighbor = mode switch { 0 => 0, 1 => 2, 2 => 3, _ => 1 };
                top.Fill(neighbor);
                side.Fill(neighbor);
            }
            int chroma = header.Bit(142) == 0 ? 0 : header.Bit(114) == 0 ? 1 : 2 + header.Bit(183);
            var step = quant[group];
            Span<int> dc = stackalloc int[16], block = stackalloc int[16];
            dc.Clear();
            int coded = 0;
            if (!small)
            {
                coded = above[8] = left[8] = skip ? 0 :
                    Coefficients(residue, 1, above[8] + left[8], step.Y2dc, step.Y2ac, dc);
                if (coded != 0) Inverse(dc, true);
            }

            for (int plane = 0; plane < 3; plane++)
            {
                int width4 = plane == 0 ? 4 : 2, size = width4 * 4, stride = size * cols;
                int cx = plane == 0 ? 0 : 2 * plane + 2;
                int pos = size * (y * stride + x);
                bool perBlock = plane == 0 && small;
                byte[] pixels = yuv[plane];
                if (!perBlock) Predict(pixels, stride, pos, size, plane == 0 ? mode : chroma);
                for (int i = 0; i < width4 * width4; i++)
                {
                    int row = i / width4, col = i % width4;
                    int start = pos + 4 * (row * stride + col);
                    if (perBlock) Predict(pixels, stride, start, 4, modes[i]);
                    block.Clear();
                    if (plane == 0) block[0] = dc[i];
                    int type = plane == 0 ? (small ? 3 : 0) : 2;
                    int nonzero = above[cx + col] = left[cx + row] = skip ? 0 :
                        Coefficients(residue, type, above[cx + col] + left[cx + row],
                            plane == 0 ? step.Ydc : step.Uvdc, plane == 0 ? step.Yac : step.Uvac, block);
                    coded |= nonzero;
                    if (nonzero == 0 && block[0] == 0) continue;
                    Inverse(block, false);
                    for (int j = 0; j < 16; j++)
                    {
                        int index = start + (j >> 2) * stride + (j & 3);
                        pixels[index] = Clip(pixels[index] + block[j]);
                    }
                }
            }
            return new(Math.Clamp(levels[group] + referenceDelta + (small ? modeDelta : 0), 0, 63), small || coded != 0);
        }

        private int Coefficients(Bits reader, int type, int context, int dc, int ac, Span<int> output)
        {
            ReadOnlySpan<byte> bands = [0, 1, 2, 3, 6, 4, 5, 6, 6, 6, 6, 6, 6, 6, 6, 7];
            ReadOnlySpan<byte> scan = [0, 1, 4, 8, 5, 2, 3, 6, 9, 12, 13, 10, 7, 11, 14, 15];
            bool afterZero = false;
            int nonzero = 0;
            for (int i = type == 0 ? 1 : 0; i < 16; i++)
            {
                var p = probabilities.AsSpan(((type * 8 + bands[i]) * 3 + context) * 11);
                if (!afterZero && reader.Bit(p[0]) == 0) break;
                afterZero = reader.Bit(p[1]) == 0;
                if (afterZero) { context = 0; continue; }
                int mag;
                if (reader.Bit(p[2]) == 0) mag = 1;
                else if (reader.Bit(p[3]) == 0) mag = reader.Bit(p[4]) == 0 ? 2 : 3 + reader.Bit(p[5]);
                else
                {
                    int category;
                    if (reader.Bit(p[6]) == 0) category = reader.Bit(p[7]);
                    else category = reader.Bit(p[8]) == 0 ? 2 + reader.Bit(p[9]) : 4 + reader.Bit(p[10]);
                    ReadOnlySpan<byte> probs = category switch
                    {
                        0 => [159], 1 => [165, 145], 2 => [173, 148, 140], 3 => [176, 155, 140, 135],
                        4 => [180, 157, 141, 134, 130], _ => [254, 254, 243, 230, 196, 177, 153, 140, 133, 130, 129]
                    };
                    int extra = 0;
                    foreach (int probability in probs) extra = extra * 2 + reader.Bit(probability);
                    mag = 3 + (2 << category) + extra;
                }
                nonzero = 1;
                context = Math.Min(2, mag);
                output[scan[i]] = unchecked((short)((reader.Bit() == 0 ? mag : -mag) * (i == 0 ? dc : ac)));
            }
            return nonzero;
        }
    }


    private static byte Clip(int value) => (byte)Math.Clamp(value, 0, 255);

    // Separable 4x4 inverse transforms. Only the second pass rounds to pixel scale.
    private static void Inverse(Span<int> block, bool walsh)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            int step = pass == 0 ? 4 : 1;
            for (int i = 0; i < 4; i++)
            {
                int n = pass == 0 ? i : i * 4;
                int a = block[n], b = block[n + step], c = block[n + 2 * step], d = block[n + 3 * step];
                int s, t, u, v;
                if (walsh)
                {
                    s = a + d;
                    t = a - d;
                    u = b - c;
                    v = b + c;
                }
                else
                {
                    s = a + c;
                    t = a - c;
                    u = ((b * 35468) >> 16) - d - ((d * 20091) >> 16);
                    v = b + ((b * 20091) >> 16) + ((d * 35468) >> 16);
                }
                int Normalize(int x) => pass == 0 ? unchecked((short)x) : (x + (walsh ? 3 : 4)) >> 3;
                block[n] = Normalize(s + v);
                block[n + step] = Normalize(t + u);
                block[n + 2 * step] = Normalize(walsh ? s - v : t - u);
                block[n + 3 * step] = Normalize(walsh ? t - u : s - v);
            }
        }
    }

    private static void Predict(byte[] plane, int stride, int pos, int size, int mode)
    {
        bool top = pos >= stride, left = pos % stride != 0;
        int corner = !top ? 127 : !left ? 129 : plane[pos - stride - 1];
        if (mode == 0)
        {
            int sum = 0, count = 0;
            for (int i = 0; i < size; i++)
            {
                if (top || size == 4) { sum += top ? plane[pos - stride + i] : 127; count++; }
                if (left || size == 4) { sum += left ? plane[pos + i * stride - 1] : 129; count++; }
            }
            var dc = (byte)(count == 0 ? 128 : (sum + count / 2) / count);
            for (int y = 0; y < size; y++) plane.AsSpan(pos + y * stride, size).Fill(dc);
            return;
        }
        if (size > 4 || mode == 1)
        {
            for (int y = 0; y < size; y++)
            {
                int l = left ? plane[pos + y * stride - 1] : 129;
                for (int x = 0; x < size; x++)
                {
                    int a = top ? plane[pos - stride + x] : 127;
                    plane[pos + y * stride + x] = Clip(size == 4 || mode == 3 ? a + l - corner : mode == 1 ? a : l);
                }
            }
            return;
        }

        // Edges in clockwise order from bottom left via corner to the upper right.
        Span<int> e = stackalloc int[13];
        e[4] = corner;
        int extra = pos - stride;
        if (pos % 16 == 12) extra -= (pos / stride % 16) * stride;
        for (int i = 0; i < 4; i++)
        {
            e[3 - i] = left ? plane[pos + i * stride - 1] : 129;
            e[5 + i] = top ? plane[pos - stride + i] : 127;
            e[9 + i] = extra < 0 ? 127 : plane[extra + (pos % stride == stride - 4 ? 3 : 4 + i)];
        }
        static int Edge(Span<int> e, int i) => e[Math.Clamp(i, 0, 12)];
        static int Half(Span<int> e, int i) => (Edge(e, i) + Edge(e, i + 1) + 1) >> 1;
        static int Third(Span<int> e, int i) => (Edge(e, i - 1) + 2 * Edge(e, i) + Edge(e, i + 1) + 2) >> 2;
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
            {
                int vr = 2 * x - y, hd = 2 * y - x;
                plane[pos + y * stride + x] = (byte)(mode switch
                {
                    2 => Third(e, 5 + x),
                    3 => Third(e, 3 - y),
                    4 => Third(e, 6 + x + y),
                    5 => Third(e, 4 + x - y),
                    6 => vr < 0 ? Third(e, 5 + vr) : vr % 2 == 0 ? Half(e, 4 + vr / 2) : Third(e, 5 + vr / 2),
                    7 => x == 3 && y >= 2 ? Third(e, 8 + y) :
                        y % 2 == 0 ? Half(e, 5 + x + y / 2) : Third(e, 6 + x + y / 2),
                    8 => hd < 0 ? Third(e, 3 - hd) : hd % 2 == 0 ? Half(e, 3 - hd / 2) : Third(e, 3 - hd / 2),
                    9 => x % 2 == 0 ? Half(e, 2 - y - x / 2) : Third(e, 2 - y - x / 2),
                    _ => throw Bad()
                });
            }
    }

    private static void Smooth(byte[] plane, int stride, int x, int y, int size, Filter filter, bool simple, int sharpness)
    {
        int level = filter.Level, limit = level;
        if (sharpness != 0) limit = Math.Max(1, Math.Min(level >> (sharpness > 4 ? 2 : 1), 9 - sharpness));
        int threshold = level >= 40 ? 2 : level >= 15 ? 1 : 0;
        static int Signed(int x) => Math.Clamp(x, -128, 127);
        for (int axis = 0; axis < 2; axis++)
        {
            int step = axis == 0 ? 1 : stride, along = axis == 0 ? stride : 1;
            for (int edge = 0; edge < (filter.Interior ? size : 4); edge += 4)
            {
                bool outer = edge == 0;
                if (outer && (axis == 0 ? x : y) == 0) continue;
                int bound = 2 * level + limit + (outer ? 4 : 0);
                for (int i = 0; i < size; i++)
                {
                    int q = y * stride + x + edge * step + i * along, p = q - step;
                    int p0 = plane[p], p1 = plane[p - step], q0 = plane[q], q1 = plane[q + step];
                    if (2 * Math.Abs(p0 - q0) + Math.Abs(p1 - q1) / 2 > bound) continue;
                    int variance = Math.Max(Math.Abs(p1 - p0), Math.Abs(q1 - q0));
                    if (!simple && (variance > limit ||
                        Math.Abs(plane[p - step * 2] - p1) > limit || Math.Abs(plane[q + step * 2] - q1) > limit ||
                        Math.Abs(plane[p - step * 3] - plane[p - step * 2]) > limit ||
                        Math.Abs(plane[q + step * 3] - plane[q + step * 2]) > limit)) continue;
                    bool high = simple || variance > threshold;
                    int v = Signed((outer || high ? Signed(p1 - q1) : 0) + 3 * (q0 - p0));
                    if (outer && !high)
                    {
                        for (int j = 0; j <= 2; j++)
                        {
                            int d = ((27 - 9 * j) * v + 63) >> 7;
                            plane[p - j * step] = Clip(plane[p - j * step] + d);
                            plane[q + j * step] = Clip(plane[q + j * step] - d);
                        }
                    }
                    else
                    {
                        int a = Signed(v + 4) >> 3;
                        plane[p] = Clip(p0 + (Signed(v + 3) >> 3));
                        plane[q] = Clip(q0 - a);
                        if (high) continue;
                        int d = (a + 1) >> 1;
                        plane[p - step] = Clip(p1 + d);
                        plane[q + step] = Clip(q1 - d);
                    }
                }
            }
        }
    }

    private static byte[] ConvertPlanes(byte[][] yuv, int stride, int width, int height, CancellationToken token)
    {
        var output = new byte[checked(width * height * 4)];
        int dest = 0;
        // Quarter-pixel chroma interpolation over the visible crop, followed by BT.601 limited-range conversion.
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int row = y / 2 * (stride / 2);
            int neighbor = Math.Clamp(y / 2 + (y % 2 == 0 ? -1 : 1), 0, (height - 1) / 2) * (stride / 2);
            for (int x = 0; x < width; x++)
            {
                int a = x / 2, b = Math.Clamp(a + (x % 2 == 0 ? -1 : 1), 0, (width - 1) / 2);
                int Chroma(byte[] uv) => (9 * uv[row + a] + 3 * (uv[row + b] + uv[neighbor + a]) + uv[neighbor + b] + 8) >> 4;
                int u = Chroma(yuv[1]), v = Chroma(yuv[2]);
                int l = yuv[0][y * stride + x] * 19077 >> 8;
                output[dest++] = Clip((l + ((u * 33050) >> 8) - 17685) >> 6);
                output[dest++] = Clip((l - ((u * 6419) >> 8) - ((v * 13320) >> 8) + 8708) >> 6);
                output[dest++] = Clip((l + ((v * 26149) >> 8) - 14234) >> 6);
                output[dest++] = 255;
            }
        }
        return output;
    }
}
