using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? PositionedRasterCandidate(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith("AKB "u8) || header.StartsWith("AKB+"u8)) return "AKB";
        if (header.StartsWith("CLS_TEXFILE"u8)) return "CLS";
        if (header.Length >= 16 && header.StartsWith("EP\x01"u8) && header[3] is 1 or 2 && header[4] <= 4)
            return "EPA";
        return null;
    }

    internal static (byte[] Body, string Ext) ReadSilkyAkb(
        ReadOnlySpan<byte> input, CancellationToken token, out int x, out int y)
    {
        Need(input.Length >= 32);
        if (input.StartsWith("AKB+"u8))
            throw new InvalidDataException("AKB 差分的底图关系待核");
        int width = U(input, 4), height = U(input, 6), count = PixelCount(width, height);
        int flags = I(input, 8), channels = (flags & 0x40000000) != 0 ? 3 : 4;
        x = I(input, 16);
        y = I(input, 20);
        int right = I(input, 24), bottom = I(input, 28);
        Need(x >= 0 && y >= 0 && right >= x && bottom >= y && right <= width && bottom <= height);
        int copyWidth = right - x, copyHeight = bottom - y;
        var canvas = new byte[count * channels];
        var background = input.Slice(12, channels);
        for (int at = 0; at < canvas.Length; at += channels)
        {
            if ((at / channels & 0xffff) == 0) token.ThrowIfCancellationRequested();
            background.CopyTo(canvas.AsSpan(at));
        }
        if (copyWidth != 0 && copyHeight != 0)
        {
            int stride = copyWidth * channels;
            var payload = LegacyCompression.Lzss(input[32..], token, stride * copyHeight, budget: MaxBytes);
            int pitch = width * channels;
            for (int row = 0; row < copyHeight; row++)
            {
                token.ThrowIfCancellationRequested();
                int at = (y + row) * pitch + x * channels;
                var output = canvas.AsSpan(at, stride);
                payload.AsSpan((copyHeight - 1 - row) * stride, stride).CopyTo(output);
                if (row == 0)
                    for (int i = channels; i < stride; i++)
                        output[i] += output[i - channels];
                else
                    for (int i = 0; i < stride; i++)
                        output[i] += canvas[at + i - pitch];
            }
        }
        return Raster(width, height, canvas, channels, false, flags < 0, token);
    }

    internal static (byte[] Body, string Ext) ReadPajamasEpa(
        ReadOnlySpan<byte> input, CancellationToken token, out int x, out int y)
    {
        Need(input.Length >= 16 && input[3] is 1 or 2 && input[4] <= 4);
        bool positioned = input[3] == 2;
        int start = positioned ? 24 : 16;
        Need(input.Length >= start);
        x = positioned ? I(input, 16) : 0;
        y = positioned ? I(input, 20) : 0;
        int width = I(input, 8), height = I(input, 12), count = PixelCount(width, height);
        int kind = input[4];
        int channels = kind switch { 1 => 3, 2 => 4, 3 => 2, _ => 1 };
        var source = new PictureCommands(input[start..]);
        var palette = channels == 1 ? source.Read(768) : default;
        var data = new byte[count * channels];
        ReadEpaCommands(ref source, data, width, token);
        if (channels == 1)
        {
            var alpha = kind == 4 ? new byte[count] : [];
            if (alpha.Length != 0) ReadEpaCommands(ref source, alpha, width, token);
            return PositionedPalette(width, height, data, palette, 3, alpha, token);
        }
        if (channels == 2)
        {
            var words = new byte[data.Length];
            for (int i = 0; i < count; i++)
            {
                if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                int a = data[i], b = data[count + i];
                words[2 * i] = (byte)((b & 3) | ((a & 7) << 2) | ((b & 0x1c) << 3));
                words[2 * i + 1] = (byte)((a & 0xc0) | ((b & 0xe0) >> 2) | ((a >> 3) & 7));
            }
            return Rgb16(width, height, words, false, token);
        }
        var bgra = new byte[4 * count];
        for (int i = 0; i < count; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            bgra[i * 4] = data[i];
            bgra[i * 4 + 1] = data[count + i];
            bgra[i * 4 + 2] = data[2 * count + i];
            bgra[i * 4 + 3] = channels == 4 ? data[3 * count + i] : (byte)255;
        }
        return Encode(width, height, bgra, token);
    }

    private static void ReadEpaCommands(ref PictureCommands source, Span<byte> output, int width, CancellationToken token)
    {
        ReadOnlySpan<int> distance = [0, 1, width, width + 1, 2, width - 1, 2 * width, 3,
            2 * width + 2, width + 2, 2 * width + 1, 2 * width - 1, 2 * width - 2, width - 2, 3 * width, 4];
        int at = 0, commands = 0;
        while (at < output.Length)
        {
            if ((commands++ & 0x3ff) == 0) token.ThrowIfCancellationRequested();
            int flag = source.Byte(), kind = flag >> 4;
            if (kind == 0)
            {
                int bytes = Math.Min(flag, output.Length - at);
                source.Read(bytes).CopyTo(output[at..]);
                at += bytes;
                continue;
            }
            int length = flag & 7;
            if ((flag & 8) != 0) length = (length << 8) | source.Byte();
            int backwards = distance[kind];
            Need(length == 0 || backwards > 0 && backwards <= at && length <= output.Length - at);
            for (int i = 0; i < length; i++, at++)
                output[at] = output[at - backwards];
        }
    }

    internal static (byte[] Body, string Ext) ReadLambdaCls(
        ReadOnlySpan<byte> input, CancellationToken token, out int x, out int y)
    {
        Need(input.Length >= 24);
        int index = I(input, 20);
        Need(index >= 24 && index <= input.Length - 4);
        int frameAt = I(input, index);
        Need(frameAt >= 24 && frameAt <= input.Length - 0x70);
        var frame = input[frameAt..];
        Need(U(frame, 4) == 1 && frame[0x31] is 2 or 4 or 5);
        int width = I(frame, 0x1c), height = I(frame, 0x20), count = PixelCount(width, height);
        x = I(frame, 0x24);
        y = I(frame, 0x28);
        int channels = frame[0x31] - 1;
        bool compressed = frame[0x30] != 0;
        if (channels != 1 && !compressed)
            return Raster(width, height, ReadClsSegment(frame, 0x48, 0x58), channels, false, channels == 4, token);

        var plane = new byte[count];
        if (channels == 1)
        {
            var palette = ReadClsSegment(frame, 0x68, 0x6c);
            ReadClsPlane(ReadClsSegment(frame, 0x48, 0x58), plane, width, height, compressed, token);
            return PositionedPalette(width, height, plane, palette, 4, [], token);
        }
        var pixels = new byte[4 * count];
        for (int c = 0; c < channels; c++)
        {
            ReadClsPlane(ReadClsSegment(frame, 0x48 + 4*c, 0x58 + 4*c), plane, width, height, true, token);
            int channel = c < 3 ? 2 - c : c;
            for (int i = 0; i < count; i++)
            {
                if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                pixels[i*4 + channel] = plane[i];
                if (channels == 3 && channel == 0) pixels[i*4 + 3] = 255;
            }
        }
        return Encode(width, height, pixels, token);
    }

    private static ReadOnlySpan<byte> ReadClsSegment(ReadOnlySpan<byte> frame, int offsetField, int lengthField)
    {
        int offset = I(frame, offsetField), length = I(frame, lengthField);
        Need(offset >= 0x70 && length >= 0 && offset <= frame.Length - length);
        return frame.Slice(offset, length);
    }

    private static void ReadClsPlane(ReadOnlySpan<byte> payload, Span<byte> plane, int width, int height,
        bool compressed, CancellationToken token)
    {
        plane.Clear();
        int method = 0;
        if (compressed)
        {
            Need(payload.Length >= 2);
            method = BinaryPrimitives.ReadUInt16BigEndian(payload);
            payload = payload[2..];
        }
        if (method == 0)
        {
            int rowWidth = payload.Length / height;
            Need(rowWidth <= width && rowWidth * height == payload.Length);
            for (int row = 0; row < height; row++)
            {
                token.ThrowIfCancellationRequested();
                payload.Slice(row * rowWidth, rowWidth).CopyTo(plane[(row * width)..]);
            }
            return;
        }
        Need(method == 1);
        int rows = 0, bytes = payload.Length;
        while (bytes > 0)
        {
            token.ThrowIfCancellationRequested();
            Need(rows < height && rows * 2 <= payload.Length - 2);
            bytes -= 2 + BinaryPrimitives.ReadUInt16BigEndian(payload[(2 * rows++)..]);
        }
        Need(bytes == 0);
        int sourceAt = 2 * rows;
        for (int row = 0; row < rows; row++)
        {
            token.ThrowIfCancellationRequested();
            int length = BinaryPrimitives.ReadUInt16BigEndian(payload[(2 * row)..]);
            var encoded = new PictureCommands(payload.Slice(sourceAt, length));
            sourceAt += length;
            Span<byte> destination = plane.Slice(row * width, width);
            while (!encoded.AtEnd)
            {
                int marker = encoded.Byte();
                int run = marker <= 128 ? marker + 1 : 257 - marker;
                Need(run <= destination.Length);
                if (marker <= 128) encoded.Read(run).CopyTo(destination);
                else destination[..run].Fill((byte)encoded.Byte());
                destination = destination[run..];
            }
        }
    }

    private static (byte[] Body, string Ext) PositionedPalette(int width, int height,
        ReadOnlySpan<byte> indices, ReadOnlySpan<byte> palette, int stride, ReadOnlySpan<byte> alpha, CancellationToken token)
    {
        Need(palette.Length >= stride && palette.Length % stride == 0 && palette.Length <= stride * 256);
        var pixels = new byte[indices.Length * 4];
        for (int i = 0; i < indices.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            int paletteAt = indices[i] * stride;
            Need(paletteAt <= palette.Length - stride);
            palette.Slice(paletteAt, 3).CopyTo(pixels.AsSpan(i * 4));
            pixels[i * 4 + 3] = !alpha.IsEmpty ? alpha[i] : stride == 4 ? palette[paletteAt + 3] : (byte)255;
        }
        return Encode(width, height, pixels, token);
    }
}
