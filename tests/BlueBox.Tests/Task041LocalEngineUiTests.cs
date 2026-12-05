using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task041LocalEngineUiTests
{
    private static readonly TimeSpan TimeoutLimit = TimeSpan.FromSeconds(8);

    public static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-041 本地引擎启动错误在刷新后保留", () =>
            WithPage(root, pump, (page, catalog, manager) =>
            {
                var model = LocalTranslationCatalog.BuiltInModels[0];
                WriteGguf(catalog.GetModelFilePath(model));
                Directory.CreateDirectory(catalog.EngineDirectory);
                File.WriteAllBytes(catalog.EngineExecutablePath, "MZ"u8.ToArray());
                page.BindLocalEngine(catalog, manager);

                Click(ModelAction(page, model, "启动并启用"));
                pump(WaitUntilAsync(page, () => ModelAction(page, model, "启动并启用").IsEnabled));
                page.BindLocalEngine(catalog, manager);
                Check(Status(page).Contains("模拟引擎启动失败", StringComparison.Ordinal),
                    "刷新将引擎启动错误覆盖成了通用运行状态。");
            }, () => new LocalLlamaServerManager(null, (_, _, _, _, _) =>
                throw new IOException("模拟引擎启动失败。"))));

        test("TASK-041 移除模型提示在刷新后保留且原文件仍可读", () =>
            WithPage(root, pump, (page, catalog, manager) =>
            {
                string path = Path.Combine(catalog.PortableRoot, "outside-catalog.gguf");
                WriteGguf(path);
                var model = catalog.ImportCustomModel(path, "自定义测试模型");
                page.BindLocalEngine(catalog, manager);

                Click(ModelAction(page, model, "移除"));
                page.BindLocalEngine(catalog, manager);
                Check(catalog.FindById(model.Id) is null && LocalTranslationCatalog.HasGgufMagic(path),
                    "移除自定义模型失败或原文件被删除。");
                Check(Status(page).Contains("已从列表移除自定义模型", StringComparison.Ordinal),
                    "刷新将移除确认覆盖成了通用运行状态。");
            }));

        test("TASK-041 本地模型导入提示在刷新后保留", () =>
            WithPage(root, pump, (page, catalog, manager) =>
            {
                string path = Path.Combine(catalog.PortableRoot, "import-notice.gguf");
                WriteGguf(path);
                var import = typeof(TranslationSettingsPage).GetMethod("ImportLocalGgufFile", BindingFlags.Instance | BindingFlags.NonPublic);
                Check(import is not null, "缺少导入本地文件的执行入口。");
                import!.Invoke(page, [path]);
                page.BindLocalEngine(catalog, manager);

                Check(catalog.GetAllModels().Any(model => model.CustomFilePath == path) &&
                    Status(page).Contains("已导入本地模型", StringComparison.Ordinal),
                    "导入确认在刷新后消失或没有写入模型清单。");
            }));

        test("TASK-041 本地模型队列保持顺序、可移出候选并连续下载两项", () =>
            WithPage(root, pump, (page, catalog, manager) =>
            {
                var first = LocalTranslationCatalog.BuiltInModels[0];
                var removed = LocalTranslationCatalog.BuiltInModels[1];
                var last = LocalTranslationCatalog.BuiltInModels[2];
                var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var finishLast = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var calls = new List<string>();
                page.DownloadLocalModelAsync = async (activeCatalog, model, _, progress, token) =>
                {
                    calls.Add(model.Id);
                    progress(new(model.ExpectedBytes / 2, model.ExpectedBytes, 2 * 1024 * 1024, "测试镜像", "正在下载"));
                    await (model.Id == first.Id ? finishFirst.Task : finishLast.Task).WaitAsync(token);
                    WriteGguf(activeCatalog.GetModelFilePath(model));
                };

                Click(ModelAction(page, first, "下载并启用"));
                string expectedRate = $"{2.0:F1} MB/s";
                pump(WaitUntilAsync(page, () => page.LocalDownloadStatus?.Contains(expectedRate, StringComparison.Ordinal) == true));
                Click(ModelAction(page, removed, "加入下载队列"));
                page.UpdateLayout();
                Check(Descendants(Get<ItemsControl>(page, "LocalModelList")).OfType<TextBlock>()
                    .Any(text => text.Text == "排队中"), "加入队列后缺少排队徽章。");
                Click(ModelAction(page, last, "加入下载队列"));
                Click(ModelAction(page, removed, "移出队列"));
                Check(ModelAction(page, removed, "加入下载队列").IsEnabled &&
                    calls.SequenceEqual([first.Id]), "第二项在当前模型完成前已经启动或无法移出。");

                finishFirst.SetResult();
                pump(WaitUntilAsync(page, () => calls.Count == 2));
                Check(calls.SequenceEqual([first.Id, last.Id]) && manager.CurrentStatus.ModelId is null,
                    "队列顺序异常或下载之间启动了本地引擎。");
                finishLast.SetResult();
                pump(WaitUntilAsync(page, () => !page.HasActiveLocalOperations));
                Check(catalog.IsDownloaded(first) && catalog.IsDownloaded(last) && !catalog.IsDownloaded(removed) &&
                    page.LocalDownloadStatus is null && Status(page).Contains("下载队列已完成", StringComparison.Ordinal),
                    "队列收尾未正确更新文件、后台状态或完成提示。");
            }));

        test("TASK-041 暂停保留模型断点、清空下载队列与后台状态", () =>
            WithPage(root, pump, (page, catalog, manager) =>
            {
                var first = LocalTranslationCatalog.BuiltInModels[0];
                var queued = LocalTranslationCatalog.BuiltInModels[1];
                int calls = 0;
                byte[] partial = "GGUFpartial"u8.ToArray();
                string partPath = catalog.GetPartialFilePath(first);
                page.DownloadLocalModelAsync = async (_, model, _, progress, token) =>
                {
                    calls++;
                    Directory.CreateDirectory(catalog.ModelsDirectory);
                    File.WriteAllBytes(partPath, partial);
                    progress(new(partial.Length, model.ExpectedBytes, 0, "测试镜像", "正在下载"));
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                };

                Click(ModelAction(page, first, "下载并启用"));
                pump(WaitUntilAsync(page, () => File.Exists(partPath)));
                Click(ModelAction(page, queued, "加入下载队列"));
                Click(Get<Button>(page, "LocalPauseDownloadButton"));
                pump(WaitUntilAsync(page, () => !page.HasActiveLocalOperations));
                page.BindLocalEngine(catalog, manager);

                Check(calls == 1 && File.ReadAllBytes(partPath).SequenceEqual(partial) &&
                    ModelAction(page, queued, "下载并启用").IsEnabled &&
                    ModelAction(page, first, "继续下载并启用").IsEnabled && page.LocalDownloadStatus is null &&
                    Status(page).Contains("已暂停下载", StringComparison.Ordinal) &&
                    Status(page).Contains("下载队列已清空", StringComparison.Ordinal),
                    "暂停未保留断点或未恢复模型按钮、清除下载队列和后台状态。");
            }));

        test("TASK-041 等待本地启动取消完成时保留独立启动取消提示", () =>
        {
            using var finish = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            WithPage(root, pump, (page, catalog, manager) =>
            {
                var model = LocalTranslationCatalog.BuiltInModels[0];
                WriteGguf(catalog.GetModelFilePath(model));
                Directory.CreateDirectory(catalog.EngineDirectory);
                File.WriteAllBytes(catalog.EngineExecutablePath, "MZ"u8.ToArray());
                page.BindLocalEngine(catalog, manager);
                Click(ModelAction(page, model, "启动并启用"));
                try
                {
                    pump(entered.Task.WaitAsync(TimeoutLimit));
                    var closing = page.CancelAndWaitLocalOperationsAsync();
                    Check(page.HasActiveLocalOperations && !closing.IsCompleted, "正在启动时提前结束等待。");
                    finish.Set();
                    pump(closing.WaitAsync(TimeoutLimit));
                    Check(!page.HasActiveLocalOperations && Status(page).Contains("已取消启动本地引擎", StringComparison.Ordinal) &&
                        !Status(page).Contains("已暂停下载", StringComparison.Ordinal),
                        "取消启动被误标为暂停下载或提前完成。");
                }
                finally { finish.Set(); }
            }, () => new LocalLlamaServerManager(null, (_, _, _, _, _) =>
            {
                entered.TrySetResult();
                if (!finish.Wait(TimeoutLimit)) throw new TimeoutException("未触发取消启动。");
                throw new OperationCanceledException();
            }));
        });
    }

    private static void WithPage(string root, Action<Task> pump,
        Action<TranslationSettingsPage, LocalTranslationCatalog, LocalLlamaServerManager> run,
        Func<LocalLlamaServerManager>? createManager = null)
    {
        string portable = Directory.CreateDirectory(Path.Combine(root, "task041-local-page", Guid.NewGuid().ToString("N"))).FullName;
        var catalog = new LocalTranslationCatalog(portable);
        using var manager = createManager?.Invoke() ?? new LocalLlamaServerManager();
        var page = new TranslationSettingsPage();
        page.Bind(new TranslationSettingsStore(TranslationSettingsStore.GetDefaultPath(portable)), null, catalog, manager);
        var window = new Window
        {
            Content = page,
            Width = 920,
            Height = 720,
            ShowActivated = false,
            ShowInTaskbar = false,
        };
        try
        {
            window.Show();
            run(page, catalog, manager);
        }
        finally
        {
            try { pump(page.CancelAndWaitLocalOperationsAsync().WaitAsync(TimeoutLimit)); }
            finally
            {
                page.UnbindLocalEngine();
                window.Close();
            }
        }
    }

    private static async Task WaitUntilAsync(TranslationSettingsPage page, Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeoutLimit);
        await page.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, timeout.Token);
        while (!ready()) await Task.Delay(10, timeout.Token);
    }

    private static Button ModelAction(TranslationSettingsPage page, LocalModelEntry entry, string text)
    {
        page.UpdateLayout();
        var list = Get<ItemsControl>(page, "LocalModelList");
        return Descendants(list).OfType<Button>()
            .FirstOrDefault(button => Equals(button.Tag, entry.Id) && Equals(button.Content, text))
            ?? throw new InvalidDataException($"找不到模型 {entry.Id} 的「{text}」按钮。");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static T Get<T>(FrameworkElement root, string name) where T : DependencyObject =>
        root.FindName(name) as T ?? throw new InvalidDataException("缺少控件 " + name);

    private static void Click(Button button)
    {
        Check(button.IsEnabled && button.Visibility == Visibility.Visible, $"「{button.Content}」按钮不可操作。");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static string Status(TranslationSettingsPage page) => Get<TextBlock>(page, "LocalEngineStatusLabel").Text;

    private static void WriteGguf(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, "GGUF\x03\x00\x00\x00task041"u8.ToArray());
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
