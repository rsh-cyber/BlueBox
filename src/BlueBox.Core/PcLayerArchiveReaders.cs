using System.Buffers.Binary;
using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static bool UsesFirstFrameCanvas(ReadOnlySpan<byte> header) => header.Length >= 42 &&
        (U32(header[14..]) != U32(header[30..]) || U32(header[18..]) != U32(header[34..]));

    private static void ReadFirstFramePl10(DirectoryReader reader)
    {
        int count = Count(reader.Word(4));
        var frame = ReadFrameGeometry(reader, 22, 0);
        long position = 42;
        int length = frame.ByteCount;
        if (count > 1)
        {
            long width = (long)frame.X + frame.Width, height = (long)frame.Y + frame.Height;
            Check(width > 0 && height > 0 && width <= int.MaxValue && height <= int.MaxValue &&
                width * height == (long)frame.Width * frame.Height);
        }
        reader.Add(reader.Stem + "#00", position, length, Storage.RasterFrame, frame: frame);
        position += length;
        for (int i = 1; i < count; i++)
        {
            int step = reader.Byte(position);
            long stored = reader.Dword(position + 1);
            position += 5;
            Check(step > 0 && step <= length && stored > 0);
            string name = reader.Stem + "#" + i.ToString("D2", CultureInfo.InvariantCulture);
            reader.Add(name, position, stored, Storage.RasterFrame, frame: frame with { Packing = step });
            position += stored;
        }
    }

    private static void ReadPaletteChr(DirectoryReader reader)
    {
        long index = reader.Dword(4);
        Check(index >= 33 && index <= reader.Length - 4);
        int baseLength = checked((int)(index - 8));
        var canvas = ChrPngGeometry(reader, 8, baseLength, 0, 0);
        reader.Add(reader.Stem + "#0.png", 8, baseLength, Storage.PaletteChrFrame, frame: canvas);
        int overlays = Count((long)reader.Dword(index) + 1) - 1;
        index += 4;
        for (int i = 0; i < overlays; i++)
        {
            int count = reader.Byte(index++);
            byte[] fields = reader.Read(index, count + 4);
            long stored = U32(fields.AsSpan(count));
            index += fields.Length;
            Check(stored <= reader.Length - index);
            if (stored > 8)
            {
                Check(count > 0);
                string label = CString(fields.AsSpan(0, count));
                var geometry = reader.Read(index, 4);
                int x = BinaryPrimitives.ReadInt16LittleEndian(geometry);
                int y = BinaryPrimitives.ReadInt16LittleEndian(geometry.AsSpan(2));
                var overlay = ChrPngGeometry(reader, index + 8, stored - 8, x, y);
                reader.Add(reader.Stem + "#" + label + ".png", index + 8, stored - 8, Storage.PaletteChrFrame, frame: overlay);
                reader.Add(reader.Stem + "#blend#" + label + ".png", index + 8, stored - 8, Storage.PaletteChrBlend,
                    expanded: baseLength, channels: x, bits: y, frame: canvas);
            }
            index += stored;
        }
    }

    private static FrameGeometry ChrPngGeometry(DirectoryReader reader, long offset, long length, int x, int y)
    {
        Check(length is >= 25 and <= LegacyCompression.MaxOutput);
        byte[] h = reader.Read(offset, 25);
        Check(BinaryPrimitives.ReadUInt32BigEndian(h) == 13 && At(h.AsSpan(4), "IHDR"u8));
        var frame = new FrameGeometry(x, y, BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(8)),
            BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(12)), 4);
        _ = frame.ByteCount;
        return frame;
    }

    private static byte[] RestoreChrPng(byte[] fragment, int x, int y)
    {
        bool hasPosition = x != 0 || y != 0;
        const int ihdrLength = 25, offsetLength = 21;
        var output = new byte[8 + fragment.Length + (hasPosition ? offsetLength : 0) + 12];
        new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(output, 0);
        if (hasPosition)
        {
            fragment.AsSpan(0, ihdrLength).CopyTo(output.AsSpan(8));
            var chunk = output.AsSpan(8 + ihdrLength, offsetLength);
            BinaryPrimitives.WriteUInt32BigEndian(chunk, 9);
            "oFFs"u8.CopyTo(chunk[4..]);
            BinaryPrimitives.WriteInt32BigEndian(chunk[8..], x);
            BinaryPrimitives.WriteInt32BigEndian(chunk[12..], y);
            BinaryPrimitives.WriteUInt32BigEndian(chunk[17..], CatalogArchives.Crc32(chunk.Slice(4, 13).ToArray()));
            fragment.AsSpan(ihdrLength).CopyTo(output.AsSpan(8 + ihdrLength + chunk.Length));
        }
        else fragment.CopyTo(output, 8);
        Convert.FromHexString("0000000049454E44AE426082").CopyTo(output, output.Length - 12);
        return output;
    }

    private static byte[] RestoreChrBlend(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        var canvas = WrappedPictures.DecodePngPixels(RestoreChrPng(reader.Read(8, entry.Expanded, LegacyCompression.MaxOutput), 0, 0), token);
        var overlay = WrappedPictures.DecodePngPixels(RestoreChrPng(
            reader.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput), 0, 0), token);
        var pixels = canvas.Bgra;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            byte alpha = pixels[i + 3];
            for (int channel = 0; channel < 3; channel++) pixels[i + channel] = (byte)Scale(pixels[i + channel], alpha);
        }

        int destX = entry.Channels, destY = entry.Bits;
        int fromX = Math.Max(0, -destX), untilX = Math.Min(overlay.Width, canvas.Width - destX);
        int fromY = Math.Max(0, -destY), untilY = Math.Min(overlay.Height, canvas.Height - destY);
        for (int y = fromY; y < untilY; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = fromX; x < untilX; x++)
            {
                int from = (x + y * overlay.Width) * 4;
                int to = ((destX + x) + (destY + y) * canvas.Width) * 4;
                int alpha = overlay.Bgra[from + 3], backdrop = 255 - alpha;
                for (int channel = 0; channel < 3; channel++)
                    pixels[to + channel] = (byte)(Scale(overlay.Bgra[from + channel], alpha) + Scale(pixels[to + channel], backdrop));
                pixels[to + 3] = (byte)(alpha + Scale(pixels[to + 3], backdrop));
            }
        }

        for (int i = 0; i < pixels.Length; i += 4)
        {
            if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
            int alpha = pixels[i + 3];
            if (alpha is 0 or 255) continue;
            for (int channel = 0; channel < 3; channel++)
                pixels[i + channel] = (byte)Math.Min(255, (255 * pixels[i + channel] + alpha / 2) / alpha);
        }
        return PgdPng.Encode(canvas, token);
    }

    private static int Scale(int value, int alpha) => (value * alpha + 127) / 255;

    private static void ReadParsleyCgOne(DirectoryReader reader)
    {
        int count = Count(reader.Dword(0));
        var labels = new List<(string Name, long Offset)>(count);
        long cursor = 4, first = reader.Length;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var text = reader.Read(cursor, (int)Math.Min(513, first - cursor));
            int nameBytes = text.AsSpan().IndexOf((byte)0);
            Check(nameBytes > 0);
            string name = Japanese.GetString(text, 0, nameBytes);
            Check(name.Length <= 256 && !string.IsNullOrWhiteSpace(name));
            cursor += nameBytes + 1;
            long offset = reader.Dword(cursor);
            cursor += 4;
            Check(offset >= cursor && offset < reader.Length && (i == 0 || offset > labels[^1].Offset));
            labels.Add((name, offset));
            first = Math.Min(first, offset);
        }

        bool packed = reader.FileName.StartsWith("UCG", StringComparison.OrdinalIgnoreCase);
        bool pictures = packed || reader.FileName == "CG";
        Check(pictures || cursor == first);
        byte[]? palette = null;
        if (pictures && !packed)
        {
            int defaultIndex = labels.FindIndex(item => item.Name.Equals("Palette", StringComparison.OrdinalIgnoreCase));
            if (defaultIndex >= 0)
            {
                long offset = labels[defaultIndex].Offset;
                long end = defaultIndex + 1 == count ? reader.Length : labels[defaultIndex + 1].Offset;
                if (end - offset >= 777 && reader.Byte(offset + 8) == 1) palette = reader.Read(offset + 9, 768);
            }
        }

        bool anyPicture = false;
        for (int i = 0; i < count; i++)
        {
            var (name, offset) = labels[i];
            long end = i + 1 < count ? labels[i + 1].Offset : reader.Length;
            long length = end - offset;
            if (pictures && length >= 9)
            {
                byte[] intro = reader.Read(offset, 9);
                long width = U32(intro), height = U32(intro.AsSpan(4));
                if (intro[8] <= 1 && width > 0 && width <= 32768 && height > 0 && height <= 32768 &&
                    width * height <= PgdDecoder.MaxPixels)
                {
                    long required = packed ? 17 : (intro[8] == 0 ? 9 : 0x20909) + width * height;
                    Check(length >= required);
                    var frame = new FrameGeometry(0, 0, (int)width, (int)height, 4);
                    reader.Add(name, offset, length, Storage.ParsleyCgPicture, key: packed ? (byte)1 : (byte)0, mask: palette, frame: frame);
                    anyPicture = true;
                    continue;
                }
            }
            reader.Add(name, offset, length);
        }
        Check(!pictures || anyPicture);
    }

    private static byte[] RestoreParsleyCg(byte[] data, Entry entry, CancellationToken token)
    {
        var frame = entry.Frame!;
        int count = checked(frame.Width * frame.Height);
        var pixels = new byte[frame.ByteCount];
        if (entry.Key != 0)
        {
            byte[] packed = LegacyCompression.Lzss(data.AsSpan(16), token, count * 2, stopAtExpected: true);
            for (int i = 0; i < count; i++)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                int rgb = U16(packed.AsSpan(2 * i));
                pixels[4 * i] = Expand5(rgb & 31);
                int green = rgb >> 5 & 63;
                pixels[4 * i + 1] = (byte)(green << 2 | green >> 4);
                pixels[4 * i + 2] = Expand5(rgb >> 11);
                pixels[4 * i + 3] = 255;
            }
        }
        else
        {
            bool embedded = data[8] == 1;
            ReadOnlySpan<byte> colors = embedded ? data.AsSpan(9, 768) : entry.Buffer;
            var indices = data.AsSpan(embedded ? 0x20909 : 9, count);
            for (int i = 0; i < indices.Length; i++)
            {
                if ((i & 16383) == 0) token.ThrowIfCancellationRequested();
                byte index = indices[i];
                int offset = index * 3;
                for (int channel = 0; channel < 3; channel++)
                    pixels[4 * i + channel] = colors.IsEmpty ? index : colors[offset + 2 - channel];
                pixels[4 * i + 3] = 255;
            }
        }
        return PgdPng.Encode(new PgdRaster { Width = frame.Width, Height = frame.Height, Bgra = pixels }, token);

        static byte Expand5(int value) => (byte)(value << 3 | value >> 2);
    }
}
