namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? NekotaroCandidate(ReadOnlySpan<byte> header, string extension)
    {
        if (header.Length >= 16 && header.StartsWith("GCmp"u8) && (sbyte)header[12] is 24 or -24 or 1 or -1)
            return "GCMP";
        if (header.Length >= 52 && (extension == ".ncg" ||
            I(header, 0) == unchecked((int)0xc8500000)) && header[2] > 0 && header[3] > 0 &&
            header[0] + header[2] <= 80 && header[1] + header[3] <= 200)
            return "NCG";
        return null;
    }

    internal static (byte[] Body, string Ext) ReadNekotaroNcg(byte[] input, CancellationToken token, out int x, out int y)
    {
        Need(NekotaroCandidate(input, ".ncg") == "NCG");
        x = input[0] * 8;
        y = input[1] * 2;
        int w = input[2] * 8, h = input[3] * 2;
        var palette = new byte[64];
        int key = 0;
        for (int i = 0; i < 16; i++)
        {
            int at = 4 + i * 3;
            int b = ReadNcgColor(input[at + 2], ref key);
            int r = ReadNcgColor(input[at + 1], ref key);
            int g = ReadNcgColor(input[at], ref key);
            palette[4 * i] = (byte)b;
            palette[4 * i + 1] = (byte)g;
            palette[4 * i + 2] = (byte)r;
        }
        var source = new PictureCommands(input.AsSpan(52));
        var pixels = new byte[w * h];
        var visited = new bool[w * h / 8];
        Span<byte> tile = stackalloc byte[16];
        int end;
        do
        {
            token.ThrowIfCancellationRequested();
            ReadNcgPattern(ref source, tile, true);
            while (true)
            {
                int op = source.Byte();
                if (op is 0x7f or 0xff) { end = op; break; }
                int position = ((op & 63) << 8) | source.Byte();
                int group = op >> 6;
                int columns = group is 0 or 1 ? source.Byte() : 1;
                int rows = group is 0 or 2 ? source.Byte() : 1;
                StoreNcgTiles(tile, pixels, visited, w, h, 8, (position % 80) * 8, (position / 80) * 2,
                    columns, rows, token);
            }
        }
        while (end != 0xff);

        tile = tile[..8];
        do
        {
            token.ThrowIfCancellationRequested();
            ReadNcgPattern(ref source, tile, false);
            while (true)
            {
                int op = source.Byte();
                if (op is 0xfe or 0xff) { end = op; break; }
                int position = ((op & 127) << 8) | source.Byte();
                int rows = (op & 128) == 0 ? source.Byte() : 1;
                StoreNcgTiles(tile, pixels, visited, w, h, 4, (position % 160) * 4, (position / 160) * 2,
                    1, rows, token);
            }
        }
        while (end != 0xff);

        int perRow = w / 4;
        for (int block = 0; block < visited.Length; block++)
        {
            if (visited[block]) continue;
            ReadNcgPattern(ref source, tile, false);
            StoreNcgTiles(tile, pixels, visited, w, h, 4, (block % perRow) * 4, (block / perRow) * 2,
                1, 1, token);
        }
        return FromPalette(w, h, pixels, palette, w, token, false);
    }

    private static int ReadNcgColor(byte encoded, ref int index)
    {
        int value = (~encoded - "NEKOTARO"u8[index++ & 7]) & 255;
        Need(value <= 15);
        return value * 17;
    }

    private static void ReadNcgPattern(ref PictureCommands source, scoped Span<byte> pixels, bool wide)
    {
        pixels.Clear();
        for (int plane = 0; plane < 4; plane++)
        {
            FillNcgPlane(pixels[..8], 1 << plane, source.Byte());
            if (wide) FillNcgPlane(pixels[8..], 1 << plane, source.Byte());
        }
    }

    private static void FillNcgPlane(Span<byte> result, int plane, int source)
    {
        for (int i = 0; i < 8; i++)
            if ((source & (128 >> i)) != 0)
                result[i] |= (byte)plane;
    }

    private static void StoreNcgTiles(ReadOnlySpan<byte> tile, byte[] pixels, bool[] visited, int width, int height,
        int tileWidth, int x, int y, int columns, int rows, CancellationToken token)
    {
        Need(columns > 0 && rows > 0 && x <= width && y <= height &&
            columns * tileWidth <= width - x && rows * 2 <= height - y);
        for (int row = 0; row < rows; row++)
        {
            token.ThrowIfCancellationRequested();
            int start = (y + 2 * row) * width + x;
            int block = ((y / 2) + row) * (width / 4) + x / 4;
            for (int i = 0; i < columns; i++)
            {
                int at = start + i * tileWidth;
                tile[..tileWidth].CopyTo(pixels.AsSpan(at));
                tile[tileWidth..].CopyTo(pixels.AsSpan(at + width));
                visited[block++] = true;
                if (tileWidth == 8) visited[block++] = true;
            }
        }
    }

    private static (byte[] Body, string Ext) ReadNekotaroGcmp(byte[] input, CancellationToken token)
    {
        Need(NekotaroCandidate(input, "") == "GCMP");
        int width = U(input, 8), height = U(input, 10), depth = (sbyte)input[12];
        int count = PixelCount(width, height);
        var source = new PictureCommands(input.AsSpan(16));
        if (Math.Abs(depth) == 24)
        {
            var output = ReadGcmpColor(ref source, count, token);
            return Raster(width, height, output, 3, true, false, token);
        }

        int pitch = (width + 7) / 8;
        int size = pitch * height;
        var packed = depth == 1 ? ReadGcmpBits(ref source, size, token) : source.Read(size);
        var pixels = new byte[count * 4];
        for (int row = 0; row < height; row++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int flag = packed[(height - 1 - row) * pitch + x / 8] & (128 >> (x & 7));
                byte intensity = flag != 0 ? (byte)255 : (byte)0;
                int at = 4 * (row * width + x);
                pixels[at] = pixels[at + 1] = pixels[at + 2] = intensity;
                pixels[at + 3] = 255;
            }
        }
        return Encode(width, height, pixels, token);
    }

    private static byte[] ReadGcmpColor(ref PictureCommands source, int pixels, CancellationToken token)
    {
        var output = new byte[pixels * 3];
        var recent = new int[128];
        int written = 0, literalRun = 0;
        while (written < pixels)
        {
            if ((written & 4095) < 128) token.ThrowIfCancellationRequested();
            int count = 1, slot = 127, color;
            if (literalRun > 0)
            {
                literalRun--;
                color = ReadGcmpRGB(ref source);
            }
            else
            {
                int op = source.Byte();
                if ((op & 128) == 0)
                {
                    count = op == 0 ? source.Int32() : op;
                    if (op == 1)
                    {
                        literalRun = source.Byte() - 1;
                        Need(literalRun >= 0 && literalRun < pixels - written);
                    }
                    color = ReadGcmpRGB(ref source);
                }
                else
                {
                    slot = op & 31;
                    count = (op >> 5) & 3;
                    if (count == 0)
                    {
                        int field = source.Byte();
                        count = 2 * slot + (field >> 7);
                        slot = field & 127;
                        if (count == 0) count = source.Int32();
                    }
                    color = recent[slot];
                }
            }
            Need(count > 0);
            Array.Copy(recent, 0, recent, 1, slot);
            recent[0] = color;
            int end = written + Math.Min(count, pixels - written);
            for (; written < end; written++)
            {
                output[written * 3] = (byte)color;
                output[written * 3 + 1] = (byte)(color >> 8);
                output[written * 3 + 2] = (byte)(color >> 16);
            }
        }
        return output;
    }

    private static int ReadGcmpRGB(ref PictureCommands source) =>
        source.Byte() | source.Byte() << 8 | source.Byte() << 16;

    private static byte[] ReadGcmpBits(ref PictureCommands source, int size, CancellationToken token)
    {
        byte[] recent = [0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 255];
        var output = new byte[size];
        int written = 0;
        while (written < size)
        {
            if ((written & 4095) < 64) token.ThrowIfCancellationRequested();
            int op = source.Byte(), low = op & 15, slot = (op >> 4) - 1;
            long count = low + 1;
            byte pixel;
            if (slot >= 0)
                pixel = recent[slot];
            else if (low < 13)
            {
                count = low switch { 10 => source.Byte() + 11, 11 => source.Word() + 267,
                    12 => source.Int32() + 65803L, _ => count };
                slot = 14;
                pixel = (byte)source.Byte();
            }
            else
            {
                int unit = low == 13 ? source.Byte() : low == 14 ? source.Word() : source.Int32();
                int hint = source.Byte();
                slot = (hint >> 4) - 1;
                Need(unit >= 0 && slot >= 0);
                pixel = recent[slot];
                count = (low == 13 ? 0x10 : low == 14 ? 0x120 : 0x10130) + 16L * unit + (hint & 15) + 1;
            }
            Need(count > 0);
            int produced = (int)Math.Min(count, size - written);
            output.AsSpan(written, produced).Fill(pixel);
            Array.Copy(recent, 0, recent, 1, slot);
            recent[0] = pixel;
            written += produced;
        }
        return output;
    }
}
