using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using BlueBox.Core;

internal static class Task034IntakeTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task034-intake", Guid.NewGuid().ToString("N"));

        test("TASK-034 入库 Opus 核验、试听与台词绑定在项目重开后保持一致", () =>
        {
            string staged = Path.Combine(work, "opus-ingest-source");
            string target = Path.Combine(work, "opus-ingest-project");
            byte[] bytes = Opus(continuedComment: true);
            Write(staged, "voice/arrival.data", bytes);
            Write(staged, "start.ks", "欢迎来到港口。\n这行绑定坏音轨。"u8.ToArray());
            var damaged = Opus();
            damaged[^1] ^= 1;
            Write(staged, "voice/bad.opus", damaged);
            DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), new
            {
                schemaVersion = 1,
                dialogue = new[]
                {
                    Line(1, "欢迎来到港口。", "voice/arrival.data"),
                    Line(2, "这行绑定坏音轨。", "voice/bad.opus")
                }
            });

            var imported = Ingest(staged, target, work);
            var browsing = ProjectRepository.OpenForBrowse(target);
            var output = ProjectRepository.OpenForOutput(target);
            var verified = output.Assets.Single(asset => asset.Id == "voice/arrival.data");
            var first = output.Lines[0];
            Require(verified.Kind == "audio" && verified.ExternalMediaFormat == "opus" && verified.MediaExtension == ".opus" &&
                Path.GetExtension(verified.PreviewPath) == ".opus" && File.ReadAllBytes(verified.RawPath).SequenceEqual(bytes) &&
                first.ExternalVoiceAssetId == verified.Id && first.ExternalVoiceSha256 == verified.Sha256 &&
                first.VoicePaths.SequenceEqual([verified.PreviewPath]) && output.Document.VoiceLinks == 1,
                "入库未保留有效 Opus、实际媒体后缀或已核验台词关联。");
            using (var preview = ProjectRepository.OpenAudioForPreview(browsing, browsing.Lines[0], first.VoicePaths.Single()))
                Require(preview.Length == bytes.Length && preview.ReadByte() == 'O', "重开后未通过试听校验。");
            Require(output.Assets.Single(asset => asset.Id == "voice/bad.opus") is { Kind: "other", Error.Length: > 0 } &&
                output.Lines[1] is { VoicePaths.Count: 0, VoiceStatus: "missing-reference" } &&
                imported.Warnings.Any(warning => warning.Contains("voice/bad.opus", StringComparison.Ordinal)),
                "坏 CRC 的音轨被提升为可播或没有记录诊断。");

            // Replace both project copies with a different, independently valid stream of exactly the same length.
            byte[] replacement = Opus(continuedComment: true, serial: 574);
            File.WriteAllBytes(verified.RawPath, replacement);
            File.WriteAllBytes(verified.PreviewPath, replacement);
            Require(ProjectRepository.OpenForOutput(target).Lines[0] is { VoicePaths.Count: 0, VoiceStatus: "missing-reference" },
                "出库接受了已被替换但同长度的 Opus。");
            try
            {
                using var preview = ProjectRepository.OpenAudioForPreview(browsing, browsing.Lines[0], first.VoicePaths.Single());
                throw new Exception("试听接受了已被替换但同长度的 Opus。");
            }
            catch (InvalidDataException) { }
        });

        test("TASK-034 补丁在同次发布中绑定新增 Opus，并拒绝结构伪造", () =>
        {
            string staged = Path.Combine(work, "opus-patch-source");
            string seed = Path.Combine(work, "opus-patch-seed");
            string target = Path.Combine(work, "opus-patch-project");
            Write(seed, "start.ks", "补提第一句。\n坏音轨也有来源文本。"u8.ToArray());
            _ = Ingest(seed, target, work);
            Write(staged, "voice/new.opus", Opus());
            Write(staged, "voice/fake.opus", Opus(wrongTags: true));
            DataJson.Save(Path.Combine(staged, "patch-manifest.json"), new
            {
                schemaVersion = 1,
                addAssets = new[] { new { path = "voice/new.opus" }, new { path = "voice/fake.opus" } },
                addDialogue = new[] { Line(1, "补提第一句。", "voice/new.opus"), Line(2, "坏音轨也有来源文本。", "voice/fake.opus") }
            });
            var applied = CoExtractionPatchService.Patch(target, staged, work);
            var output = ProjectRepository.OpenForOutput(target);
            var valid = output.Assets.Single(asset => asset.Name == "voice/new.opus");
            Require(applied.AddedDialogue == 2 && applied.AddedAssets == 2 && output.Document.VoiceLinks == 1 &&
                valid is { Kind: "audio", ExternalMediaFormat: "opus" } &&
                output.Lines[0].ExternalVoiceAssetId == valid.Id && output.Lines[0].VoicePaths.SequenceEqual([valid.RawPath]) &&
                output.Lines[1] is { VoicePaths.Count: 0, VoiceStatus: "missing-reference" } &&
                output.Assets.Single(asset => asset.Name == "voice/fake.opus").Error.Length > 0,
                "补丁未发布已验证的新增音轨关联，或接纳了伪造的 OpusTags。");
        });

        test("TASK-034 Opus 拒绝 CRC 正确但头、页序、分段、时长或音频包无效的流", () =>
        {
            string staged = Path.Combine(work, "bad-opus-source");
            string target = Path.Combine(work, "bad-opus-project");
            Write(staged, "control.ogg", Opus());
            Write(staged, "tags.opus", Opus(wrongTags: true));
            Write(staged, "vendor.opus", Opus(badVendorLength: true));
            Write(staged, "sequence.opus", Opus(audioPageNumber: 3));
            Write(staged, "continuation.opus", Opus(audioFlags: 5));
            Write(staged, "early-end.opus", Opus(noAudio: true));
            Write(staged, "missing-end.opus", Opus(audioFlags: 0));
            Write(staged, "head.opus", Opus(channels: 0));
            Write(staged, "duration.opus", Opus(audioGranule: 0));
            Write(staged, "frame.opus", Opus(packet: [0xfb, 0]));
            Write(staged, "extra.opus", [.. Opus(), 0]);
            var ingested = Ingest(staged, target, work);
            var project = ProjectRepository.OpenForOutput(target);
            var control = project.Assets.Single(asset => asset.Id == "control.ogg");
            Require(control is { Kind: "audio", ExternalMediaFormat: "opus", MediaExtension: ".opus" } &&
                project.Assets.Where(asset => asset != control).All(asset => asset is { Kind: "other", Error.Length: > 0 }) &&
                ingested.Warnings.Count == 10, "伪造 Ogg/Opus 被提升为音频，或者已知有效对照未通过校验。");
            using var file = File.OpenRead(control.RawPath);
            try
            {
                _ = ExternalMediaProbe.Inspect(file, control.Name, new string('0', 64), default);
                throw new Exception("入库探针接受了与 Opus 原始字节不符的 SHA-256。");
            }
            catch (InvalidDataException) { }
        });

        test("TASK-034 Opus 支持非整数采样率换算的尾页单样本舍入", () =>
        {
            string staged = Path.Combine(work, "opus-rounding-source");
            string target = Path.Combine(work, "opus-rounding-project");
            Write(staged, "rounded.opus", Opus(audioGranule: 1921, inputRate: 44100, firstAudioGranule: 960));
            Write(staged, "overshoot.opus", Opus(audioGranule: 1922, inputRate: 44100, firstAudioGranule: 960));
            Write(staged, "integer-rate.opus", Opus(audioGranule: 1921, firstAudioGranule: 960));
            Write(staged, "interior.opus", Opus(audioGranule: 1919, inputRate: 44100, firstAudioGranule: 959));
            _ = Ingest(staged, target, work);
            var assets = ProjectRepository.OpenForOutput(target).Assets;
            Require(assets.Single(asset => asset.Id == "rounded.opus") is { Kind: "audio", ExternalMediaFormat: "opus" } &&
                assets.Where(asset => asset.Id != "rounded.opus").All(asset => asset is { Kind: "other", Error.Length: > 0 }),
                "尾页单样本舍入未获支持，或者超限、整数比率及内部时间戳校验放松过度。");
        });

        test("TASK-034 入库保留 PSB v2/v3 剧本、拒绝损坏结构，并继续解码 LZ4 E-mote", () =>
        {
            string staged = Path.Combine(work, "scripts-source");
            string target = Path.Combine(work, "scripts-project");
            var sceneV2 = PsbScenarioTests.ScenarioFixture(2);
            var sceneV3 = PsbScenarioTests.ScenarioFixture(3);
            Write(staged, "scn/v2.scn", sceneV2);
            Write(staged, "scn/v3.ks.scn", sceneV3);
            Write(staged, "scn/lz4.scn", Lz4(sceneV3));
            Write(staged, "scn/cut.scn", sceneV3[..44]);
            Write(staged, "models/pose.psb", Task027PipelineTests.AffineFixture());
            _ = Ingest(staged, target, work);
            var project = ProjectRepository.OpenForOutput(target);
            var verified = project.Assets.Where(asset => asset.Kind == "script").ToArray();
            Require(verified.Length == 3 && verified.All(asset => asset is { ExternalMediaFormat: "script-binary", Error.Length: 0 }) &&
                verified.All(asset => asset.Sha256 == SafeFiles.HashFile(Path.Combine(staged, asset.Id))) &&
                project.Assets.Single(asset => asset.Id == "scn/cut.scn").Error.Length > 0 &&
                project.Assets.Any(asset => asset.ExternalParentAssetId == "models/pose.psb" && asset.Width > 0),
                "PSB 场景仍被作为图集而拒绝、无效场景被接纳、或 LZ4 模型丢失了纹理。");
        });

        test("TASK-034 入库原生支持的旧式与 RPC2 Ren'Py 模块及 TLG5", () =>
        {
            string staged = Path.Combine(work, "parity-source");
            string target = Path.Combine(work, "parity-project");
            // Protocol 2 Ren'Py AST with a metadata version and an empty body.
            byte[] legacy = Deflate([0x80, 2, .. "}X"u8, 7, 0, 0, 0, .. "versionK\x01s]"u8, 0x86, (byte)'.']);
            Write(staged, "module.RPYMC", legacy);
            Write(staged, "module.rpymc.bin", Rpc2(legacy));
            Write(staged, "fake.rpymc", Deflate("not an AST"u8.ToArray()));
            Write(staged, "still.tlg", [.. "TLG5.0\0raw\x1a"u8, 3, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 18, 0, 0, 0,
                1, 1, 0, 0, 0, 3, 1, 1, 0, 0, 0, 7, 1, 1, 0, 0, 0, 12]);
            _ = Ingest(staged, target, work);
            var assets = ProjectRepository.OpenForOutput(target).Assets;
            Require(assets.Single(asset => asset.Id == "module.RPYMC") is { Kind: "script", ExternalMediaFormat: "script-binary" } &&
                assets.Single(asset => asset.Id == "module.rpymc.bin") is { Kind: "script", ExternalMediaFormat: "script-binary" } &&
                assets.Single(asset => asset.Id == "fake.rpymc") is { Kind: "other", Error.Length: > 0 } &&
                assets.Single(asset => asset.Id == "still.tlg") is { Kind: "image", MediaExtension: ".png", CanPreview: true },
                "旧式或 RPC2 RPymc 未按原生 AST 规则入库，或者 TLG5 未转成可用 PNG。");
        });
    }

    private static object Line(int number, string original, string voiceRelativePath) =>
        new { sourceScript = "start.ks", sourceLine = number, speaker = "引航员", original, voiceRelativePath };

    private static ExternalIngest.Result Ingest(string source, string target, string portable) =>
        ExternalIngest.Run(ExternalIngest.Prepare(source, target, portable, null, null, null, null, null, false, true, default), null, default);

    private static void Write(string root, string relative, byte[] bytes)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    internal static byte[] Opus(bool continuedComment = false, uint serial = 573, bool wrongTags = false, bool badVendorLength = false,
        uint? audioPageNumber = null, byte audioFlags = 4, bool noAudio = false, byte channels = 1,
        long audioGranule = 960, byte[]? packet = null, uint inputRate = 48000, long? firstAudioGranule = null)
    {
        byte[] id = [.. "OpusHead"u8, 1, channels, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt32LittleEndian(id.AsSpan(12), inputRate);
        byte[] tags = new byte[continuedComment ? 276 : 16];
        (wrongTags ? "FakeTags"u8 : "OpusTags"u8).CopyTo(tags);
        if (badVendorLength) tags[8] = 255;
        using var stream = new MemoryStream();
        stream.Write(Page(2, serial, 0, 0, [(byte)id.Length], id));
        uint next;
        if (continuedComment)
        {
            stream.Write(Page(0, serial, 1, -1, [255], tags.AsSpan(0, 255)));
            stream.Write(Page(1, serial, 2, 0, [(byte)(tags.Length - 255)], tags.AsSpan(255)));
            next = 3;
        }
        else
        {
            stream.Write(Page(noAudio ? (byte)4 : (byte)0, serial, 1, 0, [(byte)tags.Length], tags));
            next = 2;
        }
        if (!noAudio)
        {
            // An Opus CELT 20 ms silence packet, which decodes to 960 samples at 48 kHz.
            byte[] audio = packet ?? [0xf8, 0xff, 0xfe];
            if (firstAudioGranule is { } middle)
                stream.Write(Page(0, serial, next++, middle, [(byte)audio.Length], audio));
            stream.Write(Page(audioFlags, serial, audioPageNumber ?? next, audioGranule, [(byte)audio.Length], audio));
        }
        return stream.ToArray();
    }

    private static byte[] Page(byte flags, uint serial, uint sequence, long granule, byte[] lacing, ReadOnlySpan<byte> body)
    {
        var page = new byte[27 + lacing.Length + body.Length];
        "OggS"u8.CopyTo(page);
        page[5] = flags;
        BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(6), granule);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14), serial);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(18), sequence);
        page[26] = (byte)lacing.Length;
        lacing.CopyTo(page, 27);
        body.CopyTo(page.AsSpan(27 + lacing.Length));
        uint crc = 0;
        foreach (byte value in page)
        {
            crc ^= (uint)value << 24;
            for (int bit = 0; bit < 8; bit++) crc = (crc << 1) ^ ((crc & 0x80000000u) == 0 ? 0u : 0x04c11db7u);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(22), crc);
        return page;
    }

    private static byte[] Deflate(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var zip = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true)) zip.Write(bytes);
        return output.ToArray();
    }

    private static byte[] Rpc2(byte[] legacy)
    {
        var result = new byte[34 + legacy.Length];
        "RENPY RPC2"u8.CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(10), 1);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(14), 34);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(18), legacy.Length);
        legacy.CopyTo(result, 34);
        return result;
    }

    private static byte[] Lz4(byte[] plain)
    {
        // Standard LZ4 frame with one stored block. Descriptor 60 40 has HC 82.
        var framed = new byte[15 + plain.Length];
        new byte[] { 4, 34, 77, 24, 0x60, 0x40, 0x82 }.CopyTo(framed, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(framed.AsSpan(7), (uint)plain.Length | 0x80000000u);
        plain.CopyTo(framed, 11);
        return framed;
    }

    private static void Require(bool condition, string error)
    {
        if (!condition) throw new Exception(error);
    }
}
