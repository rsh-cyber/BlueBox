using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly Lazy<ushort[]> Glib2Hashes = new(() =>
    {
        using var resource = typeof(LegacyArchives).Assembly.GetManifestResourceStream("BlueBox.Glib2PermutationHashes")
            ?? throw new InvalidDataException("Glib2 G2 目录变换表缺失。");
        using var source = new BinaryReader(resource);
        var result = new ushort[900];
        for (int i = 0; i < result.Length; i++) result[i] = source.ReadUInt16();
        return result;
    });

    private static ReadOnlySpan<byte> G2ByteOrders => [3, 2, 1, 0, 0, 2, 1, 3, 1, 0, 3, 2, 3, 0, 2, 1, 2, 1, 3, 0, 3, 2, 1, 0];

    private static void ReadGlib2(DirectoryReader reader)
    {
        const int headerLength = 0x5c, rowLength = 24;
        byte[] stored = reader.Read(0, headerLength), header = new byte[headerLength];
        Check(DecodeG2Bytes(stored, header, 0x8465b49b, reader.Cancellation));
        Check(At(header, "GLibArchiveData2."u8) && header[17] is (byte)'0' or (byte)'1' && header[18] == 0);
        long offset = U32(header.AsSpan(0x54));
        int size = checked((int)U32(header.AsSpan(0x58)));
        Check(offset >= headerLength && size >= 16);
        var input = reader.Read(offset, size);
        var index = new byte[size];
        for (int field = 0x44; field >= 0x14; field -= 16)
        {
            Check(DecodeG2Bytes(input, index, U32(header.AsSpan(field)), reader.Cancellation));
            (input, index) = (index, input);
        }
        index = input;
        Check(At(index, "CDBD"u8));
        int count = Count(U32(index.AsSpan(4)));
        int names = 16 + rowLength * count;
        int details = checked(16 + Signed(U32(index.AsSpan(8))));
        Check(names <= details && details <= index.Length);
        var paths = new string[count];

        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = index.AsSpan(16 + i * rowLength, rowLength);
            int start = checked(names + Signed(U32(row)));
            int parent = Signed(U32(row[8..]));
            Check(start >= names && start < details && parent >= -1 && parent < i);
            string component = CString(index.AsSpan(start, Math.Min(1024, details - start)), true);
            string name = CatalogArchives.SafeName(parent == -1 ? component : paths[parent] + "/" + component);
            paths[i] = name;
            if (U32(row[12..]) != 0x100) continue;

            int infoAt = checked(details + Signed(U32(row[16..])));
            Check(infoAt >= details && infoAt <= index.Length - 68);
            var fields = index.AsSpan(infoAt, 68);
            long length = U32(fields[8..]), position = U32(fields[12..]);
            Check(position >= headerLength && (position + length <= offset || position >= offset + size));
            var key = new byte[16];
            for (int slot = 0; slot < 4; slot++)
                fields.Slice(16 * (slot + 1), 4).CopyTo(key.AsSpan(4 * slot));
            reader.Add(name, position, length, Storage.Glib2Entry, mask: key);
        }
    }

    private static byte[] RestoreGlib2Entry(byte[] stored, byte[] keys, CancellationToken token)
    {
        const int blockSize = 0x20000;
        byte[] output = new byte[stored.Length];
        for (int position = 0, block = 0; position < stored.Length; position += blockSize, block++)
        {
            token.ThrowIfCancellationRequested();
            int bytes = Math.Min(blockSize, stored.Length - position);
            var input = stored.AsSpan(position, bytes);
            var target = output.AsSpan(position, bytes);
            if (!DecodeG2Bytes(input, target, U32(keys.AsSpan((block & 3) * 4)), token)) input.CopyTo(target);
        }
        return output;
    }

    private static bool DecodeG2Bytes(ReadOnlySpan<byte> source, Span<byte> output, uint key, CancellationToken token)
    {
        ushort fingerprint = (ushort)(unchecked(key * 95) >> 13);
        int scheme = Array.IndexOf(Glib2Hashes.Value, fingerprint);
        if (scheme < 0) return false;
        int sourceOrder = scheme / 150, outputOrder = (scheme % 150) / 30;
        if (outputOrder >= sourceOrder) outputOrder++;
        int second = (scheme / 5) % 6, first = scheme % 5;
        if (first >= second) first++;
        var from = G2ByteOrders.Slice(sourceOrder * 4, 4);
        var to = G2ByteOrders.Slice(outputOrder * 4, 4);
        int full = source.Length & ~3;
        for (int i = 0; i < full; i++)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            int group = i & ~3, slot = i & 3;
            output[group + to[slot]] = G2Byte(G2Byte(source[group + from[slot]], i, first), i, second);
        }
        for (int i = full; i < source.Length; i++) output[i] = G2Byte(G2Byte(source[i], i, first), i, second);
        return true;

        static byte G2Byte(byte value, int position, int step)
        {
            int shift = position & 7;
            return (byte)(step switch
            {
                0 => value >> shift | value << (8 - shift),
                1 => value ^ position,
                2 => ~value,
                3 => ~(value - 100),
                4 => value + position,
                _ => value << 4 | value >> 4
            });
        }
    }

    private static void ReadOriginHed(DirectoryReader reader)
    {
        string path = Path.ChangeExtension(reader.PathName, ".hed");
        ProjectOrganizer.CheckPath(reader.Root, path);
        using var indexFile = File.OpenRead(path);
        Check(indexFile.Length is > 0 and <= 32 * 1024 * 1024);
        byte[] index = new byte[(int)indexFile.Length];
        indexFile.ReadExactly(index);
        var entries = new List<(string Name, long Offset)>();
        for (int cursor = 0; cursor < index.Length; )
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int width = index[cursor++];
            Check(width <= index.Length - cursor - 4 && entries.Count < 200000);
            var raw = index.AsSpan(cursor, width);
            for (int i = 0; i < raw.Length; i++) raw[i] ^= 255;
            string name = width == 0 ? reader.Stem + "#" + entries.Count.ToString("D4", CultureInfo.InvariantCulture) : CString(raw);
            cursor += width;
            long position = U32(index.AsSpan(cursor));
            cursor += 4;
            Check(position <= reader.Length && (entries.Count == 0 || position >= entries[^1].Offset));
            entries.Add((name, position));
        }

        bool mask = reader.FileName.Equals("MASK.DAT", StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < entries.Count; i++)
        {
            var (name, start) = entries[i];
            long length = (i + 1 == entries.Count ? reader.Length : entries[i + 1].Offset) - start;
            byte[] head = reader.Read(start, (int)Math.Min(17, length));
            if (head.Length >= 17 && At(head.AsSpan(13), "OggS"u8))
            {
                reader.Add(Path.ChangeExtension(name, ".ogg"), start + 13, length - 13);
                continue;
            }
            if (mask || head.Length >= 6 && head[0] <= 1 && head[1] is >= 1 and <= 3)
            {
                Check(!mask || head.Length >= 13 && head[12] is 1 or 2);
                int w = mask ? checked((int)U32(head)) : U16(head.AsSpan(2));
                int h = mask ? checked((int)U32(head.AsSpan(4))) : U16(head.AsSpan(4));
                var frame = new FrameGeometry(0, 0, w, h, 4);
                _ = frame.ByteCount;
                reader.Add(name, start, length, Storage.OriginHedPicture, key: mask ? (byte)0 : head[1], frame: frame);
                continue;
            }
            reader.Add(name, start, length);
        }
    }

    private static byte[] RestoreOriginHedPicture(byte[] input, Entry entry, CancellationToken token)
    {
        var frame = entry.Frame!;
        int cells = checked(frame.Width * frame.Height);
        byte[] pixels = new byte[frame.ByteCount];
        if (entry.Key == 0)
        {
            byte[] mask = OriginOpacity(input.AsSpan(13), cells, input[12], token);
            for (int i = 0; i < mask.Length; i++)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                pixels[4 * i] = pixels[4 * i + 1] = pixels[4 * i + 2] = mask[i];
                pixels[4 * i + 3] = 255;
            }
        }
        else
        {
            int method = entry.Key, at = 6;
            ReadOnlySpan<byte> palette = default, symbols = default;
            if (method == 3)
            {
                Check(at <= input.Length - 256);
                symbols = input.AsSpan(at, 256);
                at += 256;
            }
            else
            {
                Check(at <= input.Length - 2);
                int colors = U16(input.AsSpan(at));
                at += 2;
                Check(colors is > 0 and <= 256 && colors * 3 <= input.Length - at);
                palette = input.AsSpan(at, colors * 3);
                at += palette.Length;
            }

            Check(at <= input.Length - 4);
            int packed = checked((int)U32(input.AsSpan(at)));
            at += 4;
            Check(packed <= input.Length - at);
            var decoded = DecodeOriginWords(input.AsSpan(at, packed), method == 3 ? cells * 3 : cells, method != 1, symbols, token);
            at += packed;
            byte[]? alpha = null;
            if (input[0] != 0)
            {
                Check(at <= input.Length - 9);
                if (U32(input.AsSpan(at)) == frame.Width && U32(input.AsSpan(at + 4)) == frame.Height)
                {
                    int mode = input[at + 8];
                    bool percent = mode is not (1 or 2);
                    alpha = OriginOpacity(input.AsSpan(at + (percent ? 8 : 9)), cells, percent ? 1 : mode, token);
                    if (percent)
                        for (int i = 0; i < alpha.Length; i++) alpha[i] = (byte)(alpha[i] * 255 / 100);
                }
            }

            if (method == 3)
                for (int channel = 0; channel < 3; channel++) UnfilterOrigin(decoded.AsSpan(channel * cells, cells), frame.Width, token);

            for (int i = 0; i < cells; i++)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                int dest = i * 4;
                if (method == 3)
                {
                    pixels[dest] = decoded[i];
                    pixels[dest + 1] = decoded[cells + i];
                    pixels[dest + 2] = decoded[2 * cells + i];
                }
                else
                {
                    int color = decoded[i] * 3;
                    Check(color <= palette.Length - 3);
                    palette.Slice(color, 3).CopyTo(pixels.AsSpan(dest, 3));
                }
                pixels[dest + 3] = alpha == null ? (byte)255 : alpha[i];
            }
        }
        return PgdPng.Encode(new PgdRaster { Width = frame.Width, Height = frame.Height, Bgra = pixels }, token);
    }

    private static byte[] DecodeOriginWords(ReadOnlySpan<byte> source, int length, bool bitwise, ReadOnlySpan<byte> symbols, CancellationToken token)
    {
        const int capacity = 65536;
        var output = new byte[length];
        var dictionary = new (int Offset, int Length)[Math.Min(capacity, length)];
        var bits = new ArchiveLittleBits(source);
        int words = 0, destination = 0, position = 0, flags = 1;
        while (destination < output.Length)
        {
            token.ThrowIfCancellationRequested();
            int parent = -1;
            byte symbol;
            if (bitwise)
            {
                if (bits.Take(1) != 0)
                {
                    int indexWidth = 1 + BitOperations.Log2((uint)Math.Min(capacity - 1, Math.Max(words, 1)));
                    parent = bits.Take(indexWidth);
                }
                int width = 2;
                while (bits.Take(1) != 0) { width++; Check(width <= 8); }
                int code = 0;
                for (int i = 0; i < width; i++) code = (code << 1) | bits.Take(1);
                symbol = symbols.IsEmpty ? (byte)code : symbols[code];
            }
            else
            {
                if (flags == 1)
                {
                    Check(position < source.Length);
                    flags = 0x100 | source[position++];
                }
                if ((flags & 1) != 0)
                {
                    int width = words < 256 ? 1 : 2;
                    Check(width <= source.Length - position);
                    parent = width == 1 ? source[position] : U16(source[position..]);
                    position += width;
                }
                Check(position < source.Length);
                symbol = source[position++];
                flags >>= 1;
            }

            int start = destination;
            if (parent >= 0)
            {
                Check(parent < words);
                var word = dictionary[parent];
                Check(word.Length < output.Length - destination);
                output.AsSpan(word.Offset, word.Length).CopyTo(output.AsSpan(destination));
                destination += word.Length;
            }
            output[destination++] = symbol;
            if (words < dictionary.Length) dictionary[words++] = (start, destination - start);
        }
        return output;
    }

    private static byte[] OriginOpacity(ReadOnlySpan<byte> data, int length, int mode, CancellationToken token)
    {
        var output = new byte[length];
        if (mode == 1)
        {
            int at = 0, written = 0;
            while (written < output.Length)
            {
                token.ThrowIfCancellationRequested();
                Check(at <= data.Length - 2);
                byte color = data[at++];
                int amount = Math.Min(data[at++], output.Length - written);
                output.AsSpan(written, amount).Fill(color);
                written += amount;
            }
            return output;
        }

        Check(mode == 2 && data.Length >= 3);
        int input = 3, selectors = 1;
        int alpha = 0;
        for (int i = 0; i < output.Length; i++)
        {
            if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
            if (selectors == 1)
            {
                Check(input < data.Length);
                selectors = 0x100 | data[input++];
            }
            int symbol = selectors & 3;
            if (symbol == 0) Check(input < data.Length);
            int change = symbol == 0 ? data[input++] : data[symbol - 1];
            output[i] = (byte)(alpha -= change);
            selectors >>= 2;
        }
        return output;
    }

    private static void UnfilterOrigin(Span<byte> plane, int width, CancellationToken token)
    {
        for (int pos = 0; pos < plane.Length; pos++)
        {
            if ((pos & 16383) == 0) token.ThrowIfCancellationRequested();
            bool first = pos % width == 0;
            int left = first ? 0 : plane[pos - 1];
            int above = pos < width ? 0 : plane[pos - width];
            int corner = pos < width || first ? 0 : plane[pos - width - 1];
            int a = Math.Abs(above - corner), b = Math.Abs(left - corner), c = Math.Abs(left + above - 2 * corner);
            int value = c < a && c < b ? corner : b < a ? above : left;
            plane[pos] = (byte)(plane[pos] + value);
        }
    }
}
