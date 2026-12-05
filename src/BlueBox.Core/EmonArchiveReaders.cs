using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadEmonArchive(DirectoryReader reader)
    {
        const int keyLength = 40, rowLength = 96;
        int count = Count(reader.Dword(reader.Length - 4));
        long indexStart = reader.Length - 4 - rowLength * (long)count;
        long dataEnd = indexStart - keyLength;
        Check(dataEnd >= 8);
        byte[] routine = reader.Read(dataEnd, keyLength);
        byte[] entries = reader.Read(indexStart, count * rowLength);
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = entries.AsSpan(i * rowLength, rowLength);
            RestoreEmonWords(row, routine);
            string name = CString(row[..64]);
            uint type = U32(row[72..]);
            long length = U32(row[76..]), position = U32(row[84..]);
            Check(position >= 8 && position <= dataEnd && length <= dataEnd - position);
            if (type is 3 or 4)
            {
                int window = U16(row[64..]), init = U16(row[66..]);
                Check(window == 0 || window >= 32 && BitOperations.IsPow2(window));
                if (window != 0) init = (window - (init % window)) % window;
                if (type == 3)
                {
                    Check(position <= dataEnd - 12);
                    var header = reader.Read(position, 12);
                    RestoreEmonWords(header, routine);
                    int expanded = window == 0 ? 0 : checked((int)U32(row[80..]));
                    int second = Signed(U32(header.AsSpan(4)));
                    long extra = window != 0 && second > 0 && second < expanded ? U32(header) : 0;
                    Check(expanded <= LegacyCompression.MaxOutput && 12 + length + extra <= dataEnd - position);
                    reader.Add(name, position, 12 + extra + length, Storage.EmonScript, expanded,
                        channels: window, bits: init, mask: routine, role: "script");
                }
                else
                {
                    Check(position <= dataEnd - 32);
                    var header = reader.Read(position, 32);
                    RestoreEmonWords(header, routine);
                    int depth = header[0], colors = U16(header.AsSpan(6)), stride = Signed(U32(header.AsSpan(8)));
                    var frame = new FrameGeometry(Signed(U32(header.AsSpan(12))), Signed(U32(header.AsSpan(16))),
                        U16(header.AsSpan(2)), U16(header.AsSpan(4)), 4);
                    _ = frame.ByteCount;
                    int bytesPerPixel = depth >= 24 ? depth / 8 : 1;
                    Check(depth is 7 or 8 or 24 or 32 && colors <= 256 && stride >= frame.Width * bytesPerPixel &&
                        stride * (long)frame.Height <= LegacyCompression.MaxOutput);
                    int paletteSize = colors == 0 ? 0 : Math.Max(colors, 3) * 4;
                    long bodySize = length + (depth == 7 ? 0 : paletteSize);
                    Check(bodySize <= dataEnd - position - 32 && bodySize >= paletteSize);
                    var parameters = new byte[6];
                    BinaryPrimitives.WriteUInt16LittleEndian(parameters, (ushort)window);
                    BinaryPrimitives.WriteUInt16LittleEndian(parameters.AsSpan(2), (ushort)init);
                    BinaryPrimitives.WriteUInt16LittleEndian(parameters.AsSpan(4), (ushort)paletteSize);
                    reader.Add(name, position + 32, bodySize, Storage.EmonBitmap, channels: stride, bits: depth,
                        mask: parameters, frame: frame);
                }
            }
            else if (type == 5 && length > 4)
                reader.Add(name, position, length, Storage.EmonHeader, mask: routine);
            else reader.Add(name, position, length);
        }
    }

    private static void RestoreEmonWords(Span<byte> data, ReadOnlySpan<byte> routine)
    {
        for (int step = 7; step >= 0; step--)
        {
            uint key = U32(routine[(8 + 4 * step)..]);
            int method = routine[step];
            if (method == 8)
            {
                var reordered = new byte[data.Length];
                int position = 0;
                int stride = (int)(key % (uint)data.Length);
                foreach (byte value in data)
                {
                    position += stride;
                    if (position >= reordered.Length) position -= reordered.Length;
                    reordered[position] = value;
                }
                reordered.AsSpan().CopyTo(data);
            }
            else if (method is 1 or 2 or 4)
            {
                for (int i = 0; i <= data.Length - 4; i += 4)
                {
                    var bytes = data[i..];
                    uint word = U32(bytes);
                    uint value = method == 4 ? ScatterEmonWord(word, (int)(key & 31)) : word ^ key;
                    if (method == 2) key = word;
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
                }
            }
        }
    }

    private static uint ScatterEmonWord(uint word, int stride)
    {
        uint output = 0;
        for (int bit = 0, target = stride; bit < 32; bit++, target += stride)
            output |= ((word >> bit) & 1) << target;
        return output;
    }

    private static byte[] RestoreEmonHeader(byte[] data, Entry entry)
    {
        RestoreEmonWords(data.AsSpan(0, 4), entry.Buffer!);
        return data;
    }

    private static byte[] RestoreEmonScript(byte[] data, Entry entry, CancellationToken token)
    {
        RestoreEmonWords(data.AsSpan(0, 12), entry.Buffer!);
        int window = entry.Channels;
        if (window == 0) return data;
        int tail = Signed(U32(data.AsSpan(4)));
        if (tail > 0 && tail < entry.Expanded)
        {
            int stored = checked((int)U32(data));
            Check(stored <= data.Length - 12);
            var first = LegacyCompression.Lzss(data.AsSpan(12 + stored), token, entry.Expanded - tail,
                ringStart: entry.Bits, windowSize: window, stopAtExpected: true);
            var second = LegacyCompression.Lzss(data.AsSpan(12, stored), token, tail,
                ringStart: entry.Bits, windowSize: window, stopAtExpected: true);
            var joined = new byte[entry.Expanded];
            first.CopyTo(joined, 0);
            second.CopyTo(joined, first.Length);
            return joined;
        }
        return LegacyCompression.Lzss(data.AsSpan(12), token, entry.Expanded == 0 ? null : entry.Expanded,
            ringStart: entry.Bits, windowSize: window);
    }

    private static byte[] RestoreEmonBitmap(byte[] data, Entry entry, CancellationToken token)
    {
        var frame = entry.Frame!;
        int stride = entry.Channels, depth = entry.Bits, length = stride * frame.Height;
        byte[] parameters = entry.Buffer!;
        int window = U16(parameters), init = U16(parameters.AsSpan(2)), palette = U16(parameters.AsSpan(4));
        ReadOnlySpan<byte> packed = data.AsSpan(palette);
        Check(window != 0 || packed.Length >= length);
        ReadOnlySpan<byte> input = window == 0 ? packed : LegacyCompression.Lzss(packed, token, length,
            ringStart: init, windowSize: window, stopAtExpected: true);
        var output = new byte[frame.ByteCount];
        for (int line = 0; line < frame.Height; line++)
        {
            token.ThrowIfCancellationRequested();
            var row = input.Slice((depth == 7 ? line : frame.Height - 1 - line) * stride, stride);
            for (int x = 0; x < frame.Width; x++)
            {
                int position = (line * frame.Width + x) * 4;
                if (depth is 24 or 32)
                    row.Slice(x * (depth / 8), 3).CopyTo(output.AsSpan(position, 3));
                else if (depth == 8 && palette != 0)
                {
                    int color = row[x] * 4;
                    Check(color <= palette - 4);
                    output[position] = data[color + 2];
                    output[position + 1] = data[color + 1];
                    output[position + 2] = data[color];
                }
                else output.AsSpan(position, 3).Fill(row[x]);
                output[position + 3] = 255;
            }
        }
        return PgdPng.Encode(new PgdRaster { Width = frame.Width, Height = frame.Height, Bgra = output }, token);
    }
}
