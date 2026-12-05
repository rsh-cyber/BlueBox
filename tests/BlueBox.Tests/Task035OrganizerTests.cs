using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task035OrganizerTests
{
    private const string EmbeddedEvidence = "内嵌多语槽位";
    private const string SystemEvidence = "系统界面多语配置";

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task035-organizer", Guid.NewGuid().ToString("N"));

        test("TASK-035 官方译文按语言整理，同脚本证据进入对照并避免重复槽位", () =>
        {
            var project = Make(work, "official");
            var scene = Row("data.xp3/scene.scn", "物語が始まる。", 1);
            scene.OriginalLanguage = "ja";
            var english = Reading(scene, "Begin the story.", "en", "PSB slot 1", speaker: "Nora");
            var simplified = Reading(scene, "故事从这里开始。", "zh-Hans", "PSB slot 2", speaker: "诺拉");
            var traditional = Reading(scene, "故事從這裡開始。", "zh-Hant", "PSB slot 3", speaker: "諾拉");
            scene.PatchReadings = [english, traditional, simplified];
            scene.ScriptVariants = [new(1, english.Speaker, english.Text), new(2, simplified.Speaker, simplified.Text),
                new(3, traditional.Speaker, traditional.Text), new(4, "", "位置槽未核验")];
            scene.Translation = simplified.Text;
            var menu = Row("data.xp3/main/syslangtext_jp.ini", "開始", 2);
            menu.Kind = "system-text";
            menu.OriginalLanguage = "ja";
            menu.PatchReadings = [new("Start the game", "", "data.xp3/main/syslangtext_en.ini", "Menu.Start", 2,
                SystemEvidence + " · 同键精确对齐 (Menu.Start)") { Language = "en" }];
            project.Lines = [scene, menu];

            Require(Organize(project).Issues.Count == 0, "官方对照生成时报错。");
            Require(ProjectOrganizer.TranslationFolder(DataJson.Load<ProjectDocument>(project.ProjectFile)) == "翻译文本",
                "官方多语标记未写入项目清单。");
            string[] expected = ["逐句对照.txt", "逐句对照_简体中文.txt", "逐句对照_繁体中文.txt", "逐句对照_英语.txt"];
            var folder = Output(project, "翻译文本");
            Require(Directory.Exists(folder) && Directory.GetFiles(folder).Select(Path.GetFileName).ToHashSet().SetEquals(expected),
                "官方译文目录或实际生成的语种集合不符。");
            string all = File.ReadAllText(Path.Combine(folder, expected[0]));
            Require(all.Contains(scene.Original) && all.Contains(english.Text) && all.Contains(simplified.Text) && all.Contains(traditional.Text) &&
                all.Contains(menu.PatchReadings[0].Text) && all.Contains(EmbeddedEvidence) && all.Contains(SystemEvidence) &&
                all.IndexOf(simplified.Text, StringComparison.Ordinal) < all.IndexOf(traditional.Text, StringComparison.Ordinal) &&
                all.IndexOf(traditional.Text, StringComparison.Ordinal) < all.IndexOf(english.Text, StringComparison.Ordinal),
                "未保留译文证据、系统界面对照或约定的语言顺序。");
            string englishView = File.ReadAllText(Path.Combine(folder, expected[3]));
            Require(englishView.Contains(scene.Original) && englishView.Contains(english.Text) &&
                englishView.Contains(menu.PatchReadings[0].Text) && !englishView.Contains(simplified.Text) && !englishView.Contains(traditional.Text),
                "英语对照混入其他译文或遗漏原文。");
            string story = File.ReadAllText(Output(project, "文案", "scene.txt"));
            Require(story.Contains("译文 [英语]　Nora　" + english.Text) && story.Contains("译文 [简体中文]") &&
                story.Contains("译文 [繁体中文]") && story.Split(english.Text, StringSplitOptions.None).Length == 2 &&
                !story.Contains("脚本版本 2") && !story.Contains("脚本版本 3") && !story.Contains("脚本版本 4") &&
                story.Contains("脚本版本 5") && story.Contains("位置槽未核验"), "已升格槽位重复显示，或未核验的槽位丢失。");
            Require(File.ReadAllText(Output(project, "界面文案", "syslangtext_jp.txt")).Contains("译文 [英语]"), "界面文案未显示译文。");
        });

        test("TASK-035 外挂与内嵌可以同期整理，迁移和缩减语言视图保护用户文件", () =>
        {
            var project = Make(work, "view-migration");
            var scene = Row("data.xp3/scene.scn", "原文", 1);
            scene.OriginalLanguage = "ja";
            var embeddedEnglish = Reading(scene, "Official English.", "en", "PSB slot 1");
            var embeddedChinese = Reading(scene, "官方译文。", "zh-Hans", "PSB slot 2");
            scene.PatchReadings = [new("独立补丁。", "", "patch.xp3/scene.scn", "scenes[0]", 1, "配音标识一致"), embeddedEnglish, embeddedChinese];
            var pending = Row("data.xp3/only.scn", "中文显示正文", 2);
            pending.PsbReference = new("日本語", "", "同条检索字段");
            project.Lines = [scene, pending];
            const string oldFolder = "汉化版文本", newFolder = "翻译文本";
            string oldPaired = Output(project, oldFolder, "逐句对照.txt");
            string oldPending = Output(project, oldFolder, "待核对文本.txt");
            Organize(project);
            string oldContents = File.ReadAllText(oldPaired), oldHash = SafeFiles.HashFile(oldPaired);
            Require(oldContents.Contains("汉化　") && oldContents.Contains("译文 [英语]") && oldContents.Contains(embeddedEnglish.Text) && oldContents.Contains(embeddedChinese.Text),
                "混合项目未同时保留外挂与内嵌对照。");
            File.WriteAllText(oldPending, "用户修改");
            string manual = Output(project, oldFolder, "读者笔记.txt");
            File.WriteAllText(manual, "用户新增");

            scene.PatchReadings.RemoveAt(0);
            project.Lines.Remove(pending);
            string newPaired = Output(project, newFolder, "逐句对照.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(newPaired)!);
            File.WriteAllText(newPaired, "新目录中的人工对照");
            var blocked = Organize(project);
            Require(blocked.Issues.Count > 0 && SafeFiles.HashFile(oldPaired) == oldHash &&
                File.ReadAllText(newPaired) == "新目录中的人工对照", "新视图与用户文件冲突时，旧对照不应提前移走。");
            File.Delete(newPaired);

            var migration = Organize(project);
            string saved = Path.Combine(project.Root, "诊断", "整理视图历史", oldHash, oldFolder, "逐句对照.txt");
            Require(ProjectOrganizer.TranslationFolder(DataJson.Load<ProjectDocument>(project.ProjectFile)) == newFolder &&
                File.Exists(Output(project, newFolder, "逐句对照.txt")) && !File.Exists(oldPaired) && SafeFiles.HashFile(saved) == oldHash &&
                File.ReadAllText(oldPending) == "用户修改" && File.ReadAllText(manual) == "用户新增" &&
                migration.Issues.Any(issue => issue.Contains("待核对文本.txt")), "新目录迁移漏清旧生成文件或未保护用户内容。");

            string english = Output(project, newFolder, "逐句对照_英语.txt");
            string chinese = Output(project, newFolder, "逐句对照_简体中文.txt");
            string chineseHash = SafeFiles.HashFile(chinese);
            File.WriteAllText(english, "英语校订稿");
            scene.PatchReadings = [embeddedEnglish, embeddedEnglish with { Language = "en-us", Text = "Additional English." }];
            var narrowed = Organize(project);
            Require(File.ReadAllText(english) == "英语校订稿" && !File.Exists(chinese) &&
                SafeFiles.HashFile(Path.Combine(project.Root, "诊断", "整理视图历史", chineseHash, newFolder, "逐句对照_简体中文.txt")) == chineseHash &&
                narrowed.Issues.Any(issue => issue.Contains("逐句对照_英语.txt")), "同一规范语言被重复计数，或缩减语种时覆盖手工文件。");
        });

        test("TASK-035 同语种和未标语种的内嵌记录保留为待核对", () =>
        {
            var project = Make(work, "language-pair-gate");
            var scene = Row("data.xp3/scene.scn", "Original line.", 1);
            scene.OriginalLanguage = "en";
            var same = Reading(scene, "Same language record.", "en-us", "PSB slot 1");
            var unknown = Reading(scene, "Unlabelled record.", "", "PSB slot 2");
            var japanese = Reading(scene, "日本語の訳文です。", "ja", "PSB slot 3");
            var other = Reading(scene, "다른 언어의 번역입니다.", "ko", "PSB slot 4");
            scene.PatchReadings = [same, unknown, japanese, other];
            project.Lines = [scene];

            Require(Organize(project).Issues.Count == 0, "混合语种对照生成时报错。");
            string verified = File.ReadAllText(Output(project, "翻译文本", "逐句对照.txt"));
            string pending = File.ReadAllText(Output(project, "翻译文本", "待核对文本.txt"));
            Require(verified.Contains(japanese.Text) && verified.Contains(other.Text) && !verified.Contains(same.Text) &&
                !verified.Contains(unknown.Text) && pending.Contains(same.Text) && pending.Contains(unknown.Text) &&
                File.Exists(Output(project, "翻译文本", "逐句对照_日语.txt")) && File.Exists(Output(project, "翻译文本", "逐句对照_其他.txt")) &&
                !File.Exists(Output(project, "翻译文本", "逐句对照_英语.txt")), "同语种别名或无语种记录进入了已验证对照。");
        });

        test("TASK-035 外挂 PSB 可与内嵌底本对齐，系统界面译文不进入汉化补丁统计", () =>
        {
            var project = Make(work, "classifier");
            var source = Asset(project, "data.xp3", "scene.scn", "native");
            var localization = Asset(project, "patch.xp3", "scene.scn", "overlay");
            var japanese = new[] { "みんなで話をしよう。", "どこへ行くのかな。", "また明日会いましょう。" };
            var chinese = new[] { "我们说一说这件事。", "我们该怎么走过去？", "让我们明天继续见面。" };
            var originals = japanese.Select((text, index) => Row(source.Id, text, index + 1)).ToArray();
            var translations = chinese.Select((text, index) => Row(localization.Id, text, index + 1)).ToArray();
            foreach (var original in originals)
            {
                original.OriginalLanguage = "ja";
                original.ScriptVariants = [new(1, "", "Proven embedded line " + original.SourceLine)];
                original.PatchReadings = [Reading(original, original.ScriptVariants[0].Text, "en", "PSB slot 1")];
            }
            var system = Row("data.xp3/main/syslangtext_en.ini", "", 1);
            system.Kind = "system-text";
            system.PatchOnly = true;
            system.PatchReadings = [new("An extra interface string", "", system.SourceScript, "Menu.Extra", 1, SystemEvidence) { Language = "en" }];
            var oldPending = Row("patch/extra.scn", "来源待核。", 1);
            oldPending.PatchOnly = true;
            var rows = originals.Concat(translations).Append(system).Append(oldPending).ToList();
            var classification = ChinesePatchText.Apply(project, rows, new() { EnableSemantic = false }, default);
            Require(classification.Paired == 3 && classification.Unpaired == 1 && classification.Patches.SequenceEqual(["patch.xp3"]) &&
                classification.Candidates.Count == 0 && rows.Count == 5 && rows.Contains(system) &&
                originals.All(line => line.PatchReadings is [var embedded, var external] && embedded.Language == "en" &&
                    external.Script == localization.Id && external.Language == null), "混合对齐漏掉外挂或将内嵌剧情、系统界面当作外挂。");
        });

        test("TASK-035 诊断按每行的规范语种计数并计入独立界面译文", () =>
        {
            var project = Make(work, "diagnose");
            var story = Row("main.scn", "原始故事", 1);
            story.OriginalLanguage = "ja";
            story.PatchReadings = [Reading(story, "English A", "en-us", "PSB slot 1"), Reading(story, "English B", "english", "PSB slot 2"),
                Reading(story, "简中一", "zh-cn", "PSB slot 3"), Reading(story, "简中二", "schinese", "PSB slot 4"),
                Reading(story, "문장입니다", "kr", "PSB slot 5"), Reading(story, " ", "ja", "PSB slot 6")];
            var manual = Row("main.scn", "第二条原文", 2);
            manual.Translation = "历史版本手工译文";
            var menu = Row("main/syslangtext_jp.ini", "開始", 3);
            menu.Kind = "system-text";
            menu.PatchReadings = [Reading(menu, "English C", "en", "Menu.Start"), Reading(menu, "開始遊戲", "zh-tw", "Menu.Start")];
            var unique = Row("main/syslangtext_ru.ini", "", 4);
            unique.Kind = "system-text";
            unique.PatchOnly = true;
            unique.PatchReadings = [Reading(unique, "Дополнительная строка", "ru", "Menu.More")];
            var empty = Row("untranslated.scn", "无译文", 5);
            ScenarioText.Save(project, [story, manual, menu, unique, empty]);
            DataJson.Save(project.ProjectFile, project.Document);

            var result = new AgentCommands(work).Diagnose(project.Root);
            var dialogue = JsonSerializer.SerializeToElement(result.Data, DataJson.Options).GetProperty("dialogue");
            Require(dialogue.TryGetProperty("translatedLines", out var translated) && translated.GetInt32() == 4 &&
                dialogue.GetProperty("storyLines").GetInt32() == 3 && dialogue.GetProperty("unalignedTranslations").GetInt32() == 1,
                "总译文覆盖、独有键或剧情行数统计不符。");
            var buckets = dialogue.GetProperty("translationLanguages").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32());
            Require(buckets.Count == 4 && buckets["zh-Hans"] == 1 && buckets["zh-Hant"] == 1 && buckets["en"] == 2 && buckets["other"] == 2,
                "语种计数使用了原始别名、重复计入同一行，或混入无正文的译文。");
        });

        test("TASK-035 整理规则保留两个译文目录下的分语种文件路径", () =>
        {
            var project = Make(work, "reserved-paths");
            foreach (string directory in new[] { "翻译文本", "汉化版文本" })
            foreach (string language in new[] { "简体中文", "繁体中文", "英语", "日语", "其他" })
            {
                string relative = directory + "/逐句对照_" + language + ".txt";
                Require(OrganizeRules.IsGeneratedViewPath(relative), "缺少保留路径 " + relative);
                string path = Path.Combine(project.Root, "explicit-rules.json");
                DataJson.Save(path, new { schemaVersion = 1, categoryFolders = new Dictionary<string, string> { ["其他图像"] = relative + "/子目录" } });
                try
                {
                    OrganizeRules.Load(work, project.Root, path);
                    throw new Exception("分类规则占用了整理视图目录 " + relative);
                }
                catch (ArgumentException error) when (error.InnerException is InvalidDataException detail &&
                    detail.Message.Contains("占用了整理视图文件的路径", StringComparison.Ordinal)) { }
            }
        });

        test("TASK-035 官方界面旧项目及两种 Artemis 入口会触发新版升级", () =>
        {
            var project = Make(work, "old-ini");
            project.Document.KagTextRevision = 8;
            project.Document.OrganizerRevision = 22;
            project.Document.VoiceTraceRevision = CrossEntranceVoiceIndex.Revision;
            Asset(project, "data.xp3", "main/syslangtext_jp.ini", "!section Menu\nStart\t開始\n");
            Asset(project, "data.xp3", "main/syslangtext_en.ini", "!section Menu\nStart\tStart\n");
            ProjectRepository.WriteAssetIndex(project);
            DataJson.Save(project.ProjectFile, project.Document);

            Require(ProjectTextService.NeedsVoiceUpgrade(project), "无旧台词的 INI 项目没有触发新版文案解析。");
            var result = new AgentCommands(work).Organize(project.Root);
            var opened = ProjectRepository.Open(project.Root);
            Require(result.ExitCode == 0 && opened.Document.KagTextRevision == ProjectTextService.KagRevision &&
                opened.Document.OrganizerRevision == ProjectOrganizer.Revision && !ProjectTextService.NeedsVoiceUpgrade(opened) &&
                opened.Lines is [{ Kind: "system-text", PatchOnly: false, OriginalLanguage: "ja" }] &&
                ProjectTextService.TextLabel(opened.Document).Contains("附内嵌多语译文") &&
                ProjectTextService.TextLabel(opened.Document).Contains("英语") &&
                !ProjectTextService.TextLabel(opened.Document).Contains("附汉化补丁对照") &&
                File.Exists(Output(opened, "翻译文本", "逐句对照.txt")), "普通整理未升级 INI 项目或摘要仍标为外挂。");

            var artemis = Make(work, "artemis", StaticScenarioFiles.Artemis);
            artemis.Document.NativeScenarioRevision = 1;
            var catalog = Make(work, "artemis-catalog", "独立格式读取器");
            catalog.Document.NativeScenarioRevision = 1;
            catalog.Document.PackageCoverage.Add(new() { Format = "PFS", DirectoryReadable = true });
            Require(ProjectTextService.NeedsVoiceUpgrade(artemis) && ProjectTextService.NeedsVoiceUpgrade(catalog),
                "直接 Artemis 或独立读取器入口仍沿用旧修订号。");
        });

        test("TASK-035 文案升级保留用户编辑过的台词索引", () =>
        {
            var project = Make(work, "edited-index");
            project.Document.KagTextRevision = 8;
            project.Document.OrganizerRevision = 22;
            project.Document.VoiceTraceRevision = CrossEntranceVoiceIndex.Revision;
            Asset(project, "data.xp3", "main/syslangtext_jp.ini", "!section Menu\nStart\t開始\n");
            Asset(project, "data.xp3", "main/syslangtext_en.ini", "!section Menu\nStart\tStart\n");
            ScenarioText.Save(project, [Row("old.ks", "现有内容", 1)]);
            string index = Path.Combine(project.Root, "文本", "台词与原语音.jsonl");
            File.AppendAllText(index, Environment.NewLine);
            string edited = SafeFiles.HashFile(index);
            var report = ProjectTextService.Run(project, buildVoiceIndex: false, enableSemantic: false);
            Require(report.Errors.Any(error => error.Contains("已有台词索引包含编辑")) && SafeFiles.HashFile(index) == edited &&
                project.Document.KagTextRevision == 8 && project.Lines is [{ Original: "现有内容" }], "新版解析覆盖了编辑索引，或误标旧项目升级完成。");
        });
    }

    private static ProjectSession Make(string root, string name, string engine = "Kirikiri / XP3")
    {
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(path);
        return new() { Root = path, Document = new() { Engine = engine } };
    }

    private static DialogueLine Row(string script, string text, int number) => new()
    {
        Id = script + "#" + number, SourceScript = script, SourceLine = number, Original = text, Kind = "narration",
        SourceScope = $"scenes[0].texts[{number}]", VoiceName = $"voice-{number}", VoiceStatus = "missing-reference"
    };

    private static PatchReading Reading(DialogueLine row, string text, string language, string slot, string speaker = "")
    {
        string location = slot.StartsWith("PSB slot ", StringComparison.Ordinal) ? $"{row.SourceScope}.slots[{slot[9..]}]" : slot;
        return new(text, speaker, row.SourceScript, location, row.SourceLine, EmbeddedEvidence + " · " + slot) { Language = language };
    }

    private static AssetRecord Asset(ProjectSession project, string package, string name, string content)
    {
        string id = package + "/" + name;
        string path = SafeFiles.Child(project.Root, id);
        var asset = new AssetRecord { Id = id, Package = package, Name = name, Kind = "script", RawPath = path,
            Sha256 = SafeFiles.WriteNew(path, Encoding.UTF8.GetBytes(content)) };
        project.Assets.Add(asset);
        return asset;
    }

    private static OrganizationReport Organize(ProjectSession project) => ProjectOrganizer.Run(project, allowExternalMediaTools: false);

    private static string Output(ProjectSession project, params string[] path) => Path.Combine([project.Root, ProjectOrganizer.Folder, .. path]);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
