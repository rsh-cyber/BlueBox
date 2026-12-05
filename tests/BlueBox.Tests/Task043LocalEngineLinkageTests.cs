using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task043LocalEngineLinkageTests
{
    internal const string ChildArgument = "--task043-ui-llama-child";
    private const string LocalPreset = "llama-server";
    private const string DefaultLocalUrl = "http://127.0.0.1:8080/v1";
    private const string MockServerModel = "task043-server-model";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(12);

    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-043 WPF 内置预设置顶并区分未打包、未下载与待启动状态", () =>
        {
            var fixture = new Fixture(root, "presets", bundled: false);
            using var manager = new LocalLlamaServerManager();
            fixture.WithPage(manager, pump, page =>
            {
                var presets = Get<ComboBox>(page, "TranslationPresetBox");
                presets.SelectedIndex = 0;
                Check(Equals(presets.SelectedValue, LocalPreset) &&
                    ItemText(presets, presets.SelectedItem).Contains("蓝匣内置离线引擎", StringComparison.Ordinal),
                    "内置 llama-server 预设未置顶或名称缺少蓝匣内置标识。");
                var probe = Get<Button>(page, "LocalCheckEngineButton");
                var models = Get<ComboBox>(page, "TranslationModelList");
                Check(ProviderHint(page).Contains("外部", StringComparison.Ordinal) && !probe.IsEnabled,
                    "引擎未打包时未引导外部服务或仍可点击自检。");
                Check(Get<TextBlock>(page, "FetchedModelsLabel").Text == "本地已安装 / 已拉取的模型",
                    "内置预设的模型列表标题未说明本地来源。");

                fixture.InstallEngine();
                page.BindLocalEngine(fixture.Catalog, manager);
                Check(probe.IsEnabled && !models.IsEnabled && models.Items.Count == 0 &&
                    ProviderHint(page).Contains("尚未下载或导入", StringComparison.Ordinal) &&
                    ProviderHint(page).Contains("检测引擎与显卡", StringComparison.Ordinal), "裸引擎状态提示不完整。");

                fixture.InstallModel();
                page.BindLocalEngine(fixture.Catalog, manager);
                Check(models.IsEnabled && models.Items.Count == 1 &&
                    ProviderHint(page).Contains("已有 1 个 GGUF 模型", StringComparison.Ordinal) &&
                    ProviderHint(page).Contains("待按需启动", StringComparison.Ordinal), "本地 GGUF 的待启动状态未同步。");

                var keyBox = Get<PasswordBox>(page, "TranslationApiKeyBox");
                keyBox.Password = "task043-unsaved-llama-key";
                presets.SelectedValue = "ollama";
                Check(Get<TextBlock>(page, "FetchedModelsLabel").Text == "已拉取的模型", "切换其它预设后沿用了离线模型标题。");
                Check(keyBox.Password.Length == 0, "切换预设后保留了前一个接口未保存的密钥输入。");
            });
        });

        test("TASK-043 WPF 刷新 GGUF 列表保留手动端点并持久化主动选择", () =>
        {
            var fixture = new Fixture(root, "local-model-list");
            var model = fixture.InstallModel();
            const string manualUrl = "http://127.0.0.1:48125/v1";
            fixture.Store.Save(new TranslationSettings { PresetId = LocalPreset, BaseUrl = manualUrl, Model = model.Id });
            using var manager = new LocalLlamaServerManager();
            fixture.WithPage(manager, pump, page =>
            {
                var models = Get<ComboBox>(page, "TranslationModelList");
                var modelBox = Get<TextBox>(page, "TranslationModelBox");
                var address = Get<TextBox>(page, "TranslationBaseUrlBox");
                Check(models.IsEnabled && models.Items.Count == 1, "已安装 GGUF 没有出现在下方模型列表。");
                page.BindLocalEngine(fixture.Catalog, manager);
                Check(modelBox.Text == model.Id && address.Text == manualUrl,
                    "刷新本地列表被动覆盖了手动模型或端点。");
                Click(page, "TranslationSaveSettingsButton");
                Check(string.IsNullOrEmpty(fixture.Store.Load().LocalModelId),
                    "手动回环服务被自动保存为托管模型。");

                modelBox.Text = "manual-model";
                page.BindLocalEngine(fixture.Catalog, manager);
                Check(modelBox.Text == "manual-model" && address.Text == manualUrl,
                    "更新已安装模型列表时自动填写了输入框。");
                models.SelectedIndex = -1;
                models.SelectedIndex = 0;
                Check(modelBox.Text == model.Id, "主动从下拉框选中时未填入本地模型 ID。");
                Click(page, "TranslationSaveSettingsButton");
                Check(fixture.Store.Load().LocalModelId == model.Id, "主动选择没有持久化托管模型标记。");

                modelBox.Text = "external-model";
                Click(page, "TranslationSaveSettingsButton");
                var saved = fixture.Store.Load();
                Check(saved.Model == "external-model" && string.IsNullOrEmpty(saved.LocalModelId),
                    "手动改写成其他模型后残留托管标记。");
            });
        });

        test("TASK-043 WPF 裸引擎可自检并在刷新后保留显卡与安装引导", () =>
        {
            var fixture = new Fixture(root, "probe-notice");
            using var manager = new LocalLlamaServerManager(null, null,
                probeStartInfoFactory: _ => Task043EngineProbeTests.CreateProbeProcess("devices"));
            fixture.WithPage(manager, pump, page =>
            {
                Click(page, "LocalCheckEngineButton");
                Check(page.HasActiveLocalOperations, "自检未纳入本地活动任务。");
                pump(WaitUntilAsync(page.Dispatcher, () => !page.HasActiveLocalOperations));
                string notice = LocalStatus(page);
                Check(notice.Contains("引擎自检通过", StringComparison.Ordinal) &&
                    notice.Contains("Vulkan0", StringComparison.Ordinal) &&
                    notice.Contains("下载或导入任意 GGUF 模型后即可离线翻译", StringComparison.Ordinal),
                    "自检未同时说明设备检测和下一步安装模型。");
                page.BindLocalEngine(fixture.Catalog, manager);
                Check(LocalStatus(page) == notice && Get<Button>(page, "LocalCheckEngineButton").IsEnabled,
                    "刷新状态丢失引擎自检结果或未恢复自检按钮。");
            });
        });

        test("TASK-043 WPF 主窗关闭取消自检并等待模拟引擎退出", () =>
        {
            var fixture = new Fixture(root, "close-probe");
            string pidFile = Path.Combine(fixture.Home, "probe.pid");
            using var manager = new LocalLlamaServerManager(null, null,
                probeStartInfoFactory: _ => Task043EngineProbeTests.CreateProbeProcess("hang", pidFile));
            var (window, page) = fixture.OpenMainWindow(manager);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            int processId = 0;
            try
            {
                Click(page, "LocalCheckEngineButton");
                pump(WaitUntilAsync(window.Dispatcher, () => (processId = ReadProcessId(pidFile)) > 0));
                Check(page.HasActiveLocalOperations && !Get<Button>(page, "LocalCheckEngineButton").IsEnabled,
                    "探测子进程运行时未标记活动或仍允许重复自检。");
                window.Close();
                Check(!closed.Task.IsCompleted, "主窗在自检清理前直接关闭。");
                pump(closed.Task.WaitAsync(TestTimeout));
                Check(!page.HasActiveLocalOperations && HasExited(processId), "关闭后仍有活动探测任务或子进程。");
            }
            finally
            {
                if (!closed.Task.IsCompleted)
                {
                    pump(page.CancelAndWaitLocalOperationsAsync().WaitAsync(TestTimeout));
                    if (!closed.Task.IsCompleted) window.Close();
                }
            }
        });

        test("TASK-043 WPF 测试连接启动本地模型并在切换预设后恢复动态端口", () =>
        {
            var fixture = new Fixture(root, "start-and-switch");
            var model = fixture.InstallModel();
            int starts = 0;
            using var manager = new LocalLlamaServerManager(null, (_, _, _, port, _) =>
            {
                Interlocked.Increment(ref starts);
                return StartMockLlama(port);
            });
            fixture.WithPage(manager, pump, page =>
            {
                var presets = Get<ComboBox>(page, "TranslationPresetBox");
                presets.SelectedValue = LocalPreset;
                var models = Get<ComboBox>(page, "TranslationModelList");
                var address = Get<TextBox>(page, "TranslationBaseUrlBox");
                var modelBox = Get<TextBox>(page, "TranslationModelBox");
                var keyBox = Get<PasswordBox>(page, "TranslationApiKeyBox");
                Check(models.Items.Count == 1 && !manager.IsRunning, "夹具未处于单模型待启动状态。");
                models.SelectedIndex = 0;
                keyBox.Password = "task043-unsaved-endpoint-key";
                Click(page, "TranslationTestButton");
                pump(WaitUntilAsync(page.Dispatcher, () => EndpointFinished(page)));
                var running = manager.CurrentStatus;
                Check(starts == 1 && running.IsRunning && running.ModelId == model.Id && running.BaseUrl != DefaultLocalUrl &&
                    address.Text == running.BaseUrl && modelBox.Text == model.Id &&
                    EndpointStatus(page).Contains("连接成功", StringComparison.Ordinal),
                    $"测试连接未通过实际回环请求验证托管服务。{EndpointStatus(page)}");
                Check(keyBox.Password.Length == 0, "自动切换到免密托管端点后仍保留此前的密钥输入。");
                Click(page, "TranslationSaveSettingsButton");
                Check(!TranslationSettingsStore.HasSavedApiKeyForEndpoint(fixture.Store.Load(), running.BaseUrl!, LocalPreset),
                    "保存自动启动后的设置时将旧密钥绑定到了免密托管端点。");
                Check(ProviderHint(page).Contains("运行中", StringComparison.Ordinal) &&
                    ProviderHint(page).Contains(model.DisplayName, StringComparison.Ordinal) &&
                    ProviderHint(page).Contains(running.AccelerationMode, StringComparison.Ordinal) &&
                    ProviderHint(page).Contains(running.BaseUrl!, StringComparison.Ordinal), "运行状态未同步到接口区域。");

                presets.SelectedValue = "ollama";
                presets.SelectedValue = LocalPreset;
                Check(address.Text == running.BaseUrl && modelBox.Text == model.Id, "切回内置预设丢失运行端口或模型。");
                address.Text = DefaultLocalUrl;
                Click(page, "TranslationTestButton");
                pump(WaitUntilAsync(page.Dispatcher, () => EndpointFinished(page)));
                Check(starts == 1 && address.Text == running.BaseUrl &&
                    EndpointStatus(page).Contains("连接成功", StringComparison.Ordinal), "运行中的检查未修复默认死端口或重复启动。");

                // A configured remote service remains authoritative even if the model ID matches.
                const string remote = "https://translation.example.invalid/v1";
                int remoteCalls = 0;
                page.CreateEndpointHandler = () => new EndpointHandler(request =>
                {
                    if (request.RequestUri?.ToString() == remote + "/models") Interlocked.Increment(ref remoteCalls);
                    return ModelsResponse();
                });
                address.Text = remote;
                Click(page, "TranslationTestButton");
                pump(WaitUntilAsync(page.Dispatcher, () => EndpointFinished(page)));
                Check(remoteCalls == 1 && address.Text == remote && starts == 1 &&
                    EndpointStatus(page).Contains("连接成功", StringComparison.Ordinal), "运行中误接管已手动配置的远端。");

                pump(manager.StopAsync().WaitAsync(TestTimeout));
                pump(WaitUntilAsync(page.Dispatcher, () => ProviderHint(page).Contains("待按需启动", StringComparison.Ordinal)));
                Check(models.IsEnabled && models.Items.Count == 1 && address.Text == remote,
                    "停止后本地模型列表或手动端点未保留。");
            });
        });

        test("TASK-043 WPF 默认端点拉取模型可自动启动并显示远端模型列表", () =>
        {
            var fixture = new Fixture(root, "fetch");
            var model = fixture.InstallModel();
            using var manager = new LocalLlamaServerManager(null, (_, _, _, port, _) => StartMockLlama(port));
            fixture.WithPage(manager, pump, page =>
            {
                Get<ComboBox>(page, "TranslationPresetBox").SelectedValue = LocalPreset;
                var modelBox = Get<TextBox>(page, "TranslationModelBox");
                Check(modelBox.Text.Length == 0, "被动填充偷偷改写了未选择模型的输入框。");
                Click(page, "TranslationFetchModelsButton");
                pump(WaitUntilAsync(page.Dispatcher, () => EndpointFinished(page)));
                var list = Get<ComboBox>(page, "TranslationModelList");
                Check(manager.IsRunning && Get<TextBox>(page, "TranslationBaseUrlBox").Text == manager.CurrentStatus.BaseUrl &&
                    modelBox.Text == model.Id && EndpointStatus(page).Contains("已拉取", StringComparison.Ordinal) &&
                    list.Items.Cast<object>().Any(item => ItemText(list, item).Contains(MockServerModel, StringComparison.Ordinal)),
                    $"拉取没有沿用启动的新地址、同步当前模型或显示服务返回的模型。{EndpointStatus(page)}");
            });
        });

        test("TASK-043 WPF 手动编辑接口后从上方启用模型仍可再次保存托管设置", () =>
        {
            var fixture = new Fixture(root, "enable-after-manual-url");
            var model = fixture.InstallModel();
            using var manager = new LocalLlamaServerManager(null, (_, _, _, port, _) => StartMockLlama(port));
            fixture.WithPage(manager, pump, page =>
            {
                Get<ComboBox>(page, "TranslationPresetBox").SelectedValue = LocalPreset;
                var address = Get<TextBox>(page, "TranslationBaseUrlBox");
                address.Text = "http://127.0.0.1:48125/v1";
                var keyBox = Get<PasswordBox>(page, "TranslationApiKeyBox");
                keyBox.Password = "task043-unsaved-manual-service-key";
                var endpointEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var endpointCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                page.CreateEndpointHandler = () => new EndpointHandler(async (_, token) =>
                {
                    endpointEntered.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        endpointCancelled.TrySetResult();
                        throw;
                    }
                    return ModelsResponse();
                });
                Click(page, "TranslationFetchModelsButton");
                pump(endpointEntered.Task.WaitAsync(TestTimeout));

                page.UpdateLayout();
                var start = Descendants(Get<ItemsControl>(page, "LocalModelList")).OfType<Button>()
                    .FirstOrDefault(button => Equals(button.Tag, model.Id) && Equals(button.Content, "启动并启用"))
                    ?? throw new InvalidDataException("找不到已下载模型的「启动并启用」按钮。");
                Click(start);
                pump(WaitUntilAsync(page.Dispatcher, () => !page.HasActiveLocalOperations));
                pump(endpointCancelled.Task.WaitAsync(TestTimeout));
                var running = manager.CurrentStatus;
                Check(running.IsRunning && address.Text == running.BaseUrl && keyBox.Password.Length == 0 &&
                    Get<TextBox>(page, "TranslationModelBox").Text == model.Id, "上方启用没有接管手动端点或清理其临时密钥。");
                var models = Get<ComboBox>(page, "TranslationModelList");
                Check(EndpointFinished(page) && models.Items.Count == 1 && ItemText(models, models.Items[0]) == model.Id,
                    "启用托管模型后没有恢复连接操作，或仍显示了旧接口的模型选项。");
                Click(page, "TranslationSaveSettingsButton");
                var settings = fixture.Store.Load();
                Check(settings.LocalModelId == model.Id && settings.BaseUrl == running.BaseUrl &&
                    !TranslationSettingsStore.HasSavedApiKeyForEndpoint(settings, running.BaseUrl!, LocalPreset),
                    "再次保存设置时丢失了上方刚启用的托管模型标记，或把手动接口的密钥关联到了托管端点。");
            });
        });

        test("TASK-043 WPF 默认端点无模型仍探测外部服务并补充安装引导", () =>
        {
            var fixture = new Fixture(root, "default-no-model");
            using var manager = new LocalLlamaServerManager(null, (_, _, _, _, _) => throw new InvalidOperationException("无 GGUF 时不应启动内置引擎。"));
            fixture.WithPage(manager, pump, page =>
            {
                Get<ComboBox>(page, "TranslationPresetBox").SelectedValue = LocalPreset;
                int attempts = 0;
                page.CreateEndpointHandler = () => new EndpointHandler(request =>
                {
                    if (request.RequestUri?.ToString() == DefaultLocalUrl + "/models") Interlocked.Increment(ref attempts);
                    throw new HttpRequestException("synthetic connection refused");
                });
                Click(page, "TranslationTestButton");
                pump(WaitUntilAsync(page.Dispatcher, () => EndpointFinished(page)));
                string status = EndpointStatus(page);
                Check(attempts > 0 && status.Contains("未检测到外部 llama-server 服务", StringComparison.Ordinal) &&
                    status.Contains("下载或导入至少一个 GGUF 模型", StringComparison.Ordinal) &&
                    status.Contains("检测引擎与显卡", StringComparison.Ordinal), $"默认端点失败提示不完整。{status}");

                page.CreateEndpointHandler = () => new EndpointHandler(request =>
                {
                    Check(request.RequestUri?.ToString() == DefaultLocalUrl + "/models", "成功外部请求的地址不正确。");
                    return ModelsResponse();
                });
                Click(page, "TranslationTestButton");
                pump(WaitUntilAsync(page.Dispatcher, () => EndpointFinished(page)));
                Check(!manager.IsRunning && EndpointStatus(page).Contains("连接成功", StringComparison.Ordinal),
                    "模型为空时拦截了可用的外部默认服务。");
            });
        });

        test("TASK-043 WPF 模型缺失及自检进行时提供明确提示且不发连接请求", () =>
        {
            var fixture = new Fixture(root, "missing-busy");
            string pidFile = Path.Combine(fixture.Home, "probe.pid");
            int calls = 0;
            using var manager = new LocalLlamaServerManager(null,
                (_, _, _, _, _) => throw new InvalidOperationException("忙碌或模型缺失时不应启动。"),
                probeStartInfoFactory: _ => Task043EngineProbeTests.CreateProbeProcess("hang", pidFile));
            fixture.WithPage(manager, pump, page =>
            {
                page.CreateEndpointHandler = () => new EndpointHandler(_ =>
                {
                    Interlocked.Increment(ref calls);
                    return ModelsResponse();
                });
                Get<ComboBox>(page, "TranslationPresetBox").SelectedValue = LocalPreset;
                var model = LocalTranslationCatalog.BuiltInModels[0];
                Get<TextBox>(page, "TranslationModelBox").Text = model.Id;
                Click(page, "TranslationTestButton");
                pump(WaitUntilAsync(page.Dispatcher, () => EndpointFinished(page)));
                Check(calls == 0 && EndpointStatus(page).Contains("尚未下载或文件缺失", StringComparison.Ordinal) &&
                    EndpointStatus(page).Contains(model.DisplayName, StringComparison.Ordinal), "明确匹配的缺失模型没有单独提示。");

                fixture.InstallModel();
                page.BindLocalEngine(fixture.Catalog, manager);
                Click(page, "LocalCheckEngineButton");
                pump(WaitUntilAsync(page.Dispatcher, () => ReadProcessId(pidFile) > 0));
                Click(page, "TranslationTestButton");
                pump(WaitUntilAsync(page.Dispatcher, () => EndpointFinished(page)));
                Check(calls == 0 && EndpointStatus(page).Contains("本地引擎正在执行其他操作", StringComparison.Ordinal),
                    "自检和自动启动冲突时未提示忙碌。");
            });
        });

        test("TASK-043 WPF 已保存手动回环服务即使匹配 GGUF 名也保持外部连接", () =>
        {
            var fixture = new Fixture(root, "manual-endpoint");
            var installed = fixture.InstallModel();
            const string manual = "http://127.0.0.1:48125/v1";
            fixture.Store.Save(new TranslationSettings { PresetId = LocalPreset, BaseUrl = manual, Model = "manual-server-model" });
            int starts = 0;
            using var manager = new LocalLlamaServerManager(null, (_, _, _, port, _) =>
            {
                Interlocked.Increment(ref starts);
                return StartMockLlama(port);
            });
            fixture.WithPage(manager, pump, page =>
            {
                int requests = 0;
                page.CreateEndpointHandler = () => new EndpointHandler(request =>
                {
                    if (request.RequestUri?.ToString() == manual + "/models") Interlocked.Increment(ref requests);
                    return ModelsResponse();
                });
                Get<TextBox>(page, "TranslationModelBox").Text = installed.Id;
                Click(page, "TranslationTestButton");
                pump(WaitUntilAsync(page.Dispatcher, () => EndpointFinished(page)));
                Check(requests == 1 && starts == 0 && !manager.IsRunning && Get<TextBox>(page, "TranslationBaseUrlBox").Text == manual &&
                    EndpointStatus(page).Contains("连接成功", StringComparison.Ordinal), "明确保存的外部回环服务被托管引擎接管。");
                Click(page, "TranslationSaveSettingsButton");
                Check(string.IsNullOrEmpty(fixture.Store.Load().LocalModelId), "手动修改模型名称时把外部回环地址保存成托管模式。");

                page.CreateEndpointHandler = null;
                Get<ComboBox>(page, "TranslationModelList").SelectedIndex = 0;
                Click(page, "TranslationTestButton");
                pump(WaitUntilAsync(page.Dispatcher, () => EndpointFinished(page)));
                Check(requests == 1 && starts == 1 && manager.IsRunning &&
                    Get<TextBox>(page, "TranslationBaseUrlBox").Text == manager.CurrentStatus.BaseUrl &&
                    EndpointStatus(page).Contains("连接成功", StringComparison.Ordinal), "主动选择已安装模型后未改用托管引擎。");
            });
        });

        test("TASK-043 WPF 主窗关闭取消并等待下方测试触发的自动启动", () =>
        {
            var fixture = new Fixture(root, "cancel-bottom-start");
            fixture.InstallModel();
            using var releaseStart = new ManualResetEventSlim();
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var manager = new LocalLlamaServerManager(null, (_, _, _, port, _) =>
            {
                entered.TrySetResult();
                if (!releaseStart.Wait(TestTimeout)) throw new TimeoutException("夹具没有释放自动启动。");
                return StartMockLlama(port);
            });
            var (window, page) = fixture.OpenMainWindow(manager);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            window.Closed += (_, _) => closed.TrySetResult();
            try
            {
                Get<ComboBox>(page, "TranslationPresetBox").SelectedValue = LocalPreset;
                Click(page, "TranslationTestButton");
                pump(entered.Task.WaitAsync(TestTimeout));
                window.Close();
                Check(!closed.Task.IsCompleted, "自动启动尚未清理，主窗已关闭。");
                releaseStart.Set();
                pump(closed.Task.WaitAsync(TestTimeout));
                Check(!manager.IsRunning && !page.HasActiveLocalOperations, "关闭后残留了底部自动启动的进程或任务。");
            }
            finally
            {
                releaseStart.Set();
                if (!closed.Task.IsCompleted)
                {
                    pump(page.CancelAndWaitLocalOperationsAsync().WaitAsync(TestTimeout));
                    if (!closed.Task.IsCompleted) window.Close();
                }
            }
        });
    }

    private sealed class Fixture
    {
        internal Fixture(string root, string name, bool bundled = true)
        {
            Home = Directory.CreateDirectory(Path.Combine(root, "task043-ui-" + name, Guid.NewGuid().ToString("N"))).FullName;
            Catalog = new LocalTranslationCatalog(Home);
            Store = new TranslationSettingsStore(TranslationSettingsStore.GetDefaultPath(Home));
            if (bundled) InstallEngine();
        }

        internal string Home { get; }
        internal LocalTranslationCatalog Catalog { get; }
        internal TranslationSettingsStore Store { get; }

        internal void InstallEngine()
        {
            Directory.CreateDirectory(Catalog.EngineDirectory);
            File.WriteAllBytes(Catalog.EngineExecutablePath, "MZ"u8.ToArray());
        }

        internal LocalModelEntry InstallModel()
        {
            var model = LocalTranslationCatalog.BuiltInModels[0];
            Directory.CreateDirectory(Catalog.ModelsDirectory);
            File.WriteAllBytes(Catalog.GetModelFilePath(model), "GGUF\x03\x00\x00\x00task043"u8.ToArray());
            return model;
        }

        internal void WithPage(LocalLlamaServerManager manager, Action<Task> pump, Action<TranslationSettingsPage> action)
        {
            var page = new TranslationSettingsPage();
            page.Bind(Store, null, Catalog, manager);
            var window = new Window { Width = 920, Height = 760, ShowActivated = false, ShowInTaskbar = false, Content = page };
            try
            {
                window.Show();
                action(page);
            }
            finally
            {
                try { pump(page.CancelAndWaitLocalOperationsAsync().WaitAsync(TestTimeout)); }
                finally
                {
                    page.UnbindLocalEngine();
                    window.Close();
                }
            }
        }

        internal (MainWindow Window, TranslationSettingsPage Page) OpenMainWindow(LocalLlamaServerManager manager)
        {
            var window = new MainWindow(true, Path.Combine(Home, "Data", "settings.json"))
            {
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            try
            {
                window.Show();
                Click(window, "NavTranslationSettings");
                var page = Get<TranslationSettingsPage>(window, "TranslationSettingsView");
                page.BindLocalEngine(Catalog, manager);
                return (window, page);
            }
            catch
            {
                window.Close();
                throw;
            }
        }
    }

    private static ProcessStartInfo StartMockLlama(int port)
    {
        string host = Environment.ProcessPath ?? throw new InvalidOperationException("找不到测试宿主。");
        var info = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(Task043LocalEngineLinkageTests).Assembly.Location);
        info.ArgumentList.Add(ChildArgument);
        info.ArgumentList.Add(port.ToString(CultureInfo.InvariantCulture));
        return info;
    }

    internal static int RunChild(string[] args)
    {
        if (args.Length != 2 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out int port))
            return 2;
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        while (true)
        {
            using var socket = listener.AcceptTcpClient();
            socket.ReceiveTimeout = 4000;
            socket.SendTimeout = 4000;
            try
            {
                using var stream = socket.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                string? request = reader.ReadLine();
                if (request is null) continue;
                bool hasAuthorization = false;
                for (int n = 0; n < 64 && reader.ReadLine() is { Length: > 0 } header; n++)
                    hasAuthorization |= header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase);

                string? response = request switch
                {
                    var value when value.StartsWith("GET /health ", StringComparison.Ordinal) => """{"status":"ok"}""",
                    var value when value.StartsWith("GET /v1/models ", StringComparison.Ordinal) => ModelPayload,
                    _ => null,
                };
                string status = response is null ? "404 Not Found" : "200 OK";
                if (hasAuthorization)
                {
                    status = "401 Unauthorized";
                    response = """{"error":"managed endpoint received unexpected Authorization"}""";
                }
                byte[] payload = Encoding.UTF8.GetBytes(response ?? """{"error":"unknown fixture route"}""");
                stream.Write(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n"));
                stream.Write(payload);
                stream.Flush();
            }
            catch (IOException) { }
        }
    }

    private static int ReadProcessId(string file)
    {
        try { return int.TryParse(File.ReadAllText(file), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) ? pid : 0; }
        catch (IOException) { return 0; }
    }

    private static bool HasExited(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return process.HasExited; }
        catch (ArgumentException) { return true; }
    }

    private static string ModelPayload => $$"""{"data":[{"id":"{{MockServerModel}}"}]}""";

    private static HttpResponseMessage ModelsResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(ModelPayload, Encoding.UTF8, "application/json"),
    };

    private sealed class EndpointHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    {
        internal EndpointHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
            : this((request, _) => Task.FromResult(response(request))) { }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return response(request, cancellationToken);
        }
    }

    private static async Task WaitUntilAsync(Dispatcher dispatcher, Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TestTimeout);
        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle, timeout.Token);
        while (!ready()) await Task.Delay(10, timeout.Token);
    }

    private static T Get<T>(FrameworkElement parent, string name) where T : DependencyObject =>
        parent.FindName(name) as T ?? throw new InvalidDataException("缺少控件 " + name);

    private static void Click(FrameworkElement parent, string name) => Click(Get<Button>(parent, name));

    private static void Click(Button button)
    {
        Check(button.IsEnabled && button.Visibility == Visibility.Visible, $"「{button.Content}」按钮不可操作。");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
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

    private static string ItemText(ComboBox box, object? item)
    {
        if (item is null) return "";
        return (box.DisplayMemberPath.Length == 0 ? item : item.GetType().GetProperty(box.DisplayMemberPath)?.GetValue(item))
            ?.ToString() ?? "";
    }

    private static string ProviderHint(TranslationSettingsPage page) => Get<TextBlock>(page, "TranslationProviderHint").Text;

    private static string LocalStatus(TranslationSettingsPage page) => Get<TextBlock>(page, "LocalEngineStatusLabel").Text;

    private static string EndpointStatus(TranslationSettingsPage page) => Get<TextBlock>(page, "TranslationStatusLabel").Text;

    private static bool EndpointFinished(TranslationSettingsPage page) =>
        Get<Button>(page, "TranslationTestButton").IsEnabled &&
        !EndpointStatus(page).StartsWith("正在", StringComparison.Ordinal);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
