using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task026UiAudit
{
    internal static void RunTests(string root, Action<string, Action> test)
    {
        test("WPF 动态立绘快捷筛选只在模型项目显示并预览模型与纹理", () =>
        {
            string folder = Path.Combine(root, "task026-browse");
            Directory.CreateDirectory(folder);
            string modelPath = Path.Combine(folder, "rig.moc3");
            File.WriteAllText(modelPath, "model fixture");
            string atlasPath = Path.Combine(folder, "atlas.png");
            File.WriteAllBytes(atlasPath, Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLttAAAAABJRU5ErkJggg=="));
            var model = new AssetRecord
            {
                Id = "rig", Name = "rig.moc3", RawPath = modelPath,
                DynamicPortraits = [new("rig", "rig", "model", "rig.moc3", "MOC3 + FileReferences",
                    new("Live2D Cubism 5.0", 5, 1, 3, 2, ["rig.moc3", "atlas.png"]))]
            };
            var atlas = new AssetRecord
            {
                Id = "atlas", Name = "atlas.png", RawPath = atlasPath, PreviewPath = atlasPath, Kind = "image", Category = "立绘",
                DynamicPortraits = [new("rig", "rig", "texture", "atlas.png", "FileReferences.Textures")]
            };
            var ordinary = new AssetRecord { Id = "ordinary", Name = "other.png", Kind = "image", Category = "立绘" };
            var project = new ProjectSession { Root = folder, Assets = [model, atlas, ordinary] };
            var window = new MainWindow(true, Path.Combine(folder, "settings.json"));
            try
            {
                window.DisplaySession(project);
                VerifyModels(window, minimumModels: 1);
                var picker = Control<ComboBox>(window, "CategoryPicker");
                picker.SelectedItem = "立绘";
                var assets = Control<ListBox>(window, "AssetList");
                Check(assets.Items.Count == 1 && assets.Items.Contains(ordinary), "纹理隔离");
                window.DisplaySession(new() { Root = folder, Assets = [ordinary] });
                Check(Control<Button>(window, "DynamicPortraitFilterButton").Visibility == Visibility.Collapsed &&
                    !picker.Items.Contains(DynamicPortraitModels.Category), "无模型项目隐藏快捷筛选");
            }
            finally { window.Close(); }
        });
    }

    internal static int Run(string projectPath, string settingsPath, string reportPath)
    {
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
        var window = new MainWindow(true, settingsPath);
        var checks = new List<string>();
        string error = "", played = "";
        int models = 0, voicedLines = 0, speakerCount = 0;
        double openMs = 0, playbackMs = 0;
        try
        {
            window.Show();
            var elapsed = Stopwatch.StartNew();
            var open = window.OpenProjectAsync(projectPath);
            Task022BrowseTests.WaitFor(() => open.IsCompleted, 120_000);
            open.GetAwaiter().GetResult();
            openMs = elapsed.Elapsed.TotalMilliseconds;
            var project = window.CurrentSession ?? throw new InvalidDataException("项目未能打开。");
            Require(window.CurrentPage == WorkspacePage.Results && project.Document.Engine == "Kirikiri / XP3", "真实项目重开");
            models = VerifyModels(window, minimumModels: 34);
            checks.AddRange(["模型类别", "快捷筛选", "模型摘要与证据", "纹理预览"]);

            var speakers = Control<ComboBox>(window, "SpeakerPicker");
            var story = Control<ListBox>(window, "StoryList");
            var state = Control<TextBlock>(window, "AudioStatus");
            voicedLines = project.Lines.Count(line => line.IsStoryText && !line.PatchOnly && line.VoicePaths.Count > 0);
            var selected = project.Lines.First(line => line.IsStoryText && !line.PatchOnly && line.Speaker.Length > 0 && line.VoicePaths.Count > 0 &&
                line.VoiceEvidence is { Length: > 0 });
            Click(window, "StoryFilterButton");
            speakerCount = speakers.Items.Count - 1;
            Require(speakers.Items.Contains(selected.DisplaySpeaker), "说话人选项");
            speakers.SelectedItem = selected.DisplaySpeaker;
            Require(story.Items.Contains(selected) && story.Items.Cast<DialogueLine>().All(line => line.DisplaySpeaker == selected.DisplaySpeaker), "说话人筛选");
            story.SelectedItem = selected;
            Require(Control<TextBlock>(window, "PreviewMeta").Text.Contains(selected.VoiceEvidence!, StringComparison.Ordinal), "逐句语音证据");
            Task022BrowseTests.WaitFor(() => state.Text.StartsWith("音轨核验通过", StringComparison.Ordinal), 30_000);
            elapsed.Restart();
            Click(window, "PlayButton");
            Task022BrowseTests.WaitFor(() => state.Text.StartsWith("正在播放", StringComparison.Ordinal) ||
                state.Text.StartsWith("无法内置试听", StringComparison.Ordinal) || state.Text.StartsWith("音轨未通过", StringComparison.Ordinal), 30_000);
            playbackMs = elapsed.Elapsed.TotalMilliseconds;
            played = state.Text;
            Require(played.StartsWith("正在播放", StringComparison.Ordinal), "逐句语音试听");
            Click(window, "StopButton");
            Require(state.Text == "已停止。", "停止播放");
            Click(window, "NavLibrary");
            Require(window.CurrentSession == null && Control<Button>(window, "DynamicPortraitFilterButton").Visibility == Visibility.Collapsed,
                "返回资源库隐藏按钮并释放当前项目");
        }
        catch (Exception ex) { error = ex.ToString(); }
        finally { window.Close(); }

        var tested = new[] { typeof(MainWindow).Assembly.Location, typeof(GameScanner).Assembly.Location }
            .ToDictionary(path => Path.GetFileName(path), SafeFiles.HashFile);
        DataJson.Save(reportPath, new { checks, error, openMs, models, voicedLines, speakerCount, playbackMs, played, tested });
        return error.Length == 0 ? 0 : 1;

        void Require(bool condition, string name)
        {
            Check(condition, name);
            checks.Add(name);
        }
    }

    private static int VerifyModels(MainWindow window, int minimumModels)
    {
        var list = Control<ListBox>(window, "AssetList");
        var picker = Control<ComboBox>(window, "CategoryPicker");
        Check(picker.Items.Contains(DynamicPortraitModels.Category), "下拉类别");
        picker.SelectedItem = DynamicPortraitModels.Category;
        var grouped = list.Items.Cast<AssetRecord>().ToArray();
        Check(grouped.Length > 0 && grouped.All(asset => asset.BrowseCategory == DynamicPortraitModels.Category), "下拉筛选");
        Check(Control<Button>(window, "DynamicPortraitFilterButton").Visibility == Visibility.Visible, "模型快捷筛选显示");
        Click(window, "DynamicPortraitFilterButton");
        Check(list.Items.Cast<AssetRecord>().SequenceEqual(grouped), "快捷筛选与下拉结果一致");
        int count = grouped.Count(asset => asset.DynamicPortraits?.Any(member => member.Summary != null) == true);
        Check(count >= minimumModels, "模型主条目数");
        var entry = grouped.First(asset => asset.DynamicPortraits?.Any(member => member.Summary is { TextureCount: > 0 }) == true);
        var member = entry.DynamicPortraits!.First(x => x.Summary is { TextureCount: > 0 });
        list.SelectedItem = entry;
        var text = Control<TextBox>(window, "TextPreview");
        Check(text.Visibility == Visibility.Visible && text.Text.Contains(member.Summary!.Format, StringComparison.Ordinal) &&
            member.Summary.Files.All(file => text.Text.Contains(file, StringComparison.Ordinal)) &&
            Control<TextBlock>(window, "PreviewMeta").Text.Contains(member.Evidence, StringComparison.Ordinal), "模型摘要与分类证据");
        var atlas = grouped.First(asset => asset.IsImage && asset.DynamicPortraits?.Any(x => x.ModelId == member.ModelId) == true);
        list.SelectedItem = atlas;
        Check(Control<Image>(window, "PreviewImage").Source != null && text.Visibility == Visibility.Collapsed, "纹理图集预览");
        return count;
    }

    private static T Control<T>(MainWindow window, string name) where T : FrameworkElement => (T)window.FindName(name);

    private static void Click(MainWindow window, string name) =>
        Control<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidDataException("WPF " + name + "失败。");
    }
}
