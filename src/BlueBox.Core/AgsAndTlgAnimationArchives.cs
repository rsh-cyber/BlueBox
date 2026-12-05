using System.Buffers.Binary;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    internal const string TlgQoiArchiveKey = "TLG/QOI/LAYERS";
    private sealed record TlgStrip(int ColorOffset, int ColorLength, int RunOffset, int RunLength, int Symbols);
    private sealed record TlgLayers(byte[] Data, int Width, int Height, int Channels, int LayerCount, int StripHeight, TlgStrip[] Strips);

    private static void ReadAgsAni(DirectoryReader reader)
    {
        uint first = reader.Dword(0);
        Check(first is >= 4 and <= 40000 && first % 4 == 0 && first < reader.Length && reader.Length <= int.MaxValue);
        var index = reader.Read(0, (int)first);
        var offsets = new uint[first / 4];
        var visible = new Dictionary<uint, byte>();
        for (int i = 0; i < offsets.Length; i++)
        {
            uint offset = offsets[i] = U32(index.AsSpan(i * 4));
            Check(offset >= first && offset < reader.Length);
            if (visible.ContainsKey(offset)) continue;
            int type = reader.Byte(offset);
            Check(type < 32);
            visible.Add(offset, (byte)type);
        }
        var active = visible.Where(pair => pair.Value != 1).Select(pair => pair.Key).Order().ToArray();
        Check(active.Length > 0);
        var lengths = new Dictionary<uint, long>();
        for (int i = 0; i < active.Length; i++)
        {
            long end = i + 1 == active.Length ? reader.Length : active[i + 1];
            lengths.Add(active[i], end - active[i]);
        }
        for (int i = 0; i < offsets.Length; i++)
        {
            long length = lengths.GetValueOrDefault(offsets[i]);
            if (length == 0) continue;
            var header = reader.Read(offsets[i], (int)Math.Min(13, length));
            Check(LegacyPictures.AgsCgHeader(header, out var info));
            bool key = reader.Rows.Count == 0 || (info.Type & 15) is 0 or 10;
            reader.Add(i.ToString("D4", CultureInfo.InvariantCulture), offsets[i], length, Storage.AgsAniFrame,
                       key: (byte)(key ? 1 : 0), frame: new(info.X, info.Y, info.Width, info.Height, 3));
        }
    }

    private static byte[] RestoreAgsAniFrame(DirectoryReader reader, Entry entry, FrameSequence frames, int index, CancellationToken token)
    {
        byte[]? previous = entry.Key != 0 ? null : frames.Previous;
        Check(entry.Key != 0 || previous != null && frames.Ordinal + 1 == index);
        var stored = reader.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput);
        var png = LegacyPictures.ReadAgsCgFrame(stored, previous, token, out var current);
        frames.Previous = current;
        frames.Ordinal = index;
        return png;
    }

    private static void ReadTlgQoiArchive(DirectoryReader reader)
    {
        Check(reader.Length is > 84 and <= LegacyCompression.MaxOutput);
        var bytes = reader.Read(0, (int)reader.Length, LegacyCompression.MaxOutput);
        var source = new TlgCursor(bytes);
        Check(source.Read(11).SequenceEqual("TLGqoi\0raw\x1a"u8));
        int channels = source.Byte(), w = source.Integer(), h = source.Integer();
        Check(channels is 3 or 4 && w > 0 && h > 0 && (long)w * h <= 16 * 1024 * 1024);
        Check(source.Read(4).SequenceEqual("QHDR"u8) && source.Integer() == 48);
        var layout = source.Read(48);
        int layers = Int32(layout[4..]), stripHeight = Int32(layout[8..]), strips = Int32(layout[12..]);
        Check(layers is > 0 and <= 4096 && stripHeight > 0 && stripHeight <= h &&
              strips == 1 + (h - 1) / stripHeight);
        Check(source.Integer() == 0 && source.Integer() == 0);
        int dataStart = source.Position;
        int dataTable = TlgTableOffset(layout[24..], dataStart, bytes.Length);
        int runTable = TlgTableOffset(layout[32..], dataStart, bytes.Length);
        Check(dataTable > dataStart && runTable > dataTable);
        var sizes = new TlgCursor(bytes.AsSpan(dataTable, runTable - dataTable));
        Check(sizes.Read(4).SequenceEqual("DTBL"u8));
        var lengths = new TlgCursor(sizes.Read(sizes.Integer()));
        Check(lengths.Variable() == 2 * strips);
        var runs = new TlgCursor(bytes.AsSpan(runTable));
        Check(runs.Read(4).SequenceEqual("RTBL"u8));
        var runLengths = new TlgCursor(runs.Read(runs.Integer()));
        Check(runLengths.Variable() == strips);
        int colorAt = dataStart, runAt = runTable + runs.Position;
        var parts = new TlgStrip[strips];
        for (int strip = 0; strip < strips; strip++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int colorLength = lengths.Variable(), symbols = lengths.Variable(), runLength = runLengths.Variable();
            int rows = Math.Min(stripHeight, h - strip * stripHeight);
            Check(colorLength >= 2 && colorLength <= dataTable - colorAt && symbols > 0 &&
                  symbols <= (long)w * rows * layers && runLength > 4 && runLength <= bytes.Length - runAt);
            parts[strip] = new(colorAt, colorLength, runAt, runLength, symbols);
            colorAt += colorLength;
            runAt += runLength;
        }
        Check(lengths.AtEnd && runLengths.AtEnd);
        reader.TlgQoiLayers = new(bytes, w, h, channels, layers, stripHeight, parts);
        for (int i = 0; i < layers; i++)
        {
            string name = reader.Stem + "#" + i.ToString("D3", CultureInfo.InvariantCulture) + ".tlg";
            reader.Add(name, 0, reader.Length, Storage.TlgQoiLayer, bits: i, frame: new(0, 0, w, h, 4));
        }
    }

    private static int TlgTableOffset(ReadOnlySpan<byte> offset, int dataStart, int size)
    {
        long relative = BinaryPrimitives.ReadInt64LittleEndian(offset);
        Check(relative >= 0 && relative <= size - dataStart - 8);
        return dataStart + (int)relative;
    }

    private static byte[] RestoreTlgQoiLayer(TlgLayers archive, int layer, CancellationToken token)
    {
        var pixels = new byte[4 * archive.Width * archive.Height];
        Span<uint> recent = stackalloc uint[64];
        for (int i = 0; i < archive.Strips.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var strip = archive.Strips[i];
            var colors = new TlgCursor(archive.Data.AsSpan(strip.ColorOffset, strip.ColorLength));
            var runs = new TlgCursor(ReadTlgRunBlocks(archive.Data.AsSpan(strip.RunOffset, strip.RunLength), strip.Symbols, token));
            recent.Clear();
            uint last = 0xff000000;
            ReadTlgColor(ref colors, recent, ref last);
            Check(last == 0);
            ReadTlgColor(ref colors, recent, ref last);
            Check(last == 0xff000000 && runs.Variable() == 0);
            int row = archive.StripHeight * i;
            int count = archive.Width * Math.Min(archive.StripHeight, archive.Height - row);
            long stop = (long)count * archive.LayerCount;
            long at = 0, next = layer;
            int output = row * archive.Width * 4;
            for (int j = 0; j < strip.Symbols; j++)
            {
                if ((j & 4095) == 0) token.ThrowIfCancellationRequested();
                int run = ReadTlgColor(ref colors, recent, ref last);
                long end = at + run + runs.Variable();
                Check(end <= stop);
                uint bgra = (last & 0xff00ff00) | ((last & 0xff) << 16) | ((last >> 16) & 0xff);
                if (archive.Channels == 3) bgra |= 0xff000000;
                while (next < end)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(pixels.AsSpan(output), bgra);
                    output += 4;
                    next += archive.LayerCount;
                }
                at = end;
            }
            Check(at == stop && output == 4 * (row * archive.Width + count));
        }
        return PgdPng.Encode(new() { Width = archive.Width, Height = archive.Height, Bgra = pixels }, token);
    }

    private static byte[] ReadTlgRunBlocks(ReadOnlySpan<byte> source, int symbols, CancellationToken token)
    {
        var input = new TlgCursor(source);
        using var output = new MemoryStream();
        byte[] previous = [];
        while (!input.AtEnd)
        {
            int descriptor = input.Integer(), length = descriptor & 0x7fff;
            if (length == 0) length = 0x8000;
            Check(output.Length + length <= Math.Min(LegacyCompression.MaxOutput, 5L * (symbols + 1)));
            bool chained = (descriptor & 0x8000) != 0;
            Check(!chained || previous.Length > 0);
            var packed = input.Read((int)((uint)descriptor >> 16));
            previous = Lz4Frame.DecodeBlock(packed, length, token, chained ? previous : default);
            output.Write(previous);
        }
        return output.ToArray();
    }

    private static int ReadTlgColor(ref TlgCursor source, scoped Span<uint> recent, ref uint last)
    {
        int op = source.Byte(), run = 1;
        int r = (byte)last, g = (byte)(last >> 8), b = (byte)(last >> 16), a = (byte)(last >> 24);
        if (op >= 254)
        {
            r = source.Byte();
            g = source.Byte();
            b = source.Byte();
            if (op == 255) a = source.Byte();
        }
        else
        {
            switch (op >> 6)
            {
                case 0:
                    uint indexed = recent[op];
                    r = (byte)indexed;
                    g = (byte)(indexed >> 8);
                    b = (byte)(indexed >> 16);
                    a = (byte)(indexed >> 24);
                    break;
                case 1:
                    r += ((op >> 4) & 3) - 2;
                    g += ((op >> 2) & 3) - 2;
                    b += (op & 3) - 2;
                    break;
                case 2:
                    int difference = (op & 63) - 32, code = source.Byte();
                    g += difference;
                    r += difference + (code >> 4) - 8;
                    b += difference + (code & 15) - 8;
                    break;
                default:
                    run = 1 + (op & 63);
                    break;
            }
        }
        r &= 255;
        g &= 255;
        b &= 255;
        last = (uint)(r | (g << 8) | (b << 16) | (a << 24));
        recent[(r * 3 + g * 5 + b * 7 + a * 11) & 63] = last;
        return run;
    }

    private static int Int32(ReadOnlySpan<byte> value) => BinaryPrimitives.ReadInt32LittleEndian(value);

    private ref struct TlgCursor(ReadOnlySpan<byte> input)
    {
        private readonly ReadOnlySpan<byte> bytes = input;
        internal int Position { get; private set; }
        internal bool AtEnd => Position == bytes.Length;
        internal int Byte() => Read(1)[0];
        internal int Integer() => Int32(Read(4));
        internal int Variable()
        {
            long value = 0;
            for (int i = 0; i <= 28; i += 7)
            {
                int next = Byte();
                value |= (long)(next & 127) << i;
                if ((next & 128) == 0)
                {
                    Check(value <= int.MaxValue);
                    return (int)value;
                }
            }
            throw new InvalidDataException("TLGqoi 游程数值无效。");
        }
        internal ReadOnlySpan<byte> Read(int count)
        {
            Check(count >= 0 && count <= bytes.Length - Position);
            var result = bytes.Slice(Position, count);
            Position += count;
            return result;
        }
    }
}
