using System.IO;
using System.Text;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task026KagTests
{
    private const string Bootstrap = """
        [cursor default=arrow.cur]
        [call storage=layout.ks]
        [namewin_init layer=message2]
        """;

    private const string Layout = """
        [macro name=display]
        [copy_inputs slot=1 clip=&tf.active_recording]
        [current layer=message2]
        [if exp="tf.alias == 0"]
        [emb exp=tf.display_title]
        [else]
        [emb exp=tf.alias]
        [endif]
        [current layer=message1]
        [make_sound cue=&tf.playback_recording]
        [eval exp="tf.display_title = 0"]
        [eval exp="tf.active_recording = 0"]
        [eval exp="tf.alias = 0"]
        [eval exp="tf.playback_recording = 0"]
        [endmacro]
        [macro name=copy_inputs]
        [if exp="mp.slot == 1"]
        [eval exp="tf.playback_recording = mp.clip"]
        [endif]
        [endmacro]
        [macro name=make_sound]
        [fadeinse storage=%cue buf=4]
        [endmacro]
        [macro name=page_wait]
        [if exp="kag.autoMode"]
        [ws buf=4 canskip=true]
        [endif]
        [p]
        [endmacro]
        [return]
        """;

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-026 KAG 已加载宏追踪 tf 与 mp，姓名窗别名优先且页后清空", () =>
        {
            const string story = """
                *entrance
                [eval exp="tf.alias = 0"]
                [eval exp="tf.display_title = 'あさ'"]
                [eval exp="tf.active_recording = 'clip'"]
                [display]
                [hbutton graphic=listen exp="kag.se[4].play(%[ storage : 'clip', loop: false])"][hr]
                「[indent]こんにちは」[page_wait][endindent]
                [eval exp="tf.display_title = 'ひる'"][display]
                はじめまして。[page_wait]
                [eval exp="tf.display_title = 'あさ'"][eval exp="tf.alias = '案内人'"][display]
                お待ちしていました。[page_wait]
                [display]扉は閉まっていた。[page_wait]
                """;
            var (project, report) = Parse(root, "loaded-role", story);
            var first = Line(project, "「こんにちは」");
            Require(first.Speaker == "あさ" && first.VoicePaths.Count == 1 &&
                first.VoiceEvidence?.Contains("kag.se[4].play", StringComparison.Ordinal) == true,
                "可追踪的角色、逐页语音或回听来源缺失。");
            Require(Line(project, "はじめまして。").Speaker == "ひる", "闭合缩进的排版标签丢弃了前页的重置证据。");
            Require(Line(project, "お待ちしていました。").Speaker == "案内人", "显示名覆盖未生效。");
            var narration = Line(project, "扉は閉まっていた。");
            Require(narration.SpeakerBindingStatus == "narrator" && narration.Speaker.Length == 0 &&
                narration.VoicePaths.Count == 0 && report.ConfirmedNarrationLines > 0,
                "临时角色或语音串到下一页。");
        });

        test("TASK-026 KAG 只采用静态加载路径，未加载宏和未知分支的值不串到邻页", () =>
        {
            const string story = """
                *entrance
                [eval exp="tf.alias = 0"]
                [eval exp="tf.display_title = 'あさ'"][display]ここを見てください。[p]
                [if exp="f.route"]
                [eval exp="tf.display_title = 'ひる'"]
                [else]
                [eval exp="tf.display_title = 'よる'"]
                [endif]
                [display]外は暗かった。[p]
                [eval exp="tf.display_title = 'ひる'"]
                [eval exp="tf.display_title = f.dynamicName"]
                [display]ここで待っていた。[p]
                """;
            var (project, _) = Parse(root, "branch", story, unused: """
                [macro name=display][namewin_text text=&tf.wrong][endmacro]
                """);
            Require(Line(project, "ここを見てください。").Speaker == "あさ",
                "重复的未加载定义遮蔽了已加载宏。");
            Require(Line(project, "外は暗かった。").SpeakerBindingStatus == "unresolved" &&
                Line(project, "ここで待っていた。").SpeakerBindingStatus == "unresolved",
                "分支冲突或未知覆盖被误作确定的旁白或人名。");
            var (unloaded, _) = Parse(root, "no-load", story, bootstrap: "[return]");
            Require(unloaded.Lines.All(row => row.Speaker.Length == 0), "未加载的定义产生角色证明。");
        });

        test("TASK-026 KAG 分支合流的相同字面值可以命中姓名窗和播放命令", () =>
        {
            var (project, _) = Parse(root, "branch-same", """
                *entrance
                [eval exp="tf.alias = 0"]
                [if exp="f.route"]
                [eval exp="tf.display_title = 'あさ'"]
                [elsif exp="f.other_route"]
                [eval exp="tf.display_title = 'あさ'"]
                [else]
                [eval exp="tf.display_title = 'あさ'"]
                [endif]
                [eval exp="tf.active_recording = 'clip'"][display]
                こんにちは。[p]
                """);
            var row = Line(project, "こんにちは。");
            Require(row.Speaker == "あさ" && row.VoicePaths.Count == 1 &&
                row.VoiceEvidence?.Contains("fadeinse.storage", StringComparison.Ordinal) == true,
                "合流值或无需回听的播放命令未被证明。");
        });

        test("TASK-026 KAG 回听表达式独立绑定真实音轨，损坏、歧义和非语句引文无绑定", () =>
        {
            const string clips = """
                *entrance
                [hbutton graphic=listen exp="kag.se[12].play(%[ loop:false, storage:'clip' ])"][hr]
                ここに音がある。[p]
                [eval exp="kag.se[12].play(%[storage:'broken'])"]
                壊れた音。[p]
                [eval exp="debug('kag.se[12].play(%[storage:clip])')"]
                引用だけ。[p]
                [hbutton graphic=listen exp="kag.se[12].play(%[storage:'shared'])"]
                同名の音。[p]
                """;
            var (project, _) = Parse(root, "playback", clips);
            var verified = Line(project, "ここに音がある。");
            Require(verified.VoicePaths.Count == 1 && verified.VoiceCall?.Channel == 12 &&
                verified.VoiceEvidence?.Contains("kag.se[12].play", StringComparison.Ordinal) == true,
                "回听语法或音频来源未被识别。");
            Require(project.Lines.Where(row => row.Original is "壊れた音。" or "引用だけ。" or "同名の音。")
                .All(row => row.VoicePaths.Count == 0), "不可靠的音轨进入绑定。");
        });

        test("TASK-026 KAG 根层 XP3 译本以唯一同名和完整结构配对", () =>
        {
            var (source, translation) = FlatScripts();
            var project = Extract(root, "flat", source, translation);
            var rows = project.Lines.Where(row => row.IsStoryText && !row.PatchOnly).ToArray();
            Require(rows.Length == 4 && rows.All(row => row.PatchReadings is { Count: 1 }) &&
                rows.Select(row => row.PatchReadings![0].Text).SequenceEqual(
                    ["我们到了。", "现在门外很安静。", "我们进屋吧。", "这是来访的客人。"]),
                "唯一扁平覆盖的逐句语音和结构未成功核验。");
        });

        test("TASK-026 KAG 扁平重名底本与非同构无声区间保守待核", () =>
        {
            var (source, translation) = FlatScripts();
            var ambiguous = Extract(root, "flat-ambiguous", source, translation, duplicate: true);
            Require(ambiguous.Lines.All(row => !row.HasPatchText || row.PatchOnly), "两个物理底本被选中了一个。");
            var changed = Extract(root, "flat-control", source,
                translation.Replace("[image storage=entrance]", "[image storage=exit]", StringComparison.Ordinal));
            Require(Reading(changed, "すでに着きました。") == "我们到了。" &&
                Reading(changed, "外は静かでした。") == null &&
                changed.Lines.Any(row => row.PatchOnly && row.Original == "现在门外很安静。"),
                "非同构区间改变了独立语音锚点或被错误配对。");
        });

        test("TASK-026 KAG 重复动态存档标记仅在静态分页和唯一音轨一致时对齐", () =>
        {
            const string source = """
                *arrival
                *save|&f.caption
                [eval exp="tf.alias = 0"][eval exp="tf.display_title = 'あさ'"][eval exp="tf.active_recording = 'clip'"][display]
                [hbutton graphic=listen exp="kag.se[4].play(%[storage:'clip'])"][hr]
                「[indent]着きました」[page_wait][endindent]
                *save|&f.caption
                [display]窓の外は静かでした。[page_wait]
                *save|&f.caption
                [display]廊下を歩いていました。[page_wait]
                """;
            const string translation = """
                *arrival
                *save|&f.caption
                [eval exp="tf.alias = 0"][eval exp="tf.display_title = '晨'"][eval exp="tf.active_recording = 'clip'"][display]
                [hbutton graphic=listen exp="kag.se[4].play(%[storage:'clip'])"][hr]
                「[indent]我们到了」[page_wait][endindent]
                *save|&f.caption
                [display]现在窗外很安静。[page_wait]
                *save|&f.caption
                [display]我们走过了走廊。[page_wait]
                """;
            var project = Extract(root, "dynamic-bookmark", source, translation, withLayout: true);
            Require(Reading(project, "「着きました」") == "「我们到了」" &&
                Reading(project, "窓の外は静かでした。") == null &&
                project.Lines.Any(row => row.PatchOnly && row.Original == "现在窗外很安静。"),
                "唯一回听锚点未配对，或无地标区间被按行号硬配。");
            var conflict = Extract(root, "dynamic-bookmark-conflict", source,
                translation.Replace("*save|&f.caption", "*save|&f.other_caption", StringComparison.Ordinal), withLayout: true);
            Require(conflict.Lines.All(row => !row.HasPatchText || row.PatchOnly), "不同存档结构被当成配对证据。");
        });

        test("TASK-026 KAG 宏末尾的重置从本次调用返回后才生效", () =>
        {
            const string macro = """
                [macro name=ambient]
                [if exp="tf.route == 0"]
                [playse storage=clip buf=4]
                [endif]
                [eval exp="tf.route = 0"]
                [endmacro]
                """;
            var (project, _) = Parse(root, "live-reset", """
                *scene
                [ambient]まだ扉を開けません。[p]
                [ambient]扉が開きました。[p]
                """, bootstrap: Bootstrap + "\n[eval exp=\"tf.route = 1\"]", layout: macro);
            Require(Line(project, "まだ扉を開けません。").VoicePaths.Count == 0 &&
                Line(project, "扉が開きました。").VoicePaths.Count == 1,
                "宏把返回后的变量值提前用于本次调用，或没有保留已执行重置。");
        });

        test("TASK-026 KAG 姓名窗包装宏中的死代码不提供角色证据", () =>
        {
            const string macro = """
                [macro name=announce]
                [namewin_text text=&tf.caption]
                [endmacro]
                [macro name=namewin_text]
                [if exp=false]
                [eval exp=".NameView.draw_text(mp.text, mp.page)"]
                [endif]
                [endmacro]
                """;
            var (project, _) = Parse(root, "inactive-sink", """
                *scene
                [eval exp="tf.caption = 'あさ'"][announce]物音が聞こえた。[p]
                """, layout: macro);
            Require(Line(project, "物音が聞こえた。").Speaker.Length == 0, "跳过的姓名窗绘制仍产生角色证明。");
        });

        test("TASK-026 KAG 条件加载的冲突宏令活动定义待核", () =>
        {
            const string macro = "[macro name=announce][namewin_text text=&tf.caption][endmacro]";
            var (project, _) = Parse(root, "optional-import", """
                *scene
                [eval exp="tf.caption = 'あさ'"][announce]物音が聞こえた。[p]
                """, bootstrap: Bootstrap + "\n[if exp=f.route][call storage=layout-old.ks][endif]",
                unused: "[macro name=announce][namewin_text text=生活係][endmacro]", layout: macro);
            Require(Line(project, "物音が聞こえた。").Speaker.Length == 0, "条件加载的重定义被忽略。");
        });

        test("TASK-026 KAG 目录折叠不能绕开 XP3 扁平重名守卫", () =>
        {
            var (source, translation) = FlatScripts();
            var project = Extract(root, "flat-normalized-ambiguous", source, translation,
                duplicate: true, baseEntry: "scenario/entry.ks");
            Require(project.Lines.All(row => row.PatchOnly || row.PatchReadings == null) &&
                project.Lines.Any(row => row.PatchOnly), "目录归一化绕过了重名底本检查。");
        });

        test("TASK-026 KAG 完整页的语音锚点不能替相邻无声片段定位", () =>
        {
            const string source = """
                *arrival
                *save|&f.caption
                [eval exp="tf.alias = 0"][eval exp="tf.display_title = 'あさ'"][eval exp="tf.active_recording = 'clip'"][display]
                [hbutton graphic=listen exp="kag.se[4].play(%[storage:'clip'])"][hr]
                こんにちは。[r]
                響きが消えた。[r]
                窓が開いた。[page_wait]
                *save|&f.caption
                [display]日の光が入りました。[page_wait]
                """;
            const string translation = """
                *arrival
                *save|&f.caption
                [eval exp="tf.alias = 0"][eval exp="tf.display_title = '晨'"][eval exp="tf.active_recording = 'clip'"][display]
                [hbutton graphic=listen exp="kag.se[4].play(%[storage:'clip'])"][hr]
                我们来了。[r]
                这里的窗户开了。[r]
                现在回音消失了。[page_wait]
                *save|&f.caption
                [display]阳光照了进来。[page_wait]
                """;
            var project = Extract(root, "flat-anchor-only", source, translation, withLayout: true);
            Require(Reading(project, "こんにちは。") == "我们来了。" &&
                Reading(project, "響きが消えた。") == null && Reading(project, "窓が開いた。") == null &&
                project.Lines.Count(row => row.PatchOnly) == 3, "一条音轨错误地固定了同页的多个无声片段。");
        });
    }

    private static (ProjectSession Project, TextParsingReport Report) Parse(string root, string name, string story,
        string bootstrap = Bootstrap, string? unused = null, string layout = Layout)
    {
        _ = DataJson.Japanese;
        string folder = Path.Combine(root, "task026-kag", name);
        Directory.CreateDirectory(folder);
        var project = new ProjectSession { Root = folder, Document = new() { Engine = "Kirikiri / XP3" } };
        void Add(string path, string kind, byte[] data)
        {
            string full = SafeFiles.Child(folder, path);
            project.Assets.Add(new() { Name = path, Package = "data.xp3", Id = "data.xp3/" + path,
                RawPath = full, Kind = kind, Sha256 = SafeFiles.WriteNew(full, data), DecodedSize = data.Length });
        }
        Add("system/first.ks", "script", Encoding.UTF8.GetBytes(bootstrap));
        Add("rules/layout.ks", "script", Encoding.UTF8.GetBytes(layout));
        Add("scenario/dialogue.ks", "script", Encoding.UTF8.GetBytes(story));
        if (unused != null) Add("unused/layout-old.ks", "script", Encoding.UTF8.GetBytes(unused));
        Add("voice/clip.wav", "audio", DemoData.Tone());
        Add("voice/broken.wav", "audio", "not an audio track"u8.ToArray());
        Add("voice/shared.wav", "audio", DemoData.Tone());
        byte[] second = DemoData.Tone();
        second[^2] ^= 1;
        Add("speech/shared.wav", "audio", second);
        return (project, ProjectTextService.Run(project));
    }

    private static (string Source, string Translation) FlatScripts() => ("""
        *entrance
        [speaker name=あさ][playse storage=voice/one.wav]
        すでに着きました。[p]
        [image storage=entrance]
        外は静かでした。[p]
        [speaker name=あさ][playse storage=voice/two.wav]
        中に入りましょう。[p]
        [image storage=guest]
        お客さんが来ました。[p]
        """, """
        *entrance
        [speaker name=晨][playse storage=voice/one.wav]
        我们到了。[p]
        [image storage=entrance]
        现在门外很安静。[p]
        [speaker name=晨][playse storage=voice/two.wav]
        我们进屋吧。[p]
        [image storage=guest]
        这是来访的客人。[p]
        """);

    private static ProjectSession Extract(string root, string name, string source, string translation,
        bool duplicate = false, bool withLayout = false, string baseEntry = "chapter/entry.ks")
    {
        string path = Path.Combine(root, "task026-kag", name);
        string input = Path.Combine(path, "input");
        Directory.CreateDirectory(input);
        var original = new List<(string, byte[], byte[])> { Script(baseEntry, source, DataJson.Japanese) };
        var patch = new List<(string, byte[], byte[])> { Script("entry.ks", translation, Encoding.Unicode) };
        if (duplicate) original.Add(Script("backup/entry.ks", "*no_display\n[return]", Encoding.UTF8));
        if (withLayout)
        {
            original.Add(Script("rules/first.ks", Bootstrap, Encoding.UTF8));
            original.Add(Script("rules/layout.ks", Layout, Encoding.UTF8));
            patch.Add(Script("first.ks", Bootstrap, Encoding.UTF8));
            patch.Add(Script("layout.ks", Layout, Encoding.UTF8));
        }
        foreach (string cue in new[] { "one", "two", "clip" })
        {
            byte[] samples = DemoData.Tone();
            samples[^2] ^= (byte)cue[0];
            original.Add(("voice/" + cue + ".wav", samples, samples));
        }
        Xp3MappedTests.WriteMappedPackage(Path.Combine(input, "data.xp3"), original.ToArray());
        Xp3MappedTests.WriteMappedPackage(Path.Combine(input, "patch2.xp3"), patch.ToArray());
        var entrance = new GameScanner().Scan(input).Candidates.Single(candidate => candidate.EngineId == "kirikiri");
        return Task.Run(() => ProjectWorkflow.ExtractAsync(entrance, Path.Combine(path, "output"), false)).GetAwaiter().GetResult();
    }

    private static (string, byte[], byte[]) Script(string name, string text, Encoding encoding)
    {
        byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(text)];
        return (name, bytes, bytes);
    }

    private static DialogueLine Line(ProjectSession project, string text) => project.Lines.Single(row => row.Original == text);
    private static string? Reading(ProjectSession project, string text) => project.Lines.SingleOrDefault(row => row.Original == text)
        ?.PatchReadings?.SingleOrDefault()?.Text;

    private static void Require(bool condition, string error)
    {
        if (!condition) throw new InvalidOperationException(error);
    }
}
