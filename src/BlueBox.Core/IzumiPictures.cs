namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? IzumiCandidate(ReadOnlySpan<byte> header)
    {
        if (header.Length >= 20 && header[..4].SequenceEqual("MAI2"u8) && U(header, 6) > 0 && U(header, 8) > 0)
            return "MAI/IZUMI";
        if (header.Length >= 14 && header[..6].SequenceEqual("MAI03\x1a"u8) && U(header, 8) > 0 && U(header, 10) is > 0 and <= 432)
            return "MI3";
        return null;
    }

    internal static (byte[] Body, string Ext) ReadIzumiMai2(byte[] input, CancellationToken token, out int x, out int y)
    {
        Need(IzumiCandidate(input) == "MAI/IZUMI");
        int position = U(input, 4), pitch = U(input, 6), height = U(input, 8), flags = input[10];
        x = position % 80;
        y = position / 80;
        int width = 8 * pitch, count = PixelCount(width, height);
        var stream = new PictureCommands(input.AsSpan(20));
        var palette = ReadIzumiPalette(ref stream, (flags & 0x80) != 0);
        byte[][] planes = new byte[4][];
        for (int i = 0; i < planes.Length; i++) planes[i] = new byte[count / 8];
        for (int i = 0; i < planes.Length; i++)
        {
            int size = U(input, 12 + 2 * i);
            if (i == 3 && size == 0 && (flags & 8) != 0)
                size = input.Length - 20 - ((flags & 128) != 0 ? 24 : 0) - U(input, 12) - U(input, 14) - U(input, 16);
            var data = new PictureCommands(stream.Read(size));
            if ((flags & (1 << i)) != 0) ReadIzumiPlane(ref data, planes, i, pitch, height, token);
        }

        var indices = new byte[count];
        for (int group = 0; group < pitch; group++)
        {
            token.ThrowIfCancellationRequested();
            for (int row = 0; row < height; row++)
            {
                int source = group * height + row, target = row * width + 8 * group;
                for (int bit = 0; bit < 8; bit++)
                for (int plane = 0; plane < 4; plane++)
                    indices[target + bit] |= (byte)(((planes[plane][source] >> (7 - bit)) & 1) << plane);
            }
        }
        return EncodeIzumi(width, height, indices, palette, token);
    }

    private static void ReadIzumiPlane(ref PictureCommands data, byte[][] planes, int planeIndex,
                                       int pitch, int height, CancellationToken token)
    {
        var plane = planes[planeIndex];
        int position = 0;
        for (int col = 0; col < pitch; col++)
        {
            token.ThrowIfCancellationRequested();
            int end = position + height;
            while (position < end)
            {
                int command = data.Byte(), remaining = end - position;
                if (command >= 0xf9)
                {
                    position += ReadIzumiExtended(ref data, planes, plane, position, remaining, command);
                    continue;
                }

                int count = ReadIzumiLength(ref data, command & (command < 0x90 ? 31 : 15));
                Need(count <= remaining);
                if (command < 0x90)
                {
                    int mode = command >> 5;
                    if (mode < 2) plane.AsSpan(position, count).Fill(mode == 0 ? (byte)0 : (byte)255);
                    else planes[mode - 2].AsSpan(position, count).CopyTo(plane.AsSpan(position));
                }
                else if (command < 0xf0)
                {
                    int distance = (command >> 4) switch { 9 => 16, 10 => 8, 11 => 4, 12 => 2, 13 => 2 * height, _ => height };
                    Need(distance <= position);
                    for (int i = 0; i < count; i++) plane[position + i] = plane[position + i - distance];
                }
                else
                {
                    data.Read(count).CopyTo(plane.AsSpan(position));
                }
                position += count;
            }
        }
    }

    private static int ReadIzumiExtended(ref PictureCommands data, byte[][] planes, byte[] plane,
                                         int position, int remaining, int command)
    {
        int arg = data.Byte();
        if (command == 0xf9)
        {
            Need(arg <= remaining);
            return arg;
        }
        if (command == 0xfa)
        {
            Need(arg <= remaining);
            plane.AsSpan(position, arg).Fill((byte)data.Byte());
            return arg;
        }

        Span<byte> pattern = stackalloc byte[4];
        if (command == 0xfc && (arg & 128) != 0)
        {
            int count = ReadIzumiLength(ref data, arg & 127);
            ReadIzumiNibblePair(data.Byte(), pattern);
            return RepeatIzumiPattern(plane, position, remaining, count, pattern[..2]);
        }
        if (command == 0xfd)
        {
            if ((arg & 128) == 0)
            {
                int count = ReadIzumiLength(ref data, arg);
                data.Read(2).CopyTo(pattern);
                return RepeatIzumiPattern(plane, position, remaining, count, pattern[..2]);
            }
            int fourCount = ReadIzumiLength(ref data, arg & 63);
            ReadIzumiNibblePair(data.Byte(), pattern);
            if (arg >= 0xc0)
            {
                ReadIzumiNibblePair(data.Byte(), pattern[2..]);
            }
            else
            {
                pattern[2] = (byte)((pattern[0] >> 2) | (pattern[0] << 6));
                pattern[3] = (byte)((pattern[1] >> 2) | (pattern[1] << 6));
            }
            return RepeatIzumiPattern(plane, position, remaining, fourCount, pattern);
        }

        if (command == 0xfe && arg < 64)
        {
            int count = ReadIzumiLength(ref data, arg);
            return RepeatIzumiPattern(plane, position, remaining, count, data.Read(4));
        }

        int mask = command switch { 0xfb => 127, 0xfc => 255, 0xfe => 63, _ => arg < 128 ? 63 : 31 };
        int length = ReadIzumiLength(ref data, arg & mask);
        Need(length <= remaining);
        for (int i = position; i < position + length; i++)
        {
            int a = planes[0][i], b = planes[1][i], c = planes[2][i];
            plane[i] = (byte)(command switch
            {
                0xfb => ~(arg < 128 ? a : b),
                0xfc => ~c,
                0xfe => (arg >> 6) switch { 1 => a & b, 2 => a & c, _ => b & c },
                _ => (arg >> 5) switch { 0 or 1 => a | b, 2 or 3 => a ^ b, 4 => a | c, 5 => b | c, 6 => a ^ c, _ => b ^ c },
            });
        }
        return length;
    }

    private static int ReadIzumiLength(ref PictureCommands data, int count)
    {
        if (count == 0) count = data.Byte();
        Need(count > 0);
        return count;
    }

    private static void ReadIzumiNibblePair(int value, Span<byte> pair)
    {
        pair[0] = (byte)((value & 0xf0) | (value >> 4));
        pair[1] = (byte)((value << 4) | (value & 15));
    }

    private static int RepeatIzumiPattern(byte[] plane, int position, int remaining, int count, ReadOnlySpan<byte> pattern)
    {
        int length = count * pattern.Length;
        Need(length <= remaining);
        for (int i = 0; i < length; i += pattern.Length) pattern.CopyTo(plane.AsSpan(position + i));
        return length;
    }

    private static (byte[] Body, string Ext) ReadIzumiMai3(byte[] input, CancellationToken token)
    {
        Need(IzumiCandidate(input) == "MI3");
        int flags = U(input, 12), offset = flags & 0x7fff;
        Need(offset >= 14 && offset < input.Length);
        int strips = U(input, 8), width = 8 * strips, height = U(input, 10);
        int count = PixelCount(width, height);
        bool custom = (flags & 0x8000) != 0;
        var commands = new PictureCommands(input.AsSpan(offset));
        var palette = ReadIzumiPalette(ref commands, custom);
        var bits = new ArchiveLittleBits(input.AsSpan(offset + (custom ? 24 : 0)));
        var ordering = new byte[16 * 16];
        for (int context = 0; context < 16; context++)
        for (int i = 0; i < 16; i++) ordering[context * 16 + i] = (byte)((context - i) & 15);

        var history = new ushort[1744];
        var indices = new byte[count];
        for (int strip = 0; strip < strips; strip++)
        {
            token.ThrowIfCancellationRequested();
            history.AsSpan(16, 864).CopyTo(history.AsSpan(880));
            ReadIzumiStrip(ref bits, history, ordering, 448, height);
            ReadIzumiStrip(ref bits, history, ordering, 16, height);
            // An unpaired final strip uses the previous pair in this layout.
            int save = strip == strips - 1 && (strips & 1) != 0 ? 864 : 0;
            for (int row = 0; row < height; row++)
            {
                int destination = row * width + strip * 8;
                WriteIzumiPattern(history[save + 448 + row], indices.AsSpan(destination, 4));
                WriteIzumiPattern(history[save + 16 + row], indices.AsSpan(destination + 4, 4));
            }
        }
        return EncodeIzumi(width, height, indices, palette, token);
    }

    private static void ReadIzumiStrip(ref ArchiveLittleBits bits, ushort[] history, byte[] ordering, int at, int height)
    {
        int end = at + height;
        while (at < end)
        {
            if (bits.Take(1) == 0)
            {
                int delta = ReadIzumiDelta(ref bits);
                int wide = ReadIzumiUnary(ref bits, 8);
                int length = (1 << wide) + 1;
                for (int bit = wide - 1; bit >= 0; bit--) length += bits.Take(1) << bit;
                int start = at + delta;
                Need(length <= end - at && start >= 0 && length <= history.Length - start);
                for (int i = 0; i < length; i++) history[at + i] = history[start + i];
                at += length;
                continue;
            }

            int previous = ReadIzumiIndex(history[at + 432], 0);
            int word = 0;
            for (int shift = 3; shift >= 0; shift--)
            {
                int slot = ReadIzumiUnary(ref bits, 15);
                var row = ordering.AsSpan(previous * 16, 16);
                previous = row[slot];
                row[..slot].CopyTo(row[1..]);
                row[0] = (byte)previous;
                int mask = ((previous & 1) << 4) | ((previous & 2) >> 1) | ((previous & 4) << 10) | ((previous & 8) << 5);
                word |= mask << shift;
            }
            history[at++] = (ushort)word;
        }
    }

    private static int ReadIzumiDelta(ref ArchiveLittleBits bits)
    {
        int offset = bits.Take(1) != 0 ? 0 : bits.Take(1) != 0 ? 432 : 864;
        if (offset == 0 || bits.Take(1) != 0)
        {
            if (bits.Take(1) != 0) return -1;
            return offset - (2 << ReadIzumiUnary(ref bits, 3));
        }
        if (bits.Take(1) == 0) offset += 2 << ReadIzumiUnary(ref bits, 3);
        return offset;
    }

    private static int ReadIzumiUnary(ref ArchiveLittleBits bits, int limit)
    {
        int value = 0;
        while (value < limit && bits.Take(1) == 0) value++;
        return value;
    }

    private static int ReadIzumiIndex(int word, int bit)
    {
        int value = word >> bit;
        return ((value >> 4) & 1) | ((value & 1) << 1) | ((value >> 10) & 4) | ((value >> 5) & 8);
    }

    private static void WriteIzumiPattern(ushort word, Span<byte> output)
    {
        for (int i = 0; i < 4; i++) output[i] = (byte)ReadIzumiIndex(word, 3 - i);
    }

    private static byte[] ReadIzumiPalette(ref PictureCommands data, bool custom)
    {
        var colors = new byte[16 * 4];
        var packed = data.Read(custom ? 24 : 0);
        for (int i = 0; i < 16; i++)
        {
            for (int j = 0; j < 3; j++)
            {
                int entry = 3 * i + j;
                int value = custom ? (packed[entry / 2] >> (entry % 2 == 0 ? 4 : 0)) & 15 : i;
                colors[4 * i + 2 - j] = (byte)(value * 17);
            }
            colors[4 * i + 3] = 255;
        }
        return colors;
    }

    private static (byte[] Body, string Ext) EncodeIzumi(int width, int height, byte[] indices,
                                                       byte[] palette, CancellationToken token)
    {
        var pixels = new byte[4 * indices.Length];
        for (int i = 0; i < indices.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            palette.AsSpan(4 * indices[i], 4).CopyTo(pixels.AsSpan(4 * i));
        }
        return Encode(width, height, pixels, token);
    }
}
