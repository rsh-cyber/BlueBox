namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? StudioEngineRasterCandidate(ReadOnlySpan<byte> head, long size)
    {
        if (ScrPlayerImageHeader(head, size, false)) return "IMG";
        if (ScrPlayerImageHeader(head, size, true)) return "IMG2";
        if (size >= 39 && head.StartsWith("PSBP"u8)) return "PSB";
        if (size > 20 && BroomErpHeader(head)) return "ERP";
        return null;
    }

    private static bool ScrPlayerImageHeader(ReadOnlySpan<byte> head, long size, bool second)
    {
        int start = second ? 32 : 24;
        if (head.Length < start || size <= start || !head.StartsWith(second ? "IMG2"u8 : "IMG "u8) ||
            U(head, 16) is not (24 or 32)) return false;
        int width = U(head, 12), height = U(head, 14);
        return width > 0 && height > 0 && (second || width <= 800) && (long)width * height <= MaxPixels;
    }

    private static (byte[] Body, string Ext) ReadScrPlayerImage(ReadOnlySpan<byte> file, bool second,
        CancellationToken token)
    {
        Need(ScrPlayerImageHeader(file, file.Length, second));
        int width = U(file, 12), height = U(file, 14), stride = 4 * width;
        bool alpha = U(file, 16) == 32;
        var shared = ScrPlayerImageTables.Value;
        var profile = second ? shared.Second : shared.First;
        var input = new ScrPlayerBits(file[(second ? 32 : 24)..], second);

        var output = new byte[(height + (second ? 1 : 0)) * stride];
        var working = second ? output : new byte[3 * 3200];
        Span<int> rows = stackalloc int[3];
        if (second)
        {
            rows[0] = 0;
            rows[1] = rows[2] = height * stride;
            if (alpha)
            {
                for (int i = 3; i < stride; i += 4) output[i] = output[rows[1] + i] = 255;
            }
        }
        else
        {
            rows[0] = 0; rows[1] = 3200; rows[2] = 6400;
            if (alpha)
                for (int i = 3; i < working.Length; i += 4) working[i] = 255;
        }

        Span<int> neighbors = stackalloc int[22];
        for (int i = 0; i < neighbors.Length; i++) neighbors[i] = (sbyte)shared.Neighbors[i];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            if (!second) (rows[0], rows[1], rows[2]) = (rows[2], rows[0], rows[1]);
            int dst = rows[0];
            for (int x = 0; x < width;)
            {
                int control = input.Decode(profile.Control, 13);
                if (control == (second ? 0xb8 : 0xef))
                    control += input.Decode(profile.LongControl, second ? 13 : 11);

                int position, a = 0;
                if (alpha)
                {
                    int pair = 2 * input.Decode(profile.OpacityLookup, second ? 9 : 13);
                    Need(pair < profile.OpacityNeighborhood.Length - 1);
                    position = profile.OpacityNeighborhood[pair];
                    a = profile.OpacityNeighborhood[pair + 1];
                }
                else
                    position = input.Decode(profile.Neighborhood, second ? 6 : 5);
                int rank = 2 * position;
                Need(rank < neighbors.Length - 1);
                int dx = neighbors[rank], dy = neighbors[rank + 1];
                if (rank != 0)
                {
                    neighbors[rank] = neighbors[rank - 2];
                    neighbors[rank + 1] = neighbors[rank - 1];
                    neighbors[rank - 2] = dx;
                    neighbors[rank - 1] = dy;
                }
                int src = rows[dy] + 4 * (x + dx);
                if (control >= 0xd8)
                {
                    int run = control - 0xd6, bytes = run * 4;
                    Need(run <= width - x && src >= 0 && src <= working.Length - bytes);
                    if (src >= dst)
                        working.AsSpan(src, bytes).CopyTo(working.AsSpan(dst));
                    else
                        for (int i = 0; i < bytes; i++) working[dst + i] = working[src + i];
                    dst += bytes;
                    x += run;
                    continue;
                }

                Need(src >= 0 && src <= working.Length - 4);
                int mask = profile.ColorMasks[control];
                for (int channel = 2; channel >= 0; channel--)
                {
                    int diff = (mask & (1 << (2 - channel))) != 0
                        ? ReadScrPlayerDelta(ref input, profile, second, opacity: false)
                        : profile.ColorDeltas[channel * 216 + control];
                    working[dst + channel] = (byte)(working[src + channel] - diff);
                }
                if (alpha)
                {
                    if (a == 0xfd) a = ReadScrPlayerDelta(ref input, profile, second, opacity: true);
                    working[dst + 3] = (byte)(working[src + 3] - a);
                }
                dst += 4;
                x++;
            }
            if (second)
            {
                rows[2] = rows[1];
                rows[1] = rows[0];
                rows[0] += stride;
            }
            else
                working.AsSpan(rows[0], stride).CopyTo(output.AsSpan(y * stride));
        }

        if (alpha && !second) return Encode(width, height, output, token);
        return Raster(width, height, output.AsSpan(0, height * stride), 4, false, alpha, token);
    }

    private static int ReadScrPlayerDelta(ref ScrPlayerBits input, ScrPlayerProfile profile, bool second, bool opacity)
    {
        int value = input.Decode(profile.DeltaLookup, second ? 10 : 8);
        if (value == (second ? 0x41 : 0x2b))
            value += input.Decode(profile.LongDelta, second ? 10 : 13);
        byte[] table = opacity ? profile.AlphaValues : profile.ColorValues;
        Need(value < table.Length);
        return table[value];
    }

    private ref struct ScrPlayerBits(ReadOnlySpan<byte> compressed, bool little)
    {
        private readonly ReadOnlySpan<byte> source = compressed;
        private int cursor, cached;
        private uint bits;

        internal int Decode(ReadOnlySpan<byte> table, int lookahead)
        {
            while (cached < lookahead && cursor < source.Length)
            {
                byte value = source[cursor++];
                bits |= (uint)(little ? value : ReverseByte(value)) << cached;
                cached += 8;
            }
            // The IMG reader uses zero-valued lookahead at EOF. Only consume actual bits.
            Need(!little || cached >= lookahead);
            int at = 2 * (int)(bits & ((1u << lookahead) - 1));
            int used = table[at];
            Need(used > 0 && used <= cached);
            bits >>= used;
            cached -= used;
            return table[at + 1];
        }

        private static int ReverseByte(int value)
        {
            value = ((value & 0x55) << 1) | ((value >> 1) & 0x55);
            value = ((value & 0x33) << 2) | ((value >> 2) & 0x33);
            return ((value & 0x0f) << 4) | (value >> 4);
        }
    }

    private sealed record ScrPlayerProfile(byte[] Control, byte[] LongControl, byte[] OpacityLookup,
        byte[] Neighborhood, byte[] OpacityNeighborhood, byte[] DeltaLookup, byte[] LongDelta,
        byte[] ColorValues, byte[] AlphaValues, byte[] ColorDeltas, byte[] ColorMasks);

    private static readonly Lazy<(byte[] Neighbors, ScrPlayerProfile First, ScrPlayerProfile Second)> ScrPlayerImageTables =
        new(LoadScrPlayerImageTables);

    private static (byte[], ScrPlayerProfile, ScrPlayerProfile) LoadScrPlayerImageTables()
    {
        using var stream = typeof(LegacyPictures).Assembly.GetManifestResourceStream("BlueBox.ScrPlayerImageTables")
            ?? throw new InvalidDataException("缺少 ScrPlayer 图像码表。");
        using var reader = new BinaryReader(stream);
        byte[] neighbors = ReadTable(22);
        var first = new ScrPlayerProfile(ReadTable(16384), ReadTable(16384), ReadTable(16384), ReadTable(64), ReadTable(132),
            ReadTable(512), ReadTable(16384), ReadTable(252), ReadTable(252), ReadTable(648), ReadTable(216));
        var second = new ScrPlayerProfile(ReadTable(16384), ReadTable(16384), ReadTable(1024), ReadTable(128), ReadTable(44),
            ReadTable(2048), ReadTable(2048), ReadTable(256), ReadTable(256), ReadTable(648), ReadTable(216));
        Need(stream.ReadByte() == -1);
        return (neighbors, first, second);

        byte[] ReadTable(int length)
        {
            Need(reader.ReadInt32() == length);
            var table = reader.ReadBytes(length);
            Need(table.Length == length);
            return table;
        }
    }
}
