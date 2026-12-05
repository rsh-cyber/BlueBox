namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? MaplMiamiCandidate(ReadOnlySpan<byte> header, string extension)
    {
        if (header.Length >= 16 && header[10..15].SequenceEqual("CoB42"u8) && I(header, 0) is 0 or 64)
            return "MIA";
        if (extension is ".mi2" or ".fcg" && IsMaplHeader(header))
            return "MI2";
        return null;
    }

    private static bool IsMaplHeader(ReadOnlySpan<byte> header) =>
        header.Length >= 40 && I(header, 0) == 40 && I(header, 4) > 0 && I(header, 8) > 0 &&
        (U(header, 14) == 24 || U(header, 14) == 8 && I(header, 32) is >= 0 and <= 256);

    private static (byte[] Body, string Ext) ReadMaplMi2(byte[] input, CancellationToken token)
    {
        Need(IsMaplHeader(input));
        int width = I(input, 4), height = I(input, 8), depth = U(input, 14);
        int count = PixelCount(width, height);
        var commands = new PictureCommands(input.AsSpan(40));
        var output = new byte[count * 4];
        int entries = depth == 8 ? I(input, 32) : 0;
        if (depth == 8 && entries == 0) entries = 256;
        var palette = commands.Read(4 * entries);
        Span<byte> tile = stackalloc byte[64];
        int channels = depth / 8;
        for (int channel = 0; channel < channels; channel++)
        {
            for (int bottom = height - 1; bottom >= 0; bottom -= 8)
            {
                token.ThrowIfCancellationRequested();
                for (int left = 0; left < width; left += 8)
                {
                    ReadMaplTile(ref commands, tile);
                    for (int row = 0; row < Math.Min(8, bottom + 1); row++)
                    for (int col = 0; col < Math.Min(8, width - left); col++)
                    {
                        int dst = 4 * ((bottom - row) * width + left + col);
                        int value = tile[row * 8 + col];
                        if (depth == 8)
                        {
                            Need(value < entries);
                            palette.Slice(4 * value, 3).CopyTo(output.AsSpan(dst));
                        }
                        else
                        {
                            output[dst + channel] = (byte)value;
                        }
                        output[dst + 3] = 255;
                    }
                }
            }
        }
        return Encode(width, height, output, token);
    }

    private static void ReadMaplTile(ref PictureCommands commands, scoped Span<byte> tile)
    {
        int op = commands.Byte();
        Need(op <= 13);
        if (op == 0)
        {
            commands.Read(64).CopyTo(tile);
            return;
        }
        if (op == 1)
        {
            tile.Fill((byte)commands.Byte());
            return;
        }

        int mode = op switch { 8 => 2, 9 => 3, >= 10 => op - 6, _ => op };
        int dictionarySize = mode switch { 2 => 1, 3 => 2, 4 => 3, 5 => 4, _ => commands.Byte() };
        var dictionary = commands.Read(dictionarySize);
        int bits = mode switch { 2 or 3 => 1, 4 or 5 => 2, 6 => 3, _ => 4 };
        var paletteIndices = commands.Read(8 * bits);
        bool hasLiterals = mode is not (3 or 5);
        for (int i = 0, bitPosition = 0; i < tile.Length; i++)
        {
            int index = 0;
            for (int j = 0; j < bits; j++, bitPosition++)
                index = (index << 1) | ((paletteIndices[bitPosition / 8] >> (7 - (bitPosition % 8))) & 1);
            if (hasLiterals && index == 0)
            {
                tile[i] = (byte)commands.Byte();
            }
            else
            {
                int entry = hasLiterals ? index - 1 : index;
                Need(entry < dictionary.Length);
                tile[i] = dictionary[entry];
            }
        }
        if (op >= 8)
        {
            commands.Read(8);
            for (int i = 0; i < tile.Length; i++) tile[i] <<= 1;
        }
    }

    private static (byte[] Body, string Ext) ReadMiamiMia(byte[] input, CancellationToken token)
    {
        Need(input.Length > 70 && MaplMiamiCandidate(input, "") == "MIA");
        int width = U(input, 6), height = U(input, 8);
        int count = PixelCount(width, height);
        Need(width % 8 == 0);
        var palette = input.AsSpan(16, 48);
        var operations = input.AsSpan(64, 6);
        var bits = new ArchiveLittleBits(input.AsSpan(70));
        Span<byte> ordering = stackalloc byte[17 * 16];
        for (int context = 0; context < 17; context++)
        for (int slot = 0; slot < 16; slot++)
            ordering[context * 16 + slot] = (byte)((context + slot) % 16);

        var indices = new byte[count];
        int groups = count / 4, group = 0, previous = 16;
        while (group < groups)
        {
            if ((group % (2 * height)) == 0) token.ThrowIfCancellationRequested();
            int operation = ReadMiamiUnary(ref bits, 5);
            if (operation == 0)
            {
                for (int i = 0; i < 4; i++)
                {
                    var row = ordering.Slice(previous * 16, 16);
                    int slot = ReadMiamiUnary(ref bits, 15);
                    byte value = row[slot];
                    row[..slot].CopyTo(row[1..]);
                    row[0] = value;
                    indices[group * 4 + i] = value;
                    previous = value;
                }
                group++;
                continue;
            }

            int repetitions = 1 + ReadMiamiUnary(ref bits, groups - group - 1);
            int kind = operations[operation - 1];
            int distance = kind switch { 1 or 5 => 1, 2 => 2, 3 => 4, 4 => height, _ => 0 };
            Need(distance > 0 && distance <= 2 * height);
            for (int i = 0; i < repetitions; i++, group++)
            {
                if (group >= distance)
                {
                    indices.AsSpan(4 * (group - distance), 4).CopyTo(indices.AsSpan(group * 4));
                    if (kind == 5 && i == 0)
                    {
                        int at = group * 4;
                        (indices[at], indices[at + 1]) = (indices[at + 1], indices[at]);
                        (indices[at + 2], indices[at + 3]) = (indices[at + 3], indices[at + 2]);
                    }
                }
                if (kind == 5) distance = 2;
            }
        }

        var output = new byte[count * 4];
        for (int row = 0; row < height; row++)
        {
            token.ThrowIfCancellationRequested();
            for (int col = 0; col < width; col++)
            {
                int source = 4 * (2 * height * (col / 8) + height * ((col / 4) % 2) + row) + col % 4;
                int color = 3 * indices[source];
                int dst = 4 * (row * width + col);
                output[dst] = (byte)(palette[color + 2] * 17);
                output[dst + 1] = (byte)(palette[color] * 17);
                output[dst + 2] = (byte)(palette[color + 1] * 17);
                output[dst + 3] = 255;
            }
        }
        return Encode(width, height, output, token);
    }

    private static int ReadMiamiUnary(ref ArchiveLittleBits bits, int limit)
    {
        int code = 0;
        while (bits.Take(1) == 0) Need(++code <= limit);
        return code;
    }
}
