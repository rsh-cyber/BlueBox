using System.Buffers;
using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class MpegAudioFrames
{
    private const int BufferBytes = 64 * 1024;
    // The longest supported Layer III frame is 1,441 bytes; Info may check the next sync.
    private const int FrameLookahead = 1444;
    private static readonly int[] Rates = [44100, 48000, 32000];
    private static readonly int[] Mpeg1 = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mpeg2 = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

    internal static bool Valid(ReadOnlySpan<byte> data, CancellationToken token)
    {
        if (!TryId3Start(data, data.Length, out int start)) return false;
        data = data[start..];
        if (data.Length >= 128 && data[^128..].StartsWith("TAG"u8)) data = data[..^128];
        int frames = 0, streamRate = 0, declaredFrames = -1;
        while (data.Length >= 4)
        {
            token.ThrowIfCancellationRequested();
            if (!TryFrame(data, data.Length, ref streamRate, ref declaredFrames, out int length)) return false;
            frames++;
            data = data[length..];
        }
        return frames > 0 && data.IsEmpty && (declaredFrames < 0 || frames == declaredFrames);
    }

    internal static bool Valid(Stream input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        input.Position = 0;
        long end = input.Length;
        Span<byte> metadata = stackalloc byte[10];
        var prefix = metadata[..(int)Math.Min(metadata.Length, end)];
        if (!AudioProof.TryReadExactly(input, prefix) || !TryId3Start(prefix, end, out int start)) return false;
        if (end - start >= 128)
        {
            input.Position = end - 128;
            if (!AudioProof.TryReadExactly(input, metadata[..3])) return false;
            if (metadata[..3].SequenceEqual("TAG"u8)) end -= 128;
        }
        input.Position = start;
        long remaining = end - start;
        if (remaining < 4) return false;

        byte[] rented = ArrayPool<byte>.Shared.Rent(BufferBytes);
        try
        {
            Span<byte> buffer = rented.AsSpan(0, BufferBytes);
            int cursor = 0, count = 0, frames = 0, streamRate = 0, declaredFrames = -1;
            while (remaining >= 4)
            {
                token.ThrowIfCancellationRequested();
                if (count < Math.Min(remaining, FrameLookahead))
                {
                    buffer.Slice(cursor, count).CopyTo(buffer);
                    int read = (int)Math.Min(buffer.Length - count, remaining - count);
                    if (!AudioProof.TryReadExactly(input, buffer.Slice(count, read))) return false;
                    count += read;
                    cursor = 0;
                }
                if (!TryFrame(buffer.Slice(cursor, count), remaining, ref streamRate, ref declaredFrames, out int length))
                    return false;
                frames++;
                cursor += length;
                count -= length;
                remaining -= length;
            }
            return frames > 0 && remaining == 0 && (declaredFrames < 0 || frames == declaredFrames);
        }
        finally { ArrayPool<byte>.Shared.Return(rented); }
    }

    private static bool TryId3Start(ReadOnlySpan<byte> header, long length, out int start)
    {
        start = 0;
        if (!header.StartsWith("ID3"u8)) return true;
        if (header.Length < 10 || header[3] is < 2 or > 4 || (header[6] | header[7] | header[8] | header[9]) >= 128)
            return false;
        start = 10 + (header[6] << 21) + (header[7] << 14) + (header[8] << 7) + header[9] +
            (header[3] == 4 && (header[5] & 16) != 0 ? 10 : 0);
        return start <= length;
    }

    private static bool TryFrame(ReadOnlySpan<byte> data, long remaining, ref int streamRate, ref int declaredFrames, out int length)
    {
        length = 0;
        uint word = BinaryPrimitives.ReadUInt32BigEndian(data);
        int version = (int)((word >> 19) & 3), layer = (int)((word >> 17) & 3);
        int bitrateIndex = (int)((word >> 12) & 15), rateIndex = (int)((word >> 10) & 3);
        if (word >> 21 != 2047 || version == 1 || layer != 1 || bitrateIndex is 0 or 15 || rateIndex == 3)
            return false;
        int rate = Rates[rateIndex] / (version == 3 ? 1 : version == 2 ? 2 : 4);
        bool first = streamRate == 0;
        if (!first && rate != streamRate) return false;
        streamRate = rate;
        length = (version == 3 ? 144000 * Mpeg1[bitrateIndex] : 72000 * Mpeg2[bitrateIndex]) / rate + (int)((word >> 9) & 1);
        // Some encoders set the padding bit on an unpadded Info frame. Require its declared
        // frame count, byte count, next frame boundary and the entire remaining frame chain.
        if (first && version == 3 && (word & 0x200) != 0 && (word & 0x10000) != 0 && length + 2 < remaining)
        {
            int info = ((word >> 6) & 3) == 3 ? 21 : 36;
            if (info + 16 <= length && data.Slice(info, 4).SequenceEqual("Info"u8) &&
                (BinaryPrimitives.ReadUInt32BigEndian(data[(info + 4)..]) & 3) == 3 &&
                BinaryPrimitives.ReadUInt32BigEndian(data[(info + 12)..]) == (ulong)remaining &&
                data[length - 1] == 255 && (data[length] & 0xe0) == 0xe0 && data[length] != 255)
            {
                uint count = BinaryPrimitives.ReadUInt32BigEndian(data[(info + 8)..]);
                if (count == 0 || count > int.MaxValue - 1) return false;
                declaredFrames = (int)count + 1;
                length--;
            }
        }
        return length >= 4 && length <= remaining;
    }
}
