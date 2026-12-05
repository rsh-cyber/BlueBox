using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task022BrowseTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        var folder = Path.Combine(root, "TASK-022 窗口样例");
        Directory.CreateDirectory(folder);
        test("TASK-022 绑定项目只发布一次资源列表", () => WithWindow(folder, window =>
        {
            var search = Control<TextBox>(window, "SearchBox");
            search.Text = "先前的检索";
            var assets = Control<ListBox>(window, "AssetList");
            using var publications = new Publications(assets);
            window.DisplaySession(Project(folder, 3));
            Require(search.Text.Length == 0 && assets.Items.Count == 1 && publications.Count == 1,
                $"打开窗口绑定了 {publications.Count} 次资源列表。");
        }));
        test("TASK-022 同一条台词切换原文与汉化时刷新详情", () => WithWindow(folder, window =>
        {
            var project = Project(folder, 3);
            window.DisplaySession(project);
            Click(window, "StoryFilterButton");
            var story = Control<ListBox>(window, "StoryList");
            var text = Control<TextBox>(window, "TextPreview");
            var row = project.Lines[1];
            story.SelectedItem = row;
            Require(text.Text == row.Original, "原文选中状态不正确。");
            Click(window, "PatchFilterButton");
            Require(ReferenceEquals(story.SelectedItem, row) && text.Visibility == Visibility.Visible &&
                text.Text.Contains("汉化　说话人\n译文 000001", StringComparison.Ordinal) && text.Text.Contains(row.Original, StringComparison.Ordinal),
                "切换到汉化版时同一行的双语详情未刷新。");
            Click(window, "StoryFilterButton");
            Require(ReferenceEquals(story.SelectedItem, row) && text.Visibility == Visibility.Visible && text.Text == row.Original,
                "切回文案时同一行未恢复原文详情。");
        }));
        test("TASK-022 连续输入合并为最终筛选并取消旧项目检索", () => WithWindow(folder, window =>
        {
            window.DisplaySession(Project(folder, 95));
            Click(window, "StoryFilterButton");
            var story = Control<ListBox>(window, "StoryList");
            var search = Control<TextBox>(window, "SearchBox");
            using var publications = new Publications(story);
            search.Text = "没有结果";
            search.Text = "原文 00009";
            search.Text = "原文 000094";
            Require(publications.Count == 0 && story.Items.Count == 95, "输入事件在界面线程立即重新筛选。");
            WaitFor(() => story.Items.Count == 1 && ((DialogueLine)story.Items[0]).Id == "r000094");
            Require(publications.Count == 1, "过期关键词发布了结果。");
            search.Text = "过期结果";
            Click(window, "NavLibrary");
            Require(window.CurrentSession == null && story.ItemsSource == null && Control<ListBox>(window, "AssetList").ItemsSource == null &&
                Control<Image>(window, "PreviewImage").Source == null && Control<ComboBox>(window, "BaseLayerBox").ItemsSource == null,
                "返回资源库仍持有项目或视图索引。");
            window.DisplaySession(Project(folder, 2));
            Click(window, "StoryFilterButton");
            var wait = Stopwatch.StartNew();
            WaitFor(() => wait.ElapsedMilliseconds >= 320);
            Require(story.Items.Count == 2 && story.Items.Cast<DialogueLine>().All(row => row.Id != "r000094"),
                "已取消检索覆盖了新项目。");
        }));
        test("TASK-022 十万台词与三万五千资产打开可取消并可连续筛选", () =>
        {
            var large = Path.Combine(folder, "大项目");
            Directory.CreateDirectory(large);
            var document = new ProjectDocument { Title = "高压项目", Engine = "测试引擎", SourceRoot = large, DialogueCount = 100_000, AssetCount = 35_000 };
            DataJson.Save(Path.Combine(large, "bluebox.project.json"), document);
            var assetPath = Path.Combine(large, "资源.bin");
            File.WriteAllBytes(assetPath, [1]);
            File.WriteAllLines(Path.Combine(large, "assets.jsonl"), Enumerable.Range(0, 35_000).Select(n =>
                JsonSerializer.Serialize(new AssetRecord { Id = $"a{n:D5}", Name = $"资源{n:D5}.bin", RawPath = assetPath }, DataJson.LineOptions)));
            var text = Path.Combine(large, "文本");
            Directory.CreateDirectory(text);
            File.WriteAllLines(Path.Combine(text, "台词与原语音.jsonl"), Enumerable.Range(0, 100_000).Select(n =>
                JsonSerializer.Serialize(Row(n, n % 4 == 0), DataJson.LineOptions)));
            WithWindow(folder, window =>
            {
                var first = window.OpenProjectAsync(large);
                Require(Control<Button>(window, "OpenCancelButton").Visibility == Visibility.Visible, "打开项目时没有可见的取消入口。");
                Click(window, "OpenCancelButton");
                Complete(first);
                Require(window.CanStartAction && window.CurrentSession == null && window.CurrentPage == WorkspacePage.Library,
                    "已取消的打开仍发布了大项目。");
                Complete(window.OpenProjectAsync(large));
                var story = Control<ListBox>(window, "StoryList");
                var assets = Control<ListBox>(window, "AssetList");
                Require(window.CurrentSession != null && assets.Items.Count == 35_000, "没有载入全部资产。");
                Click(window, "StoryFilterButton");
                Require(story.Items.Count == 100_000, "没有载入全部台词。");
                var search = Control<TextBox>(window, "SearchBox");
                foreach (var target in new[] {5, 74564, 99990})
                {
                    for (int n = 0; n < 20; n++) search.Text = "未命中" + n;
                    search.Text = $"原文 {target:D6}";
                    WaitFor(() => story.Items.Count == 1 && ((DialogueLine)story.Items[0]).Id == $"r{target:D6}");
                }
                Click(window, "NavLibrary");
                Require(window.CurrentSession == null && story.ItemsSource == null && assets.ItemsSource == null,
                    "大项目浏览引用在离开后仍保留。");
            });
        });
        test("TASK-022 大型资源列表和图层下拉启用回收虚拟化", () => WithWindow(folder, window =>
        {
            foreach (string name in new[] {"AssetList", "StoryList", "VideoList", "BaseLayerBox", "OverlayLayerBox"})
            {
                var list = Control<ItemsControl>(window, name);
                Require(VirtualizingPanel.GetIsVirtualizing(list) && VirtualizingPanel.GetVirtualizationMode(list) == VirtualizationMode.Recycling &&
                    VirtualizingPanel.GetScrollUnit(list) == ScrollUnit.Item && ScrollViewer.GetIsDeferredScrollingEnabled(list),
                    name + " 没有使用逐项回收或延迟滚动。");
                if (list is ComboBox)
                    Require(list.ItemsPanel.LoadContent() is VirtualizingStackPanel, name + " 的下拉面板没有虚拟化。");
            }
        }));
        test("TASK-022 从结果页换项目时失败或取消返回资源库，只有最新打开结果可见", () => WithWindow(folder, window =>
        {
            var latest = Path.Combine(folder, "最新项目");
            Directory.CreateDirectory(latest);
            DataJson.Save(Path.Combine(latest, "bluebox.project.json"), new ProjectDocument { Title = "新项目", SourceRoot = latest });
            var previous = Project(folder, 3);
            window.DisplaySession(previous);
            var missing = Path.Combine(folder, "不存在的项目");
            Complete(window.OpenProjectAsync(missing));
            Require(window.CurrentPage == WorkspacePage.Library && window.CurrentSession == null &&
                Control<TextBlock>(window, "ProjectTitle").Text.Length == 0, "打开失败后显示了空白旧结果页。");
            window.DisplaySession(previous);
            var canceled = window.OpenProjectAsync(latest);
            Click(window, "OpenCancelButton");
            Complete(canceled);
            Require(window.CurrentPage == WorkspacePage.Library && window.CurrentSession == null, "取消换项目后停留在旧结果页。");
            var superseded = window.OpenProjectAsync(missing);
            var opened = window.OpenProjectAsync(latest);
            Complete(Task.WhenAll(superseded, opened));
            Require(window.CurrentPage == WorkspacePage.Results && window.CurrentSession?.Root == latest && window.CanStartAction,
                "过期打开请求覆盖了最新项目或按钮状态。");
        }));
        test("TASK-022 忙碌操作禁用结果选择，结束后预览跟随当前行", () => WithWindow(folder, window =>
        {
            var project = Project(folder, 2);
            window.DisplaySession(project);
            Click(window, "StoryFilterButton");
            var story = Control<ListBox>(window, "StoryList");
            var preview = Control<TextBox>(window, "TextPreview");
            story.SelectedIndex = 0;
            var busy = typeof(MainWindow).GetMethod("Busy", BindingFlags.Instance | BindingFlags.NonPublic)!;
            busy.Invoke(window, [true]);
            Require(!story.IsEnabled && !Control<ComboBox>(window, "VoiceBox").IsEnabled, "写入任务期间仍可更换试听目标。");
            story.SelectedIndex = 1;
            busy.Invoke(window, [false]);
            Require(story.IsEnabled && preview.Text == project.Lines[1].Original,
                "恢复操作后仍显示上一条预览。");
        }));
        test("TASK-022 选中后等长篡改的语音点击试听仍被拒绝", () => WithWindow(folder, window =>
        {
            var project = Project(folder, 1);
            var wave = Path.Combine(folder, "voice.wav");
            using (var writer = new BinaryWriter(File.Create(wave)))
            {
                writer.Write("RIFF"u8); writer.Write(1636); writer.Write("WAVEfmt "u8); writer.Write(16);
                writer.Write((short)1); writer.Write((short)1); writer.Write(8000); writer.Write(16000);
                writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8); writer.Write(1600); writer.Write(new byte[1600]);
            }
            var data = File.ReadAllBytes(wave);
            project.Assets.Add(new() { Id = "voice", Name = "voice.wav", Kind = "audio", Category = "语音", RawPath = wave,
                PreviewPath = wave, DecodedSize = data.Length, Sha256 = Convert.ToHexString(SHA256.HashData(data)) });
            project.Lines[0].VoicePaths.Add(wave);
            project.Lines[0].VoiceCall = new("test.bsc", "BGI PCM", "voice.wav");
            window.DisplaySession(project);
            Click(window, "StoryFilterButton");
            Control<ListBox>(window, "StoryList").SelectedItem = project.Lines[0];
            var status = Control<TextBlock>(window, "AudioStatus");
            WaitFor(() => status.Text.Contains("核验通过", StringComparison.Ordinal));
            Require(project.Lines[0].VoiceLabel.Contains("已核验", StringComparison.Ordinal), "验证成功没有更新相应行的显示。");
            var timestamp = File.GetLastWriteTimeUtc(wave);
            data[^1] = 0x40;
            File.WriteAllBytes(wave, data);
            File.SetLastWriteTimeUtc(wave, timestamp);
            Click(window, "PlayButton");
            WaitFor(() => status.Text.Contains("未通过核验", StringComparison.Ordinal));
            Require(!status.Text.Contains("正在播放", StringComparison.Ordinal) &&
                project.Lines[0].VoiceLabel.Contains("未通过核验", StringComparison.Ordinal), "已篡改语音还可以播放或未标记相应行。");
        }));
    }

    private static ProjectSession Project(string folder, int count) => new()
    {
        Root = folder,
        Document = new() { Title = "交互样例", Engine = "测试引擎", SourceRoot = folder },
        Assets = [new() { Id = "index", Name = "读取索引", RawPath = Path.Combine(folder, "索引.dat") }],
        Lines = Enumerable.Range(0, count).Select(n => Row(n, true)).ToList(),
    };

    private static DialogueLine Row(int n, bool translated) => new()
    {
        Id = $"r{n:D6}", ScriptOffset = n, Original = $"原文 {n:D6}", Speaker = "说话人", SourceScript = "scene.ss",
        PatchReadings = translated ? [new($"译文 {n:D6}", "说话人", "scene.chs", "slot", n + 1, "定向对照")] : null,
    };

    private static void WithWindow(string root, Action<MainWindow> action)
    {
        var window = new MainWindow(true, Path.Combine(root, "test-settings.json"));
        try { action(window); }
        finally { window.Close(); }
    }

    private static T Control<T>(MainWindow window, string name) where T : FrameworkElement => (T)window.FindName(name);
    private static void Click(MainWindow window, string name) => Control<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Require(bool test, string message) { if (!test) throw new InvalidOperationException(message); }

    internal static void WaitFor(Func<bool> condition, int milliseconds = 6000)
    {
        if (condition()) return;
        var watch = Stopwatch.StartNew();
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (condition() || watch.ElapsedMilliseconds >= milliseconds) frame.Continue = false; };
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Require(condition(), "等待窗口交互结果超时。");
    }

    private static void Complete(Task task)
    {
        WaitFor(() => task.IsCompleted, 45_000);
        task.GetAwaiter().GetResult();
    }

    private sealed class Publications : IDisposable
    {
        private static readonly DependencyPropertyDescriptor Descriptor =
            DependencyPropertyDescriptor.FromProperty(ItemsControl.ItemsSourceProperty, typeof(ListBox));
        private readonly ListBox list;
        internal int Count { get; private set; }

        internal Publications(ListBox list)
        {
            this.list = list;
            Descriptor.AddValueChanged(list, Changed);
        }

        private void Changed(object? sender, EventArgs e) => Count++;
        public void Dispose() => Descriptor.RemoveValueChanged(list, Changed);
    }
}
