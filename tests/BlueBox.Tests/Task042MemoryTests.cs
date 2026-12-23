using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task042MemoryTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task042-memory");

        test("TASK-042 立绘直拷和混合逐字节符合 straight BGRA source-over", () =>
        {
            const int offset = 4;
            byte[] foreground = [81, 54, 19, 210, 3, 11, 250, 255];
            var canvas = new byte[8];
            for (int alpha = 1; alpha <= 255; alpha++)
            for (int existingAlpha = 0; existingAlpha <= 255; existingAlpha++)
            {
                canvas[offset] = 231;
                canvas[offset + 1] = 18;
                canvas[offset + 2] = 50;
                canvas[offset + 3] = (byte)existingAlpha;
                int weight = alpha * 255 + existingAlpha * (255 - alpha);
                MultiLayerPortraitComposer.BlendPixel(canvas, offset, foreground, offset, alpha);
                for (int channel = 0; channel < 3; channel++)
                {
                    int previous = channel == 0 ? 231 : channel == 1 ? 18 : 50;
                    long sum = (long)foreground[offset + channel] * alpha * 255 + (long)previous * existingAlpha * (255 - alpha);
                    Require(canvas[offset + channel] == (sum + weight / 2) / weight, "直拷或半透明混合改变了颜色舍入。");
                }
                Require(canvas[offset + 3] == (weight + 127) / 255 && canvas.AsSpan(0, offset).IndexOfAnyExcept((byte)0) < 0,
                    "透明度或相邻像素发生变化。");
            }
        });

        test("TASK-042 JPEG 头少于三个字节时返回格式错误", () =>
        {
            string path = Path.Combine(Folder(work, "short-jpg"), "truncated.jpg");
            byte[] magic = [0xff, 0xd8, 0xff];
            for (int count = 0; count < magic.Length; count++)
            {
                File.WriteAllBytes(path, magic.AsSpan(0, count));
                Throws<InvalidDataException>(() => MultiLayerPortraitComposer.ReadHeader(path, default));
            }
        });

        test("TASK-042 整理长文件名保留 Unicode 边界并登记复制内容的实际哈希", () =>
        {
            var project = Project(work, "organize");
            string name = new string('a', 114) + "\U0001f680" + new string('b', 28) + ".png";
            string raw = Path.Combine(project.Root, "raw.png");
            byte[] payload = Enumerable.Range(0, 350_000).Select(i => unchecked((byte)(31 * i))).ToArray();
            File.WriteAllBytes(raw, payload);
            string digest = SafeFiles.HashFile(raw);
            project.Assets.Add(new()
            {
                Id = "image", Name = name, RawPath = raw, PreviewPath = raw, Package = "fixture",
                Kind = "image", Category = "背景", Sha256 = digest, DecodedSize = payload.Length,
            });
            var report = ProjectOrganizer.Run(project, allowExternalMediaTools: false);
            string organizedRoot = Path.Combine(project.Root, ProjectOrganizer.Folder);
            Require(report.Assets == 1, "整理输出失败。");
            string output = Directory.EnumerateFiles(organizedRoot, "*.png", SearchOption.AllDirectories).Single();
            Require(Path.GetFileName(output) == new string('a', 114) + ".png", "文件名在 115 个 UTF-16 码元处留下了半个代理对。");
            Require(File.ReadAllBytes(output).AsSpan().SequenceEqual(payload) && SafeFiles.HashFile(output) == digest, "整理副本与来源字节或哈希不同。");
            using var marker = JsonDocument.Parse(File.ReadAllText(Path.Combine(organizedRoot, ".generated.json")));
            Require(marker.RootElement.GetProperty("asset:" + Path.GetRelativePath(organizedRoot, output)).GetString() == digest,
                "整理登记未保存同一次复制的实际哈希。");
        });

        test("TASK-042 区间复制和来源指纹复用有界缓冲并保留校验契约", () =>
        {
            string home = Folder(work, "copy");
            string source = Path.Combine(home, "source.bin");
            string target = Path.Combine(home, "target.bin");
            byte[] bytes = Enumerable.Range(0, 400_000).Select(i => unchecked((byte)i)).ToArray();
            File.WriteAllBytes(source, bytes);
            var project = new ProjectDocument();
            _ = SafeFiles.CopyRange(source, 5, bytes.Length - 8, target, default, 0xff);
            ExtractionService.Fingerprint(project, source, default);
            long before = GC.GetAllocatedBytesForCurrentThread();
            string digest = SafeFiles.CopyRange(source, 5, bytes.Length - 8, target, default, 0xff);
            ExtractionService.Fingerprint(project, source, default);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Require(allocated < 400_000, $"单次区间复制或来源哈希仍反复分配大数组，分配 {allocated:N0} 字节。");
            byte[] expected = bytes.AsSpan(5, bytes.Length - 8).ToArray();
            for (int i = 0; i < expected.Length; i++) expected[i] ^= 0xff;
            Require(digest == Digest(expected) && File.ReadAllBytes(target).AsSpan().SequenceEqual(expected) &&
                project.SourceFingerprints[source] == Digest(bytes), "复制哈希、输出或来源指纹不完整。");
            bytes[0] ^= 0xff;
            File.WriteAllBytes(source, bytes);
            Throws<IOException>(() => ExtractionService.Fingerprint(project, source, default));
        });

        test("TASK-042 截断 Ogg/Opus 分页、分段表和数据返回未通过校验", () =>
        {
            byte[] header = new byte[29];
            "OggS"u8.CopyTo(header);
            header[5] = 2;
            header[26] = 2;
            header[27] = 19;
            header[28] = 3;
            foreach (int length in new[] { 0, 3, 26, 27, 28, 29 })
            {
                byte[] incomplete = header.AsSpan(0, length).ToArray();
                using var baseProbe = new MemoryStream(incomplete);
                using var digestProbe = new MemoryStream(incomplete);
                using var opusProbe = new MemoryStream(incomplete);
                Require(!AudioProof.HasSupportedHeader(baseProbe) && AudioProof.MediaDigest(digestProbe, default) == null &&
                    OpusAudioProof.VerifiedDigest(opusProbe, default) == null, "残缺的 Ogg 数据被误认为可播放。");
            }

            byte[] wave = GameAudioPorts.MakeWave([1, 2], 1, 8000, 8);
            using var valid = new MemoryStream(wave);
            Require(AudioProof.MediaDigest(valid, default) == Digest(wave), "完整 PCM 的指纹与来源不符。");
        });

        test("TASK-131 WAV IMA ADPCM blocks, partial endings, fact counts and strict PCM boundary", () =>
        {
            // Independent RIFF fixtures include one complete block and one shorter
            // final block; the fact count excludes one padded sample frame.
            foreach (int channels in new[] { 1, 2 })
            {
                int align = channels == 1 ? 16 : 24;
                int tail = channels == 1 ? 6 : 16;
                int samplesPerBlock = 1 + 2 * (align - 4 * channels) / channels;
                int factSamples = samplesPerBlock + 2 * (tail - 4 * channels) / channels;
                byte[] wave = new byte[60 + align + tail];
                "RIFF"u8.CopyTo(wave);
                Put32(4, wave.Length - 8);
                "WAVEfmt "u8.CopyTo(wave.AsSpan(8));
                Put32(16, 20);
                Put16(20, 0x11);
                Put16(22, channels);
                Put32(24, 8000);
                Put32(28, 8000 * align / samplesPerBlock);
                Put16(32, align);
                Put16(34, 4);
                Put16(36, 2);
                Put16(38, samplesPerBlock);
                "fact"u8.CopyTo(wave.AsSpan(40));
                Put32(44, 4);
                Put32(48, factSamples);
                "data"u8.CopyTo(wave.AsSpan(52));
                Put32(56, align + tail);
                wave[60 + 4 * channels] = 0xAB;
                wave[60 + align + 4 * channels] = 0x21;
                using (var valid = new MemoryStream(wave))
                    Require(AudioProof.MediaDigest(valid, default) == Digest(wave) &&
                        ScriptAudioProof.VerifiedDigest(valid, default, out string? extension) == Digest(wave) && extension == ".wav" &&
                        !AudioProof.CompletePcm(valid, default), "合法 IMA ADPCM 音轨未保留指纹或混入 PCM 路径。");

                foreach (var (offset, value) in new[]
                {
                    (62, (byte)89), (60 + align + 3, (byte)1), (38, (byte)0),
                    (48, (byte)1), (48, (byte)255), (40, (byte)'x')
                })
                {
                    byte[] invalid = (byte[])wave.Clone();
                    invalid[offset] = value;
                    using var stream = new MemoryStream(invalid);
                    Require(AudioProof.MediaDigest(stream, default, out var reason) == null && reason != null,
                        "损坏的 IMA ADPCM 块头、fact 或格式被当作有效音轨。");
                }
                using var truncated = new MemoryStream(wave[..^1]);
                Require(AudioProof.MediaDigest(truncated, default) == null, "截断 IMA ADPCM RIFF 通过验真。");

                void Put16(int offset, int value) => BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(offset), (ushort)value);
                void Put32(int offset, int value) => BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(offset), (uint)value);
            }
        });

        test("TASK-042 试听校验完整 MP3/WMA 并拒绝截断，单次分配低于媒体长度", () =>
        {
            var project = Project(work, "audio");
            CreateMp3(Path.Combine(project.Root, "track.mp3"), frameCount: 36_000);
            CreateWma(Path.Combine(project.Root, "track.wma"), totalBytes: 16 * 1024 * 1024);
            foreach (string extension in new[] { ".mp3", ".wma" })
            {
                string path = Path.Combine(project.Root, "track" + extension);
                var (proof, asset) = AudioFixture(project, path);
                using (proof.OpenVerifiedPreview(path, asset, false, true, new(project))) { }
                long before = GC.GetAllocatedBytesForCurrentThread();
                using (var audio = proof.OpenVerifiedPreview(path, asset, false, true, new(project)))
                    Require(audio.Length == asset.DecodedSize && audio.Position == 0, "可验证音轨未从开头返回。");
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Require(allocated < asset.DecodedSize / 4, $"{extension} 试听校验分配了 {allocated:N0} 字节。");

                using (var shortened = new FileStream(path, FileMode.Open, FileAccess.Write))
                    shortened.SetLength(shortened.Length - 1);
                (proof, asset) = AudioFixture(project, path);
                Throws<InvalidDataException>(() =>
                {
                    using var invalid = proof.OpenVerifiedPreview(path, asset, false, true, new(project));
                });
            }
        });

        test("TASK-042 流式 MPEG 帧边界校验与原解码保持 ID3 和 Info 行为一致", () =>
        {
            var frames = new byte[417 * 2];
            new byte[] { 0xff, 0xfb, 0x92, 0x64 }.CopyTo(frames, 0);
            new byte[] { 0xff, 0xfb, 0x90, 0x64 }.CopyTo(frames, 417);
            "Info"u8.CopyTo(frames.AsSpan(36));
            BinaryPrimitives.WriteUInt32BigEndian(frames.AsSpan(40), 3);
            BinaryPrimitives.WriteUInt32BigEndian(frames.AsSpan(44), 1);
            BinaryPrimitives.WriteUInt32BigEndian(frames.AsSpan(48), (uint)frames.Length);
            byte[] footer = new byte[128];
            "TAG"u8.CopyTo(footer);
            byte[] tagged = [.. "ID3"u8, 4, 0, 16, 0, 0, 0, 1, 7, .. new byte[10], .. frames, .. footer];
            var desynchronized = (byte[])frames.Clone();
            desynchronized[417] = 0;
            var wrongCount = (byte[])frames.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(wrongCount.AsSpan(44), 2);
            foreach (var (payload, valid) in new[] { (frames, true), (tagged, true), (frames[..^1], false), (desynchronized, false), (wrongCount, false) })
            {
                using var stream = new MemoryStream(payload);
                Require(MpegAudioFrames.Valid(payload, default) == valid && MpegAudioFrames.Valid(stream, default) == valid,
                    "流式读取改变了合法或损坏的 MPEG 帧链判据。");
            }
        });

        test("TASK-042 只读导入保留有效清单与台词并忽略截断尾行", () =>
        {
            string home = Folder(work, "legacy");
            string audio = Path.Combine(home, "voice.wav");
            string manifest = Path.Combine(home, "manifest.jsonl");
            string dialogue = Path.Combine(home, "台词与语音关联.jsonl");
            File.WriteAllBytes(audio, GameAudioPorts.MakeWave([1, 2], 1, 8000, 8));
            string asset = JsonSerializer.Serialize(new { raw = audio, name = "voice.wav" });
            string row = JsonSerializer.Serialize(new { id = "line", original = "完整台词", speaker = "说话人", voiceAssets = new[] { new { path = audio } } });
            File.WriteAllText(manifest, asset + "\n{\"raw\":");
            File.WriteAllText(dialogue, row + "\n{\"id\":");
            var project = ProjectRepository.OpenForBrowse(home);
            Require(project.Document.Imported && project.Assets.Single().RawPath == audio &&
                project.Lines.Single().VoicePaths.SequenceEqual([audio]) && project.Lines[0].Speaker == "说话人", "截断尾行污染了先前可用记录。");
            File.WriteAllText(manifest, asset + "\n{\"raw\":\n" + asset);
            Throws<JsonException>(() => ProjectRepository.Open(home));
            File.WriteAllText(manifest, asset);
            File.WriteAllText(dialogue, row + "\n{\"id\":\n" + row);
            Throws<JsonException>(() => ProjectRepository.Open(home));
        });

        test("TASK-042 Bruns 原文件和 UM3 按块提取，文件与来源哈希逐字节一致", () =>
        {
            string source = Folder(work, "bruns-source");
            string voice = Folder(source, "voice");
            string output = Path.Combine(work, "bruns-output");
            byte[] plain = Enumerable.Range(0, 410_345).Select(i => unchecked((byte)i)).ToArray();
            byte[] ogg = Enumerable.Range(0, 300_311).Select(i => unchecked((byte)(13 * i))).ToArray();
            "OggS"u8.CopyTo(ogg);
            byte[] um3 = (byte[])ogg.Clone();
            for (int i = 0; i < 2048; i++) um3[i] ^= 0xff;
            string original = Path.Combine(voice, "keep.bin"), wrapped = Path.Combine(voice, "wrapped.um3");
            File.WriteAllBytes(original, plain);
            File.WriteAllBytes(wrapped, um3);
            var extracted = new ExtractionService().Extract(new()
            {
                Root = source, Title = "Bruns 样本", Engine = "Bruns", EngineId = "bruns", CanExtract = true,
                Packages = [original, wrapped], EstimatedEntries = 2
            }, output, enableSemantic: false);
            Require(extracted.Assets.Count == 2, "Bruns 提取缺少资源。");
            foreach (var (assetName, bytes, originalPath, sourceBytes) in
                new[] { ("keep.bin", plain, original, plain), ("wrapped.ogg", ogg, wrapped, um3) })
            {
                var asset = extracted.Assets.Single(record => record.Name == assetName);
                Require(asset.StoredSize == sourceBytes.Length && asset.DecodedSize == bytes.Length &&
                    asset.Sha256 == Digest(bytes) && SafeFiles.HashFile(asset.RawPath) == asset.Sha256 &&
                    File.ReadAllBytes(asset.RawPath).SequenceEqual(bytes) && SafeFiles.HashFile(originalPath) == Digest(sourceBytes) &&
                    extracted.Document.SourceFingerprints[originalPath] == Digest(sourceBytes), "Bruns 输出或原始指纹有变化。");
            }
        });

        test("TASK-042 Softpal 在分配超限 TEXT.DAT、FILE.DAT 和 SCRIPT.SRC 之前拒绝", () =>
        {
            foreach ((string sample, long size) in new (string, long)[]
            {
                ("TEXT.DAT", 128L * 1024 * 1024 + 1),
                ("FILE.DAT", 64L * 1024 * 1024 + 17),
                ("SCRIPT.SRC", 64L * 1024 * 1024 + 1),
            })
            {
                var project = Project(work, sample);
                Add(project, "TEXT.DAT", [.. "_TEXT_LIST__"u8, 0, 0, 0, 0]);
                Add(project, "FILE.DAT", [.. "_FILE_LIST__"u8, 0, 0, 0, 0]);
                Add(project, "SCRIPT.SRC", [.. "Sv20"u8, 0, 0, 0, 0, 0, 0, 0, 0]);
                string oversized = Path.Combine(project.Root, sample);
                using (var stream = new FileStream(oversized, FileMode.Open, FileAccess.Write)) stream.SetLength(size);
                long before = GC.GetAllocatedBytesForCurrentThread();
                var error = Throws<InvalidDataException>(() => new SoftpalText().Extract(project));
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Require(allocated < 4 * 1024 * 1024 && error.Message.Contains("上限", StringComparison.Ordinal),
                    $"{sample} 在边界校验前分配数 MiB，或诊断未指出文件读取上限。");
            }
        });

        test("TASK-042 Softpal 保留正常 mix 配音并跳过超限清单", () =>
        {
            var project = Project(work, "softpal-mix");
            Add(project, "TEXT.DAT", [.. "_TEXT_LIST__"u8, 1, 0, 0, 0, 1, 0, 0, 0, .. "line"u8, 0]);
            var fileTable = new byte[16 + 32 * 2];
            "_FILE_LIST__"u8.CopyTo(fileTable);
            BinaryPrimitives.WriteInt32LittleEndian(fileTable.AsSpan(12), 2);
            "VO_fixture"u8.CopyTo(fileTable.AsSpan(48));
            Add(project, "FILE.DAT", fileTable);
            using var code = new MemoryStream();
            using (var instructions = new BinaryWriter(code, Encoding.UTF8, leaveOpen: true))
            {
                instructions.Write("Sv20"u8);
                instructions.Write(0L);
                foreach (int parameter in new[] { 0, 16, 0, 1 })
                {
                    instructions.Write(0x1001f);
                    instructions.Write(parameter);
                }
                instructions.Write(0x10017);
                instructions.Write(0x20002);
                instructions.Write(0);
            }
            Add(project, "SCRIPT.SRC", code.ToArray());
            var mix = new byte[32];
            "member"u8.CopyTo(mix);
            var playlist = Add(project, "VO_fixture.mix", mix);
            var voice = Add(project, "member.wav", GameAudioPorts.MakeWave([1, 2], 1, 8000, 8));
            voice.Kind = "audio";
            _ = new SoftpalText().Extract(project);
            Require(project.Lines.Single().VoicePaths.SequenceEqual([voice.RawPath]), "正常 mix 清单未绑定配音。");
            using (var stream = new FileStream(playlist.RawPath, FileMode.Open, FileAccess.Write))
                stream.SetLength(4L * 1024 * 1024 + 32);
            _ = new SoftpalText().Extract(project);
            Require(project.Lines.Single() is { Original: "line", VoiceStatus: "referenced-resource-missing", VoicePaths.Count: 0 },
                "超限 mix 清单中断了静态台词或错误绑定了配音。");
        });

        test("TASK-042 PGD3 基底链按累计输入限制并在失败后释放预算", () =>
        {
            var project = Project(work, "pgd");
            byte[] baseImage = BaseImage();
            byte[] above = Delta("base.pgd");
            var baseAsset = Add(project, "base.pgd", baseImage);
            var top = Add(project, "top.pgd", above);
            var bounded = new PgdImageSet(project, default, (long)baseImage.Length + above.Length - 1);
            var over = Throws<InvalidDataException>(() => bounded.Decode(top));
            Require(over.Message.Contains("累计", StringComparison.Ordinal), "未使用递归累积输入边界。");
            Require(bounded.Decode(baseAsset).Bgra.SequenceEqual(new byte[] { 3, 5, 7, 255 }), "异常未释放在途输入预算。");
            Require(new PgdImageSet(project).Decode(top).Bgra.SequenceEqual(new byte[] { 2, 7, 4, 255 }), "合法基底链的像素发生变化。");
        });
    }

    private static string Folder(string path, string name) => Directory.CreateDirectory(Path.Combine(path, name)).FullName;

    private static ProjectSession Project(string work, string folder) =>
        new() { Root = Folder(work, folder), Document = new() { Title = "内存与边界样本" } };

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static AssetRecord Add(ProjectSession project, string name, byte[] bytes)
    {
        string raw = Path.Combine(project.Root, name);
        File.WriteAllBytes(raw, bytes);
        var item = new AssetRecord { Id = name, Name = name, Package = "fixture", RawPath = raw, Sha256 = Digest(bytes), DecodedSize = bytes.Length };
        project.Assets.Add(item);
        return item;
    }

    private static (ScriptAudioProof Proof, AssetRecord Asset) AudioFixture(ProjectSession project, string path) =>
        (new(project.Root, default), new()
        {
            Kind = "audio", RawPath = path, Sha256 = SafeFiles.HashFile(path), DecodedSize = new FileInfo(path).Length,
        });

    private static void CreateMp3(string path, int frameCount)
    {
        using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
        output.Write(new byte[] { (byte)'I', (byte)'D', (byte)'3', 3, 0, 0, 0, 0, 0, 4, 1, 2, 3, 4 });
        byte[] frame = new byte[417];
        new byte[] { 0xff, 0xfb, 0x90, 0x64 }.CopyTo(frame, 0);
        for (int i = 0; i < frameCount; i++) output.Write(frame);
    }

    private static void CreateWma(string path, int totalBytes)
    {
        const int headerBytes = 30 + 78;
        Span<byte> data = stackalloc byte[headerBytes + 50];
        data.Clear();
        Convert.FromHexString("3026B2758E66CF11A6D900AA0062CE6C").CopyTo(data);
        BinaryPrimitives.WriteUInt64LittleEndian(data[16..], headerBytes);
        BinaryPrimitives.WriteInt32LittleEndian(data[24..], 1);
        Convert.FromHexString("9107DCB7B7A9CF118EE600C00C205365").CopyTo(data[30..]);
        BinaryPrimitives.WriteUInt64LittleEndian(data[46..], 78);
        Convert.FromHexString("409E69F84D5BCF11A8FD00805F5C442B").CopyTo(data[54..]);
        Convert.FromHexString("3626B2758E66CF11A6D900AA0062CE6C").CopyTo(data[headerBytes..]);
        BinaryPrimitives.WriteUInt64LittleEndian(data[(headerBytes + 16)..], (ulong)(totalBytes - headerBytes));
        BinaryPrimitives.WriteUInt64LittleEndian(data[(headerBytes + 40)..], 1);
        using var file = File.Create(path);
        file.Write(data);
        file.SetLength(totalBytes);
    }

    private static byte[] Delta(string basis)
    {
        byte[] bytes = new byte[62];
        "PGD3"u8.CopyTo(bytes);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(12), 24);
        Encoding.ASCII.GetBytes(basis).CopyTo(bytes, 14);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(48), 4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(52), 6);
        new byte[] { 0, 4, 1, 1, 2, 3 }.CopyTo(bytes, 56);
        return bytes;
    }

    private static byte[] BaseImage()
    {
        byte[] bytes = new byte[46];
        "GE \0"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(32), 4);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(36), 6);
        new byte[] { 0, 4, 255, 7, 5, 3 }.CopyTo(bytes, 40);
        return bytes;
    }

    private static T Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T error) { return error; }
        throw new Exception($"预期 {typeof(T).Name}。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
