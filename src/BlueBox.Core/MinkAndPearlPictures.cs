namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static bool MinkFcHeader(ReadOnlySpan<byte> data) =>
        data.Length >= 8 && data[0] == 'F' && (data[1] & 0xdf) == 'C' &&
        data[2] is 24 or 32 && data[3] <= 1 && U(data, 4) > 0 && U(data, 6) > 0;

    private static (byte[] Body, string Ext) ReadMinkFc(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(data.Length >= 12 && MinkFcHeader(data));
        int width = U(data, 4), height = U(data, 6), count = PixelCount(width, height);
        bool alpha = data[2] == 32, vertical = data[3] != 0;
        var bits = new BurikoBits(data[8..(data.Length - (data[1] == 'c' ? 1 : 0))]);
        var pixels = new uint[count];
        uint basis = vertical ? 0x808080u : 0, pixel = basis;
        for (int dst = 0; dst < pixels.Length;)
        {
            if ((dst & 0xfff) == 0) token.ThrowIfCancellationRequested();
            if (bits.Take(1) == 0)
            {
                int distance = bits.Take(1) == 0 ? 1 : width + bits.Take(1) - 1;
                pixel = RestoreFcResidual(FcReference(pixels, dst, distance), ref bits, xor: false);
            }
            else if (bits.Take(1) == 0)
            {
                bool literal = bits.Take(1) != 0;
                uint seed = literal ? basis : FcReference(pixels, dst, width + 1);
                pixel = RestoreFcResidual(seed, ref bits, xor: literal);
            }
            else if (bits.Take(1) != 0)
            {
                int distance = bits.Take(1) == 0 ? width - 1 : width + bits.Take(1);
                pixel = FcReference(pixels, dst, distance);
            }
            else if (bits.Take(1) == 0)
                pixel = (uint)bits.Take(24);
            else
            {
                int run = Math.Min(ReadFcNumber(ref bits), pixels.Length - dst);
                pixels.AsSpan(dst, run).Fill(pixel);
                dst += run;
                continue;
            }
            pixels[dst++] = pixel;
        }

        if (alpha)
        {
            for (int dst = 0; dst < pixels.Length;)
            {
                if ((dst & 0xfff) == 0) token.ThrowIfCancellationRequested();
                uint opacity = (uint)bits.Take(8) << 24;
                int run = ReadFcNumber(ref bits) + 1;
                Need(run <= pixels.Length - dst);
                for (int stop = dst + run; dst < stop; dst++) pixels[dst] |= opacity;
            }
        }
        if (vertical)
        {
            for (int dst = width; dst < pixels.Length; dst++)
            {
                if ((dst & 0xfff) == 0) token.ThrowIfCancellationRequested();
                uint value = pixels[dst], above = pixels[dst - width];
                uint color = value & 0xff000000;
                for (int offset = 0; offset <= 16; offset += 8)
                    color |= (((value >> offset) + (above >> offset) - 128) & 255) << offset;
                pixels[dst] = color;
            }
        }

        var raster = new byte[count * 4];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0, dst = y * width * 4; x < width; x++, dst += 4)
            {
                pixel = pixels[(height - y - 1) * width + x];
                raster[dst] = (byte)pixel;
                raster[dst + 1] = (byte)(pixel >> 8);
                raster[dst + 2] = (byte)(pixel >> 16);
                raster[dst + 3] = alpha ? (byte)(pixel >> 24) : (byte)255;
            }
        }
        return Encode(width, height, raster, token);
    }

    private static uint FcReference(uint[] pixels, int dst, int distance)
    {
        int from = dst - distance;
        Need((uint)from < (uint)pixels.Length);
        return pixels[from];
    }

    private static uint RestoreFcResidual(uint predictor, ref BurikoBits bits, bool xor)
    {
        uint pixel = 0;
        for (int shift = 0; shift <= 16; shift += 8)
        {
            int code = ReadFcNumber(ref bits);
            int delta = (code >> 1) ^ -(code & 1), value = (byte)(predictor >> shift);
            uint channel = (byte)(xor ? value ^ delta : value + delta);
            pixel |= channel << shift;
        }
        return pixel;
    }

    private static int ReadFcNumber(ref BurikoBits bits)
    {
        int size = 1;
        while (bits.Take(1) != 0) Need(++size <= 24);
        return ((1 << size) | bits.Take(size)) - 2;
    }

    private static bool PearlPl4Header(ReadOnlySpan<byte> head) =>
        head.Length >= 16 && head.StartsWith("PL4 "u8) && U(head, 4) == 1 && U(head, 6) <= 1 &&
        U(head, 12) > 0 && U(head, 14) > 0;

    private static (byte[] Body, string Ext) ReadPearlPl4(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(data.Length > 64 && PearlPl4Header(data));
        int width = U(data, 12) * 8, height = U(data, 14), count = PixelCount(width, height);
        Span<byte> palette = stackalloc byte[64];
        for (int i = 0; i < 16; i++)
        {
            palette[4 * i + 2] = (byte)(data[16 + i * 3] * 17);
            palette[4 * i + 1] = (byte)(data[17 + i * 3] * 17);
            palette[4 * i] = (byte)(data[18 + i * 3] * 17);
        }

        var pixels = new byte[count];
        if (U(data, 6) == 0) DecodePl4Words(data[64..], pixels, width, height, token);
        else DecodePl4Bits(data[64..], pixels, width, height, token);
        return FromPalette(width, height, pixels, palette, width, token, bottomUp: false);
    }

    private static void DecodePl4Words(ReadOnlySpan<byte> data, Span<byte> pixels, int width, int height,
        CancellationToken token)
    {
        int at = 0, group = 0;
        while (group < pixels.Length / 4)
        {
            if ((group & 0xfff) == 0) token.ThrowIfCancellationRequested();
            int low = ReadByte(data, ref at), high = ReadByte(data, ref at);
            if (low == 0x98)
            {
                int next = ReadByte(data, ref at);
                if (high != 0)
                {
                    int code = (next << 8) | high;
                    int run = ((code >> 1) & 31) + 2, distance = (code >> 6) + 1;
                    CopyPl4Groups(pixels, ref group, distance, run, height, width, 4);
                    continue;
                }
                low = next;
                high = ReadByte(data, ref at);
            }

            int word = (high << 8) | low;
            int dst = Pl4GroupOffset(group++, height, width, 4);
            for (int x = 0; x < 4; x++)
            {
                int color = 0;
                for (int plane = 0; plane < 4; plane++)
                    color |= ((word >> (15 - x - 4 * plane)) & 1) << plane;
                pixels[dst + x] = (byte)color;
            }
        }
    }

    private static void DecodePl4Bits(ReadOnlySpan<byte> data, Span<byte> pixels, int width, int height,
        CancellationToken token)
    {
        var bits = new BurikoBits(data);
        Span<byte> ranks = stackalloc byte[256];
        Span<byte> planes = stackalloc byte[4];
        planes.Clear();
        for (int i = 0; i < ranks.Length; i++) ranks[i] = (byte)((i + (i >> 4)) & 15);

        int group = 0;
        while (group < pixels.Length / 8)
        {
            if ((group & 0xfff) == 0) token.ThrowIfCancellationRequested();
            if (bits.Take(1) != 0)
            {
                int distance = bits.Take(2) switch { 0 => 2, 1 => 1, 2 => 4, _ => height };
                int size = 0;
                while (bits.Take(1) == 0) Need(++size <= 24);
                int run = (1 << size) | bits.Take(size);
                CopyPl4Groups(pixels, ref group, distance, run, height, width, 8);
                continue;
            }

            for (int channel = 0; channel < planes.Length; channel++)
            {
                byte upper = Pl4Nibble(ref bits, ranks, planes[channel] & 15);
                byte lower = Pl4Nibble(ref bits, ranks, upper);
                planes[channel] = (byte)((upper << 4) | lower);
            }
            int dst = Pl4GroupOffset(group++, height, width, 8);
            for (int x = 0; x < 8; x++)
                pixels[dst + x] = (byte)(((planes[0] >> (7 - x)) & 1) | (((planes[1] >> (7 - x)) & 1) << 1) |
                                         (((planes[2] >> (7 - x)) & 1) << 2) | (((planes[3] >> (7 - x)) & 1) << 3));
        }
    }

    private static byte Pl4Nibble(ref BurikoBits bits, scoped Span<byte> ranks, int context)
    {
        int rank = bits.Take(1) != 0 ? bits.Take(1) :
            bits.Take(1) != 0 ? 2 + bits.Take(1) :
            bits.Take(1) != 0 ? 4 + bits.Take(2) : 8 + bits.Take(3);
        var table = ranks.Slice(context * 16, 16);
        byte value = table[rank];
        table[..rank].CopyTo(table[1..]);
        table[0] = value;
        return value;
    }

    private static void CopyPl4Groups(Span<byte> pixels, ref int group, int distance, int run, int height, int width,
        int block)
    {
        int stop = group + Math.Min(run, pixels.Length / block - group);
        for (; group < stop; group++)
        {
            int source = Pl4GroupOffset(group - distance, height, width, block);
            Need(source >= 0 && source <= pixels.Length - block);
            int dst = Pl4GroupOffset(group, height, width, block);
            pixels.Slice(source, block).CopyTo(pixels[dst..]);
        }
    }

    // Groups are encoded column-first, while the preview is stored row-first.
    private static int Pl4GroupOffset(int group, int height, int width, int block)
    {
        int column = Math.DivRem(group, height, out int row);
        if (row < 0)
        {
            row += height;
            column--;
        }
        return row * width + column * block;
    }
}
