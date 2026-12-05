using System.Buffers.Binary;
using System.IO;
using BlueBox.Core;
using NVorbis;

internal static class Task023Fsb5Tests
{
    // A 300 Hz mono sine generated with Xiph libvorbis 1.3.5, 44100 Hz, quality 0.56.
    // Contains only the five audio packets, each preceded by a little-endian UInt16 size.
    private const string TonePackets =
        "HgDkdt8/5YgrgnE+nQEEAPK6xXhR9D/7xaN6x3EcFwU5AJrYvarbqR8hwF6Dfh8ocgAAAAAAAAA93v750TMgs+Zdrwx5UPDFN5cXFabVmpMeffjw4TJ0oKqqAC" +
        "UAHum9E9uzdfEB5+RFg32BBgAAAAAAAMDxZgFgQqp738r7xgQDAE4A/ti9kdu2FVthn6abD0I+0AAUNAUAAAAA+nUGyBKVKvuo7bff5KzSX6ZziP+d9L9If0X6" +
        "K9Jfkf52xZ2KCaS/Iv0Vl78i/RXpr1Qs7ZgAwAAeSX0or8PexXLDBh4Y7g5mMKsCVRW11poCAGBrNXK3Fswfbkd1tw0Hu9s+/jf77L8t4/3U5VLWDyb/EkOd" +
        "/yWGOv8qhrp8FUNdvoqhLl/FUJevYqjLVzHU5S8x1PlfYqjzv8RQ53+Joc7/EkOd/yWqzr+KKv+rqPK/iir/q6iSr6KmXi1Trxb/K/e/cv8r979y/yv3v3L/K" +
        "/e/cv8r979y/yv3v3L/K5dfRX4V+VXkV5FfRX4V+VXk50H2So52jgA=";
    private const uint ToneSetupId = 0xd6e0bbd4;

    internal static byte[] VorbisToneBank() =>
        Bank(15, 8, 0, 3308, Convert.FromBase64String(TonePackets), Setup(ToneSetupId));

    internal static byte[] VorbisTone() => Fsb5Audio.Decode(VorbisToneBank(), default).Data;

    internal static void Run(string root, Action<string, Action> test)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "FSB5")).FullName;

        test("FSB5 Vorbis 无损重封装并保留准确总帧数", () =>
        {
            byte[] packets = Convert.FromBase64String(TonePackets);
            var output = Decode("tone", Bank(15, 8, 0, 3308, [..packets, 0, 0, 0], Setup(ToneSetupId)));
            Check(output.Extension == ".ogg" && MappedOggRepair.Validate(output.Data, default), "没有得到 CRC 合法的 Ogg 页。");
            Check(packets.AsSpan(2, 30).SequenceEqual(FirstAudioPacket(output.Data)), "Vorbis 音频包的字节发生变化。");
            using var input = new MemoryStream(output.Data, false);
            using var vorbis = new VorbisReader(input, false);
            Check(vorbis.Channels == 1 && vorbis.SampleRate == 44100 && vorbis.TotalSamples == 3308, "Vorbis 元数据或时长有误。");
            var pcm = new float[4000];
            Check(vorbis.ReadSamples(pcm, 0, pcm.Length) == 3308 && pcm.Any(sample => Math.Abs(sample) > 0.2), "NVorbis 没有解码出正弦信号。");
        });

        test("FSB5 PCM8 去掉银行填充并保留无符号 WAV 样点", () =>
        {
            byte[] source = Bank(1, 8, 0, 3, [0, 128, 255, ..new byte[29]]);
            var output = Decode("pcm8", source);
            Check(output.Extension == ".wav", "PCM8 缺少 WAV 后缀。");
            CheckWave(output.Data, 1, 44100, 8, [0, 128, 255]);
            Check(output.Data.Length == 48 && output.Data[^1] == 0, "奇数长度 WAV 填充有误。");
        });

        test("FSB5 PCM16 兼容 v0、字段覆盖和 v1 大端样点", () =>
        {
            var ordinary = Decode("pcm16-v0", Bank(2, 0, 0, 2, [0x23, 0x01, 0xFE, 0xFF],
                Chunk(2, [0x40, 0x1F, 0, 0]), version: 0));
            CheckWave(ordinary.Data, 1, 8000, 16, [0x23, 0x01, 0xFE, 0xFF]);
            var bigEndian = Decode("pcm16-be", Bank(2, 9, 1, 1, [0x12, 0x34, 0xFE, 0xDC], flags: 1));
            CheckWave(bigEndian.Data, 2, 48000, 16, [0x34, 0x12, 0xDC, 0xFE]);
        });

        test("FSB5 IMA-ADPCM 重置各块预测器并限定实际帧数", () =>
        {
            byte[] blocks = new byte[72];
            BinaryPrimitives.WriteInt16LittleEndian(blocks, 1000);
            blocks[4] = 0x19; // Step 7 with nibbles 9 then 1 gives -1 then +1.
            blocks[35] = 0x70; // The final high nibble in an Xbox IMA block is padding.
            BinaryPrimitives.WriteInt16LittleEndian(blocks.AsSpan(36), -1000);
            blocks[40] = 0x01;
            var wave = Decode("ima-mono", Bank(7, 3, 0, 66, blocks)).Data;
            short[] samples = [1000, 999, ..Enumerable.Repeat<short>(1000, 62), -1000, -999];
            CheckWave(wave, 1, 11025, 16, Words(samples));
        });

        test("FSB5 IMA-ADPCM 按双声道交错还原样点", () =>
        {
            byte[] block = new byte[72];
            BinaryPrimitives.WriteInt16LittleEndian(block, 100);
            BinaryPrimitives.WriteInt16LittleEndian(block.AsSpan(4), -100);
            block[8] = 0x11;
            block[12] = 0x99;
            var output = Decode("ima-stereo", Bank(7, 8, 1, 4, block));
            CheckWave(output.Data, 2, 44100, 16, Words([100, -100, 101, -101, 102, -102, 102, -102]));
        });

        test("FSB5 6 声道 IMA-ADPCM 读取独立的预测器表和窄交错", () =>
        {
            byte[] block = new byte[216];
            for (int channel = 0; channel < 6; channel++)
                BinaryPrimitives.WriteInt16LittleEndian(block.AsSpan(2 * channel), (short)(100 * (channel + 1)));
            block[24] = 0x11;
            block[30] = 0x99;
            var audio = Decode("ima-multichannel", Bank(7, 8, 2, 3, block));
            CheckWave(audio.Data, 6, 44100, 16, Words([
                100, 200, 300, 400, 500, 600, 101, 200, 300, 399, 500, 600, 102, 200, 300, 398, 500, 600
            ]));
        });

        test("FSB5 保留浮点 PCM 的 WAV 格式标签", () =>
        {
            var output = Decode("pcm-float", Bank(5, 8, 0, 1, [0, 0, 0, 0x3f]));
            CheckWave(output.Data, 1, 44100, 32, [0, 0, 0, 0x3f], format: 3);
        });

        test("FSB5 拒绝损坏的银行结构、包帧和未知 Vorbis setup", () =>
        {
            byte[] corruptHeader = Bank(1, 8, 0, 1, [128]);
            BinaryPrimitives.WriteUInt32LittleEndian(corruptHeader.AsSpan(12), uint.MaxValue);
            Fails("bad-header", corruptHeader);
            byte[] shortMetadata = Bank(15, 8, 0, 2048, [1, 0, 0], Setup(ToneSetupId));
            BinaryPrimitives.WriteUInt32LittleEndian(shortMetadata.AsSpan(68), (11u << 25) | (100u << 1));
            Fails("bad-metadata", shortMetadata);
            byte[] packets = Convert.FromBase64String(TonePackets);
            Fails("bad-setup", Bank(15, 8, 0, 3308, packets, Setup(0xDEADBEEF)));
            Fails("bad-packets", Bank(15, 8, 0, 3308, packets[..^1], Setup(ToneSetupId)));
            Fails("ima-index", Bank(7, 8, 0, 64, [0, 0, 89, ..new byte[33]]));
        });

        test("FSB5 拒绝将 XMA、MPEG 和 ATRAC9 编号解释为 PCM 或 IMA", () =>
        {
            foreach (uint codec in new uint[] {10, 11, 13})
                Fails("unsupported-" + codec, Bank(codec, 8, 0, 1, [128, 0, 0, 0]));
        });

        test("Unity AudioClip 在散落 .resource 中只转换所引用的 FSB5 切片", () =>
        {
            const int offset = 17;
            const string source = "packed.resource";
            byte[] bank = Bank(2, 8, 0, 2, [0x23, 0x01, 0xFE, 0xFF]);
            string resourcePath = Path.Combine(directory, source);
            byte[] packed = [..Enumerable.Repeat((byte)42, offset), ..bank, 42, 42, 42];
            File.WriteAllBytes(resourcePath, packed);
            using var body = new MemoryStream();
            using var writer = new BinaryWriter(body);
            WriteString(writer, "Clip.legacy");
            writer.Write(new byte[32]);
            WriteString(writer, source);
            writer.Write((long)offset);
            writer.Write((long)bank.Length);
            writer.Write(0);
            writer.Flush();
            string assetPath = Path.Combine(directory, "clip.assets");
            Task023UnityObjectsTests.WriteAssets(assetPath, "2019.4.20f1", 21, [(83, 1, body.ToArray())]);
            var rejects = new List<string>();
            var slice = LegacyArchives.Read(assetPath, "ASSETS/UNITY", default,
                (_, name, error) => rejects.Add($"{name} {error}")).SingleOrDefault();
            Check(slice?.Decoded != null && rejects.Count == 0, "没有输出可试听切片：" + string.Join(" / ", rejects));
            Check(slice!.Name == "Clip.wav" && slice.UnityClassId == 83 && slice.ArchiveLayout?.Contains("FSB5") == true,
                "AudioClip 输出路径或转换来源缺失。");
            Check(slice.Regions is [{ Offset: offset } region] && region.Path == resourcePath && region.Length == bank.Length,
                "AudioClip 切片的源路径、偏移或长度有误。");
            CheckWave(slice.Decoded!, 1, 44100, 16, [0x23, 0x01, 0xFE, 0xFF]);
            Check(File.ReadAllBytes(resourcePath).SequenceEqual(packed), "源 .resource 字节发生变化。");
        });

        LegacyAudio.Output Decode(string stem, byte[] bank)
        {
            string file = Path.Combine(directory, stem + ".fsb");
            File.WriteAllBytes(file, bank);
            return LegacyAudio.Decode(file, Path.GetFileName(file), "FSB5", default);
        }

        void Fails(string stem, byte[] bank)
        {
            try { Decode(stem, bank); }
            catch (InvalidDataException) { return; }
            throw new Exception("损坏或不支持的银行被转换：" + stem);
        }
    }

    private static void WriteString(BinaryWriter writer, string text)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(text);
        writer.Write(bytes.Length);
        writer.Write(bytes);
        while ((writer.BaseStream.Position & 3) != 0) writer.Write((byte)0);
    }

    internal static byte[] Bank(uint codec, uint rateCode, uint channelsCode, uint samples, byte[] body,
        byte[]? metadata = null, uint version = 1, uint flags = 0)
    {
        int baseSize = version == 0 ? 64 : 60;
        int headerSize = 8 + (metadata?.Length ?? 0);
        byte[] bank = new byte[baseSize + headerSize + body.Length];
        "FSB5"u8.CopyTo(bank);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(4), version);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(12), (uint)headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(20), (uint)body.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(24), codec);
        if (version == 1) BinaryPrimitives.WriteUInt32LittleEndian(bank.AsSpan(32), flags);
        ulong descriptor = ((ulong)samples << 34) | (channelsCode << 5) | (rateCode << 1);
        if (metadata != null)
        {
            descriptor |= 1;
            metadata.CopyTo(bank, baseSize + 8);
        }
        BinaryPrimitives.WriteUInt64LittleEndian(bank.AsSpan(baseSize), descriptor);
        body.CopyTo(bank, baseSize + headerSize);
        return bank;
    }

    private static byte[] Chunk(uint type, byte[] data)
    {
        byte[] chunk = new byte[4 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(chunk, (type << 25) | ((uint)data.Length << 1));
        data.CopyTo(chunk, 4);
        return chunk;
    }

    private static byte[] Setup(uint crc)
    {
        byte[] id = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(id, crc);
        return Chunk(11, id);
    }

    private static byte[] Words(short[] samples)
    {
        byte[] words = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(words.AsSpan(i * 2), samples[i]);
        return words;
    }

    private static ReadOnlySpan<byte> FirstAudioPacket(byte[] ogg)
    {
        int cursor = 0, packet = 0;
        while (cursor < ogg.Length)
        {
            int segments = ogg[cursor + 26];
            int body = cursor + 27 + segments;
            int length = 0;
            for (int i = 0; i < segments; i++)
            {
                int size = ogg[cursor + 27 + i];
                length += size;
                if (size == 255) continue;
                if (packet++ == 3) return ogg.AsSpan(body, length);
                body += length;
                length = 0;
            }
            cursor = body + length;
        }
        throw new Exception("找不到重封装后的 Vorbis 音频包。");
    }

    private static void CheckWave(byte[] wave, int channels, int rate, int bits, byte[] data, int format = 1)
    {
        Check(wave.AsSpan().StartsWith("RIFF"u8) && wave.AsSpan(8).StartsWith("WAVE"u8), "不是标准 WAV。");
        Check(BinaryPrimitives.ReadUInt16LittleEndian(wave.AsSpan(20)) == format, "WAV 样点格式有误。");
        Check(BinaryPrimitives.ReadUInt16LittleEndian(wave.AsSpan(22)) == channels, "WAV 声道数有误。");
        Check(BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(24)) == rate, "WAV 采样率有误。");
        Check(BinaryPrimitives.ReadUInt16LittleEndian(wave.AsSpan(34)) == bits, "WAV 采样位数有误。");
        Check(BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(40)) == data.Length, "WAV 样点数据长度有误。");
        Check(wave.AsSpan(44, data.Length).SequenceEqual(data), "WAV 样点数据有误。");
    }

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new Exception(message);
    }
}
