using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Core.Workflows;
using BlueBox.Desktop;

internal static class Task048CompositionTests
{
    private static readonly string[] Indexes = ["assets.jsonl", "文本/台词与原语音.jsonl", "分类索引.json"];
    private static readonly byte[] Png = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [21, 52, 83, 255] });

    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        string work = Path.Combine(root, "task048-composition", Guid.NewGuid().ToString("N"));

        test("TASK-048 桌面双层保存和重新生成保留 CLI 补丁、项目修订和原索引", () =>
        {
            string home = Path.Combine(work, "desktop");
            var displayed = MakeProject(Path.Combine(home, "project"));
            using var window = new TestWindow(home, displayed);
            PrepareDualSave(window.Window);

            var patch = ApplyPatch(home, displayed, "extra.png");
            var patched = ProjectRepository.Open(displayed.Root);
            var committedIndexes = CaptureIndexes(displayed.Root);
            var manifest = DataJson.Load<ProjectDocument>(displayed.ProjectFile);
            pump(window.Window.SaveProjectCompositionAsync());
            var saved = DataJson.Load<ProjectDocument>(displayed.ProjectFile);
            Require(saved.CompositionRecipes is [{ Method: "alpha" }] && saved.CompositionOutputs.Count == 1,
                "双层保存没有提交配方和 PNG 输出。");
            RequirePatchedState(displayed.Root, patch, manifest, committedIndexes);

            var pair = patched.Assets.Take(2).ToArray();
            var recipe = ProjectCompositionService.CreateRecipe(patched, pair[0], pair[1], 1, 0, "另一进程新增配方");
            saved.CompositionRecipes.Add(recipe);
            DataJson.Save(displayed.ProjectFile, saved);
            File.Delete(saved.CompositionOutputs.Single().Path);
            var regeneration = window.Window.GenerateProjectCompositionsAsync();
            pump(regeneration);
            Require(regeneration.Result.Generated == 2 && regeneration.Result.Failed == 0 &&
                DataJson.Load<ProjectDocument>(displayed.ProjectFile).CompositionOutputs.Any(output => output.RecipeId == recipe.Id),
                "重新生成未读取最新的磁盘配方或未重建缺失的 PNG。");
            RequirePatchedState(displayed.Root, patch, manifest, committedIndexes);
        });

        test("TASK-048 多层保存持有项目锁并与真实 CLI 补丁保留双方提交", () =>
        {
            string home = Path.Combine(work, "writer-lock");
            var project = MakeProject(Path.Combine(home, "project"));
            var recipe = CreateMulti(project);
            using var renderStarted = new ManualResetEventSlim(false);
            using var allowRender = new ManualResetEventSlim(false);
            var saving = Task.Run(() => ProjectCompositionService.SaveMultiRecipe(project, recipe, (_, token) =>
            {
                renderStarted.Set();
                if (!allowRender.Wait(TimeSpan.FromSeconds(20), token))
                    throw new TimeoutException("等待测试释放立绘渲染超时。");
                return Png;
            }));
            Task<string>? applying = null;
            bool gateHeld = false;
            try
            {
                Require(renderStarted.Wait(TimeSpan.FromSeconds(15)), "立绘保存未进入渲染。");
                applying = Task.Run(() => ApplyPatch(home, project, "concurrent.png"));
                using var wait = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                try { using var lease = ProjectMutationGate.Enter(project.Root, wait.Token); }
                catch (OperationCanceledException) when (wait.IsCancellationRequested) { gateHeld = true; }
            }
            finally { allowRender.Set(); }

            var output = saving.GetAwaiter().GetResult();
            string patch = applying!.GetAwaiter().GetResult();
            var current = ProjectRepository.Open(project.Root);
            Require(gateHeld, "多层渲染期间可以从另一线程获取项目写入锁。");
            Require(current.Document.CoExtraction?.Patches.Single().SnapshotId == patch &&
                current.Assets.Any(asset => asset.Name == "concurrent.png") &&
                current.Document.CompositionOutputs.Single().RecipeId == recipe.Id && File.Exists(output.Path),
                "并发 CLI 补丁或立绘输出未保留。");
        });

        test("TASK-048 多层保存以最新资源索引核验图层，拒绝过期配方", () =>
        {
            var displayed = MakeProject(Path.Combine(work, "changed-layer"));
            var recipe = CreateMulti(displayed);
            var current = ProjectRepository.Open(displayed.Root);
            var changed = current.Assets[0];
            changed.PreviewPath = Path.Combine(current.Root, "replacement.png");
            File.WriteAllBytes(changed.PreviewPath, PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [1, 2, 3, 255] }));
            ProjectRepository.WriteAssetIndex(current);
            string before = SafeFiles.HashFile(displayed.ProjectFile);

            try
            {
                ProjectCompositionService.SaveMultiRecipe(displayed, recipe, (_, _) => Png);
                throw new InvalidOperationException("保存接受了已经替换的项目图层。");
            }
            catch (IOException error) when (error.Message.Contains("图层已变化", StringComparison.Ordinal)) { }
            Require(SafeFiles.HashFile(displayed.ProjectFile) == before &&
                !Directory.Exists(Path.Combine(displayed.Root, "合成立绘")), "拒绝时仍写入了清单或输出。");
        });

        test("TASK-048 回滚移除资产索引后，桌面拒绝使用已取消登记的缓存图层", () =>
        {
            string home = Path.Combine(work, "rolled-back-layers");
            var empty = MakeProject(Path.Combine(home, "project"));
            string index = Path.Combine(empty.Root, "assets.jsonl");
            File.Delete(index);
            empty.Assets.Clear();
            empty.Document.AssetCount = 0;
            DataJson.Save(empty.ProjectFile, empty.Document);
            _ = ApplyPatch(home, empty, "patched-base.png", "patched-face.png");
            var displayed = ProjectRepository.Open(empty.Root);
            using var window = new TestWindow(home, displayed);
            ((CheckBox)window.Window.FindName("ShowAllLayersBox")).IsChecked = true;
            PrepareDualSave(window.Window);
            var imagePaths = displayed.Assets.SelectMany(asset => new[] { asset.RawPath, asset.PreviewPath }).Distinct().ToArray();
            Require(imagePaths.Length >= 2 && imagePaths.All(File.Exists), "补丁未安装两个可保存的立绘图层。");
            var edited = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [1, 2, 3, 255] });
            foreach (string path in imagePaths) File.WriteAllBytes(path, edited);
            var rollback = Task029CliTests.Invoke("rollback", displayed.Root, "--quiet");
            Require(rollback.ExitCode is 0 or 2 && !File.Exists(index) && imagePaths.All(File.Exists),
                "CLI 回滚未恢复无索引状态或未保留用户编辑的图层。");
            string before = SafeFiles.HashFile(displayed.ProjectFile);
            try
            {
                pump(window.Window.SaveProjectCompositionAsync());
                throw new InvalidOperationException("保存接受了已取消登记的缓存图层。");
            }
            catch (InvalidDataException error) when (error.Message.Contains("资源索引", StringComparison.Ordinal)) { }
            Require(SafeFiles.HashFile(displayed.ProjectFile) == before &&
                !Directory.Exists(Path.Combine(displayed.Root, "合成立绘")), "索引已撤销，仍写入了清单或输出。");
        });

        test("TASK-048 文案另存拒绝核心索引、受管目录和最新登记资源，允许覆盖外部文件", () =>
        {
            string home = Path.Combine(work, "text-export");
            var displayed = MakeProject(Path.Combine(home, "project"));
            using var window = new TestWindow(home, displayed);
            var current = ProjectRepository.Open(displayed.Root);
            string newRaw = Put(current.Root, "media/newly-indexed.bin", "原文件");
            string newPreview = Put(current.Root, "media/newly-indexed.png", "预览");
            string newVideo = Put(current.Root, "media/newly-indexed.mp4", "视频");
            current.Assets.Add(new() { Id = "new", RawPath = newRaw, PreviewPath = newPreview, VideoMp4 = "media/newly-indexed.mp4" });
            ProjectRepository.WriteAssetIndex(current);
            string report = Put(current.Root, "诊断/report.txt", "诊断");
            string summary = Put(current.Root, "整理结果/organized.txt", "整理");
            string category = Put(current.Root, "分类索引.json", "分类");
            string[] protectedPaths = [current.ProjectFile, Path.Combine(current.Root, "assets.jsonl"),
                Path.Combine(current.Root, "文本/台词与原语音.jsonl"), category, report, summary, newRaw, newPreview, newVideo];
            var before = protectedPaths.ToDictionary(path => path, SafeFiles.HashFile);
            foreach (string path in protectedPaths)
                pump(window.Window.ExportProjectTextAsync(displayed, path, Encoding.UTF8, "导出成功", _ => ["导出"]));

            Require(before.All(file => SafeFiles.HashFile(file.Key) == file.Value), "文案另存覆盖了项目托管文件。");
            string external = Put(home, "export.txt", "可覆盖");
            pump(window.Window.ExportProjectTextAsync(displayed, external, Encoding.UTF8, "导出成功", _ => ["导出"]));
            Require(File.ReadAllText(external).TrimEnd() == "导出", "无法覆盖项目外的普通文案文件。");
        });

        test("TASK-048 MP4 另存拒绝覆盖其他视频的派生 MP4、资源预览和整理结果", () =>
        {
            string home = Path.Combine(work, "video-export");
            var project = MakeProject(Path.Combine(home, "project"));
            string source = AddVideo(project);
            var other = new AssetRecord { Id = "other", Name = "other.avi", Kind = "video",
                RawPath = Put(project.Root, "other.avi", "其他原视频"),
                PreviewPath = Put(project.Root, "preview.mp4", "其他预览"), VideoMp4 = "other.mp4" };
            string otherMp4 = Put(project.Root, other.VideoMp4, "其他 MP4");
            project.Assets.Add(other);
            ProjectRepository.WriteAssetIndex(project);
            using var window = new TestWindow(home, project);
            var videos = ShowVideos(window.Window);
            videos.SelectedItem = project.Assets.Single(asset => asset.RawPath == source);
            string organized = Put(project.Root, "整理结果/other.mp4", "整理视频");
            foreach (string path in new[] { otherMp4, other.PreviewPath, organized })
            {
                string before = SafeFiles.HashFile(path);
                Throws<IOException>(() => pump(window.Window.ExportSelectedVideoAsync(path)));
                Require(SafeFiles.HashFile(path) == before, "视频另存覆盖了托管 MP4。");
            }
            string external = Put(home, "export.mp4", "可覆盖");
            pump(window.Window.ExportSelectedVideoAsync(external));
            Require(SafeFiles.HashFile(external) == SafeFiles.HashFile(source), "无法覆盖项目外的普通 MP4。");
        });

        test("TASK-048 只读导入项目的文案和 MP4 只能另存到项目外", () =>
        {
            string home = Path.Combine(work, "import-export");
            var project = MakeProject(Path.Combine(home, "imported"));
            File.Delete(project.ProjectFile);
            File.Delete(Path.Combine(project.Root, "assets.jsonl"));
            project.Document.Imported = true;
            string source = AddVideo(project);
            using var window = new TestWindow(home, project);
            ShowVideos(window.Window);
            string text = Path.Combine(project.Root, "new.txt");
            string video = Path.Combine(project.Root, "new.mp4");
            pump(window.Window.ExportProjectTextAsync(project, text, Encoding.UTF8, "导出成功", _ => ["导出"]));
            Throws<InvalidOperationException>(() => pump(window.Window.ExportSelectedVideoAsync(video)));
            Require(!File.Exists(text) && !File.Exists(video), "另存操作向只读目录写入了新文件。");

            text = Path.Combine(home, "new.txt");
            video = Path.Combine(home, "new.mp4");
            pump(window.Window.ExportProjectTextAsync(project, text, Encoding.UTF8, "导出成功", _ => ["导出"]));
            pump(window.Window.ExportSelectedVideoAsync(video));
            Require(File.Exists(text) && SafeFiles.HashFile(video) == SafeFiles.HashFile(source), "只读项目的外部导出不可用。");
        });
    }

    private static ProjectSession MakeProject(string root)
    {
        Directory.CreateDirectory(root);
        var project = new ProjectSession { Root = root, Document = new() { Title = "立绘回归" } };
        foreach (string id in new[] { "base", "face" })
        {
            string path = Path.Combine(root, id + ".png");
            File.WriteAllBytes(path, Png);
            project.Assets.Add(new() { Id = id, Name = id + ".png", Kind = "image", Category = "立绘", RawPath = path, PreviewPath = path,
                DecodedSize = Png.Length, Sha256 = SafeFiles.HashFile(path) });
        }
        var line = new DialogueLine { Id = "line-1", Kind = "narration", Original = "原句" };
        project.Lines.Add(line);
        string dialogue = Put(root, Indexes[1], JsonSerializer.Serialize(line, DataJson.LineOptions) + "\n");
        project.Document.DialogueHash = SafeFiles.HashFile(dialogue);
        project.Document.AssetCount = project.Assets.Count;
        project.Document.DialogueCount = project.Lines.Count;
        ProjectRepository.WriteAssetIndex(project);
        DataJson.Save(project.ProjectFile, project.Document);
        return project;
    }

    private static void PrepareDualSave(MainWindow window)
    {
        ((ComboBox)window.FindName("BaseLayerBox")).SelectedIndex = 0;
        ((ComboBox)window.FindName("OverlayLayerBox")).SelectedIndex = 1;
        ((TextBox)window.FindName("ComposeNameBox")).Text = "桌面确认配方";
    }

    private static ListBox ShowVideos(MainWindow window)
    {
        ((Button)window.FindName("NavVideos")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return (ListBox)window.FindName("VideoList");
    }

    private static string AddVideo(ProjectSession project)
    {
        string source = Put(project.Root, "source.mp4", "示例 MP4 内容");
        project.Assets.Add(new() { Id = "video", Name = "source.mp4", Kind = "video", RawPath = source });
        return source;
    }

    private static CompositionRecipe CreateMulti(ProjectSession project)
    {
        var entry = project.Assets[0];
        return ProjectCompositionService.CreateMultiRecipe(project, [new("base", "基底", entry.PreviewPath, 0, 0, AssetId: entry.Id)], "多层");
    }

    private static string ApplyPatch(string home, ProjectSession project, params string[] names)
    {
        string patch = Directory.CreateDirectory(Path.Combine(home, "patch")).FullName;
        foreach (string name in names) File.WriteAllBytes(Path.Combine(patch, name), Png);
        DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new
        {
            schemaVersion = 1,
            addAssets = names.Select(name => new { path = name }).ToArray(),
            dialoguePatches = new[] { new { id = "line-1", translation = "CLI 译文", evidence = "测试依据" } }
        });
        var result = Task029CliTests.Invoke("patch", project.Root, "--patch", patch, "--quiet");
        Require(result.ExitCode is 0 or 2, "CLI patch 执行失败。" + result.Json);
        return result.Data.GetProperty("snapshotId").GetString() is { Length: 32 } id
            ? id : throw new InvalidDataException("缺少实际 CLI 补丁快照。");
    }

    private static string[] CaptureIndexes(string root) => Indexes.Select(path => SafeFiles.HashFile(Path.Combine(root, path))).ToArray();

    private static void RequirePatchedState(string root, string patch, ProjectDocument manifest, string[] committedIndexes)
    {
        var actual = ProjectRepository.Open(root);
        Require(actual.Document.CoExtraction?.Patches.Single().SnapshotId == patch &&
            actual.Document.DialogueHash == manifest.DialogueHash && actual.Document.CategoryIndexHash == manifest.CategoryIndexHash &&
            actual.Document.OrganizerRevision == manifest.OrganizerRevision && CaptureIndexes(root).SequenceEqual(committedIndexes) &&
            actual.Lines.Single().Translation == "CLI 译文" && actual.Assets.Any(asset => asset.Name == "extra.png"),
            "立绘操作覆盖了 CLI 补丁记录、修订、索引或索引指纹。");
    }

    private static string Put(string root, string relative, string content)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidDataException("缺少预期的 " + typeof(T).Name + "。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private sealed class TestWindow : IDisposable
    {
        internal MainWindow Window { get; }

        internal TestWindow(string home, ProjectSession project)
        {
            Window = new MainWindow(true, Path.Combine(home, "settings.json"));
            Window.DisplaySession(project);
        }

        public void Dispose() => Window.Close();
    }
}
