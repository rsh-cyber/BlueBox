using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class Mpeg2ProgramStream
{
    // MPEG-2 PS pack and PES syntax: ITU-T H.222.0 §§ 2.4.3.6 and 2.5.3.
    // The recovery path accepts packetized MPEG audio/video and DVD private-stream AC-3.
    internal static Dictionary<int, long> VerifyPayloadLengths(string path, CancellationToken token)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
        var payloads = new Dictionary<int, long>();
        Span<byte> data = stackalloc byte[255];
        int packs = 0;
        while (input.Position < input.Length)
        {
            token.ThrowIfCancellationRequested();
            Read(input, data[..4]);
            int code = data[3];
            if (data[0] != 0 || data[1] != 0 || data[2] != 1 || (packs == 0 && code != 0xba))
                throw Invalid();
            if (code == 0xba)
            {
                Read(input, data[..10]);
                if ((data[0] & 0xc4) != 0x44 || (data[2] & 4) == 0 || (data[4] & 4) == 0 ||
                    (data[5] & 1) == 0 || (data[8] & 3) != 3 || (data[9] & 0xf8) != 0xf8)
                    throw Invalid();
                int stuffing = data[9] & 7;
                Read(input, data[..stuffing]);
                if (data[..stuffing].ContainsAnyExcept((byte)0xff)) throw Invalid();
                packs++;
                continue;
            }
            if (code == 0xb9)
            {
                if (input.Position != input.Length) throw Invalid();
                break;
            }

            Read(input, data[..2]);
            int length = BinaryPrimitives.ReadUInt16BigEndian(data);
            if (length == 0 || length > input.Length - input.Position) throw Invalid();
            long end = input.Position + length;
            if (code == 0xbb)
            {
                if (length < 6 || (length - 6) % 3 != 0) throw Invalid();
                Read(input, data[..6]);
                if ((data[0] & 0x80) == 0 || (data[2] & 1) == 0 || (data[4] & 0x20) == 0 || (data[5] & 0x7f) != 0x7f)
                    throw Invalid();
                while (input.Position < end)
                {
                    Read(input, data[..3]);
                    if ((data[1] & 0xc0) != 0xc0) throw Invalid();
                }
            }
            else if (code == 0xbe)
            {
                while (input.Position < end)
                {
                    int take = (int)Math.Min(data.Length, end - input.Position);
                    Read(input, data[..take]);
                    if (data[..take].ContainsAnyExcept((byte)0xff)) throw Invalid();
                }
            }
            else if (code == 0xbd || code is >= 0xc0 and <= 0xef)
            {
                if (length < 4) throw Invalid();
                Read(input, data[..3]);
                int flags = data[1], headerLength = data[2];
                int timestamps = flags >> 6;
                int timestampLength = timestamps == 3 ? 10 : timestamps == 2 ? 5 : 0;
                int minHeaderLength = timestampLength + ((flags & 0x20) != 0 ? 6 : 0) + ((flags & 0x10) != 0 ? 3 : 0) +
                    ((flags & 8) != 0 ? 1 : 0) + ((flags & 4) != 0 ? 1 : 0) + ((flags & 2) != 0 ? 2 : 0) + (flags & 1);
                if ((data[0] & 0xf0) != 0x80 || timestamps == 1 || headerLength < minHeaderLength || length <= 3 + headerLength)
                    throw Invalid();
                Read(input, data[..headerLength]);
                if ((timestampLength > 0 && !Timestamp(data, timestamps)) || (timestampLength == 10 && !Timestamp(data[5..], 1)))
                    throw Invalid();

                int streamId = 0x100 | code;
                if (code == 0xbd)
                {
                    if (end - input.Position <= 4) throw Invalid();
                    Read(input, data[..4]);
                    streamId = data[0];
                    if (streamId is < 0x80 or > 0x87) throw Invalid();
                }
                payloads[streamId] = payloads.GetValueOrDefault(streamId) + end - input.Position;
            }
            else if (code != 0xbf)
                throw Invalid();
            input.Position = end;
        }
        if (packs < 2 || !payloads.Keys.Any(id => id is >= 0x1e0 and <= 0x1ef)) throw Invalid();
        return payloads;
    }

    private static bool Timestamp(ReadOnlySpan<byte> data, int prefix) =>
        data[0] >> 4 == prefix && (data[0] & data[2] & data[4] & 1) != 0;

    private static void Read(Stream input, Span<byte> buffer)
    {
        if (input.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false) != buffer.Length) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("MPEG-2 PS 包、PES 头部或音视频载荷边界校验失败，无法进行坏帧恢复。");
}
