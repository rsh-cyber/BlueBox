using System.IO;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task034RecheckTests
{
    internal static void Run(string root, Action<string, Action> test, Action<MainWindow> untilIdle)
    {
        test("TASK-034 重整过的旧原生项目复查同一 XP3 并补齐场景和整理", () =>
        {
            string work = Path.Combine(root, "task034-native-recheck");
            var (source, output, original) = Partial(work);
            var organizer = new AgentCommands(work);
            Require(organizer.Organize(output).ExitCode is 0 or 2, "旧项目未完成重整。");
            var previous = ProjectRepository.Open(output);
            Require(previous.Document.CoExtraction == null && previous.Assets.Count == 1 && previous.Lines.Count == 0,
                "仅重整的项目应仍为原生部分提取项目。");
            var window = new MainWindow(true, Path.Combine(work, "settings.json"));
            try
            {
                window.DisplaySession(previous);
                var button = (Button)window.FindName("RecheckButton");
                Require(button.Visibility == Visibility.Visible && button.IsEnabled, "仅重整的原生项目未开放复查。");
                bool confirmed = false;
                window.ConfirmLegacyRecheck = () => confirmed = true;
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var menu = button.ContextMenu!;
                Require(menu.IsOpen, "复查菜单未打开。");
                var resume = menu.Items.OfType<MenuItem>().Single(item => item.Tag as string == "resume");
                menu.IsOpen = false;
                resume.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                untilIdle(window);
                Require(confirmed, "旧项目未确认即开始补提。");
                var completed = ProjectRepository.Open(output);
                var coverage = completed.Document.PackageCoverage.Single();
                Require(completed.Document.ProjectId == previous.Document.ProjectId && window.CurrentSession?.Root == output,
                    "没有在同一个项目刷新结果。");
                Require(coverage is { DirectoryEntries: 2, Exported: 2, Unexported: 0 } && completed.Assets.Count == 2,
                    "旧项目记录过的封包未补出剩余条目。");
                var kept = completed.Assets.Single(asset => asset.Id == original.Id);
                Require(kept.Sha256 == original.Sha256 && SafeFiles.HashFile(kept.RawPath) == original.Sha256,
                    "此前导出的原始文件发生改写。");
                Require(completed.Lines.Any(line => line.SourceScript.EndsWith("/chapter.scn", StringComparison.Ordinal) &&
                    line.IsStoryText && line.Speaker == "Narrator A") && completed.Document.KagTextRevision == ProjectTextService.KagRevision,
                    "补提后没有刷新 PSB 正文与说话人。");
                Require(File.Exists(Path.Combine(output, ProjectOrganizer.Folder, "整理报告.json")) &&
                    completed.Document.SourceFingerprints.Values.Contains(SafeFiles.HashFile(Path.Combine(source, "data.xp3"))),
                    "没有完成整理更新或没有核验旧源指纹。");
            }
            finally { window.Close(); }
        });

        test("TASK-034 WPF 与原生入口同时拒绝覆盖已入库和已补丁项目", () =>
        {
            string work = Path.Combine(root, "task034-recheck-guard");
            var (source, output, _) = Partial(work);
            var game = new GameScanner().Scan(source).Candidates.Single(candidate => candidate.EngineId == "kirikiri");
            string patch = Path.Combine(work, "patch");
            Directory.CreateDirectory(patch);
            File.WriteAllText(Path.Combine(patch, "note.txt"), "Added by the external patch.");
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new { schemaVersion = 1, addAssets = new[] { new { path = "note.txt" } } });
            var commands = new AgentCommands(work);
            Require(commands.Patch(output, patch).ExitCode is 0 or 2, "构造 AI 补丁写入失败。");
            var patched = ProjectRepository.Open(output);
            Require(patched.Document.CoExtraction?.Patches.Count == 1, "补丁历史没有落盘。");
            string imported = Path.Combine(work, "ingest");
            Require(commands.Ingest(patch, imported, sourceRoot: source).ExitCode is 0 or 2, "构造 AI 入库失败。");
            var ingested = ProjectRepository.Open(imported);
            var window = new MainWindow(true, Path.Combine(work, "settings.json"));
            try
            {
                foreach (var project in new[] { patched, ingested })
                {
                    window.DisplaySession(project);
                    var button = (Button)window.FindName("RecheckButton");
                    Require(button.Visibility == Visibility.Collapsed && !button.IsEnabled,
                        "界面仍允许点击不会执行的复查按钮。");
                    string hash = SafeFiles.HashFile(project.ProjectFile);
                    ExpectIo(() => new ExtractionService().Extract(game, project.Root));
                    Require(hash == SafeFiles.HashFile(project.ProjectFile), "受保护项目清单被原生提取改写。");
                }
            }
            finally { window.Close(); }
        });

        test("TASK-034 原生续跑拒绝与源目录重叠的输出及只读导入项目", () =>
        {
            string work = Path.Combine(root, "task034-native-overlap");
            string source = Path.Combine(work, "project", "资源");
            string output = Path.GetDirectoryName(source)!;
            Directory.CreateDirectory(source);
            var game = new GameCandidate { Root = source, Title = "Source", Engine = "Kirikiri / XP3", EngineId = "kirikiri", CanExtract = true };
            var manifest = new ProjectDocument { SourceRoot = source, Engine = game.Engine };
            string index = Path.Combine(output, "bluebox.project.json");
            DataJson.Save(index, manifest);
            string hash = SafeFiles.HashFile(index);
            ExpectIo(() => new ExtractionService().Extract(game, output));
            Require(hash == SafeFiles.HashFile(index) && !Directory.Exists(Path.Combine(output, "诊断")),
                "重叠目录未在写入前被拒绝。");

            output = Path.Combine(work, "imported");
            Directory.CreateDirectory(output);
            index = Path.Combine(output, "bluebox.project.json");
            manifest.Imported = true;
            DataJson.Save(index, manifest);
            hash = SafeFiles.HashFile(index);
            ExpectIo(() => new ExtractionService().Extract(game, output));
            Require(hash == SafeFiles.HashFile(index) && !Directory.Exists(Path.Combine(output, "诊断")),
                "只读导入项目未在写入前被拒绝。");
        });
    }

    private static (string Source, string Output, AssetRecord Original) Partial(string work)
    {
        string source = Path.Combine(work, "game");
        string output = Path.Combine(work, "project");
        Directory.CreateDirectory(source);
        const string package = "data.xp3";
        string archive = Path.Combine(source, package);
        byte[] note = "The original project exported this member."u8.ToArray();
        byte[] psb = Task033AtriMediaTests.SceneFixture();
        Xp3MappedTests.WriteMappedPackage(archive, ("guide.txt", note, note), ("chapter.scn", psb, psb));
        string originalPath = SafeFiles.Child(output, "资源/data.xp3/guide.txt");
        var asset = new AssetRecord
        {
            Id = "data.xp3/guide.txt", Name = "guide.txt", Package = package, RawPath = originalPath,
            Sha256 = SafeFiles.WriteNew(originalPath, note), DecodedSize = note.Length, StoredSize = note.Length
        };
        var project = new ProjectSession { Root = output, Document = new()
        {
            Title = "Previous extraction", Engine = "Kirikiri / XP3", SourceRoot = source + Path.DirectorySeparatorChar,
            Status = "部分提取，主体封包仍有资源未导出", KagTextRevision = 7,
            PackageCoverage = [new() { Source = package, Format = "XP3", DirectoryReadable = true, DirectoryEntries = 2, Exported = 1 }],
            SourceFingerprints = new() { [archive] = SafeFiles.HashFile(archive) }
        }};
        project.Assets.Add(asset);
        DataJson.Save(project.ProjectFile, project.Document);
        ProjectRepository.WriteAssetIndex(project);
        return (source, output, asset);
    }

    private static void ExpectIo(Action action)
    {
        try { action(); }
        catch (IOException) { return; }
        throw new Exception("期望在原生提取前拒绝此项目。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
