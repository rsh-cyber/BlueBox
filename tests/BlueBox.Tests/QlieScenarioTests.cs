using System.IO;
using System.Text;
using BlueBox.Core;
using static QlieScenarioFixture;

internal static class QlieScenarioTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("QLIE FilePack 与散装剧本在原始字节位置证明台词、语音和媒体用途", () =>
        {
            var project = Extract(root, "归档和散装", CreateGame);
            var report = ProjectTextService.Run(project);
            Require(report.Mode.StartsWith("QLIE", StringComparison.Ordinal) && report.Errors.Count == 0 &&
                report.ParsedScripts == 2 && report.DisplayFragments == 3 && report.VoiceBindings == 1,
                "PACK/QLIE 入口未建立静态剧本、散装剧本和唯一语音证据。");
            Require(ProjectOrganizer.Run(project).Issues.Count == 0, "QLIE 整理失败。");

            var script = Member(project, Main);
            var dialogue = project.Lines.Single(row => row.Original == Spoken);
            byte[] raw = File.ReadAllBytes(script.RawPath);
            int voiceOffset = raw.AsSpan().IndexOf(Japanese.GetBytes("％ck_0101％"));
            int textOffset = raw.AsSpan().IndexOf(Japanese.GetBytes("「声が聞こえる。"));
            Require(voiceOffset >= 0 && textOffset >= 0 && dialogue.ScriptOffset == textOffset &&
                dialogue.SourceLine == 11 && dialogue.SourceScript == script.Id && dialogue.Speaker == "千景" &&
                dialogue.NativeSection == "Main" && dialogue.VoiceCall is { ByteOffset: var at, Line: 10 } &&
                at == voiceOffset && dialogue.VoiceName == "Voice/ck_0101" &&
                dialogue.VoicePaths.SequenceEqual([Member(project, Voice).RawPath]),
                "CP932 对话、标签、语音字节位置或严格引擎路径不符。");
            Require(project.Lines.Single(row => row.Original == "森が静かだ。") is { Speaker: "", VoiceCall: null },
                "紧邻绑定被带到下一段旁白。");

            var loose = Member(project, Loose);
            var dialogueLoose = project.Lines.Single(row => row.Original == LooseLine);
            byte[] wide = File.ReadAllBytes(loose.RawPath);
            Require(loose.IsLooseScenario && dialogueLoose.Speaker == "皐月" && dialogueLoose.SourceLine == 3 &&
                dialogueLoose.ScriptOffset == wide.AsSpan().IndexOf(Encoding.Unicode.GetBytes(LooseLine)),
                "散装 UTF-16LE 的 BOM、CR 或同行说话人导致字节位置、行号丢失。");

            AssertUse(project, Background, "背景", "^iload", "Image/回廊.png",
                raw.AsSpan().IndexOf("^iload,BG1,"u8));
            AssertUse(project, Composite, "背景", "^iload", "Image/灯火.argb",
                raw.AsSpan().IndexOf("^iload,BG2,"u8));
            AssertUse(project, Sequence, "背景", "^iload", "Image/moving.b",
                raw.AsSpan().IndexOf(Japanese.GetBytes("^iload,BG1,moving.b")));
            AssertUse(project, Sound, "音效", "^sload", "Sound/扉", raw.AsSpan().IndexOf("^sload,SE1,"u8));
            AssertUse(project, Music, "音乐", "^mload", Music, raw.AsSpan().IndexOf("^mload,BGM1,"u8));
            AssertUse(project, Voice, "语音", "％", "Voice/ck_0101", voiceOffset);
            AssertUse(project, "Image/散装.png", "背景", "^iload", "Image/散装.png",
                wide.AsSpan().IndexOf(Encoding.Unicode.GetBytes("^iload")));
            Require(Member(project, "Images/BG/unused.png").BrowseCategory != "背景" &&
                Member(project, "Audio/Voice/ck_0101.ogg").BrowseCategory != "语音",
                "仅按目录名猜测了角色，或在引擎语音目录之外使用了同名音轨。");
        });

        test("QLIE 核对 DPNG 与 ARGB 合成预览和 ABMP 原件与单独帧的 SHA-256", () =>
        {
            var project = Extract(root, "媒体容器", CreateGame);
            ProjectTextService.Run(project);
            var reopened = ProjectRepository.Open(project.Root);
            ResourceGroups.Apply(reopened);
            var dpng = Member(reopened, Background);
            var argb = Member(reopened, Composite);
            var abmp = Member(reopened, Sequence);
            VerifyImage(dpng, Dpng(), "DpngFormat", 2, 1);
            VerifyImage(argb, Argb(), "ArgbFormat", 1, 1);
            Require(HgJpeg.Decode(File.ReadAllBytes(dpng.PreviewPath), 2, 1)
                    .SequenceEqual(new byte[] { 24, 56, 88, 255, 24, 56, 88, 255 }) &&
                HgJpeg.Decode(File.ReadAllBytes(argb.PreviewPath), 1, 1)[3] == 190,
                "DPNG 未装配完整瓦片，或 ARGB 未应用原始透明度。");
            Require(File.ReadAllBytes(abmp.RawPath).SequenceEqual(Abmp()) &&
                abmp.Sha256 == SafeFiles.HashFile(abmp.RawPath) && abmp.HgFrames is [var frame] &&
                frame.Width == 1 && frame.Height == 1 &&
                frame.Sha256 == SafeFiles.HashFile(Path.Combine(reopened.Root, frame.Path)) &&
                !Path.GetFullPath(Path.Combine(reopened.Root, frame.Path)).Equals(abmp.RawPath, StringComparison.OrdinalIgnoreCase) &&
                !reopened.Assets.Any(row => row.Id != abmp.Id && row.BrowseCategory == "背景" &&
                    row.Name.EndsWith("frame.png", StringComparison.OrdinalIgnoreCase)),
                "ABMP 帧的预览/原件层级或摘要不完整，或子帧被冒充实体资源。");
        });

        test("QLIE GameData 封包与同目录散装媒体共享引擎路径", () =>
        {
            var project = Extract(root, "GameData 安装", folder => CreateGame(Path.Combine(folder, "GameData")));
            var report = ProjectTextService.Run(project);
            var loose = Member(project, "GameData/Image/散装.png");
            Require(report.ParsedScripts == 2 && report.VoiceBindings == 1 &&
                project.Document.PackageCoverage.Any(row => row.Format == "PACK/QLIE" &&
                    row.Source.Replace('\\', '/') == "GameData/data0.pack") &&
                project.Document.ScriptResourceUses?.Any(use => use.AssetId == loose.Id &&
                    use.Reference == "Image/散装.png" && use.Category == "背景") == true &&
                project.Lines.Any(line => line.Original == LooseLine && line.SourceScript == "GameData/scenario/loose.s"),
                "GameData 散装来源的物理路径和虚拟资源路径未区分。");
        });

        test("QLIE 动态路径、别名、重复资源、非相邻语音与控制行保持待核", () =>
        {
            var project = Extract(root, "动态和重名", folder =>
            {
                Directory.CreateDirectory(folder);
                Pack(folder, Archive, (Main, Encoding.UTF8.GetBytes(
                    """
                    @@@Library\Avg\header.s
                    @@Main
                    ^iload,BG1,"Image\room"+ResultStr[0]
                    ^iload,BG1,#room
                    ^iload,BG1,../outside.png
                    ^iload,BG1,twin
                    ^iload,BG1,decoy.png
                    ^iload,custom,unused.png
                    ^bg,Image\unused.png
                    【門番】^iload,BG1,unused.png
                    ^cbase,角色,大,日常
                    ^cface,,unused.png
                    ^sload,SE1,broken
                    ^mload,BGM1,unmapped
                    @注釈は台詞ではない
                    〖門番〗
                    ％dup％
                    「重名。」
                    ％first％
                    ％second％
                    「同時。」
                    〖門番〗
                    ％first％
                    \jmp,@@After
                    @@After
                    「跳躍。」
                    ％missing％
                    「欠落。」
                    ％ResultStr[0]％
                    「動的。」
                    ％first％
                    ^select,進む,待つ
                    「選択後。」
                    ^select1,"扉を開ける","ここで待つ"
                    ％first％

                    「別の段落。」
                    """)),
                    ("Image/twin.png", Pixel), ("Image/twin.argb", Argb()), ("Other/decoy.png", Pixel),
                    ("Image/unused.png", Pixel), ("Image/room.png", Pixel), ("Outside.png", Pixel), ("Voice/dup.wav", Wave),
                    ("Voice/first.wav", Wave), ("Voice/second.wav", Wave), ("Other/missing.wav", Wave),
                    ("Music/unmapped.wav", Wave), ("Sound/broken.wav", "RIFFinvalid"u8.ToArray()));
                Pack(folder, "data1.pack", ("Voice/dup.wav", Wave));
            });
            var report = ProjectTextService.Run(project);
            Require(report.Errors.Count == 0 && report.ParsedScripts == 1 && report.VoiceBindings == 0 &&
                project.Document.ScriptResourceUses is not { Count: > 0 }, "动态、歧义、别名或旁路资源产生了肯定证据。");
            Require(project.Lines.Where(line => line.Kind == "choice").Select(line => line.Original)
                    .SequenceEqual(["進む", "待つ", "扉を開ける", "ここで待つ"]) &&
                project.Lines.Single(line => line.Original == "「重名。」").VoiceStatus == "ambiguous-reference" &&
                project.Lines.Single(line => line.Original == "「欠落。」").VoiceStatus == "missing-reference" &&
                project.Lines.Single(line => line.Original == "「跳躍。」") is { VoiceCall: null, Speaker: "" } &&
                project.Lines.Where(line => line.Original is "「同時。」" or "「動的。」" or "「選択後。」" or "「別の段落。」")
                    .All(line => line.VoiceCall == null) &&
                project.Lines.All(line => !line.Original.Contains("注釈", StringComparison.Ordinal)) &&
                report.Pending.Any(note => note.Contains("Image/twin", StringComparison.Ordinal)) &&
                report.Pending.Any(note => note.Contains("Sound/broken", StringComparison.Ordinal)) &&
                report.Pending.Any(note => note.Contains("動的", StringComparison.Ordinal) || note.Contains("静态", StringComparison.Ordinal)),
                "没有把同路径冲突、控制边界、缺少原件或表达式区分开。");
        });

        test("QLIE 严格读取各编码并隔离无效 BOM、二进制和重复脚本", () =>
        {
            var project = Extract(root, "编码和脚本歧义", folder =>
            {
                Directory.CreateDirectory(folder);
                Pack(folder, Archive, (Main, Encoded("@@Main\n短い文。\n", new UTF8Encoding(true, true))),
                    ("scenario/no-bom.s", Encoding.UTF8.GetBytes("@@Utf8\n風鈴🎐。\n")),
                    ("scenario/wide.s", Encoding.Unicode.GetBytes("@@Wide\n灯籠。\n")),
                    ("scenario/dupe.s", "@@Archive\nshadow\n"u8.ToArray()),
                    ("scenario/broken-utf8.s", [0xef, 0xbb, 0xbf, 0x40, 0x40, 0x61, 0x0a, 0xff]),
                    ("scenario/broken-utf16.s", [0xff, 0xfe, 0x40, 0x00, 0x3d, 0xd8]),
                    ("scenario/broken-cp932.s", [0x40, 0x40, 0x61, 0x0a, 0x82]),
                    ("scenario/compiled.s", [0x89, 0x50, 0x00, 0x01, 0x00, 0x0a]),
                    ("scenario/unknown.s", "encryption block marker"u8.ToArray()));
                Write(folder, "scenario/dupe.s", "@@Loose\nshadow\n"u8.ToArray());
            });
            var report = ProjectTextService.Run(project);
            Require(report.ParsedScripts == 3 && report.FailedScripts == 7 && report.Errors.Count == 0 &&
                project.Lines.Select(line => line.Original).ToHashSet().SetEquals(["短い文。", "風鈴🎐。", "灯籠。"]),
                "损坏编码、二进制或重名脚本影响独立明文脚本或产生伪台词。");
            string[] rejected = ["dupe.s", "broken-utf8.s", "broken-utf16.s", "broken-cp932.s", "compiled.s", "unknown.s"];
            Require(rejected.All(name => report.Pending.Any(note => note.Contains(name, StringComparison.Ordinal))),
                "脚本解析待核缺少来源定位。");
        });

        test("QLIE 重开拒绝长度相同但已被篡改的脚本、语音或转换预览", () =>
        {
            var project = Extract(root, "重开校验", CreateGame);
            ProjectTextService.Run(project);
            var reopened = ProjectRepository.Open(project.Root);
            ResourceGroups.Apply(reopened);
            Require(reopened.Lines.Single(line => line.Original == Spoken).VoicePaths.Count == 1 &&
                Member(reopened, Background).BrowseCategory == "背景" && Member(reopened, Composite).BrowseCategory == "背景",
                "修改前重开缺少媒体用途或语音。");

            Corrupt(Member(reopened, Voice).RawPath);
            Corrupt(Member(reopened, Background).PreviewPath);
            var damagedMedia = ProjectRepository.Open(project.Root);
            ResourceGroups.Apply(damagedMedia);
            Require(damagedMedia.Lines.Single(line => line.Original == Spoken).VoicePaths.Count == 0 &&
                Member(damagedMedia, Background).BrowseCategory != "背景" &&
                Member(damagedMedia, Composite).BrowseCategory == "背景",
                "修改媒体后仍信任损坏的音轨或预览，或取消了无关图片的原生证据。");

            var raw = Member(damagedMedia, Main);
            Corrupt(raw.RawPath);
            var damagedScript = ProjectRepository.Open(project.Root);
            ResourceGroups.Apply(damagedScript);
            Require(Member(damagedScript, Composite).BrowseCategory != "背景" &&
                Member(damagedScript, "Image/散装.png").BrowseCategory == "背景" &&
                damagedScript.Lines.Any(line => line.Original == Spoken),
                "修改脚本后仍信任相关引用、误伤独立来源或清空了原有台词。");
        });

        test("QLIE 拒绝含有效标记但超出物理行预算的剧本", () =>
        {
            var project = Extract(root, "剧本行预算", folder =>
            {
                Directory.CreateDirectory(folder);
                var oversized = Encoding.UTF8.GetBytes("@@Large\n" + string.Concat(Enumerable.Repeat("風\n", 65_536)));
                Pack(folder, Archive, ("scenario/large.s", oversized),
                    ("scenario/valid.s", Encoding.UTF8.GetBytes("@@Small\n短い文。\n")));
            });
            var report = ProjectTextService.Run(project);
            Require(report is { ParsedScripts: 1, FailedScripts: 1 } &&
                project.Lines.Select(line => line.Original).SequenceEqual(["短い文。"]) &&
                report.Pending.Any(note => note.Contains("large.s", StringComparison.Ordinal) &&
                    note.Contains("物理行", StringComparison.Ordinal)),
                "超量文本被写入，或独立剧本被连带丢弃。");
        });

        test("QLIE 旧项目复核原始封包再补收散装脚本", () =>
        {
            foreach (bool tampered in new[] { false, true })
            {
                string home = Path.Combine(root, tampered ? "QLIE 旧项目漂移" : "QLIE 旧项目回填");
                string game = Path.Combine(home, "游戏");
                CreateGame(game);
                var candidate = Candidate(game);
                candidate.LooseScenarios.Clear();
                var project = new ExtractionService().Extract(candidate, Path.Combine(home, "导出"));
                var original = project.Assets.ToDictionary(asset => asset.Id, asset => SafeFiles.HashFile(asset.RawPath));
                project.Document.StaticScenarioLooseCollected = false;
                project.Document.NativeScenarioRevision = 0;
                DataJson.Save(project.ProjectFile, project.Document);
                if (tampered) Corrupt(Path.Combine(game, Archive), 16); // Change a payload byte; keep the FilePack directory readable.

                var reopened = ProjectRepository.Open(project.Root);
                var report = ProjectTextService.Run(reopened);
                Require(original.All(before => reopened.Assets.Any(asset => asset.Id == before.Key &&
                    SafeFiles.HashFile(asset.RawPath) == before.Value)), "原始导出在迁移中发生变化。");
                if (tampered)
                    Require(report.Errors.Any(note => note.Contains("输入文件已变化", StringComparison.Ordinal)) &&
                        !reopened.Assets.Any(asset => asset.IsLooseScenario),
                        "原始封包变化后仍迁入散装脚本。");
                else
                    Require(report.Errors.Count == 0 && reopened.Lines.Any(line => line.Original == LooseLine) &&
                        Member(reopened, Loose).IsLooseScenario && reopened.Document.StaticScenarioLooseCollected,
                        "未能在原始封包 SHA-256 一致时无损补收归属脚本。");
            }
        });
    }

    internal static void CreateGame(string folder) => QlieScenarioFixture.CreateGame(folder);

    private static ProjectSession Extract(string root, string name, Action<string> create)
    {
        string home = Path.Combine(root, "QLIE " + name);
        string game = Path.Combine(home, "游戏");
        create(game);
        return new ExtractionService().Extract(Candidate(game), Path.Combine(home, "导出"));
    }

    private static GameCandidate Candidate(string game) => new GameScanner().Scan(game).Candidates.Single(candidate =>
        candidate.CanExtract && ScanInventory.Same(candidate.Root, game) &&
        candidate.PackageCoverage.Any(row => row.Format == "PACK/QLIE" && row.DirectoryReadable));

    private static AssetRecord Member(ProjectSession project, string path) => project.Assets.Single(row =>
        string.Equals((row.Package.EndsWith(".pack", StringComparison.OrdinalIgnoreCase)
            ? row.ArchiveMember ?? row.OriginalName ?? row.Name : row.Package).Replace('\\', '/'),
            path, StringComparison.OrdinalIgnoreCase));

    private static void AssertUse(ProjectSession project, string member, string category, string operation, string reference, int offset)
    {
        var asset = Member(project, member);
        var uses = project.Document.ScriptResourceUses ?? [];
        Require(offset >= 0 && uses.Any(use => use.AssetId == asset.Id && use.Category == category &&
            use.ByteOffset == offset && use.Operation == "QLIE " + operation && use.Reference == reference) &&
            asset.BrowseCategory == category && asset.CategoryEvidence.Contains($"@0x{offset:X}", StringComparison.Ordinal),
            member + " 的分类、命令、引用或字节位置未核验。");
    }

    private static void VerifyImage(AssetRecord asset, byte[] raw, string reader, int width, int height)
    {
        Require(asset.PayloadReader?.EndsWith(reader, StringComparison.Ordinal) == true && asset.Kind == "image" &&
            File.ReadAllBytes(asset.RawPath).SequenceEqual(raw) && asset.Sha256 == SafeFiles.HashFile(asset.RawPath) &&
            asset.CanPreview && asset.PreviewSha256 == SafeFiles.HashFile(asset.PreviewPath) &&
            asset.PreviewByteLength == new FileInfo(asset.PreviewPath).Length && asset.Width == width && asset.Height == height &&
            asset.BrowseCategory == "背景", asset.Name + " 的原件或合成预览未保留、未校验。");
    }

    private static void Corrupt(string path, int? offset = null)
    {
        byte[] data = File.ReadAllBytes(path);
        data[offset ?? data.Length - 1] ^= 1;
        File.WriteAllBytes(path, data);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
