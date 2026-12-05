namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static bool MinkFdHeader(ReadOnlySpan<byte> data) =>
        data.Length >= 16 && data[0] == 'F' && (data[1] & 0x5f) == 'D' &&
        data[2] is 24 or 32 && data[3] <= 1 && U(data, 4) > 0 && U(data, 6) > 0;

    private static ReadOnlySpan<byte> MinkFdCommands =>
        [2,38,0,3,4,5,20,22,21,23,6,7,8,9,10,11,24,25,26,27,28,29,
         12,13,14,15,16,17,18,19,30,31,32,33,34,35,36,37];

    private static ReadOnlySpan<sbyte> MinkFdNeighbors =>
        [-1,0, 0,-1, 1,-1, -1,-1, 0,-2, -2,0, 0,-3, -3,0, 0,-4, -4,0, 0,-5, -5,0,
         0,-6, -6,0, 0,-7, -7,0, 0,-8, -8,0];

    private static (byte[] Body, string Ext) ReadMinkFd(ReadOnlySpan<byte> data, CancellationToken token)
    {
        Need(data.Length > 16 && MinkFdHeader(data));
        int width = U(data, 4), height = U(data, 6);
        var colors = new uint[PixelCount(width, height)];
        var bits = new BurikoBits(data[16..]);
        Span<int> offsets = stackalloc int[18];
        var neighbors = MinkFdNeighbors;
        for (int i = 0; i < offsets.Length; i++)
            offsets[i] = neighbors[2 * i] + width * neighbors[2 * i + 1];

        var commandMap = MinkFdCommands;
        for (int dst = 0; dst < colors.Length;)
        {
            if ((dst & 0xfff) == 0) token.ThrowIfCancellationRequested();
            int index = ReadFcNumber(ref bits);
            Need(index < commandMap.Length);
            int command = commandMap[index];
            if (command == 0)
            {
                colors[dst++] = (uint)bits.Take(24);
                continue;
            }
            if (command < 20)
            {
                int src = dst + offsets[command - 2];
                Need((uint)src < (uint)colors.Length);
                int pixel = (int)colors[src];
                pixel += FdResidual(ref bits) << 16;
                pixel += FdResidual(ref bits) << 8;
                pixel += FdResidual(ref bits);
                colors[dst++] = (uint)pixel;
                continue;
            }

            int y = ReadFcNumber(ref bits) + 2;
            int x = ReadFcNumber(ref bits);
            int count = ReadFcNumber(ref bits) + 1;
            long from = dst + (((y & 1) - 1) ^ x) - (long)width * ((y >> 1) + (y & 1) - 1);
            Need(count <= colors.Length - dst && from >= 0 && from <= colors.Length - count);
            int source = (int)from;
            if (command == 38)
            {
                for (int end = dst + count; dst < end; dst++)
                    colors[dst] = colors[source++];
            }
            else
            {
                int offset = offsets[command - 20];
                Need(source + offset >= 0 && source + offset <= colors.Length - count &&
                     dst + offset >= 0 && dst + offset <= colors.Length - count);
                for (int end = dst + count; dst < end; dst++, source++)
                    colors[dst] = unchecked(colors[source] + colors[dst + offset] - colors[source + offset]);
            }
        }

        bool alpha = data[2] == 32;
        if (alpha)
        {
            for (int dst = 0; dst < colors.Length;)
            {
                if ((dst & 0xfff) == 0) token.ThrowIfCancellationRequested();
                uint opacity = (uint)bits.Take(8) << 24;
                int count = Math.Min(colors.Length - dst, ReadFcNumber(ref bits) + 1);
                for (int end = dst + count; dst < end; dst++)
                    colors[dst] = (colors[dst] & 0xffffff) | opacity;
            }
        }
        var bgra = new byte[colors.Length * 4];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0, dst = y * width * 4; x < width; x++, dst += 4)
            {
                uint pixel = colors[(height - 1 - y) * width + x];
                bgra[dst] = (byte)pixel;
                bgra[dst + 1] = (byte)(pixel >> 8);
                bgra[dst + 2] = (byte)(pixel >> 16);
                bgra[dst + 3] = alpha ? (byte)(pixel >> 24) : (byte)255;
            }
        }
        return Encode(width, height, bgra, token);
    }

    private static int FdResidual(ref BurikoBits bits)
    {
        int value = ReadFcNumber(ref bits);
        return (value >> 1) ^ -(value & 1);
    }
}
