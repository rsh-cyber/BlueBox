namespace BlueBox.Core;

// Indexed pixel layout follows GARbro2 GpxFormat (MIT). See Licenses/garbro2.txt.
internal static partial class LegacyPictures
{
    private const int GpxDataStart = 10 + 236 * 3;
    private static ReadOnlySpan<int> GpxShortNeighbors => [-1, -2, -4, -6, -8, -12, -16, -20];
    private static ReadOnlySpan<int> GpxLongNeighbors => [-20, -16, -12, -8, -6, -4, -2, -1, 0, 1, 2, 4, 6, 8, 12, 16];

    private static bool IsGpx(ReadOnlySpan<byte> header, string extension, long length) =>
        extension == ".gpx" && header.Length >= 10 && length is > GpxDataStart and <= MaxBytes &&
        U(header, 4) is > 0 and <= 8192 && U(header, 6) is > 0 and <= 8192 &&
        (long)U(header, 4) * U(header, 6) <= MaxPixels && U(header, 8) is 0 or 1;

    private static (byte[] Body, string Ext) ReadGpx(byte[] data, CancellationToken token)
    {
        Need(IsGpx(data, ".gpx", data.Length));
        int width = U(data, 4), height = U(data, 6);
        bool vertical = U(data, 8) == 1;
        int lines = vertical ? width : height, lineLength = vertical ? height : width;
        int lineStride = vertical ? 1 : width, pixelStride = vertical ? width : 1;
        var indices = new byte[PixelCount(width, height)];
        var bits = new BurikoBits(data.AsSpan(GpxDataStart));

        for (int line = 0; line < lines; line++)
        {
            token.ThrowIfCancellationRequested();
            for (int p = 0; p < lineLength;)
            {
                if (bits.Take(1) == 1)
                {
                    indices[line * lineStride + p * pixelStride] = (byte)bits.Take(8);
                    p++;
                    continue;
                }

                int backLine = 0, neighbor;
                if (bits.Take(1) == 1)
                {
                    if (bits.Take(1) == 1)
                    {
                        backLine = 1;
                        neighbor = GpxLongNeighbors[bits.Take(4)];
                    }
                    else neighbor = GpxShortNeighbors[bits.Take(3)];
                }
                else
                {
                    backLine = bits.Take(1) == 1 ? 2 + bits.Take(1) : 4 + bits.Take(2);
                    neighbor = GpxLongNeighbors[bits.Take(4)];
                }

                int run = ReadGpxRun(ref bits);
                Need(run <= lineLength - p);
                for (int end = p + run; p < end; p++)
                {
                    int destination = line * lineStride + p * pixelStride;
                    int sourceLine = line - backLine, sourcePixel = p + neighbor;
                    if (sourceLine >= 0 && sourcePixel >= 0 && sourcePixel < lineLength)
                    {
                        Need(sourceLine < line || sourcePixel < p);
                        indices[destination] = indices[sourceLine * lineStride + sourcePixel * pixelStride];
                    }
                    else if (!vertical)
                    {
                        if (p > 0) indices[destination] = indices[destination - pixelStride];
                        else if (line > 0) indices[destination] = indices[destination - lineStride];
                    }
                }
            }
        }

        Span<byte> palette = stackalloc byte[4 * 256];
        palette.Clear();
        for (int c = 0; c < 236; c++)
        {
            int at = 10 + 3 * c, index = 4 * (c + 10);
            palette[index] = data[at + 2];
            palette[index + 1] = data[at + 1];
            palette[index + 2] = data[at];
        }
        return FromPalette(width, height, indices, palette, width, token, bottomUp: false);
    }

    private static int ReadGpxRun(ref BurikoBits bits)
    {
        if (bits.Take(1) != 0) return 2 + bits.Take(1);
        if (bits.Take(1) != 0) return 4 + bits.Take(2);
        if (bits.Take(1) != 0) return 8 + bits.Take(3);
        if (bits.Take(1) != 0) return 16 + bits.Take(6);
        if (bits.Take(1) != 0) return 80 + bits.Take(8);
        return 336 + bits.Take(10);
    }
}
