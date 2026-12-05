using System.IO;
using System.Text;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class NscripterScenarioTests
{
    private static readonly UTF8Encoding Utf8 = new(true, true);
    private static readonly byte[] Pixel = Convert.FromHexString(
        "89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C48900000010494441547801010500FAFF00102040FF02240170BFDDC4D80000000049454E44AE426082");

    internal static void CreateGame(string folder)
    {
        Directory.CreateDirectory(folder);
        WriteScript(folder, "0.txt", """
            ;mode800
            ; fixture ｶ
            *define
            nsa
            game
            *start
            bg "plate.png",1
            ld c,"figure.png",1
            lsp 1,"overlay.png",5,5
            lsph 2,":c;button.png",5,5
            spbtn 2,1
            bgm "theme.wav"
            dwave 2,"tap.wav"
            「足音が響いた」@
            dwave 0,"speech.wav"
            「おはよう」\
            dv0001:「こちらです」@
            dwave 0,"clap.wav"
            「拍手が聞こえた」@
            wave "bell.wav"
            「鐘が鳴った」\
            *evening
            bg "shared.png",1 : ld r,"shared.png",1
            「また明日」@
            end
            """, CodePage(932));
        WriteArchive(folder, "arc.nsa", ["plate.png", "figure.png", "overlay.png", "button.png", "shared.png"],
            ["theme.wav", "tap.wav", "speech.wav", "voice/0001.wav", "clap.wav", "bell.wav"]);
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        test("NScripter 明文脚本、封包资源、整理与逐句语音", () =>
        {
            string game = Path.Combine(root, "NScripterScenario");
            CreateGame(game);
            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.Errors.Count == 0, string.Join("\n", report.Errors));
            Require(project.Lines.Select(line => line.Original).SequenceEqual(
                ["「足音が響いた」", "「おはよう」", "「こちらです」", "「拍手が聞こえた」", "「鐘が鳴った」", "「また明日」"]),
                "显示文案或等待标记解析错误");
            Require(project.Lines[5].NativeSection == "evening" && project.Lines[5].NativeSectionEvidence is not null,
                "缺少场景标签证据");
            Require(project.Lines.Select(line => line.VoicePaths.Count).SequenceEqual([0, 0, 1, 0, 0, 0]),
                "dv 语音协议未绑定，或通用声道被误绑定");
            Require(project.Lines[2].VoicePaths.Single() == Asset(project, "voice/0001.wav").RawPath, "语音绑定未指向唯一封包原件");
            Require(report.Pending.Any(reason => reason.Contains("speech.wav", StringComparison.Ordinal)) &&
                report.Pending.Any(reason => reason.Contains("clap.wav", StringComparison.Ordinal)), "通道 0 的待核证据丢失");
            Require(project.Lines.All(line => string.IsNullOrEmpty(line.Speaker)), "脚本没有声明说话人");

            var organized = ProjectOrganizer.Run(project);
            Require(organized.Issues.Count == 0, string.Join("\n", organized.Issues));
            ExpectRole(project, "plate.png", "背景", "bg");
            ExpectRole(project, "figure.png", "立绘", "ld");
            ExpectRole(project, "overlay.png", "场景图像", "lsp");
            ExpectRole(project, "button.png", "界面", "spbtn");
            ExpectRole(project, "shared.png", "多用途图像", "bg", "ld");
            ExpectRole(project, "theme.wav", "音乐", "bgm");
            ExpectRole(project, "tap.wav", "音效", "dwave");
            ExpectRole(project, "bell.wav", "音效", "wave");
            ExpectRole(project, "voice/0001.wav", "语音", "dv");
            Require(project.Document.ScriptResourceUses!.All(use => use.Reference is not ("speech.wav" or "clap.wav")),
                "通用通道待核音频被写成已验证用途");

            string categoryHash = project.Document.CategoryIndexHash;
            string dialogueHash = project.Document.DialogueHash;
            var reopened = ProjectRepository.Open(project.Root);
            var again = ProjectOrganizer.Run(reopened);
            Require(again.Issues.Count == 0 && reopened.Document.CategoryIndexHash == categoryHash &&
                reopened.Document.DialogueHash == dialogueHash && reopened.Lines.Count == 6 &&
                reopened.Lines[2].VoicePaths.Count == 1, "重开并重复整理后，文案、语音或分类摘要发生了变化");
        });

        test("NScripter 仅取标准优先流里的连续编号，保留文件内字节位置", () =>
        {
            string game = Path.Combine(root, "NScripterNumberedScenario");
            Directory.CreateDirectory(game);
            var cp932 = CodePage(932);
            WriteScript(game, "0.txt", "*define\r\nnsa\r\ngame\r\n*start", cp932);
            WriteScript(game, "01.txt", "; 注記 ｶ\r\n*route\r\nソの続き。@\r\nend", cp932);
            WriteScript(game, "00.txt", "*define\nnsa\ngame\n*start\n「影」@\nend");
            WriteScript(game, "3.txt", "「空き番の後」@");
            WriteEncrypted(game, "*define\nnsa\ngame\n*start\n「暗号の方」@\nend", 0x84);
            WriteArchive(game, "arc.nsa", ["plate.png"], []);

            var project = Extract(game);
            ProjectTextService.Run(project);
            var line = project.Lines.Single();
            Require(line.Original == "ソの続き。" && line.SourceLine == 3 && line.NativeSection == "route" &&
                line.ScriptOffset == cp932.GetByteCount("; 注記 ｶ\r\n*route\r\n"),
                "编号脚本未尊重引擎优先级或物理位置，或 Shift-JIS 双字节尾字节被当成换页符");
        });

        test("NScripter XOR 加密脚本需完整定义块和程序块", () =>
        {
            string game = Path.Combine(root, "NScripterXorScenario");
            Directory.CreateDirectory(game);
            const string validBody = "*define\nnsa\ngame\n*start\n「静的な表示」@\nend";
            WriteArchive(game, "arc.nsa", ["plate.png"], []);
            WriteEncrypted(game, validBody, 0x84);
            var positive = Extract(game);
            ProjectTextService.Run(positive);
            var decoded = positive.Lines.Single();
            Require(decoded.Original == "「静的な表示」" && decoded.ScriptOffset == Utf8.GetPreamble().Length +
                Utf8.GetByteCount("*define\nnsa\ngame\n*start\n"), "0x84 解码后的文案或物理偏移不符");

            WriteEncrypted(game, validBody, 0x83);
            var wrongKey = Extract(game, "wrong");
            ProjectTextService.Run(wrongKey);
            Require(wrongKey.Lines.Count == 0 && wrongKey.Document.ScriptResourceUses is not { Count: > 0 }, "未知加密被误解析");

            WriteEncrypted(game, "*title\n「可读的文案」@\nbg \"plate.png\",1\nend", 0x84);
            var noBody = Extract(game, "no-body");
            ProjectTextService.Run(noBody);
            Require(noBody.Lines.Count == 0 && noBody.Document.ScriptResourceUses is not { Count: > 0 }, "缺少引擎程序块的文本被误解析");

            WriteEncrypted(game, validBody, 0x84);
            File.WriteAllBytes(Path.Combine(game, "nscr_sec.dat"), [0xFE, 0xFF, 0x11, 0x22]);
            var unsupported = Extract(game, "higher-priority");
            var report = ProjectTextService.Run(unsupported);
            Require(unsupported.Lines.Count == 0 && report.Pending.Any(reason => reason.Contains("nscr_sec.dat", StringComparison.Ordinal)),
                "未知的优先入口被跳过，错误回退至低优先级脚本");
        });

        test("NScripter 动态表达式、相邻播放冲突、损坏音轨与重名路径待核", () =>
        {
            string game = Path.Combine(root, "NScripterUnsafeScenario");
            Directory.CreateDirectory(game);
            WriteScript(game, "00.txt", """
                *define
                nsa
                game
                *start
                ; bg "unused.png",1:「偽の台詞」@
                bg $0,1
                bg "unused.png"+$1,1
                bgm "(1.2)option.wav"
                mov $1,"「変数への文字列」@"
                if %0=1 bg "unused.png",1 : dwave 0,"candidate.wav"
                「条件の後」@
                dwave 0,"candidate.wav"
                dwave 0,"another.wav"
                「競合する音」@
                dv0002:「壊れた音」@
                dv0003:「重複する音」@
                dv0004:「欠けた音」@
                dwave 0,"candidate.wav"
                「変数は $1 」@
                dwave 0,"candidate.wav"
                「一部」@「二部」\
                dwave 0,"candidate.wav"
                *next
                「別の場所」@
                end
                """);
            WriteArchive(game, "arc.nsa", ["unused.png"], ["candidate.wav", "another.wav", "(1.2)option.wav", "voice/0003.wav"], ["voice/0002.wav"]);
            WriteArchive(game, "arc1.nsa", [], ["voice/0003.wav"]);

            var project = Extract(game);
            var report = ProjectTextService.Run(project);
            Require(report.Errors.Count == 0, string.Join("\n", report.Errors));
            Require(project.Lines.Select(line => line.Original).SequenceEqual(
                ["「条件の後」", "「競合する音」", "「壊れた音」", "「重複する音」", "「欠けた音」", "「一部」", "「二部」", "「別の場所」"]),
                "命令、动态变量、注释或逐次点击的文案边界处理错误");
            Require(project.Lines.All(line => line.VoicePaths.Count == 0), "冲突、动态或损坏语音被绑定");
            Require(report.UnresolvedReferences == 3, "缺失、重名或损坏的 dv 轨道缺少逐句待核证据");
            Require(project.Document.ScriptResourceUses is not { Count: > 0 }, "待核路径被写为已验证证据");
        });

        test("NScripter 严格 GBK 解码并保留冲突编码待核", () =>
        {
            string game = Path.Combine(root, "NScripterLegacyEncoding");
            Directory.CreateDirectory(game);
            const string program = "*define\nnsa\ngame\n*start\n";
            WriteArchive(game, "arc.nsa", ["plate.png"], []);
            WriteScript(game, "0.txt", program + "简体中文对话。@\nend", CodePage(936));
            var project = Extract(game);
            ProjectTextService.Run(project);
            Require(project.Lines.Single().Original == "简体中文对话。", "GBK 的唯一合法解码未用于显示文字");

            WriteScript(game, "0.txt", program + "こんにちは。@\nend", CodePage(932));
            var ambiguous = Extract(game, "ambiguous");
            var report = ProjectTextService.Run(ambiguous);
            Require(ambiguous.Lines.Count == 0 && report.Pending.Any(reason => reason.Contains("编码待核", StringComparison.Ordinal)),
                "同一字节可解为不同的可读文字时，没有保留编码待核状态");
        });

        test("NScripter 等待切分保留正文标点，覆盖内置命令或跨文件不会产生配音", () =>
        {
            string game = Path.Combine(root, "NScripterControlBoundaries");
            Directory.CreateDirectory(game);
            WriteScript(game, "0.txt", """
                *define
                nsa
                english
                defsub wave
                game
                **start
                >A colon: and a semicolon; stay visible.\
                bg "plate.png",1 ; ordinary comment
                wave "cue.wav"
                「上書きコマンド」@
                dwave 0,"cue.wav"
                """);
            WriteScript(game, "1.txt", """
                「次のファイル」@
                _wave "cue.wav"
                「内置呼び出し」@
                end ; プログラム終了
                bg "unreachable.png",1
                「到達しない行」@
                *wave
                return
                """);
            WriteArchive(game, "arc.nsa", ["plate.png", "unreachable.png"], ["cue.wav"]);
            var project = Extract(game);
            ProjectTextService.Run(project);
            Require(project.Lines.Select(line => line.Original).SequenceEqual(
                ["A colon: and a semicolon; stay visible.", "「上書きコマンド」", "「次のファイル」", "「内置呼び出し」"]),
                "显示正文标点、显式英文或自定义命令边界不符");
            Require(project.Lines.All(line => line.VoicePaths.Count == 0), "不同文件之间或自定义命令下误绑语音");
            ProjectOrganizer.Run(project);
            ExpectRole(project, "plate.png", "背景", "bg");
            ExpectRole(project, "cue.wav", "音效", "_wave");
            Require(project.Document.ScriptResourceUses!.Count(use => use.Reference == "cue.wav") == 1,
                "自定义同名命令产生重复证据");
            Require(project.Document.ScriptResourceUses!.All(use => use.Reference != "unreachable.png"),
                "无条件结束之后的同段资源调用被记录为证据");
        });

        test("NScripter 同一音轨的语音与音效用途冲突时保留待核", () =>
        {
            string game = Path.Combine(root, "NScripterConflictingAudio");
            Directory.CreateDirectory(game);
            WriteScript(game, "0.txt", """
                *define
                nsa
                game
                *start
                dv0030:「開始」@
                dwave 1,"voice/0030.wav"
                「効果音が響いた」\
                end
                """);
            WriteArchive(game, "arc.nsa", [], ["voice/0030.wav"]);
            var project = Extract(game);
            ProjectTextService.Run(project);
            Require(project.Lines.Count == 2 && project.Lines.All(line => line.VoicePaths.Count == 0), "冲突音轨被绑定为逐句语音");
            ProjectOrganizer.Run(project);
            ExpectRole(project, "voice/0030.wav", "其他音频", "dv0030", "dwave");
        });

        test("NScripter 旧项目从匹配原封包恢复外置脚本并幂等整理", () =>
        {
            string game = Path.Combine(root, "NScripterOldScenario");
            CreateGame(game);
            var project = SimulateOld(Extract(game));
            Require(ProjectTextService.NeedsVoiceUpgrade(project), "旧 NSA 项目未被标记可重算");
            var report = ProjectTextService.Run(project);
            Require(report.Errors.Count == 0 && project.Lines.Count == 6 && project.Lines.Count(line => line.VoicePaths.Count != 0) == 1,
                "旧项目未按原封包指纹恢复文案和语音");
            ProjectOrganizer.Run(project);
            string categories = project.Document.CategoryIndexHash;
            string dialogue = project.Document.DialogueHash;
            var reopened = ProjectRepository.Open(project.Root);
            ProjectOrganizer.Run(reopened);
            Require(reopened.Document.CategoryIndexHash == categories && reopened.Document.DialogueHash == dialogue,
                "旧项目升级后重开再次整理出现漂移");

            var drifted = SimulateOld(Extract(game, "drift"));
            using (var archive = File.OpenWrite(Path.Combine(game, "arc.nsa")))
            {
                archive.Position = archive.Length - 1;
                archive.WriteByte(0xFF);
            }
            var drift = ProjectTextService.Run(drifted);
            Require(drift.Errors.Count != 0 && drifted.Lines.Count == 0 && !drifted.Assets.Any(asset => asset.IsLooseScenario),
                "原封包发生哈希变化后仍从原目录补入脚本");
        });
    }

    private static ProjectSession Extract(string game, string suffix = "")
    {
        var candidate = new GameScanner().Scan(game).Candidates.Single(item => item.EngineId == "nscripter");
        return new ExtractionService().Extract(candidate, game + "-output" + suffix);
    }

    private static void WriteScript(string folder, string name, string script, Encoding? encoding = null) =>
        File.WriteAllText(Path.Combine(folder, name), script, encoding ?? Utf8);

    private static void WriteEncrypted(string folder, string script, byte key) => File.WriteAllBytes(Path.Combine(folder, "nscript.dat"),
        Utf8.GetPreamble().Concat(Utf8.GetBytes(script)).Select(value => (byte)(value ^ key)).ToArray());

    private static Encoding CodePage(int codePage)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(codePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private static ProjectSession SimulateOld(ProjectSession project)
    {
        project.Assets.RemoveAll(asset => asset.IsLooseScenario);
        project.Document.StaticScenarioLooseCollected = false;
        project.Document.NativeScenarioRevision = 0;
        project.Document.ScriptResourceUses = null;
        ProjectRepository.WriteAssetIndex(project);
        DataJson.Save(project.ProjectFile, project.Document);
        return ProjectRepository.Open(project.Root);
    }

    private static void WriteArchive(string folder, string file, string[] images, string[] audio, string[]? brokenAudio = null)
    {
        byte[] wave = DemoData.Tone();
        var entries = images.Select(name => new NscripterTests.Item(name, 0, Pixel, Pixel.Length)).Concat(
            audio.Select(name => new NscripterTests.Item(name, 0, wave, wave.Length))).Concat(
            (brokenAudio ?? []).Select(name => new NscripterTests.Item(name, 0, "RIFFbad"u8.ToArray(), 7)));
        NscripterTests.Build(Path.Combine(folder, file), entries.ToArray());
    }

    private static AssetRecord Asset(ProjectSession project, string name) =>
        project.Assets.Single(asset => asset.Name.Replace('\\', '/') == name);

    private static void ExpectRole(ProjectSession project, string name, string role, params string[] operations)
    {
        var asset = Asset(project, name);
        Require(asset.BrowseCategory == role && operations.All(operation => asset.CategoryEvidence.Contains(operation, StringComparison.Ordinal)),
            $"{name} 应为 {role}，实际为 {asset.BrowseCategory}，证据 {asset.CategoryEvidence}");
    }

    private static void Require(bool condition, string explanation)
    {
        if (!condition) throw new InvalidOperationException(explanation);
    }
}
