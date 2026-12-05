using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class ValkyriaEvidenceTests
{
    private const string VoiceBank = "snd/data00.odn";
    private const string BgmBank = "data03.odn";
    internal static byte[] CopyVorbisTone() => VorbisTone.ToArray();

    // Synthetic Vorbis tone generated from 880 Hz mono PCM, with the full setup and audio packets.
    private static readonly byte[] VorbisTone = Convert.FromBase64String("""
        T2dnUwACAAAAAAAAAACnPAPcAAAAAOKCfw0BHgF2b3JiaXMAAAAAAUAfAAAAAAAAgFcAAAAAAACZAU9nZ1MAAAAAAAAAAAAA
        pzwD3AEAAACxqNDqCzD///////////+1A3ZvcmJpcwYAAABmZm1wZWcBAAAAFgAAAGVuY29kZXI9TGF2YyBsaWJ2b3JiaXMB
        BXZvcmJpcxJCQ1YBAAABAAxSFCElGVNKYwiVUlIpBR1jUFtHHWPUOUYhZBBTiEkZpXtPKpVYSsgRUlgpRR1TTFNJlVKWKUUd
        YxRTSCFT1jFloXMUS4ZJCSVsTa50FkvomWOWMUYdY85aSp1j1jFFHWNSUkmhcxg6ZiVkFDpGxehifDA6laJCKL7H3lLpLYWK
        W4q91xpT6y2EGEtpwQhhc+211dxKasUYY4wxxsXiUyiC0JBVAAABAABABAFCQ1YBAAoAAMJQDEVRgNCQVQBABgCAABRFcRTH
        cRxHkiTLAkJDVgEAQAAAAgAAKI7hKJIjSZJkWZZlWZameZaouaov+64u667t6roOhIasBADIAAAYhiGH3knMkFOQSSYpVcw5
        CKH1DjnlFGTSUsaYYoxRzpBTDDEFMYbQKYUQ1E45pQwiCENInWTOIEs96OBi5zgQGrIiAIgCAACMQYwhxpBzDEoGIXKOScgg
        RM45KZ2UTEoorbSWSQktldYi55yUTkompbQWUsuklNZCKwUAAAQ4AAAEWAiFhqwIAKIAABCDkFJIKcSUYk4xh5RSjinHkFLM
        OcWYcowx6CBUzDHIHIRIKcUYc0455iBkDCrmHIQMMgEAAAEOAAABFkKhISsCgDgBAIMkaZqlaaJoaZooeqaoqqIoqqrleabp
        maaqeqKpqqaquq6pqq5seZ5peqaoqp4pqqqpqq5rqqrriqpqy6ar2rbpqrbsyrJuu7Ks256qyrapurJuqq5tu7Js664s27rk
        earqmabreqbpuqrr2rLqurLtmabriqor26bryrLryratyrKua6bpuqKr2q6purLtyq5tu7Ks+6br6rbqyrquyrLu27au+7Kt
        C7vourauyq6uq7Ks67It67Zs20LJ81TVM03X9UzTdVXXtW3VdW1bM03XNV1XlkXVdWXVlXVddWVb90zTdU1XlWXTVWVZlWXd
        dmVXl0XXtW1Vln1ddWVfl23d92VZ133TdXVblWXbV2VZ92Vd94VZt33dU1VbN11X103X1X1b131htm3fF11X11XZ1oVVlnXf
        1n1lmHWdMLqurqu27OuqLOu+ruvGMOu6MKy6bfyurQvDq+vGseu+rty+j2rbvvDqtjG8um4cu7Abv+37xrGpqm2brqvrpivr
        umzrvm/runGMrqvrqiz7uurKvm/ruvDrvi8Mo+vquirLurDasq/Lui4Mu64bw2rbwu7aunDMsi4Mt+8rx68LQ9W2heHVdaOr
        28ZvC8PSN3a+AACAAQcAgAATykChISsCgDgBAAYhCBVjECrGIIQQUgohpFQxBiFjDkrGHJQQSkkhlNIqxiBkjknIHJMQSmip
        lNBKKKWlUEpLoZTWUmotptRaDKG0FEpprZTSWmopttRSbBVjEDLnpGSOSSiltFZKaSlzTErGoKQOQiqlpNJKSa1lzknJoKPS
        OUippNJSSam1UEproZTWSkqxpdJKba3FGkppLaTSWkmptdRSba21WiPGIGSMQcmck1JKSamU0lrmnJQOOiqZg5JKKamVklKs
        mJPSQSglg4xKSaW1kkoroZTWSkqxhVJaa63VmFJLNZSSWkmpxVBKa621GlMrNYVQUgultBZKaa21VmtqLbZQQmuhpBZLKjG1
        FmNtrcUYSmmtpBJbKanFFluNrbVYU0s1lpJibK3V2EotOdZaa0ot1tJSjK21mFtMucVYaw0ltBZKaa2U0lpKrcXWWq2hlNZK
        KrGVklpsrdXYWow1lNJiKSm1kEpsrbVYW2w1ppZibLHVWFKLMcZYc0u11ZRai621WEsrNcYYa2415VIAAMCAAwBAgAlloNCQ
        lQBAFAAAYAxjjEFoFHLMOSmNUs45JyVzDkIIKWXOQQghpc45CKW01DkHoZSUQikppRRbKCWl1losAACgwAEAIMAGTYnFAQoN
        WQkARAEAIMYoxRiExiClGIPQGKMUYxAqpRhzDkKlFGPOQcgYc85BKRljzkEnJYQQQimlhBBCKKWUAgAAChwAAAJs0JRYHKDQ
        kBUBQBQAAGAMYgwxhiB0UjopEYRMSielkRJaCylllkqKJcbMWomtxNhICa2F1jJrJcbSYkatxFhiKgAA7MABAOzAQig0ZCUA
        kAcAQBijFGPOOWcQYsw5CCE0CDHmHIQQKsaccw5CCBVjzjkHIYTOOecghBBC55xzEEIIoYMQQgillNJBCCGEUkrpIIQQQiml
        dBBCCKGUUgoAACpwAAAIsFFkc4KRoEJDVgIAeQAAgDFKOSclpUYpxiCkFFujFGMQUmqtYgxCSq3FWDEGIaXWYuwgpNRajLV2
        EFJqLcZaQ0qtxVhrziGl1mKsNdfUWoy15tx7ai3GWnPOuQAA3AUHALADG0U2JxgJKjRkJQCQBwBAIKQUY4w5h5RijDHnnENK
        McaYc84pxhhzzjnnFGOMOeecc4wx55xzzjnGmHPOOeecc84556CDkDnnnHPQQeicc845CCF0zjnnHIQQCgAAKnAAAAiwUWRz
        gpGgQkNWAgDhAACAMZRSSimllFJKqKOUUkoppZRSAiGllFJKKaWUUkoppZRSSimllFJKKaWUUkoppZRSSimllFJKKaWUUkop
        pZRSSimllFJKKaWUUkoppZRSSimllFJKKaWUUkoppZRSSimllFJKKaWUUkoppZRSSimllFJKKaWUUkoppZRSSimVUkoppZRS
        SimllFJKKaUAIN8KBwD/BxtnWEk6KxwNLjRkJQAQDgAAGMMYhIw5JyWlhjEIpXROSkklNYxBKKVzElJKKYPQWmqlpNJSShmE
        lGILIZWUWgqltFZrKam1lFIoKcUaS0qppdYy5ySkklpLrbaYOQelpNZaaq3FEEJKsbXWUmuxdVJSSa211lptLaSUWmstxtZi
        bCWlllprqcXWWkyptRZbSy3G1mJLrcXYYosxxhoLAOBucACASLBxhpWks8LR4EJDVgIAIQEABDJKOeecgxBCCCFSijHnoIMQ
        QgghREox5pyDEEIIIYSMMecghBBCCKGUkDHmHIQQQgghhFI65yCEUEoJpZRSSucchBBCCKWUUkoJIYQQQiillFJKKSGEEEop
        pZRSSiklhBBCKKWUUkoppYQQQiillFJKKaWUEEIopZRSSimllBJCCKGUUkoppZRSQgillFJKKaWUUkooIYRSSimllFJKCSWU
        UkoppZRSSikhlFJKKaWUUkoppQAAgAMHAIAAI+gko8oibDThwgMQAAAAAgACTACBAYKCUQgChBEIAAAAAAAIAPgAAEgKgIiI
        aOYMDhASFBYYGhweICIkAAAAAAAAAAAAAAAABE9nZ1MABLAEAAAAAAAApzwD3AIAAAA9PXsFBhwREhEUH47aE0tzyQoA7xoA
        YIzNWEgzNmNzbCAAgHdd9wOW3M65v0gCQAUAAAAAWDEqAJbczrm/SALgmgIAAADAXtwJAJbczrm/SALgOgAAAACQy74EktwT
        S3PJBEBXAgBiAADkdacWgA2G2c5re70AwBgAIByHSFhHRi1NhTcAAOD8vA+HOW9L
        """);
    private static readonly string[] VoiceLine =
    [
        "【試験役】",
        "%SetCV(0001,0);",
        "%SetNameWindow(1,0);",
        "%SetMessage(\"/s確認の台詞。/r続き。/r\",255,255,255);",
        "%MoveAll(1);"
    ];

    internal static void Run(string root, Action<string, Action> test)
    {
        test("Valkyria 解密脚本并按封包槽位还原台词、音轨和画面用途", () =>
        {
            string[] scene =
            [
                "%SetBackGround(0001,0);",
                "%SetCharactor(0001,0,0,0,0,800,600,1,0);",
                "%SetBGM(0001);",
                "%SetSE(0001);",
                "%SetOmake(0004);",
                ..VoiceLine
            ];
            var script = Encode([..scene, "$"]);
            var project = Extract(root, "Valkyria槽位",
                [script, Encode(["%GetOmake(0040);", "#0", "%ChangeBackGround(0002,2,0);", "%MoveAll(1);", "#1", "$"])],
                Encode(["%SetOptionState(2,3,0,0,800,600,0,0);", "%SetSaveSysState(3,0,0,0,800,600,0,0,0);",
                    "%SetExtraMenu(27,112,120,90,120,370,1,0,40);", "$"]));

            var source = Entry(project, "data02.odn", 0);
            var audio = Entry(project, VoiceBank, 1);
            Check(source.ArchiveLayout == "ODN/relative/16" && source.Offset == 48 &&
                File.ReadAllBytes(source.RawPath).SequenceEqual(script), "相对目录或按绝对偏移解密不符");
            Check(audio.ArchiveLayout == "ODN/absolute/24" && audio.Offset == 2856 &&
                audio.Name == "data0009.ogg", "24 字节语音目录或实际槽位不符");

            var parsed = ProjectTextService.Run(project);
            Check(parsed.DisplayFragments == 1 && project.Lines.Count == 1, "显示记录数量不符");
            var line = project.Lines.Single();
            int messageAt = Cp932.GetByteCount(string.Join("\r\n", scene[..8]) + "\r\n");
            int voiceAt = Cp932.GetByteCount(string.Join("\r\n", scene[..6]) + "\r\n");
            Check(line.SourceScript == source.Id && line.SourceLine == 9 && line.ScriptOffset == messageAt &&
                line.Speaker == "試験役" && line.Original == "　確認の台詞。\n続き。" &&
                line.RawText == "/s確認の台詞。/r続き。/r", "CP932 显示记录的正文、原文或字节偏移不符");
            Check(parsed.VoiceBindings == 1 && line.VoicePaths.SequenceEqual([audio.RawPath]) &&
                line.VoiceCall is {Operation: "Valkyria SetCV"} && line.VoiceCall.ByteOffset == voiceAt,
                $"语音调用或槽位定位不符：{line.VoiceStatus} {audio.Error}");

            ResourceGroups.Apply(project);
            CheckCategory(audio, "语音", "SetCV");
            CheckCategory(Entry(project, BgmBank, 1), "音乐", "SetBGM");
            CheckCategory(Entry(project, "data04.odn", 1), "音效", "SetSE");
            CheckCategory(Entry(project, "data00.odn", 1), "场景图像", "SetBackGround");
            CheckCategory(Entry(project, "data00.odn", 2), "CG", "ChangeBackGround");
            CheckCategory(Entry(project, "data00.odn", 3), "界面", "SetSaveSysState");
            CheckCategory(Entry(project, "data01.odn", 0), "界面", "SetSaveSysState");
            CheckCategory(Entry(project, "data01.odn", 1), "立绘", "SetCharactor");
            CheckCategory(Entry(project, "data01.odn", 2), "界面", "SetOptionState");
            CheckCategory(Entry(project, "data01.odn", 3), "其他图像");
            CheckCategory(Entry(project, "data00.odn", 4), "其他图像");

            var reopened = ProjectRepository.Open(project.Root);
            ResourceGroups.Apply(reopened);
            CheckCategory(Entry(reopened, "data00.odn", 2), "CG", "ChangeBackGround");
            Check(reopened.Lines.Single().VoicePaths.SequenceEqual([audio.RawPath]), "重开后引用丢失");

            File.AppendAllText(Entry(reopened, "data06.odn", 0).RawPath, "\r\n", Encoding.ASCII);
            ResourceGroups.Apply(reopened);
            CheckCategory(Entry(reopened, "data00.odn", 2), "其他图像");
            var retry = ProjectTextService.Run(reopened);
            Check(retry.FailedScripts == 1 && reopened.Lines.Single().VoicePaths.SequenceEqual([audio.RawPath]),
                "支撑图库的菜单变更后未保留已有文本索引");

            byte[] damagedTone = File.ReadAllBytes(audio.RawPath);
            damagedTone[^1] ^= 1;
            File.WriteAllBytes(audio.RawPath, damagedTone);
            var reopenedAgain = ProjectRepository.Open(project.Root);
            var staleLine = reopenedAgain.Lines.Single();
            Check(staleLine.VoicePaths.Count == 0 && staleLine.VoiceStatus == "indexed-reference" &&
                staleLine.IndexedVoiceEntries.SequenceEqual([audio.Id]), "重开时损坏音轨应仅保留原目录槽位");
            ResourceGroups.Apply(reopenedAgain);
            CheckCategory(Entry(reopenedAgain, VoiceBank, 1), "其他音频");
        });

        test("Valkyria 坏脚本、注释、动态编号和非相邻命令保留待核", () =>
        {
            var scene = Encode([
                "// %SetBackGround(0001,0);",
                "%ChangeBackGround(0002+0,2,0);",
                "%SetCV(0001,0);",
                "%SetWait(1);",
                "【】",
                "%SetNameWindow(0,0);",
                "%SetMessage(\"離れた指示。\",255,255,255);",
                "%MoveAll(1);",
                "【未配役】",
                "%SetCV(0002,0);",
                "%SetNameWindow(1,0);",
                "%SetMessage(\"別の音源。\",255,255,255);",
                "%MoveAll(1);",
                "【未配役】",
                "%SetCV(0001,1);",
                "%SetNameWindow(1,0);",
                "%SetMessage(\"別の音声バンク。\",255,255,255);",
                "%MoveAll(1);",
                "【】",
                "SetNameWindow(0,0);",
                "SetMessage(\"無効な行。\",255,255,255);",
                "MoveAll(1);",
                "$"
            ]);
            var bad = Encode(["%SetBGM(0001);", ..VoiceLine, "$"]);
            bad = [0x81, 0x00, ..bad];
            var longLine = Encode(["//" + new string('a', 16 * 1024), "$"]);
            var project = Extract(root, "Valkyria无独立证据",
                [scene, bad, longLine], Encode(["%SetMenu(639,59,120,30,0,0,0030,0);", "$"]));
            var parsed = ProjectTextService.Run(project);
            Check(parsed.FailedScripts == 2 && parsed.DisplayFragments == 3 && parsed.VoiceBindings == 0 &&
                project.Lines[0].VoiceCall == null && project.Lines[1].VoiceStatus == "missing-reference" &&
                project.Lines[2].VoiceStatus == "missing-reference", "坏脚本污染其他条目，或跨调用边界或封包错误绑定");
            ResourceGroups.Apply(project);
            CheckCategory(Entry(project, "data00.odn", 1), "其他图像");
            CheckCategory(Entry(project, "data00.odn", 2), "其他图像");
            CheckCategory(Entry(project, BgmBank, 1), "其他音频");
            CheckCategory(Entry(project, BgmBank, 2), "其他音频");
        });

        test("Valkyria 同一语音槽重复或载荷损坏均保留未确认", () =>
        {
            foreach (bool duplicate in new[] { true, false })
            {
                var project = Extract(root, "Valkyria音轨-" + duplicate, [Encode([..VoiceLine, "$"])], Encode(["$"]));
                var audio = Entry(project, VoiceBank, 1);
                if (duplicate)
                {
                    var competing = JsonSerializer.Deserialize<AssetRecord>(JsonSerializer.Serialize(audio, DataJson.Options), DataJson.Options)!;
                    competing.Id += "_重复";
                    competing.RawPath = Path.Combine(project.Root, "duplicated.ogg");
                    File.Copy(audio.RawPath, competing.RawPath);
                    project.Assets.Add(competing);
                }
                else
                {
                    byte[] corrupt = File.ReadAllBytes(audio.RawPath);
                    corrupt[^1] ^= 1;
                    File.WriteAllBytes(audio.RawPath, corrupt);
                    audio.Sha256 = SafeFiles.HashFile(audio.RawPath);
                }
                var parsed = ProjectTextService.Run(project);
                var line = project.Lines.SingleOrDefault();
                Check(parsed.VoiceBindings == 0 && line is not null && line.VoicePaths.Count == 0 &&
                    (duplicate ? line.VoiceStatus == "ambiguous-reference" : line.VoiceStatus == "indexed-reference"),
                    "同槽冲突或音频头验证没有保留未确认状态");
                ResourceGroups.Apply(project);
                CheckCategory(audio, "其他音频");
            }
        });

        test("Valkyria 同名的 16 字节目录音乐和语音包不能命中 24 字节槽位", () =>
        {
            var project = Extract(root, "Valkyria音轨步长", [Encode(["%SetBGM(0001);", ..VoiceLine, "$"])], Encode(["$"]), audioStride: 16);
            var audio = Entry(project, VoiceBank, 1);
            var music = Entry(project, BgmBank, 1);
            Check(audio.ArchiveLayout == "ODN/absolute/16" && music.ArchiveLayout == "ODN/absolute/16" &&
                audio.CanPreview && music.CanPreview, "反例须包含 16 字节目录和完整音频载荷");
            var parsed = ProjectTextService.Run(project);
            var line = project.Lines.SingleOrDefault();
            Check(parsed.DisplayFragments == 1 && parsed.VoiceBindings == 0 && line is { VoiceCall: not null } &&
                line.VoicePaths.Count == 0 && line.IndexedVoiceEntries.Count == 0, "按错误的目录步长绑定了语音槽位");
            ResourceGroups.Apply(project);
            CheckCategory(audio, "其他音频");
            CheckCategory(music, "其他音频");
        });

        test("Valkyria 只有 Vorbis 标记和校验页的语音留在目录引用", () =>
        {
            var project = Extract(root, "Valkyria非可播放槽位", [Encode([..VoiceLine, "$"])], Encode(["$"]), voiceClip: ForgedOgg());
            var audio = Entry(project, VoiceBank, 1);
            var parsed = ProjectTextService.Run(project);
            var line = project.Lines.Single();
            Check(parsed.VoiceBindings == 0 && line.VoiceStatus == "indexed-reference" &&
                line.IndexedVoiceEntries.SequenceEqual([audio.Id]), "只有 Ogg 识别包和结束页的载荷被当作可播放语音");
            ResourceGroups.Apply(project);
            CheckCategory(audio, "其他音频");
        });

        test("Valkyria 旧项目按原封包指纹及行边界恢复槽位证据", () =>
        {
            var project = Extract(root, "Valkyria旧槽位证据", [Encode(["%SetBGM(0001);", ..VoiceLine, "$"])], Encode(["$"]));
            foreach (var asset in project.Assets) asset.ArchiveLayout = null;
            var music = Entry(project, BgmBank, 1);
            var audio = Entry(project, VoiceBank, 1);
            var parsed = ProjectTextService.Run(project);
            Check(parsed.VoiceBindings == 1 && project.Lines.Single().VoicePaths.SequenceEqual([audio.RawPath]), "原目录仍可校验的旧记录没有恢复配音");
            ResourceGroups.Apply(project);
            CheckCategory(music, "音乐", "SetBGM");

            string original = Path.Combine(project.Document.SourceRoot, VoiceBank);
            using (var f = new FileStream(original, FileMode.Open, FileAccess.ReadWrite))
            {
                f.Position = f.Length - 1;
                int last = f.ReadByte();
                f.Position--;
                f.WriteByte((byte)(last ^ 0xFF));
            }
            music.Offset++;
            parsed = ProjectTextService.Run(project);
            Check(parsed.VoiceBindings == 0 && project.Lines.Single().IndexedVoiceEntries.Count == 0,
                "原包指纹变化后继续使用旧目录选择语音");
            ResourceGroups.Apply(project);
            CheckCategory(music, "其他音频");
        });

        test("Valkyria 旧项目原封包离线时保留静态台词并暂停槽位确认", () =>
        {
            var project = Extract(root, "Valkyria离线旧档", [Encode(["%SetBGM(0001);", ..VoiceLine, "$"])], Encode(["$"]));
            foreach (var asset in project.Assets) asset.ArchiveLayout = null;
            project.Document.SourceRoot = Path.Combine(project.Root, "原包离线");
            var parsed = ProjectTextService.Run(project);
            Check(parsed.FailedScripts == 0 && parsed.DisplayFragments == 1 && parsed.VoiceBindings == 0 &&
                project.Lines.Single().IndexedVoiceEntries.Count == 0, "无原目录时应独立提取已校验静态文本并暂缓资源引用");
            ResourceGroups.Apply(project);
            CheckCategory(Entry(project, BgmBank, 1), "其他音频");
            CheckCategory(Entry(project, VoiceBank, 1), "其他音频");
        });
    }

    private static ProjectSession Extract(string root, string label, byte[][] scripts, byte[] menu, int audioStride = 24, byte[]? voiceClip = null)
    {
        string input = Path.Combine(root, label, "安装");
        Directory.CreateDirectory(Path.Combine(input, "snd"));
        WriteOdn(Path.Combine(input, "data02.odn"), 16, true,
            scripts.Select((s, i) => ($"scrp{i:0000}", s)).ToArray());
        WriteOdn(Path.Combine(input, "data06.odn"), 16, true, [("menu0000", menu)]);
        WriteOdn(Path.Combine(input, "data00.odn"), 16, true,
            Enumerable.Range(0, 5).Select(i => ($"back{i:0000}", Image(3))).ToArray(), encrypt: false);
        WriteOdn(Path.Combine(input, "data01.odn"), 16, false,
            Enumerable.Range(0, 4).Select(i => ($"data{i:0000}", Image(4))).ToArray());
        WriteOdn(Path.Combine(input, "data04.odn"), 16, false, [("hime0000", [0, 0, 0, 0]), ("hime0001", [0, 0, 2, 1])]);
        WriteOdn(Path.Combine(input, BgmBank), audioStride, false, [("data0000", VorbisTone), ("data0001", VorbisTone), ("data0002", VorbisTone)]);
        WriteOdn(Path.Combine(input, VoiceBank), audioStride, false, [("data0000", VorbisTone), ("data0009", voiceClip ?? VorbisTone)]);
        var found = new GameScanner().Scan(input).Candidates.Single(g => g.EngineId == "valkyria" && g.CanExtract);
        return new ExtractionService().Extract(found, Path.Combine(root, label, "导出"));
    }

    private static AssetRecord Entry(ProjectSession project, string package, int index) => project.Assets.Single(a =>
        a.Package.Replace('\\', '/').Equals(package, StringComparison.OrdinalIgnoreCase) && a.ArchiveIndex == index);

    private static void CheckCategory(AssetRecord asset, string category, string? command = null) =>
        Check(asset.BrowseCategory == category && (command == null ? asset.CategoryEvidence.Length == 0 :
            asset.CategoryEvidence.Contains(command, StringComparison.Ordinal)), $"{asset.Package} 第 {asset.ArchiveIndex} 槽的分类或指令证据不符");

    private static void Check(bool condition, string error)
    {
        if (!condition) throw new InvalidDataException(error);
    }

    private static Encoding Cp932 => Encoding.GetEncoding(932);
    private static byte[] Encode(string[] rows) => Cp932.GetBytes(string.Join("\r\n", rows));

    private static void WriteOdn(string file, int width, bool relative, (string Name, byte[] Bytes)[] entries, bool? encrypt = null)
    {
        bool encrypted = encrypt ?? relative;
        int tableSize = (entries.Length + (relative || width == 24 ? 1 : 0)) * width;
        using var stream = new MemoryStream();
        int offset = relative ? 0 : tableSize;
        foreach (var (name, bytes) in entries)
        {
            stream.Write(Encoding.ASCII.GetBytes(name + offset.ToString("x8", CultureInfo.InvariantCulture)));
            if (width == 24) stream.Write("00001b94"u8);
            offset += bytes.Length;
        }
        if (relative) stream.Write(encrypted ? "ffffffffffffffff"u8 : "END_ffffffffffff"u8);
        else if (width == 24)
            stream.Write(Encoding.ASCII.GetBytes("data9999" + offset.ToString("x8", CultureInfo.InvariantCulture) + "00001b94"));
        foreach (var (_, bytes) in entries) stream.Write(bytes);
        byte[] data = stream.ToArray();
        if (encrypted)
            for (int i = 0; i < data.Length; i++) data[i] ^= unchecked((byte)~i);
        File.WriteAllBytes(file, data);
    }

    private static byte[] Image(int channels)
    {
        byte[] data = new byte[1 + 2 * (channels + 2)];
        data[0] = 3;
        data[3] = 0x80;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(1 + channels), 65535);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(3 + 2 * channels), 14463);
        return data;
    }

    private static byte[] ForgedOgg()
    {
        byte[] identification = new byte[30];
        "\x01vorbis"u8.CopyTo(identification);
        identification[11] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(identification.AsSpan(12), 44100);
        identification[28] = 0xB8;
        identification[29] = 1;
        return [.. OggPage(20, 0, 2, identification), .. OggPage(20, 1, 4, [0])];
    }

    private static byte[] OggPage(int serial, int sequence, byte flags, byte[] packet)
    {
        byte[] data = new byte[28 + packet.Length];
        "OggS"u8.CopyTo(data);
        data[5] = flags;
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(14), serial);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(18), sequence);
        data[26] = 1;
        data[27] = (byte)packet.Length;
        packet.CopyTo(data, 28);
        uint crc = 0;
        foreach (byte value in data)
        {
            crc ^= (uint)value << 24;
            for (int bit = 0; bit < 8; bit++) crc = (crc << 1) ^ ((crc & 0x80000000u) == 0 ? 0 : 0x04C11DB7u);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(22), crc);
        return data;
    }
}
