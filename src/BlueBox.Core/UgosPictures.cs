using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private sealed record UgosRaster(int Width, int Height, int Depth, uint[] Pixels);
    private readonly record struct UgosCanvas(int Width, int Height, int TileSize);

    private static string? UgosCandidate(ReadOnlySpan<byte> header, string extension, long size)
    {
        if (IsUgosBitmap(header)) return "BMP/uGOS";
        if (extension != ".txt" || size > 4096) return null;
        try
        {
            using var text = UgosText(header);
            return ReadUgosCanvas(text.ReadLine(), out _) ? "TXT/uGOS" : null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool IsUgosBitmap(ReadOnlySpan<byte> header) =>
        header.Length >= 16 && header[0] == 'F' && (header[1] & 0x5f) == 'E' &&
        header[2] is 8 or 24 or 32 && U(header, 4) > 0 && U(header, 6) > 0;

    private static (byte[] Body, string Ext) ReadUgosPicture(byte[] file, CancellationToken token) =>
        EncodeUgos(ReadUgosBitmap(file, token), token);

    private static UgosRaster ReadUgosBitmap(ReadOnlySpan<byte> file, CancellationToken token)
    {
        Need(IsUgosBitmap(file));
        int w = U(file, 4), h = U(file, 6), depth = file[2];
        int count = PixelCount(w, h);
        var pixels = new uint[count];
        var coded = new BurikoBits(file[16..]);
        Span<int> ranks = stackalloc int[163];
        for (int i = 0; i < ranks.Length; i++) ranks[i] = i;
        var modes = UgModeTable;
        int at = 0;
        while (at < pixels.Length)
        {
            token.ThrowIfCancellationRequested();
            int rank = ReadUgosCode(ref coded) - 2;
            Need(rank < ranks.Length);
            int symbol = ranks[rank], promote = Math.Max(0, rank - 2);
            ranks[promote..rank].CopyTo(ranks[(promote + 1)..]);
            ranks[promote] = symbol;
            int mode = modes[symbol];
            if (mode == 0)
            {
                pixels[at++] = (uint)coded.Take(24);
            }
            else if (mode >= 43)
            {
                pixels[at] = ReadUgosPredicted(ref coded, pixels, at, w, mode);
                at++;
            }
            else
            {
                int from = ReadUgosOffset(ref coded, at, w);
                if (mode <= 2)
                {
                    int length = mode == 1 ? ReadUgosCode(ref coded) : 1;
                    Need(length <= pixels.Length - at);
                    for (int i = 0; i < length; i++)
                    {
                        if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                        pixels[at++] = pixels[from++];
                    }
                }
                else
                {
                    int n = 1 + coded.Take(1), neighbor = UgosNeighbor(w, mode - 3);
                    Need(n <= pixels.Length - at);
                    for (int i = 0; i < n; i++, from++, at++)
                    {
                        uint a = UgosPixel(pixels, from, at), b = UgosPixel(pixels, (long)at + neighbor, at);
                        uint c = UgosPixel(pixels, (long)from + neighbor, at);
                        uint rb = (a & 0xff00ff) + (b & 0xff00ff) - (c & 0xff00ff);
                        uint g = (a & 0xff00) + (b & 0xff00) - (c & 0xff00);
                        pixels[at] = (rb & 0xff00ff) | (g & 0xff00);
                    }
                }
            }
        }
        if (depth == 32)
        {
            int offset = 0;
            while (offset < count)
            {
                token.ThrowIfCancellationRequested();
                uint opacity = (uint)coded.Take(8) << 24;
                int length = ReadUgosCode(ref coded) - 1;
                Need(length <= count - offset);
                int end = offset + length;
                for (; offset < end; offset++) pixels[offset] = (pixels[offset] & 0xffffff) | opacity;
            }
        }
        return new(w, h, depth, pixels);
    }

    private static int ReadUgosCode(ref BurikoBits bits)
    {
        int width = 1;
        while (bits.Take(1) != 0) Need(++width <= 23);
        return (1 << width) | bits.Take(width);
    }

    private static int ReadUgosOffset(ref BurikoBits bits, int at, int width)
    {
        int row = ReadUgosCode(ref bits), column = ReadUgosCode(ref bits);
        int sign = (row & 1) - 1;
        long offset = at + (long)((column - 2) ^ sign) - (long)width * (sign + row / 2);
        Need(offset >= 0 && offset < at);
        return (int)offset;
    }

    private static uint UgosPixel(uint[] pixels, long position, int boundary)
    {
        Need(position >= 0 && position < boundary);
        return pixels[(int)position];
    }

    private static uint ReadUgosPredicted(ref BurikoBits coded, uint[] pixels, int at, int w, int mode)
    {
        int index = (mode - 43) % 40;
        long neighbor = (long)at + UgosNeighbor(w, index);
        uint basis = UgosPixel(pixels, neighbor, at);
        if (mode >= 83)
        {
            int axis = mode >= 123 ? w : 1;
            basis += UgosPixel(pixels, at - axis, at) - UgosPixel(pixels, neighbor - axis, at);
        }
        int r = UgosDifference(ref coded), g = UgosDifference(ref coded), b = UgosDifference(ref coded);
        return basis + unchecked((uint)((r << 15) + (g << 7) + b / 2));
    }

    private static int UgosDifference(ref BurikoBits coded)
    {
        int code = ReadUgosCode(ref coded);
        return (code - 2) ^ -(code & 1);
    }

    private static int UgosNeighbor(int width, int i)
    {
        ReadOnlySpan<sbyte> x =
            [-1,0,1,-1, -2,-2,-2,-1,0,1,2,2, -3,-3,-3,-3,-2,-1,0,1,2,3,3,3,
             -4,-4,-4,-4,-4,-3,-2,-1,0,1,2,3,4,4,4,4];
        ReadOnlySpan<sbyte> y =
            [0,-1,-1,-1, 0,-1,-2,-2,-2,-2,-2,-1, 0,-1,-2,-3,-3,-3,-3,-3,-3,-3,-2,-1,
             0,-1,-2,-3,-4,-4,-4,-4,-4,-4,-4,-4,-4,-3,-2,-1];
        return x[i] + width * y[i];
    }

    private static readonly int[] UgModeTable = MakeUgosModes();

    private static int[] MakeUgosModes()
    {
        var modes = new int[163];
        modes[1] = 1;
        modes[2] = 2;
        for (int i = 0; i < 40; i++)
        {
            modes[i + 3] = i + 43;
            modes[43 + 2 * i] = i + 83;
            modes[44 + 2 * i] = i + 123;
            modes[i + 123] = i + 3;
        }
        return modes;
    }

    internal static (byte[] Body, string Ext) ReadUgosTiles(byte[] file, string? directory, string? root, CancellationToken token)
    {
        Need(directory != null && file.Length <= 4096);
        using var description = UgosText(file);
        Need(ReadUgosCanvas(description.ReadLine(), out var canvas));
        var output = new uint[PixelCount(canvas.Width, canvas.Height)];
        int files = 0;
        string? line;
        while ((line = description.ReadLine()) != null)
        {
            token.ThrowIfCancellationRequested();
            Need(line.Length is > 0 and <= 240 && line.AsSpan().IndexOfAny('/', '\\', ':') < 0);
            int at = line.LastIndexOf('@');
            Need(at > 0);
            int dot = line.IndexOf('.', at + 1);
            Need(dot > at);
            var position = line[(at + 1)..dot].Split(',');
            Need(position.Length == 2);
            Need(UgosNumber(position[0], out int row));
            Need(UgosNumber(position[1], out int column));
            string path = Path.Combine(directory!, line);
            Need(root == null || SafeFiles.Within(path, root));
            using var source = File.OpenRead(path);
            Need(source.Length is > 16 and <= MaxBytes);
            var bytes = new byte[(int)source.Length];
            source.ReadExactly(bytes);
            Need(IsUgosBitmap(bytes) && bytes[2] != 8);
            files++;
            long x = (long)column * canvas.TileSize, y = (long)row * canvas.TileSize;
            if (x >= canvas.Width || y >= canvas.Height) continue;
            var tile = ReadUgosBitmap(bytes, token);
            int columns = Math.Min(tile.Width, canvas.Width - (int)x), rows = Math.Min(tile.Height, canvas.Height - (int)y);
            for (int r = 0; r < rows; r++)
                tile.Pixels.AsSpan(r * tile.Width, columns).CopyTo(output.AsSpan(((int)y + r) * canvas.Width + (int)x));
        }
        Need(files > 0);
        return EncodeUgos(new(canvas.Width, canvas.Height, 32, output), token);
    }

    private static StreamReader UgosText(ReadOnlySpan<byte> data) =>
        new(new MemoryStream(data.ToArray(), false), DataJson.Japanese, detectEncodingFromByteOrderMarks: true);

    private static bool UgosNumber(string text, out int value) =>
        int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static bool ReadUgosCanvas(string? line, out UgosCanvas canvas)
    {
        canvas = default;
        var words = line?.Split(',');
        if (words?.Length != 3 || !UgosNumber(words[0], out int w) ||
            !UgosNumber(words[1], out int h) || !UgosNumber(words[2], out int tileSize) ||
            w <= 0 || h <= 0 || tileSize <= 0 || (long)w * h > MaxPixels) return false;
        canvas = new(w, h, tileSize);
        return true;
    }

    private static (byte[] Body, string Ext) EncodeUgos(UgosRaster source, CancellationToken token)
    {
        var pixels = new byte[4 * source.Pixels.Length];
        for (int row = 0; row < source.Height; row++)
        {
            token.ThrowIfCancellationRequested();
            int raw = (source.Height - row - 1) * source.Width, offset = 4 * row * source.Width;
            for (int x = 0; x < source.Width; x++)
            {
                uint color = source.Pixels[raw + x];
                if (source.Depth == 8) color = (color & 255) * 0x010101;
                if (source.Depth != 32) color |= 0xff000000;
                BinaryPrimitives.WriteUInt32LittleEndian(pixels.AsSpan(offset + 4 * x), color);
            }
        }
        return Encode(source.Width, source.Height, pixels, token);
    }
}
