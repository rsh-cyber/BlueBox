using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task040FreeModeTests
{
    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        string work = Path.Combine(root, "task040-free-workbench", Guid.NewGuid().ToString("N"));
        test("TASK-040 WPF 无立绘分类的 Ren'Py 项目自动显示全部图像并保留分组", () =>
        {
            string home = Path.Combine(work, "unclassified");
            WriteProject(home, "Ren'Py / RPA",
                ("bundle/actor_1.png", "其他图像", -3, 6),
                ("bundle/actor_2.png", "其他图像", 1, 0),
                ("extras/cut_1.png", "其他图像", 0, 0));
            WithWorkbench(home, window =>
            {
                var source = Control<ComboBox>(window, "PortraitSetPicker");
                var showAll = Control<CheckBox>(window, "ShowAllLayersBox");
                var group = Control<ComboBox>(window, "PortraitFreeGroupPicker");
                var candidates = Control<ListBox>(window, "PortraitCandidateList");
                Wait(window, () => source.Items.Count == 1 && source.SelectedIndex == 0 && group.IsVisible &&
                    group.Items.Count == 3 && candidates.Items.Count == 3, "未自动显示并分组无立绘分类的全部素材。");
                Require(showAll.IsChecked == false &&
                    Control<TextBlock>(window, "PortraitSourceStatus").Text.Contains("已显示全部", StringComparison.Ordinal),
                    "自动回退没有保留显式开关并说明当前来源。");
                int actorGroup = Array.FindIndex(group.Items.Cast<object>().ToArray(), item =>
                    ReadProperty(item, "Name").Contains("actor", StringComparison.OrdinalIgnoreCase));
                Require(actorGroup > 0, "自由分组未保留目录和文件名前缀。");
                group.SelectedIndex = actorGroup;
                Require(candidates.Items.Count == 2, "自由分组未正确筛选当前角色。");
                var inherited = Add("actor_1");
                Require(inherited is { Left: -3, Top: 6 }, "自动回退候选未继承图像原点。");

                PortraitStackLayer Add(string name)
                {
                    candidates.SelectedItem = candidates.Items.Cast<object>().Single(item => ReadProperty(item, "Name") == name);
                    Click(window, "PortraitAddButton");
                    return Control<ListBox>(window, "PortraitStackList").Items.Cast<PortraitStackLayer>().Single();
                }
            });
        });

        test("TASK-040 WPF 自由模式继承 Siglus 图像偏移并约束超范围坐标", () =>
        {
            string home = Path.Combine(work, "offsets");
            WriteProject(home, "SiglusEngine",
                ("bundle/body.png", "立绘", 12, -21),
                ("extras/layer.png", "其他图像", int.MinValue, int.MaxValue));
            WithWorkbench(home, window =>
            {
                var candidates = Control<ListBox>(window, "PortraitCandidateList");
                Wait(window, () => candidates.Items.Count == 1, "已分类项目默认候选数量变化。");
                AddOnly();
                var stack = Control<ListBox>(window, "PortraitStackList");
                Require(stack.Items[0] is PortraitStackLayer { Left: 12, Top: -21 },
                    "自由模式把有效偏移重置为零。");
                Click(window, "PortraitClearButton");
                Control<CheckBox>(window, "ShowAllLayersBox").IsChecked = true;
                Wait(window, () => candidates.Items.Count == 2, "显式显示全部开关没有列出其他图像。");
                candidates.SelectedItem = candidates.Items.Cast<object>().Single(item => ReadProperty(item, "Name") == "layer");
                Click(window, "PortraitAddButton");
                Require(stack.Items[0] is PortraitStackLayer extreme &&
                    extreme.Left == -MultiLayerPortraitComposer.MaxOffset && extreme.Top == MultiLayerPortraitComposer.MaxOffset,
                    "原始图像偏移未安全约束到允许范围。");

                void AddOnly()
                {
                    candidates.SelectedIndex = 0;
                    Click(window, "PortraitAddButton");
                }
            });
        });

        test("TASK-040 WPF 工作台传递自由候选并在离开时关闭所拥有的批量窗口", () =>
        {
            string home = Path.Combine(work, "batch-owner");
            WriteProject(home, "YU-RIS / YPF",
                ("bundle/body_1.png", "其他图像", -6, 9),
                ("bundle/body_2.png", "其他图像", -2, 3));
            WithWorkbench(home, window =>
            {
                var launch = Control<Button>(window, "PortraitBatchButton");
                Require(launch.IsEnabled && AutomationProperties.GetAutomationId(launch) == "PortraitBatchButton",
                    "自由模式批量入口不可用或缺少识别标记。");
                Click(window, launch.Name);
                var batch = window.OwnedWindows.OfType<PortraitBatchWindow>().SingleOrDefault()
                    ?? throw new InvalidDataException("批量窗口没有绑定工作台所有者。");
                try
                {
                    var candidates = Control<ListBox>(batch, "BatchFreeCandidateList");
                    Wait(window, () => candidates.IsVisible && candidates.Items.Count == 2, "批量窗口未收到自动回退的候选。");
                    Require(((PortraitBatchCandidate)candidates.Items[0]).Layer.Left == -6 &&
                        ((PortraitBatchCandidate)candidates.Items[0]).Layer.Top == 9 &&
                        SafeFiles.Within(Control<TextBox>(batch, "BatchOutputPathBox").Text, Path.Combine(home, "合成立绘")),
                        "工作台候选偏移或原生项目默认输出位置未传递。");
                    Click(window, "NavLibrary");
                    Wait(window, () => !batch.IsVisible && !window.OwnedWindows.OfType<PortraitBatchWindow>().Any(),
                        "离开工作台后批量窗口仍在运行。");
                }
                finally
                {
                    if (batch.IsVisible) pump(batch.CancelAndCloseAsync());
                }
            });
        });

        void WithWorkbench(string home, Action<MainWindow> run)
        {
            var window = new MainWindow(true, Path.Combine(home, "portable", "Data", "settings.json"))
                { ShowActivated = false, ShowInTaskbar = false };
            try
            {
                window.Show();
                pump(window.OpenProjectAsync(home));
                Click(window, "ComposerNavButton");
                Wait(window, () => Control<FrameworkElement>(window, "ComposerView").IsVisible, "立绘工作台未打开。");
                run(window);
            }
            finally { window.Close(); }
        }
    }

    private static void WriteProject(string root, string engine, params (string Name, string Category, int X, int Y)[] layers)
    {
        Directory.CreateDirectory(root);
        var project = new ProjectSession { Root = root, Document = new() { Title = "自由图层测试", Engine = engine } };
        for (int index = 0; index < layers.Length; index++)
        {
            var layer = layers[index];
            string image = SafeFiles.Child(root, layer.Name);
            Directory.CreateDirectory(Path.GetDirectoryName(image)!);
            File.WriteAllBytes(image, PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [0, 0, 255, 255] }));
            project.Assets.Add(new()
            {
                Id = "asset-" + index, Name = layer.Name, Category = layer.Category, Kind = "image",
                RawPath = image, PreviewPath = image, MediaExtension = ".png", OffsetX = layer.X, OffsetY = layer.Y
            });
        }
        ProjectRepository.WriteAssetIndex(project);
        DataJson.Save(project.ProjectFile, project.Document);
    }

    private static T Control<T>(Window window, string name) where T : FrameworkElement =>
        window.FindName(name) as T ?? throw new InvalidDataException("缺少控件 " + name);

    private static string ReadProperty(object item, string name) =>
        item.GetType().GetProperty(name)?.GetValue(item) as string ?? "";

    private static void Click(Window window, string name)
    {
        var button = Control<Button>(window, name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
    }

    private static void Wait(Window window, Func<bool> complete, string failure)
    {
        if (!complete())
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(15) };
            timer.Tick += (_, _) => frame.Continue = !complete() && DateTime.UtcNow < deadline;
            timer.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timer.Stop(); }
        }
        Require(complete(), failure);
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidDataException(message);
    }
}
