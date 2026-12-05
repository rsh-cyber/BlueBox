using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    internal const string CsWareGdtKey = "GDT/CSWARE";

    private static bool IsCsWareGdt(ReadOnlySpan<byte> data) =>
        data.Length >= 24 && data.StartsWith("DA1\0"u8) && data[9] > 0 && U(data, 12) > 0;

    internal static (byte[] Body, string Ext) ReadCsWareGdt(byte[] input, CancellationToken token, out int x, out int y)
    {
        Need(IsCsWareGdt(input));
        int columns = input[9], height = U(input, 12), width = columns * 8, flags = input[15];
        x = 8 * input[8];
        y = U(input, 10);
        int pixels = PixelCount(width, height);
        int index = 16 + ((flags & 128) != 0 ? 24 : 0);
        Need(index <= input.Length - 8);
        var palette = new byte[64];
        for (int color = 0; color < 16; color++)
        {
            for (int j = 0; j < 3; j++)
            {
                int nibble = 3 * color + j, channel = j == 0 ? 0 : 3 - j;
                int value = index == 16 ? color : (input[16 + nibble / 2] >> (4 - 4 * (nibble % 2))) & 15;
                palette[color * 4 + channel] = (byte)(value * 17);
            }
            palette[color * 4 + 3] = 255;
        }
        byte[][] planes = [new byte[pixels / 8], new byte[pixels / 8], new byte[pixels / 8], new byte[pixels / 8]];
        int position = index + 8;
        for (int i = 0; i < planes.Length; i++)
        {
            int size = U(input, index + 2 * i);
            Need(size > 0 && size <= input.Length - position);
            var source = new PictureCommands(input.AsSpan(position, size));
            int column = 0;
            if ((flags & 64) == 0)
            {
                if ((x & 8) != 0)
                {
                    ReadGdtSingle(ref source, planes, i, 0, height);
                    column = 1;
                }
                if (((position + size - source.Remaining) & 1) != 0 && column < columns)
                    source.Read(1);
                for (; column + 1 < columns; column += 2)
                {
                    token.ThrowIfCancellationRequested();
                    ReadGdtDouble(ref source, planes, i, column * height, height);
                }
            }
            for (; column < columns; column++)
            {
                token.ThrowIfCancellationRequested();
                ReadGdtSingle(ref source, planes, i, column * height, height);
            }
            position += size;
        }

        var output = new byte[pixels * 4];
        for (int row = 0; row < height; row++)
        {
            token.ThrowIfCancellationRequested();
            for (int column = 0; column < columns; column++)
            {
                int plane = column * height + row;
                for (int bit = 0; bit < 8; bit++)
                {
                    int color = 0;
                    for (int n = 0; n < planes.Length; n++)
                        color |= ((planes[n][plane] >> (7 - bit)) & 1) << n;
                    palette.AsSpan(color * 4, 4).CopyTo(output.AsSpan(4 * (row * width + 8 * column + bit)));
                }
            }
        }
        return Encode(width, height, output, token);
    }

    private static void ReadGdtSingle(ref PictureCommands source, byte[][] planes, int plane, int at, int height)
    {
        var output = planes[plane];
        int end = at + height;
        while (!source.AtEnd)
        {
            int ctl = source.Byte();
            if (ctl == 0xff) return;
            if (ctl < 0xf9)
            {
                int count = ctl & (ctl < 0xa0 ? 31 : 15);
                if (count == 0) count = source.Byte();
                Need(count <= end - at);
                if (ctl < 0x40)
                    output.AsSpan(at, count).Fill(ctl >= 0x20 ? (byte)255 : (byte)0);
                else if (ctl < 0xa0)
                    planes[(ctl - 0x40) >> 5].AsSpan(at, count).CopyTo(output.AsSpan(at));
                else if (ctl < 0xf0)
                {
                    int distance = (ctl >> 4) switch { 10 => 16, 11 => 8, 12 => 4, 13 => 2, _ => height * 2 };
                    CopyGdtHistory(output, at, count, distance);
                }
                else
                    source.Read(count).CopyTo(output.AsSpan(at));
                at += count;
                continue;
            }

            int arg = source.Byte();
            int count1 = arg;
            switch (ctl)
            {
                case 0xf9:
                    break;
                case 0xfa:
                    count1 = DrawGdtPattern(output, at, end, arg, (uint)source.Byte(), 1);
                    break;
                case 0xfb:
                    count1 = CombineGdtPlanes(planes, output, at, end, arg & 127, arg >> 7, -1);
                    break;
                case 0xfc:
                    if ((arg & 128) == 0)
                        count1 = CombineGdtPlanes(planes, output, at, end, arg, 2, -1);
                    else
                    {
                        int raw = source.Byte();
                        uint word = (uint)(((raw & 15) + ((raw & 240) << 4)) * 17);
                        count1 = DrawGdtPattern(output, at, end, arg & 127, word, 2);
                    }
                    break;
                case 0xfd:
                    if ((arg & 128) == 0)
                        count1 = DrawGdtPattern(output, at, end, arg, (uint)source.Word(), 2);
                    else
                    {
                        int b = source.Byte();
                        uint word = (uint)((b & 15) | (b << 4) | ((b & 240) << 8));
                        if ((arg & 64) != 0)
                        {
                            b = source.Byte();
                            word |= (uint)(((b & 15) | (b << 4) | ((b & 240) << 8)) << 16);
                        }
                        else
                            word |= ((word & 0x3f3f) << 18) | ((word & 0xc0c0) << 10);
                        count1 = DrawGdtPattern(output, at, end, arg & 63, word, 4);
                    }
                    break;
                default:
                    int op = arg >> 6;
                    count1 = op == 0
                        ? DrawGdtPattern(output, at, end, arg, unchecked((uint)source.Int32()), 4)
                        : CombineGdtPlanes(planes, output, at, end, arg & 63, op & 1, op & 2);
                    break;
            }
            Need(count1 <= end - at);
            at += count1;
        }
        Need(at == end);
    }

    private static void ReadGdtDouble(ref PictureCommands source, byte[][] planes, int plane, int at, int height)
    {
        byte[] output = planes[plane];
        int end = at + height;
        while (!source.AtEnd)
        {
            int arg = source.Byte(), ctl = source.Byte();
            if (ctl == 255) return;
            int count = arg;
            if (ctl < 0xd0 || ctl is 0xfc or 0xfd or 0xfe)
            {
                int unit;
                uint left, right;
                if (ctl < 128)
                {
                    count = ctl;
                    unit = 2;
                    left = right = (uint)((((arg & 15) << 8) | (arg >> 4)) * 17);
                }
                else if (ctl < 0xc0)
                {
                    count = ctl & 63;
                    unit = 4;
                    uint b = (uint)((arg & 15) | ((arg & 240) << 4));
                    uint d = b | ((b & 0x0303) << 18) | ((b & 0x0c0c) << 14);
                    left = right = BinaryPrimitives.ReverseEndianness(d | (d << 4));
                }
                else if (ctl == 0xfd)
                {
                    unit = 2;
                    int w = source.Word();
                    if ((arg & 128) == 0) left = right = (uint)w;
                    else
                    {
                        count = arg & 127;
                        int next = source.Word();
                        left = (uint)(((w << 8) | (next & 255)) & 65535);
                        right = (uint)((w & 255) | (next >> 8));
                    }
                }
                else if (ctl == 0xfe)
                {
                    count = arg & 63;
                    unit = 4;
                    if ((arg & 128) == 0)
                    {
                        uint d = (uint)((source.Byte() << 16) | source.Byte());
                        d = (d & 0x0f000f) | ((d & 0xf000f0) << 4);
                        left = right = BinaryPrimitives.ReverseEndianness(d * 17);
                    }
                    else
                    {
                        var words = source.Read(8);
                        left = (uint)(words[6] | words[4] << 8 | words[2] << 16 | words[0] << 24);
                        right = (uint)(words[7] | words[5] << 8 | words[3] << 16 | words[1] << 24);
                    }
                }
                else
                {
                    unit = 1;
                    left = right = ctl == 0xfc ? (uint)source.Byte() : (uint)((ctl & 15) * 17);
                }
                int written = DrawGdtPattern(output, at, end, count, left, unit);
                DrawGdtPattern(output, at + height, end + height, count, right, unit);
                at += written;
                continue;
            }

            if (ctl <= 0xd1)
            {
                count |= (ctl & 1) << 8;
                Need(count == 0 || at < end);
                while (count-- > 0)
                {
                    output[at] = (byte)source.Byte();
                    output[at + height] = (byte)source.Byte();
                }
                continue;
            }
            Need(count <= end - at);
            if (ctl is > 0xd2 and < 0xf3)
            {
                int distance = GdtPairDistance(ctl, height);
                CopyGdtHistory(output, at, count, distance);
                CopyGdtHistory(output, at + height, count, distance);
            }
            else if (ctl is >= 0xf3 and <= 0xf5)
            {
                var colors = planes[ctl - 0xf3];
                colors.AsSpan(at, count).CopyTo(output.AsSpan(at));
                colors.AsSpan(at + height, count).CopyTo(output.AsSpan(at + height));
            }
            else if (ctl > 0xf5)
            {
                int first = ctl < 0xf9 ? ctl - 0xf6 : ctl & 1;
                int second = ctl < 0xf9 ? -1 : ctl & 2;
                CombineGdtPlanes(planes, output, at, end, count, first, second);
                CombineGdtPlanes(planes, output, at + height, end + height, count, first, second);
            }
            at += count;
        }
        Need(at == end);
    }

    private static int GdtPairDistance(int control, int height)
    {
        ReadOnlySpan<int> regular = [16, 12, 8, 4, 2, 1];
        ReadOnlySpan<int> columns = [8, 4, 2, 1, 0, -1, -2, -4, -8];
        int code = control - 0xd3;
        if (code < 6) return regular[code];
        if (code < 24) return 2 * height * (1 + (code - 6) / 9) + columns[(code - 6) % 9];
        return code < 31 ? 6 * height + columns[code - 23] : 8 * height;
    }

    private static int DrawGdtPattern(byte[] output, int at, int end, int count, uint pattern, int size)
    {
        int length = count * size;
        Need(length <= end - at);
        for (int i = 0; i < length; i++) output[at + i] = (byte)(pattern >> (8 * (i % size)));
        return length;
    }

    private static int CombineGdtPlanes(byte[][] source, byte[] output, int at, int end, int count, int a, int b)
    {
        Need(count <= end - at);
        for (int i = at; i < at + count; i++)
            output[i] = (byte)(b < 0 ? ~source[a][i] : (source[a][i] & source[b][i]));
        return count;
    }

    private static void CopyGdtHistory(byte[] output, int at, int count, int distance)
    {
        Need(distance > 0 && distance <= at);
        for (int i = 0; i < count; i++) output[at + i] = output[at + i - distance];
    }
}
