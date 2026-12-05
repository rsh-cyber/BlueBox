using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task040PortraitBatchWindowTests
{
    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        string work = Path.Combine(root, "task040-batch-window", Guid.NewGuid().ToString("N"));

        test("TASK-040 WPF PBD 与 SINFO 打开预设批量并输出四张 PNG", () =>
        {
            var project = NewProject(Path.Combine(work, "preset"), "Kirikiri");
            string table = Path.Combine(project.Root, "mika.pbd");
            object?[] rows =
            [
                Row(2, 90, 0, "表情"), Row(0, 1, 90, "红眼", 0, 1, 1), Row(0, 2, 90, "蓝眼", 1, 1, 1),
                Row(2, 91, 0, "服装"), Row(0, 10, 91, "常服", 0, 3, 2), Row(0, 11, 91, "制服", 0, 4, 2)
            ];
            File.WriteAllBytes(table, Task039bPbdCodecTests.EncodeNs0(rows));
            File.WriteAllText(Path.Combine(project.Root, "mika.sinfo"),
                "dress d1 base 服装/常服\ndress d2 base 服装/制服\nfacegroup 表情\n" +
                "fgname e1 表情/红眼\nfgname e2 表情/蓝眼\nfgalias f1 e1\nfgalias f2 e2\n");
            WriteImage(project.Root, "mika_10.png", 3, 2, Colors.Green);
            WriteImage(project.Root, "mika_11.png", 4, 2, Colors.Yellow);
            WriteImage(project.Root, "mika_1.png", 1, 1, Colors.Red);
            WriteImage(project.Root, "mika_2.png", 1, 1, Colors.Blue);
            var stand = KirikiriStandParser.Parse(table);

            WithWindow(project, stand, [], pump, window =>
            {
                Check(Find<TabItem>(window, "BatchPresetTab").IsSelected, "带预设的 PBD 应直接显示预设批量。");
                Check(Find<CheckBox>(window, "BatchAutoSortBox").IsChecked == false, "预设默认应保留 PSD 图层顺序。");
                var output = Find<TextBox>(window, "BatchOutputPathBox").Text;
                Check(Path.GetDirectoryName(output) == Path.Combine(project.Root, "合成立绘") &&
                    Path.GetFileName(output).StartsWith("批量_mika_", StringComparison.Ordinal),
                    "原生项目的批量输出路径不正确。");

                Click(window, "BatchDressSelectAllButton");
                Click(window, "BatchFaceSelectAllButton");
                ExpectCount(window, 4);
                Await(window, () => Preview(window) is { PixelWidth: 3, PixelHeight: 2 } bitmap &&
                    Pixel(bitmap, 0, 0) == Colors.Red, "预设样图没有显示首个服装和表情组合。");
                RunBatch(window, output, 4);
            });
        });

        test("TASK-040 WPF 纯 TXT 坐标表打开分组模式并输出含无表情的组合", () =>
        {
            var project = NewProject(Path.Combine(work, "groups"), "Kirikiri");
            string table = Path.Combine(project.Root, "stand.txt");
            File.WriteAllText(table,
                "layer_type\tname\tleft\ttop\twidth\theight\ttype\topacity\tvisible\tlayer_id\tgroup_layer_id\n" +
                "2\t配件\t0\t0\t0\t0\t0\t255\t1\t90\t0\n" +
                "0\t红色配件\t0\t0\t1\t1\t0\t255\t1\t1\t90\n" +
                "0\t蓝色配件\t1\t0\t1\t1\t0\t255\t1\t2\t90\n" +
                "2\t身体\t0\t0\t0\t0\t0\t255\t1\t91\t0\n" +
                "0\tBody\t0\t0\t3\t2\t0\t255\t1\t10\t91\n");
            WriteImage(project.Root, "stand_10.png", 3, 2, Colors.Green);
            WriteImage(project.Root, "stand_1.png", 1, 1, Colors.Red);
            WriteImage(project.Root, "stand_2.png", 1, 1, Colors.Blue);
            var stand = KirikiriStandParser.Parse(table);

            WithWindow(project, stand, [], pump, window =>
            {
                Check(Find<TabItem>(window, "BatchGroupTab").IsSelected &&
                    Find<TabItem>(window, "BatchPresetTab").Visibility == Visibility.Collapsed,
                    "没有预设的 TXT 坐标表应直接打开分组模式。");
                Check(Find<CheckBox>(window, "BatchAutoSortBox").IsChecked == false, "分组模式默认应保留 PSD 图层顺序。");
                var groups = Find<ListBox>(window, "BatchGroupList");
                Check(groups.Items.Count == 2, "没有显示坐标表的两个可用分组。");
                var layers = Find<ListBox>(window, "BatchGroupLayerList");
                for (int index = 0; index < groups.Items.Count; index++)
                {
                    groups.SelectedIndex = index;
                    Click(window, "BatchGroupSelectAllButton");
                    if (layers.Items.Count == 2) Find<CheckBox>(window, "BatchGroupAllowNoneBox").IsChecked = true;
                }

                ExpectCount(window, 3);
                Await(window, () => Preview(window) is { PixelWidth: 3, PixelHeight: 2 }, "分组样图未更新。");
                var files = RunBatch(window, Find<TextBox>(window, "BatchOutputPathBox").Text, 3);
                Check(files.Select(file => Pixel(ImageTools.Load(file), 0, 0)).Contains(Colors.Green),
                    "允许留空的配件组没有输出仅含底图的组合。");
            });
        });

        test("TASK-040 WPF 通用槽位输出六张 PNG 并在关闭时等待批量取消", () =>
        {
            var project = NewProject(Path.Combine(work, "free"), "Ren'Py");
            var body = new[]
            {
                Candidate("body-1.png", "body", 3, 2, Colors.Green, -1, 1),
                Candidate("body-2.png", "body", 3, 2, Colors.Yellow, -1, 1)
            };
            var face = new[]
            {
                Candidate("face-1.png", "face", 1, 1, Colors.Red, 0, 1),
                Candidate("face-2.png", "face", 1, 1, Colors.Blue, 0, 1),
                Candidate("face-3.gif", "face", 1, 1, Colors.Magenta, 0, 1)
            };
            WithWindow(project, null, [.. body, .. face], pump, window =>
            {
                Check(Find<TabItem>(window, "BatchFreeTab").IsSelected &&
                    Find<TabItem>(window, "BatchGroupTab").Visibility == Visibility.Collapsed,
                    "非 Kirikiri 项目应直接打开通用槽位模式。");
                Check(Find<CheckBox>(window, "BatchAutoSortBox").IsChecked == true, "通用槽位应默认启用面积排序。");
                var picker = Find<ComboBox>(window, "BatchFreeGroupPicker");
                Check(picker.Items.Count == 3, "通用槽位应提供全部、身体和表情三个筛选项。");
                var candidates = Find<ListBox>(window, "BatchFreeCandidateList");
                var slots = Find<ListBox>(window, "BatchSlotList");
                Check(slots.Items.Count == 1, "通用模式应提供一个可用的初始槽位。");
                var query = Find<TextBox>(window, "BatchFreeSearchBox");
                foreach (int count in new[] { 3, 2 })
                {
                    for (int index = 1; index < picker.Items.Count; index++)
                    {
                        picker.SelectedIndex = index;
                        if (candidates.Items.Count == count) break;
                    }
                    Check(candidates.Items.Count == count, "按目录或前缀筛选图层失败。");
                    query.Text = count == 3 ? "gif" : "body-1";
                    Check(candidates.Items.Count == 1, "按关键字筛选图层失败。");
                    query.Clear();
                    candidates.SelectAll();
                    Click(window, "BatchFreeAddButton");
                    Check(Find<ListBox>(window, "BatchSlotItemsList").Items.Count == count, "多选图层未加入当前槽位。");
                    if (count == 3) Click(window, "BatchNewSlotButton");
                }

                ExpectCount(window, 6);
                Await(window, () => Preview(window) is { PixelWidth: 3, PixelHeight: 2 } bitmap &&
                    Pixel(bitmap, 1, 0) == Colors.Red, "样图未保留偏移或未将小表情叠到大底图上。");
                var output = Path.Combine(project.Root, "export");
                Find<TextBox>(window, "BatchOutputPathBox").Text = output;
                var files = RunBatch(window, output, 6);
                Check(files.Any(file => Pixel(ImageTools.Load(file), 1, 0) == Colors.Magenta),
                    "桌面解码器没有输出 GIF 表情组合。");

                string interruptedOutput = Path.Combine(project.Root, "interrupted");
                Find<CheckBox>(window, "BatchAutoSortBox").IsChecked = false;
                Find<TextBox>(window, "BatchOutputPathBox").Text = interruptedOutput;
                Click(window, "BatchStartButton");
                Check(Find<Button>(window, "BatchCancelButton").IsEnabled, "第二批未进入运行状态。");
                pump(window.CancelAndCloseAsync());
                var cancelled = window.LastResult;
                Check(!window.IsVisible && cancelled is { Cancelled: true }, "关闭窗口没有等到批量取消完成。");
                var saved = Snapshot(interruptedOutput);
                Check(saved.All(file => file.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) &&
                    saved.Length == cancelled!.Succeeded && files.All(File.Exists),
                    "关闭窗口后留下临时文件，或丢失了已经写完的 PNG。");
                pump(Task.Delay(150));
                Check(saved.SequenceEqual(Snapshot(interruptedOutput)), "关闭窗口后仍出现迟到的写入。");
            });

            PortraitBatchCandidate Candidate(string file, string group, int width, int height, Color fill, int x, int y)
            {
                string path = WriteImage(project.Root, file, width, height, fill);
                return new(new(file, file, path, x, y), group, group, file);
            }
        });
    }

    private static (string Name, string Hash)[] Snapshot(string directory) => Directory.Exists(directory)
        ? Directory.GetFiles(directory).Order(StringComparer.OrdinalIgnoreCase)
            .Select(file => (Path.GetFileName(file), SafeFiles.HashFile(file))).ToArray()
        : [];

    private static Dictionary<string, object?> Row(int type, int id, int parent, string name, int x, int width, int height) => new()
    {
        ["layer_type"] = (long)type, ["layer_id"] = (long)id, ["group_layer_id"] = (long)parent, ["name"] = name,
        ["left"] = (long)x, ["top"] = 0L, ["width"] = (long)width, ["height"] = (long)height,
        ["opacity"] = 255L, ["visible"] = 1L
    };

    private static Dictionary<string, object?> Row(int type, int id, int parent, string name) =>
        Row(type, id, parent, name, 0, 0, 0);

    private static ProjectSession NewProject(string folder, string engine)
    {
        Directory.CreateDirectory(folder);
        return new() { Root = folder, Document = new() { Title = "批量绘图", Engine = engine } };
    }

    private static string WriteImage(string directory, string name, int width, int height, Color fill)
    {
        string path = Path.Combine(directory, name);
        var pixels = new byte[width * height * 4];
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = fill.B;
            pixels[offset + 1] = fill.G;
            pixels[offset + 2] = fill.R;
            pixels[offset + 3] = fill.A;
        }
        if (name.EndsWith(".gif", StringComparison.Ordinal))
        {
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
            var gif = new GifBitmapEncoder();
            gif.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(path);
            gif.Save(stream);
        }
        else
        {
            File.WriteAllBytes(path, PgdPng.Encode(new() { Width = width, Height = height, Bgra = pixels }));
        }
        return path;
    }

    private static void WithWindow(ProjectSession project, KirikiriStandSet? stand,
        IReadOnlyList<PortraitBatchCandidate> candidates, Action<Task> pump, Action<PortraitBatchWindow> run)
    {
        var window = new PortraitBatchWindow(project, stand, candidates, []) { ShowActivated = false };
        window.Show();
        try { run(window); }
        finally { pump(window.CancelAndCloseAsync()); }
    }

    private static string[] RunBatch(PortraitBatchWindow window, string output, int count)
    {
        Click(window, "BatchStartButton");
        Await(window, () => window.LastResult != null, "批量未完成。 " + Find<TextBlock>(window, "BatchStatusText").Text);
        var result = window.LastResult!;
        Check(result.Succeeded == count && result.Failed == 0 && result.OutputDirectory == output,
            "批量完成后的结果计数或输出目录不正确。");
        Check(Find<Button>(window, "BatchOpenOutputButton").IsEnabled, "写出 PNG 后仍无法打开输出目录。");
        var png = Directory.GetFiles(output, "*.png");
        Check(png.Length == count && png.All(file => ImageTools.Load(file).PixelWidth > 0), "未写出预期数量的可读 PNG。");
        return png;
    }

    private static void ExpectCount(Window window, int count)
    {
        Check(Find<TextBlock>(window, "BatchCountText").Text.Contains($" {count} 张 PNG", StringComparison.Ordinal),
            "批量窗口中的预计输出数量不正确。");
    }

    private static BitmapSource? Preview(Window window) => Find<Image>(window, "BatchPreviewImage").Source as BitmapSource;

    private static Color Pixel(BitmapSource bitmap, int x, int y)
    {
        var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        converted.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
    }

    private static void Await(Window window, Func<bool> complete, string failure)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => frame.Continue = !complete() && DateTime.UtcNow < deadline;
        if (!complete())
        {
            timer.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timer.Stop(); }
        }
        Check(complete(), failure);
    }

    private static T Find<T>(Window window, string name) where T : FrameworkElement => window.FindName(name) as T
        ?? throw new InvalidDataException("未找到控件 " + name);

    private static void Click(Window window, string name)
    {
        var button = Find<Button>(window, name);
        Check(button.IsEnabled, "按钮未启用 " + name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }
}
