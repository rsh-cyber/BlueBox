using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record EriFrameSection(long Offset, int Length, bool Delta);
    private sealed record EriMetadata(int Count, FrameGeometry Geometry, int Degree, int Entropy, bool TopDown, string? Reference);
    private sealed record EriNativeImage(FrameGeometry Geometry, int Stride, byte[] Pixels, byte[]? Palette);
    private const int EriGamma = -1;
    private const int EriHuffman = -4;
    private const int EriRgba = 0x04000001;

    internal static bool HasEriFrameHeader(ReadOnlySpan<byte> header) =>
        header.Length >= 64 && At(header, "Enti"u8) &&
        U32(header[8..]) is 0x03000100 or 0x02000100 &&
        (At(header[16..], "Entis Rasterized Image"u8) || At(header[16..], "Moving Entis Image"u8));

    internal static bool HasEriImageHeader(ReadOnlySpan<byte> header) =>
        header.Length >= 64 && (At(header, "Enti"u8) || At(header, "VIST\x1a"u8)) &&
        U32(header[8..]) is 0x03000100 or 0x02000100 &&
        (At(header[16..], "Entis Rasterized Image"u8) || At(header[16..], "Moving Entis Image"u8) ||
         At(header[16..], "EMSAC-Image"u8));

    private static void ReadEriFrames(DirectoryReader reader, bool embedded = false)
    {
        var metadata = ReadEriFrameHeader(reader, embedded, out int size);
        Check(metadata.Count > 0);
        var frames = new List<EriFrameSection>();
        byte[]? palette = null;
        long position = 80L + size;
        while (position < reader.Length && (embedded || frames.Count < metadata.Count))
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var section = reader.Read(position, 16);
            position += 16;
            if (At(section, "Stream  "u8)) continue;
            int length = EriSectionSize(section);
            Check(length <= reader.Length - position);
            if (!embedded && length == 0) continue;
            if (At(section, "Palette "u8))
            {
                Check(length / 4 is > 0 and <= 256 && (!embedded || length % 4 == 0));
                var currentPalette = reader.Read(position, length);
                if (embedded && frames.Count > 0 && !currentPalette.AsSpan().SequenceEqual(palette))
                    throw new InvalidDataException("多帧 ERI 在首帧之后更换了调色板。");
                palette = currentPalette;
            }
            else if (At(section, "ImageFrm"u8) || At(section, "DiffeFrm"u8))
            {
                bool delta = At(section, "DiffeFrm"u8);
                if (embedded && delta && frames.Count == 0)
                    throw new InvalidDataException("多帧 ERI 的起始差量帧缺少基准图像。");
                if (embedded) Check(length > 0 && frames.Count < metadata.Count);
                frames.Add(new(position, length, delta));
            }
            position += length;
        }
        Check(frames.Count == metadata.Count);
        foreach (var frame in frames)
            reader.Add($"{reader.Stem}#{reader.Rows.Count:D4}", frame.Offset, frame.Length, Storage.EriFrame,
                expanded: metadata.Degree, key: (byte)((metadata.TopDown ? 1 : 0) | (frame.Delta ? 2 : 0)),
                channels: metadata.Entropy, mask: palette, frame: metadata.Geometry);
    }

    internal static (int Count, long Pixels, bool ExternalReference) InspectEmbeddedEri(FileStream input, CancellationToken token)
    {
        var metadata = ReadEriFrameHeader(new DirectoryReader(input, token), true, out _);
        return (metadata.Count, (long)metadata.Geometry.Width * metadata.Geometry.Height, metadata.Reference != null);
    }

    internal static IEnumerable<(int Index, byte[] Png)> ReadEmbeddedEriFrames(FileStream input, CancellationToken token)
    {
        var reader = new DirectoryReader(input, token);
        ReadEriFrames(reader, embedded: true);
        var frames = new FrameSequence();
        for (int index = 0; index < reader.Rows.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            yield return (index, RestoreEriFrame(reader, reader.Rows[index], frames, index, token, alignedStride: true));
        }
    }

    private static EriMetadata ReadEriFrameHeader(DirectoryReader reader, bool readReference, out int size)
    {
        Check(HasEriFrameHeader(reader.Read(0, 64)));
        var header = reader.Read(64, 16);
        Check(At(header, "Header  "u8));
        size = EriSectionSize(header);
        if (readReference) Check(size <= 1024 * 1024);
        return ParseEriMetadata(reader.Read(80, size), readReference);
    }

    private static EriMetadata ParseEriMetadata(ReadOnlySpan<byte> details, bool readReference)
    {
        int count = 0, width = 0, height = 0, depth = 0, format = 0, degree = 0, entropy = 0;
        bool topDown = false;
        string? reference = null;
        for (int at = 0; at < details.Length;)
        {
            Check(at <= details.Length - 16);
            var section = details[at..];
            int length = EriSectionSize(section);
            Check(length > 0 && length <= section.Length - 16);
            var data = section.Slice(16, length);
            if (At(section, "FileHdr "u8))
            {
                Check(data.Length >= 20 && U32(data) <= 0x00020100);
                uint declared = U32(data[12..]);
                count = readReference ? checked((int)declared) : Count(declared);
            }
            else if (At(section, "ImageInf"u8))
            {
                Check(data.Length >= 68 && U32(data) is 0x00020100 or 0x00020200);
                width = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(data[16..]));
                int signedHeight = BinaryPrimitives.ReadInt32LittleEndian(data[20..]);
                height = Math.Abs(signedHeight);
                topDown = signedHeight < 0;
                int bits = checked((int)U32(data[24..]));
                Check(bits is 8 or 16 or 24 or 32);
                depth = bits / 8;
                format = BinaryPrimitives.ReadInt32LittleEndian(data[12..]);
                entropy = U32(data[4..]) == 0x03020000 ? BinaryPrimitives.ReadInt32LittleEndian(data[8..]) : 0;
                degree = BinaryPrimitives.ReadInt32LittleEndian(data[52..]);
                if (entropy is EriGamma or EriHuffman) Check(degree is >= 1 and <= 8);
            }
            else if (readReference && At(section, "descript"u8)) reference = ParseEriReference(data);
            at += 16 + length;
        }

        Check(width is >= 1 and <= 32768 && height is >= 1 and <= 32768 &&
              (long)width * height <= 16 * 1024 * 1024);
        return new(count, new(0, 0, width, height, depth, format), degree, entropy, topDown, reference);
    }

    private static int EriSectionSize(ReadOnlySpan<byte> section)
    {
        long length = BinaryPrimitives.ReadInt64LittleEndian(section[8..]);
        Check(length is >= 0 and <= int.MaxValue);
        return (int)length;
    }

    private static byte[] RestoreEriFrame(DirectoryReader reader, Entry entry, FrameSequence frames, int index,
        CancellationToken token, bool alignedStride = false)
    {
        var frame = entry.Frame!;
        byte[]? previous = null;
        if (index > 0 && (entry.Key & 2) != 0 && frame.Depth >= 3)
        {
            previous = frames.Previous;
            Check(previous != null && frames.Ordinal == index - 1);
        }
        var payload = reader.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput);
        var native = DecodeEriFrame(payload, frame, entry.Channels, entry.Expanded, (entry.Key & 1) != 0, previous, token);
        frames.Previous = native;
        frames.Ordinal = index;
        // Preserve the tight display stride used by the standalone archive reader.
        int stride = alignedStride ? EriStride(frame) : frame.Width * frame.Depth;
        return RenderEriFrame(frame, native, entry.Buffer, stride, token);
    }

    private static byte[] DecodeEriFrame(ReadOnlySpan<byte> payload, FrameGeometry frame, int entropy, int degree,
        bool topDown, byte[]? previous, CancellationToken token)
    {
        if (entropy is not (EriGamma or EriHuffman))
            throw new InvalidDataException("ERI 帧使用尚未支持的压缩方式。");
        bool rgb = (frame.Packing & 0xffff) == 1;
        bool hasAlpha = (frame.Packing & 0x04000000) != 0;
        bool writesAlpha = frame.Depth == 4 && frame.Packing == EriRgba;
        Check(rgb || frame.Depth == 1 && (frame.Packing & 0xffff) == 2);
        int channels = frame.Depth == 1 ? 1 : hasAlpha ? 4 : 3;
        var bits = new BurikoBits(payload);
        int version = bits.Take(8);
        int options = bits.Take(8);
        int mode = bits.Take(8);
        int sampleBits = bits.Take(8);
        Check(options == 0 && mode is 0 or 1 &&
              (version == 1 && sampleBits == 0 || version == 8 && sampleBits == 8 || version == 16 && sampleBits == 8 && mode == 0));
        bool separateOperations = mode == 1;
        int block = 1 << degree;
        int columns = (frame.Width + block - 1) / block;
        int rows = (frame.Height + block - 1) / block;
        var operations = separateOperations && channels >= 3 ? new byte[columns * rows] : null;
        var opTree = entropy == EriHuffman && channels >= 3 ? new EntisHuffman() : null;
        if (operations != null)
        {
            for (int i = 0; i < operations.Length; i++)
            {
                if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
                operations[i] = (byte)(opTree == null ? 0xc0 | bits.Take(4) : opTree.ReadSymbol(ref bits));
            }
        }
        Check(bits.Take(1) == 0);
        var huffman = entropy == EriHuffman ? new EntisHuffman() : null;
        var gamma = new EriGammaRuns();
        if (huffman == null && separateOperations) gamma.Start(ref bits);

        int area = block * block;
        int stride = EriStride(frame);
        var data = new byte[stride * frame.Height];
        Check(previous == null || previous.Length == data.Length);
        var lastLine = new byte[columns * channels * block];
        var lastColumn = new byte[channels * block];
        var samples = new byte[channels * area];
        var planes = new byte[samples.Length];
        for (int y = 0; y < rows; y++)
        {
            Array.Clear(lastColumn);
            for (int x = 0; x < columns; x++)
            {
                token.ThrowIfCancellationRequested();
                int op;
                if (channels == 1) op = frame.Packing == 2 ? 0xc0 : 0;
                else if (operations != null) op = operations[y * columns + x];
                else op = opTree == null ? 0xc0 | bits.Take(4) : opTree.ReadSymbol(ref bits);

                if (huffman == null)
                {
                    if (!separateOperations) gamma.Start(ref bits);
                    gamma.Decode(ref bits, samples);
                }
                else huffman.Decode(ref bits, samples, token);
                ArrangeEriBlock(op, samples, planes, block, channels);
                if (op != 0)
                {
                    ApplyEriColor(op & 15, planes, area);
                    RestoreEriPredictors(op, planes, lastColumn, lastLine.AsSpan(x * channels * block, channels * block), block);
                }
                WriteEriBlock(data, previous, planes, frame, block, stride, x * block, y * block, topDown, writesAlpha);
            }
        }
        return data;
    }

    private struct EriGammaRuns
    {
        private bool nonzero;
        private int remaining;

        internal void Start(ref BurikoBits bits)
        {
            nonzero = bits.Take(1) != 0;
            remaining = 0;
        }

        internal void Decode(ref BurikoBits bits, Span<byte> target)
        {
            int at = 0;
            while (at < target.Length)
            {
                if (remaining == 0) remaining = ReadCode(ref bits);
                int length = Math.Min(target.Length - at, remaining);
                if (!nonzero) target.Slice(at, length).Clear();
                else
                {
                    for (int i = at; i < at + length; i++)
                    {
                        bool negative = bits.Take(1) != 0;
                        int value = ReadCode(ref bits);
                        Check(value <= 255);
                        target[i] = unchecked((byte)(negative ? -value : value));
                    }
                }
                at += length;
                remaining -= length;
                if (remaining == 0) nonzero = !nonzero;
            }
        }

        private static int ReadCode(ref BurikoBits bits)
        {
            if (bits.Take(1) == 0) return 1;
            int value = 1;
            do
            {
                Check(value < 1 << 27);
                value = (value << 1) | bits.Take(1);
            } while (bits.Take(1) != 0);
            return value;
        }
    }

    private static void ArrangeEriBlock(int operation, byte[] source, byte[] target, int block, int channels)
    {
        int layout = (operation >> 4) & 3;
        if (layout == 0)
        {
            source.CopyTo(target, 0);
            return;
        }
        int area = block * block;
        for (int i = 0; i < source.Length; i++)
        {
            int destination = layout switch
            {
                1 => (i / area) * area + (i % block) * block + (i / block % block),
                2 => (i % channels) * area + i / channels,
                _ => (i % channels) * area + (i / channels % block) * block + i / (channels * block)
            };
            target[destination] = source[i];
        }
    }

    private static void ApplyEriColor(int code, byte[] planes, int area)
    {
        if (code < 4 || (code & 3) == 0) return;
        Check(planes.Length >= area * 3);
        int basePlane = (code >> 2) - 1;
        int flag = 1;
        for (int plane = 0; plane < 3; plane++)
        {
            if (plane == basePlane) continue;
            if ((code & flag) != 0)
            {
                for (int i = 0; i < area; i++)
                    planes[plane * area + i] += planes[basePlane * area + i];
            }
            flag <<= 1;
        }
    }

    private static void RestoreEriPredictors(int operation, byte[] planes, byte[] lastColumn, Span<byte> lastLine, int block)
    {
        bool horizontal = (operation & 0x40) != 0;
        for (int line = 0; line < lastColumn.Length; line++)
        {
            byte across = lastColumn[line];
            int channel = line / block;
            for (int x = 0; x < block; x++)
            {
                int at = line * block + x;
                across = horizontal ? unchecked((byte)(across + planes[at])) : planes[at];
                int above = channel * block + x;
                planes[at] = lastLine[above] = unchecked((byte)(across + lastLine[above]));
            }
            lastColumn[line] = across;
        }
    }

    private static void WriteEriBlock(byte[] frameData, byte[]? previous, byte[] planes, FrameGeometry frame, int block, int stride,
        int x, int y, bool topDown, bool alpha)
    {
        int area = block * block;
        for (int dy = 0; dy < block && y + dy < frame.Height; dy++)
        {
            int row = topDown ? y + dy : frame.Height - 1 - y - dy;
            for (int dx = 0; dx < block && x + dx < frame.Width; dx++)
            {
                int destination = row * stride + (x + dx) * frame.Depth;
                int sample = dy * block + dx;
                if (frame.Depth == 1) frameData[destination] = planes[sample];
                else if (frame.Depth == 2)
                {
                    int word = (planes[sample] & 31) | ((planes[sample + area] & 31) << 5) |
                               ((planes[sample + area * 2] & 31) << 10);
                    BinaryPrimitives.WriteUInt16LittleEndian(frameData.AsSpan(destination, 2), (ushort)word);
                }
                else
                {
                    for (int channel = 0; channel < (alpha ? 4 : 3); channel++)
                    {
                        int value = planes[sample + channel * area];
                        if (previous != null) value += previous[destination + channel];
                        frameData[destination + channel] = unchecked((byte)value);
                    }
                }
            }
        }
    }

    private static int EriStride(FrameGeometry frame) => (frame.Width * frame.Depth + 3) & ~3;

    private static byte[] RenderEriFrame(FrameGeometry frame, byte[] native, byte[]? palette, int stride, CancellationToken token)
    {
        bool alpha = frame.Depth == 4 && (frame.Packing & 0x04000000) != 0;
        var pixels = new byte[frame.Width * frame.Height * 4];
        for (int i = 0; i < frame.Width * frame.Height; i++)
        {
            if ((i & 0x3fff) == 0) token.ThrowIfCancellationRequested();
            var pixel = pixels.AsSpan(i * 4, 4);
            var source = native.AsSpan((i / frame.Width) * stride + (i % frame.Width) * frame.Depth, frame.Depth);
            if (frame.Depth == 1 && palette == null) pixel[..3].Fill(source[0]);
            else if (frame.Depth == 1)
            {
                Check(source[0] < palette!.Length / 4);
                palette.AsSpan(source[0] * 4, 3).CopyTo(pixel);
            }
            else if (frame.Depth == 2)
            {
                int color = U16(source);
                for (int channel = 0; channel < 3; channel++, color >>= 5)
                {
                    int value = color & 31;
                    pixel[channel] = (byte)((value << 3) | (value >> 2));
                }
            }
            else source[..3].CopyTo(pixel);
            pixel[3] = alpha ? source[3] : (byte)255;
        }
        return PgdPng.Encode(new PgdRaster { Width = frame.Width, Height = frame.Height, Bgra = pixels }, token);
    }

    internal static (byte[] Body, string Ext) RestoreEriImage(byte[] data, string? directory, string? selectedRoot,
        CancellationToken token, out string? dependency)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var image = ReadEriImage(data, directory, selectedRoot, visited, true, token, out dependency);
        return (RenderEriFrame(image.Geometry, image.Pixels, image.Palette, image.Stride, token), ".png");
    }

    private static EriNativeImage ReadEriImage(byte[] data, string? directory, string? selectedRoot, HashSet<string> visited,
        bool standalone, CancellationToken token, out string? dependency)
    {
        Check(data.Length >= 80 && HasEriImageHeader(data) && At(data.AsSpan(64), "Header  "u8));
        int size = EriSectionSize(data.AsSpan(64));
        Check(size <= data.Length - 80 && size <= 32 * 1024 * 1024);
        var metadata = ParseEriMetadata(data.AsSpan(80, size), true);
        if (standalone && metadata.Count > 1)
            throw new InvalidDataException("ERI 图像记录包含多帧，需按帧目录读取。");
        var frame = metadata.Geometry;
        int stride = EriStride(frame);
        byte[]? palette = null;
        for (int at = 80 + size; at < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            Check(at <= data.Length - 16);
            var section = data.AsSpan(at);
            at += 16;
            if (At(section, "Stream  "u8)) continue;
            int length = EriSectionSize(section);
            Check(length <= data.Length - at);
            var contents = data.AsSpan(at, length);
            if (At(section, "ImageFrm"u8))
            {
                var native = DecodeEriFrame(contents, frame, metadata.Entropy, metadata.Degree, metadata.TopDown, null, token);
                dependency = metadata.Reference;
                if (dependency != null)
                {
                    if (directory == null || frame.Depth < 3)
                        throw new InvalidDataException("ERI 图像需要可用的参照文件。");
                    string safeRoot = selectedRoot ?? directory;
                    string reference = ResolveEriReference(directory, dependency, safeRoot);
                    Check(visited.Count < 64 && visited.Add(reference));
                    using var stream = File.OpenRead(reference);
                    Check(stream.Length is > 0 and <= 64 * 1024 * 1024);
                    var referenceBytes = new byte[(int)stream.Length];
                    stream.ReadExactly(referenceBytes);
                    var baseline = ReadEriImage(referenceBytes, Path.GetDirectoryName(reference), safeRoot, visited, false, token, out _);
                    AddEriReference(frame, stride, native, baseline, token);
                }
                return new(frame, stride, native, palette);
            }
            if (frame.Depth == 1 && At(section, "Palette "u8) && length <= 0x400)
            {
                Check(length / 4 > 0);
                palette = contents.ToArray();
            }
            at += length;
        }
        throw new InvalidDataException("ERI 图像缺少 ImageFrm 区段。");
    }

    private static IEnumerable<string> EriImageCompanions(string path, string? root)
    {
        string safeRoot = root ?? Path.GetDirectoryName(path)!;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path };
        string current = path;
        while (true)
        {
            string? dependency;
            using (var file = File.OpenRead(current))
            {
                var header = new byte[80];
                file.ReadExactly(header);
                Check(HasEriImageHeader(header) && At(header.AsSpan(64), "Header  "u8));
                int size = EriSectionSize(header.AsSpan(64));
                Check(size <= file.Length - header.Length && size <= 32 * 1024 * 1024);
                var details = new byte[size];
                file.ReadExactly(details);
                dependency = ParseEriMetadata(details, true).Reference;
            }
            if (dependency == null) yield break;
            current = ResolveEriReference(Path.GetDirectoryName(current)!, dependency, safeRoot);
            Check(visited.Count < 65 && visited.Add(current));
            yield return current;
        }
    }

    private static string ResolveEriReference(string directory, string dependency, string root)
    {
        string reference = SafeFiles.Child(directory, dependency);
        ProjectOrganizer.CheckPath(root, reference);
        return reference;
    }

    private static string? ParseEriReference(ReadOnlySpan<byte> description)
    {
        string text = At(description, [0xff, 0xfe]) ? Unicode.GetString(description[2..]) : Utf8.GetString(description);
        if (!text.StartsWith('#')) return null;
        using var input = new StringReader(text);
        while (input.ReadLine() is { } line)
        {
            var tag = line.AsSpan().TrimStart();
            if (tag.IsEmpty || tag[0] != '#') continue;
            if (!tag[1..].Trim().SequenceEqual("reference-file")) continue;
            var value = input.ReadLine()?.TrimEnd();
            return string.IsNullOrEmpty(value) || value.StartsWith('#') ? null : value;
        }
        return null;
    }

    private static void AddEriReference(FrameGeometry frame, int stride, byte[] data, EriNativeImage baseline, CancellationToken token)
    {
        var source = baseline.Geometry;
        Check(source.Width >= frame.Width && source.Height >= frame.Height && source.Depth >= 3);
        int channels = frame.Depth == 4 && source.Depth == 4 ? 4 : 3;
        for (int y = 0; y < frame.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < frame.Width; x++)
            {
                int to = y * stride + x * frame.Depth;
                int from = y * baseline.Stride + x * source.Depth;
                for (int channel = 0; channel < channels; channel++)
                    data[to + channel] += baseline.Pixels[from + channel];
            }
        }
    }
}
