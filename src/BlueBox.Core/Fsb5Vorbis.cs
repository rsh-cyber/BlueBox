using System.Buffers.Binary;
using System.IO.Compression;
using NVorbis;

namespace BlueBox.Core;

internal static class Fsb5Vorbis
{
    // FSB Vorbis uses 256- and 2048-sample windows irrespective of playback rate.
    private const int ShortBlock = 256, LongBlock = 2048;
    private sealed record Setup(byte[] Packet, int Modes);
    private static readonly Lazy<Dictionary<uint, Setup>> Setups = new(LoadSetups);

    internal static byte[] Rebuild(ReadOnlySpan<byte> data, uint setupId, int channels, int rate, int frames, CancellationToken token)
    {
        if (!Setups.Value.TryGetValue(setupId, out var setup))
            throw new InvalidDataException($"FSB5 Vorbis setup CRC32 0x{setupId:x8} 待支持。");

        using var stream = new MemoryStream();
        var ogg = new OggPages(stream);
        Span<byte> identification = stackalloc byte[30];
        identification.Clear();
        "\x01vorbis"u8.CopyTo(identification);
        identification[11] = (byte)channels;
        BinaryPrimitives.WriteInt32LittleEndian(identification[12..], rate);
        identification[28] = 0xb8; // log2(short) in the low nibble, log2(long) in the high nibble
        identification[29] = 1;
        ogg.WritePacket(identification, 0);
        ogg.Flush();

        Span<byte> comment = stackalloc byte[23];
        comment.Clear();
        "\x03vorbis"u8.CopyTo(comment);
        BinaryPrimitives.WriteUInt32LittleEndian(comment[7..], 7);
        "BlueBox"u8.CopyTo(comment[11..]);
        comment[22] = 1;
        ogg.WritePacket(comment, 0);
        ogg.WritePacket(setup.Packet, 0);
        ogg.Flush();

        int previousBlock = 0;
        long granule = 0;
        var packet = ReadPacket(ref data);
        if (packet.IsEmpty) throw new InvalidDataException("FSB5 Vorbis 音频包为空。");
        while (!packet.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            if ((packet[0] & 1) != 0) throw new InvalidDataException("FSB5 Vorbis 音频包类型无效。");
            int block = setup.Modes == 2 && (packet[0] & 2) != 0 ? LongBlock : ShortBlock;
            long nextGranule = previousBlock == 0 ? 0 : granule + (previousBlock + block) / 4;
            var next = ReadPacket(ref data);
            bool last = next.IsEmpty;
            if ((last && (frames < granule || frames > nextGranule)) || (!last && nextGranule > frames))
                throw new InvalidDataException("FSB5 Vorbis 音频包时长与声明帧数不符。");
            ogg.WritePacket(packet, last ? frames : nextGranule);
            // Keep the initial overlap packet's zero timeline position visible to readers.
            if (previousBlock == 0) ogg.Flush();
            granule = nextGranule;
            previousBlock = block;
            packet = next;
        }
        ogg.Flush(end: true);
        Verify(stream, channels, rate, frames, token);
        return stream.ToArray();
    }

    private static ReadOnlySpan<byte> ReadPacket(ref ReadOnlySpan<byte> data)
    {
        if (data.Length >= 2)
        {
            int length = BinaryPrimitives.ReadUInt16LittleEndian(data);
            data = data[2..];
            if (length is not (0 or 65535))
            {
                if (length > data.Length) throw new InvalidDataException("FSB5 Vorbis 包帧越界。");
                var packet = data[..length];
                data = data[length..];
                return packet;
            }
        }
        if (data.Length > 31 || data.IndexOfAnyExcept((byte)0) >= 0)
            throw new InvalidDataException("FSB5 Vorbis 结束标记后的填充无效。");
        data = default;
        return default;
    }

    private static void Verify(MemoryStream stream, int channels, int rate, int frames, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        stream.Position = 0;
        try
        {
            using var reader = new VorbisReader(stream, false);
            var pcm = new float[channels * Math.Min(frames, 64)];
            if (reader.Channels != channels || reader.SampleRate != rate || reader.TotalSamples != frames ||
                reader.ReadSamples(pcm, 0, pcm.Length) != pcm.Length || !pcm.All(float.IsFinite))
                throw new InvalidDataException("FSB5 Vorbis 重封装后的采样参数、时长或开头样点无效。");
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("FSB5 Vorbis 重封装后未通过 NVorbis 解码验证。", error);
        }
    }

    private static Dictionary<uint, Setup> LoadSetups()
    {
        using var resource = typeof(Fsb5Vorbis).Assembly.GetManifestResourceStream("BlueBox.Fsb5VorbisSetups")
            ?? throw new InvalidDataException("缺少 FSB5 Vorbis setup 数据。");
        using var unzip = new GZipStream(resource, CompressionMode.Decompress);
        using var reader = new BinaryReader(unzip);
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("FSV1"u8))
            throw new InvalidDataException("FSB5 Vorbis setup 数据版本无效。");
        int count = reader.ReadUInt16();
        var setups = new Dictionary<uint, Setup>(count);
        for (int i = 0; i < count; i++)
        {
            uint crc = reader.ReadUInt32();
            int modes = reader.ReadByte();
            int length = reader.ReadUInt16();
            var packet = reader.ReadBytes(length);
            if (packet.Length != length || !packet.AsSpan().StartsWith("\x05vorbis"u8) || modes is not (1 or 2) ||
                SetupCrc32(packet) != crc || !setups.TryAdd(crc, new(packet, modes)))
                throw new InvalidDataException("FSB5 Vorbis setup 数据校验失败。");
        }
        if (count == 0 || unzip.ReadByte() >= 0)
            throw new InvalidDataException("FSB5 Vorbis setup 数据长度无效。");
        return setups;
    }

    // The setup identifier uses the reflected IEEE CRC32, separate from the Ogg page CRC.
    private static uint SetupCrc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0);
        }
        return ~crc;
    }

    private sealed class OggPages(Stream output)
    {
        private const int HeaderSize = 27, MaxSegments = 255, DataStart = HeaderSize + MaxSegments;
        private const byte Continued = 1, Begin = 2, End = 4;
        private readonly byte[] _page = new byte[DataStart + MaxSegments * 255];
        private byte _flags = Begin;
        private int _segments, _bytes, _sequence;
        private long _granule = -1;

        internal void WritePacket(ReadOnlySpan<byte> packet, long granule)
        {
            if (_bytes >= 8192 || _segments == MaxSegments) Flush();
            while (packet.Length >= 255)
            {
                AddSegment(packet[..255]);
                packet = packet[255..];
            }
            // A multiple of 255 bytes needs a zero-length lacing value to close the packet.
            AddSegment(packet);
            _granule = granule;
        }

        private void AddSegment(ReadOnlySpan<byte> segment)
        {
            if (_segments == MaxSegments)
            {
                Flush();
                _flags = Continued;
            }
            _page[HeaderSize + _segments++] = (byte)segment.Length;
            segment.CopyTo(_page.AsSpan(DataStart + _bytes));
            _bytes += segment.Length;
        }

        internal void Flush(bool end = false)
        {
            if (_segments == 0) return;
            var page = _page.AsSpan(0, HeaderSize + _segments + _bytes);
            if (output.Length + page.Length > GameAudioPorts.Limit)
                throw new InvalidDataException("FSB5 Vorbis 重封装后超过单轨大小上限。");
            "OggS"u8.CopyTo(page);
            page[4] = 0;
            page[5] = (byte)(_flags | (end ? End : 0));
            BinaryPrimitives.WriteInt64LittleEndian(page[6..], _granule);
            BinaryPrimitives.WriteInt32LittleEndian(page[14..], 1);
            BinaryPrimitives.WriteInt32LittleEndian(page[18..], _sequence++);
            page[26] = (byte)_segments;
            _page.AsSpan(DataStart, _bytes).CopyTo(page[(HeaderSize + _segments)..]);
            MappedOggRepair.RefreshChecksum(page);
            output.Write(page);
            _flags = 0;
            _segments = _bytes = 0;
            _granule = -1;
        }
    }
}
