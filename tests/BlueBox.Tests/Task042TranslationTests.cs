using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task042TranslationTests
{
    private static readonly TranslationRequest Request = new("翻訳をお願いします", "");
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    internal static void Run(string root, Action<string, Action> test)
    {
        Add("DeepL 解码占位符之外的 XML，原样保留术语实体", async () =>
        {
            using var translator = new DeepLTranslator(Settings("deepl-free"), "fixture-key", AsyncHandler(async request =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync().ConfigureAwait(false));
                Check(body.RootElement.GetProperty("tag_handling").GetString() == "xml", "DeepL 未进入 XML 模式。");
                Check(body.RootElement.GetProperty("text")[0].GetString() == "&lt;話 <x id=\"0\"/> &amp;&gt;", "术语未正确变成占位符。");
                return Json(JsonSerializer.Serialize(new
                {
                    translations = new[] { new { text = "&lt;译文 &quot;<x id='0' />&quot; &amp; &gt;" } }
                }));
            }));
            const string term = "保留&nbsp;&lt;&amp;&quot;&gt;&#39;";
            var deltas = new List<string>();
            string result = await translator.TranslateAsync(new("<話 用語 &>", "", Glossary: [new("用語", term)]), deltas.Add, default);
            Check(result == $"<译文 \"{term}\" & >" && deltas.SequenceEqual([result]),
                "术语内的实体被解码，或外围译文没有解码。");
        });

        test("TASK-042 ITextTranslator 明确实现 IDisposable", () =>
        {
            Check(typeof(IDisposable).IsAssignableFrom(typeof(ITextTranslator)), "接口调用方无法按 IDisposable 使用翻译器。");
            var handler = Handler(_ => Completion());
            ITextTranslator translator = TextTranslationEngine.CreateTranslator(Settings(), handler: handler);
            translator.Dispose();
            Check(handler.IsDisposed, "释放翻译器未同步释放其 HTTP 处理器。");
        });

        Add("OpenAI 等待超过 3 秒的 Retry-After 后成功重试", async () =>
        {
            int calls = 0;
            var waits = new List<TimeSpan>();
            using var translator = new OpenAiCompatibleTranslator(Settings(), handler: Handler(_ =>
                ++calls == 1 ? Status(HttpStatusCode.ServiceUnavailable, retryAfterSeconds: 4) : Completion()))
            {
                RequestDelayAsync = (delay, _) => { waits.Add(delay); return Task.CompletedTask; }
            };
            Check(await translator.TranslateAsync(Request, null, default) == "已翻译" && calls == 2,
                "翻译器未按 Retry-After 重试。");
            Check(waits.SequenceEqual([TimeSpan.FromSeconds(4)]), "重连没有等待要求的 Retry-After 时间。");
        });

        Add("DeepL 按 30 秒上限和剩余请求预算限制 Retry-After", async () =>
        {
            foreach (int budget in new[] { 90, 5 })
            {
                int calls = 0;
                var waits = new List<TimeSpan>();
                using var translator = new DeepLTranslator(Settings("deepl-free") with { TimeoutSeconds = budget }, "fixture-key", Handler(_ =>
                    ++calls == 1 ? Status(HttpStatusCode.TooManyRequests, retryAfterSeconds: 60) : Json("""{"translations":[{"text":"译文"}]}""")))
                {
                    RequestDelayAsync = (delay, _) => { waits.Add(delay); return Task.CompletedTask; }
                };
                Check(await translator.TranslateAsync(Request, null, default) == "译文" && calls == 2 && waits.Count == 1,
                    "DeepL 未按 Retry-After 重试。");
                Check(budget == 90 ? waits[0] == TimeSpan.FromSeconds(30) : waits[0] > TimeSpan.Zero && waits[0] <= TimeSpan.FromSeconds(5),
                    "DeepL 的回退等待超过了 30 秒上限或原有请求预算。");
            }
        });

        Add("OpenAI 请求头前的临时网络断开受同一重试上限约束", async () =>
        {
            int calls = 0;
            using var translator = new OpenAiCompatibleTranslator(Settings(), handler: Handler(_ => ++calls switch
            {
                1 => throw Disconnected(),
                2 => Status(HttpStatusCode.BadGateway),
                _ => Completion()
            }));
            Check(await translator.TranslateAsync(Request, null, default) == "已翻译" && calls == 3,
                "请求头前断开未与 HTTP 状态一起重试。");

            calls = 0;
            using var failing = new OpenAiCompatibleTranslator(Settings(), handler: Handler(_ =>
            {
                calls++;
                throw Disconnected();
            }));
            var error = await ThrowsAsync<TranslationProviderException>(() => failing.TranslateAsync(Request, null, default));
            Check(calls == 3 && !error.Message.Contains("fixture", StringComparison.Ordinal),
                "超过两次重试或暴露了内部连接错误。");
        });

        Add("OpenAI 已接收流式译文后连接中断不会重复请求", async () =>
        {
            int calls = 0;
            using var translator = new OpenAiCompatibleTranslator(Settings() with { Stream = true }, handler: Handler(_ =>
            {
                calls++;
                var content = new StreamContent(new BrokenBody());
                content.Headers.ContentType = new("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }));
            var deltas = new List<string>();
            await ThrowsAsync<TranslationProviderException>(() => translator.TranslateAsync(Request, deltas.Add, default));
            Check(calls == 1 && string.Concat(deltas) == "可见译文", "中断后重复提交或丢失已经发布的译文片段。");
        });

        Add("OpenAI 永久认证或 TLS 错误直接失败", async () =>
        {
            foreach (bool tls in new[] { true, false })
            {
                int calls = 0;
                using var translator = new OpenAiCompatibleTranslator(Settings(), handler: Handler(_ =>
                {
                    calls++;
                    if (tls) throw new HttpRequestException(HttpRequestError.SecureConnectionError, "fixture certificate error");
                    return Status(HttpStatusCode.Unauthorized);
                }));
                await ThrowsAsync<TranslationProviderException>(() => translator.TranslateAsync(Request, null, default));
                Check(calls == 1, "永久错误不应消耗后续请求。");
            }
        });

        Add("DeepL、百度、腾讯和 MyMemory 重试头前连接错误", async () =>
        {
            foreach (var (provider, json) in new[]
            {
                ("deepl-free", """{"translations":[{"text":"译文"}]}"""),
                ("baidu", """{"trans_result":[{"dst":"译文"}]}"""),
                ("tencent", """{"Response":{"TargetText":"译文"}}"""),
                ("mymemory", """{"responseData":{"translatedText":"译文"},"responseStatus":200}""")
            })
            {
                int calls = 0;
                using var translator = TextTranslationEngine.CreateTranslator(Settings(provider), "fixture-key", Handler(_ =>
                {
                    if (++calls == 1) throw Disconnected();
                    return Json(json);
                }));
                Check(await translator.TranslateAsync(Request, null, default) == "译文" && calls == 2,
                    provider + " 未重试请求头之前的临时断开。");
            }
        });

        Add("LibreTranslate 繁中回退保留两次 HTTP 重试机会", async () =>
        {
            var targets = new List<string>();
            using var translator = new LibreTranslateTranslator(Settings("libretranslate") with { TargetLanguage = "zh-Hant" },
                handler: AsyncHandler(async request =>
                {
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync().ConfigureAwait(false));
                    targets.Add(body.RootElement.GetProperty("target").GetString()!);
                    return targets.Count switch
                    {
                        1 => Status(HttpStatusCode.BadRequest),
                        2 => Status(HttpStatusCode.ServiceUnavailable),
                        3 => Status(HttpStatusCode.BadGateway),
                        _ => Json("""{"translatedText":"译文"}""")
                    };
                }));
            Check(await translator.TranslateAsync(Request, null, default) == "译文" &&
                targets.SequenceEqual(["zt", "zh", "zh", "zh"]), "zt 到 zh 的协议回退消耗了网络重试次数。");
        });

        Add("LibreTranslate 语言列表可从响应头前断开恢复", async () =>
        {
            int calls = 0;
            using var translator = new LibreTranslateTranslator(Settings("libretranslate"), handler: Handler(request =>
            {
                Check(request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/languages", "语言查询路径错误。");
                if (++calls == 1) throw Disconnected();
                return Json("""[{"code":"zh","name":"Chinese"}]""");
            }));
            await translator.TestConnectionAsync(default);
            Check(calls == 2, "LibreTranslate 测试连接未复用头前重试。");
        });

        Add("MyMemory 分块遵循配置的请求间隔并保留顺序", async () =>
        {
            var events = new List<string>();
            int calls = 0;
            using var translator = new MyMemoryTranslator(Settings("mymemory") with { AppId = "", RequestIntervalMs = 200 }, Handler(_ =>
            {
                events.Add("send");
                return Json(JsonSerializer.Serialize(new { responseData = new { translatedText = (++calls).ToString() } }));
            }))
            {
                RequestDelayAsync = (delay, _) =>
                {
                    Check(delay == TimeSpan.FromMilliseconds(200), "MyMemory 未使用所设分块间隔。");
                    events.Add("wait");
                    return Task.CompletedTask;
                }
            };
            string result = await translator.TranslateAsync(new(new string('あ', 310), ""), null, default);
            Check(result == "123" && calls == 3, "MyMemory 拆分或重组顺序错误。");
            Check(events.SequenceEqual(["send", "wait", "send", "wait", "send"]), "相邻分块在没有等待配置间隔的情况下发出。");
        });

        Add("MyMemory 区分配额耗尽与可重试的限流响应", async () =>
        {
            int calls = 0;
            using var exhausted = new MyMemoryTranslator(Settings("mymemory"), Handler(_ =>
            {
                calls++;
                return Status(HttpStatusCode.TooManyRequests);
            }));
            var error = await ThrowsAsync<TranslationProviderException>(() => exhausted.TranslateAsync(Request, null, default));
            Check(calls == 1 && error.Message.Contains("每日", StringComparison.Ordinal), "单纯的 HTTP 429 配额错误被重试。");

            calls = 0;
            var waits = new List<TimeSpan>();
            using var limited = new MyMemoryTranslator(Settings("mymemory"), Handler(_ =>
                ++calls == 1 ? Status(HttpStatusCode.TooManyRequests, retryAfterSeconds: 7) :
                    Json("""{"responseData":{"translatedText":"译文"},"responseStatus":200}""")))
            {
                RequestDelayAsync = (delay, _) => { waits.Add(delay); return Task.CompletedTask; }
            };
            Check(await limited.TranslateAsync(Request, null, default) == "译文" && calls == 2 &&
                waits.SequenceEqual([TimeSpan.FromSeconds(7)]), "带 Retry-After 的 HTTP 429 未按时重试。");
        });

        void Add(string name, Func<Task> run) =>
            test("TASK-042 " + name, () => run().WaitAsync(TestTimeout).GetAwaiter().GetResult());
    }

    private static TranslationSettings Settings(string provider = "openai-compatible") =>
        new() { PresetId = provider, BaseUrl = "https://fixture.invalid", Model = "test-model", AppId = provider == "mymemory" ? "" : "fixture-id", Stream = false };

    private static HttpRequestException Disconnected() =>
        new(HttpRequestError.ConnectionError, "fixture disconnected before headers");

    private static HttpResponseMessage Status(HttpStatusCode status, int? retryAfterSeconds = null)
    {
        var response = Json("{}", status);
        if (retryAfterSeconds is int seconds)
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
        return response;
    }

    private static HttpResponseMessage Completion() =>
        Json("""{"choices":[{"message":{"content":"已翻译"},"finish_reason":"stop"}]}""");

    private static HttpResponseMessage Json(string content, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    private static StubHandler Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(request => Task.FromResult(respond(request)));

    private static StubHandler AsyncHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) => new(respond);

    private static async Task<T> ThrowsAsync<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T error) { return error; }
        throw new InvalidDataException("缺少预期错误 " + typeof(T).Name);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        internal bool IsDisposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return respond(request);
        }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class BrokenBody : MemoryStream
    {
        private static readonly byte[] EventBytes = Encoding.UTF8.GetBytes(
            "data: {\"choices\":[{\"delta\":{\"content\":\"<think>hidden</think>可见译文\"}}]}\n\n");

        internal BrokenBody() : base(EventBytes) { }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position == Length ? ValueTask.FromException<int>(Disconnected()) : base.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Position == Length ? Task.FromException<int>(Disconnected()) : base.ReadAsync(buffer, offset, count, cancellationToken);
    }
}
