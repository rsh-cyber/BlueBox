using System.IO;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class BurikoEvidenceTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("BGI 静态语音与消息逐句对应，支持 WAV 及相邻注音", () =>
        {
            var project = Project(root, "BGI 静态语音");
            var scene = new Scene();
            int direct = scene.Sound(1, 0x1a5, "sub\\same.wav");
            scene.Message(2);
            int ruby = scene.Sound(3, 0x1a5, "remote");
            scene.Mark(4);
            scene.String("字");
            scene.String("じ");
            scene.Write(0x14b);
            scene.Message(5, "話者");
            scene.Sound(6, 0x1a5, "remote.ogg");
            scene.Message(7);
            scene.Sound(8, 0x1a5, "misnamed.wav");
            scene.Message(9);
            scene.Sound(10, 0x1a5, "misnamed.ogg");
            scene.Message(11);
            var script = scene.Save(project);
            var same = Track(project, "sub/same.wav", script.Package);
            var remote = Track(project, "remote.wav", "voice.arc");
            Track(project, "same.wav", "voice.arc");
            var misnamed = Track(project, "misnamed.ogg", "voice.arc");

            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Require(report.VoiceBindings == 3 && project.Lines.Count == 5, "同包 WAV、跨包 WAV 或只接受明确编解码后缀的条件有误");
            Require(project.Lines[0].VoicePaths.SequenceEqual([same.RawPath]) && project.Lines[0].VoiceCall?.ByteOffset == direct &&
                project.Lines[0].VoiceCall?.Operation == "BGI 0x1A5", "同包精确路径或语音字节偏移有误");
            Require(project.Lines[1].VoicePaths.SequenceEqual([remote.RawPath]) && project.Lines[1].SourceLine == 5 &&
                project.Lines[1].VoiceCall?.ByteOffset == ruby, "注音指令改变了相邻消息的语音来源");
            Require(project.Lines[2].VoiceStatus == "missing-reference" && project.Lines[2].VoicePaths.Count == 0,
                "显式 Ogg 引用错误匹配到 WAV");
            Require(project.Lines[3].VoicePaths.SequenceEqual([misnamed.RawPath]) &&
                project.Lines[4].VoiceStatus == "missing-reference", "音频后缀未按已核验载荷类型匹配");
        });

        test("BGI 音乐、音效、独立语音和场景图像保留脚本指令证据", () =>
        {
            var project = Project(root, "BGI 资源用途");
            var scene = new Scene();
            int score = scene.Sound(1, 0x180, "concert", [1000, 128], [0]);
            int ambience = scene.Sound(2, 0x1a0, "wind", [64, 128], [1]);
            int effect = scene.Sound(3, 0x1a1, "splash", [128]);
            int voice = scene.Sound(4, 0x1a4, "incidental", [128], [1]);
            int picture = scene.Sound(5, 0x280, "shot", [1000]);
            scene.Mark(6);
            scene.Int(2000); scene.Int(0); scene.Int(0); scene.String("matte"); scene.String("different shot");
            int layeredPicture = scene.Write(0x281);
            int sprite = scene.Sound(7, 0x2c6, "figure", [1, 500], [3]);
            scene.Mark(8);
            scene.Int(1000); scene.String("wrong arguments"); scene.Int(0); scene.Write(0x180);
            scene.Mark(9);
            scene.Int(2000); scene.Int(0); scene.Int(0); scene.String("\u0001"); scene.String("invalid matte shot");
            scene.Write(0x281);
            scene.Message(10);
            var script = scene.Save(project);
            var scores = Track(project, "concert.wav", "media.arc");
            var wind = Track(project, "wind.wav", "media.arc");
            var splash = Track(project, "splash.wav", "media.arc");
            var incidental = Track(project, "incidental.wav", "media.arc");
            var shot = Picture(project, "shot.png");
            var matte = Picture(project, "matte.png");
            var layered = Picture(project, "different shot.png");
            var figure = Picture(project, "figure.png");
            var invalidMatte = Picture(project, "invalid matte shot.png");
            var unused = Track(project, "wrong arguments.wav", "media.arc");

            ProjectTextService.Run(project, buildVoiceIndex: false);
            var uses = project.Document.ScriptResourceUses ?? [];
            Require(uses.Any(u => u.AssetId == scores.Id && u.ScriptId == script.Id && u.Category == "音乐" && u.ByteOffset == score), "缺少 0x180 音乐证据");
            Require(uses.Any(u => u.AssetId == wind.Id && u.Category == "音效" && u.ByteOffset == ambience), "缺少四参数 0x1A0 音效证据");
            Require(uses.Any(u => u.AssetId == splash.Id && u.Category == "音效" && u.ByteOffset == effect), "缺少两参数 0x1A1 音效证据");
            Require(uses.Any(u => u.AssetId == incidental.Id && u.Category == "语音" && u.ByteOffset == voice), "缺少 0x1A4 语音证据");
            Require(uses.Any(u => u.AssetId == shot.Id && u.Category == "场景图像" && u.ByteOffset == picture), "缺少 0x280 图像使用证据");
            Require(uses.Any(u => u.AssetId == layered.Id && u.Category == "场景图像" && u.ByteOffset == layeredPicture) &&
                uses.All(u => u.AssetId != matte.Id || u.Category != "场景图像"), "0x281 的遮罩和显示图没有区分");
            Require(uses.Any(u => u.AssetId == figure.Id && u.ByteOffset == sprite), "缺少 0x2C6 图层图像证据");
            Require(uses.All(u => u.AssetId != unused.Id && u.AssetId != invalidMatte.Id) &&
                project.Lines.Single().VoiceStatus == "no-direct-reference",
                "错误的参数形状生成用途证据，或独立语音污染后续消息");
        });

        test("BGI 重名、动态语音和跳转入口保持待核对", () =>
        {
            var project = Project(root, "BGI 调用边界");
            var scene = new Scene();
            scene.Mark(1);
            int targetWord = scene.Target();
            scene.Write(0x18);
            scene.Sound(2, 0x1a5, "branch");
            scene.SetTarget(targetWord);
            scene.Message(3);
            scene.Mark(4);
            scene.Write(8, 0, 0x1a5);
            scene.Message(5);
            scene.Sound(6, 0x1a5, "duplicate");
            scene.Message(7);
            scene.Sound(8, 0x1a5, "dir/prefix");
            scene.Message(9);
            scene.Sound(10, 0x1a5, "foreign");
            scene.Message(11);
            scene.Save(project);
            Track(project, "branch.wav", "audio.arc");
            Track(project, "duplicate.wav", "audio.arc");
            Track(project, "duplicate.wav", "another.arc");
            var prefix = Track(project, "prefix.wav", "audio.arc");
            var foreign = Track(project, "foreign.wav", "patch.zip");
            foreign.EntranceEngine = "catalog-archives";

            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Require(report.VoiceBindings == 0 && project.Lines.Select(l => l.VoiceStatus)
                .SequenceEqual(["no-direct-reference", "no-direct-reference", "ambiguous-reference", "missing-reference", "missing-reference"]),
                "跳转入口、动态参数、同名、跨目录裸名或其他引擎的音轨错误取得确切语音");
            Require((project.Document.ScriptResourceUses ?? []).All(u => u.AssetId != prefix.Id && u.AssetId != foreign.Id &&
                u.Reference != "duplicate"), "无唯一 BGI 归属的键生成了资源分类证据");
        });

        test("BGI 未导出的音频仅由可信 ARC 目录与载荷证据定位", () =>
        {
            string source = Path.Combine(root, "BGI 索引原包");
            const string archiveName = "tracks.arc";
            BurikoTests.Pack(source, archiveName, ("indexed.wav", DemoData.Tone()), ("pretender.wav", [0, 0, 0]),
                ("misnamed.ogg", DemoData.Tone()));
            var project = Project(root, "BGI 目录关系");
            project.Document.SourceRoot = source;
            string archive = Path.Combine(source, archiveName);
            project.Document.SourceFingerprints[archive] = SafeFiles.HashFile(archive);
            project.Document.PackageCoverage = [new() { Source = archiveName, Format = "BURIKO ARC20", DirectoryReadable = true, DirectoryEntries = 3 }];
            var scene = new Scene();
            scene.Sound(1, 0x1a5, "indexed");
            scene.Message(2);
            scene.Sound(3, 0x1a5, "pretender");
            scene.Message(4);
            scene.Sound(5, 0x1a5, "misnamed.wav");
            scene.Message(6);
            scene.Sound(7, 0x1a5, "misnamed.ogg");
            scene.Message(8);
            scene.Save(project);

            ProjectTextService.Run(project, buildVoiceIndex: false);
            Require(project.Lines[0].VoiceStatus == "indexed-reference" && project.Document.IndexedVoiceLinks == 2 &&
                project.Lines[0].IndexedVoiceEntries.Single().Contains(archiveName, StringComparison.OrdinalIgnoreCase) &&
                project.Lines[0].VoicePaths.Count == 0, "原包音频未导出时没有真实的目录条目证据");
            Require(project.Lines[1].VoiceStatus == "missing-reference" && project.Lines[1].IndexedVoiceEntries.Count == 0,
                "只有音频扩展名的条目升格为音轨索引");
            Require(project.Lines[2].IndexedVoiceEntries.SingleOrDefault()?.EndsWith("misnamed.ogg", StringComparison.Ordinal) == true &&
                project.Lines[3].VoiceStatus == "missing-reference", "目录项文件名替代了已验证的音频后缀");
            BurikoTests.Pack(source, archiveName, ("indexed.wav", DemoData.Tone()), ("changed.wav", [1, 2, 3]),
                ("misnamed.ogg", DemoData.Tone()));
            ProjectTextService.Run(project, buildVoiceIndex: false);
            Require(project.Document.IndexedVoiceLinks == 0 && project.Lines.All(l => l.VoiceStatus == "missing-reference"),
                "原包指纹变化后继续提供了音轨索引");
        });

        test("BGI 只有指令边界上的标记才可以证明资源引用", () =>
        {
            var project = Project(root, "BGI 伪字节码");
            var scene = new Scene();
            scene.Write(0,0x7f);
            scene.StringOperand("chapter.bss");
            scene.Write(1);
            scene.String("forged");
            scene.Write(0x1a5);
            scene.Message(2);
            scene.Save(project);
            Track(project, "forged.wav", "audio.arc");

            var jump = new Scene();
            int target = jump.Target();
            jump.Write(0x18);
            jump.SetTarget(target, 4);
            jump.Sound(1, 0x180, "illegal target", [0, 128], [0]);
            jump.Message(2);
            jump.Save(project);
            Track(project, "illegal target.wav", "audio.arc");

            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Require(report.FailedScripts == 2 && project.Lines.All(l => l.VoiceCall == null) &&
                (project.Document.ScriptResourceUses ?? []).Count == 0,
                "数字立即数中的 0x7F 被误读为标记，或跳转目标落入指令操作数");
        });

        test("BGI 原生重算遇到失效脚本时保留已生成的文案和证据", () =>
        {
            var project = Project(root, "BGI 重算保留");
            var first = new Scene();
            first.Message(1);
            first.Save(project);
            var narrated = new Scene();
            narrated.Sound(2, 0x1a5, "saved");
            narrated.Message(3);
            var damaged = narrated.Save(project);
            var audio = Track(project, "saved.wav", "audio.arc");
            ProjectTextService.Run(project, buildVoiceIndex: false);
            string originalHash = project.Document.DialogueHash;
            string linesFile = Path.Combine(project.Root, "文本", "台词与原语音.jsonl");
            Require(project.Lines.Count == 2 && project.Lines.Any(l => l.VoicePaths.Contains(audio.RawPath)) &&
                (project.Document.ScriptResourceUses ?? []).Any(u => u.AssetId == audio.Id), "初次保存的文案或语音证据不完整");

            File.WriteAllBytes(damaged.RawPath, [0]);
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Require(report.FailedScripts == 1 && report.Errors.Count == 1, "原生重算没有报告失效脚本");
            Require(project.Lines.Count == 2 && project.Lines.Any(l => l.VoicePaths.Contains(audio.RawPath)) &&
                project.Document.DialogueHash == originalHash && SafeFiles.HashFile(linesFile) == originalHash,
                "一次不完整的重算覆盖了已生成的文案");
            Require((project.Document.ScriptResourceUses ?? []).Any(u => u.AssetId == audio.Id), "一次不完整的重算替换了已生成的资源证据");
        });

        test("BGI 已有项目的资源命名标签在缺少用途证据时保留待核", () =>
        {
            var project = Project(root, "BGI 命名仅供待核");
            var namedMusic = Track(project, "bgm002.wav", "media.arc");
            var namedEffect = Track(project, "se001.wav", "media.arc");
            var picture = Picture(project, "bg1030.png");
            namedMusic.Category = "音乐";
            namedEffect.Category = "音效";
            picture.Category = "背景";

            ResourceGroups.Apply(project);
            Require(new[] { namedMusic, namedEffect }.All(track =>
                track.BrowseCategory == "其他音频" && track.CategoryEvidence.Length == 0),
                "旧标签或前缀充当了 BGI 音轨用途证据");
            Require(picture.BrowseCategory == "背景候选", "旧标签覆盖了图像待核提示");
        });

        test("BGI 补提改变归档清单且脚本重算失败时撤销旧用途证据", () =>
        {
            var project = Project(root, "BGI 补提归档冲突");
            var first = new Scene();
            first.Sound(1, 0x180, "shared", [1000, 128], [0]);
            first.Message(2);
            first.Save(project);
            var second = new Scene();
            second.Message(1);
            var damaged = second.Save(project);
            var track = Track(project, "shared.wav", "audio.arc");
            ProjectTextService.Run(project, buildVoiceIndex: false);
            ResourceGroups.Apply(project);
            string dialogueHash = project.Document.DialogueHash;
            Require(track.BrowseCategory == "音乐", "初始唯一音轨缺少静态用途");

            var duplicate = Track(project, "shared.wav", "second.arc");
            File.WriteAllBytes(damaged.RawPath, [0]);
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            ResourceGroups.Apply(project);
            Require(report.FailedScripts == 1 && project.Document.DialogueHash == dialogueHash &&
                project.Lines.Count == 2 && track.BrowseCategory == "其他音频" && duplicate.BrowseCategory == "其他音频",
                "归档范围改变后仍沿用旧分类，或脚本失败覆盖了旧台词");
        });
    }

    internal static void RunUi(string root, Action<string, Action> test, Action<MainWindow> untilIdle)
    {
        test("BGI 原生证据第 1 版项目通过窗口主按钮刷新一次，整理输出和文案幂等", () =>
        {
            var project = Project(root, "BGI 已保存证据升级");
            var scene = new Scene();
            scene.Sound(1, 0x180, "theme", [1000, 128], [0]);
            scene.Message(2);
            scene.Save(project);
            var track = Track(project, "theme.wav", "score.arc");
            ProjectRepository.WriteAssetIndex(project);
            ProjectTextService.Run(project);
            string dialogueHash = project.Document.DialogueHash;
            project.Document.NativeScenarioRevision = 1;
            project.Document.ScriptResourceUses = [];
            Require(ProjectOrganizer.Run(project).Issues.Count == 0, "第 1 版项目整理失败");

            var reopened = ProjectRepository.Open(project.Root);
            Require(ProjectTextService.NeedsVoiceUpgrade(reopened), "已经解析过的 BGI 第 1 版证据未触发升级");
            var window = new MainWindow(true, Path.Combine(project.Root, "窗口设置.json"));
            try
            {
                window.DisplaySession(reopened);
                var button = (Button)window.FindName("OrganizedFolderButton");
                Require((string)button.Content == "按新版规则整理", "已整理的旧 BGI 项目仍显示打开旧分类");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                untilIdle(window);
                Require((string)button.Content == "打开分类文件夹", "新版分类未通过主按钮生成");
            }
            finally { window.Close(); }
            string manifest = Path.Combine(project.Root, ProjectOrganizer.Folder, "资源清单.jsonl");
            string manifestHash = SafeFiles.HashFile(manifest);
            var reopenedAgain = ProjectRepository.Open(project.Root);
            Require(!ProjectTextService.NeedsVoiceUpgrade(reopenedAgain) && reopenedAgain.Document.NativeScenarioRevision == 2,
                "同一 BGI 结果重复请求升级");
            var second = ProjectOrganizer.Run(reopenedAgain);
            var audio = reopenedAgain.Assets.Single(a => a.Id == track.Id);
            Require(second.Issues.Count == 0 && audio.BrowseCategory == "音乐" &&
                audio.CategoryEvidence.Contains("0x180", StringComparison.Ordinal) &&
                SafeFiles.HashFile(manifest) == manifestHash && reopenedAgain.Document.DialogueHash == dialogueHash &&
                SafeFiles.HashFile(track.RawPath) == track.Sha256, "重开后字节码证据、整理文件或已核验台词发生变化");
        });
    }

    private static ProjectSession Project(string root, string name)
    {
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return new() { Root = path, Document = new() { Engine = "BGI / Ethornell" } };
    }

    private static AssetRecord Track(ProjectSession project, string name, string package) =>
        Add(project, name, package, "audio", DemoData.Tone());

    private static AssetRecord Picture(ProjectSession project, string name) =>
        Add(project, name, "art.arc", "image", Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));

    private static AssetRecord Add(ProjectSession project, string name, string package, string kind, byte[] data)
    {
        string id = project.Assets.Count.ToString();
        string rawPath = Path.Combine(project.Root, id + Path.GetExtension(name));
        File.WriteAllBytes(rawPath, data);
        var asset = new AssetRecord { Id = id, Name = name, OriginalName = name, Kind = kind, Package = package,
            ArchiveIndex = project.Assets.Count(a => a.Package == package), RawPath = rawPath, Sha256 = SafeFiles.HashFile(rawPath),
            DecodedSize = data.Length, StoredSize = data.Length };
        project.Assets.Add(asset);
        return asset;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private sealed class Scene
    {
        private readonly List<int> words = [];
        private readonly List<(int Word, string Text)> strings = [];

        internal int Write(params int[] values)
        {
            int absoluteOffset = 32 + words.Count * 4;
            words.AddRange(values);
            return absoluteOffset;
        }

        internal int Target()
        {
            Write(1);
            int word = words.Count;
            Write(0);
            return word;
        }

        internal void SetTarget(int word, int byteDelta = 0) => words[word] = words.Count * 4 + byteDelta;
        internal void Int(int value) => Write(0, value);

        internal void StringOperand(string value)
        {
            strings.Add((words.Count, value));
            Write(0);
        }

        internal void String(string value)
        {
            Write(3);
            StringOperand(value);
        }

        internal void Mark(int line)
        {
            Write(0x7f);
            StringOperand("chapter.bss");
            Write(line);
        }

        internal int Sound(int line, int opcode, string key, int[]? before = null, int[]? after = null)
        {
            Mark(line);
            foreach (int value in before ?? []) Int(value);
            String(key);
            foreach (int value in after ?? []) Int(value);
            return Write(opcode);
        }

        internal void Message(int line, string? speaker = null)
        {
            Mark(line);
            Int(1); Int(1); Int(0);
            if (speaker == null) Int(0); else String(speaker);
            String("台詞");
            Write(0x140);
        }

        internal AssetRecord Save(ProjectSession project)
        {
            Write(0x1b);
            using var stream = new MemoryStream();
            using var pool = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            var offsets = new Dictionary<string, int>();
            foreach (var entry in strings)
            {
                if (!offsets.TryGetValue(entry.Text, out int offset))
                {
                    offset = words.Count * 4 + (int)pool.Length;
                    offsets.Add(entry.Text, offset);
                    pool.Write(DataJson.Japanese.GetBytes(entry.Text));
                    pool.WriteByte(0);
                }
                words[entry.Word] = offset;
            }
            writer.Write("BurikoCompiledScriptVer1.00\0"u8);
            writer.Write(4);
            foreach (int word in words) writer.Write(word);
            writer.Write(pool.ToArray());
            var asset = Add(project, "scene.bsc", "scenario.arc", "script", stream.ToArray());
            asset.Category = "剧情脚本";
            return asset;
        }
    }
}
