using System.IO;
using System.Text;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class KagStructuralAlignmentTests
{
    private const string PatchPackage = "language-support.xp3";
    private const string VariantPackage = "variant.xp3";
    private const string StructuralEvidence = "KAG 区间结构";
    private const string Image = "[image storage=entrance]";
    private const string MiddleSpeaker = "[speaker name=花]\n我知道回家的路。";
    private const string FirstAnchor = "[speaker name=花][playse storage=voice/clip_a.wav]\n我们到了门厅。[p]";
    private const string LastAnchor = "[speaker name=健][playse storage=voice/clip_b.wav]\n我们一起进去吧。[p]";
    private const string PageLoad = "[call storage=pages.ks]";
    private const string PageMacro = """
        [macro name=pl]
        [ws buf=0 cond="kag.autoMode && sf.setting_wait_voice_with_auto"]
        [p][cm]
        [endmacro]
        """;
    private const string SpeakerMacro = """
        [macro name=speaker]
        [eval exp="f.speaker_name = mp.name"]
        [endmacro]
        """;
    private static readonly string[] HallPending = ["现在门外很安静。", "我知道回家的路。", "这是桌上的灯。"];
    private static readonly string[] LibraryPending = ["这是空着的图书室。", "我们来打开窗户。", "现在书页被吹动了。"];

    private const string OriginalHall = """
        *hall|玄関
        [speaker name=はな][playse storage=voice/clip_a.wav]
        玄関まで着きました。[p]
        [image storage=entrance]
        外はもう静かでした。[p]
        [playbgm storage=evening]
        [speaker name=はな]
        帰り道なら知っています。[p]
        [playse storage=sound/door.wav]
        机に明かりがありました。[p]
        [speaker name=けん][playse storage=voice/clip_b.wav]
        いっしょに入りましょう。[p]
        """;

    private const string TranslatedHall = """
        *hall|门厅
        [speaker name=花][playse storage=voice/clip_a.wav]
        我们到了门厅。[p]
        [image storage=entrance]
        现在门外很安静。[p]
        [playbgm storage=evening]
        [speaker name=花]
        我知道回家的路。[p]
        [playse storage=sound/door.wav]
        这是桌上的灯。[p]
        [speaker name=健][playse storage=voice/clip_b.wav]
        我们一起进去吧。[p]
        """;

    private const string OriginalLibrary = """
        *library|図書室
        [image storage=library]
        だれもいない図書室でした。[p]
        [playbgm storage=library-night]
        窓を開けてみました。[p]
        [playse storage=sound/paper.wav]
        本のページがめくれました。[p]
        """;

    private const string TranslatedLibrary = """
        *library|图书室
        ; 翻译编辑备注
        [image   storage = 'library']
        这是空着的图书室。[p]

        [playbgm storage=library-night]
        我们来打开窗户。[p]
        [playse storage=sound/paper.wav]
        现在书页被吹动了。[p]
        """;

    internal static void Run(string root, Action<string, Action> test)
    {
        test("KAG 两个已核语音之间的同构页进入逐句对照", () =>
        {
            var project = Extract(root, "双语音边界", OriginalHall, TranslatedHall);
            AssertAcceptedHall(project);
            Require(project.Lines.Count == 5 && project.Lines.All(line => !line.PatchOnly), "已对齐译文仍留在待核列表。");
            string confirmed = File.ReadAllText(PatchOutput(project, "逐句对照.txt"));
            Require(HallPending.All(line => confirmed.Contains(line, StringComparison.Ordinal)) &&
                confirmed.Contains(StructuralEvidence, StringComparison.Ordinal) && !File.Exists(PatchOutput(project, "待核对文本.txt")),
                "整理后的逐句对照或待核文件未反映区间核验结果。");
        });

        test("KAG 纯无语音标签有逐页结构地标时可以核对", () =>
        {
            var project = Extract(root, "无语音同构", OriginalLibrary, TranslatedLibrary);
            AssertPair(project, "だれもいない図書室でした。", "这是空着的图书室。", "*library", "标签", "页");
            AssertPair(project, "窓を開けてみました。", "我们来打开窗户。", "*library", "标签", "页");
            AssertPair(project, "本のページがめくれました。", "现在书页被吹动了。", "*library", "标签", "页");
            Require(project.Lines.Count == 3 && project.Lines.All(line => !line.PatchOnly && line.VoiceName.Length == 0),
                "无语音译文归类错误。");
        });

        test("KAG 静态加载且定义相同的页宏可以证明完整页", () =>
        {
            var project = Extract(root, "核验页宏", WrapPages(OriginalHall), WrapPages(TranslatedHall),
                sourcePages: new(PageLoad, PageMacro), patchPages: new(PageLoad, PageMacro));
            AssertAcceptedHall(project);
        });

        (string Name, string Load, string Macro)[] pageMacroChanges =
        [
            ("未加载", "[return]", PageMacro),
            ("重复定义", PageLoad, PageMacro + "\n" + PageMacro),
            ("翻页两次", PageLoad, PageMacro.Replace("[p][cm]", "[p][p][cm]", StringComparison.Ordinal)),
            ("在翻页后等待", PageLoad, PageMacro.Replace("[p][cm]", "[p][l][cm]", StringComparison.Ordinal)),
        ];
        foreach (var (name, load, macro) in pageMacroChanges)
        {
            test("KAG 不能核验页宏时保留待核区间 · " + name, () =>
                AssertRejectedHall(Extract(root, "页宏" + name, WrapPages(OriginalHall), WrapPages(TranslatedHall),
                    sourcePages: new(PageLoad, PageMacro), patchPages: new(load, macro)), HallPending));
        }

        test("KAG 重定义原生页命令时保留待核区间", () =>
        {
            const string replacesNativePage = "[macro name=p]\n[l]\n[endmacro]";
            AssertRejectedHall(Extract(root, "重定义原生页命令", OriginalHall, TranslatedHall,
                sourcePages: new(PageLoad, replacesNativePage), patchPages: new(PageLoad, replacesNativePage)), HallPending);
        });

        test("KAG 重定义媒体命令后不能把同名调用当作场景地标", () =>
        {
            const string replacesImage = "[macro name=image]\n[cm]\n[endmacro]";
            AssertRejectedHall(Extract(root, "重定义媒体命令", OriginalHall, TranslatedHall,
                sourcePages: new(PageLoad, replacesImage), patchPages: new(PageLoad, replacesImage)), HallPending);
        });

        test("KAG 静态加载且只设置角色名的宏可以参与区间核验", () =>
        {
            var project = Extract(root, "核验角色宏", OriginalHall, TranslatedHall,
                sourcePages: new(PageLoad, SpeakerMacro), patchPages: new(PageLoad, SpeakerMacro));
            AssertAcceptedHall(project);
        });

        test("KAG 两侧相同的角色宏也不能包含跳转", () =>
        {
            var macro = Replace(SpeakerMacro, "[endmacro]", "[jump target=*hall]\n[endmacro]");
            AssertRejectedHall(Extract(root, "角色宏跳转", OriginalHall, TranslatedHall,
                sourcePages: new(PageLoad, macro), patchPages: new(PageLoad, macro)), HallPending);
        });

        test("KAG 原版与译版的角色宏定义分歧时保留待核区间", () =>
        {
            var changed = Replace(SpeakerMacro, "f.speaker_name", "f.other_name");
            AssertRejectedHall(Extract(root, "角色宏定义分歧", OriginalHall, TranslatedHall,
                sourcePages: new(PageLoad, SpeakerMacro), patchPages: new(PageLoad, changed)), HallPending);
        });

        test("KAG 增加一页时整段区间保留待核", () =>
        {
            var patch = Replace(TranslatedHall, Image, "我们先在这里停了一下。[p]\n" + Image);
            AssertRejectedHall(Extract(root, "多一页", OriginalHall, patch), [.. HallPending, "我们先在这里停了一下。"]);
        });

        test("KAG 一处分页一处合页抵消页数时仍拒绝整段", () =>
        {
            var source = Replace(OriginalHall, "[speaker name=はな]\n帰り道なら知っています。", "帰り道なら知っています。");
            var patch = Replace(TranslatedHall, "现在门外很安静。[p]", "现在门外[p]\n现在很安静。[p]");
            patch = Replace(patch, MiddleSpeaker + "[p]\n[playse storage=sound/door.wav]\n这是桌上的灯。",
                "[playse storage=sound/door.wav]\n我知道回家的路。这是桌上的灯。");
            AssertRejectedHall(Extract(root, "拆分合并抵消", source, patch),
                ["现在门外", "现在很安静。", "我知道回家的路。这是桌上的灯。"]);
        });

        (string Name, string Before, string After)[] changedControls =
        [
            ("背景资源", Image, "[image storage=side-door]"),
            ("背景音乐参数", "[playbgm storage=evening]", "[playbgm storage=evening volume=70]"),
            ("音效资源", "[playse storage=sound/door.wav]", "[playse storage=sound/window.wav]"),
            ("条件分支", Image, "[if exp=\"f.route == 1\"]\n" + Image + "\n[endif]"),
            ("跳转", Image, "[jump target=*side]\n" + Image),
            ("选项", Image, "[link target=*side][endlink]\n" + Image),
        ];
        foreach (var (name, before, after) in changedControls)
        {
            test("KAG 控制或媒体变化时整段保留待核 · " + name, () =>
                AssertRejectedHall(Extract(root, name, OriginalHall, Replace(TranslatedHall, before, after)), HallPending));
        }

        test("KAG 同一未知宏不能证明区间结构", () =>
        {
            const string unknown = "[runtime_custom]\n" + Image;
            AssertRejectedHall(Extract(root, "未知宏", Replace(OriginalHall, Image, unknown),
                Replace(TranslatedHall, Image, unknown)), HallPending);
        });

        test("KAG 空标签命令不会被当作排版空白", () =>
        {
            const string empty = "[ ]\n" + Image;
            AssertRejectedHall(Extract(root, "空命令", Replace(OriginalHall, Image, empty),
                Replace(TranslatedHall, Image, empty)), HallPending);
        });

        test("KAG 重定义换行命令时不能忽略其调用", () =>
        {
            const string custom = "[macro name=r]\n[jump target=*hall]\n[endmacro]";
            const string lineBreak = "[r]\n" + Image;
            AssertRejectedHall(Extract(root, "换行宏覆盖", Replace(OriginalHall, Image, lineBreak),
                Replace(TranslatedHall, Image, lineBreak), sourcePages: new(PageLoad, custom), patchPages: new(PageLoad, custom)), HallPending);
        });

        test("KAG 缺失页终止命令时整段保留待核", () =>
        {
            var patch = Replace(TranslatedHall, "现在门外很安静。[p]", "现在门外很安静。");
            AssertRejectedHall(Extract(root, "无页终止符", OriginalHall, patch), HallPending);
        });

        test("KAG 说话人与旁白错位时拒绝整段", () =>
        {
            var patch = Replace(TranslatedHall, MiddleSpeaker, "我知道回家的路。");
            AssertRejectedHall(Extract(root, "说话人有无", OriginalHall, patch), HallPending);
        });

        test("KAG 两侧都有说话人时也必须符合已验证角色映射", () =>
        {
            var patch = Replace(TranslatedHall, MiddleSpeaker, "[speaker name=健]\n我知道回家的路。");
            AssertRejectedHall(Extract(root, "角色映射错位", OriginalHall, patch), HallPending);
        });

        test("KAG 两个已核角色映射到同一译名时区间保留待核", () =>
        {
            var patch = Replace(TranslatedHall, "[speaker name=健]", "[speaker name=花]");
            AssertRejectedHall(Extract(root, "角色译名碰撞", OriginalHall, patch), HallPending);
        });

        test("KAG 一个待核区间不影响同标签其他边界之间的同构页", () =>
        {
            var source = Replace(OriginalHall, "*hall|玄関", "*hall|玄関\n[image storage=porch]\n玄関の外で待ちました。[p]") +
                "\n[playbgm storage=night]\nまもなく夜になりました。[p]";
            var patch = Replace(TranslatedHall, "*hall|门厅", "*hall|门厅\n[image storage=porch]\n我们在门外等了一会儿。[p]") +
                "\n[playbgm storage=night]\n现在已经入夜了。[p]";
            patch = Replace(patch, Image, "[image storage=side-door]");
            var project = Extract(root, "同标签独立区间", source, patch);
            AssertHallAnchors(project);
            AssertPair(project, "玄関の外で待ちました。", "我们在门外等了一会儿。", "*hall", "标签首", "clip_a");
            AssertPair(project, "まもなく夜になりました。", "现在已经入夜了。", "*hall", "clip_b", "标签尾");
            AssertPending(project, HallPending);
        });

        test("KAG 语音反序只保留独立语音对照", () =>
        {
            var patch = Replace(Replace(Replace(TranslatedHall, FirstAnchor, "@swap-placeholder"), LastAnchor, FirstAnchor),
                "@swap-placeholder", LastAnchor);
            var project = Extract(root, "语音反序", OriginalHall, patch);
            AssertHallAnchors(project);
            AssertNoStructuralPairs(project);
            AssertPending(project, HallPending);
        });

        test("KAG 重复语音不能成为区间边界", () =>
        {
            var source = Replace(OriginalHall, "*hall|玄関", "*hall|玄関\n[playse storage=voice/clip_a.wav]\nたしかに到着したね。[p]");
            var patch = Replace(TranslatedHall, "*hall|门厅", "*hall|门厅\n[playse storage=voice/clip_a.wav]\n我们确实到了。[p]");
            var project = Extract(root, "重复语音", source, patch);
            AssertAnchor(project, "いっしょに入りましょう。", "我们一起进去吧。", "clip_b");
            Require(VerifiedReadings(project).Count() == 1, "同标签重复音轨产生了对照。");
            AssertPending(project, [.. HallPending, "我们到了门厅。", "我们确实到了。"]);
        });

        test("KAG RIFF 头可识别但 PCM 数据不完整的音轨不能作为结构边界", () =>
        {
            AssertRejectedHall(Extract(root, "损坏的边界音轨", OriginalHall, TranslatedHall, invalidAnchorPcm: true), HallPending);
        });

        test("KAG 标签换序不能产生结构对照", () =>
        {
            var project = Extract(root, "标签换序", OriginalHall + "\n" + OriginalLibrary, TranslatedLibrary + "\n" + TranslatedHall);
            AssertRejectedHall(project, [.. HallPending, .. LibraryPending]);
        });

        test("KAG 同脚本中额外的空标签定义也会令标签有歧义", () =>
        {
            var project = Extract(root, "重复空标签", OriginalLibrary, TranslatedLibrary + "\n*library");
            AssertNoStructuralPairs(project);
            AssertPending(project, LibraryPending);
        });

        test("KAG 两语音之间缺少逐页地标时不能用顺序配对", () =>
        {
            var source = Replace(OriginalHall, "[speaker name=はな]\n帰り道なら知っています。", "帰り道なら知っています。");
            var patch = Replace(TranslatedHall, MiddleSpeaker, "我知道回家的路。");
            foreach (string mark in new[] { Image, "[playbgm storage=evening]", "[playse storage=sound/door.wav]" })
            {
                source = Replace(source, mark + "\n", "");
                patch = Replace(patch, mark + "\n", "");
            }
            patch = Replace(patch, "现在门外很安静。[p]\n我知道回家的路。[p]", "我知道回家的路。[p]\n现在门外很安静。[p]");
            AssertRejectedHall(Extract(root, "缺少页地标", source, patch), HallPending);
        });

        test("KAG 相同页数与格式标签不能证明纯无语音段同构", () =>
        {
            const string source = "*interlude\nあさになりました。[p]\n窓を開けました。[p]\n鳥が鳴いていました。[p]";
            const string patch = "*interlude\n现在天亮了。[p]\n我们打开窗户。[p]\n这是鸟叫声。[p]";
            var project = Extract(root, "只有页数", source, patch);
            AssertNoStructuralPairs(project);
            AssertPending(project, ["现在天亮了。", "我们打开窗户。", "这是鸟叫声。"]);
        });

        test("KAG 结构相同仍要求可信发行声明", () =>
        {
            var project = Extract(root, "缺发行声明", OriginalHall, TranslatedHall, declared: false);
            Require(!VerifiedReadings(project).Any() && project.Lines.Count == 10, "无声明的两份独立脚本被合并。");
        });

        test("KAG 两个声明版本竞争时保留已核语音译文和待核区间", () =>
        {
            var variant = Replace(TranslatedHall, "我们到了门厅。", "我们到了前厅。");
            variant = Replace(variant, "现在门外很安静。", "这时外面静了下来。");
            var project = Extract(root, "多个补丁版本", OriginalHall, TranslatedHall, secondPatch: variant);
            AssertHallAnchors(project);
            AssertAnchor(project, "玄関まで着きました。", "我们到了前厅。", "clip_a");
            var sources = Original(project, "玄関まで着きました。").PatchReadings!.Select(reading => reading.Script);
            Require(VerifiedReadings(project).Count() == 4 &&
                sources.ToHashSet(StringComparer.Ordinal).SetEquals(new[] { PatchPackage + "/story.ks", VariantPackage + "/story.ks" }),
                "独立核验的冲突译文来源被覆盖。");
            AssertNoStructuralPairs(project);
            AssertPending(project, [.. HallPending, "这时外面静了下来。", "我知道回家的路。", "这是桌上的灯。"]);
        });

        test("KAG 物理补丁指纹改变后收回活动对照", () =>
        {
            var project = Extract(root, "补丁源变化", OriginalHall, TranslatedHall);
            AssertAcceptedHall(project);
            string report = PatchOutput(project, "逐句对照.txt");
            Require(File.Exists(report), "整理未输出已核对照。");
            using (var install = new FileStream(Path.Combine(project.Document.SourceRoot, PatchPackage), FileMode.Append))
                install.WriteByte(0xA5);
            var reopened = ProjectRepository.Open(project.Root);
            Rerun(reopened);
            Require(!VerifiedReadings(reopened).Any() && !File.Exists(report), "指纹失效后仍有活动逐句对照。");
        });

        test("KAG 物理原包指纹改变后保留音轨对照并收回区间对照", () =>
        {
            var project = Extract(root, "原包源变化", OriginalHall, TranslatedHall);
            AssertAcceptedHall(project);
            using (var install = new FileStream(Path.Combine(project.Document.SourceRoot, "data.xp3"), FileMode.Append))
                install.WriteByte(0xA5);

            var reopened = ProjectRepository.Open(project.Root);
            Rerun(reopened);
            AssertRejectedHall(reopened, HallPending);
            string confirmed = File.ReadAllText(PatchOutput(reopened, "逐句对照.txt"));
            Require(!confirmed.Contains(StructuralEvidence, StringComparison.Ordinal) &&
                HallPending.All(line => !confirmed.Contains(line, StringComparison.Ordinal)), "原包指纹失效后仍有活动区间对照。");
        });

        test("KAG 重开并重复整理保持已核和待核文件一致", () =>
        {
            const string originalExtra = "\n*extra\nあとで来てください。[p]";
            const string translatedExtra = "\n*extra\n我们稍后再来。[p]";
            var project = Extract(root, "重开与重整", OriginalHall + originalExtra, TranslatedHall + translatedExtra);
            AssertAcceptedHall(project);
            AssertPending(project, ["我们稍后再来。"]);
            string[] files = [PatchOutput(project, "逐句对照.txt"), PatchOutput(project, "待核对文本.txt")];
            var before = files.Select(SafeFiles.HashFile).ToArray();

            var reopened = ProjectRepository.Open(project.Root);
            AssertAcceptedHall(reopened);
            Rerun(reopened);
            string install = Path.Combine(root, "KAG区间", "重开与重整", "游戏");
            string offline = Path.Combine(root, "KAG区间", "重开与重整", "游戏离线");
            Require(StringComparer.OrdinalIgnoreCase.Equals(reopened.Document.SourceRoot, install), "离线夹具指向了其他目录。");
            Directory.Move(install, offline);
            try { Rerun(reopened); }
            finally { Directory.Move(offline, install); }
            AssertAcceptedHall(reopened);
            AssertPending(reopened, ["我们稍后再来。"]);
            Require(files.Select(SafeFiles.HashFile).SequenceEqual(before), "重开后同样的输入输出了不同的对照或待核文本。");
        });
    }

    private sealed record PageScripts(string Load, string Macro);

    private static string WrapPages(string script) => script.Replace("[p]", "[pl]", StringComparison.Ordinal);

    private static ProjectSession Extract(string root, string testName, string source, string patch,
        bool declared = true, string? secondPatch = null, bool invalidAnchorPcm = false,
        PageScripts? sourcePages = null, PageScripts? patchPages = null)
    {
        string directory = Path.Combine(root, "KAG区间", testName);
        string install = Path.Combine(directory, "游戏");
        Directory.CreateDirectory(install);
        WriteScript("data.xp3", "scenario/story.ks", source, sourcePages);
        WriteScript(PatchPackage, "story.ks", patch, patchPages);
        if (secondPatch != null) WriteScript(VariantPackage, "story.ks", secondPatch);
        if (declared)
            File.WriteAllText(Path.Combine(install, "安装说明.txt"),
                "汉化补丁文件清单\n" + PatchPackage + "\n" + (secondPatch == null ? "" : VariantPackage + "\n"));

        foreach (string voice in new[] { "clip_a", "clip_b" })
        {
            byte[] samples = DemoData.Tone();
            if (voice == "clip_b") samples[^2] ^= 1;
            if (invalidAnchorPcm && voice == "clip_a") samples[32] ^= 1;
            File.WriteAllBytes(Path.Combine(install, voice + ".xp3"), Xp3Tests.Make("voice/" + voice + ".wav", samples));
        }

        var candidate = new GameScanner().Scan(install).Candidates.Single(value => value.EngineId == "kirikiri");
        var project = Task.Run(() => ProjectWorkflow.ExtractAsync(candidate, Path.Combine(directory, "输出"), false))
            .GetAwaiter().GetResult();
        string[] expectedProofs = !declared ? [] : secondPatch == null ? [PatchPackage] : [PatchPackage, VariantPackage];
        var actualProofs = (project.Document.PatchDistributions ?? []).Select(proof => proof.Package).ToHashSet(StringComparer.Ordinal);
        Require(actualProofs.SetEquals(expectedProofs), "未按构造样本识别发行声明。");
        return project;

        void WriteScript(string package, string entry, string text, PageScripts? pages = null)
        {
            string path = Path.Combine(install, package);
            if (pages == null) File.WriteAllBytes(path, Xp3Tests.Make(entry, ScriptBytes(text)));
            else Xp3MappedTests.WriteMappedPackage(path, Member(entry, text), Member("first.ks", pages.Load),
                Member("pages.ks", pages.Macro + "\n[return]"));
        }
    }

    private static byte[] ScriptBytes(string script) => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(script)];

    private static (string Name, byte[] Original, byte[] Stored) Member(string name, string script)
    {
        var bytes = ScriptBytes(script);
        return (name, bytes, bytes);
    }

    private static string Replace(string source, string before, string after)
    {
        source = source.ReplaceLineEndings("\n");
        Require(source.Contains(before, StringComparison.Ordinal), "构造样本未找到要替换的原文：" + before);
        return source.Replace(before, after, StringComparison.Ordinal);
    }

    private static void AssertAcceptedHall(ProjectSession project)
    {
        AssertHallAnchors(project);
        AssertPair(project, "外はもう静かでした。", "现在门外很安静。", "*hall", "clip_a", "clip_b", "页");
        AssertPair(project, "帰り道なら知っています。", "我知道回家的路。", "*hall", "clip_a", "clip_b", "页");
        AssertPair(project, "机に明かりがありました。", "这是桌上的灯。", "*hall", "clip_a", "clip_b", "页");
    }

    private static void AssertRejectedHall(ProjectSession project, string[] pending)
    {
        AssertHallAnchors(project);
        Require(VerifiedReadings(project).Count() == 2, "被拒绝区间改变了已核对照。");
        AssertPending(project, pending);
    }

    private static void AssertHallAnchors(ProjectSession project)
    {
        AssertAnchor(project, "玄関まで着きました。", "我们到了门厅。", "clip_a");
        AssertAnchor(project, "いっしょに入りましょう。", "我们一起进去吧。", "clip_b");
    }

    private static void AssertAnchor(ProjectSession project, string original, string translated, string voice)
    {
        var row = Original(project, original);
        var matching = row.PatchReadings?.FirstOrDefault(reading => reading.Text == translated);
        Require(row.VoicePaths.Count == 1 && row.VoiceName == $"voice/{voice}.wav" &&
            matching?.Evidence.Contains("同一 KAG 标签内各有唯一的语音引用", StringComparison.Ordinal) == true,
            $"第一层语音对照缺失或已改变：{original}");
    }

    private static IEnumerable<PatchReading> VerifiedReadings(ProjectSession project) =>
        project.Lines.Where(line => !line.PatchOnly).SelectMany(line => line.PatchReadings ?? []);

    private static void AssertNoStructuralPairs(ProjectSession project) =>
        Require(!VerifiedReadings(project).Any(reading => reading.Evidence.StartsWith(StructuralEvidence, StringComparison.Ordinal)),
            "没有充分结构证据的区间进入了对照。");

    private static void AssertPending(ProjectSession project, string[] expected)
    {
        var pending = project.Lines.Where(line => line.PatchOnly).Select(line => line.Original).ToArray();
        Require(pending.Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)),
            "待核列表内容不符。实际：" + string.Join(" / ", pending));
        var text = File.ReadAllText(PatchOutput(project, "待核对文本.txt"));
        Require(expected.All(line => text.Contains(line, StringComparison.Ordinal)), "待核文本未保存全部未核译文。");
    }

    private static string PatchOutput(ProjectSession project, string name) => Path.Combine(project.Root, "整理结果", "汉化版文本", name);

    private static void Rerun(ProjectSession project)
    {
        var parsed = ProjectTextService.Run(project);
        Require(parsed.Errors.Count == 0, "重开后解析失败：" + string.Join(" / ", parsed.Errors));
        var organized = ProjectOrganizer.Run(project);
        Require(organized.Issues.Count == 0, "重新整理对照失败。");
    }

    private static void AssertPair(ProjectSession project, string original, string translated, params string[] witness)
    {
        var row = Original(project, original);
        var reading = row.PatchReadings?.SingleOrDefault();
        Require(reading != null && reading.Text == translated && reading.Script == PatchPackage + "/story.ks" &&
            reading.Line > 0 && reading.Evidence.StartsWith(StructuralEvidence, StringComparison.Ordinal) &&
            witness.All(item => reading.Evidence.Contains(item, StringComparison.Ordinal)),
            $"未获得「{original}」与「{translated}」的区间证据。实际证据为「{reading?.Evidence ?? "无"}」。");
    }

    private static DialogueLine Original(ProjectSession project, string original) =>
        project.Lines.Single(line => !line.PatchOnly && line.SourceScript == "data.xp3/scenario/story.ks" && line.Original == original);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
