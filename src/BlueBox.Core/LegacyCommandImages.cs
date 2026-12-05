using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? CommandRasterCandidate(ReadOnlySpan<byte> header, long size)
    {
        if (header.Length >= 28 && header.StartsWith("MGD "u8) &&
            U(header, 4) >= 28 && U(header, 4) <= size - 4 && I(header, 24) is >= 0 and <= 2)
            return "MGD/NSystem";
        if (header.Length >= 36 && size >= 128 && header.StartsWith("AGF\0"u8) && I(header, 4) is 1 or 2)
            return "AGF/AOI";
        if (header.Length >= 18 && header.StartsWith("ALB1"u8) && header[16..].StartsWith("PH"u8) &&
            I(header, 8) is > 0 and <= MaxBytes)
            return "ALB";
        return null;
    }

    private static (byte[] Body, string Ext) ReadNSystemMgd(ReadOnlySpan<byte> input, CancellationToken token)
    {
        int width = U(input, 12), height = U(input, 14);
        int pixelCount = PixelCount(width, height);
        var reader = new PictureCommands(input[U(input, 4)..]);
        ReadOnlySpan<byte> body = reader.Read(reader.Int32());
        switch (I(input, 24))
        {
            case 0:
                Need(body.Length == 4 * pixelCount);
                bool alpha = false;
                for (int i = 3; i < body.Length && !alpha; i += 4)
                {
                    if ((i & 0x3ffff) == 3) token.ThrowIfCancellationRequested();
                    alpha = body[i] != 0;
                }
                return Raster(width, height, body, 4, false, alpha, token);
            case 1:
                Need(I(input, 16) == 4 * pixelCount);
                var planes = new PictureCommands(body);
                var pixels = new byte[4 * pixelCount];
                ReadMgdAlpha(planes.Read(planes.Int32()), pixels, token);
                ReadMgdColor(planes.Read(planes.Int32()), pixels, token);
                Need(planes.AtEnd);
                return Encode(width, height, pixels, token);
            case 2:
                Need(WrappedPictures.HasPngHeader(body, body.Length) &&
                    BinaryPrimitives.ReadInt32BigEndian(body[16..]) == width &&
                    BinaryPrimitives.ReadInt32BigEndian(body[20..]) == height);
                return (body.ToArray(), ".png");
            default:
                throw new InvalidDataException("MGD 图像模式待核");
        }
    }

    private static void ReadMgdAlpha(ReadOnlySpan<byte> input, Span<byte> pixels, CancellationToken token)
    {
        var reader = new PictureCommands(input);
        bool alphaUsed = false;
        int destination = 3;
        while (!reader.AtEnd)
        {
            token.ThrowIfCancellationRequested();
            int command = reader.Word();
            bool repeated = (command & 0x8000) != 0;
            int count = (command & 0x7fff) + (repeated ? 1 : 0);
            Need(count <= (pixels.Length - destination + 3) / 4);
            var values = reader.Read(repeated ? 1 : count);
            alphaUsed |= values.IndexOfAnyExcept((byte)0) >= 0;
            for (int i = 0; i < count; i++, destination += 4)
                pixels[destination] = values[repeated ? 0 : i];
        }
        if (!alphaUsed)
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if ((i & 0x3ffff) == 3) token.ThrowIfCancellationRequested();
                pixels[i] = 255;
            }
    }

    private static void ReadMgdColor(ReadOnlySpan<byte> input, Span<byte> pixels, CancellationToken token)
    {
        var reader = new PictureCommands(input);
        int destination = 0, commands = 0;
        while (!reader.AtEnd)
        {
            if ((commands++ & 0x3ff) == 0) token.ThrowIfCancellationRequested();
            int command = reader.Byte(), op = command >> 6;
            int count = (command & 0x3f) + (op == 1 ? 1 : 0);
            Need(count <= (pixels.Length - destination) / 4);
            switch (op)
            {
                case 0:
                    for (int i = 0; i < count; i++, destination += 4)
                        reader.Read(3).CopyTo(pixels[destination..]);
                    break;
                case 1:
                    var color = reader.Read(3);
                    for (int i = 0; i < count; i++, destination += 4)
                        color.CopyTo(pixels[destination..]);
                    break;
                case 2:
                    Need(destination >= 4);
                    for (int i = 0; i < count; i++, destination += 4)
                    {
                        int delta = reader.Word();
                        for (int channel = 0; channel < 3; channel++)
                        {
                            int code = (delta >> (5 * channel)) & 31;
                            int change = (delta & 0x8000) != 0 ? code :
                                ((code & 16) != 0 ? -(code & 15) : code);
                            pixels[destination + channel] = (byte)(pixels[destination + channel - 4] + change);
                        }
                    }
                    break;
                default:
                    throw new InvalidDataException("MGD 颜色指令待核");
            }
        }
    }

    private static (byte[] Body, string Ext) ReadAoiAgf(ReadOnlySpan<byte> input, CancellationToken token)
    {
        int version = I(input, 4), width = I(input, 28), height = I(input, 32);
        int pixelCount = PixelCount(width, height);
        int offset = I(input, version == 1 ? 12 : 16);
        Need(offset >= (version == 1 ? 36 : 0x70) && offset <= input.Length - 4);
        if (version == 2 && (I(input, 0x54) & 0x10) != 0 && I(input, 0x6c) != 0)
            throw new InvalidDataException("AGF 图像需要底图，组合方式待核");

        var source = new PictureCommands(input[offset..]);
        var pixels = new byte[4 * pixelCount];
        int destination = 0, commands = 0;
        while (destination < pixels.Length)
        {
            if ((commands++ & 0x3ff) == 0) token.ThrowIfCancellationRequested();
            uint word = (uint)source.Int32();
            int op = (int)(word & 255), argument = (int)(word >> 8);
            int count = op switch {
                1 or 2 => argument,
                3 => (argument >> 8) * (argument & 255),
                4 => argument >> 12,
                5 => (argument >> 8) & 255,
                _ => 0
            };
            Need((count > 0 || op is 1 or 5) && count <= (pixels.Length - destination) / 4);
            Span<byte> target = pixels.AsSpan(destination, count * 4);
            switch (op)
            {
                case 1:
                    source.Read(target.Length).CopyTo(target);
                    break;
                case 2:
                case 3:
                    int groupBytes = op == 2 ? 4 : (argument >> 8) * 4;
                    var group = source.Read(groupBytes);
                    group.CopyTo(target);
                    for (int at = groupBytes; at < target.Length;)
                    {
                        token.ThrowIfCancellationRequested();
                        int bytes = Math.Min(at, target.Length - at);
                        target[..bytes].CopyTo(target[at..]);
                        at += bytes;
                    }
                    break;
                case 4:
                    int distance = (argument & 0xfff) * 4;
                    Need(distance > 0 && distance <= destination);
                    for (int at = 0; at < target.Length; at++)
                    {
                        if ((at & 0x3ffff) == 0) token.ThrowIfCancellationRequested();
                        target[at] = pixels[destination - distance + at];
                    }
                    break;
                case 5:
                    source.Read((count - count / 4) * 4);
                    break;
            }
            destination += target.Length;
        }
        return Encode(width, height, pixels, token);
    }

    private static (byte[] Body, string Ext) ReadSlgAlb(ReadOnlySpan<byte> input, CancellationToken token)
    {
        var reader = new PictureCommands(input[16..]);
        int size = I(input, 8);
        Need(size is > 0 and <= MaxBytes);
        var image = new byte[size];
        Span<byte> first = stackalloc byte[256];
        Span<byte> second = stackalloc byte[256];
        Span<byte> pending = stackalloc byte[256];
        int written = 0;
        while (!reader.AtEnd)
        {
            token.ThrowIfCancellationRequested();
            Need(reader.Read(2).SequenceEqual("PH"u8));
            reader.Word(); // The dictionary can be read to its fixed symbol count.
            int codes = reader.Word();
            bool compressed = reader.Byte() != 0;
            int marker = reader.Byte();
            for (int symbol = 0; symbol < first.Length;)
            {
                int code = reader.Byte();
                if (compressed && code == marker)
                {
                    int run = reader.Byte();
                    Need(run > 0 && run <= first.Length - symbol);
                    for (int end = symbol + run; symbol < end; symbol++)
                        first[symbol] = (byte)symbol;
                }
                else
                {
                    first[symbol] = (byte)code;
                    second[symbol++] = (byte)reader.Byte();
                }
            }
            foreach (byte code in reader.Read(codes))
            {
                int count = 0, symbol = code;
                for (;;)
                {
                    if (first[symbol] != symbol)
                    {
                        Need(count < pending.Length);
                        pending[count++] = second[symbol];
                        symbol = first[symbol];
                        continue;
                    }
                    Need(written < image.Length);
                    if ((written & 0xffff) == 0) token.ThrowIfCancellationRequested();
                    image[written++] = (byte)symbol;
                    if (count == 0) break;
                    symbol = pending[--count];
                }
            }
        }
        Need(written == image.Length);
        if (image.AsSpan().StartsWith("DDS "u8)) return DdsTexture(image, token);
        if (WrappedPictures.HasPngHeader(image, image.Length)) return (image, ".png");
        Need(image.Length >= 3 && image[0] == 255 && image[1] == 216 && image[2] == 255);
        return (image, ".jpg");
    }

    private ref struct PictureCommands(ReadOnlySpan<byte> input)
    {
        private ReadOnlySpan<byte> _remaining = input;
        internal int Remaining => _remaining.Length;
        internal bool AtEnd => _remaining.IsEmpty;
        internal int Byte() => Read(1)[0];
        internal int Word() => U(Read(2), 0);
        internal int Int32() => I(Read(4), 0);
        internal ReadOnlySpan<byte> Read(int count)
        {
            Need(count >= 0 && count <= _remaining.Length);
            var result = _remaining[..count];
            _remaining = _remaining[count..];
            return result;
        }
    }
}
