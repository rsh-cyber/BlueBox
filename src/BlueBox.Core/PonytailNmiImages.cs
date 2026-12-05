namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private const int TczRows = 400;
    private static ReadOnlySpan<sbyte> TczFineOffsets =>
        [-16, -8, -6, -4, -3, -2, -1, 0, 1, 2, 3, 4, 6, 8, 10, 16];

    private static string? PonytailNmiCandidate(ReadOnlySpan<byte> input)
    {
        if (input.StartsWith("NMI 2.5\0"u8)) return "TCZ";
        return input.StartsWith("NMI 2.05"u8) ? "TSZ" : null;
    }

    internal static (byte[] Body, string Ext) ReadPonytailNmi(byte[] input, string tag,
        CancellationToken token, out int x, out int y)
    {
        Need(input.Length >= 66 && PonytailNmiCandidate(input) == tag);
        bool tcz = tag == "TCZ";
        x = tcz ? (short)U(input, 8) : 0;
        y = tcz ? (short)U(input, 10) : 0;
        int width = U(input, 12) * (tcz ? 1 : 4);
        int height = U(input, 14);
        int count = PixelCount(width, height);
        Need(width % 8 == 0 && (!tcz || height <= TczRows));
        Span<byte> palette = stackalloc byte[64];
        for (int i = 0; i < 16; i++)
        {
            int at = 16 + i * 3;
            palette[4 * i] = unchecked((byte)(input[at + 2] * 17));
            palette[4 * i + 1] = unchecked((byte)(input[at + 1] * 17));
            palette[4 * i + 2] = unchecked((byte)(input[at] * 17));
        }
        var index = new byte[count];
        if (tcz) ReadPonytailTcz(input.AsSpan(64), index, width, height, token);
        else ReadPonytailTsz(input.AsSpan(64), index, width, height, token);
        return FromPalette(width, height, index, palette, width, token, false);
    }

    private static void ReadPonytailTcz(ReadOnlySpan<byte> input, byte[] index, int width, int height,
        CancellationToken token)
    {
        var source = new NmiWords(input);
        var columns = new byte[17 * TczRows];
        columns[0] = columns[1] = 3;
        for (int col = 0; col < width / 2; col++)
        {
            token.ThrowIfCancellationRequested();
            int start = 2 + (col & 15) * TczRows;
            int row = 0;
            while (row < height)
            {
                int dst = start + row;
                if (!source.Bit())
                {
                    int reference = columns[dst - 2];
                    int high = source.Bit() ? source.Bits(4) : reference >> 4;
                    int low = source.Bit() ? source.Bits(4) : reference & 15;
                    columns[dst] = (byte)(16 * high + low);
                    row++;
                    continue;
                }

                int read;
                if (!source.Bit())
                {
                    read = TczOffset(col, 1, row) + TczFineOffsets[source.Bits(4)];
                }
                else if (!source.Bit())
                {
                    read = dst + source.Bits(2) - 4;
                }
                else
                {
                    int previous = !source.Bit() ? 2 : !source.Bit() ? 4 : 8;
                    read = TczOffset(col, previous, row) + source.Bits(3) - 4;
                }
                read &= 0xffff;
                int count = source.Length() + 1;
                Need(count <= height - row && read < columns.Length && count <= columns.Length - read);
                for (int i = 0; i < count; i++) columns[dst + i] = columns[read + i];
                row += count;
            }
            for (int i = 0; i < height; i++)
            {
                byte value = columns[start + i];
                int p = width * i + 2 * col;
                index[p] = (byte)(value >> 4);
                index[p + 1] = (byte)(value & 15);
            }
        }
    }

    private static int TczOffset(int column, int previous, int row) =>
        2 + ((column - previous) & 15) * TczRows + row;

    private static void ReadPonytailTsz(ReadOnlySpan<byte> input, byte[] index, int width, int height,
        CancellationToken token)
    {
        var source = new NmiWords(input);
        var buffers = new ushort[height * 2];
        for (int left = 0; left < width; left += 4)
        {
            token.ThrowIfCancellationRequested();
            int offset = (left & 4) == 0 ? 0 : height;
            int previous = height - 2 * offset;
            int row = 0;
            while (row < height)
            {
                int method = 0;
                while (source.Bit()) Need(++method <= 4);
                int dst = offset + row;
                if (method == 2)
                    buffers[dst] = (ushort)source.Word();
                else if (method == 4)
                    buffers[dst] = NmiReplacePlanes(buffers[dst + previous], source.Byte());
                else
                {
                    int count = source.Length();
                    int start = dst + (method switch
                    {
                        0 => previous + source.Bits(4) - 8,
                        1 => previous + source.Byte() - 128,
                        _ => source.Bits(4) - 16,
                    });
                    Need(count <= height - row && start >= 0 && start <= buffers.Length - count);
                    for (int i = 0; i < count; i++) buffers[dst + i] = buffers[start + i];
                    row += count;
                    continue;
                }
                row++;
            }
            if (offset == 0) continue;
            for (int i = 0; i < height; i++)
            {
                int at = width * i + left - 4;
                ReadNmiWord(buffers[i], index.AsSpan(at, 4));
                ReadNmiWord(buffers[height + i], index.AsSpan(at + 4, 4));
            }
        }
    }

    private static ushort NmiReplacePlanes(ushort before, int control)
    {
        int selection = control >> 4;
        int pattern = (control & 1) | ((control & 2) << 3) | ((control & 4) << 6) | ((control & 8) << 9);
        int word = before & ((15 - selection) * 0x1111);
        for (int i = 0; i < 4; i++)
            if ((selection & (1 << i)) != 0)
                word |= pattern << i;
        return (ushort)word;
    }

    private static void ReadNmiWord(ushort value, Span<byte> pixels)
    {
        for (int i = 0; i < 4; i++)
        {
            int planes = value >> (3 - i);
            pixels[i] = (byte)((planes & 1) | ((planes >> 3) & 2) | ((planes >> 6) & 4) | ((planes >> 9) & 8));
        }
    }

    private ref struct NmiWords(ReadOnlySpan<byte> input)
    {
        private PictureCommands _source = new(input);
        private int _word;
        private int _remaining;

        internal int Word() => _source.Word();
        internal int Byte() => _source.Byte();

        internal bool Bit()
        {
            if (_remaining == 0)
            {
                _word = _source.Word();
                _remaining = 16;
            }
            return ((_word >> --_remaining) & 1) != 0;
        }

        internal int Bits(int count)
        {
            int value = 0;
            for (int i = 0; i < count; i++) value = (value << 1) | (Bit() ? 1 : 0);
            return value;
        }

        internal int Length()
        {
            if (!Bit()) return 1;
            int count = 1;
            while (Bit()) Need(++count < 16);
            return (1 << count) | Bits(count);
        }
    }
}
