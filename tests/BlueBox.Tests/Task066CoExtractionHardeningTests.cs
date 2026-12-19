using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task066CoExtractionHardeningTests
{
    private const string AudioFailure = "WAV、Ogg/Vorbis、Ogg/Opus 或 FLAC 音轨未通过结构与指纹校验";
    private const string HeaderFailure = "WAV/Ogg 头部标识、流参数或首页段表无效";
    private const string VorbisFailure = "Ogg/Vorbis 头、码本或音频帧解码失败：";
    private const string OpusFailure = "Ogg/Opus 页结构、CRC、OpusHead/OpusTags 或音频包校验失败";
    private const string Overlap = "提取暂存目录与原始游戏目录 --source-root 不能相同或互相包含：请先在独立暂存目录导出或解密可核验产物，再执行 ingest 并绑定原游戏目录。";
    private const int ClearPrefix = 0x800;
    private const int SetupEnd = 4160;
    private const int OggHeaderBytes = 27;
    private const string Pending = "待解码资源";
    private const string UnlinkedMessage = "已入库台词尚未关联语音";

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task066")).FullName;
        ScriptWitnessAcceptanceTests.Run(work, test);
        RulesAndDiagnostics(work, test);
        AudioDiagnostics(test);
        DisjointStaging(work, test);
        SkillContract(test);
    }

    private static void RulesAndDiagnostics(string work, Action<string, Action> test)
    {
        test("TASK-066 opaque originals cannot override any verified media category", () =>
        {
            foreach (string category in new[]
            {
                "CG", "CG候选", "立绘", "立绘候选", "背景", "背景候选", "图像部件", "场景图像", "界面", "头像与表情",
                "蒙版", "蒙版候选", "图像", "其他图像", "演出图像", "前景层候选", "背景层候选", "CG 缩略图",
                "SD", "SD图像", "多用途图像", "分层图像", "立绘合成", "本机覆盖图像", "备份版图像", "图像用途待验证",
                "语音", "角色语音", "系统语音", "音乐", "音效", "其他音频", "视频", "cg"
            })
            {
                var rules = LoadRules(work, category);
                foreach (string name in new[] { "bg-eenc.png", "voice-opaque.um3" })
                {
                    var asset = Asset(name, "other", Pending);
                    rules.Apply(asset, "AI 共解", Pending);
                    AssertUnchanged(asset, Pending, category);
                }
            }
        });

        test("TASK-066 media rules require the matching kind and a preview for undecoded images", () =>
        {
            string preview = Path.Combine(work, "verified.png");
            File.WriteAllBytes(preview, Task024ProjectTests.Picture(12));
            foreach (var (kind, destination, name) in new[]
            {
                ("image", "CG", "bg.png"), ("audio", "语音", "voice.ogg"), ("video", "视频", "movie.mp4")
            })
            {
                var rules = LoadRules(work, destination);
                var asset = Asset(name, kind, Pending);
                rules.Apply(asset, "AI 共解", Pending);
                AssertUnchanged(asset, Pending, destination);

                asset.PreviewPath = preview;
                if (kind != "image")
                {
                    rules.Apply(asset, "AI 共解", Pending);
                    AssertUnchanged(asset, Pending, destination);
                }

                string builtIn = kind == "image" ? Pending : "其他资源";
                asset.BrowseCategory = builtIn;
                rules.Apply(asset, "AI 共解", builtIn);
                Require(asset.BrowseCategory == destination && asset.CategoryEvidence == "[规则:kind-guard]",
                    "A verified asset was rejected: " + kind);
            }

            var mislabeled = Asset("bg.png", "image", "其他图像");
            LoadRules(work, "语音").Apply(mislabeled, "AI 共解", "其他图像");
            AssertUnchanged(mislabeled, "其他图像", "语音");
        });

        test("TASK-066 rejected media rule leaves the next eligible retention rule available", () =>
        {
            foreach (string destination in new[] { "源文件留档", "封包原件", Pending, "其他资源", "其他" })
            {
                var rules = LoadRules(work, "CG", destination);
                var asset = Asset("bg-eenc.png", "other", Pending);
                rules.Apply(asset, "AI 共解", Pending);
                Require(asset.BrowseCategory == destination && asset.CategoryEvidence == "[规则:retention]",
                    "The rejected rule blocked a valid retention rule: " + destination);
            }
        });

        test("TASK-066 ingest and diagnose distinguish opaque audio names from verified audio", () =>
        {
            foreach (bool verified in new[] { false, true })
            {
                string home = Path.Combine(work, verified ? "verified-dialogue" : "opaque-dialogue");
                string staged = Directory.CreateDirectory(Path.Combine(home, "staged")).FullName;
                string source = Directory.CreateDirectory(Path.Combine(home, "game")).FullName;
                string output = Path.Combine(home, "output");
                File.WriteAllText(Path.Combine(staged, "scene.txt"), "fixture dialogue\n", new UTF8Encoding(false));
                for (int i = 0; i < 10; i++)
                    File.WriteAllBytes(Path.Combine(staged, $"track-{i:D2}.ogg"),
                        verified ? Task023Fsb5Tests.VorbisTone() : "UM3 opaque track"u8.ToArray());
                File.WriteAllBytes(Path.Combine(staged, "artwork.png"), "EENC opaque image"u8.ToArray());
                File.WriteAllBytes(Path.Combine(staged, "track.um3"), "UM3 opaque track"u8.ToArray());
                DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), new
                {
                    schemaVersion = 1,
                    dialogue = new[] { new { sourceScript = "scene.txt", sourceLine = 1, original = "fixture dialogue", speaker = "A" } }
                });

                var ingest = Invoke("ingest", staged, "--source-root", source, "--output", output, "--quiet");
                Expect(ingest, 2, "ingest");
                Require(ingest.Data.GetProperty("dialogue").GetProperty("storyLines").GetInt32() == 1,
                    "The verified script witness did not produce dialogue.");
                Require(ingest.Json.GetProperty("warnings").EnumerateArray().Any(item =>
                    item.GetString()!.Contains(UnlinkedMessage, StringComparison.Ordinal)) == verified,
                    "Ingest issued the wrong unlinked-audio hint.");

                var diagnose = Invoke("diagnose", output, "--quiet");
                Expect(diagnose, 2, "diagnose");
                Require(diagnose.Data.GetProperty("recommendedActions").EnumerateArray().Any(action =>
                    action.GetProperty("id").GetString() == "link-dialogue-voices") == verified,
                    "The presence of ten .ogg filenames was treated as ten verified audio assets.");
            }
        });
    }

    private static AssetRecord Asset(string name, string kind, string category) => new()
    {
        Name = name, Kind = kind, BrowseCategory = category, BrowseGroup = "original", CategoryEvidence = "built-in"
    };

    private static void AssertUnchanged(AssetRecord asset, string builtIn, string target) =>
        Require(asset.BrowseCategory == builtIn && asset.BrowseGroup == "original" && asset.CategoryEvidence == "built-in",
            $"The rule for {target} incorrectly reclassified {asset.Kind} {asset.Name}.");

    private static OrganizeRules LoadRules(string work, string target, string? fallback = null)
    {
        string path = Path.Combine(work, "test-rules.json");
        var rules = new List<object> { new { id = "kind-guard", priority = 0, targetCategory = target, overrideBuiltin = true } };
        if (fallback != null)
            rules.Add(new { id = "retention", priority = 1, targetCategory = fallback, overrideBuiltin = true });
        DataJson.Save(path, new { schemaVersion = 1, classificationRules = rules });
        return OrganizeRules.Load(work, explicitPath: path);
    }

    private static void AudioDiagnostics(Action<string, Action> test)
    {
        test("TASK-066 valid WAV, Vorbis at 4160-byte boundary, and Opus verify without warnings", () =>
        {
            foreach (var (data, extension) in new[]
            {
                (Task030PatchTests.Wave(), ".wav"), (VorbisWithSetupBoundary(), ".ogg"), (Task034IntakeTests.Opus(), ".opus")
            })
            {
                using var stream = new MemoryStream(data, writable: false);
                string digest = Digest(data);
                Require(ScriptAudioProof.VerifiedDigest(stream, default, out string? detected, out string? reason) == digest &&
                    detected == extension && reason == null,
                    "A valid audio recording failed digest or format verification: " + extension);
                stream.Position = 0;
                Require(ExternalMediaProbe.TryInspect(stream, "sample.um3", digest, default) is { Kind: "audio", Playable: true } media &&
                    media.Extension == extension, "A valid recording was not admitted by its content.");
            }
        });

        test("TASK-066 truncated FLAC reports the specific STREAMINFO or sample verification failure", () =>
        {
            var header = new byte[42];
            "fLaC"u8.CopyTo(header);
            header[4] = 0x80;
            header[7] = 34;
            Require(Reject(header) == AudioFailure + "：FLAC STREAMINFO 或完整采样核验失败。",
                "FLAC rejection lost its stream-specific detail.");
        });

        test("TASK-066 partially decoded 0x800 of 4160 bytes surfaces Ogg page CRC and offset", () =>
        {
            var partial = PartiallyDecodedVorbis();
            int pageOffset = PageLength(partial, 0);
            using var structure = new MemoryStream(partial, writable: false);
            Require(AudioProof.MediaDigest(structure, default, out string? reason) == null && reason != null,
                "The partial setup page passed CRC verification.");
            string message = Reject(partial);
            Require(message == AudioFailure + "：" + reason && message.Contains("CRC", StringComparison.Ordinal) &&
                message.Contains($"页 #1，偏移 0x{pageOffset:X}", StringComparison.Ordinal) &&
                message.Contains($"{pageOffset} 字节", StringComparison.Ordinal), message);
        });

        test("TASK-066 recalculated page CRC still exposes invalid Vorbis setup", () =>
        {
            var partial = PartiallyDecodedVorbis();
            int pageOffset = PageLength(partial, 0);
            MappedOggRepair.RefreshChecksum(partial.AsSpan(pageOffset, SetupEnd - pageOffset));
            using var structure = new MemoryStream(partial, writable: false);
            Require(AudioProof.MediaDigest(structure, default) == Digest(partial), "The corrupt setup fixture did not pass Ogg page/CRC verification.");
            string message = Reject(partial);
            string prefix = AudioFailure + "：" + VorbisFailure;
            Require(message.StartsWith(prefix, StringComparison.Ordinal), message);
            var detail = message.AsSpan(prefix.Length);
            Require(detail.Length is > 0 and <= 96 && detail.IndexOfAny('\\', '\r', '\n') < 0, message);
        });

        test("TASK-066 Ogg continuation diagnostics distinguish truncated page fields, sequence, and EOS", () =>
        {
            var valid = VorbisWithSetupBoundary();
            int pageOffset = PageLength(valid, 0);
            int laceCount = valid[pageOffset + 26];

            var badSerial = valid.ToArray();
            badSerial[pageOffset + 14] ^= 1;
            var badSequence = valid.ToArray();
            badSequence[pageOffset + 18] ^= 1;
            var noEnd = valid.ToArray();
            int last = 0, lastIndex = 0;
            while (last + PageLength(noEnd, last) < noEnd.Length)
            {
                last += PageLength(noEnd, last);
                lastIndex++;
            }
            noEnd[last + 5] &= unchecked((byte)~4);
            MappedOggRepair.RefreshChecksum(noEnd.AsSpan(last));

            foreach (var (data, stage, index, offset) in new[]
            {
                (valid[..(pageOffset + 20)], "页头截断", 1, pageOffset),
                (valid[..(pageOffset + OggHeaderBytes + laceCount - 1)], "段表截断", 1, pageOffset),
                (valid[..(SetupEnd - 1)], "载荷截断", 1, pageOffset),
                (badSerial, "流序列号", 1, pageOffset),
                (badSequence, "页序号", 1, pageOffset),
                (noEnd, "缺少 EOS", lastIndex + 1, noEnd.Length)
            })
            {
                string message = Reject(data);
                Require(message.Contains(stage, StringComparison.Ordinal) &&
                    message.Contains($"页 #{index}，偏移 0x{offset:X}", StringComparison.Ordinal), message);
            }
        });

        test("TASK-066 audio header and Opus failures are reported separately", () =>
        {
            var vorbis = VorbisWithSetupBoundary();
            vorbis[5] = 0;
            Require(Reject(vorbis) == AudioFailure + "：" + HeaderFailure + "。", "Bad Ogg identification did not report a header failure.");

            var opus = Task034IntakeTests.Opus(wrongTags: true);
            Require(Reject(opus) == AudioFailure + "：" + OpusFailure + "。", "Bad OpusTags were not distinguished from a Vorbis error.");
            opus = Task034IntakeTests.Opus();
            opus[OggHeaderBytes + opus[26] + 8] = 0;
            MappedOggRepair.RefreshChecksum(opus.AsSpan(0, PageLength(opus, 0)));
            Require(Reject(opus) == AudioFailure + "：" + OpusFailure + "。", "An invalid OpusHead was not classified as Opus.");
        });

        test("TASK-066 WAV failures identify the RIFF length and fmt/data/sample-alignment problems", () =>
        {
            var wav = Task030PatchTests.Wave();
            var noFormat = wav.ToArray();
            "JUNK"u8.CopyTo(noFormat.AsSpan(12));
            var noData = wav.ToArray();
            "JUNK"u8.CopyTo(noData.AsSpan(36));
            var invalidAlign = wav.ToArray();
            invalidAlign[32] = 3;
            var incompleteSample = wav.ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(incompleteSample.AsSpan(40), wav.Length - 45);
            foreach (var (data, evidence) in new[]
            {
                (wav[..^1], "RIFF"), (noFormat, "fmt"), (noData, "data"), (invalidAlign, "对齐"), (incompleteSample, "对齐")
            })
            {
                string message = Reject(data);
                Require(message.StartsWith(AudioFailure + "：", StringComparison.Ordinal) &&
                    message.Contains(evidence, StringComparison.Ordinal), message);
            }
        });

        test("TASK-066 audio over the verification budget and digest mismatch have distinct errors", () =>
        {
            byte[] wav = Task030PatchTests.Wave();
            using var large = new LargeWav(wav);
            string budget = Rejection(() => _ = ExternalMediaProbe.TryInspect(large, "audio.wav", Digest(wav), default));
            Require(budget == "音轨超过 256 MiB 验证上限。", budget);
            Require(Reject(wav, fingerprint: new string('0', 64)) == AudioFailure + "。", "Digest mismatch lost its stable message.");
        });
    }

    private static string Reject(byte[] data, string? fingerprint = null)
    {
        using var stream = new MemoryStream(data, writable: false);
        return Rejection(() => _ = ExternalMediaProbe.TryInspect(stream, "sample.um3", fingerprint ?? Digest(data), default));
    }

    private static string Rejection(Action check)
    {
        try { check(); }
        catch (InvalidDataException error) { return error.Message; }
        throw new InvalidDataException("The invalid media was not rejected.");
    }

    private sealed class LargeWav(byte[] header) : MemoryStream(header, writable: false)
    {
        public override long Length => 256L * 1024 * 1024 + 1;
    }

    private static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private static int PageLength(byte[] data, int offset)
    {
        int count = data[offset + 26], length = OggHeaderBytes + count;
        foreach (byte lace in data.AsSpan(offset + OggHeaderBytes, count)) length += lace;
        return length;
    }

    private static byte[] VorbisWithSetupBoundary()
    {
        // Extend the vendor string so the setup page ends exactly at the observed 4160-byte boundary.
        var content = Task023Fsb5Tests.VorbisTone();
        int firstLength = PageLength(content, 0), secondLength = PageLength(content, firstLength);
        var second = content.AsSpan(firstLength, secondLength);
        int laces = second[26], commentLength = second[OggHeaderBytes];
        int inserted = SetupEnd - firstLength - secondLength - 1;
        int newCommentLength = commentLength + inserted;
        Require(inserted > 0 && commentLength < 255 && newCommentLength is >= 255 and < 510, "Bad Vorbis setup-boundary fixture.");
        var rebuilt = new byte[content.Length + inserted + 1];
        content.AsSpan(0, firstLength).CopyTo(rebuilt);
        var page = rebuilt.AsSpan(firstLength, SetupEnd - firstLength);
        second[..OggHeaderBytes].CopyTo(page);
        page[26]++;
        page[OggHeaderBytes] = 255;
        page[OggHeaderBytes + 1] = (byte)(newCommentLength - 255);
        second.Slice(OggHeaderBytes + 1, laces - 1).CopyTo(page[(OggHeaderBytes + 2)..]);
        var body = second[(OggHeaderBytes + laces)..];
        var outputBody = page[(OggHeaderBytes + laces + 1)..];
        int vendorBytes = BinaryPrimitives.ReadInt32LittleEndian(body[7..]);
        int afterVendor = 11 + vendorBytes;
        body[..afterVendor].CopyTo(outputBody);
        BinaryPrimitives.WriteInt32LittleEndian(outputBody[7..], vendorBytes + inserted);
        outputBody.Slice(afterVendor, inserted).Fill((byte)'x');
        body[afterVendor..].CopyTo(outputBody[(afterVendor + inserted)..]);
        MappedOggRepair.RefreshChecksum(page);
        content.AsSpan(firstLength + secondLength).CopyTo(rebuilt.AsSpan(SetupEnd));
        return rebuilt;
    }

    private static byte[] PartiallyDecodedVorbis()
    {
        var bytes = VorbisWithSetupBoundary();
        Require(bytes.AsSpan(SetupEnd).StartsWith("OggS"u8), "The synthetic setup page did not end at 4160.");
        bytes.AsSpan(ClearPrefix, SetupEnd - ClearPrefix).Clear();
        return bytes;
    }

    private static void DisjointStaging(string work, Action<string, Action> test)
    {
        foreach (string shape in new[] { "same", "staged-child", "source-child", "manifest-child" })
        {
            test("TASK-066 ingest refuses overlapping source and staging before output: " + shape, () =>
            {
                string home = Path.Combine(work, "overlap-" + shape);
                string parent = Directory.CreateDirectory(Path.Combine(home, "input")).FullName;
                string child = Directory.CreateDirectory(Path.Combine(parent, "nested")).FullName;
                string staged = shape == "staged-child" ? child : parent;
                string source = shape == "staged-child" ? parent : shape == "same" ? parent : child;
                File.WriteAllBytes(Path.Combine(staged, "track.wav"), Task030PatchTests.Wave());
                string output = Path.Combine(home, "projects", "output");
                var options = new List<string> { "ingest", staged, "--output", output, "--quiet" };
                if (shape == "manifest-child")
                    DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), new { schemaVersion = 1, sourceRoot = "nested" });
                else options.AddRange(["--source-root", source + Path.DirectorySeparatorChar]);

                var result = Invoke(options.ToArray());
                Expect(result, 1, "ingest");
                Require(result.Json.GetProperty("error").GetProperty("message").GetString() == Overlap &&
                    !Directory.Exists(Path.GetDirectoryName(output)), result.Json.ToString());
            });
        }

        test("TASK-066 ingest accepts independent siblings with a common path prefix", () =>
        {
            string staged = Directory.CreateDirectory(Path.Combine(work, "independent-export")).FullName;
            string source = Directory.CreateDirectory(Path.Combine(work, "independent")).FullName;
            string output = Path.Combine(work, "independent-project");
            byte[] media = Task030PatchTests.Wave(), marker = "original retained"u8.ToArray();
            File.WriteAllBytes(Path.Combine(staged, "track.wav"), media);
            string original = Path.Combine(source, "original.um3");
            File.WriteAllBytes(original, marker);
            var result = Invoke("ingest", staged, "--output", output, "--source-root", source, "--quiet");
            Expect(result, 0, "ingest");
            var project = ProjectRepository.Open(output);
            Require(project.Document.SourceRoot == source && project.Document.CoExtraction?.StagedRoot == staged &&
                project.Assets.Any(asset => asset.Kind == "audio" && asset.Sha256 == Digest(media)) &&
                File.ReadAllBytes(original).SequenceEqual(marker), "Input binding, verified asset or original bytes did not survive ingest.");
        });
    }

    private static void SkillContract(Action<string, Action> test)
    {
        test("TASK-066 shipped SKILL documents source/stage and script witness pitfalls", () =>
        {
            string path = Path.Combine(Path.GetDirectoryName(Locate())!, "skill", "SKILL.md");
            byte[] shipped = File.ReadAllBytes(path);
            string flows = Encoding.UTF8.GetString(shipped).Split("## 共解流程", StringSplitOptions.None)[1]
                .Split("\n## ", StringSplitOptions.None)[0];
            foreach (string term in new[] { "inspect", "probe", "独立暂存目录", "ingest --source-root", "禁止直接入库原游戏目录",
                "kinds", "完整解密脚本", "语音调用", "voice-align --mode match", "mappings" })
                Require(flows.Contains(term, StringComparison.Ordinal), "The shipped SKILL flow is missing: " + term);
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            {
                if (!File.Exists(Path.Combine(directory.FullName, "BlueBox.slnx"))) continue;
                Require(shipped.SequenceEqual(File.ReadAllBytes(Path.Combine(directory.FullName, "skill", "SKILL.md"))),
                    "Packaged SKILL.md differs from the repository document.");
                break;
            }
        });
    }
}
