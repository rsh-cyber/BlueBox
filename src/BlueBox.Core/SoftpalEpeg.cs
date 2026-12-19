using System.Buffers.Binary;

namespace BlueBox.Core;

// EPEG frame and PCM layout follows GARbro2 EpegFormat/EpegAudio (MIT). See Licenses/garbro2.txt.
internal static class SoftpalEpeg
{
    internal const string CompoundTag = "EPEG/AV";
    private const int HeaderSize = 36;
    private const int AudioHeaderSize = 72;
    private const int FrameLimit = 200000;
    private static ReadOnlySpan<int> StandardHeights =>
        [240, 300, 360, 480, 600, 720, 768, 800, 900, 960, 1024, 1050, 1080, 1200, 1440, 1600];

    private sealed record Frame(uint Offset, int Packed, int Expanded);
    private sealed record Video(int Width, int Height, int Interval, int Rate, IReadOnlyList<Frame> Frames);

    internal static bool ImageCandidate(ReadOnlySpan<byte> header, long length)
    {
        if (header.Length < 48 || !header.StartsWith("EPEG"u8)) return false;
        int width = Word(header, 12), height = Word(header, 14), count = Int(header, 28);
        long directoryEnd = HeaderSize + 8L * (count + 2L);
        uint first = Dword(header, 36);
        return width > 0 && height > 0 && (width % 2 == 0 && height % 2 == 0) &&
            (long)width * height <= LegacyPictures.MaxPixels &&
            Word(header, 16) is > 0 and <= short.MaxValue && Int(header, 20) > 0 &&
            count is > 0 and <= FrameLimit && first >= directoryEnd && first <= length - 8;
    }

    internal static bool AudioCandidate(ReadOnlySpan<byte> header, long length) =>
        TryAudioLocator(header, length, out _, out _, out _);

    internal static int Inspect(Stream source, CancellationToken token)
    {
        var video = ReadDirectory(source, token);
        return video.Frames.Count + (FindAudio(source, video) != null ? 1 : 0);
    }

    internal static IEnumerable<ResourceSlice> ReadMembers(string path, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        Video video = ReadDirectory(input, token);
        string stem = Path.GetFileNameWithoutExtension(path);
        int i = 0;
        foreach (var raster in DecodeFrames(input, video, token))
        {
            Frame frame = video.Frames[i];
            string name = $"{stem}_{i:D5}.png";
            var png = PgdPng.Encode(raster, token);
            yield return new(path, name, frame.Offset, frame.Packed + 8, png, CompoundTag)
            {
                Role = "image",
                ArchiveIndex = i++,
                OriginalName = name,
                W = raster.Width,
                H = raster.Height,
                FrameInfo = $"EPEG {video.Rate / 1000.0:F3} fps"
            };
        }
        if (FindAudio(input, video) is { } audio)
        {
            token.ThrowIfCancellationRequested();
            string name = stem + ".wav";
            byte[] wave = GameAudioPorts.MakeWave(Read(input, audio.Start, audio.Length), 2, 44100, 16);
            yield return new(path, name, audio.Start, audio.Length, wave, CompoundTag)
            {
                Role = "audio",
                ArchiveIndex = i,
                OriginalName = name
            };
        }
    }

    internal static PgdRaster FirstFrame(byte[] data, CancellationToken token)
    {
        using var input = new MemoryStream(data, writable: false);
        Video video = ReadDirectory(input, token);
        return DecodeFrames(input, video, token).First();
    }

    internal static byte[] AudioWave(byte[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = new MemoryStream(data, writable: false);
        var pcm = FindAudio(input, null) ?? throw new InvalidDataException("EPEG has no bounded stereo PCM payload.");
        return GameAudioPorts.MakeWave(data.AsSpan((int)pcm.Start, pcm.Length), 2, 44100, 16);
    }

    private static Video ReadDirectory(Stream input, CancellationToken token)
    {
        byte[] header = Read(input, 0, 48);
        Require(ImageCandidate(header, input.Length));
        int width = Word(header, 12), height = Word(header, 14), count = Int(header, 28);
        int interval = Word(header, 16), rate = Int(header, 20);
        int end = HeaderSize + 8 * (count + 2), plane = width * height * 3 / 2;
        int differential = width / 8 * (height / 8) * 2;
        byte[] index = Read(input, HeaderSize, end - HeaderSize);
        var frames = new List<Frame>(count);
        long previousEnd = end;
        for (int i = 0; i <= count; i++)
        {
            token.ThrowIfCancellationRequested();
            if (Dword(index, 8 * i + 4) == uint.MaxValue) break;
            uint offset = Dword(index, 8 * i);
            Require(offset >= previousEnd && offset <= input.Length - 8);
            byte[] frame = Read(input, offset, 8);
            int expanded = Int(frame, 0), packed = Int(frame, 4);
            Require(packed is > 0 and <= LegacyPictures.MaxBytes && packed <= input.Length - offset - 8 &&
                expanded >= plane && expanded <= plane + (i % interval == 0 ? 0 : differential));
            frames.Add(new(offset, packed, expanded));
            previousEnd = (long)offset + 8 + packed;
        }
        Require(frames.Count > 0 && frames.Count >= count);
        return new(width, height, interval, rate, frames);
    }

    private static IEnumerable<PgdRaster> DecodeFrames(Stream input, Video video, CancellationToken token)
    {
        int size = video.Width * video.Height * 3 / 2;
        byte[]? key = null;
        for (int i = 0; i < video.Frames.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            Frame frame = video.Frames[i];
            byte[] data = Expand(Read(input, frame.Offset + 8L, frame.Packed), frame.Expanded, token);
            if (i % video.Interval == 0)
            {
                key = data;
            }
            else
            {
                int motion = video.Width / 8 * (video.Height / 8) * 2;
                if (motion == 0 || data.Length < size + motion)
                    Xor(data.AsSpan(0, size), key!);
                else
                    data = ApplyMotion(key!, data, video.Width, video.Height, motion, token);
            }
            yield return DecodePixels(data, video.Width, video.Height, token);
        }
    }

    private static byte[] Expand(byte[] source, int length, CancellationToken token)
    {
        var output = new byte[length];
        int read = 0, written = 0;
        while (written < length)
        {
            token.ThrowIfCancellationRequested();
            Require(read < source.Length);
            int flags = source[read++];
            for (int i = 0; i < 8 && written < length; i++, flags >>= 1)
            {
                Require(read < source.Length);
                if ((flags & 1) == 0)
                {
                    int literals = source[read++];
                    Require(literals > 0 && literals <= source.Length - read && literals <= length - written);
                    source.AsSpan(read, literals).CopyTo(output.AsSpan(written));
                    read += literals;
                    written += literals;
                    continue;
                }

                Require(read <= source.Length - 2);
                int code = Word(source, read);
                read += 2;
                int distance, count;
                if ((code & 8) != 0)
                {
                    distance = code >> 4;
                    count = (code & 7) + 4;
                }
                else
                {
                    Require(read < source.Length);
                    code = (code << 8) | source[read++];
                    distance = code >> 12;
                    count = (code & 4095) + 4;
                }
                Require(distance <= written && count <= length - written);
                for (int end = written + count; written < end; written++)
                    output[written] = output[written - distance];
            }
        }
        Require(read == source.Length);
        return output;
    }

    private static byte[] ApplyMotion(byte[] basis, byte[] delta, int width, int height, int motionBytes,
        CancellationToken token)
    {
        int chroma = width * height / 2;
        var output = basis.ToArray();
        Xor(output.AsSpan(0, chroma), delta.AsSpan(motionBytes, chroma));
        int motionAt = 0, deltaAt = motionBytes + chroma;
        for (int blockY = 0; blockY < height / 8; blockY++)
        {
            token.ThrowIfCancellationRequested();
            for (int blockX = 0; blockX < width / 8; blockX++)
            {
                int dx = (sbyte)delta[motionAt++], dy = (sbyte)delta[motionAt++];
                for (int row = blockY * 8; row < blockY * 8 + 8; row++)
                {
                    int sourceY = Math.Clamp(row + dy, 0, height - 1);
                    for (int col = blockX * 8; col < blockX * 8 + 8; col++)
                    {
                        int sourceX = Math.Clamp(col + dx, 0, width - 1);
                        int point = row * width + col;
                        output[chroma + point] = (byte)(basis[chroma + sourceY * width + sourceX] ^ delta[deltaAt + point]);
                    }
                }
            }
        }
        return output;
    }

    private static void Xor(Span<byte> target, ReadOnlySpan<byte> mask)
    {
        for (int i = 0; i < target.Length; i++) target[i] ^= mask[i];
    }

    private static PgdRaster DecodePixels(byte[] data, int width, int height, CancellationToken token)
    {
        int clip = 0, resultHeight = height;
        if (height % 8 == 0)
            foreach (int known in StandardHeights)
                if (height - known is > 0 and <= 8)
                {
                    clip = (height - known) / 2;
                    resultHeight = known;
                    break;
                }
        int plane = width * height / 4;
        var bgra = new byte[width * resultHeight * 4];
        for (int y = 0; y < resultHeight; y++)
        {
            token.ThrowIfCancellationRequested();
            int row = y + clip;
            for (int x = 0; x < width; x++)
            {
                int chroma = (row / 2) * (width / 2) + x / 2;
                int u = (sbyte)data[chroma], v = (sbyte)data[plane + chroma];
                int luma = data[2 * plane + row * width + x] << 7;
                int at = 4 * (y * width + x);
                bgra[at] = (byte)Math.Clamp((luma + 226 * u) >> 7, 0, 255);
                bgra[at + 1] = (byte)Math.Clamp((luma - 43 * u - 89 * v) >> 7, 0, 255);
                bgra[at + 2] = (byte)Math.Clamp((luma + 179 * v) >> 7, 0, 255);
                bgra[at + 3] = 255;
            }
        }
        return new PgdRaster { Width = width, Height = resultHeight, Bgra = bgra };
    }

    private static (long Start, int Length)? FindAudio(Stream input, Video? video)
    {
        if (input.Length < AudioHeaderSize) return null;
        byte[] header = Read(input, 0, AudioHeaderSize);
        if (!TryAudioLocator(header, input.Length, out uint divisor, out long locator, out int stride)) return null;
        uint timing = Dword(Read(input, locator, 4), 0);
        long start = locator + 44;
        long size = (long)(timing / divisor) * stride;
        if (size is <= 0 or > LegacyPictures.MaxBytes || size % 4 != 0 || size > input.Length - start) return null;
        if (video != null && (locator < HeaderSize + 8L * (Int(header, 28) + 2L) ||
            video.Frames.Any(frame => frame.Offset < start + size && (long)frame.Offset + frame.Packed + 8 > locator)))
            return null;
        return (start, (int)size);
    }

    private static bool TryAudioLocator(ReadOnlySpan<byte> header, long length, out uint divisor, out long locator, out int stride)
    {
        divisor = 0;
        locator = 0;
        stride = 0;
        if (header.Length < AudioHeaderSize || !header.StartsWith("EPEG"u8)) return false;
        divisor = Dword(header, 44);
        locator = 18 + 8L * divisor;
        int left = Int(header, 64), right = Int(header, 68);
        stride = Math.Max(left, right);
        return (divisor & 2) != 0 && left >= 0 && right >= 0 && stride > 0 &&
            locator >= HeaderSize && locator <= length - 48;
    }

    private static byte[] Read(Stream stream, long offset, int size)
    {
        Require(size >= 0 && offset >= 0 && offset <= stream.Length - size);
        var buffer = new byte[size];
        stream.Position = offset;
        stream.ReadExactly(buffer);
        return buffer;
    }

    private static int Word(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
    private static int Int(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt32LittleEndian(bytes[offset..]);
    private static uint Dword(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("EPEG frame directory or compressed image data is out of bounds.");
    }
}

internal static partial class LegacyPictures
{
    private static bool IsEpegImage(ReadOnlySpan<byte> header, long length) => SoftpalEpeg.ImageCandidate(header, length);

    private static (byte[] Body, string Ext) ReadEpegImage(byte[] data, CancellationToken token)
    {
        var image = SoftpalEpeg.FirstFrame(data, token);
        return (PgdPng.Encode(image, token), ".png");
    }
}

internal static partial class LegacyAudio
{
    private static bool IsEpegAudio(ReadOnlySpan<byte> header, long length) => SoftpalEpeg.AudioCandidate(header, length);

    private static Output ReadEpegAudio(byte[] data, CancellationToken token) => new(SoftpalEpeg.AudioWave(data, token), ".wav");
}
