using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal static class OpusAudioProof
{
    private const int PageHeaderBytes = 27;
    private const int MaxPageBytes = PageHeaderBytes + 255 + 255 * 255;
    private const int MaxCommentBytes = 120 * 1024 * 1024;
    private const int MaxPacketBytesPerStream = 61440;
    private const int MaxFrameBytes = 1275;
    private const uint GranuleSampleRate = 48000;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string? VerifiedDigest(Stream source, CancellationToken token)
        => VerifiedDigest(source, token, out _);

    internal static string? VerifiedDigest(Stream source, CancellationToken token, out long? declaredFrames)
    {
        declaredFrames = null;
        source.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var continued = new MemoryStream();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxPageBytes);
        try
        {
            uint sequence = 0, serial = 0, originalSampleRate = 0;
            int headers = 0, streams = 0, preSkip = 0;
            long lastGranule = -1, initialGranule = 0;
            while (source.Position < source.Length)
            {
                token.ThrowIfCancellationRequested();
                var page = buffer.AsSpan();
                if (!AudioProof.TryReadExactly(source, page[..PageHeaderBytes])) return null;
                int flags = page[5];
                bool first = sequence == 0, end = (flags & 4) != 0, headerPage = headers < 2;
                uint pageSerial = BinaryPrimitives.ReadUInt32LittleEndian(page[14..]);
                int segmentCount = page[26];
                if (segmentCount == 0 || first && flags != 2 || !first && ((flags & 2) != 0 || pageSerial != serial) ||
                    ((flags & 1) != 0) != (continued.Length > 0) ||
                    BinaryPrimitives.ReadUInt32LittleEndian(page[18..]) != sequence++) return null;
                serial = pageSerial;

                var segments = page.Slice(PageHeaderBytes, segmentCount);
                if (!AudioProof.TryReadExactly(source, segments)) return null;
                int bodyLength = 0;
                foreach (byte segment in segments) bodyLength += segment;
                int bodyStart = PageHeaderBytes + segmentCount;
                int pageLength = bodyStart + bodyLength;
                if (!AudioProof.TryReadExactly(source, page.Slice(bodyStart, bodyLength))) return null;
                if (!MappedOggRepair.Validate(page[..pageLength], token)) return null;
                hash.AppendData(page[..pageLength]);

                int packetStart = bodyStart, offset = bodyStart, pageSamples = 0;
                for (int index = 0; index < segments.Length; index++)
                {
                    int segment = segments[index];
                    offset += segment;
                    if (segment == 255) continue;
                    var packet = page[packetStart..offset];
                    if (continued.Length > 0)
                    {
                        if (!BufferPacket(continued, packet, headers, streams)) return null;
                        packet = continued.GetBuffer().AsSpan(0, (int)continued.Length);
                    }
                    if (headers < 2)
                    {
                        // The identification packet is alone on page zero and OpusTags finishes its page.
                        if (index != segments.Length - 1 || end || (headers == 0
                            ? !Identification(packet, out streams, out preSkip, out originalSampleRate) : !Comments(packet, token))) return null;
                        headers++;
                    }
                    else
                    {
                        int samples = PacketSamples(packet, streams);
                        if (samples == 0) return null;
                        pageSamples += samples;
                    }
                    continued.SetLength(0);
                    packetStart = offset;
                }
                if (packetStart < offset && !BufferPacket(continued, page[packetStart..offset], headers, streams)) return null;

                long granule = BinaryPrimitives.ReadInt64LittleEndian(page[6..]);
                if (headerPage)
                {
                    if (headers == 0 || granule != (continued.Length > 0 ? -1 : 0)) return null;
                }
                else if (pageSamples == 0)
                {
                    if (granule != -1 || end) return null;
                }
                else
                {
                    if (lastGranule < 0)
                    {
                        if (!end && granule < pageSamples || granule < 0) return null;
                        initialGranule = Math.Max(0, granule - pageSamples);
                    }
                    else
                    {
                        if (granule < lastGranule) return null;
                        long addedSamples = granule - lastGranule;
                        // Some muxers round a fractional-rate source duration one sample above
                        // the encoded duration. Clamp only the EOS timestamp to the encoded end.
                        if (end && addedSamples == pageSamples + 1 && originalSampleRate != 0 &&
                            GranuleSampleRate % originalSampleRate != 0)
                            granule--;
                        else if (end ? addedSamples > pageSamples : addedSamples != pageSamples)
                            return null;
                    }
                    lastGranule = granule;
                }

                if (end)
                {
                    if (continued.Length != 0 || lastGranule - initialGranule <= preSkip || source.Position != source.Length)
                        return null;
                    declaredFrames = lastGranule - initialGranule - preSkip;
                    return Convert.ToHexString(hash.GetHashAndReset());
                }
            }
            return null;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static bool BufferPacket(MemoryStream stream, ReadOnlySpan<byte> fragment, int headers, int streams)
    {
        int limit = headers < 2 ? MaxCommentBytes : streams * MaxPacketBytesPerStream;
        if (fragment.Length > limit - stream.Length) return false;
        stream.Write(fragment);
        return true;
    }

    private static bool Identification(ReadOnlySpan<byte> packet, out int streams, out int preSkip, out uint originalSampleRate)
    {
        streams = preSkip = 0;
        originalSampleRate = 0;
        if (packet.Length < 19 || !packet.StartsWith("OpusHead"u8) || packet[8] is < 1 or > 15 || packet[9] == 0)
            return false;
        int channels = packet[9];
        preSkip = BinaryPrimitives.ReadUInt16LittleEndian(packet[10..]);
        originalSampleRate = BinaryPrimitives.ReadUInt32LittleEndian(packet[12..]);
        int family = packet[18];
        if (family == 0)
        {
            streams = 1;
            return channels <= 2 && (packet[8] != 1 || packet.Length == 19);
        }
        int tableLength = 21 + channels;
        if (family is not (1 or 2 or 255) || family == 1 && channels > 8 ||
            packet.Length < tableLength || packet[8] == 1 && packet.Length != tableLength) return false;
        int order = (int)Math.Sqrt(channels);
        if (family == 2 && channels - order * order is not (0 or 2)) return false;
        streams = packet[19];
        int stereo = packet[20];
        if (streams == 0 || stereo > streams || stereo + streams > 255) return false;
        foreach (byte channel in packet[21..tableLength])
            if (channel != 255 && channel >= streams + stereo) return false;
        return true;
    }

    private static bool Comments(ReadOnlySpan<byte> packet, CancellationToken token)
    {
        if (packet.Length < 16 || !packet.StartsWith("OpusTags"u8)) return false;
        var fields = packet[8..];
        if (!ReadComment(ref fields) || fields.Length < 4) return false;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(fields);
        fields = fields[4..];
        if (count > fields.Length / 4) return false;
        for (uint i = 0; i < count; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            if (!ReadComment(ref fields)) return false;
        }
        // RFC 7845 permits padding and opaque extensions after the list.
        return true;
    }

    private static bool ReadComment(ref ReadOnlySpan<byte> fields)
    {
        if (fields.Length < 4) return false;
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(fields);
        fields = fields[4..];
        if (length > fields.Length) return false;
        _ = Utf8.GetCharCount(fields[..(int)length]);
        fields = fields[(int)length..];
        return true;
    }

    private static int PacketSamples(ReadOnlySpan<byte> packet, int streams)
    {
        if (packet.Length > streams * MaxPacketBytesPerStream) return 0;
        int samples = 0;
        for (int i = 0; i < streams; i++)
        {
            int substream = StreamPacketSamples(ref packet, selfDelimited: i < streams - 1);
            if (substream == 0 || i > 0 && substream != samples) return 0;
            samples = substream;
        }
        return samples;
    }

    // RFC 6716 section 3 and appendix B. An Ogg Opus packet can contain several Opus streams.
    private static int StreamPacketSamples(ref ReadOnlySpan<byte> packet, bool selfDelimited)
    {
        if (packet.IsEmpty) return 0;
        int code = packet[0] & 3, config = packet[0] >> 3, at = 1, padding = 0;
        int frames = code == 0 ? 1 : 2;
        bool variable = code == 2;
        if (code == 3)
        {
            if (packet.Length < 2) return 0;
            byte flags = packet[at++];
            frames = flags & 63;
            variable = (flags & 128) != 0;
            if ((flags & 64) != 0)
            {
                int next;
                do
                {
                    if (at >= packet.Length - padding) return 0;
                    next = packet[at++];
                    padding += next == 255 ? 254 : next;
                } while (next == 255);
            }
        }
        int frameSamples = config switch
        {
            >= 16 => 120 << (config & 3),
            >= 12 => 480 << (config & 1),
            _ => (config & 3) == 3 ? 2880 : 480 << (config & 3)
        };
        int duration = frameSamples * frames;
        if (duration is <= 0 or > 5760 || padding > packet.Length - at) return 0;

        var unpadded = packet[..(packet.Length - padding)];
        int bytes = 0;
        if (variable)
        {
            for (int frame = 1; frame < frames; frame++)
            {
                if (!FrameLength(unpadded, ref at, out int length)) return 0;
                bytes += length;
            }
        }
        int remainder = unpadded.Length - at - bytes;
        if (selfDelimited)
        {
            if (!FrameLength(unpadded, ref at, out int length)) return 0;
            bytes += variable ? length : frames * length;
            if (bytes > unpadded.Length - at) return 0;
            packet = packet[(at + bytes + padding)..];
        }
        else if (variable ? remainder < 0 || remainder > MaxFrameBytes :
            remainder < 0 || remainder % frames != 0 || remainder / frames > MaxFrameBytes) return 0;
        return duration;
    }

    private static bool FrameLength(ReadOnlySpan<byte> packet, ref int at, out int length)
    {
        length = 0;
        if (at >= packet.Length) return false;
        length = packet[at++];
        if (length < 252) return true;
        if (at >= packet.Length) return false;
        length += 4 * packet[at++];
        return true;
    }
}
