using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task039PortraitWorkbenchTests
{
    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        string work = Path.Combine(root, "task039-workbench", Guid.NewGuid().ToString("N"));

        test("TASK-039 WPF 立绘表发现、分组、悬停、编辑和多层配方重开", () =>
        {
            string home = Path.Combine(work, "native");
            var project = WriteProject(home);
            var window = OpenWindow(work);
            try
            {
                pump(window.OpenProjectAsync(home));
                Click(window, "ComposerNavButton");
                var picker = Find<ComboBox>(window, "PortraitSetPicker");
                Wait(window, () => picker.Items.Count == 2, "立绘坐标表未被发现。");
                picker.SelectedIndex = 1;
                var group = Find<ComboBox>(window, "PortraitGroupPicker");
                var candidates = Find<ListBox>(window, "PortraitCandidateList");
                var stack = Find<ListBox>(window, "PortraitStackList");
                Check(group.Items.Count == 3 && candidates.Items.Count == 3, "坐标表分组或候选总数错误。");
                group.SelectedIndex = 1;
                Check(candidates.Items.Count is > 0 and < 3, "分组没有实际筛选候选图层。");
                group.SelectedIndex = 0;
                Add(0);
                Wait(window, () => ImageSize(window) == (2, 2), "单层画布错误。");
                candidates.ScrollIntoView(candidates.Items[1]);
                window.UpdateLayout();
                var hovered = candidates.ItemContainerGenerator.ContainerFromIndex(1) as ListBoxItem
                    ?? throw new InvalidDataException("候选缩略图没有生成容器。");
                Hover(hovered, Mouse.MouseEnterEvent);
                Wait(window, () => ImageSize(window) == (6, 3), "悬停没有临时扩展预览。");
                Check(stack.Items.Count == 1 && Find<TextBlock>(window, "PortraitHoverHint").Text.Contains("悬停"), "悬停修改了栈。");
                Hover(hovered, Mouse.MouseLeaveEvent);
                Wait(window, () => ImageSize(window) == (2, 2), "移出没有恢复已选图层。");
                Add(1);
                Add(2);
                var order = stack.Items.Cast<object>().ToArray();
                Find<CheckBox>(window, "PortraitAutoSortBox").IsChecked = true;
                Wait(window, () => ReferenceEquals(stack.Items[0], order[1]), "自动排序没有把不透明面积最大图层放到底层。");
                stack.SelectedIndex = 2;
                Click(window, "PortraitMoveUpButton");
                Check(stack.SelectedIndex == 1 && Find<CheckBox>(window, "PortraitAutoSortBox").IsChecked == false, "手动上移失败。");
                Click(window, "PortraitMoveDownButton");
                Check(stack.SelectedIndex == 2, "手动下移失败。");
                Find<TextBox>(window, "PortraitXBox").Text = "7";
                Find<TextBox>(window, "PortraitYBox").Text = "-3";
                Find<Slider>(window, "PortraitOpacitySlider").Value = 96;
                Check(Find<TextBox>(window, "PortraitOpacityBox").Text == "96", "滑块未同步数值。");
                Find<TextBox>(window, "PortraitOpacityBox").Text = "128";
                Check(Find<Slider>(window, "PortraitOpacitySlider").Value == 128, "不透明度输入未同步滑块。");
                Wait(window, () => ImageSize(window) == (10, 6), "微调 X/Y 后画布边界错误。");
                Check(Find<TextBox>(window, "PortraitNameBox").Text.Contains("mika"), "建议名缺少角色名。");
                Find<TextBox>(window, "PortraitNameBox").Text = "已验收的三层";
                var saving = window.SavePortraitStackAsync();
                pump(saving);
                var output = saving.Result;
                var reopened = ProjectRepository.Open(home);
                var recipe = reopened.Document.CompositionRecipes.Single(r => r.Method == "multi-alpha");
                Check(File.Exists(output.Path) && SafeFiles.Within(output.Path, Path.Combine(home, "合成立绘")) &&
                    recipe.Layers is { Count: 3 } && recipe.Layers.Any(layer => layer.Left == 7 && layer.Top == -3 && layer.Opacity == 128),
                    "多层配方或生成的 PNG 未持久化。");
                var regeneration = window.GenerateProjectCompositionsAsync();
                pump(regeneration);
                Check(regeneration.Result.Generated == 1 && output.Sha256 == SafeFiles.HashFile(output.Path), "重跑没有生成同一 PNG。");
                FastKey(stack, Key.Delete);
                Check(stack.Items.Count == 2, "Delete 未移除图层。");
                stack.SelectedIndex = 0;
                FastKey(stack, Key.Back);
                Check(stack.Items.Count == 1, "Backspace 未移除图层。");
                Click(window, "PortraitClearButton");
                Check(stack.Items.Count == 0, "清空失败。");

                picker.SelectedIndex = 0;
                Find<CheckBox>(window, "ShowAllLayersBox").IsChecked = true;
                Find<TextBox>(window, "PortraitFreeSearchBox").Text = "mika_1";
                Check(candidates.Items.Count == 1, "自由多层没有按关键字筛选 PNG。");
                Add(0);
                Check(Find<ComboBox>(window, "BaseLayerBox").Items.Count == 3, "原有的快速双层选择入口丢失。");
                var other = WriteProject(Path.Combine(work, "other"));
                pump(window.OpenProjectAsync(other.Root));
                Check(stack.Items.Count == 0 && ImageSize(window) == (0, 0), "切换项目仍保留上一项目立绘。");
                Click(window, "NavLibrary");
                Check(candidates.Items.Count == 0 && Find<ComboBox>(window, "BaseLayerBox").ItemsSource == null, "返回资源库未释放资源。");
                using var unlocked = File.Open(project.Assets[1].PreviewPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

                void Add(int index)
                {
                    candidates.SelectedIndex = index;
                    Click(window, "PortraitAddButton");
                }
            }
            finally { window.Close(); }
        });

        test("TASK-039 WPF 外部表与导入项目可另存，高清窗缩放关闭并拒绝覆盖源图", () =>
        {
            string home = Path.Combine(work, "external");
            var input = WriteProject(home, external: true);
            var window = OpenWindow(work);
            try
            {
                pump(window.OpenExternalPortraitTableAsync(input.Assets[0].RawPath));
                var candidates = Find<ListBox>(window, "PortraitCandidateList");
                Check(candidates.Items.Count == 3, "从资源库打开的外部坐标表没有匹配同目录图片。");
                Find<ComboBox>(window, "PortraitEncodingPicker").SelectedIndex = 2;
                Wait(window, () => candidates.Items.Count == 3 &&
                    Find<TextBlock>(window, "PortraitSourceStatus").Text.Contains(" · UTF-8 · ", StringComparison.Ordinal),
                    "显式 UTF-8 重新加载失败。");
                candidates.SelectedIndex = 0;
                Click(window, "PortraitAddButton");
                Wait(window, () => ImageSize(window) == (2, 2), "外部表预览未加载。");
                Check(!Find<Button>(window, "PortraitSaveProjectButton").IsEnabled, "外部图层可写入项目配方。");
                var export = Path.Combine(work, "external-export.png");
                pump(window.ExportPortraitStackAsync(export));
                Check(ImageTools.Load(export).PixelWidth == 2, "外部表未能另存 PNG。");
                Throws<IOException>(() => pump(window.ExportPortraitStackAsync(input.Assets[1].PreviewPath)), "允许覆盖外部源图。");
                Click(window, "PortraitViewLargeButton");
                var lightbox = window.OwnedWindows.OfType<PortraitLightboxWindow>().Single();
                Click(lightbox, "LightboxActualSizeButton");
                string original = Find<TextBlock>(lightbox, "LightboxZoomLabel").Text;
                var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120)
                    { RoutedEvent = Mouse.PreviewMouseWheelEvent };
                Find<FrameworkElement>(lightbox, "LightboxViewport").RaiseEvent(wheel);
                Check(Find<TextBlock>(lightbox, "LightboxZoomLabel").Text != original, "滚轮没有缩放大图。");
                Click(lightbox, "LightboxFitButton");
                FastKey(Find<FrameworkElement>(lightbox, "LightboxViewport"), Key.Escape);
                Check(!lightbox.IsVisible, "Esc 没有关闭大图。");

                pump(window.OpenProjectAsync(home));
                Click(window, "ComposerNavButton");
                Find<CheckBox>(window, "ShowAllLayersBox").IsChecked = true;
                Check(candidates.Items.Count >= 3, "导入项目没有可用自由图层。");
                candidates.SelectedIndex = 0;
                Click(window, "PortraitAddButton");
                Check(!Find<Button>(window, "PortraitSaveProjectButton").IsEnabled, "只读导入项目可写配方。");
                pump(window.ExportPortraitStackAsync(Path.Combine(work, "imported-export.png")));
                Check(!File.Exists(input.ProjectFile), "导入项目被写入项目清单。");
            }
            finally { window.Close(); }
        });
    }

    private static ProjectSession WriteProject(string root, bool external = false)
    {
        string images = Directory.CreateDirectory(Path.Combine(root, "portrait")).FullName;
        var project = new ProjectSession
        {
            Root = root, Document = new() { Title = "三层坐标验收", Engine = "Kirikiri", ProjectId = Guid.NewGuid().ToString("N") }
        };
        string table = Path.Combine(images, "mika.txt");
        File.WriteAllText(table,
            "layer_type\tname\tleft\ttop\twidth\theight\ttype\topacity\tvisible\tlayer_id\tgroup_layer_id\n" +
            "2\t脸\t0\t0\t0\t0\t0\t255\t1\t99\t0\n" +
            "0\t眼睛\t2\t0\t2\t2\t0\t255\t1\t1\t99\n" +
            "0\t素体\t-2\t0\t4\t3\t0\t255\t1\t2\t0\n" +
            "0\t饰品\t5\t0\t1\t1\t0\t255\t1\t3\t99\n");
        project.Assets.Add(new() { Id = "table", Name = "portrait/mika.txt", Kind = "text", RawPath = table });
        Image(1, 2, 2, 192);
        Image(2, 4, 3, 255);
        Image(3, 1, 1, 64);
        if (!external)
        {
            ProjectRepository.WriteAssetIndex(project);
            DataJson.Save(project.ProjectFile, project.Document);
        }
        return project;

        void Image(int id, int width, int height, byte alpha)
        {
            string name = $"mika_{id}.png";
            string path = Path.Combine(images, name);
            byte[] pixels = new byte[width * height * 4];
            for (int i = 0; i < pixels.Length; i += 4)
            {
                pixels[i + id - 1] = alpha;
                pixels[i + 3] = alpha;
            }
            File.WriteAllBytes(path, PgdPng.Encode(new() { Width = width, Height = height, Bgra = pixels }));
            project.Assets.Add(new() { Id = id.ToString(), Name = "portrait/" + name, Kind = "image", Category = "立绘",
                RawPath = path, PreviewPath = path, MediaExtension = ".png" });
        }
    }

    private static MainWindow OpenWindow(string work)
    {
        var window = new MainWindow(true, Path.Combine(work, "portable", "Data", "settings.json"))
            { ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        return window;
    }

    private static void Wait(Window window, Func<bool> complete, string failure)
    {
        if (!complete())
        {
            var until = DateTime.UtcNow.AddSeconds(8);
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher) { Interval = TimeSpan.FromMilliseconds(15) };
            timer.Tick += (_, _) => frame.Continue = !complete() && DateTime.UtcNow < until;
            timer.Start();
            try { Dispatcher.PushFrame(frame); }
            finally { timer.Stop(); }
        }
        Check(complete(), failure);
    }

    private static (int Width, int Height) ImageSize(Window window) => Find<Image>(window, "ComposeImage").Source is BitmapSource image
        ? (image.PixelWidth, image.PixelHeight) : (0, 0);
    private static T Find<T>(Window window, string name) where T : FrameworkElement =>
        window.FindName(name) as T ?? throw new InvalidDataException("未找到控件 " + name);
    private static void Click(Window window, string name) => Find<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Hover(UIElement target, RoutedEvent action) => target.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
        { RoutedEvent = action });
    private static void FastKey(FrameworkElement control, Key key) => control.RaiseEvent(
        new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(control), Environment.TickCount, key)
        { RoutedEvent = Keyboard.PreviewKeyDownEvent });
    private static void Throws<T>(Action run, string message) where T : Exception
    {
        try { run(); }
        catch (T) { return; }
        throw new InvalidDataException(message);
    }
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
