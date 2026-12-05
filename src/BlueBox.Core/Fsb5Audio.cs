using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class Fsb5Audio
{
    internal const int HeaderProbeBytes = 36;
    private const int Pcm8 = 1, Pcm16 = 2, Pcm32 = 4, PcmFloat = 5, ImaAdpcm = 7, Vorbis = 15;
    private static readonly int[] Rates = [4000, 8000, 11000, 11025, 16000, 22050, 24000, 32000, 44100, 48000, 96000];

    private readonly record struct Header(int BaseLength, int SampleLength, int NamesLength, int DataLength, uint Mode, bool BigEndianPcm);
    private readonly record struct Sample(int Frames, int Channels, int Rate, uint? SetupId);
    internal readonly record struct AudioInfo(int Channels, int SampleRate, int? BitsPerSample, int SampleFrames);

    internal static string Extension(ReadOnlySpan<byte> header, long length) => OutputExtension(ReadHeader(header, length).Mode);

    internal static LegacyAudio.Output Decode(ReadOnlySpan<byte> bank, CancellationToken token) => Decode(bank, token, out _);

    internal static LegacyAudio.Output Decode(ReadOnlySpan<byte> bank, CancellationToken token, out AudioInfo info)
    {
        token.ThrowIfCancellationRequested();
        var header = ReadHeader(bank, bank.Length);
        string extension = OutputExtension(header.Mode);
        var sample = ReadSample(bank.Slice(header.BaseLength, header.SampleLength), token, header.Mode);
        int? bits = header.Mode == Vorbis ? null : PcmBits(header.Mode);
        info = new(sample.Channels, sample.Rate, bits, sample.Frames);
        int nameOffset = header.BaseLength + header.SampleLength;
        if (header.NamesLength != 0)
            ValidateName(bank.Slice(nameOffset, header.NamesLength));
        var data = bank.Slice(nameOffset + header.NamesLength, header.DataLength);
        if (header.Mode == Vorbis)
        {
            uint setup = sample.SetupId ?? throw new InvalidDataException("FSB5 Vorbis 缺少 VORBISDATA setup CRC32。");
            return new(Fsb5Vorbis.Rebuild(data, setup, sample.Channels, sample.Rate, sample.Frames, token), extension);
        }
        if (header.Mode == ImaAdpcm)
        {
            long bytes = ((sample.Frames + 63L) / 64) * 36 * sample.Channels;
            Require((long)sample.Frames * sample.Channels * 2 <= GameAudioPorts.Limit, "FSB5 IMA-ADPCM 解码后超过单轨大小上限。");
            var blocks = SamplesWithoutPadding(data, bytes);
            return new(LegacyAudio.Fsb5Ima(blocks, sample.Channels, sample.Rate, sample.Frames, token), extension);
        }
        return new(PcmWave(data, header, sample, token), extension);
    }

    private static Header ReadHeader(ReadOnlySpan<byte> bytes, long length)
    {
        Require(bytes.Length >= HeaderProbeBytes && bytes.StartsWith("FSB5"u8), "FSB5 银行头不完整或签名无效。");
        uint version = U32(bytes, 4), count = U32(bytes, 8);
        Require(version <= 1, $"FSB5 银行版本 {version} 待支持。");
        Require(count == 1, $"FSB5 单轨转换需要 1 条子音轨，当前为 {count} 条。");
        int baseLength = version == 0 ? 64 : 60;
        uint sampleLength = U32(bytes, 12), namesLength = U32(bytes, 16), dataLength = U32(bytes, 20);
        Require(length <= GameAudioPorts.Limit && sampleLength >= 8 && dataLength > 0 &&
            baseLength + (long)sampleLength + namesLength + dataLength == length, "FSB5 银行长度与各节大小不一致或超过单轨上限。");
        return new(baseLength, (int)sampleLength, (int)namesLength, (int)dataLength, U32(bytes, 24),
            version == 1 && (U32(bytes, 32) & 1) != 0);
    }

    private static string OutputExtension(uint mode) => mode switch
    {
        Pcm8 or Pcm16 or Pcm32 or PcmFloat or ImaAdpcm => ".wav",
        Vorbis => ".ogg",
        _ => throw new InvalidDataException($"FSB5 编码模式 {mode} 待支持。")
    };

    private static Sample ReadSample(ReadOnlySpan<byte> header, CancellationToken token, uint codec)
    {
        ulong descriptor = BinaryPrimitives.ReadUInt64LittleEndian(header);
        int frames = (int)(descriptor >> 34);
        Require(frames > 0 && ((descriptor >> 7) & 0x7ffffff) == 0, "FSB5 子音轨样本数或数据偏移无效。");
        int rateCode = (int)((descriptor >> 1) & 15);
        int rate = rateCode < Rates.Length ? Rates[rateCode] : 0;
        int channels = ((descriptor >> 5) & 3) switch { 0 => 1, 1 => 2, 2 => 6, _ => 8 };
        int layers = 1, cursor = 8;
        uint? setup = null;
        bool more = (descriptor & 1) != 0, hasRate = false, hasChannels = false, hasLayers = false;
        while (more)
        {
            token.ThrowIfCancellationRequested();
            Require(cursor <= header.Length - 4, "FSB5 子音轨元数据头越界。");
            uint chunk = U32(header, cursor);
            cursor += 4;
            more = (chunk & 1) != 0;
            int size = (int)((chunk >> 1) & 0xffffff);
            Require(size <= header.Length - cursor, "FSB5 子音轨元数据长度越界。");
            switch (chunk >> 25)
            {
                case 1:
                    Require(size == 1 && !hasChannels, "FSB5 声道元数据无效。");
                    channels = header[cursor];
                    hasChannels = true;
                    break;
                case 2:
                    Require(size == 4 && !hasRate && U32(header, cursor) <= int.MaxValue, "FSB5 采样率元数据无效。");
                    rate = (int)U32(header, cursor);
                    hasRate = true;
                    break;
                case 11 when codec == Vorbis:
                    Require(size >= 4 && !setup.HasValue, "FSB5 Vorbis setup CRC32 元数据无效。");
                    setup = U32(header, cursor);
                    break;
                case 14 when codec == Vorbis:
                    Require(size == 4 && !hasLayers && U32(header, cursor) is >= 1 and <= 8, "FSB5 Vorbis 分层元数据无效。");
                    layers = (int)U32(header, cursor);
                    hasLayers = true;
                    break;
            }
            cursor += size;
        }
        int channelCount = channels * layers;
        Require(channelCount is >= 1 and <= 8 && rate is >= 1000 and <= 384000, "FSB5 子音轨声道数或采样率无效。");
        Require(header.Length - cursor <= 31 && header[cursor..].IndexOfAnyExcept((byte)0) < 0, "FSB5 子音轨头包含非法填充。");
        return new(frames, channelCount, rate, setup);
    }

    private static void ValidateName(ReadOnlySpan<byte> names)
    {
        Require(names.Length >= 5, "FSB5 名称表不完整。");
        uint offset = U32(names, 0);
        Require(offset >= 4 && offset < names.Length && names[(int)offset..].Contains((byte)0), "FSB5 名称表偏移无效。");
    }

    private static byte[] PcmWave(ReadOnlySpan<byte> data, Header header, Sample sample, CancellationToken token)
    {
        int bytesPerSample = PcmBits(header.Mode) / 8;
        long length = (long)sample.Frames * sample.Channels * bytesPerSample;
        var trimmed = SamplesWithoutPadding(data, length);
        byte[] wave = GameAudioPorts.MakeWave(trimmed, sample.Channels, sample.Rate, 8 * bytesPerSample);
        if (header.Mode == PcmFloat)
            BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(20), 3);
        if (header.BigEndianPcm && bytesPerSample > 1)
        {
            for (int at = 44; at < 44 + trimmed.Length; at += bytesPerSample)
            {
                if ((at & 0xffff) == 44) token.ThrowIfCancellationRequested();
                wave.AsSpan(at, bytesPerSample).Reverse();
            }
        }
        return wave;
    }

    private static int PcmBits(uint mode) => mode switch { Pcm8 => 8, Pcm16 or ImaAdpcm => 16, _ => 32 };

    private static ReadOnlySpan<byte> SamplesWithoutPadding(ReadOnlySpan<byte> data, long length)
    {
        Require(length <= data.Length && data.Length - length <= 31 &&
            data[(int)length..].IndexOfAnyExcept((byte)0) < 0, "FSB5 样本或 ADPCM 块大小与银行数据不符。");
        return data[..(int)length];
    }

    private static uint U32(ReadOnlySpan<byte> bytes, int index) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[index..]);

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }
}
