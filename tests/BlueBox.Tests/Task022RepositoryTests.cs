using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using BlueBox.Core;

internal static class Task022RepositoryTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string Suite(string name) => Path.Combine(root, "task022-repository-" + name);

        test("TASK-022 快速打开及分类只读取语音元数据", () =>
        {
            var fixture = Siglus(Suite("locked"));
            using var locked = new FileStream(fixture.Voice, FileMode.Open, FileAccess.Read, FileShare.None);
            var project = Browse(fixture.Root);
            ResourceGroups.Apply(project);
            Require(project.Lines.Single().VoicePaths.SequenceEqual([fixture.Voice]), "快速打开或分类读取了被独占的音轨。");
            Require(project.Lines.Single().VoiceLabel.Contains("待核验"), "浏览中的语音不应展示为已通过严格核验。");
            string evidence = project.Assets.Single(a => a.Kind == "audio").CategoryEvidence;
            Require(evidence.StartsWith("语音由 ", StringComparison.Ordinal) && evidence.Contains("待核验"),
                "浏览中的脚本分类应在无权读取音轨时保留并标为待核。");
            Require(ProjectRepository.Open(fixture.Root).Lines.Single().VoicePaths.Count == 0,
                "严格打开必须撤回无法读取的配音链接。");
        });

        test("TASK-022 预览返回实际通过验证的从零开始的音轨句柄", () =>
        {
            var fixture = Siglus(Suite("handle"));
            var project = Browse(fixture.Root);
            using var stream = OpenAudio(project, project.Lines.Single(), fixture.Voice);
            Require(stream.Position == 0, "预览从文件首字节读取。");
            using var played = new MemoryStream();
            stream.CopyTo(played);
            Require(played.ToArray().SequenceEqual(Wave()), "播放者必须获得已验证的数据。");
            try
            {
                using var writer = new FileStream(fixture.Voice, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                throw new InvalidOperationException("持有验证句柄期间允许覆盖音轨。");
            }
            catch (IOException) { }
        });

        test("TASK-022 已验证音轨被同长度同时间戳替换后拒绝台词和资源试听", () =>
        {
            var fixture = Siglus(Suite("changed"));
            var project = Browse(fixture.Root);
            var line = project.Lines.Single();
            using (OpenAudio(project, line, fixture.Voice)) { }
            DateTime time = File.GetLastWriteTimeUtc(fixture.Voice);
            File.WriteAllBytes(fixture.Voice, Wave(sample: 9));
            File.SetLastWriteTimeUtc(fixture.Voice, time);
            Reject(() => OpenAudio(project, line, fixture.Voice));
            Reject(() => OpenAudio(project, null, fixture.Voice));
            Require(ProjectRepository.Open(fixture.Root).Lines.Single().VoicePaths.Count == 0,
                "严格打开与按需核验应一致拒绝字节变化。");
        });

        test("TASK-022 同哈希的损坏音轨仍因格式校验失败而拒播", () =>
        {
            var fixture = Siglus(Suite("invalid-audio"), [.. Wave().Select((b, i) => i == 40 ? (byte)0 : b)]);
            var project = Browse(fixture.Root);
            Require(project.Lines.Single().VoicePaths.Count == 1, "浏览阶段应保留长度正常的未核语音。");
            Reject(() => OpenAudio(project, project.Lines.Single(), fixture.Voice));
            Require(ProjectRepository.Open(fixture.Root).Lines.Single().VoicePaths.Count == 0,
                "严格打开拒绝格式损坏的音轨。");
        });

        test("TASK-022 M4A 只有轨道声明而没有本地媒体载荷时拒绝试听", () =>
        {
            static byte[] Box(string name, byte[] body)
            {
                var bytes = new byte[8 + body.Length];
                BinaryPrimitives.WriteInt32BigEndian(bytes, bytes.Length);
                Encoding.ASCII.GetBytes(name).CopyTo(bytes, 4);
                body.CopyTo(bytes, 8);
                return bytes;
            }
            var fixtureRoot = Suite("m4a-without-payload");
            Directory.CreateDirectory(fixtureRoot);
            var declaration = Box("hdlr", [0, 0, 0, 0, 0, 0, 0, 0, .. "soun"u8]);
            var asset = WriteAsset(fixtureRoot, "declared.m4a", "audio", [.. Box("ftyp", "M4A \0\0\0\0"u8.ToArray()),
                .. Box("moov", Box("trak", Box("mdia", declaration))), .. Box("mdat", [])]);
            Require(KirikiriMedia.Identify(asset.RawPath) == ".m4a", "样本没有生成原识别器会识别的音轨声明。");
            var project = new ProjectSession { Root = fixtureRoot, Assets = [asset] };
            Reject(() => OpenAudio(project, null, asset.RawPath));
        });

        test("TASK-022 浏览后删除音轨或修改原脚本会拒绝试听", () =>
        {
            var fixture = Siglus(Suite("source-changed"));
            var project = Browse(fixture.Root);
            var line = project.Lines.Single();
            using (OpenAudio(project, line, fixture.Voice)) { }
            var script = project.Assets.Single(a => a.Kind == "script").RawPath;
            File.WriteAllBytes(script, [2, 1, 0]);
            Reject(() => OpenAudio(project, line, fixture.Voice));
            Require(Browse(fixture.Root).Lines.Single().VoicePaths.Count == 0,
                "快速打开必须重新核对关键脚本指纹。");
            File.WriteAllBytes(script, [1, 1, 0]);
            File.Delete(fixture.Voice);
            Reject(() => OpenAudio(project, line, fixture.Voice));
            Require(Browse(fixture.Root).Lines.Single().VoicePaths.Count == 0,
                "快速打开必须排除缺失音轨。");
        });

        test("TASK-022 对话索引指纹变化后撤回 Siglus 音轨关联", () =>
        {
            var fixture = Siglus(Suite("dialogue-integrity"));
            string dialogue = Path.Combine(fixture.Root, "文本", "台词与原语音.jsonl");
            string payload = "\r\n" + File.ReadAllText(dialogue).TrimEnd() + "\r\n";
            string manifest = Path.Combine(fixture.Root, "bluebox.project.json");
            var document = DataJson.Load<ProjectDocument>(manifest);
            File.WriteAllText(dialogue, payload, new UTF8Encoding(true));
            document.DialogueHash = SafeFiles.HashFile(dialogue);
            DataJson.Save(manifest, document);
            Require(Browse(fixture.Root).Lines.Single().VoicePaths.Count == 1, "换行和 BOM 应纳入成功验证的原始字节。");

            File.WriteAllText(dialogue, payload, new UTF8Encoding(false));
            var project = Browse(fixture.Root);
            Require(project.Lines.Single().VoicePaths.Count == 0 && project.Document.VoiceLinks == 0,
                "浏览阶段不能信任指纹不符的台词索引。");
            Reject(() => OpenAudio(project, project.Lines.Single(), fixture.Voice));
        });

        test("TASK-022 重整浏览会话时重新核验静态脚本证据", () =>
        {
            var fixture = Siglus(Suite("organize"));
            var project = Browse(fixture.Root);
            Require(project.HasDeferredVoiceVerification && project.Lines.Single().VoicePaths.Count == 1, "语音待核，可浏览。");
            var script = project.Assets.Single(a => a.Kind == "script").RawPath;
            File.WriteAllBytes(script, [2, 1, 0]);
            var report = ProjectOrganizer.Run(project);
            Require(report.ConfirmedVoice == 0, "严格重整输出了脚本指纹已变化的语音关联。");
        });

        test("TASK-022 重整拒绝核验后改变并与原文件同长度的音轨副本", () =>
        {
            var fixture = Siglus(Suite("organize-copy"));
            string index = Path.Combine(fixture.Root, "assets.jsonl");
            File.AppendAllLines(index, Enumerable.Range(0, 100)
                .Select(i => WriteAsset(fixture.Root, $"asset-{i:d3}.bin", "other", [0]))
                .Select(asset => JsonSerializer.Serialize(asset, DataJson.LineOptions)));
            bool changed = false;
            var progress = new CallbackProgress(p =>
            {
                if (p.Stage != "整理分类文件夹" || p.Current != 100) return;
                File.WriteAllBytes(fixture.Voice, Wave(sample: 20));
                changed = true;
            });
            var report = ProjectOrganizer.Run(Browse(fixture.Root), progress);
            Require(changed && report.ConfirmedVoice == 0 && report.Issues.Any(x => x.Contains("SHA-256")),
                "重整发布了在扫描后变化的语音内容。");
        });

        test("TASK-022 严格输出拒绝同长度同时间戳替换的普通台词音轨", () =>
        {
            string folder = Suite("output-tamper");
            Directory.CreateDirectory(folder);
            var asset = WriteAsset(folder, "clip.wav", "audio", Wave());
            Save(folder, [asset], new DialogueLine { Id = "line", VoicePaths = [asset.RawPath], VoiceStatus = "script-filename" }, new());
            DateTime time = File.GetLastWriteTimeUtc(asset.RawPath);
            File.WriteAllBytes(asset.RawPath, Wave(sample: 8));
            File.SetLastWriteTimeUtc(asset.RawPath, time);
            Require(ProjectRepository.Open(folder).Lines.Single().VoicePaths.Count == 1, "原有 Open 保留普通引用契约。");

            var line = OpenOutput(folder).Lines.Single();
            Require(line.VoicePaths.Count == 0 && line.VoiceStatus == "missing-reference" &&
                line.VoiceEvidence?.Contains("SHA-256") == true, "严格输出须撤回普通音轨及说明指纹变化。");
        });

        test("TASK-022 严格输出保留未损坏音轨并说明匹配 SHA 的格式错误", () =>
        {
            string folder = Suite("output-bad-format");
            Directory.CreateDirectory(folder);
            var wave = WriteAsset(folder, "wave.wav", "audio", Wave());
            var brokenBytes = Wave();
            brokenBytes[40] = 0;
            var broken = WriteAsset(folder, "broken.wav", "audio", brokenBytes);
            var line = new DialogueLine { Id = "line", VoiceStatus = "script-filename", VoicePaths = [wave.RawPath, broken.RawPath] };
            Save(folder, [wave, broken], line, new());
            var checkedLine = OpenOutput(folder).Lines.Single();
            Require(checkedLine.VoicePaths.SequenceEqual([wave.RawPath]) && checkedLine.VoiceStatus == "script-filename" &&
                checkedLine.VoiceEvidence?.Contains("格式校验") == true, "应保留同句通过的音轨，并记录未通过的音轨。");
        });

        test("TASK-022 严格输出为缺失的候选配音保留诊断", () =>
        {
            string folder = Suite("output-missing-candidate");
            Directory.CreateDirectory(folder);
            var asset = WriteAsset(folder, "candidate.wav", "audio", Wave());
            Save(folder, [asset], new DialogueLine { Id = "line" }, new() { Engine = "Bruns" });
            DataJson.Save(Path.Combine(folder, "诊断", BrunsVoiceCandidates.ReportName),
                new List<VoiceCandidate> { new("line", asset.Id, "脚本候选", 9, 4) });
            File.Delete(asset.RawPath);

            var line = OpenOutput(folder).Lines.Single();
            Require(line.VoiceCandidatePath.Length == 0 && line.VoiceStatus == "missing-reference" &&
                line.VoiceEvidence?.Contains("候选音轨") == true && line.VoiceEvidence.Contains("已被删除"),
                "缺失候选须保留可读诊断。");
        });

        test("TASK-022 项目清单删除或替换后拒绝重整旧的浏览会话", () =>
        {
            foreach (bool deleted in new[] { true, false })
            {
                var fixture = Siglus(Suite(deleted ? "organize-manifest-deleted" : "organize-manifest-replaced"));
                var project = Browse(fixture.Root);
                if (deleted) File.Delete(project.ProjectFile);
                else DataJson.Save(project.ProjectFile, new ProjectDocument());
                try
                {
                    ProjectOrganizer.Run(project);
                    throw new InvalidOperationException("清单变化后仍然运行重整。");
                }
                catch (InvalidDataException error)
                {
                    Require(error.Message.Contains("项目清单") &&
                        !Directory.Exists(Path.Combine(project.Root, ProjectOrganizer.Folder)),
                        "应在创建整理目录之前提供清单变化诊断。");
                }
            }
        });

        test("TASK-022 MIO 预览同时核验原始音轨和实际播放的转换文件", () =>
        {
            string folder = Suite("converted");
            Directory.CreateDirectory(folder);
            var original = new byte[64];
            "Enti"u8.CopyTo(original);
            original[9] = 1;
            original[11] = 3;
            "Music Interleaved"u8.CopyTo(original.AsSpan(16));
            var asset = WriteAsset(folder, "clip.mio", "audio", original);
            asset.PayloadReader = LegacyAudio.Owner("MIO");
            byte[] wave = Wave();
            asset.PreviewPath = Path.Combine(folder, "clip.wav");
            asset.PreviewByteLength = wave.Length;
            asset.PreviewSha256 = Convert.ToHexString(SHA256.HashData(wave));
            File.WriteAllBytes(asset.PreviewPath, wave);
            var line = new DialogueLine { Id = "line", VoicePaths = [asset.RawPath], VoiceCall = new("line.bsi", "BGI 声轨", "clip.mio") };
            Save(folder, [asset], line, new());

            var project = Browse(folder);
            using (var stream = OpenAudio(project, project.Lines.Single(), asset.RawPath))
                Require(stream.Name == asset.PreviewPath && stream.ReadByte() == 'R', "应返回已校验的 WAV 句柄。");
            File.WriteAllBytes(asset.PreviewPath, Wave(sample: 4));
            Reject(() => OpenAudio(project, project.Lines.Single(), asset.RawPath));
            Reject(() => OpenAudio(project, null, asset.PreviewPath));
            File.WriteAllBytes(asset.PreviewPath, wave);
            original[^1] = 1;
            File.WriteAllBytes(asset.RawPath, original);
            Reject(() => OpenAudio(project, null, asset.RawPath));
        });

        test("TASK-022 文件名候选试听使用索引中已记录的音轨指纹", () =>
        {
            string folder = Suite("candidate");
            Directory.CreateDirectory(folder);
            var asset = WriteAsset(folder, "candidate.wav", "audio", Wave());
            var line = new DialogueLine { Id = "line", ScriptVoiceCandidateId = asset.Id };
            Save(folder, [asset], line, new());
            var project = Browse(folder);
            var candidate = project.Lines.Single();
            Require(candidate.VoiceCandidatePath == asset.RawPath, "候选音轨保持可见。");
            using (OpenAudio(project, candidate, asset.RawPath)) { }
            File.WriteAllBytes(asset.RawPath, Wave(sample: 6));
            Reject(() => OpenAudio(project, candidate, asset.RawPath));
            Reject(() => OpenAudio(project, null, asset.RawPath));
        });

        test("TASK-022 无历史指纹的正常导入 WAV 仍可试听且限定在项目资源", () =>
        {
            string folder = Suite("legacy");
            Directory.CreateDirectory(folder);
            string clip = Path.Combine(folder, "clip.wav");
            File.WriteAllBytes(clip, Wave());
            var project = Browse(folder);
            using (var stream = OpenAudio(project, null, clip))
                Require(stream.ReadByte() == 'R', "只读导入的合法 WAV 应保持内置试听。");
            File.WriteAllLines(Path.Combine(folder, "台词与语音关联.jsonl"),
            [
                JsonSerializer.Serialize(new { id = "line", voiceStatus = "legacy-reference",
                    voiceAssets = new[] { new { path = clip } } }, DataJson.LineOptions),
            ]);
            var reopened = OpenOutput(folder).Lines.Single();
            Require(reopened.VoicePaths.SequenceEqual([clip]) && reopened.VoiceStatus == "legacy-reference",
                "安全可播放的无指纹历史音轨保持原有证据状态。");
            string unindexed = Path.Combine(folder, "unindexed.wav");
            File.WriteAllBytes(unindexed, Wave());
            string outside = Path.Combine(root, "outside.wav");
            File.WriteAllBytes(outside, Wave());
            Reject(() => OpenAudio(project, null, unindexed));
            Reject(() => OpenAudio(project, null, outside));
        });

        test("TASK-022 缺少原始指纹的本机语音关联不能绕过资源试听检查", () =>
        {
            string folder = Suite("hashless-native");
            Directory.CreateDirectory(folder);
            var asset = WriteAsset(folder, "clip.wav", "audio", Wave());
            asset.Sha256 = "";
            var line = new DialogueLine { Id = "line", VoicePaths = [asset.RawPath], VoiceCall = new("line.bsi", "BGI 声轨", "clip.wav") };
            Save(folder, [asset], line, new());
            foreach (var project in new[] { Browse(folder), ProjectRepository.Open(folder) })
            {
                Require(project.Lines.Single().VoicePaths.Count == 0, "无 SHA-256 的本机语音关联应撤回。");
                Reject(() => OpenAudio(project, null, asset.RawPath));
            }
        });

        test("TASK-022 资源 JSONL 仅容忍最后一个物理行损坏", () =>
        {
            string folder = Suite("tail");
            Directory.CreateDirectory(folder);
            var asset = WriteAsset(folder, "clip.wav", "audio", Wave());
            Save(folder, [asset], new DialogueLine { Id = "line" }, new());
            string index = Path.Combine(folder, "assets.jsonl");
            string first = File.ReadAllText(index);
            File.WriteAllText(index, first + "{\r\n");
            var project = Browse(folder);
            Require(project.Assets.Count == 1 && project.Document.Notes.Any(note => note.Contains("索引尾行")),
                "最后的中断行应跳过并留下诊断。");
            File.AppendAllText(index, "\r\n");
            try
            {
                Browse(folder);
                throw new InvalidOperationException("被空行跟随的损坏行并非最后物理行。");
            }
            catch (JsonException) { }
        });
    }

    private static (string Root, string Voice) Siglus(string folder, byte[]? audio = null)
    {
        Directory.CreateDirectory(folder);
        var script = WriteAsset(folder, "intro.ss", "script", [1, 1, 0]);
        script.Package = "Scene.pck";
        script.ArchiveIndex = 0;
        script.ArchiveLayout = SiglusGame.SceneBase;
        var voice = WriteAsset(folder, "voice.wav", "audio", audio ?? Wave());
        voice.Name = "z000100003.nwa";
        voice.Package = "koe/0001/z000100003.nwa";
        voice.ArchiveLayout = SiglusGame.Nwa;
        var call = new ScriptVoiceCall(script.Id, "koe", voice.Package, 12, 1, StaticScenarioContext.VoiceField);
        var line = new DialogueLine
        {
            Id = "line", SourceScript = script.Id, VoicePaths = [voice.RawPath], VoiceCall = call,
            VoiceStatus = "exact-reference", Original = "日文", Speaker = "角色",
        };
        var document = new ProjectDocument
        {
            Engine = SiglusGame.Engine, VoiceLinks = 1,
            PackageCoverage = [new() { Source = script.Package, Format = SiglusGame.SceneFormat, DirectoryReadable = true,
                DirectoryEntries = 1, Exported = 1 }],
            ScriptResourceUses = [new(voice.Id, script.Id, "语音", call.Operation, call.Reference, 12)],
        };
        var session = new ProjectSession { Root = folder, Document = document, Assets = [script, voice] };
        document.StaticScenarioInventorySha256 = new StaticScenarioInventory(session, SiglusGame.Engine).Fingerprint(default);
        Save(folder, session.Assets, line, document);
        return (folder, voice.RawPath);
    }

    private static AssetRecord WriteAsset(string root, string file, string kind, byte[] bytes)
    {
        string path = Path.Combine(root, file);
        File.WriteAllBytes(path, bytes);
        return new AssetRecord
        {
            Id = file, Kind = kind, Name = file, RawPath = path, DecodedSize = bytes.Length, StoredSize = bytes.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
        };
    }

    private static void Save(string root, List<AssetRecord> assets, DialogueLine line, ProjectDocument document)
    {
        string dialogue = Path.Combine(root, "文本", "台词与原语音.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(dialogue)!);
        File.WriteAllLines(dialogue, [JsonSerializer.Serialize(line, DataJson.LineOptions)]);
        document.DialogueHash = SafeFiles.HashFile(dialogue);
        File.WriteAllLines(Path.Combine(root, "assets.jsonl"), assets.Select(asset => JsonSerializer.Serialize(asset, DataJson.LineOptions)));
        DataJson.Save(Path.Combine(root, "bluebox.project.json"), document);
    }

    private static byte[] Wave(byte sample = 0) =>
    [
        82, 73, 70, 70, 38, 0, 0, 0, 87, 65, 86, 69, 102, 109, 116, 32, 16, 0, 0, 0,
        1, 0, 1, 0, 64, 31, 0, 0, 128, 62, 0, 0, 2, 0, 16, 0,
        100, 97, 116, 97, 2, 0, 0, 0, sample, 0,
    ];

    private static void Reject(Func<FileStream> open)
    {
        try { using var stream = open(); }
        catch (Exception error) when (error is InvalidDataException or IOException)
        {
            Require(error.Message.Any(c => c is >= '\u4e00' and <= '\u9fff'), "失败需提供可读的中文诊断。");
            return;
        }
        throw new InvalidOperationException("未通过核验的音轨可用于播放。");
    }

    private static ProjectSession Browse(string path) => ProjectRepository.OpenForBrowse(path);

    private static ProjectSession OpenOutput(string path) => ProjectRepository.OpenForOutput(path);

    private static FileStream OpenAudio(ProjectSession project, DialogueLine? line, string path) =>
        ProjectRepository.OpenAudioForPreview(project, line, path);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class CallbackProgress(Action<WorkProgress> report) : IProgress<WorkProgress>
    {
        public void Report(WorkProgress value) => report(value);
    }
}
