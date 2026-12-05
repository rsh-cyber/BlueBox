using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class RenpyScenarioTests
{
    private const string Story = """"
        label start:
            scene coast dawn with dissolve
            show portrait calm at center
            show ornament
            scene shared
            show screen chapter_card
            play music "p04.wav" fadein 0.5
            play sound "p05.wav"
            voice "p06.wav"
            # Comments and blank lines are outside the logical statement sequence.

            guide "到着。"
            "Visitor" "A \"quote\", a slash \\, a bracket [[ and a line\nbreak."
            "静かな海。"
            voice "bad.wav"
            guide "Corrupt audio reference."
            voice "missing.wav"
            guide "Missing audio reference."
            voice "p07.wav"
            if persistent.skip:
                "A branch without a direct voice."
            "After the branch."
            voice "p08.wav"
            guide "Hello, [player]."
            "After the interpolation."
            voice "p09.wav"
            $ temporary_value = "Dynamic statement."
            "After the Python statement."
            voice "p06.wav"
            python:
                sample = """
            "Inside a Python triple-quoted value."
            voice "p09.wav"
                """
            "After the Python block."
            scene disputed
            guide "別れ。" id dock_goodbye
            guide "End."
            return
        """";

    private const string Declarations = """
        define guide = Character("案内人", image="portrait", color="#ffcc00")
        image coast dawn = "p00.png"
        image portrait calm = "p01.png"
        image ornament = "p02.png"
        image shared = "p03.png"
        image disputed = "mismatch.png"
        image harbor memory = "memory.png"

        screen chapter_card():
            add "card.png" xalign 0.5 yalign 1.0
            add "p03.png"

        init python:
            memories = Gallery()
            memories.button("harbor")
            memories.image("harbor memory")

        init python:
            unrelated = CustomGallery()
            unrelated.button("bogus")
            unrelated.image("misleading.png")
        """;

    private const string Translation = """
        translate french start_16d502e0:
            # guide "到着。"
            guide "Arrivée."

        translate french dock_goodbye:
            guide "Au revoir."

        translate french strings:
            old "This is interface text."
            new "Texte d'interface."
        """;

    private static readonly byte[] PixelPng = Convert.FromHexString(
        "89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C48900000010494441547801010500FAFF00102040FF02240170BFDDC4D80000000049454E44AE426082");

    internal static void Run(string root, Action<string, Action> test)
    {
        test("Ren'Py 散装与多 RPA 导出对白、静态资源用途和相邻语音后可幂等重整", () =>
        {
            var project = Extract(root, "renpy-static");
            var report = ProjectTextService.Run(project);
            Require(report.Errors.Count == 0 && report.DisplayFragments >= 13, "未读出混合入口的 Ren'Py 静态对白。");
            var line = Find(project, "到着。");
            Require(line.Speaker == "案内人" && line.NativeSection == "start" && line.SourceLine == 12 &&
                line.VoicePaths.Count == 1 && Path.GetFileName(line.VoicePaths[0]) == "p06.wav",
                "静态 Character、label、源行或严格相邻的可验证语音缺失。");
            var original = File.ReadAllBytes(project.Assets.Single(asset => asset.Id == line.SourceScript).RawPath);
            Require(line.ScriptOffset >= 0 && original.AsSpan(line.ScriptOffset).StartsWith("guide"u8),
                "台词未保留正确的来源字节位置。");
            Require(Find(project, "A \"quote\", a slash \\, a bracket [ and a line\nbreak.").Speaker == "Visitor" &&
                Find(project, "静かな海。").Speaker.Length == 0,
                "字面说话人、旁白或标准转义未正确读取。");
            var translated = Find(project, "Arrivée.");
            Require(translated.PatchReadings is not { Count: > 0 } && !Find(project, "到着。").HasPatchText &&
                translated.SourceScript.Replace('\\', '/').Contains("tl/french/", StringComparison.Ordinal) &&
                translated.NativeSectionEvidence?.Contains("start_16d502e0", StringComparison.Ordinal) == true,
                "翻译块注释被误认作对照证据，或丢失了翻译来源。");
            var pair = Find(project, "別れ。").PatchReadings?.SingleOrDefault();
            Require(pair is { Text: "Au revoir." } && pair.Script.Replace('\\', '/').Contains("tl/french/", StringComparison.Ordinal) &&
                pair.Evidence.Contains("dock_goodbye", StringComparison.Ordinal) && project.Lines.All(line => line.Original != "Au revoir."),
                "显式 say id 与唯一单句翻译块未保留双来源证据。");

            var organized = ProjectOrganizer.Run(project);
            Require(organized.Issues.Count == 0, "整理 Ren'Py 混合入口时失败。");
            RequireCategory(project, "p00.png", "背景", "scene");
            RequireCategory(project, "p01.png", "立绘", "show");
            RequireCategory(project, "p02.png", "场景图像", "show");
            RequireCategory(project, "card.png", "界面", "add");
            RequireCategory(project, "p03.png", "多用途图像", "screen");
            RequireCategory(project, "p04.wav", "音乐", "play music");
            RequireCategory(project, "p05.wav", "音效", "play sound");
            RequireCategory(project, "p06.wav", "语音", "voice");
            RequireCategory(project, "memory.png", "CG", "Gallery.image");
            Require(project.Assets.Single(asset => Path.GetFileName(asset.Name) == "misleading.png").BrowseCategory != "CG",
                "普通 Python 对象的同名方法被误认作 Ren'Py 画廊。");
            Require(project.Assets.Single(asset => asset.Name.EndsWith("mismatch.png", StringComparison.Ordinal))
                .CategoryEvidence.Contains("scene disputed", StringComparison.Ordinal) == false,
                "冲突 image 声明仍被用来分类。");

            string manifest = Path.Combine(project.Root, ProjectOrganizer.Folder, "资源清单.jsonl");
            string before = SafeFiles.HashFile(manifest);
            string dialogueHash = project.Document.DialogueHash;
            var reopened = ProjectRepository.Open(project.Root);
            ProjectTextService.Run(reopened);
            var repeated = ProjectOrganizer.Run(reopened);
            Require(repeated.Issues.Count == 0 && SafeFiles.HashFile(manifest) == before &&
                reopened.Document.DialogueHash == dialogueHash && Find(reopened, "到着。").VoicePaths.Count == 1,
                "重新打开并解析整理时，来源、语音或整理清单发生漂移。");
        });

        test("Ren'Py 动态插值、Python 逻辑行、控制边界及坏音源免于假对白和串配音", () =>
        {
            var project = Extract(root, "renpy-boundaries");
            var report = ProjectTextService.Run(project);
            Require(report.Errors.Count == 0 && report.Pending.Count != 0, "未保留待核状态。");
            foreach (string text in new[] { "A branch without a direct voice.", "After the branch.",
                "After the interpolation.", "After the Python statement.", "After the Python block.",
                "Corrupt audio reference.", "Missing audio reference." })
                Require(Find(project, text).VoicePaths.Count == 0, $"未证实音轨绑定到了 {text}");
            Require(project.Lines.All(line => !line.Original.Contains("[player]", StringComparison.Ordinal) &&
                line.Original != "Inside a Python triple-quoted value." && line.Original != "Dynamic statement." &&
                line.Original != "Texte d'interface.") && report.VoiceBindings == 1,
                "动态、界面或 Python 字符串被写成对白，或绑定了未验证配音。");
        });

        test("Ren'Py 坏脚本不吞掉其他静态片段，也不为未知声明绑定语音或用途", () =>
        {
            var project = Extract(root, "renpy-bad-source", game =>
            {
                File.WriteAllBytes(Path.Combine(game, "unreadable.rpy"), [0xc3, 0x28]);
                File.WriteAllText(Path.Combine(game, "uncertain.rpy"), "translate\n", new UTF8Encoding(false));
            });
            var report = ProjectTextService.Run(project);
            Require(report.FailedScripts == 1 && report.Pending.Any(reason => reason.Contains("unreadable.rpy", StringComparison.Ordinal)) &&
                Find(project, "静かな海。").Speaker.Length == 0 && project.Lines.All(line => line.Original != "到着。") &&
                project.Lines.All(line => line.VoicePaths.Count == 0),
                "坏 UTF-8、残缺翻译声明或不完整符号表干扰了其他片段，或触发了未验证关联。");
            Require(project.Document.ScriptResourceUses?.All(use => use.Category is not ("背景" or "立绘" or "语音" or "CG")) != false,
                "不完整脚本命名空间仍被用于关联依赖声明的资源。");
        });

        test("Ren'Py 同一游戏中的冲突说话人、重复译文 ID 和音轨用途不生成虚假绑定", () =>
        {
            var project = Extract(root, "renpy-conflicts", game =>
            {
                const string conflicts = """
                    define guide = Character("另一人")
                    define dynamic_name = Character("current_name", dynamic=True)
                    define voice = Character("A variable with a command's name")
                    define narrator = Character("朗读者")

                    label check_conflicts:
                        guide "Uncertain speaker."
                        dynamic_name "Runtime speaker."
                        "First original." id repeated_id
                        "Other original." id repeated_id
                        play sound "p06.wav"
                        voice "p06.wav"
                        "Contested voice."
                    """;
                File.WriteAllText(Path.Combine(game, "conflicts.rpy"), conflicts, new UTF8Encoding(false));
                File.AppendAllText(Path.Combine(game, "tl", "french", "script.rpy"),
                    "\ntranslate french repeated_id:\n    \"Version incertaine.\"\n", new UTF8Encoding(false));
            });
            ProjectTextService.Run(project);
            var contested = Find(project, "Contested voice.");
            Require(contested.VoicePaths.Count == 0 && contested.VoiceStatus == "ambiguous-reference" &&
                project.Lines.All(line => line.Original is not ("Uncertain speaker." or "Runtime speaker." or "到着。" or "p06.wav")) &&
                !Find(project, "First original.").HasPatchText && !Find(project, "Other original.").HasPatchText &&
                Find(project, "First original.").Speaker == "朗读者" && !Find(project, "Version incertaine.").HasPatchText,
                "可变角色、重复译文 ID 或冲突音轨被当作唯一来源。");
        });

        test("Ren'Py 旧项目补齐可核对散装脚本后重复升级，保持原件哈希", () =>
        {
            var old = OpenLegacyProject(Extract(root, "renpy-old-project"));
            Require(ProjectTextService.NeedsVoiceUpgrade(old) && old.Assets.All(asset => !asset.IsLooseScenario),
                "旧项目夹具未触发静态脚本证据升级。");
            var priorHashes = old.Assets.ToDictionary(asset => asset.Id, asset => SafeFiles.HashFile(asset.RawPath));
            var report = ProjectTextService.Run(old);
            Require(report.Errors.Count == 0 && !ProjectTextService.NeedsVoiceUpgrade(old) && old.Assets.Count(asset => asset.IsLooseScenario) == 2 &&
                Find(old, "到着。").VoicePaths.Count == 1 && ProjectOrganizer.Run(old).Issues.Count == 0,
                "旧工程的散装脚本或语音证据未安全重建。");
            string manifest = Path.Combine(old.Root, ProjectOrganizer.Folder, "资源清单.jsonl");
            string before = SafeFiles.HashFile(manifest);
            var reopened = ProjectRepository.Open(old.Root);
            Require(ProjectOrganizer.Run(reopened).Issues.Count == 0 && SafeFiles.HashFile(manifest) == before &&
                reopened.Assets.Where(asset => priorHashes.ContainsKey(asset.Id)).All(asset => SafeFiles.HashFile(asset.RawPath) == priorHashes[asset.Id]),
                "重复整理改写了旧项目原件或整理清单。");
        });

        test("Ren'Py 旧项目发现原 RPA 的 SHA-256 漂移时保留旧导出", () =>
        {
            var old = OpenLegacyProject(Extract(root, "renpy-old-hash-drift"));
            var hashes = old.Assets.ToDictionary(asset => asset.Id, asset => SafeFiles.HashFile(asset.RawPath));
            string archive = Path.Combine(old.Document.SourceRoot, "game", "task12-scripts.rpa");
            using (var edited = new FileStream(archive, FileMode.Append, FileAccess.Write)) edited.WriteByte(0x19);
            string changed = SafeFiles.HashFile(archive);
            var report = ProjectTextService.Run(old);
            Require(report.Errors.Count != 0 && ProjectTextService.NeedsVoiceUpgrade(old) && old.Assets.All(asset => !asset.IsLooseScenario) &&
                old.Lines.Count == 0 && SafeFiles.HashFile(archive) == changed &&
                old.Assets.All(asset => hashes[asset.Id] == SafeFiles.HashFile(asset.RawPath)),
                "漂移的 RPA 仍被当作同版原件，或重新解析覆盖了已有导出。");
        });
    }

    internal static void CreateGame(string folder)
    {
        string game = Path.Combine(folder, "game");
        string translation = Path.Combine(game, "tl", "french");
        Directory.CreateDirectory(translation);
        File.WriteAllText(Path.Combine(game, "script.rpy"), Story.ReplaceLineEndings("\r\n") + "\r\n", new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(translation, "script.rpy"), Translation + "\n", new UTF8Encoding(false));
        File.WriteAllBytes(Path.Combine(game, "card.png"), PixelPng);
        File.WriteAllBytes(Path.Combine(game, "p05.wav"), Wave(182));
        WriteRpa(Path.Combine(game, "task12-scripts.rpa"),
            ("definitions.rpy", Encoding.UTF8.GetBytes(Declarations + "\n")),
            ("p00.png", PixelPng), ("p01.png", PixelPng),
            ("p02.png", PixelPng), ("p03.png", PixelPng), ("mismatch.png", PixelPng),
            ("memory.png", PixelPng), ("misleading.png", PixelPng));
        WriteRpa(Path.Combine(game, "task12-media.rpa"),
            ("extra.rpy", "image disputed = \"other.png\"\n"u8.ToArray()), ("other.png", PixelPng),
            ("audio/p04.wav", Wave(145)), ("p06.wav", Wave(194)),
            ("p07.wav", Wave(205)), ("p08.wav", Wave(219)), ("p09.wav", Wave(230)), ("bad.wav", "RIFFbad"u8.ToArray()));
    }

    private static ProjectSession Extract(string root, string testName, Action<string>? alterGame = null)
    {
        string folder = Path.Combine(root, testName);
        string source = Path.Combine(folder, "source");
        CreateGame(source);
        alterGame?.Invoke(Path.Combine(source, "game"));
        var candidate = new GameScanner().Scan(source).Candidates.Single(item => item.EngineId == "renpy" && item.CanExtract);
        return new ExtractionService().Extract(candidate, Path.Combine(folder, "output"));
    }

    private static ProjectSession OpenLegacyProject(ProjectSession project)
    {
        project.Assets.RemoveAll(asset => asset.IsLooseScenario);
        ProjectRepository.WriteAssetIndex(project);
        project.Document.StaticScenarioLooseCollected = false;
        DataJson.Save(project.ProjectFile, project.Document);
        return ProjectRepository.Open(project.Root);
    }

    private static DialogueLine Find(ProjectSession project, string text) => project.Lines.Single(line => line.Original == text);

    private static void RequireCategory(ProjectSession project, string name, string category, string operation)
    {
        var resource = project.Assets.Single(asset => Path.GetFileName(asset.Name) == name);
        Require(resource.BrowseCategory == category && resource.CategoryEvidence.Contains(operation, StringComparison.Ordinal),
            $"{name} 的用途应为 {category}，得到 {resource.BrowseCategory} [{resource.CategoryEvidence}]。");
    }

    private static void Require(bool value, string evidence)
    {
        if (!value) throw new InvalidDataException(evidence);
    }

    private static byte[] Wave(byte sample)
    {
        // RIFF/WAVE, four mono signed 16-bit PCM frames at 8 kHz.
        byte[] bytes = Convert.FromHexString("524946462C00000057415645666D74201000000001000100401F0000803E00000200100064617461080000000000000000000000");
        bytes[46] = sample;
        return bytes;
    }

    private static void WriteRpa(string path, params (string Name, byte[] Payload)[] entries)
    {
        using var archive = File.Create(path);
        archive.Position = 25;
        using var index = new MemoryStream();
        using var pickle = new BinaryWriter(index);
        pickle.Write(new byte[] { 0x80, 2, (byte)'}' });
        foreach (var (name, payload) in entries)
        {
            byte[] key = Encoding.UTF8.GetBytes(name);
            pickle.Write((byte)'X');
            pickle.Write(key.Length);
            pickle.Write(key);
            pickle.Write((byte)']');
            pickle.Write((byte)'J');
            pickle.Write((int)archive.Position);
            pickle.Write((byte)'J');
            pickle.Write(payload.Length);
            pickle.Write(new byte[] { 0x86, (byte)'a', (byte)'s' });
            archive.Write(payload);
        }
        pickle.Write((byte)'.');
        long indexOffset = archive.Position;
        archive.Position = 0;
        archive.Write(Encoding.ASCII.GetBytes($"RPA-2.0 {indexOffset:x16}\n"));
        archive.Position = indexOffset;
        index.Position = 0;
        using var compressed = new ZLibStream(archive, CompressionLevel.Fastest);
        index.CopyTo(compressed);
    }
}
