using System.IO;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class Task036DesktopTests
{
    private static void RunTask114Translation(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-114 WPF retries skip single-line repairs and later manual edits without another request", () =>
        {
            using var server = new TranslationServer();
            var fixture = Create(root, "retry114");
            Configure(fixture, server);
            TranslationSettingsStore.SaveProjectGlossary(fixture.Project, [new("原文", "source", "private note")]);
            server.FailOnce(1);
            server.FailOnce(2);
            var window = Open(fixture, pump);
            try
            {
                var list = Story(window);
                Click(window, "AuxBatchButton");
                Get<ComboBox>(window, "AuxBatchScopePicker").SelectedIndex = 2;
                var start = Get<Button>(window, "AuxBatchStartButton");
                Wait(pump, () => start.IsEnabled, "翻译未就绪");
                Click(window, "AuxBatchStartButton");
                var retry = Get<Button>(window, "AuxBatchRetryButton");
                Wait(pump, () => retry.IsEnabled && ReadTranslations(fixture).Count == 2, "缺少预期的两项失败");
                Click(window, "AuxBatchCloseButton");
                list.SelectedIndex = 1;
                Wait(pump, () => Get<Button>(window, "AuxTranslateButton").IsEnabled, "单句未就绪");
                Click(window, "AuxTranslateButton");
                Wait(pump, () => ReadTranslations(fixture).Count == 3 &&
                    Get<Button>(window, "AuxClearButton").IsEnabled, "单句补译未保存");
                var store = new AuxiliaryTranslationStore(fixture.Project);
                store.Save(fixture.Project.Lines[2], "zh-Hans", "manual revision", "local", "manual");
                string path = Path.Combine(fixture.Project.Root, "文本", "辅助翻译.jsonl");
                string hash = SafeFiles.HashFile(path);
                Click(window, "AuxBatchButton");
                Get<ComboBox>(window, "AuxBatchPolicyPicker").SelectedIndex = 0;
                Check(retry.IsEnabled && retry.Content.ToString()!.Contains('1'), "单句修复未移除失败项");
                Click(window, "AuxBatchRetryButton");
                Wait(pump, () => !retry.IsEnabled && start.IsEnabled, "跳过已译后重试未结束");
                Check(server.Calls(0) == 1 && server.Calls(1) == 2 && server.Calls(2) == 1 &&
                    server.Calls(3) == 1 && SafeFiles.HashFile(path) == hash, "重试产生额外调用或改写译文");
                Check(server.Messages.Count == 5 && server.Messages.All(m => m.Contains("原文->source") &&
                    !m.Contains("private note") && Originals.Count(original => m.Contains(original)) == 1),
                    "关闭上下文后仍包含其他原文、术语备注，或缺失必要术语");
            }
            finally { window.Close(); }
        });

        test("TASK-114 auxiliary export audits bad rows, partial, zero and locked data before writing", () =>
        {
            var fixture = Create(root, "audit114");
            var project = fixture.Project;
            var store = new AuxiliaryTranslationStore(project);
            store.Save(project.Lines[0], "en", "text", "model", "preset");
            var sidecar = Path.Combine(project.Root, "文本", "辅助翻译.jsonl");
            File.AppendAllText(sidecar, "\n{broken\n");
            var review = MainWindow.CheckAuxiliaryExport(project, "en");
            var rows = MainWindow.DialogueExportRows(project, false, null, null, review.Snapshot, "en").ToArray();
            Check(review.Total == 4 && review.Hits == 1 && review.Bad == 1 && rows.Length == 4 &&
                rows.Count(r => r.Contains("辅助译文")) == 1 && MainWindow.CheckAuxiliaryExport(project, "ja").Hits == 0,
                "预检与实际行数不一致");
            var old = Path.Combine(root, "existing114.txt");
            File.WriteAllText(old, "prior");
            foreach (string file in new[] { sidecar, Path.Combine(project.Root, "文本", "翻译术语表.json") })
            {
                bool blocked = false;
                try { ProjectExportDestination.Validate(project, file); }
                catch (IOException) { blocked = true; }
                Check(blocked, "允许导出覆盖项目翻译数据");
            }
            var window = Open(fixture, pump);
            try
            {
                Story(window).SelectedIndex = 0;
                Wait(pump, () => Get<Button>(window, "AuxTranslateButton").IsEnabled, "项目未加载");
                using var locked = File.Open(sidecar, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                bool checkedFile = false;
                pump(window.ExportProjectTextAsync(window.CurrentSession!, old, System.Text.Encoding.UTF8, "unexpected", p =>
                {
                    checkedFile = true;
                    var snapshot = MainWindow.CheckAuxiliaryExport(p, "en").Snapshot;
                    return MainWindow.DialogueExportRows(p, false, null, null, snapshot, "en");
                }, includeAuxiliary: true));
                Check(checkedFile && File.ReadAllText(old) == "prior" && !Directory.EnumerateFiles(root, "existing114.txt.*.part").Any(),
                    "占锁降级、覆盖旧文件或遗留临时文件");
            }
            finally { window.Close(); }
        });

        test("TASK-114 remote disclosure covers three layers and redacts glossary notes by default", () =>
        {
            var settings = new TranslationSettings { BaseUrl = "https://example.invalid/v1", ContextWindow = 0 };
            var lines = new[] { "main", "external", "patch" }.Select(layer =>
                new DialogueLine { Original = "private original", SourceLayer = layer, Speaker = "private speaker" }).ToArray();
            string message = MainWindow.TranslationDisclosure(settings, lines);
            Check(message.Contains("待发 3 条") && message.Contains("主剧本 1 条") && message.Contains("更新补丁 1 条") &&
                message.Contains("外置语言 1 条") && message.Contains("已关闭上文") && !message.Contains("private"),
                "发送范围、上文或示例不符");
            GlossaryEntry[] glossary = [new("private", "term", "private note")];
            string Prompt(bool notes) => string.Join("\n", TextTranslationEngine.CreatePrompt(settings,
                new(lines[0].Original, lines[0].Speaker, [], MainWindow.TranslationTerms(glossary, notes))).Select(m => m.Content));
            Check(Prompt(false).Contains("private speaker") && !Prompt(false).Contains("private note") &&
                Prompt(true).Contains("private note"), "术语备注未经选择发送，或显式选择无效");
        });

        test("TASK-114 desktop scan reports use fresh files and stay in this round", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "manual-scan114")).FullName;
            var source = Directory.CreateDirectory(Path.Combine(folder, "source")).FullName;
            var scan = new ScanResult { SelectedFolder = source, FilesVisited = 17 };
            var package = Directory.CreateDirectory(Path.Combine(folder, "package")).FullName;
            var round = new BlindRoundPaths(package, Guid.NewGuid().ToString("N"));
            var other = new BlindRoundPaths(package, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(round.Evidence);
            Directory.CreateDirectory(other.Evidence);
            void Denied(string target, BlindRoundPaths? scope)
            {
                try { MainWindow.SaveManualScanReport(target, scan, scope); }
                catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { return; }
                throw new InvalidDataException("写入错误范围或覆盖旧文件");
            }
            string fresh = Path.Combine(round.Evidence, "fresh.json");
            MainWindow.SaveManualScanReport(fresh, scan, round);
            scan.FilesVisited++;
            Denied(fresh, round);
            Denied(Path.Combine(source, "bad.json"), null);
            Denied(Path.Combine(source, "bad.json"), round);
            Denied(Path.Combine(other.Evidence, "bad.json"), round);
            string ordinary = Path.Combine(folder, "ordinary.json");
            MainWindow.SaveManualScanReport(ordinary, scan, null);
            Denied(ordinary, null);
            Check(DataJson.Load<ScanResult>(fresh).FilesVisited == 17 &&
                DataJson.Load<ScanResult>(ordinary).FilesVisited == 18 &&
                !Directory.EnumerateFiles(other.Evidence).Any() && !Directory.EnumerateFiles(source).Any(), "输出边界有误");
        });
    }
}
