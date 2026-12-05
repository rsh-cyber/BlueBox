using System.IO;
using BlueBox.Core;

internal static class PatchOutputEvidenceTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("只有独立的已核验原文与译文进入汉化逐句对照", () =>
        {
            var project = Make(root, "双来源与待核文本");
            var original = Row("base/scene.ks", "ここから始めます。");
            original.PatchReadings =
            [
                new("我们从这里开始。", "", "patch/scene.ks", "*start", 4, "同一标签及语音锚点"),
                new("现在从这里开始。", "", "other/scene.ks", "*start", 4, "同一标签及语音锚点"),
                new("同来源显示字段。", "", original.SourceScript, "*start", 4, "原记录内字段"),
            ];
            var pending = Row("patch/extra.ks", "我们明天继续谈。");
            pending.PatchOnly = true;
            pending.PatchReadings = [new(pending.Original, "", pending.SourceScript, "*extra", 1, "尚未定位原句")];
            pending.PatchSuggestion = new(original.Id, original.SourceScript, original.SourceLine, "", original.Original, 0.95);
            project.Lines = [original, pending];
            var report = ProjectOrganizer.Run(project);

            string verified = File.ReadAllText(PatchPath(project, "逐句对照.txt"));
            if (report.Issues.Count != 0 || !verified.Contains(original.Original) ||
                original.PatchReadings.Take(2).Any(reading => !verified.Contains(reading.Text) || !verified.Contains(reading.Script)) ||
                verified.Contains(pending.Original) || verified.Contains("同来源显示字段。") || verified.Contains("E5 候选原句"))
                throw new Exception("按句对照只应包含可核对的独立补丁来源，冲突译文均需留下");
            string candidates = File.ReadAllText(PatchPath(project, "待核对文本.txt"));
            if (!candidates.Contains(pending.Original) || !candidates.Contains("E5 候选原句（待核对）"))
                throw new Exception("缺少声明补丁和待核对建议");

            string document = SafeFiles.HashFile(PatchPath(project, "逐句对照.txt"));
            ProjectOrganizer.Run(project);
            if (document != SafeFiles.HashFile(PatchPath(project, "逐句对照.txt")))
                throw new Exception("再次整理改变了已通过核验的对照");
        });

        test("单来源的日文检索字段不能生成逐句对照", () =>
        {
            var project = Make(root, "单来源文案");
            var line = Row("data/archive.scn", "我们继续向前走。");
            line.PsbReference = new("同じ台詞の検索", "読み上げ", "PSB 同条消息");
            project.Lines = [line];
            ProjectOrganizer.Run(project);
            if (File.Exists(PatchPath(project, "逐句对照.txt")) ||
                !File.ReadAllText(Path.Combine(project.Root, "整理结果", "文案", "按脚本顺序", "全文.txt")).Contains(line.Original))
                throw new Exception("同一记录的日文参考应沿原文案入口展示");
            string field = File.ReadAllText(PatchPath(project, "待核对文本.txt"));
            if (!field.Contains("日版显示原稿待核对") || !field.Contains(line.PsbReference.Search))
                throw new Exception("同条参考字段的证据口径丢失");
        });
        test("失效的对照重复归档时按既有历史指纹回收活动副本", () =>
        {
            var project = Make(root, "重复回收失效汉化视图");
            var original = Row("base/scene.ks", "きょうは静かでした。");
            var reading = new PatchReading("今天很安静。", "", "patch/scene.ks", "*start", 1, "独立脚本的同一标签");
            project.Lines = [original];
            string active = PatchPath(project, "逐句对照.txt");
            for (int iteration = 0; iteration < 2; iteration++)
            {
                original.PatchReadings = [reading];
                ProjectOrganizer.Run(project);
                string hash = SafeFiles.HashFile(active);
                original.PatchReadings = null;
                var report = ProjectOrganizer.Run(project);
                string saved = Path.Combine(project.Root, "诊断", "整理视图历史", hash, "汉化版文本", "逐句对照.txt");
                if (report.Issues.Count != 0 || File.Exists(active) || SafeFiles.HashFile(saved) != hash)
                    throw new Exception("历史副本已存在时，失去对照资格的旧文件仍留在活动目录");
            }
        });
        test("一般整理入口会重算旧 System-NNN 的逐句证据", () =>
        {
            var project = Make(root, "旧NNN对照迁移");
            project.Document.Engine = "System-NNN";
            project.Document.OrganizerRevision = 16;
            project.Document.VoiceTraceRevision = CrossEntranceVoiceIndex.Revision;
            var line = Row("spt/scene.spt", "音声のある場面です。");
            line.PatchReadings = [new("这是以前标为确认的句子。", "", "mai/sc/scene.spt", "SPT", 1, "旧版指令证据")];
            project.Lines = [line];
            if (!ProjectTextService.NeedsVoiceUpgrade(project))
                throw new Exception("旧工程会直接沿用缺少新版验证的对照");
            var report = ProjectTextService.Run(project);
            ProjectOrganizer.Run(project);
            if (report.Errors.Count != 0 || ProjectTextService.NeedsVoiceUpgrade(project) ||
                File.Exists(PatchPath(project, "逐句对照.txt")))
                throw new Exception("旧项目重整后未收回失证对照，或反复要求升级");
        });
    }

    private static ProjectSession Make(string root, string name)
    {
        string path = Path.Combine(root, "汉化输出核验", name);
        Directory.CreateDirectory(path);
        return new() { Root = path, Document = new() { Engine = "Kirikiri / XP3" } };
    }

    private static DialogueLine Row(string script, string body) => new()
    {
        Id = script + "#1", SourceScript = script, SourceLine = 1, Original = body, Kind = "narration"
    };

    private static string PatchPath(ProjectSession project, string name) =>
        Path.Combine(project.Root, "整理结果", "汉化版文本", name);
}
