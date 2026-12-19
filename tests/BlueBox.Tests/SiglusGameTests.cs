using System.Buffers.Binary;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BlueBox.Core;

internal static class SiglusGameTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("Siglus 校验 Scene 目录及同根媒体后拥有 OVK、G00 和 G01 入口", () =>
        {
            string input = MakeGame(root, "recognized", ArchiveDirectory());
            Write(input, "g00/shared.g00", TrueColor());
            Write(input, "g00/shared.g01", MultipleRegions());
            Write(input, "koe/z0001.ovk", Ovk());
            var report = new GameScanner().Scan(input);
            var siglus = report.Candidates.Single(game => game.EngineId == "siglus");
            Require(siglus.Engine == "SiglusEngine" && siglus.CanExtract && siglus.Confidence == "confirmed", "必须经正常扫描确认 Siglus 入口。");
            Require(siglus.Packages.Count == 4 && siglus.EstimatedEntries == 4 &&
                siglus.PackageCoverage.Single(row => row.Source == "Scene.pck").DirectoryEntries == 1,
                "包索引及媒体来源必须同根登记，音轨不能被 RealLive / OVK 候选抢占。");
            Require(report.Candidates.All(game => game.EngineId is not ("reallive-voice" or "kinetic" or "catalog-archives")) &&
                siglus.AdditionalEntrances.Count == 0, "已验证的 Siglus 自有资源不能被旧入口重复提取。");
        });

        test("越界 Scene 和异根 G00 不会抢占已有 OVK 或建立 Siglus 入口", () =>
        {
            byte[] invalid = ArchiveDirectory();
            Put(invalid, 68, invalid.Length + 1);
            string broken = MakeGame(root, "bad-index", invalid);
            Write(broken, "g00/bg.g00", TrueColor());
            Write(broken, "koe/z0001.ovk", Ovk());
            var bad = new GameScanner().Scan(broken);
            Require(bad.Candidates.All(game => game.EngineId != "siglus") &&
                bad.Candidates.Any(game => game.EngineId == "reallive-voice" && game.CanExtract),
                "无效 Scene 索引不能影响独立 OVK 读取器。");
            string parent = Path.Combine(root, "siglus-isolation");
            string valid = MakeGame(parent, "scene-only", ArchiveDirectory());
            Write(Path.Combine(parent, "separate"), "g00/bg.g00", TrueColor());
            Require(new GameScanner().Scan(parent).Candidates.All(game => game.EngineId != "siglus") &&
                new GameScanner().Scan(valid).Candidates.All(game => game.EngineId != "siglus"), "媒体证据必须位于同一安装根。");
        });

        test("Siglus G00 与 G01 原件分别保存且 PNG 保留区域位置和透明度", () =>
        {
            string input = MakeGame(root, "rasters", ArchiveDirectory());
            Write(input, "g00/shared.g00", TrueColor());
            Write(input, "g00/shared.g01", MultipleRegions());
            Write(input, "g00/palette.g01", IndexedColor());
            var project = Extract(input, Path.Combine(root, "siglus-rasters-output"));
            var original = project.Assets.Single(asset => asset.Name == "shared.g00");
            var localized = project.Assets.Single(asset => asset.Name == "shared.g01");
            var palette = project.Assets.Single(asset => asset.Name == "palette.g01");
            Require(original.RawPath != localized.RawPath && original.PreviewPath != localized.PreviewPath &&
                original.Kind == "image" && localized.Kind == "image", "两个图层版本的资源及预览路径不能冲突。");
            Require(Pixel(original.PreviewPath).SequenceEqual(new byte[] { 16, 32, 64, 255 }) &&
                Pixel(palette.PreviewPath).SequenceEqual(new byte[] { 12, 24, 48, 75 }), "type 0、type 1 像素及透明度应正确。");
            Require(localized.HgFrames is [var first, var second] && first.OffsetX == 0 && second.OffsetX == 1 &&
                Pixel(Path.Combine(project.Root, first.Path)).SequenceEqual(new byte[] { 31, 63, 127, 191 }) &&
                Pixel(Path.Combine(project.Root, second.Path)).SequenceEqual(new byte[] { 9, 18, 36, 72 }), "按区域分别转 PNG，并保留两个源偏移。");
        });

        test("Siglus 无法确认剧本密钥时保留包原件并继续导出可播放 OVK 与 NWA", () =>
        {
            string input = MakeGame(root, "unknown-key", ArchiveDirectory());
            Write(input, "g00/bg.g00", TrueColor());
            Write(input, "koe/z0001.ovk", Ovk());
            Write(input, "koe/0001/z000100003.nwa", Nwa());
            var project = Extract(input, Path.Combine(root, "siglus-unknown-key-output"));
            var source = project.Assets.Single(asset => asset.Package.Equals("Scene.pck", StringComparison.OrdinalIgnoreCase));
            Require(source.Name == "Scene.pck" && source.State.Contains("待核") && source.Sha256 == SafeFiles.HashFile(Path.Combine(input, "Scene.pck")) &&
                project.Document.PackageCoverage.Single(row => row.Source == "Scene.pck").Unexported == 1,
                "保留整包并报告未能读取的目录条数。");
            var audio = project.Assets.Where(asset => asset.Kind == "audio").ToArray();
            Require(audio.Length == 2 && audio.All(asset => asset.Category == "语音") &&
                audio.Any(asset => File.ReadAllBytes(asset.RawPath).AsSpan().StartsWith("RIFF"u8)) &&
                audio.Any(asset => File.ReadAllBytes(asset.RawPath).AsSpan().StartsWith("OggS"u8)),
                "保留可独立核验的 Ogg 和标准 PCM WAV。");
            var text = ProjectTextService.Run(project);
            Require(project.Lines.Count == 0 && text.Pending.Count > 0, "未验证的剧本不能产生文案或音轨绑定。");
        });

        test("Siglus 图像损坏时保留原始 G01 并拒绝生成预览", () =>
        {
            string input = MakeGame(root, "damaged-raster", ArchiveDirectory());
            Write(input, "g00/bg.g00", TrueColor());
            var invalid = MultipleRegions();
            Put(invalid, 9 + 24 * 2, invalid.Length);
            Write(input, "g00/bg.g01", invalid);
            var project = Extract(input, Path.Combine(root, "siglus-damaged-raster-output"));
            var asset = project.Assets.Single(item => item.Name == "bg.g01");
            Require(asset.Error.Length != 0 && asset.PreviewPath.Length == 0 && asset.HgFrames is not { Count: > 0 } &&
                File.ReadAllBytes(asset.RawPath).SequenceEqual(invalid), "损坏的像素流只可保留原件。");
        });

        test("Siglus 从同根封包到剧情、NWA 优先语音和汉化重开", () =>
        {
            string input = MakeGame(root, "paired", SiglusArchiveTests.MakePack([("intro", DisplayScene("名前", "日本語です", "地の文"))]));
            Write(input, "Gameexe.dat", SiglusArchiveTests.MakeGameexe("#GAMENAME = \"fixture\"\r\n"));
            Write(input, "scene.chs", SiglusArchiveTests.MakePack([("intro", DisplayScene("译名", "中文译文", "中文旁白"))]));
            Write(input, "g00/bg01.g00", TrueColor());
            Write(input, "koe/z0001.ovk", Ovk(slot: 3));
            Write(input, "koe/0001/z000100003.nwa", Nwa());
            var project = Extract(input, Path.Combine(root, "siglus-paired-output"));
            var result = ProjectTextService.Run(project);
            Require(result.Errors.Count == 0 && project.Lines.Count == 2 && project.Document.NativeScenarioRevision == 1,
                "封包字节码进入现有项目文本入口，记录初始本机修订。");
            var spoken = project.Lines.Single(line => line.Kind == "dialogue");
            Require(spoken.Speaker == "名前" && spoken.Original == "日本語です" &&
                spoken.PatchReadings is [{ Speaker: "译名", Text: "中文译文" }] &&
                spoken.VoiceCall is { RawId: "100003", Reference: "koe/0001/z000100003.nwa", Line: 10 } &&
                spoken.VoicePaths is [{ } voice] && File.ReadAllBytes(voice).AsSpan().StartsWith("RIFF"u8),
                "静态句位与译名保留，固定目录的松散 NWA 优先于 OVK 中同编号音轨。");
            Require(project.Lines.Any(line => line.Kind == "narration" && line.Speaker.Length == 0 &&
                line.PatchReadings is [{ Text: "中文旁白" }]), "同名剧本也应保留逐句旁白对照。");
            ProjectOrganizer.Run(project);
            var opened = ProjectRepository.Open(project.Root);
            Require(opened.Lines.Single(line => line.Id == spoken.Id).PatchReadings?.Count == 1 &&
                opened.Lines.Single(line => line.Id == spoken.Id).VoicePaths.Count == 1, "完整项目重开保持证明。");
            string originalScript = opened.Assets.Single(asset => asset.Id == spoken.SourceScript).RawPath;
            string dialoguePath = Path.Combine(project.Root, "文本", "台词与原语音.jsonl");
            string stable = SafeFiles.HashFile(dialoguePath);
            File.AppendAllText(originalScript, "edited fixture");
            var stale = ProjectRepository.Open(project.Root).Lines.Single(line => line.Id == spoken.Id);
            Require(stale.VoicePaths.Count == 0 && stale.PatchReadings is not { Count: > 0 } &&
                SafeFiles.HashFile(dialoguePath) == stable, "剧本指纹变化时撤回对照和音轨展示，保留磁盘索引。");
        });

        test("Siglus 拒绝同名同条数但调换字符串槽的汉化场景", () =>
        {
            string input = MakeGame(root, "wrong-slot", SiglusArchiveTests.MakePack([("intro", DisplayScene("名前", "日本語です", "地の文"))]));
            Write(input, "scene.chs", SiglusArchiveTests.MakePack([("intro", DisplayScene("译名", "中文译文", "中文旁白", reorder: true))]));
            Write(input, "g00/bg01.g00", TrueColor());
            var project = Extract(input, Path.Combine(root, "siglus-wrong-slot-output"));
            var report = ProjectTextService.Run(project);
            Require(project.Lines.Count == 4 && project.Lines.Count(line => line.PatchOnly) == 2 &&
                project.Lines.Where(line => !line.PatchOnly).All(line => line.PatchReadings is not { Count: > 0 }) &&
                report.Pending.Any(issue => issue.Contains("槽位结构不一致")), "相同场景名和行数不足以配对。");
        });

        test("Siglus CGTABLE2 只给同名图像提供 CG 证据", () =>
        {
            string input = MakeGame(root, "gallery", ArchiveDirectory());
            Write(input, "g00/bg01.g00", TrueColor());
            Write(input, "g00/bg02.g00", TrueColor());
            Write(input, "dat/mode.cgm", Gallery("bg01"));
            var project = Extract(input, Path.Combine(root, "siglus-gallery-output"));
            ResourceGroups.Apply(project);
            var gallery = project.Assets.Single(asset => asset.Name == "bg01.g00");
            var other = project.Assets.Single(asset => asset.Name == "bg02.g00");
            Require(gallery.BrowseCategory == "CG" && gallery.CategoryEvidence.Contains("CGTABLE2") &&
                other.BrowseCategory == "背景" && !other.CategoryEvidence.Contains("CGTABLE2"),
                "鉴赏表精确命中的证据独立于普通文件名前缀。");
        });

        test("Siglus 缺失可选配置或汉化包时仍提取明文原脚本及媒体", () =>
        {
            string input = MakeGame(root, "missing-companion", SiglusArchiveTests.MakePack([("intro", DisplayScene("名前", "日本語です", "地の文"))]));
            Write(input, "scene.chs", SiglusArchiveTests.MakePack([("intro", DisplayScene("译名", "中文译文", "中文旁白"))]));
            Write(input, "Gameexe.dat", SiglusArchiveTests.MakeGameexe("#GAMENAME = \"fixture\"\r\n"));
            Write(input, "g00/bg01.g00", TrueColor());
            var candidate = new GameScanner().Scan(input).Candidates.Single(entry => entry.EngineId == "siglus");
            File.Delete(Path.Combine(input, "scene.chs"));
            File.Delete(Path.Combine(input, "Gameexe.dat"));
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "siglus-missing-companion-output"));
            ProjectTextService.Run(project);
            Require(project.Lines.Count == 2 && project.Assets.Any(asset => asset.Name == "bg01.g00" && asset.CanPreview) &&
                project.Document.PackageCoverage.Where(row => row.Source != "Scene.pck").All(row => row.Unexported == 1),
                "不可读配置或覆盖包只能影响各自来源。");
        });

        test("Siglus 重新提取时隔离旧目录读取器工程的索引身份", () =>
        {
            string input = MakeGame(root, "old-catalog", ArchiveDirectory());
            Write(input, "g00/bg01.g00", TrueColor());
            string output = Path.Combine(root, "siglus-old-catalog-output");
            Directory.CreateDirectory(output);
            string document = Path.Combine(output, "bluebox.project.json");
            DataJson.Save(document, new ProjectDocument { Engine = "独立格式读取器", SourceRoot = input });
            string previous = SafeFiles.HashFile(document);
            bool blocked = false;
            try { Extract(input, output); }
            catch (IOException error) when (error.Message.Contains("新建项目", StringComparison.Ordinal)) { blocked = true; }
            Require(blocked && SafeFiles.HashFile(document) == previous && Directory.GetFileSystemEntries(output).Length == 1,
                "来源身份冲突时需保留旧工程并明确使用新项目。");
        });

        test("Siglus 目录证据决定子安装根并且不会被上一级程序合并", () =>
        {
            string library = Path.Combine(root, "siglus-containing-launcher");
            string left = MakeGame(library, "left", ArchiveDirectory());
            string right = MakeGame(library, "right", ArchiveDirectory());
            Write(library, "start.exe", new byte[64]);
            Write(left, "g00/bg.g00", TrueColor());
            Write(right, "g00/bg.g00", TrueColor());
            var installs = new GameScanner().Scan(library).Candidates.Where(game => game.EngineId == "siglus").ToArray();
            Require(installs.Select(game => game.Root).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals([left, right]) &&
                installs.All(game => game.PackageCoverage.Single().Source == "Scene.pck"),
                "同级 Siglus 安装目录必须独立拥有对应的 Scene 包。");
        });

        test("Siglus 重复 OVK 槽的一条坏载荷不能使另一条成为唯一语音", () =>
        {
            string input = MakeGame(root, "duplicate-audio", SiglusArchiveTests.MakePack([("intro", DisplayScene("名前", "日本語です", "地の文"))]));
            Write(input, "g00/bg01.g00", TrueColor());
            byte[] tone = ValkyriaEvidenceTests.CopyVorbisTone();
            byte[] duplicate = new byte[36 + 2 * tone.Length];
            Put(duplicate, 0, 2);
            for (int index = 0; index < 2; index++)
            {
                int row = 4 + 16 * index, start = 36 + index * tone.Length;
                Put(duplicate, row, tone.Length); Put(duplicate, row + 4, start);
                Put(duplicate, row + 8, 3); Put(duplicate, row + 12, tone.Length);
                tone.CopyTo(duplicate, start);
            }
            duplicate[^2] ^= 0x80;
            Write(input, "koe/z0001.ovk", duplicate);
            var project = Extract(input, Path.Combine(root, "siglus-duplicate-audio-output"));
            ProjectTextService.Run(project);
            Require(project.Lines.Single(line => line.Kind == "dialogue").VoicePaths.Count == 0 &&
                project.Assets.Any(asset => asset.Package.Equals(Path.Combine("koe", "z0001.ovk"), StringComparison.OrdinalIgnoreCase) &&
                    asset.Name == "z0001.ovk" && asset.Error.Contains("重复")), "有冲突的 OVK 目录只保留待核原包。");
        });

        test("Siglus 高优先级语音无法读取时保留待核并截断 OVK 回退", () =>
        {
            string input = MakeGame(root, "unavailable-voice", SiglusArchiveTests.MakePack([("intro", DisplayScene("名前", "日本語です", "地の文"))]));
            Write(input, "g00/bg01.g00", TrueColor());
            Write(input, "koe/z0001.ovk", Ovk(slot: 3));
            const string loose = "koe/0001/z000100003.nwa";
            Write(input, loose, Nwa());
            var candidate = new GameScanner().Scan(input).Candidates.Single(entry => entry.EngineId == "siglus");
            using var locked = new FileStream(Path.Combine(input, loose), FileMode.Open, FileAccess.Read, FileShare.None);
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "siglus-unavailable-voice-output"));
            ProjectTextService.Run(project);
            var line = project.Lines.Single(row => row.Kind == "dialogue");
            Require(line.VoicePaths.Count == 0 && line.VoiceCall?.Reference == loose &&
                project.Assets.Any(asset => asset.Name.EndsWith(".ogg") && asset.Kind == "audio"),
                "上层路径的物理存在必须早于载荷是否读出参与优先级判断。");
        });

        test("Siglus 超长单槽文本保留待核并继续正常旁白", () =>
        {
            string input = MakeGame(root, "text-budget", SiglusArchiveTests.MakePack([("intro",
                DisplayScene("名前", new string('文', 40_000), "地の文"))]));
            Write(input, "g00/bg01.g00", TrueColor());
            var project = Extract(input, Path.Combine(root, "siglus-text-budget-output"));
            var report = ProjectTextService.Run(project);
            Require(project.Lines is [{ Original: "地の文" }] && report.Pending.Any(issue => issue.Contains("字数")),
                "超长槽位不得反复扩张导出索引，后续有效显示仍能整理。");
        });

        test("Siglus 重开拒绝被换行的自动对照与语音，保留编辑和坏音频状态", () =>
        {
            string input = MakeGame(root, "edited-index", SiglusArchiveTests.MakePack([("intro", DisplayScene("名前", "日本語です", "地の文"))]));
            Write(input, "scene.chs", SiglusArchiveTests.MakePack([("intro", DisplayScene("译名", "中文译文", "中文旁白"))]));
            Write(input, "g00/bg01.g00", TrueColor());
            Write(input, "koe/z0001.ovk", Ovk(slot: 3));
            Write(input, "wav/bad.ogg", "OggS errors"u8.ToArray());
            var project = Extract(input, Path.Combine(root, "siglus-edited-index-output"));
            ProjectTextService.Run(project);
            var spoken = project.Lines.Single(row => row.Kind == "dialogue");
            var narration = project.Lines.Single(row => row.Kind == "narration");
            narration.VoiceCall = spoken.VoiceCall;
            narration.VoicePaths = [.. spoken.VoicePaths];
            narration.PatchReadings = spoken.PatchReadings;
            narration.Translation = "用户笔记";
            string index = Path.Combine(project.Root, "文本", "台词与原语音.jsonl");
            File.WriteAllText(index, ScenarioText.Serialize(project.Lines));
            string changed = SafeFiles.HashFile(index);
            var opened = ProjectRepository.Open(project.Root);
            var row = opened.Lines.Single(line => line.Id == narration.Id);
            Require(row.VoicePaths.Count == 0 && row.PatchReadings is not { Count: > 0 } &&
                row.Translation == "用户笔记" && SafeFiles.HashFile(index) == changed &&
                opened.Assets.Single(asset => asset.Name == "bad.ogg").Category == "待解码资源",
                "自动证据应与生成索引的指纹绑定，读取时保留现有编辑。");
        });
    }

    private static ProjectSession Extract(string input, string output)
    {
        _ = DataJson.Japanese;
        var game = new GameScanner().Scan(input).Candidates.Single(candidate => candidate.EngineId == "siglus");
        return new ExtractionService().Extract(game, output);
    }

    internal static byte[] ArchiveDirectory()
    {
        var data = new byte[122];
        Put(data, 0, 92);
        for (int at = 4; at <= 52; at += 8) Put(data, at, 92);
        Put(data, 52, 92); Put(data, 56, 1);
        Put(data, 60, 100); Put(data, 64, 1);
        Put(data, 68, 104); Put(data, 72, 1);
        Put(data, 76, 112); Put(data, 80, 1);
        Put(data, 84, 1);
        Put(data, 96, 2);
        data[100] = (byte)'s';
        data[102] = (byte)'1';
        Put(data, 108, 10);
        return data;
    }

    internal static byte[] TrueColor() => [0, 1, 0, 1, 0, .. LiteralLz([16, 32, 64], 4)];
    private static byte[] IndexedColor() => [1, 1, 0, 1, 0, .. LiteralLz([1, 0, 12, 24, 48, 75, 0])];

    private static byte[] MultipleRegions()
    {
        var header = new byte[57];
        header[0] = 2; header[1] = 2; header[3] = 1;
        Put(header, 5, 2);
        Put(header, 33, 1); Put(header, 41, 1);
        const int block = 116 + 92 + 4;
        var unpacked = new byte[20 + 2 * block];
        Put(unpacked, 0, 2);
        Put(unpacked, 4, 20); Put(unpacked, 8, block);
        Put(unpacked, 12, 20 + block); Put(unpacked, 16, block);
        Fill(20, [31, 63, 127, 191]); Fill(20 + block, [9, 18, 36, 72]);
        return [.. header, .. LiteralLz(unpacked)];

        void Fill(int at, byte[] pixels)
        {
            unpacked[at] = 1; unpacked[at + 2] = 1;
            unpacked[at + 116 + 6] = 1; unpacked[at + 116 + 8] = 1;
            pixels.CopyTo(unpacked, at + 116 + 92);
        }
    }

    private static byte[] LiteralLz(byte[] bytes, int? declared = null)
    {
        if (declared != null)
        {
            var single = new byte[12];
            Put(single, 0, single.Length); Put(single, 4, declared.Value);
            single[8] = 1;
            bytes.CopyTo(single, 9);
            return single;
        }
        var packed = new byte[8 + bytes.Length + (bytes.Length + 7) / 8];
        Put(packed, 0, packed.Length); Put(packed, 4, bytes.Length);
        int position = 8;
        for (int at = 0; at < bytes.Length; at += 8)
        {
            packed[position++] = 0xff;
            int count = Math.Min(8, bytes.Length - at);
            Array.Copy(bytes, at, packed, position, count);
            position += count;
        }
        return packed;
    }

    internal static byte[] Ovk(int slot = 2)
    {
        var sample = ValkyriaEvidenceTests.CopyVorbisTone();
        var data = new byte[20 + sample.Length];
        Put(data, 0, 1); Put(data, 4, sample.Length); Put(data, 8, 20);
        Put(data, 12, slot); Put(data, 16, sample.Length);
        sample.CopyTo(data, 20);
        return data;
    }

    internal static byte[] Nwa()
    {
        var data = new byte[48];
        data[0] = 1; data[2] = 8;
        Put(data, 4, 8000); Put(data, 8, -1); Put(data, 20, 4);
        data[44] = 128; data[45] = 121; data[46] = 129; data[47] = 128;
        return data;
    }

    internal static byte[] DisplayScene(string speaker, string line, string narrator, bool reorder = false) =>
        SiglusScenarioTests.Scene([speaker, "\uA887", line, narrator], writer =>
        {
            Op(1, 10); Op(8);
            Op(2, 10, 18); Op(2, 10, 100003); Op(2, 10, 1);
            Op(48, 1, 2, 10, 10, 0, 0, 0); Op(3, 0);
            Op(2, 20, 0); Op(50);
            Op(2, 20, reorder ? 3 : 2); Op(49, 1);
            Op(1, 11); Op(2, 20, reorder ? 2 : 3); Op(49, 2);

            void Op(byte code, params int[] words)
            {
                writer.Write(code);
                foreach (int word in words) writer.Write(word);
            }
        }, nameSlots: [0], flags: [10, 10, 11]);

    private static byte[] Gallery(string name)
    {
        var row = new byte[60];
        System.Text.Encoding.ASCII.GetBytes(name).CopyTo(row, 0);
        byte[] packed = LiteralLz(row);
        byte[] publicMask = Convert.FromHexString("8BE55DC3A1E030440085C074095F5E33C05B8BE55DC38B450C85C075148B55EC83C220526A00E8F528010083C40889450C8B45E46A006A005053FF1534B143008B451085C074058B4DEC89088A45");
        for (int i = 0; i < packed.Length; i++) packed[i] ^= publicMask[i];
        var header = new byte[32];
        "CGTABLE2"u8.CopyTo(header);
        Put(header, 16, 1); Put(header, 20, 1);
        return [.. header, .. packed];
    }

    private static byte[] Pixel(string path)
    {
        using var input = File.OpenRead(path);
        var source = BitmapFrame.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        byte[] pixels = new byte[converted.PixelWidth * converted.PixelHeight * 4];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        return pixels;
    }

    internal static string MakeGame(string root, string name, byte[] archive)
    {
        string folder = Path.Combine(root, "siglus-" + name);
        Directory.CreateDirectory(folder);
        Write(folder, "Scene.pck", archive);
        return folder;
    }

    internal static void Write(string root, string name, byte[] bytes)
    {
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private static void Put(byte[] data, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), value);
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
