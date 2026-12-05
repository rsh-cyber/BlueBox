using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task039bPortraitWorkbenchTests
{
    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        string work = Path.Combine(root, "task039b-workbench", Guid.NewGuid().ToString("N"));

        test("TASK-039B WPF 优先发现大尺寸立绘并自动拼合，切换服装和表情更新画布", () =>
        {
            string home = Path.Combine(work, "presets");
            WriteBinaryProject(home);
            WithWorkbench(home, pump, window =>
            {
                var source = Find<ComboBox>(window, "PortraitSetPicker");
                var stack = Find<ListBox>(window, "PortraitStackList");
                Wait(window, () => source.Items.Count == 3, "立绘坐标表没有发现。");
                Check(source.Text == "ミカ · mika_l", "没有自动选择带角色显示名的坐标表。");
                Check(Find<TextBlock>(window, "PortraitSourceStatus").Text.Contains("mika_l.pbd", StringComparison.Ordinal),
                    "没有自动选择大尺寸坐标表。");
                Check(Find<FrameworkElement>(window, "PortraitPresetPanel").IsVisible &&
                    !Find<ComboBox>(window, "PortraitEncodingPicker").IsEnabled, "二进制表的预设或编码控件状态不正确。");
                var dress = Find<ComboBox>(window, "PortraitDressPicker");
                var face = Find<ComboBox>(window, "PortraitFacePicker");
                Check(dress.Items.Count == 2 && face.Items.Count == 2, "缺少服装或表情选项。");
                Check(StackIds(stack).SequenceEqual(new[] { "10", "1" }), "默认立绘没有按底层到顶层的顺序拼合。");
                Wait(window, () => ImageSize(window) == (3, 2) && Pixel(window, 0, 0) == Colors.Red,
                    "默认立绘未显示底图与红色眼部。");

                dress.SelectedIndex = 1;
                Check(StackIds(stack).SequenceEqual(new[] { "11", "1" }), "切换服装没有替换旧服装。");
                Wait(window, () => ImageSize(window) == (4, 2) && Pixel(window, 0, 0) == Colors.Red,
                    "服装切换后画布未更新。");

                var search = Find<TextBox>(window, "PortraitFreeSearchBox");
                var candidates = Find<ListBox>(window, "PortraitCandidateList");
                search.Text = "accessory";
                Check(candidates.Items.Count == 1, "配件关键字没有命中。");
                candidates.SelectedIndex = 0;
                Click(window, "PortraitAddButton");
                Find<TextBox>(window, "PortraitXBox").Text = "5";

                face.SelectedIndex = 1;
                Check(StackIds(stack).SequenceEqual(new[] { "11", "2", "20" }) &&
                    ((PortraitStackLayer)stack.Items[2]).Left == 5, "切换表情时没有保留已微调的配件。");
                Wait(window, () => ImageSize(window) == (6, 2) && Pixel(window, 1, 0) == Colors.Blue,
                    "表情切换后画布未更新。");
                Click(window, "PortraitAutoComposeButton");
                Check(dress.SelectedIndex == 0 && face.SelectedIndex == 0 &&
                    StackIds(stack).SequenceEqual(new[] { "10", "1" }), "一键默认拼合没有复位服装与表情。");
            });
        });

        test("TASK-039B WPF 搜索坐标表的名称、分组、图层 ID 与文件名", () =>
        {
            string home = Path.Combine(work, "table-search");
            WriteTextProject(home);
            WithWorkbench(home, pump, window =>
            {
                var source = Find<ComboBox>(window, "PortraitSetPicker");
                Wait(window, () => source.Items.Count == 2, "没有发现文本坐标表。");
                source.SelectedIndex = 1;
                var candidates = Find<ListBox>(window, "PortraitCandidateList");
                var search = Find<TextBox>(window, "PortraitFreeSearchBox");
                Check(search.IsVisible && candidates.Items.Count == 3, "坐标表的候选搜索未显示。");
                foreach (var (value, count) in new[] { ("eye red", 1), ("eyes", 2), ("71", 1), ("mika_72.png", 1), ("missing", 0), ("", 3) })
                {
                    search.Text = value;
                    Check(candidates.Items.Count == count, $"坐标表搜索 {value} 命中 {candidates.Items.Count}，应命中 {count}。");
                }
                var stack = Find<ListBox>(window, "PortraitStackList");
                Check(stack.Items.Count == 0, "文本坐标表没有为手动添加保留空图层栈。");
                Click(window, "PortraitAutoComposeButton");
                Check(StackIds(stack).SequenceEqual(new[] { "10", "71" }), "文本坐标表一键拼合没有选择兼容的默认图层。");
                Wait(window, () => ImageSize(window) == (3, 2), "文本坐标表默认立绘未显示。");
                Find<ComboBox>(window, "PortraitEncodingPicker").SelectedIndex = 2;
                Wait(window, () => stack.Items.Count == 0 && ImageSize(window) == (0, 0), "显式重读文本坐标表后仍保留上次的图层。");
            });
        });

        test("TASK-039B WPF 自由模式按目录与文件名前缀分组，组内仍可搜索", () =>
        {
            string home = Path.Combine(work, "free-search");
            WriteLooseProject(home);
            WithWorkbench(home, pump, window =>
            {
                Find<CheckBox>(window, "ShowAllLayersBox").IsChecked = true;
                var groups = Find<ComboBox>(window, "PortraitFreeGroupPicker");
                var candidates = Find<ListBox>(window, "PortraitCandidateList");
                Wait(window, () => groups.IsVisible, "自由模式分组控件未显示。");
                var groupText = groups.Items.Cast<object>().Select(ItemText).ToArray();
                Check(groups.Items.Count == 4 && candidates.Items.Count == 4,
                    $"自由模式没有按目录与前缀分组。分组 {string.Join(" / ", groupText)}，候选 {candidates.Items.Count}。");
                int riri = Array.FindIndex(groupText, label => label.Contains("凜々花 · trir01 (2)", StringComparison.Ordinal));
                Check(riri > 0 && groupText.Any(label => label.Contains("アトリ · tatr01_l (1)", StringComparison.Ordinal)),
                    "分组标签缺少子目录、尺寸前缀或图层数。");
                groups.SelectedIndex = riri;
                Check(candidates.Items.Count == 2, "前缀分组没有排除同目录的其他角色立绘。");
                var search = Find<TextBox>(window, "PortraitFreeSearchBox");
                search.Text = "trir01_2";
                Check(candidates.Items.Count == 1, "文件名查询没有与分组共同筛选。");
                search.Text = "tatr01";
                Check(candidates.Items.Count == 0 && groups.SelectedIndex == riri, "查询没有保留分组选择。");
            });
        });

        test("TASK-039B WPF 发现坐标表时保留用户明确选择的自由模式", () =>
        {
            string home = Path.Combine(work, "manual-source");
            WriteBinaryProject(home);
            WithWorkbench(home, pump, window =>
            {
                var source = Find<ComboBox>(window, "PortraitSetPicker");
                source.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent });
                Wait(window, () => source.Items.Count == 3, "没有发现坐标表。");
                Check(source.SelectedIndex == 0 && Find<ListBox>(window, "PortraitStackList").Items.Count == 0,
                    "发现坐标表后覆盖了用户选择的自由模式。");
            });
        });

        test("TASK-039B WPF 双层选择器显示缩略图、按名称搜索并保留基底选择", () =>
        {
            string home = Path.Combine(work, "legacy");
            WriteLooseProject(home);
            WithWorkbench(home, pump, window =>
            {
                Find<CheckBox>(window, "ShowAllLayersBox").IsChecked = true;
                var background = Find<ComboBox>(window, "BaseLayerBox");
                var overlay = Find<ComboBox>(window, "OverlayLayerBox");
                DependencyObject? ancestor = Find<StackPanel>(window, "ManualLayersPanel");
                while (ancestor != null && ancestor is not Expander) ancestor = LogicalTreeHelper.GetParent(ancestor);
                Check(ancestor is Expander, "未找到双层快速合成折叠区。");
                ((Expander)ancestor!).IsExpanded = true;
                window.UpdateLayout();
                Check(background.Items.Count == 4 && overlay.Items.Count == 4, "搜索为空时没有显示原有的双层候选图像。");
                foreach (var picker in new[] { background, overlay })
                {
                    Check(picker.ItemTemplate != null && TextSearch.GetTextPath(picker) == "DisplayName" &&
                        VirtualizingPanel.GetVirtualizationMode(picker) == VirtualizationMode.Recycling,
                        "双层选择器缺少缩略图、键盘按名称查找或回收式虚拟化。");
                }

                var search = Find<TextBox>(window, "LegacyLayerSearchBox");
                search.Text = "TRIR01_2";
                Check(background.Items.Count is > 0 and < 4 && overlay.Items.Count is > 0 and < 4,
                    "双层候选没有按名称筛选。");
                var selectedBase = background.Items.Cast<AssetRecord>().Single(asset => asset.Id == "riri2");
                background.SelectedItem = selectedBase;
                search.Text = "アトリ";
                Check(ReferenceEquals(background.SelectedItem, selectedBase), "搜索上层时已选基底丢失。");
                overlay.SelectedItem = overlay.Items.Cast<AssetRecord>().Single(asset => asset.Id == "atri1");
                Wait(window, () => ImageSize(window) == (1, 1) && Pixel(window, 0, 0) == Colors.Blue,
                    "筛选后无法选择并预览双层图像。");
                search.Clear();
                Check(background.Items.Count == 4 && overlay.Items.Count == 4 &&
                    ReferenceEquals(background.SelectedItem, selectedBase), "清除搜索后没有恢复候选列表及选中图层。");
            });
        });
    }

    private static void WriteBinaryProject(string home)
    {
        var project = NewProject(home);
        const string folder = "portrait/ミカ/";
        object?[] rows =
        [
            new Dictionary<string, object?> { ["width"] = 4L, ["height"] = 2L },
            Row(2, 91, 0, "配件"), Row(0, 20, 91, "Accessory", width: 1, height: 1, visible: false),
            Row(2, 90, 0, "目"), Row(0, 1, 90, "目1", width: 1, height: 1), Row(0, 2, 90, "目2", 1, 1, 1),
            Row(2, 92, 0, "服装"), Row(0, 10, 92, "基本", width: 3, height: 2), Row(0, 11, 92, "制服", width: 4, height: 2)
        ];
        File.WriteAllBytes(AddTable(project, folder + "mika_l.pbd"), Task039bPbdCodecTests.EncodeNs0(rows));
        File.WriteAllBytes(AddTable(project, folder + "mika_s.pbd"), Task039bPbdCodecTests.EncodeNs0(new[] { rows[0], rows[6], rows[7] }));
        File.WriteAllText(AddTable(project, "portrait/mika.sinfo"),
            "dress d1 base 服装/基本\ndress d2 base 服装/制服\nfacegroup 目\nfgname e1 目/目1\nfgname e2 目/目2\nfgalias f1 e1\nfgalias f2 e2\n");
        File.WriteAllText(AddTable(project, "portrait/ミカ.stand"), "(const) %[\"filename\" => \"mika\"]");
        WriteImage(project, "basic", folder + "mika_l_10.png", 3, 2, Colors.Green);
        WriteImage(project, "uniform", folder + "mika_l_11.png", 4, 2, Colors.Yellow);
        WriteImage(project, "eye1", folder + "mika_l_1.png", 1, 1, Colors.Red);
        WriteImage(project, "eye2", folder + "mika_l_2.png", 1, 1, Colors.Blue);
        WriteImage(project, "extra", folder + "mika_l_20.png", 1, 1, Colors.White);
        WriteImage(project, "small", folder + "mika_s_10.png", 1, 1, Colors.Green);
        Save(project);

        static Dictionary<string, object?> Row(int type, int id, int parent, string name, int left = 0, int width = 0,
            int height = 0, bool visible = true) => new()
        {
            ["layer_type"] = (long)type, ["layer_id"] = (long)id, ["group_layer_id"] = (long)parent,
            ["name"] = name, ["left"] = (long)left, ["top"] = 0L, ["width"] = (long)width,
            ["height"] = (long)height, ["opacity"] = 255L, ["visible"] = visible ? 1L : 0L
        };
    }

    private static void WriteTextProject(string home)
    {
        var project = NewProject(home);
        File.WriteAllText(AddTable(project, "portrait/mika.txt"),
            "layer_type\tname\tleft\ttop\twidth\theight\ttype\topacity\tvisible\tlayer_id\tgroup_layer_id\n" +
            "0\tBody\t0\t0\t3\t2\t0\t255\t1\t10\t0\n" +
            "2\tEyes\t0\t0\t0\t0\t0\t255\t1\t90\t0\n" +
            "0\tEye Red\t0\t0\t1\t1\t0\t255\t1\t71\t90\n" +
            "0\tEye Blue\t1\t0\t1\t1\t0\t255\t0\t72\t90\n");
        WriteImage(project, "body", "portrait/mika_10.png", 3, 2, Colors.White);
        WriteImage(project, "red", "portrait/mika_71.png", 1, 1, Colors.Red);
        WriteImage(project, "blue", "portrait/mika_72.png", 1, 1, Colors.Blue);
        Save(project);
    }

    private static void WriteLooseProject(string home)
    {
        var project = NewProject(home);
        WriteImage(project, "riri1", "portrait/凜々花/trir01_1.png", 1, 1, Colors.Green);
        WriteImage(project, "riri2", "portrait/凜々花/trir01_2.png", 1, 1, Colors.Red);
        WriteImage(project, "other", "portrait/凜々花/trir02_1.png", 1, 1, Colors.White);
        WriteImage(project, "atri1", "portrait/アトリ/tatr01_l_1.png", 1, 1, Colors.Blue);
        Save(project);
    }

    private static ProjectSession NewProject(string home) => new()
    {
        Root = home, Document = new() { Title = "立绘候选验收", Engine = "Kirikiri", ProjectId = Guid.NewGuid().ToString("N") }
    };

    private static string AddTable(ProjectSession project, string name)
    {
        string path = AssetPath(project, name);
        project.Assets.Add(new() { Id = name, Name = name, Kind = "text", RawPath = path });
        return path;
    }

    private static void WriteImage(ProjectSession project, string id, string name, int width, int height, Color color)
    {
        string path = AssetPath(project, name);
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = color.B;
            pixels[i + 1] = color.G;
            pixels[i + 2] = color.R;
            pixels[i + 3] = color.A;
        }
        File.WriteAllBytes(path, PgdPng.Encode(new() { Width = width, Height = height, Bgra = pixels }));
        project.Assets.Add(new() { Id = id, Name = name, Kind = "image", Category = "立绘",
            RawPath = path, PreviewPath = path, MediaExtension = ".png" });
    }

    private static string AssetPath(ProjectSession project, string name)
    {
        string path = Path.Combine(project.Root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private static void Save(ProjectSession project)
    {
        ProjectRepository.WriteAssetIndex(project);
        DataJson.Save(project.ProjectFile, project.Document);
    }

    private static void WithWorkbench(string project, Action<Task> pump, Action<MainWindow> run)
    {
        var window = new MainWindow(true, Path.Combine(project, "portable", "Data", "settings.json"))
            { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            pump(window.OpenProjectAsync(project));
            Click(window, "ComposerNavButton");
            run(window);
        }
        finally { window.Close(); }
    }

    private static void Wait(Window window, Func<bool> complete, string failure)
    {
        if (complete()) return;
        var deadline = DateTime.UtcNow.AddSeconds(8);
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(15) };
        timer.Tick += (_, _) => frame.Continue = !complete() && DateTime.UtcNow < deadline;
        timer.Start();
        try { Dispatcher.PushFrame(frame); }
        finally { timer.Stop(); }
        Check(complete(), failure);
    }

    private static string?[] StackIds(ListBox stack) => stack.Items.Cast<PortraitStackLayer>().Select(layer => layer.LayerId).ToArray();
    private static string ItemText(object item) => (string?)item.GetType().GetProperty("Name")?.GetValue(item) ?? "";
    private static BitmapSource? Canvas(Window window) => Find<Image>(window, "ComposeImage").Source as BitmapSource;
    private static (int Width, int Height) ImageSize(Window window) => Canvas(window) is { } bitmap
        ? (bitmap.PixelWidth, bitmap.PixelHeight) : (0, 0);

    private static Color Pixel(Window window, int x, int y)
    {
        if (Canvas(window) is not { } bitmap || x >= bitmap.PixelWidth || y >= bitmap.PixelHeight) return Colors.Transparent;
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        byte[] pixel = new byte[4];
        converted.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
    }

    private static T Find<T>(Window window, string name) where T : FrameworkElement => window.FindName(name) as T
        ?? throw new InvalidDataException("未找到控件 " + name);
    private static void Click(Window window, string name) => Find<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Check(bool ok, string message) { if (!ok) throw new InvalidDataException(message); }
}
