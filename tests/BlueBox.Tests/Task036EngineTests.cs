using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BlueBox.Core;

internal static class Task036EngineTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(8);
    private static readonly TranslationRequest Sample = new("原文", "凛");

    public static void Run(string root, Action<string, Action> test)
    {
        Add("HTTP routes, model discovery and optional authentication", RoutesAsync);
        Add("HTTP rejects unsafe addresses and sanitizes errors", SafeErrorsAsync);
        Add("JSON filters reasoning blocks and retains internal newlines", JsonReasoningAsync);
        Add("SSE holds unmarked prefill and streams after a split closing tag", PrefillAsync);
        Add("SSE streams separate reasoning and split explicit blocks safely", StreamBoundariesAsync);
        Add("SSE releases unmarked content only when complete", PlainStreamAsync);
        Add("HTTP retries transient status codes before any visible content", RetryAsync);
        Add("HTTP cancellation interrupts retry and a pending SSE read", CancellationAsync);
        Add("SSE interrupted or truncated content never returns a saved result", IncompleteAsync);
        Add("three presets include speaker, context and only matching glossary", PromptsAsync);
        Add("custom placeholders expand once and append a missing sentence", CustomPromptAsync);
        Add("context keeps the recent confirmed pairs in the same contiguous script", ContextAsync);
        Add("batch selection, resume, overwrite and sequential context", SelectionAndContextAsync);
        Add("batch pauses new starts and resumes with ordered durable progress", PauseAsync);
        Add("batch stop preserves saved and fully received lines", StopAsync);
        Add("batch limits concurrency and throttles starts across all workers", ConcurrencyAsync);
        Add("batch retries only failed lines and reports durable write failures", FailedRetryAsync);

        void Add(string name, Func<Task> action) =>
            test("TASK-036 engine " + name, () => action().WaitAsync(TestTimeout).GetAwaiter().GetResult());
    }

    private static async Task RoutesAsync()
    {
        var urls = new (string Input, string Api)[]
        {
            ("http://127.0.0.1:11434", "http://127.0.0.1:11434/v1"),
            ("http://127.0.0.1:11434/v1/", "http://127.0.0.1:11434/v1"),
            ("http://127.0.0.1:11434/v1/chat/completions/", "http://127.0.0.1:11434/v1"),
            ("https://[::1]:8443/relay/v1/chat/completions", "https://[::1]:8443/relay/v1"),
        };
        foreach (var (input, api) in urls)
        {
            var paths = new List<(HttpMethod Method, string Url, string? Authorization)>();
            using var translator = new OpenAiCompatibleTranslator(Settings() with { BaseUrl = input }, "fake-test-key",
                Handler(request =>
                {
                    paths.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString()));
                    return request.Method == HttpMethod.Get
                        ? Json("""{"data":[{"id":"alpha"},{"id":"beta"},{"id":"alpha"},{"id":""}]}""")
                        : Completion("译文");
                }));
            await translator.TestConnectionAsync(default);
            var models = await translator.ListModelsAsync(default);
            Equal("译文", await translator.TranslateAsync(Sample, null, default));
            Sequence(["alpha", "beta"], models, "Model discovery must deduplicate and skip empty IDs.");
            Sequence(
                [(HttpMethod.Get, api + "/models", "Bearer fake-test-key"),
                 (HttpMethod.Get, api + "/models", "Bearer fake-test-key"),
                 (HttpMethod.Post, api + "/chat/completions", "Bearer fake-test-key")],
                paths,
                "The configured endpoint or bearer header was changed.");
        }

        using var local = new OpenAiCompatibleTranslator(Settings(), handler: Handler(request =>
        {
            Check(request.Headers.Authorization is null, "An empty key must omit the authorization header.");
            return Completion("本地");
        }));
        Equal("本地", await local.TranslateAsync(Sample, null, default));
    }

    private static async Task SafeErrorsAsync()
    {
        foreach (var url in new[] { "ftp://127.0.0.1/v1", "file:///d:/secret", "https://user:secret@example.test",
                     "https://example.test/v1?key=secret", "https://example.test/v1#secret" })
        {
            var error = await ThrowsAsync<ArgumentException>(() =>
            {
                using var invalid = new OpenAiCompatibleTranslator(Settings() with { BaseUrl = url });
                return Task.CompletedTask;
            });
            Check(!error.ToString().Contains(url, StringComparison.Ordinal), "A validation error disclosed the URL.");
        }

        const string secret = "irrelevant-secret-response-text";
        using var translator = new OpenAiCompatibleTranslator(Settings(), secret, Handler(_ =>
        {
            var response = Json("""{"error":{"message":"irrelevant-secret-response-text"}}""", HttpStatusCode.Unauthorized);
            response.ReasonPhrase = secret;
            return response;
        }));
        var http = await ThrowsAsync<Exception>(() => translator.TranslateAsync(Sample, null, default));
        Check(http.Message.Contains("401", StringComparison.Ordinal), "The API status was lost.");
        Check(!http.ToString().Contains(secret, StringComparison.Ordinal), "An error disclosed the body, reason phrase or API key.");
        using var unreachable = new OpenAiCompatibleTranslator(Settings(), secret,
            Handler(_ => throw new HttpRequestException(secret)));
        var transport = await ThrowsAsync<Exception>(() => unreachable.TestConnectionAsync(default));
        Check(!transport.ToString().Contains(secret, StringComparison.Ordinal), "A raw transport exception was retained.");
    }

    private static async Task JsonReasoningAsync()
    {
        using var translator = new OpenAiCompatibleTranslator(Settings(), handler: Handler(_ =>
            Completion(" \n<THINK>草稿<think>嵌套</think>仍是草稿</Think>\r\n\r\n  第一行\n第二行 \n", "隐藏推理")));
        Equal("第一行\n第二行", await translator.TranslateAsync(Sample, null, default));

        using var prefilled = new OpenAiCompatibleTranslator(Settings(), handler: Handler(_ =>
            Completion(" prefilling the model </think>\n\n正式译文")));
        Equal("正式译文", await prefilled.TranslateAsync(Sample, null, default));
    }

    private static async Task PrefillAsync()
    {
        using var source = new ControlledStream();
        using var translator = SseTranslator(source);
        using var bound = new CancellationTokenSource(TestTimeout);
        var deltas = new ConcurrentQueue<string>();
        var reading = translator.TranslateAsync(Sample, deltas.Enqueue, bound.Token);
        await source.WaitingForChunkAsync(bound.Token);
        source.Push(Delta("这段是未标记的推理") + Delta("仍然是推理", reasoning: ""));
        await source.WaitingForChunkAsync(bound.Token);
        Check(deltas.IsEmpty, "An unclassified prefix was shown before a later closing tag could classify it.");
        source.Push(Delta("于此结束</th"));
        await source.WaitingForChunkAsync(bound.Token);
        Check(deltas.IsEmpty, "A split closing tag caused a premature delta.");
        source.Push(Delta("ink>\r\n\n 真"));
        await source.WaitingForChunkAsync(bound.Token);
        Equal("真", string.Concat(deltas));
        source.Push(Delta("译文\n另一行 \r\n") + "data: [DONE]\r\n\r\n" + Delta("额外帧"));
        Equal("真译文\n另一行", await reading);
        Equal("真译文\n另一行", string.Concat(deltas));
    }

    private static async Task StreamBoundariesAsync()
    {
        using var source = new ControlledStream();
        using var translator = SseTranslator(source);
        using var bound = new CancellationTokenSource(TestTimeout);
        var deltas = new ConcurrentQueue<string>();
        var reading = translator.TranslateAsync(Sample, deltas.Enqueue, bound.Token);
        await source.WaitingForChunkAsync(bound.Token);
        source.Push(": keepalive\r\n\r\n" + Delta(null, reasoning: "只在推理字段出现") + Delta("<thi"));
        await source.WaitingForChunkAsync(bound.Token);
        Check(deltas.IsEmpty, "Reasoning metadata or a partial opening tag became visible.");
        source.Push(Delta("nk>这也是推理</t") + Delta("hink>\n译"));
        await source.WaitingForChunkAsync(bound.Token);
        Equal("译", string.Concat(deltas));
        source.Push(Delta("文", finish: "stop"));
        Equal("译文", await reading);

        using var separated = new ControlledStream();
        using var separatedTranslator = SseTranslator(separated);
        deltas.Clear();
        var separateReading = separatedTranslator.TranslateAsync(Sample, deltas.Enqueue, bound.Token);
        await separated.WaitingForChunkAsync(bound.Token);
        separated.Push(Delta(null, reasoning: "reasons") + Delta("正文"));
        await separated.WaitingForChunkAsync(bound.Token);
        Equal("正文", string.Concat(deltas));
        separated.Push("data: [DONE]\n\n");
        Equal("正文", await separateReading);
    }

    private static async Task PlainStreamAsync()
    {
        using var source = new ControlledStream();
        using var translator = SseTranslator(source);
        using var bound = new CancellationTokenSource(TestTimeout);
        var deltas = new ConcurrentQueue<string>();
        var reading = translator.TranslateAsync(Sample, deltas.Enqueue, bound.Token);
        await source.WaitingForChunkAsync(bound.Token);
        source.Push(Delta(" \n未标记") + Delta("正文\n\n保留换行  "));
        await source.WaitingForChunkAsync(bound.Token);
        Check(deltas.IsEmpty, "Plain text has no early boundary that rules out prefill reasoning.");
        source.Push("data: [DONE]\n\n");
        Equal("未标记正文\n\n保留换行", await reading);
        Equal("未标记正文\n\n保留换行", string.Concat(deltas));
    }

    private static async Task RetryAsync()
    {
        foreach (var status in new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.BadGateway,
                     HttpStatusCode.ServiceUnavailable, HttpStatusCode.GatewayTimeout })
        {
            var count = 0;
            using var translator = new OpenAiCompatibleTranslator(Settings(), handler: Handler(_ =>
                ++count == 1 ? Json("{}", status) : Completion("重试成功")));
            Equal("重试成功", await translator.TranslateAsync(Sample, null, default));
            Equal(2, count);
        }
    }

    private static async Task CancellationAsync()
    {
        using var cancelledBackoff = new CancellationTokenSource();
        var attempt = Signal();
        var calls = 0;
        using var retrying = new OpenAiCompatibleTranslator(Settings(), handler: Handler(_ =>
        {
            Interlocked.Increment(ref calls);
            attempt.TrySetResult();
            return Json("{}", HttpStatusCode.TooManyRequests);
        }));
        var retry = retrying.TranslateAsync(Sample, null, cancelledBackoff.Token);
        await attempt.Task.WaitAsync(TestTimeout);
        cancelledBackoff.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => retry);
        Equal(1, calls);

        using var source = new ControlledStream();
        using var translator = SseTranslator(source);
        using var bound = new CancellationTokenSource(TestTimeout);
        using var readCancellation = new CancellationTokenSource();
        var deltas = new ConcurrentQueue<string>();
        var reading = translator.TranslateAsync(Sample, deltas.Enqueue, readCancellation.Token);
        await source.WaitingForChunkAsync(bound.Token);
        source.Push(Delta("尚未分类的内容"));
        await source.WaitingForChunkAsync(bound.Token);
        readCancellation.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => reading);
        Check(deltas.IsEmpty, "Cancellation promoted an unclassified pending prefix.");
    }

    private static async Task IncompleteAsync()
    {
        foreach (var ending in new[] { "", Delta("尾部", finish: "length"),
                     "event: error\ndata: {\"error\":\"sensitive-body\"}\n\n" })
        {
            var attempts = 0;
            using var translator = new OpenAiCompatibleTranslator(Settings() with { Stream = true }, "fake-key", Handler(_ =>
            {
                attempts++;
                return Sse(new MemoryStream(Encoding.UTF8.GetBytes(Delta("<think>hidden</think>\n译文开头") + ending)));
            }));
            var deltas = new List<string>();
            var error = await ThrowsAsync<Exception>(() => translator.TranslateAsync(Sample, deltas.Add, default));
            Check(!error.ToString().Contains("sensitive-body", StringComparison.Ordinal), "A stream error disclosed the response.");
            Equal(1, attempts);
            Check(string.Concat(deltas).StartsWith("译文开头", StringComparison.Ordinal), "Confirmed text was not streamed.");
        }
    }

    private static async Task PromptsAsync()
    {
        var sentence = new TranslationRequest("今夜は月見", "凛",
            [new("昨日の台詞", "昨天的台词")],
            [new("月見", "赏月", "活动"), new("凛", "琳", "称呼"),
             new("昨日", "UNMATCHED-CONTEXT"), new("缺席词", "UNMATCHED"), new("", "INVALID-SOURCE"), new("今夜", "")]);
        var guides = new (string Preset, string Hint)[]
        {
            ("galgame-general", "Galgame"), ("sakura-v1.5", "轻小说"), ("galtransl", "使役")
        };
        foreach (var (preset, hint) in guides)
        {
            var messages = await CapturePromptAsync(Settings() with { PromptPreset = preset, TargetLanguage = "zh-Hant" }, sentence);
            Check(messages[0].Role == "system" && messages[^1].Role == "user", "Wrong chat roles for the prompt.");
            var combined = string.Join("\n", messages.Select(message => message.Content));
            foreach (var word in new[] { hint, "繁体中文", "今夜は月見", "凛", "赏月", "活动", "琳", "称呼", "昨日の台詞", "昨天的台词" })
                Check(combined.Contains(word, StringComparison.Ordinal), preset + " did not include " + word);
            foreach (var word in new[] { "UNMATCHED", "INVALID-SOURCE" })
                Check(!combined.Contains(word, StringComparison.Ordinal), "An unmatched or incomplete glossary entry was included.");
            Check(combined.IndexOf("昨天的台词", StringComparison.Ordinal) < combined.LastIndexOf("今夜は月見", StringComparison.Ordinal),
                "Confirmed context should precede the current original.");
        }
    }

    private static async Task CustomPromptAsync()
    {
        var settings = Settings() with
        {
            PromptPreset = "custom",
            TargetLanguage = "en",
            CustomSystemPrompt = "目标 {tgtlang}",
            CustomUserPrompt = "发言人 {speaker}\n术语 {glossary}",
        };
        var request = new TranslationRequest("凛原文 {speaker}", "凛", Glossary: [new("凛", "{sentence}")]);
        var messages = await CapturePromptAsync(settings, request);
        Equal("目标 英语", messages[0].Content);
        var user = messages[^1].Content;
        foreach (var word in new[] { "发言人 凛", "{sentence}", "凛原文 {speaker}" })
            Check(user.Contains(word, StringComparison.Ordinal), "A custom replacement was lost or re-expanded.");

        messages = await CapturePromptAsync(settings with { CustomUserPrompt = "原文<{sentence}>" }, request);
        Equal("原文<凛原文 {speaker}>", messages[^1].Content);
    }

    private static Task ContextAsync()
    {
        var olderScene = Line("earlier", "a");
        var crossing = Line("crossing", "b");
        var priorOlder = Line("older", "a");
        var priorFirst = Line("first", "a");
        var gap = Line("gap", "a");
        var priorSecond = Line("second", "a");
        var line = Line("current", "a");
        DialogueLine[] order = [olderScene, crossing, priorOlder, priorFirst, gap, priorSecond, line];
        var confirmed = new Dictionary<string, string>
        {
            ["earlier"] = "cross-script leak", ["older"] = "over-window leak",
            ["first"] = "已确认 1", ["second"] = "已确认 2", ["current"] = "self leak"
        };
        string? Lookup(DialogueLine row) => confirmed.GetValueOrDefault(row.Id);
        Sequence([new("first", "已确认 1"), new("second", "已确认 2")],
            TextTranslationEngine.CollectContext(order, line, 2, Lookup), "The context window must count only translated entries.");
        Sequence([new("older", "over-window leak"), new("first", "已确认 1"), new("second", "已确认 2")],
            TextTranslationEngine.CollectContext(order, Line("current", "a"), 10, Lookup), "Context crossed another script or failed to resolve an equivalent line.");
        Sequence([], TextTranslationEngine.CollectContext(order, line, 0, Lookup), "A zero context window should be empty.");
        return Task.CompletedTask;
    }

    private static async Task SelectionAndContextAsync()
    {
        DialogueLine[] rows = [Line("existing"), Line("unselected"), Line("one"), Line("two"), Line("other", "b")];
        var saved = new ConcurrentDictionary<string, string> { ["existing"] = "既有译文" };
        var requests = new List<TranslationRequest>();
        var translator = new DelegateTranslator((request, _, _) =>
        {
            requests.Add(request);
            return Task.FromResult("译-" + request.Original);
        });
        var progress = new List<BatchTranslationProgress>();
        var started = new List<string>();
        using var selection = Session(rows, [rows[0], rows[2], rows[3], rows[4]], saved, translator,
            Settings() with { ContextWindow = 2, MaxConcurrency = 4 });
        await selection.RunAsync(progress.Add, onStarted: row => started.Add(row.Id));
        Sequence(["one", "two", "other"], requests.Select(request => request.Original), "The selection crossed into unselected work or lost order.");
        Sequence(["one", "two", "other"], started, "Start notifications must exclude skipped items.");
        Sequence([new("existing", "既有译文")], requests[0].Context!, "Prior existing context was not applied to selected work.");
        Sequence([new("existing", "既有译文"), new("one", "译-one")], requests[1].Context!, "A newly persisted line was unavailable for the following sentence.");
        Sequence([], requests[2].Context!, "Batch context crossed a script boundary.");
        Equal(3, progress[^1].Completed);
        Equal(1, progress[^1].Skipped);
        Equal(4, progress[^1].Total);
        Equal(BatchTranslationItemStatus.Skipped, progress[0].Status);
        Equal("other", progress[^1].LineId);
        Equal("b", progress[^1].SourceScript);
        Equal("译-other", progress[^1].Translation);

        requests.Clear();
        using var rest = Session(rows, rows, saved, translator, Settings() with { ContextWindow = 2 });
        await rest.RunAsync();
        Sequence(["unselected"], requests.Select(request => request.Original), "Restart must only fill missing translations.");
        requests.Clear();
        using var overwrite = Session(rows, rows[..1], saved, translator, Settings(), BatchTranslationPolicy.OverwriteExisting);
        await overwrite.RunAsync();
        Sequence(["existing"], requests.Select(request => request.Original), "Overwrite policy did not retranslate an existing line.");
        Equal("译-existing", saved["existing"]);
    }

    private static async Task PauseAsync()
    {
        DialogueLine[] rows = [Line("first"), Line("second")];
        var firstStarted = Signal();
        var allowFirst = Signal();
        var firstSaved = Signal();
        var secondStarted = Signal();
        var saved = new ConcurrentDictionary<string, string>();
        var translator = new DelegateTranslator(async (request, onDelta, token) =>
        {
            if (request.Original == "first")
            {
                firstStarted.TrySetResult();
                await allowFirst.Task.WaitAsync(token);
            }
            else secondStarted.TrySetResult();
            onDelta?.Invoke("译-" + request.Original);
            return "译-" + request.Original;
        });
        using var batch = Session(rows, rows, saved, translator, Settings());
        var deltas = new ConcurrentQueue<(string, string)>();
        var run = batch.RunAsync(item =>
        {
            if (item.LineId != "first") return;
            Equal("译-first", saved["first"]);
            firstSaved.TrySetResult();
        }, (row, delta) => deltas.Enqueue((row.Id, delta)));
        await firstStarted.Task.WaitAsync(TestTimeout);
        batch.Pause();
        Check(batch.IsPaused, "Pause was not applied.");
        allowFirst.TrySetResult();
        await firstSaved.Task.WaitAsync(TestTimeout);
        await Task.Delay(70);
        Check(!secondStarted.Task.IsCompleted && !run.IsCompleted, "Pause allowed a queued request to start.");
        batch.Resume();
        await run.WaitAsync(TestTimeout);
        Check(!batch.IsPaused && !batch.IsCancelled, "Resumption ended in an invalid state.");
        Sequence([("first", "译-first"), ("second", "译-second")], deltas, "A delta was attached to the wrong line.");
    }

    private static async Task StopAsync()
    {
        DialogueLine[] rows = [Line("complete"), Line("in-flight"), Line("queued")];
        var inflight = Signal();
        var requests = new ConcurrentQueue<string>();
        var saved = new ConcurrentDictionary<string, string>();
        var translator = new DelegateTranslator(async (request, onDelta, token) =>
        {
            requests.Enqueue(request.Original);
            if (request.Original == "complete") return "完整译文";
            inflight.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "不应保存";
        });
        using (var batch = Session(rows, rows, saved, translator, Settings()))
        {
            var run = batch.RunAsync();
            await inflight.Task.WaitAsync(TestTimeout);
            batch.Cancel();
            await run.WaitAsync(TestTimeout);
            Check(batch.IsCancelled && !batch.IsPaused, "The stopped session did not clear its paused state.");
            Sequence(["complete", "in-flight"], requests, "Stopping admitted a new queued issue.");
            Sequence(["complete"], saved.Keys, "Stopping lost a durable result or stored an incomplete one.");
            Equal(0, batch.Failures.Count);
        }

        using var external = new CancellationTokenSource();
        var saving = Signal();
        var finishSave = Signal();
        async Task Save(DialogueLine line, string text)
        {
            saving.TrySetResult();
            await finishSave.Task;
            saved[line.Id] = text;
        }
        var doneTranslator = new DelegateTranslator((_, _, _) => Task.FromResult("已收完"));
        using var duringWrite = new BatchTranslationSession(rows, [rows[1]], Settings(), doneTranslator, _ => null, Save);
        var writing = duringWrite.RunAsync(cancellationToken: external.Token);
        await saving.Task.WaitAsync(TestTimeout);
        external.Cancel();
        finishSave.TrySetResult();
        await writing.WaitAsync(TestTimeout);
        Check(duringWrite.IsCancelled, "External cancellation was not reflected in the session.");
        Equal("已收完", saved["in-flight"]);
    }

    private static async Task ConcurrencyAsync()
    {
        DialogueLine[] rows = [Line("one"), Line("two"), Line("three"), Line("four")];
        var starts = new ConcurrentQueue<long>();
        var progress = new List<BatchTranslationProgress>();
        var firstTwo = Signal();
        var release = Signal();
        var active = 0;
        var largest = 0;
        var translator = new DelegateTranslator(async (request, _, token) =>
        {
            starts.Enqueue(Stopwatch.GetTimestamp());
            var now = Interlocked.Increment(ref active);
            lock (starts) largest = Math.Max(largest, now);
            if (now == 2) firstTwo.TrySetResult();
            try { await release.Task.WaitAsync(token); }
            finally { Interlocked.Decrement(ref active); }
            return "译-" + request.Original;
        });
        var saved = new ConcurrentDictionary<string, string>();
        var settings = Settings() with { ContextWindow = 0, MaxConcurrency = 2, RequestIntervalMs = 80 };
        using var batch = Session(rows, rows, saved, translator, settings);
        var run = batch.RunAsync(progress.Add);
        await firstTwo.Task.WaitAsync(TestTimeout);
        await Task.Delay(110);
        Equal(2, starts.Count);
        release.TrySetResult();
        await run.WaitAsync(TestTimeout);
        Equal(2, largest);
        Equal(4, saved.Count);
        var timestamps = starts.ToArray();
        for (var i = 1; i < timestamps.Length; i++)
            Check(Stopwatch.GetElapsedTime(timestamps[i - 1], timestamps[i]).TotalMilliseconds >= 70, "Request starts were not throttled across workers.");
        Sequence([1, 2, 3, 4], progress.Select(item => item.Completed), "Concurrent progress was delivered out of order.");
    }

    private static async Task FailedRetryAsync()
    {
        DialogueLine[] rows = [Line("inference-failure"), Line("durable-failure"), Line("good")];
        var saved = new ConcurrentDictionary<string, string>();
        var touched = new List<string>();
        var fail = true;
        var translator = new DelegateTranslator((request, _, _) =>
        {
            touched.Add(request.Original);
            return fail && request.Original == "inference-failure"
                ? Task.FromException<string>(new IOException("model-sensitive-reply"))
                : Task.FromResult("译-" + request.Original);
        });
        Task Store(DialogueLine line, string text)
        {
            if (fail && line.Id == "durable-failure") throw new IOException("sensitive-file-path");
            saved[line.Id] = text;
            return Task.CompletedTask;
        }
        var progress = new List<BatchTranslationProgress>();
        using var first = new BatchTranslationSession(rows, rows, Settings(), translator, line => saved.GetValueOrDefault(line.Id), Store);
        await first.RunAsync(progress.Add);
        Equal(2, progress[^1].Failed);
        Equal(1, progress[^1].Completed);
        Sequence(["good"], saved.Keys, "A failed line interrupted subsequent work or was marked saved.");
        Sequence(["inference-failure", "durable-failure"], first.Failures.Select(item => item.LineId), "Failures were not collected by line.");
        Equal("a", first.Failures[0].SourceScript);
        Equal("inference-failure", first.Failures[0].OriginalExcerpt);
        Check(first.Failures.All(item => !item.ErrorMessage.Contains("sensitive", StringComparison.Ordinal)), "Raw errors were copied into batch progress.");
        Check(first.Failures[1].ErrorMessage.Contains("保存", StringComparison.Ordinal), "A persistence failure must identify its stage.");
        fail = false;
        touched.Clear();
        using var retry = new BatchTranslationSession(rows, first.FailedItems, Settings(), translator, line => saved.GetValueOrDefault(line.Id), Store);
        await retry.RunAsync();
        Sequence(["inference-failure", "durable-failure"], touched, "Failure retry requested a successful item or lost queue order.");
        Equal(3, saved.Count);
        Equal(0, retry.Failures.Count);
    }

    private static BatchTranslationSession Session(DialogueLine[] rows, IReadOnlyList<DialogueLine> items,
        ConcurrentDictionary<string, string> saved, ITextTranslator translator, TranslationSettings settings,
        BatchTranslationPolicy policy = BatchTranslationPolicy.SkipExisting)
    {
        return new(rows, items, settings, translator, row => saved.GetValueOrDefault(row.Id), (row, translation) =>
        {
            saved[row.Id] = translation;
            return Task.CompletedTask;
        }, policy: policy);
    }

    private static DialogueLine Line(string id, string script = "a") => new()
    {
        Id = id, Original = id, Speaker = "凛", SourceScript = script,
    };

    private static TranslationSettings Settings() => new()
    {
        BaseUrl = "http://127.0.0.1:11434/v1", Model = "fake-model", ContextWindow = 0, MaxConcurrency = 1,
        TargetLanguage = "zh-Hans", Stream = false, TimeoutSeconds = 8,
    };

    private static async Task<(string Role, string Content)[]> CapturePromptAsync(TranslationSettings settings, TranslationRequest input)
    {
        (string, string)[]? messages = null;
        using var translator = new OpenAiCompatibleTranslator(settings, handler: new FakeHandler(async (request, token) =>
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var root = json.RootElement;
            Equal("fake-model", root.GetProperty("model").GetString());
            Check(!root.GetProperty("stream").GetBoolean(), "Non-streaming was omitted or encoded incorrectly.");
            messages = root.GetProperty("messages").EnumerateArray()
                .Select(message => (message.GetProperty("role").GetString()!, message.GetProperty("content").GetString()!)).ToArray();
            return Completion("译文");
        }));
        await translator.TranslateAsync(input, null, default);
        return messages ?? throw new InvalidOperationException("The request never reached the fake handler.");
    }

    private static OpenAiCompatibleTranslator SseTranslator(Stream stream) =>
        new(Settings() with { Stream = true }, handler: Handler(_ => Sse(stream)));

    private static HttpResponseMessage Sse(Stream stream)
    {
        var content = new StreamContent(stream);
        content.Headers.ContentType = new("text/event-stream");
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static string Delta(string? content, string? reasoning = null, string? finish = null) =>
        "data: " + JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new { content, reasoning_content = reasoning }, finish_reason = finish } },
        }) + "\n\n";

    private static HttpResponseMessage Completion(string content, string? reasoning = null) =>
        Json(JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, message = new { content, reasoning_content = reasoning }, finish_reason = "stop" } },
        }));

    private static HttpResponseMessage Json(string content, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    private static FakeHandler Handler(Func<HttpRequestMessage, HttpResponseMessage> send) =>
        new((request, _) => Task.FromResult(send(request)));

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T ex) { return ex; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private static void Sequence<T>(IEnumerable<T> expected, IEnumerable<T> actual, string message) =>
        Check(expected.SequenceEqual(actual), message);

    private static void Equal<T>(T expected, T actual) =>
        Check(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected [{expected}], got [{actual}].");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class DelegateTranslator(Func<TranslationRequest, Action<string>?, CancellationToken, Task<string>> translate) : ITextTranslator
    {
        public Task<string> TranslateAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken cancellationToken) =>
            translate(request, onDelta, cancellationToken);
        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task TestConnectionAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class ControlledStream : Stream
    {
        private readonly Channel<byte[]> chunks = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<bool> waiting = Channel.CreateUnbounded<bool>();
        private ReadOnlyMemory<byte> remaining;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public void Push(string text) => chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
        public ValueTask<bool> WaitingForChunkAsync(CancellationToken token) => waiting.Reader.ReadAsync(token);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (remaining.IsEmpty)
            {
                waiting.Writer.TryWrite(true);
                remaining = await chunks.Reader.ReadAsync(cancellationToken);
            }
            var count = Math.Min(buffer.Length, remaining.Length);
            remaining[..count].CopyTo(buffer);
            remaining = remaining[count..];
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                chunks.Writer.TryComplete();
                waiting.Writer.TryComplete();
            }
            base.Dispose(disposing);
        }
    }
}
