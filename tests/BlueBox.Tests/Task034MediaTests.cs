using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using BlueBox.Core;

internal static class Task034MediaTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "task034-media")).FullName;

        test("TASK-034 decode 自动或显式核验零对齐 PNG 并保留原件", () =>
        {
            for (int count = 0; count <= 7; count++)
            {
                byte[] png = AlignedPng(count);
                Require(MappedPngRepair.Validate(png, default, allowArchivePadding: true), "对齐 PNG 样本未通过基线核验。");
                string input = Path.Combine(folder, $"padded-{count}.raw");
                string output = Path.Combine(folder, $"decoded-{count}.png");
                File.WriteAllBytes(input, png);
                AgentDecoder.Decode(input, output, count % 2 == 0 ? "auto" : "png", default, out var decoded);
                var image = decoded.Single();
                Require(image.Format == "png" && image.Width == 1 && image.Height == 1 && image.Bytes == png.Length &&
                    image.Sha256 == Convert.ToHexString(SHA256.HashData(png)) && File.ReadAllBytes(output).SequenceEqual(png),
                    "解码的 PNG 尺寸、指纹或原件字节与样本不符。");
            }
        });

        test("TASK-034 decode 拒绝 PNG 坏 CRC、坏像素和错误字节尾部", () =>
        {
            foreach (var (name, bytes) in MalformedPngs())
            {
                string input = Path.Combine(folder, name + ".png");
                string output = Path.Combine(folder, name + "-decoded.png");
                File.WriteAllBytes(input, bytes);
                try { AgentDecoder.Decode(input, output, "auto", default); }
                catch (InvalidDataException)
                {
                    Require(!File.Exists(output), "校验错误时生成了解码文件。");
                    continue;
                }
                throw new Exception($"接受了损坏 PNG {name}。");
            }
        });

        test("TASK-034 试提取识别 ZIP 和 zlib 完整条目的对齐 PNG", () =>
        {
            string directory = Directory.CreateDirectory(Path.Combine(folder, "whole")).FullName;
            byte[] png = AlignedPng(5);
            string zip = Path.Combine(directory, "archive.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            {
                archive.CreateEntry("empty");
                using (var entry = archive.CreateEntry("padded.png").Open()) entry.Write(png);
                foreach (var (name, bytes) in MalformedPngs())
                {
                    using var entry = archive.CreateEntry(name + ".png").Open();
                    entry.Write(bytes);
                }
            }
            string zlib = Path.Combine(directory, "compressed.bin");
            File.WriteAllBytes(zlib, Compress(png));
            foreach (var (name, bytes) in MalformedPngs())
                File.WriteAllBytes(Path.Combine(directory, name + ".bin"), Compress(bytes));
            var results = TrialExtractor.Read(new() { Root = directory, EngineId = "unknown" }, [], default).ToArray();
            Require(results.Length == 2 && results.Select(slice => slice.Source).ToHashSet().SetEquals([zip, zlib]) &&
                results.All(slice => slice.Decoded?.SequenceEqual(png) == true), "ZIP/zlib 对齐 PNG 条目遗漏或损坏条目被误收。");
        });

        test("TASK-034 试提取遇到坏 ZIP 目录仍检查其余文件", () =>
        {
            string directory = Directory.CreateDirectory(Path.Combine(folder, "bad-zip")).FullName;
            string zip = Path.Combine(directory, "a-bad.zip");
            using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
            using (var entry = archive.CreateEntry("padded.png").Open()) entry.Write(AlignedPng(5));
            byte[] corrupted = File.ReadAllBytes(zip);
            int centralDirectory = corrupted.AsSpan().IndexOf("PK\x01\x02"u8);
            Require(centralDirectory >= 0, "ZIP 样本缺少中央目录。");
            corrupted[centralDirectory] = 0;
            File.WriteAllBytes(zip, corrupted);
            string remaining = Path.Combine(directory, "b-readable.bin");
            File.WriteAllBytes(remaining, GameAudioPorts.MakeWave([1, 2], 1, 8000, 8));
            List<string> notes = [];
            var found = TrialExtractor.Read(new() { Root = directory, EngineId = "unknown" }, notes, default).ToArray();
            Require(found.Length == 1 && found[0].Source == remaining && notes.Any(note => note.Contains("ZIP 目录", StringComparison.Ordinal)),
                "坏 ZIP 目录中断了其余试提取文件或没有诊断。");
        });

        test("TASK-034 试提取雕刻以 IEND 收尾并验证像素流", () =>
        {
            string directory = Directory.CreateDirectory(Path.Combine(folder, "carve")).FullName;
            byte[] png = AlignedPng(3), bare = png[..^3];
            string path = Path.Combine(directory, "embedded.bin");
            byte[] brokenPixels = MalformedPngs().Single(sample => sample.Name == "bad-pixels").Bytes;
            File.WriteAllBytes(path, [1, 2, 3, .. png, 4, 5, .. brokenPixels, 6]);
            var results = TrialExtractor.Read(new() { Root = directory, EngineId = "unknown" }, [], default).ToArray();
            Require(results.Length == 1 && results[0].Offset == 3 && results[0].Length == bare.Length &&
                results[0].Name.EndsWith(".png", StringComparison.Ordinal), "雕刻范围跨过 IEND 或收录 CRC 正确但像素流无效的数据。");
        });

        test("TASK-034 试提取接受较小 zlib 窗口并拒绝校验和正确的伪造尾部", () =>
        {
            string directory = Directory.CreateDirectory(Path.Combine(folder, "zlib-envelope")).FullName;
            byte[] png = AlignedPng(0), zlib = Compress(png);
            byte[] smaller = zlib.ToArray();
            smaller[0] = 0x58; // DEFLATE with a 8 KiB history window.
            smaller[1] = (byte)((31 - ((smaller[0] << 8) % 31)) % 31);
            using (var native = new ZLibStream(new MemoryStream(smaller), CompressionMode.Decompress))
            using (var verified = new MemoryStream())
            {
                native.CopyTo(verified);
                Require(verified.ToArray().SequenceEqual(png), "较小窗口的 zlib 样本无效。");
            }
            string valid = Path.Combine(directory, "small-window.bin");
            File.WriteAllBytes(valid, smaller);
            byte[] falseTrailer = [.. zlib, 0xcc, .. zlib.AsSpan(zlib.Length - 4)];
            File.WriteAllBytes(Path.Combine(directory, "false-trailer.bin"), falseTrailer);
            File.WriteAllBytes(Path.Combine(directory, "truncated.bin"), zlib[..^2]);
            var found = TrialExtractor.Read(new() { Root = directory, EngineId = "unknown" }, [], default).ToArray();
            Require(found.Length == 1 && found[0].Source == valid && found[0].Decoded?.SequenceEqual(png) == true,
                "试提取漏掉较小窗口或误接受 zlib 的伪造、截断尾部。");
        });

        test("TASK-034 试提取核验 WAV 采样参数与奇数字节边界", () =>
        {
            string directory = Directory.CreateDirectory(Path.Combine(folder, "wave-carve")).FullName;
            byte[] valid = GameAudioPorts.MakeWave([1, 2, 3], 1, 8000, 8);
            byte[] badRate = valid.ToArray();
            badRate.AsSpan(24, 4).Clear();
            byte[] badAlignment = GameAudioPorts.MakeWave([1, 2, 3, 4], 1, 8000, 16);
            BinaryPrimitives.WriteUInt32LittleEndian(badAlignment.AsSpan(40), 3);
            string input = Path.Combine(directory, "embedded-wave.bin");
            File.WriteAllBytes(input, [0, .. badRate, .. valid, .. badAlignment, 0]);
            var results = TrialExtractor.Read(new() { Root = directory, EngineId = "unknown" }, [], default).ToArray();
            Require(results.Length == 1 && results[0].Offset == 1 + badRate.Length && results[0].Length == valid.Length &&
                results[0].Name.EndsWith(".wav", StringComparison.Ordinal), "WAV 采样率、采样对齐或奇数数据的 RIFF 边界核验不符。");
        });

        test("TASK-034 decode 单声道 8-bit NWA 奇数采样输出可核验的 RIFF", () =>
        {
            string input = Path.Combine(folder, "odd-nwa.raw");
            string output = Path.Combine(folder, "odd-nwa.wav");
            byte[] nwa = new byte[47];
            BinaryPrimitives.WriteUInt16LittleEndian(nwa, 1);
            BinaryPrimitives.WriteUInt16LittleEndian(nwa.AsSpan(2), 8);
            BinaryPrimitives.WriteInt32LittleEndian(nwa.AsSpan(4), 8000);
            BinaryPrimitives.WriteInt32LittleEndian(nwa.AsSpan(8), -1);
            BinaryPrimitives.WriteInt32LittleEndian(nwa.AsSpan(20), 3);
            new byte[] { 12, 44, 66 }.CopyTo(nwa, 44);
            File.WriteAllBytes(input, nwa);
            AgentDecoder.Decode(input, output, "auto", default, out var decoded);
            var audio = decoded.Single();
            byte[] wave = File.ReadAllBytes(output);
            using var stream = new MemoryStream(wave);
            Require(audio.Format == "wav" && audio.SampleFrames == 3 && wave.AsSpan(44).SequenceEqual(new byte[] { 12, 44, 66, 0 }) &&
                ScriptAudioProof.VerifiedDigest(stream, default) == audio.Sha256, "奇数 PCM 缺少 RIFF 对齐填充或音轨核验失败。");
        });

        test("TASK-034 decode 将已核验 PSB v2/v3 场景输出为未改写的脚本", () =>
        {
            foreach (int version in new[] { 2, 3 })
            {
                byte[] scene = PsbScenarioTests.ScenarioFixture(version);
                string input = Path.Combine(folder, $"chapter-{version}.scn");
                string output = Path.Combine(folder, $"scene-{version}");
                File.WriteAllBytes(input, scene);
                AgentDecoder.Decode(input, output, version == 2 ? "auto" : "psb", default, out var decoded);
                var script = decoded.Single();
                Require(script.Format == "scn" && script.Width == null && script.Height == null && script.RelativePath == Path.GetFileName(input) &&
                    script.Sha256 == Convert.ToHexString(SHA256.HashData(scene)) && File.ReadAllBytes(Path.Combine(output, script.RelativePath)).SequenceEqual(scene),
                    "编译态场景导出类型、指纹或原件字节不符。");
            }
        });

        test("TASK-034 decode 自动识别 MDF 场景包装并拒绝损坏的校验尾", () =>
        {
            byte[] scene = PsbScenarioTests.ScenarioFixture(3);
            byte[] wrapped = [.. "mdf\0"u8, 0, 0, 0, 0, .. Compress(scene)];
            BinaryPrimitives.WriteInt32LittleEndian(wrapped.AsSpan(4), scene.Length);
            string input = Path.Combine(folder, "wrapped.scn");
            string output = Path.Combine(folder, "wrapped-output");
            File.WriteAllBytes(input, wrapped);
            AgentDecoder.Decode(input, output, "auto", default, out var decoded);
            var script = decoded.Single();
            Require(script.Format == "scn" && File.ReadAllBytes(Path.Combine(output, script.RelativePath)).SequenceEqual(wrapped),
                "自动识别没有原样保留已核验的 MDF 场景。");

            wrapped[^1] ^= 1;
            File.WriteAllBytes(input, wrapped);
            string rejected = Path.Combine(folder, "wrapped-rejected");
            try { AgentDecoder.Decode(input, rejected, "auto", default); }
            catch (InvalidDataException)
            {
                Require(!Directory.Exists(rejected), "坏校验尾产生了输出。");
                return;
            }
            throw new Exception("带坏校验尾的 MDF 场景未被拒绝。");
        });
    }

    private static byte[] AlignedPng(int padding)
    {
        byte[] image = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [29, 79, 123, 255] }, default);
        byte[] text = [.. "Note\0"u8, .. Enumerable.Repeat((byte)'a', (8 - (image.Length + 12 + 5 + padding) % 8) % 8)];
        return [.. image.AsSpan(0, image.Length - 12), .. Chunk("tEXt"u8, text), .. image.AsSpan(image.Length - 12), .. new byte[padding]];
    }

    private static IEnumerable<(string Name, byte[] Bytes)> MalformedPngs()
    {
        byte[] padded = AlignedPng(5);
        byte[] badCrc = padded.ToArray();
        badCrc[^6] ^= 1;
        byte[] badTail = padded.ToArray();
        badTail[^1] = 1;
        byte[] badPixels = [.. padded.AsSpan(0, 33), .. Chunk("IDAT"u8, Compress([5, 123, 79, 29, 255])), .. Chunk("IEND"u8, [])];
        yield return ("bad-crc", badCrc);
        yield return ("bad-tail", badTail);
        yield return ("short-tail", padded[..^1]);
        yield return ("large-tail", [.. padded, .. new byte[8]]);
        yield return ("truncated-png", padded[..^6]);
        yield return ("bad-pixels", badPixels);
    }

    private static byte[] Chunk(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
        type.CopyTo(chunk.AsSpan(4));
        data.CopyTo(chunk.AsSpan(8));
        uint crc = uint.MaxValue;
        foreach (byte value in chunk.AsSpan(4, 4 + data.Length))
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0);
        }
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(chunk.Length - 4), ~crc);
        return chunk;
    }

    private static byte[] Compress(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var encoder = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true)) encoder.Write(bytes);
        return output.ToArray();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
