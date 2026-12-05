using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class Task038LocalEngineTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    internal static void RunCore(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task038-local-engine", Guid.NewGuid().ToString("N"));

        test("TASK-038 内置模型清单包含魔搭优先源、校验值与自定义 GGUF 导入校验", () =>
        {
            string portable = Directory.CreateDirectory(Path.Combine(work, "catalog")).FullName;
            var catalog = new LocalTranslationCatalog(portable);

            Check(LocalTranslationCatalog.BuiltInModels.Count == 3, "推荐模型数量应为 3 个。");
            foreach (var model in LocalTranslationCatalog.BuiltInModels)
            {
                Check(model.ExpectedBytes > 100_000_000L &&
                    model.ExpectedSha256.Length == 64 &&
                    model.ExpectedSha256.All(Uri.IsHexDigit) &&
                    model.Sources.Count >= 2,
                    $"内置模型 {model.Id} 缺少有效体积、SHA-256 或备选镜像。");
            }
            var qwen = catalog.FindById("qwen2.5-3b-instruct")!;
            var hymt = catalog.FindById("hy-mt1.5-1.8b")!;
            var sakura = catalog.FindById("sakura-1.5b-qwen2.5-v1.0")!;
            Check(qwen.Sources[0].Url.StartsWith("https://modelscope.cn/", StringComparison.Ordinal) &&
                hymt.Sources[0].Url.StartsWith("https://modelscope.cn/", StringComparison.Ordinal) &&
                sakura.RecommendedPromptPreset == "sakura-v1.5",
                "魔搭官源优先级或 Sakura 推荐模板不正确。");

            // 拒绝非 GGUF 魔数文件
            string fakeGguf = Path.Combine(work, "fake.gguf");
            File.WriteAllBytes(fakeGguf, "NOTG1234"u8.ToArray());
            Reject<InvalidDataException>(() => catalog.ImportCustomModel(fakeGguf));

            // 合法 GGUF 导入、持久化与移除（不删外部原件）
            string realGguf = Path.Combine(work, "Sakura-7B-custom.gguf");
            File.WriteAllBytes(realGguf, "GGUF\x03\x00\x00\x00payload"u8.ToArray());
            var imported = catalog.ImportCustomModel(realGguf);
            Check(!imported.IsBuiltIn && imported.RecommendedPromptPreset == "sakura-v1.5" && catalog.IsDownloaded(imported),
                "合法 GGUF 自定义导入失败。");

            var reloaded = new LocalTranslationCatalog(portable);
            Check(reloaded.GetAllModels().Count == 4 && reloaded.FindById(imported.Id) != null,
                "自定义 GGUF 清单未能持久化。");

            reloaded.RemoveOrDeleteModel(imported);
            Check(reloaded.GetAllModels().Count == 3 && File.Exists(realGguf),
                "移除自定义模型时误删了用户外部原文件或未更新清单。");
        });

        test("TASK-038 本地模型下载器支持镜像回退、HTTP Range 断点续传与 SHA-256 强校验", () =>
        {
            RunAsync(async () =>
            {
                string portable = Directory.CreateDirectory(Path.Combine(work, "downloader")).FullName;
                var catalog = new LocalTranslationCatalog(portable);

                byte[] payload = new byte[128 * 1024];
                "GGUF"u8.CopyTo(payload);
                for (int i = 4; i < payload.Length; i++) payload[i] = (byte)(i * 31 + 7);
                string sha256 = Convert.ToHexStringLower(SHA256.HashData(payload));

                var model = new LocalModelEntry(
                    "test-local-model",
                    "测试本地模型",
                    "desc",
                    "test-local.gguf",
                    payload.Length,
                    sha256,
                    "sakura-v1.5",
                    [
                        new("主镜像", "https://mirror1.test/model.gguf", true),
                        new("备选镜像", "https://mirror2.test/model.gguf", true),
                    ]);

                // 预先写入前 40 KiB 模拟暂停后的 .part 断点文件
                Directory.CreateDirectory(catalog.ModelsDirectory);
                string partPath = catalog.GetPartialFilePath(model);
                const int resumeOffset = 40 * 1024;
                File.WriteAllBytes(partPath, payload[..resumeOffset]);

                bool hitMirror1 = false, hitMirror2WithRange = false;
                using var downloader = new LocalModelDownloader(Handler(req =>
                {
                    if (req.RequestUri!.Host == "mirror1.test")
                    {
                        hitMirror1 = true;
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                    }
                    Check(req.Headers.Range?.Ranges.FirstOrDefault()?.From == resumeOffset,
                        "断点续传未携带正确的 Range 偏移。");
                    hitMirror2WithRange = true;
                    var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent(payload[resumeOffset..])
                    };
                    resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(resumeOffset, payload.Length - 1, payload.Length);
                    return Task.FromResult(resp);
                }), stallTimeout: TimeSpan.FromSeconds(5), firstRetryDelay: TimeSpan.Zero);

                var stages = new List<string>();
                string path = await downloader.DownloadAsync(catalog, model, preferDomesticMirror: true,
                    p => stages.Add(p.Stage), CancellationToken.None);
                Check(hitMirror1 && hitMirror2WithRange && File.Exists(path) && !File.Exists(partPath) &&
                    File.ReadAllBytes(path).SequenceEqual(payload) &&
                    stages.Any(s => s.Contains("SHA-256", StringComparison.Ordinal)),
                    "镜像回退、Range 续传或 SHA-256 落盘未按预期完成。");

                // 损坏的 SHA-256 必须拒绝并清理 .part 文件
                var corruptModel = model with { Id = "corrupt-model", FileName = "corrupt.gguf", ExpectedSha256 = new string('0', 64) };
                using var badDownloader = new LocalModelDownloader(Handler(_ =>
                    Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) })));
                await ThrowsAsync<InvalidDataException>(() =>
                    badDownloader.DownloadAsync(catalog, corruptModel, true, null, CancellationToken.None));
                Check(!File.Exists(catalog.GetModelFilePath(corruptModel)) && !File.Exists(catalog.GetPartialFilePath(corruptModel)),
                    "校验失败的损坏模型未清理临时文件。");
            });
        });

        test("TASK-038 LocalLlamaServerManager 支持 GPU 失败自动回退 CPU、回环翻译与干净停机", () =>
        {
            RunAsync(async () =>
            {
                string portable = Directory.CreateDirectory(Path.Combine(work, "manager")).FullName;
                var catalog = new LocalTranslationCatalog(portable);
                Directory.CreateDirectory(catalog.EngineDirectory);
                File.WriteAllBytes(catalog.EngineExecutablePath, "MZ"u8.ToArray());

                string modelPath = Path.Combine(work, "mock-sakura.gguf");
                File.WriteAllBytes(modelPath, "GGUF\x03\x00\x00\x00test"u8.ToArray());
                var entry = catalog.ImportCustomModel(modelPath, "Mock Sakura");

                int gpuAttempts = 0, cpuAttempts = 0;
                using var manager = new LocalLlamaServerManager(null, (_, _, _, port, useGpu) =>
                {
                    if (useGpu) gpuAttempts++; else cpuAttempts++;
                    string exe = Environment.ProcessPath!;
                    var psi = new ProcessStartInfo
                    {
                        FileName = exe,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                    };
                    if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                        psi.ArgumentList.Add(typeof(Task038LocalEngineTests).Assembly.Location);
                    psi.ArgumentList.Add("--task038-mock-llama");
                    psi.ArgumentList.Add(port.ToString());
                    psi.ArgumentList.Add(useGpu ? "fail-gpu" : "serve-cpu");
                    return psi;
                });

                var status = await manager.StartAsync(catalog, entry, CancellationToken.None, TimeSpan.FromSeconds(10));
                Check(gpuAttempts == 1 && cpuAttempts == 1 && status.IsRunning &&
                    status.AccelerationMode.Contains("CPU", StringComparison.Ordinal) &&
                    status.BaseUrl!.StartsWith("http://127.0.0.1:", StringComparison.Ordinal),
                    "GPU 启动失败后未自动回退 CPU 模式运行。");

                // 实际通过 OpenAiCompatibleTranslator 连通托管中的回环服务
                using var translator = new OpenAiCompatibleTranslator(new TranslationSettings
                {
                    PresetId = "llama-server",
                    BaseUrl = status.BaseUrl!,
                    Model = entry.Id,
                    Stream = false
                });
                string translated = await translator.TranslateAsync(new("おはよう", "夏生"), null, CancellationToken.None);
                Check(translated == "本地离线译文", "托管本地服务翻译返回异常：" + translated);

                await manager.StopAsync();
                Check(!manager.IsRunning, "停止本地引擎后状态未归零。");
            });
        });
    }

    internal static void RunDesktop(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-038 WPF 翻译设置页展示本地离线引擎管理卡片、默认魔搭源并支持导入自定义 GGUF", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "task038-desktop")).FullName;
            string settingsFile = Path.Combine(home, "Data", "settings.json");
            Directory.CreateDirectory(Path.Combine(home, "tools", "llama"));
            File.WriteAllBytes(Path.Combine(home, "tools", "llama", "llama-server.exe"), "MZ"u8.ToArray());

            var window = new MainWindow(true, settingsFile) { ShowActivated = false, ShowInTaskbar = false };
            try
            {
                window.Show();
                Click(window, "NavTranslationSettings");
                window.UpdateLayout();
                pump(window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render).Task);
                var page = Get<FrameworkElement>(window, "TranslationSettingsView");
                Check(Get<FrameworkElement>(page, "LocalOfflineEngineCard").IsVisible, "本地离线引擎管理卡片未显示。");
                Check(Get<TextBlock>(page, "LocalEnginePresenceLabel").Text.Contains("已就绪", StringComparison.Ordinal),
                    "未能检测到内置 llama-server.exe。");
                Check(Equals(Get<ComboBox>(page, "LocalMirrorSourceBox").SelectedValue, "domestic"),
                    "下载源默认应优先魔搭社区 / 国内镜像。");

                var list = Get<ItemsControl>(page, "LocalModelList");
                Check(list.Items.Count == 3, $"内置推荐模型列表数量异常：{list.Items.Count}。");

                // 导入自定义 GGUF 后重新绑定设置页应展示 4 项
                string gguf = Path.Combine(home, "my-sakura-7b.gguf");
                File.WriteAllBytes(gguf, "GGUF\x03\x00\x00\x00demo"u8.ToArray());
                new LocalTranslationCatalog(home).ImportCustomModel(gguf);
                Click(window, "NavHelp");
                Click(window, "NavTranslationSettings");
                Check(list.Items.Count == 4, $"导入自定义 GGUF 后列表未刷新为 4 项：{list.Items.Count}。");
            }
            finally { window.Close(); }
        });
    }

    public static int RunMockLlama(string[] args)
    {
        if (args.Length < 3 || !int.TryParse(args[1], out int port)) return 2;
        if (args[2] == "fail-gpu")
        {
            Console.Error.WriteLine("ggml_vulkan: simulated GPU OOM");
            return 1;
        }
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        while (true)
        {
            using var client = listener.AcceptTcpClient();
            using var stream = client.GetStream();
            var header = new List<byte>();
            var b = new byte[1];
            while (header.Count < 16384 && stream.Read(b, 0, 1) == 1)
            {
                header.Add(b[0]);
                if (header.Count >= 4 && header[^4] == 13 && header[^3] == 10 && header[^2] == 13 && header[^1] == 10) break;
            }
            string req = Encoding.ASCII.GetString(header.ToArray());
            if (req.StartsWith("POST ", StringComparison.Ordinal))
            {
                var headers = req.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                string? cl = headers.FirstOrDefault(h => h.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                if (cl != null && int.TryParse(cl["Content-Length:".Length..].Trim(), out int len) && len > 0)
                {
                    byte[] sink = new byte[len];
                    stream.ReadExactly(sink);
                }
                else if (headers.Any(h => h.Contains("chunked", StringComparison.OrdinalIgnoreCase)))
                {
                    var lineBuf = new List<byte>();
                    while (true)
                    {
                        lineBuf.Clear();
                        while (stream.Read(b, 0, 1) == 1)
                        {
                            if (b[0] == 10 && lineBuf.Count > 0 && lineBuf[^1] == 13) break;
                            lineBuf.Add(b[0]);
                        }
                        string sizeText = Encoding.ASCII.GetString(lineBuf.ToArray(), 0, Math.Max(0, lineBuf.Count - 1)).Split(';')[0].Trim();
                        int chunkLen = int.Parse(sizeText, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
                        if (chunkLen == 0)
                        {
                            byte[] crlf = new byte[2];
                            stream.ReadExactly(crlf);
                            break;
                        }
                        byte[] sink = new byte[chunkLen + 2];
                        stream.ReadExactly(sink);
                    }
                }
            }
            string body = req.StartsWith("GET /health ", StringComparison.Ordinal)
                ? """{"status":"ok"}"""
                : """{"choices":[{"index":0,"finish_reason":"stop","message":{"role":"assistant","content":"本地离线译文"}}]}""";
            byte[] payload = Encoding.UTF8.GetBytes(body);
            byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
            stream.Write(head);
            stream.Write(payload);
            stream.Flush();
            client.Client.Shutdown(SocketShutdown.Send);
        }
    }

    private static void RunAsync(Func<Task> action) => action().WaitAsync(TestTimeout).GetAwaiter().GetResult();

    private static HttpMessageHandler Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) => new StubHandler(respond);

    private static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T ex) { return ex; }
        throw new InvalidDataException("Expected exception " + typeof(T).Name);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidDataException("Expected exception " + typeof(T).Name);
    }

    private static T Get<T>(FrameworkElement parent, string name) where T : DependencyObject =>
        parent.FindName(name) is T value ? value : throw new InvalidDataException("缺少控件 " + name);

    private static void Click(FrameworkElement parent, string name) =>
        Get<Button>(parent, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }
}
