using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task041PortraitAndSettingsTests
{
    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        string work = Path.Combine(root, "task041-portrait-settings", Guid.NewGuid().ToString("N"));

        test("TASK-041 WPF 传统机翻保存时忽略隐藏的非法上下文和温度", () =>
        {
            var store = NewSettingsStore("hidden-fields");
            store.Save(new() { ContextWindow = 7, Temperature = 0.43 });
            var page = new TranslationSettingsPage();
            page.Bind(store, null);
            var preset = Find<ComboBox>(page, "TranslationPresetBox");
            foreach (string id in new[] { "mymemory", "libretranslate", "deepl-free", "deepl-pro", "baidu", "tencent" })
            {
                preset.SelectedValue = id;
                Check(Find<FrameworkElement>(page, "TranslationContextPanel").Visibility == Visibility.Collapsed &&
                    Find<FrameworkElement>(page, "TranslationTemperaturePanel").Visibility == Visibility.Collapsed,
                    "传统机翻预设应隐藏上下文和温度。");
                Find<TextBox>(page, "TranslationContextWindowBox").Text = "无效";
                Find<TextBox>(page, "TranslationTemperatureBox").Text = "无效";
                Click(page, "TranslationSaveSettingsButton");
                Check(store.Load() is { PresetId: var saved, ContextWindow: 7, Temperature: 0.43 } && saved == id &&
                    Find<TextBlock>(page, "TranslationSaveStatusLabel").Text.Contains("已保存", StringComparison.Ordinal),
                    $"{id} 未保存或覆盖了隐藏参数。");
            }
        });

        test("TASK-041 WPF 旧版托管模型设置切换机翻后重开仍保留 LocalModelId", () =>
        {
            string path = TranslationSettingsStore.GetDefaultPath(Path.Combine(work, "managed-model"));
            var store = new TranslationSettingsStore(path);
            const string model = "managed-test-model";
            const string address = "http://127.0.0.1:18080/v1";
            DataJson.Save(path, new TranslationSettings
            {
                PresetId = "llama-server", BaseUrl = address, Model = model, LocalModelId = model,
                SavedProviders = new() { ["openai"] = new("llama-server", address, model) }
            });
            using (var json = JsonDocument.Parse(File.ReadAllText(path)))
                Check(!json.RootElement.GetProperty("savedProviders").GetProperty("openai").TryGetProperty("localModelId", out _),
                    "测试旧版 JSON 不应在服务配置中拥有模型 ID。");
            var page = new TranslationSettingsPage();
            page.Bind(store, null);
            Find<ComboBox>(page, "TranslationPresetBox").SelectedValue = "mymemory";
            Click(page, "TranslationSaveSettingsButton");
            Check(store.Load() is { PresetId: "mymemory", LocalModelId: "" }, "未保存传统机翻预设。");

            var reopened = new TranslationSettingsPage();
            reopened.Bind(new TranslationSettingsStore(path), null);
            Find<ComboBox>(reopened, "TranslationPresetBox").SelectedValue = "llama-server";
            var modelBox = Find<TextBox>(reopened, "TranslationModelBox");
            Check(modelBox.Text == model && Find<TextBox>(reopened, "TranslationBaseUrlBox").Text == address,
                "重开后未恢复已保存的 llama-server 接口与模型。");
            Click(reopened, "TranslationSaveSettingsButton");
            Check(store.Load() is { PresetId: "llama-server", Model: model, LocalModelId: model },
                "切换传统机翻后托管模型 ID 未恢复。");

            modelBox.Text = "manual-endpoint-model";
            Click(reopened, "TranslationSaveSettingsButton");
            Check(store.Load() is { Model: "manual-endpoint-model", LocalModelId: "" },
                "手动改选模型后仍携带旧的托管模型 ID。");
        });

        test("TASK-041 WPF 已切离的旧模型从本地目录识别，保留远端与新版手动选择", () =>
        {
            var catalog = new LocalTranslationCatalog(Path.Combine(work, "legacy-catalog"));
            using var manager = new LocalLlamaServerManager();
            string model = LocalTranslationCatalog.BuiltInModels[0].Id;
            foreach (var (fixture, address, storedId, expectedId) in new (string, string, string?, string)[]
            {
                ("legacy-loopback", "http://127.0.0.1:51234/v1", null, model),
                ("legacy-remote", "https://example.invalid/v1", null, ""),
                ("manual-loopback", "http://127.0.0.1:51234/v1", "", ""),
            })
            {
                string path = TranslationSettingsStore.GetDefaultPath(Path.Combine(work, fixture));
                var store = new TranslationSettingsStore(path);
                DataJson.Save(path, new TranslationSettings
                {
                    PresetId = "mymemory", BaseUrl = TextTranslationEngine.DefaultBaseUrl("mymemory"),
                    SavedProviders = new() { ["openai"] = new("llama-server", address, model) { LocalModelId = storedId } }
                });
                var page = new TranslationSettingsPage();
                try
                {
                    page.Bind(store, null, catalog, manager);
                    Find<ComboBox>(page, "TranslationPresetBox").SelectedValue = "llama-server";
                    Click(page, "TranslationSaveSettingsButton");
                    var saved = store.Load();
                    Check(saved.PresetId == "llama-server" && saved.BaseUrl == address && saved.LocalModelId == expectedId,
                        fixture + " 未正确恢复旧版托管配置，或将手动接口改成了托管模型。");
                    Check(TranslationSettingsStore.GetSavedProvider(saved, "llama-server")?.LocalModelId == expectedId,
                        fixture + " 未在 llama-server 配置中记录明确选择。");
                }
                finally { page.UnbindLocalEngine(); }
            }
        });

        test("TASK-041 WPF 项目打开时外部坐标表批量自由候选使用外部图层", () =>
        {
            string external = Directory.CreateDirectory(Path.Combine(work, "external-table")).FullName;
            string table = Path.Combine(external, "external.txt");
            File.WriteAllText(table,
                "layer_type\tname\tleft\ttop\twidth\theight\ttype\topacity\tvisible\tlayer_id\tgroup_layer_id\n" +
                "0\t外部底图\t-2\t3\t1\t1\t0\t255\t1\t1\t0\n" +
                "0\t外部表情\t4\t5\t1\t1\t0\t200\t1\t2\t0\n");
            string body = WriteImage(external, "external_1.png");
            string face = WriteImage(external, "external_2.png");
            WithWorkbench("external-workbench", window =>
            {
                pump(window.OpenExternalPortraitTableAsync(table));
                Check(Find<ListBox>(window, "PortraitCandidateList").Items.Count == 2, "外部坐标表未加载两份图层。");
                var batch = OpenBatch(window);
                try
                {
                    Find<TabControl>(batch, "BatchModePicker").SelectedItem = Find<TabItem>(batch, "BatchFreeTab");
                    var layers = Find<ListBox>(batch, "BatchFreeCandidateList").Items.Cast<PortraitBatchCandidate>()
                        .Select(candidate => candidate.Layer).ToArray();
                    Check(layers.Length == 2 && layers.Any(layer => layer.ImagePath == body && layer.Left == -2 && layer.Top == 3) &&
                        layers.Any(layer => layer.ImagePath == face && layer.Left == 4 && layer.Top == 5 && layer.Opacity == 200),
                        "自由槽位未收到外部表的图像、偏移和不透明度。");
                }
                finally { pump(batch.CancelAndCloseAsync().WaitAsync(TimeSpan.FromSeconds(5))); }
            });
        });

        test("TASK-041 WPF 编辑不透明度保留前导零和插入光标", () =>
        {
            WithWorkbench("opacity", window =>
            {
                Find<ListBox>(window, "PortraitCandidateList").SelectedIndex = 0;
                Click(window, "PortraitAddButton");
                var opacity = Find<TextBox>(window, "PortraitOpacityBox");
                var slider = Find<Slider>(window, "PortraitOpacitySlider");
                var stack = Find<ListBox>(window, "PortraitStackList");
                opacity.Focus();
                opacity.SelectAll();
                TypeText(opacity, "05");
                Check(opacity.Text == "05" && opacity.CaretIndex == 2 && slider.Value == 5 &&
                    stack.SelectedItem is PortraitStackLayer { Opacity: 5 }, "输入 05 时文本或光标被重置。");

                opacity.Text = "0";
                opacity.CaretIndex = 0;
                TypeText(opacity, "5");
                Check(opacity.Text == "50" && opacity.CaretIndex == 1 && slider.Value == 50 &&
                    stack.SelectedItem is PortraitStackLayer { Opacity: 50 }, "在 0 前插入 5 时未保留光标。");
                slider.Value = 128;
                Check(opacity.Text == 128.ToString(CultureInfo.InvariantCulture), "滑块仍应刷新文本框。");
            });
        });

        test("TASK-041 WPF 批量窗口即使已有失败的预览任务也能完成关闭", () =>
        {
            var batch = new PortraitBatchWindow(null, null, [], []) { ShowActivated = false, ShowInTaskbar = false };
            batch.Show();
            SetBatchTask(batch, "_previewTask", Task.FromException(new ArithmeticException("模拟预览异常")));
            pump(batch.CancelAndCloseAsync().WaitAsync(TimeSpan.FromSeconds(5)));
            Check(!batch.IsVisible, "有故障的预览任务阻止了批量窗口关闭。");
        });

        test("TASK-041 WPF 关闭主窗口等待正在运行且随后失败的批量任务", () =>
        {
            WithWorkbench("batch-close", window =>
            {
                var batch = OpenBatch(window);
                var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                SetBatchTask(batch, "_batchTask", worker.Task);
                try
                {
                    window.Close();
                    var closed = batch.CancelAndCloseAsync();
                    Check(window.IsVisible && batch.IsVisible && !closed.IsCompleted, "主窗口提前关闭，没有等候批量任务。");
                    worker.SetException(new ArithmeticException("模拟批量执行异常"));
                    pump(closed.WaitAsync(TimeSpan.FromSeconds(5)));
                    Wait(window, () => !window.IsVisible && !batch.IsVisible, "批量任务失败后主窗口没有自动关闭。");
                }
                finally
                {
                    if (batch.IsVisible)
                    {
                        SetBatchTask(batch, "_batchTask", Task.CompletedTask);
                        batch.Close();
                    }
                }
            });
        });

        TranslationSettingsStore NewSettingsStore(string name) =>
            new(TranslationSettingsStore.GetDefaultPath(Path.Combine(work, name)));

        void WithWorkbench(string name, Action<MainWindow> action)
        {
            string home = Directory.CreateDirectory(Path.Combine(work, name)).FullName;
            string folder = Directory.CreateDirectory(Path.Combine(home, "project")).FullName;
            var project = new ProjectSession { Root = folder, Document = new() { Title = "TASK-041 绘图", Engine = "SiglusEngine" } };
            string image = WriteImage(folder, "project_body.png");
            project.Assets.Add(new()
            {
                Id = "project-image", Name = "project_body.png", Kind = "image", Category = "立绘",
                RawPath = image, PreviewPath = image, MediaExtension = ".png"
            });
            ProjectRepository.WriteAssetIndex(project);
            DataJson.Save(project.ProjectFile, project.Document);
            var window = new MainWindow(true, Path.Combine(home, "portable", "Data", "settings.json"))
                { ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            try
            {
                pump(window.OpenProjectAsync(folder));
                Click(window, "ComposerNavButton");
                Wait(window, () => Find<ListBox>(window, "PortraitCandidateList").Items.Count == 1, "项目立绘未成为候选。");
                action(window);
            }
            finally { if (window.IsVisible) window.Close(); }
        }
    }

    private static string WriteImage(string directory, string name)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [0, 0, 255, 255] }));
        return path;
    }

    private static PortraitBatchWindow OpenBatch(MainWindow window)
    {
        Click(window, "PortraitBatchButton");
        return window.OwnedWindows.OfType<PortraitBatchWindow>().Single();
    }

    private static void TypeText(TextBox box, string text)
    {
        var composition = new TextComposition(InputManager.Current, box, text);
        box.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, composition) { RoutedEvent = TextCompositionManager.TextInputEvent });
    }

    private static void SetBatchTask(PortraitBatchWindow window, string field, Task task) =>
        typeof(PortraitBatchWindow).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, task);

    private static T Find<T>(FrameworkElement root, string name) where T : FrameworkElement =>
        root.FindName(name) as T ?? throw new InvalidDataException("缺少控件 " + name);

    private static void Click(FrameworkElement root, string name)
    {
        var button = Find<Button>(root, name);
        Check(button.IsEnabled, "按钮未启用 " + name);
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
        Check(complete(), failure);
    }

    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }
}
