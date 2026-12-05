using System.IO;
using System.Text;
using BlueBox.Core;

internal static class ArtemisScenarioTests
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly byte[] Png = Convert.FromHexString(
        "89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C48900000010494441547801010500FAFF00102040FF02240170BFDDC4D80000000049454E44AE426082");
    private static readonly byte[] Webp = Convert.FromBase64String(
        "UklGRjwAAABXRUJQVlA4IDAAAADQAQCdASoEAAQAAQAcJaACdLoB+AADsAD+7ylH/nYNiXa8c//voB70A96Af4IAAAA=");
    private const string Descriptor = """
        ipt = {
            mode="cut", base={"base",x=0,y=0,w=1,h=1},
            {id=0,x=0,y=0,file="part"},
        }
        """;

    private const string MainScript = """
        -- 構成用資料
        astver = 2.0
        astname = "harbor"
        ast = {
            block_00000 = {
                {"bg", file="raw/p00"},
                {"fg", file="art03.webp"},
                {"ev", file="single.png"},
                {"cg", file="raw/artwork.ipt"},
                {"bgm", file="track00"},
                {"se", file="tap00.wav"},
                {"se", file="opaque.ogg"},
                {"text"},
                delay = { [1500] = { {"se", file="delay.wav"}, }, },
                text = {
                    vo = { {"vo", file="sound/vo/v00", ch="haru"}, },
                    ja = { { name = {"haru", "春"}, "港", {"ruby", text="みなと"}, "へ。", {"/ruby"}, {"rt2"}, "潮の香りだ。", {"rt2"}, }, },
                    cn = { { name = {"haru", "小春"}, "到港口了。\n闻到了海风。", }, },
                },
                line = 999,
                linknext = "0010_00007",
            },
            ["0010_00007"] = {
                {"bg", file="shared.png"}, {"fg", file="shared.png"},
                {"text"}, text = { ja = { { [[波が引いていく。]], }, }, },
            },
            label = { top = { block = "block_00000", label = 1 }, },
        }
        return ast
        """;

    internal static void CreateGame(string folder)
    {
        Directory.CreateDirectory(folder);
        WritePfs(folder, "game.pfs", ("script/scene_000.ast", Utf8.GetBytes(MainScript)),
            ("raw/p00.png", Png), ("art03.webp", Webp), ("single.png", Png), ("shared.png", Png),
            ("track00.wav", Wave(120)), ("tap00.wav", Wave(105)), ("delay.wav", Wave(136)),
            ("sound/vo/v00.wav", Wave(157)), ("raw/artwork.ipt", Utf8.GetBytes(Descriptor)), ("raw/part.png", Png),
            ("opaque.ogg", ValkyriaEvidenceTests.CopyVorbisTone()));
        WriteLoose(folder, "script/scene_001.ast", """
            ast = {
                block_00000 = { {"cg", file="loose-overlay.png"}, {"text"},
                    text = { ja = { { name = "店員", "切符はこちら。", }, }, }, },
            }
            """);
        File.WriteAllBytes(Path.Combine(folder, "loose-overlay.png"), Png);
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        test("Artemis PFS 与散装 AST 通过文件夹入口提取文案、配音和用途", () =>
        {
            string game = Path.Combine(root, "ArtemisScenario", "game");
            CreateGame(game);
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.Errors.Count == 0 && report.ParsedScripts == 2 && report.FailedScripts == 0,
                $"PFS 和散装 AST 均应解析，实际解析 {report.ParsedScripts} 个，失败 {report.FailedScripts} 个。{string.Join(" / ", report.Pending)}");

            var voiced = Find(project, "港へ。\n潮の香りだ。");
            Require(voiced.Speaker == "春" && voiced.NativeSection == "block_00000" &&
                voiced.NativeSectionEvidence?.Contains("text.ja", StringComparison.Ordinal) == true,
                "缺少说话人、块号或原文字段证据。");
            int textOffset = MainScript.IndexOf("\"港\"", StringComparison.Ordinal);
            int voiceOffset = MainScript.IndexOf("\"sound/vo/v00\"", StringComparison.Ordinal);
            Require(voiced.SourceLine == MainScript[..textOffset].Count(c => c == '\n') + 1 &&
                voiced.ScriptOffset == Utf8.GetByteCount(MainScript.AsSpan(0, textOffset)) &&
                voiced.VoiceCall is { ByteOffset: int offset } && offset == Utf8.GetByteCount(MainScript.AsSpan(0, voiceOffset)),
                "文案或声音引用的物理偏移不正确，或将脚本 line 字段当成物理行号。");
            Require(voiced.Translation == "到港口了。\n闻到了海风。" &&
                voiced.ScriptVariants?.Any(variant => variant.Speaker == "小春" && variant.Text == voiced.Translation) == true &&
                voiced.PatchReadings is [{ Language: "zh-Hans", Speaker: "小春" }] &&
                voiced.VoicePaths.SequenceEqual([Asset(project, "sound/vo/v00.wav").RawPath]),
                "同记录原文、译文或实际配音证据缺失。");
            Require(Find(project, "波が引いていく。").NativeSection == "0010_00007" &&
                Find(project, "切符はこちら。") is { Speaker: "店員", Translation.Length: 0, HasPatchText: false } &&
                project.Lines.Count == 3 && project.Lines.Count(line => line.VoicePaths.Count > 0) == 1,
                "引用的块、散装场景或语音边界错误。");

            var organized = ProjectOrganizer.Run(project);
            Require(organized.Issues.Count == 0, string.Join(" / ", organized.Issues));
            ExpectRole(project, "raw/p00.png", "背景", "Artemis bg");
            ExpectRole(project, "art03.webp", "立绘", "Artemis fg");
            ExpectRole(project, "single.png", "CG", "Artemis ev");
            ExpectRole(project, "raw/artwork.ipt", "CG", "Artemis cg");
            ExpectRole(project, "shared.png", "多用途图像", "Artemis bg", "Artemis fg");
            ExpectRole(project, "loose-overlay.png", "CG", "Artemis cg");
            ExpectRole(project, "track00.wav", "音乐", "Artemis bgm");
            ExpectRole(project, "tap00.wav", "音效", "Artemis se");
            ExpectRole(project, "opaque.ogg", "音效", "Artemis se");
            ExpectRole(project, "sound/vo/v00.wav", "语音", "Artemis vo");
            Require(project.Document.ScriptResourceUses?.Any(use => use.AssetId == Asset(project, "delay.wav").Id) != true,
                "延时表中的调用被错当成同块无条件媒体调用。");

            string categoryHash = project.Document.CategoryIndexHash;
            string dialogueHash = project.Document.DialogueHash;
            var reopened = ProjectRepository.Open(project.Root);
            Require(ProjectOrganizer.Run(reopened).Issues.Count == 0 && reopened.Document.CategoryIndexHash == categoryHash &&
                reopened.Document.DialogueHash == dialogueHash && Find(reopened, voiced.Original).VoicePaths.SequenceEqual(voiced.VoicePaths),
                "重新打开并整理后，资源或台词证据发生变化。");
        });

        test("Artemis 拒绝截断、可执行 Lua、重复键和超深 AST", () =>
        {
            string game = Path.Combine(root, "ArtemisRejected", "game");
            Directory.CreateDirectory(game);
            const string valid = "ast={block_00000={{\"bg\",file=\"unearned.png\"},text={ja={{\"漏出禁止。\"}}}}}";
            string[] invalid = [
                valid[..^1],
                valid + "\nreturn require('untrusted')",
                valid.Replace("\"unearned.png\"", "resolve('unearned.png')", StringComparison.Ordinal),
                valid.Replace("\"unearned.png\"", "'unearned' .. '.png'", StringComparison.Ordinal),
                valid.Replace("file=", "['file']='false.png',file=", StringComparison.Ordinal),
                valid.Replace("{\"bg\",", "{[1]='bg',\"bg\",", StringComparison.Ordinal),
                valid.Replace("text={", "meta=" + new string('{', 100) + new string('}', 100) + ",text={", StringComparison.Ordinal),
                valid.Replace("text={", "meta={" + string.Concat(Enumerable.Repeat("nil,", 250_000)) + "},text={", StringComparison.Ordinal),
            ];
            WritePfs(folder: game, "game.pfs", ("unearned.png", Png),
                ("script/safe.ast", Utf8.GetBytes("ast={block_00000={text={ja={{\"正しい。\"}}}}}")));
            for (int index = 0; index < invalid.Length; index++) WriteLoose(game, $"script/rejected{index}.ast", invalid[index]);
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.ParsedScripts == 1 && report.FailedScripts == invalid.Length && report.Errors.Count == 0 &&
                project.Lines.Select(line => line.Original).SequenceEqual(["正しい。"]) &&
                project.Document.ScriptResourceUses is not { Count: > 0 },
                "语法不安全或损坏的输入泄漏了局部证据。");
        });

        test("Artemis 将坏音轨、缺件、重名和多句语音留待核对", () =>
        {
            string game = Path.Combine(root, "ArtemisUnresolved", "game");
            Directory.CreateDirectory(game);
            WritePfs(game, "game.pfs", ("script/check.ast", Utf8.GetBytes("""
                ast = {
                    block_00000 = {text={vo={{"vo", file="bad.wav"}}, ja={{"破損。"}}}},
                    block_00001 = {text={vo={{"vo", file="missing"}}, ja={{"欠けている。"}}}},
                    block_00002 = {text={vo={{"vo", file="pick"}}, ja={{"重複。"}}}},
                    block_00003 = {{"bgm",file="b.wav"},text={vo={{"vo",file="a.wav"}, {"vo",file="b.wav"}}, ja={{"一つ。"}, {"二つ。"}}}},
                    block_00004 = {{"se",file="a.wav"},text={vo={{"vo", file="a.wav"}}, ja={{"用途が違う。"}}}},
                    block_00005 = {{"if",exp="condition"}, {"bg",file="conditional.png"}, {"endif"},
                        text={ja={{"内部条件。"}}}},
                    block_00006 = {text={ja={{"照らし合わせない。"}, {"もう一つ。"}}, cn={{"唯一的译文。"}}}},
                }
                """)), ("bad.wav", "RIFFbad"u8.ToArray()), ("pick.wav", Wave(51)), ("pick.ogg", "OggSbad"u8.ToArray()),
                ("a.wav", Wave(82)), ("b.wav", Wave(94)), ("conditional.png", Png));
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.ParsedScripts == 1 && report.VoiceBindings == 0 && project.Lines.All(line => line.VoicePaths.Count == 0),
                "不确定的语音出现了真实配音链接。");
            Require(Find(project, "破損。").VoiceCall?.Reference == "bad.wav" &&
                report.Pending.Any(reason => reason.Contains("bad.wav", StringComparison.Ordinal) && reason.Contains("载荷", StringComparison.Ordinal)) &&
                report.Pending.Any(reason => reason.Contains("missing", StringComparison.Ordinal) && reason.Contains("缺少", StringComparison.Ordinal)) &&
                report.Pending.Any(reason => reason.Contains("pick", StringComparison.Ordinal) && reason.Contains("重名", StringComparison.Ordinal)),
                "未保留损坏、缺件或同名扩展名的待核原因。");
            Require(project.Document.ScriptResourceUses?.Any(use => use.Reference is "conditional.png" or "bad.wav") != true &&
                Find(project, "一つ。").VoiceCall is null && Find(project, "二つ。").VoiceCall is null &&
                !project.Lines.Any(line => line.Original == "内部条件。") &&
                !Find(project, "照らし合わせない。").HasPatchText && Find(project, "照らし合わせない。").Translation.Length == 0,
                "条件块、多个语音或不等长语言表被当成已证实数据。");
            Require(ProjectOrganizer.Run(project).Issues.Count == 0, "冲突音频项目整理失败。");
            ExpectRole(project, "b.wav", "其他音频", "Artemis bgm", "Artemis vo");
        });

        test("Artemis 不把独立语言脚本按同名块拼成来源对照", () =>
        {
            string game = Path.Combine(root, "ArtemisSeparateLocale", "game");
            Directory.CreateDirectory(game);
            const string source = "ast={block_00000={text={ja={{\"信号が出た。\"}}}}}";
            WritePfs(game, "game.pfs", ("script/original.ast", Utf8.GetBytes(source)));
            WriteLoose(game, "patch/independent.ast", "ast={block_00000={text={zh={{\"发出了信号。\"}}}}}");
            var project = Extract(game);
            ProjectTextService.Run(project);
            var line = Find(project, "信号が出た。");
            Require(line.Translation.Length == 0 && !line.HasPatchText && line.ScriptVariants is not { Count: > 0 },
                "不同脚本里的同名块没有对照证据。");
        });

        test("Artemis 旧式编号文本表按实际显示记录与块对应", () =>
        {
            string game = Path.Combine(root, "ArtemisNumbered", "game");
            Directory.CreateDirectory(game);
            const string script = """
                --[=[ 注記 ソ ]=]
                ast = {
                    [1] = { {"bg", path=":bg/", file="east"}, },
                    [2] = { {"select"}, },
                    [3] = { {"text"}, },
                    [4] = { {"text"}, },
                    text = {
                        [1] = { select = { ja = { "選択肢。" }, }, },
                        [2] = { name = { "name", name="相棒" }, { "ソ\"の台詞。", {"ret2"}, }, },
                        [3] = { vo = { {"vo", file="text003"}, }, ja = { { "声が聞こえる。", }, }, },
                    },
                };
                """;
            var encoding = Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            WritePfs(game, "game.pfs", ("script/old.ast", encoding.GetBytes(script)), ("bg/east.png", Png),
                ("sound/vo/text003.wav", Wave(89)));
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            int offset = script.IndexOf("\"ソ", StringComparison.Ordinal);
            var first = Find(project, "ソ\"の台詞。");
            Require(report.ParsedScripts == 1 && project.Lines.Count == 2 && first is { Speaker: "相棒", NativeSection: "[3]" } &&
                first.ScriptOffset == encoding.GetByteCount(script.AsSpan(0, offset)) &&
                Find(project, "声が聞こえる。") is { NativeSection: "[4]", VoicePaths.Count: 1 },
                "旧式 AST 的选项占槽、CP932 偏移、名字或语音引用解析错误。");
            Require(ProjectOrganizer.Run(project).Issues.Count == 0, "旧式 AST 整理失败。");
            ExpectRole(project, "bg/east.png", "背景", "Artemis bg");
        });

        test("Artemis 标号与链接缺失目标时拒绝据此生成内容", () =>
        {
            string game = Path.Combine(root, "ArtemisLinks", "game");
            Directory.CreateDirectory(game);
            const string script = """
                ast={
                    ["0010_00001"]={ {"text"}, text={ja={{"読める。"}}}, linknext="0010_00002" },
                    ["0010_00002"]={ {"text"}, text={ja={{"次。"}}}, },
                    ["0010_00004"]={ {"bg",file="ignore.png"}, text={ja={{"孤立。"}}}, },
                    label={top={block="0010_00001",label=1}},
                }
                """;
            WritePfs(game, "game.pfs", ("script/main.ast", Utf8.GetBytes(script)), ("ignore.png", Png));
            WriteLoose(game, "script/invalid.ast", script.Replace("linknext=\"0010_00002\"", "linknext=\"absent\"", StringComparison.Ordinal));
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.ParsedScripts == 1 && report.FailedScripts == 1 &&
                project.Lines.Select(line => line.Original).SequenceEqual(["読める。", "次。"]) &&
                project.Document.ScriptResourceUses is not { Count: > 0 },
                "无法证实的块链接或孤立块仍输出了文案或用途。");
        });

        test("Artemis 跨块条件内的文案和媒体用途保留待核", () =>
        {
            string game = Path.Combine(root, "ArtemisCondition", "game");
            Directory.CreateDirectory(game);
            const string guarded = """
                ast={
                    block_00000={{"if",exp="$show"},linknext="block_00001"},
                    block_00001={{"bg",file="conditional.png"}, {"text"}, text={ja={{"条件内。"}}},linknext="block_00002"},
                    block_00002={{"/if"},},
                    block_00099={{"text"},text={ja={{"別の入口。"}}},},
                    label={top={block="block_00000",label=1}, alternate={block="block_00099",label=1}},
                }
                """;
            WritePfs(game, "game.pfs", ("script/guarded.ast", Utf8.GetBytes(guarded)),
                ("conditional.png", Png));
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.ParsedScripts == 1 && project.Lines.Select(line => line.Original).SequenceEqual(["別の入口。"]) &&
                project.Document.ScriptResourceUses is not { Count: > 0 } &&
                report.Pending.Any(reason => reason.Contains("block_00001", StringComparison.Ordinal)),
                "跨块条件中的记录被当成了确定的文案或引用。");
        });

        test("Artemis 按同一 PFS 目录读取 IPT 图块并核验 Vorbis 原件", () =>
        {
            string game = Path.Combine(root, "ArtemisDescriptor", "game");
            Directory.CreateDirectory(game);
            const string script = """
                ast={block_00000={
                    {"cg",file="scene/tilemap.ipt"},
                    {"fg",file="other/unrelated.ipt"},
                    {"fg",file="scene/outside.ipt"},
                    {"se",file="opaque.ogg"},
                    text={ja={{"夕方。"}}},
                }}
                """;
            WritePfs(game, "game.pfs", ("script/scene.ast", Utf8.GetBytes(script)),
                ("scene/tilemap.ipt", Utf8.GetBytes(Descriptor)), ("other/unrelated.ipt", Utf8.GetBytes(Descriptor)),
                ("scene/outside.ipt", Utf8.GetBytes(Descriptor.Replace("{id=0,x=0", "{id=0,x=1", StringComparison.Ordinal))),
                ("scene/part.png", Png), ("opaque.ogg", ValkyriaEvidenceTests.CopyVorbisTone()));
            WritePfs(game, "decoy.pfs", ("other/part.png", Png));
            var project = Extract(game);
            ProjectTextService.Run(project);
            Require(ProjectOrganizer.Run(project).Issues.Count == 0, "Artemis IPT 与 Ogg 整理失败。");
            ExpectRole(project, "scene/tilemap.ipt", "CG", "Artemis cg");
            ExpectRole(project, "opaque.ogg", "音效", "Artemis se");
            var image = Asset(project, "scene/tilemap.ipt");
            var pixels = WrappedPictures.DecodePngPixels(File.ReadAllBytes(image.PreviewPath), CancellationToken.None);
            Require(image.Kind == "image" && image.PreviewPath != image.RawPath && pixels.Width == 1 &&
                pixels.Height == 1 && pixels.Bgra.SequenceEqual(new byte[] { 0x40, 0x20, 0x10, 0xff }) &&
                !Asset(project, "other/unrelated.ipt").CanPreview &&
                !Asset(project, "scene/outside.ipt").CanPreview &&
                project.Document.ScriptResourceUses?.Any(use => use.Reference is "other/unrelated.ipt" or "scene/outside.ipt") != true,
                "IPT 像素不符，或用跨包图块及画布外图块生成了证据预览。");
            var reopened = ProjectRepository.Open(project.Root);
            Require(Asset(reopened, "scene/tilemap.ipt").PreviewSha256 == image.PreviewSha256,
                "IPT 图像预览的摘要没有写回项目索引。");

            var damagedTile = (byte[])Png.Clone();
            damagedTile[26] ^= 0x10;
            File.WriteAllBytes(Asset(reopened, "scene/part.png").RawPath, damagedTile);
            var afterEdit = ProjectTextService.Run(reopened);
            Require(reopened.Document.ScriptResourceUses?.Any(use => use.Reference == "scene/tilemap.ipt") != true &&
                afterEdit.Pending.Any(reason => reason.Contains("scene/tilemap.ipt", StringComparison.Ordinal)),
                "重新打开后未核对描述图依赖的已导出原件。");
        });
    }

    private static ProjectSession Extract(string source)
    {
        var candidate = new GameScanner().Scan(source).Candidates.Single(item => item.EngineId == "catalog-archives" && item.CanExtract);
        return new ExtractionService().Extract(candidate, Path.Combine(Path.GetDirectoryName(source)!, "output"));
    }

    private static DialogueLine Find(ProjectSession project, string original) => project.Lines.Single(line => line.Original == original);

    private static AssetRecord Asset(ProjectSession project, string member) => project.Assets.Single(asset =>
        string.Equals((asset.ArchiveMember ?? asset.OriginalName ?? asset.Name).Replace('\\', '/'), member, StringComparison.OrdinalIgnoreCase));

    private static void ExpectRole(ProjectSession project, string member, string category, params string[] operations)
    {
        var asset = Asset(project, member);
        Require(asset.BrowseCategory == category && operations.All(operation => asset.CategoryEvidence.Contains(operation, StringComparison.Ordinal)),
            $"{member} 的用途应为 {category}，实际为 {asset.BrowseCategory} [{asset.CategoryEvidence}]。");
    }

    private static byte[] Wave(byte sample)
    {
        byte[] bytes = Convert.FromHexString("524946462C00000057415645666D74201000000001000100401F0000803E00000200100064617461080000000000000000000000");
        bytes[46] = sample;
        return bytes;
    }

    private static void WriteLoose(string folder, string name, string text)
    {
        string file = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text, Utf8);
    }

    private static void WritePfs(string folder, string name, params (string Name, byte[] Data)[] entries)
    {
        const int headerSize = 7;
        const int recordSize = 16;
        int directorySize = sizeof(int) + entries.Sum(entry => Encoding.ASCII.GetByteCount(entry.Name) + recordSize);
        int offset = headerSize + directorySize;
        using var writer = new BinaryWriter(File.Create(Path.Combine(folder, name)));
        writer.Write("pf6"u8);
        writer.Write(directorySize);
        writer.Write(entries.Length);
        foreach (var entry in entries)
        {
            byte[] fileName = Encoding.ASCII.GetBytes(entry.Name);
            writer.Write(fileName.Length);
            writer.Write(fileName);
            writer.Write(0);
            writer.Write(offset);
            writer.Write(entry.Data.Length);
            offset += entry.Data.Length;
        }
        foreach (var entry in entries) writer.Write(entry.Data);
    }

    private static void Require(bool value, string evidence)
    {
        if (!value) throw new InvalidDataException(evidence);
    }
}
