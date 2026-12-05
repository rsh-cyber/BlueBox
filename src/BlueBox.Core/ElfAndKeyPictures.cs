namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? ElfKeyPredictiveCandidate(ReadOnlySpan<byte> head, string extension, long size)
    {
        if (head.Length >= 10 && head.StartsWith("GPH\u001d"u8) && U(head, 4) != 0 &&
            I(head, 6) >= 10 && I(head, 6) <= size - 16)
            return "GPH";
        if (KeyCzHeader(head, size)) return "CZ";
        if (head.Length >= 0x30 && IsAbogadoKg(head) && U(head, 4) != 0 && U(head, 6) != 0)
            return "KG/ABOGADO";
        if (head.Length >= 0x14 && size > 0x30 && head.StartsWith("GBCF"u8) &&
            U(head, 16) is 8 or 24 or 32 && I(head, 8) > 0 && I(head, 12) > 0)
            return "GBC";
        return extension.Length == 0 && KaasPicHeader(head, size) ? "PIC/KAAS" : null;
    }

    internal static (byte[] Body, string Ext) ReadElfGph(ReadOnlySpan<byte> data, CancellationToken token,
        out int x, out int y)
    {
        Need(data.Length >= 10 && data.StartsWith("GPH\u001d"u8) && U(data, 4) != 0);
        int frameOffset = I(data, 6);
        Need(frameOffset >= 10 && frameOffset <= data.Length - 16);
        int length = I(data, frameOffset);
        Need(length >= 12 && length <= data.Length - frameOffset);
        // The first frame is the standalone image. Bound its bitstream independently of later frames.
        var frame = data.Slice(frameOffset + 4, Math.Min(length, data.Length - frameOffset - 4));
        bool fixedPalette = (U(frame, 0) & 4) != 0;
        int bounds = fixedPalette ? 2 : 34;
        Need(frame.Length >= bounds + 10);
        x = 2 * (short)U(frame, bounds);
        y = (short)U(frame, bounds + 2);
        int width = 2 * ((short)U(frame, bounds + 4) + 1) - x;
        int height = (short)U(frame, bounds + 6) + 1 - y;
        int count = PixelCount(width, height);
        int stride = width / 2;

        var bits = new BurikoBits(frame[(bounds + 8)..]);
        var literals = new ElfGphTree(ref bits, 9);
        var offsets = new ElfGphTree(ref bits, 8);
        var packed = new byte[count / 2];
        for (int dst = 0; dst < packed.Length;)
        {
            if ((dst & 0xfff) == 0) token.ThrowIfCancellationRequested();
            int symbol = literals.Next(ref bits);
            if (symbol < 256)
            {
                packed[dst++] = (byte)symbol;
                continue;
            }
            int run = (symbol & 255) + 3;
            int code = offsets.Next(ref bits);
            int distance = stride <= 16 ? code + 1 :
                (code & 8) == 0 ? (code >> 4) * stride + (code & 15) + 1 :
                ((code >> 4) + 1) * stride + (code & 15) - 15;
            distance = (ushort)distance;
            Need(distance is > 0 and <= 0x1400 && run <= packed.Length - dst);
            // References before the first literal see the zero-filled dictionary.
            for (int end = dst + run; dst < end; dst++)
                packed[dst] = dst < distance ? (byte)0 : packed[dst - distance];
        }

        var indices = new byte[count];
        for (int i = 0; i < packed.Length; i++)
        {
            int value = packed[i];
            indices[2 * i] = (byte)(((value >> 4) & 8) | ((value >> 3) & 4) |
                                    ((value >> 2) & 2) | ((value >> 1) & 1));
            indices[2 * i + 1] = (byte)(((value >> 3) & 8) | ((value >> 2) & 4) |
                                        ((value >> 1) & 2) | (value & 1));
        }
        Span<byte> palette = stackalloc byte[64];
        for (int color = 0; color < 16; color++)
        {
            int dst = color * 4;
            if (fixedPalette)
            {
                int bright = color < 8 ? 0xaa : 0xff;
                palette[dst] = (byte)(color == 8 ? 0x88 : bright * (color & 1));
                palette[dst + 1] = (byte)(color == 8 ? 0x88 : bright * ((color >> 1) & 1));
                palette[dst + 2] = (byte)(color == 8 ? 0x88 : bright * ((color >> 2) & 1));
            }
            else
            {
                int blueRed = frame[2 + 2 * color], green = frame[3 + 2 * color];
                palette[dst] = (byte)(17 * (blueRed & 15));
                palette[dst + 1] = (byte)(17 * (green & 15));
                palette[dst + 2] = (byte)(17 * (blueRed >> 4));
            }
        }
        return FromPalette(width, height, indices, palette, width, token, bottomUp: false);
    }

    private sealed class ElfGphTree
    {
        private readonly (int Left, int Right)[] branches;
        private readonly int root;
        private int used;

        internal ElfGphTree(ref BurikoBits bits, int leafWidth)
        {
            branches = new (int, int)[1 << leafWidth];
            root = ReadNode(ref bits, leafWidth);
        }

        private int ReadNode(ref BurikoBits bits, int leafWidth)
        {
            if (bits.Take(1) == 0) return bits.Take(leafWidth);
            Need(used < branches.Length);
            int branch = used++;
            int left = ReadNode(ref bits, leafWidth);
            int right = ReadNode(ref bits, leafWidth);
            branches[branch] = (left, right);
            return branch + branches.Length;
        }

        internal int Next(ref BurikoBits bits)
        {
            int node = root;
            while (node >= branches.Length)
            {
                var children = branches[node - branches.Length];
                node = bits.Take(1) == 0 ? children.Left : children.Right;
            }
            return node;
        }
    }

    private static bool KeyCzHeader(ReadOnlySpan<byte> head, long length)
    {
        if (head.Length < 16 || !head.StartsWith("CZ"u8) || head[3] != 0 ||
            head[2] is not ((byte)'0' or (byte)'1' or (byte)'3' or (byte)'4'))
            return false;
        int start = I(head, 4), depth = U(head, 12);
        return start is >= 16 && start < length && U(head, 8) != 0 && U(head, 10) != 0 &&
            (depth == 32 || (depth == 8 && head[2] != (byte)'4'));
    }

    internal static (byte[] Body, string Ext) ReadKeyCz(ReadOnlySpan<byte> data, CancellationToken token,
        out int x, out int y)
    {
        Need(KeyCzHeader(data, data.Length));
        int start = I(data, 4), version = data[2] - '0', depth = U(data, 12);
        int width = U(data, 8), height = U(data, 10), count = PixelCount(width, height);
        x = start > 0x18 ? (short)U(data, 16) : 0;
        y = start > 0x18 ? (short)U(data, 18) : 0;
        bool indexed = depth == 8;
        ReadOnlySpan<byte> palette = default;
        if (indexed)
        {
            Need(data.Length - start >= 1024);
            palette = data.Slice(start, 1024);
            start += 1024;
        }

        int bytes = count * (depth / 8);
        var packed = data[start..];
        byte[] pixels;
        if (version == 0)
        {
            Need(packed.Length >= bytes);
            pixels = packed[..bytes].ToArray();
        }
        else
        {
            pixels = new byte[bytes];
            DecodeCzParts(packed, pixels, token);
        }

        if (version == 3)
            RestoreCzRows(pixels, width * (depth / 8), height, token);
        if (version == 4)
        {
            var rgb = pixels.AsSpan(0, 3 * count);
            var alpha = pixels.AsSpan(3 * count);
            RestoreCzRows(rgb, width * 3, height, token);
            RestoreCzRows(alpha, width, height, token);
            var bgra = new byte[4 * count];
            for (int i = 0; i < count; i++)
            {
                bgra[4 * i] = rgb[3 * i + 2];
                bgra[4 * i + 1] = rgb[3 * i + 1];
                bgra[4 * i + 2] = rgb[3 * i];
                bgra[4 * i + 3] = alpha[i];
            }
            return Encode(width, height, bgra, token);
        }
        if (indexed)
        {
            var bgra = new byte[4 * count];
            for (int i = 0; i < pixels.Length; i++)
            {
                int source = pixels[i] * 4, dst = i * 4;
                bgra[dst] = palette[source + 2];
                bgra[dst + 1] = palette[source + 1];
                bgra[dst + 2] = palette[source];
                bgra[dst + 3] = palette[source + 3];
            }
            return Encode(width, height, bgra, token);
        }
        for (int i = 0; i < pixels.Length; i += 4)
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        return Encode(width, height, pixels, token);
    }

    private static void DecodeCzParts(ReadOnlySpan<byte> packed, Span<byte> output, CancellationToken token)
    {
        Need(packed.Length >= 4);
        int parts = I(packed, 0);
        Need(parts > 0 && parts <= (packed.Length - 4) / 8);
        int cursor = 4 + 8 * parts, dst = 0;
        for (int i = 0; i < parts; i++)
        {
            token.ThrowIfCancellationRequested();
            int words = I(packed, 4 + i * 8);
            Need(words >= 0 && words <= (packed.Length - cursor) / 2 && words <= output.Length - dst);
            DecodeCzPart(packed.Slice(cursor, 2 * words), output, ref dst, token);
            cursor += 2 * words;
        }
        Need(dst == output.Length);
    }

    private static void DecodeCzPart(ReadOnlySpan<byte> part, Span<byte> output, ref int dst, CancellationToken token)
    {
        ushort[]? firstBytes = null;
        for (int word = 0; word < part.Length / 2; word++)
        {
            if ((word & 0xfff) == 0) token.ThrowIfCancellationRequested();
            int code = U(part, 2 * word);
            Need(dst < output.Length);
            if (code < 0x100)
            {
                output[dst++] = (byte)code;
                continue;
            }

            firstBytes ??= CzFirstBytes(part);
            int phraseStart = dst;
            int index = code - 0x101;
            // A range consists of its first word's range and its second word's first byte.
            // Emit inside-out in place, then reverse so long chains need no recursion or stack allocation.
            while (true)
            {
                Need(index >= 0 && index < firstBytes.Length - 1 && dst < output.Length - 1);
                output[dst++] = (byte)firstBytes[index + 1];
                int first = U(part, 2 * index);
                int follow = first - 0x101;
                if (first < 0x100 || follow == index)
                {
                    output[dst++] = (byte)firstBytes[index];
                    break;
                }
                index = follow;
            }
            output[phraseStart..dst].Reverse();
        }
    }

    private static ushort[] CzFirstBytes(ReadOnlySpan<byte> part)
    {
        // A 16-bit phrase token can address at most 65279 starting words and their successors.
        var first = new ushort[Math.Min(part.Length / 2, ushort.MaxValue - 0x101 + 2)];
        for (int start = 0; start < first.Length; start++)
        {
            int index = start;
            while (first[index] == 0)
            {
                int code = U(part, 2 * index), follow = code - 0x101;
                if (code < 0x100 || follow == index)
                {
                    first[index] = (ushort)(0x200 | (code < 0x100 ? code : 0));
                    break;
                }
                Need((uint)follow < (uint)first.Length);
                first[index] = 0x100;
                index = follow;
            }
            Need(first[index] >= 0x200); // An active link is a cycle.
            ushort value = first[index];
            for (index = start; first[index] == 0x100; index = U(part, 2 * index) - 0x101)
                first[index] = value;
        }
        return first;
    }

    private static void RestoreCzRows(Span<byte> plane, int stride, int height, CancellationToken token)
    {
        int third = (height + 2) / 3;
        for (int y = 1; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            if (y % third == 0) continue;
            for (int x = 0, dst = y * stride; x < stride; x++, dst++)
                plane[dst] += plane[dst - stride];
        }
    }
}
