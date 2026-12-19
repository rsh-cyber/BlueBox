using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task051LocalEngineUiTests;
using EngineFixture = Task051LocalEngineUiTests.Fixture;
using RelayClock = BlueBox.Tests.Task055TelemetryCoreTests.RelayClock;

internal static partial class Task061CpkTelemetryCoverageAndFallbackTests
{
    private const string GlobalQuotaResponse = """{"ok":false,"code":"global_auto_quota_reached"}""";

    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task061-cpk-telemetry-fallback")).FullName;
        RunCpk(work, test);
        RunLocalFallback(work, test);
        RunCoverage(work, test, pump);
        RunArchiveEvidence(work, test);
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { RunTelemetryProtection(work, test); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        RunTelemetryPanel(work, test, pump);
    }

    private static void RunTelemetryProtection(string work, Action<string, Action> test)
    {
        test("TASK-061 协调器只入队前两条自动线索，去重和限额不会覆盖最近投递", () =>
        {
            string portable = Path.Combine(work, "coordinator-limit");
            var outbox = new TelemetryOutbox(portable);
            new UserSettingsStore(UserSettingsStore.GetDefaultPath(portable)).UpdateTelemetryPreferences(enabled: true,
                endpointUrl: "https://relay.example.invalid/v1/events");
            var coordinator = new TelemetryCoordinator(portable, handler: new ProtectionRelay((_, _) =>
                Task.FromResult(ProtectionAccepted())));
            try
            {
                RequireProtection(coordinator.TryCollectUnknownEngine(ProtectionScan(".dat")), "第一条自动线索未入队。");
                RequireProtection(!coordinator.TryCollectUnknownEngine(ProtectionScan(".dat")), "相同指纹绕过了去重。");
                RequireProtection(coordinator.TryCollectExtractFailure(new()
                {
                    EngineId = "kirikiri", Format = "xp3", ErrorCategory = TelemetryErrorCategory.Rejected
                }), "去重消耗了配额，或两类自动入口没有共享配额。");
                AwaitProtection(coordinator.WaitForIdleAsync());
                var before = outbox.GetSummary();
                RequireProtection(!coordinator.TryCollectUnknownEngine(ProtectionScan(".arc")), "同小时第三条自动线索入队。");
                AwaitProtection(coordinator.WaitForIdleAsync());
                RequireProtection(before is { SentCount: 2, LastResult: "created" } && outbox.GetSummary() == before,
                    "频控影响了已投递记录或最近投递。");
            }
            finally { AwaitProtection(coordinator.DisposeAsync().AsTask()); }
        });

        test("TASK-061 自动频控跨重开保持滑动 1 小时和 24 小时，手动提交免计", () =>
        {
            var clock = new RelayClock();
            string portable = Path.Combine(work, "sliding-limit");
            string telemetryRoot = Directory.CreateDirectory(Path.Combine(portable, "Data", "telemetry")).FullName;
            string statePath = Path.Combine(telemetryRoot, "state.json");
            File.WriteAllBytes(statePath, """{"schemaVersion":1}"""u8.ToArray());
            var outbox = new TelemetryOutbox(portable, clock);
            bool Try(string extension) => outbox.TryEnqueueAutomatic(ProtectionClue(extension, clock));
            RequireProtection(Try(".dat") && Try(".arc"), "缺省配额字段的历史状态无法入队。");
            outbox = new(portable, clock);
            clock.Advance(TimeSpan.FromMinutes(59) + TimeSpan.FromSeconds(59));
            RequireProtection(!Try(".bin"), "小时窗口提前释放配额或重开丢失记录。");
            clock.Advance(TimeSpan.FromSeconds(1));
            RequireProtection(Try(".bin") && Try(".pak"), "满一小时的入队记录未退出小时窗口。");
            clock.Advance(TimeSpan.FromHours(1));
            RequireProtection(Try(".cpk") && !Try(".vfs"), "24 小时内没有准确限制第五条和第六条自动线索。");
            var recipe = ProtectionRecipe(work, "quota-exempt-recipe");
            RequireProtection(outbox.TryEnqueueAutomatic(ProtectionClue(".res", clock, "manual")) &&
                outbox.EnqueueManual(ProtectionClue(".msg", clock, "manual")) && outbox.EnqueueRecipe(recipe) &&
                outbox.ListPending().Count == 8 && !Try(".vfs"), "配额拦截了手动、配方或改变了排队数量。");
            RequireProtection(outbox.ClearPending() == 8 && !Try(".vfs"), "删除队列不应抹掉已经消耗的配额。");
            clock.Advance(TimeSpan.FromHours(22));
            outbox = new(portable, clock);
            RequireProtection(Try(".vfs") && Try(".idx") && !Try(".rsc"), "满 24 小时后没有回收两条过期配额。");
            using var state = JsonDocument.Parse(File.ReadAllBytes(statePath));
            RequireProtection(state.RootElement.GetProperty("autoEnqueuedUtc").GetArrayLength() == 5 &&
                outbox.GetSummary() is { PendingCount: 2, LastAttemptUtc: null, LastResult: null },
                "时钟裁剪、手动豁免或静默状态不符合要求。");
        });

        test("TASK-061 并发写入者共用同一便携发件箱的自动配额", () =>
        {
            var clock = new RelayClock();
            string portable = Path.Combine(work, "concurrent-limit");
            int accepted = 0;
            Parallel.For(0, 8, i =>
            {
                var outbox = new TelemetryOutbox(portable, clock);
                if (outbox.TryEnqueueAutomatic(ProtectionClue($".qx{i}", clock))) Interlocked.Increment(ref accepted);
            });
            RequireProtection(accepted == 2 && new TelemetryOutbox(portable, clock).GetSummary().PendingCount == 2,
                "多个同时入队的写入者越过了配额。");
        });

        foreach (bool startup in new[] { false, true })
        {
            test($"TASK-061 {(startup ? "启动补发" : "常规后台")}普通 429 静默保留摘要与同源退避", () =>
            {
                var clock = new RelayClock();
                string portable = Path.Combine(work, "silent-ip-" + startup);
                var outbox = new TelemetryOutbox(portable, clock);
                var first = ProtectionClue(".dat", clock, "manual");
                var automatic = ProtectionClue(".arc", clock);
                var waitingManual = ProtectionClue(".bin", clock, "manual");
                var settings = new UserSettings { TelemetryEnabled = true, TelemetryEndpointUrl = "https://relay.example.invalid/v1/events" };
                RequireProtection(outbox.EnqueueManual(first) && outbox.Enqueue(automatic) && outbox.EnqueueManual(waitingManual),
                    "无法写入普通 429 夹具。");
                using (var success = new TelemetryRelayClient(outbox, new ProtectionRelay((_, _) => Task.FromResult(ProtectionAccepted())), clock))
                    RequireProtection(success.FlushEventAsync(settings, first.EventId).GetAwaiter().GetResult().Sent == 1,
                        "无法写入先前的成功摘要。");
                var before = outbox.GetSummary();
                clock.Advance(TimeSpan.FromMinutes(1));
                int calls = 0;
                using var relay = new TelemetryRelayClient(outbox, new ProtectionRelay((_, _) =>
                {
                    ++calls;
                    return Task.FromResult(ProtectionThrottled("""{"ok":false,"code":"rate_limited"}"""));
                }), clock);
                var sending = startup ? relay.FlushStartupAsync(settings, CancellationToken.None, () => true) : relay.FlushAsync(settings);
                var result = sending.GetAwaiter().GetResult();
                var after = outbox.GetSummary();
                var row = outbox.ListPending().Single(item => item.EventId == automatic.EventId);
                DateTimeOffset resume = clock.GetUtcNow().AddMinutes(7);
                RequireProtection(result is { Status: "deferred", Deferred: 1 } && result.NextRetryUtc == resume &&
                    row is { LastError: "http-429", Attempts: 1 } && row.NextRetryUtc == resume &&
                    before.LastAttemptUtc == after.LastAttemptUtc && before.LastResult == after.LastResult &&
                    before.LastIssueNumber == after.LastIssueNumber, "后台 IP 429 覆盖了成功摘要或丢失了重试时间。");
                var manual = relay.FlushEventAsync(settings, waitingManual.EventId).GetAwaiter().GetResult();
                RequireProtection(manual is { Status: "deferred", Sent: 0 } && manual.NextRetryUtc == resume && calls == 1,
                    "普通 IP 429 未对同源手动发送保留退避。");
            });
        }

        test("TASK-061 自动配额 429 持久化后隔离同源手动定向和显式批量", () =>
        {
            var clock = new RelayClock();
            string portable = Path.Combine(work, "global-quota");
            var outbox = new TelemetryOutbox(portable, clock);
            var limited = ProtectionClue(".dat", clock);
            var waiting = ProtectionClue(".arc", clock);
            var direct = ProtectionClue(".bin", clock, "manual");
            var explicitManual = ProtectionClue(".pak", clock, "manual");
            var recipe = ProtectionRecipe(work, "global-quota-recipe");
            RequireProtection(outbox.Enqueue(limited) && outbox.Enqueue(waiting) && outbox.EnqueueManual(direct) &&
                outbox.Enqueue(explicitManual) && outbox.EnqueueRecipe(recipe), "无法创建自动配额夹具。");
            var settings = new UserSettings { TelemetryEnabled = true, TelemetryEndpointUrl = "https://relay.example.invalid/v1/events" };
            int limitedCalls = 0;
            using (var background = new TelemetryRelayClient(outbox, new ProtectionRelay((_, _) =>
            {
                ++limitedCalls;
                return Task.FromResult(ProtectionThrottled(GlobalQuotaResponse));
            }), clock))
            {
                var result = background.FlushStartupAsync(settings, CancellationToken.None, () => true).GetAwaiter().GetResult();
                var summary = outbox.GetSummary();
                RequireProtection(result.NextRetryUtc == clock.GetUtcNow().AddMinutes(7) && limitedCalls == 1 &&
                    summary.LastResult == null && summary.LastAttemptUtc == null, "自动配额响应未静默，或继续请求已暂停的自动线索。");
            }
            outbox = new(portable, clock);
            var sent = new List<string>();
            using var next = new TelemetryRelayClient(outbox, new ProtectionRelay(async (request, token) =>
            {
                if (request.Method == HttpMethod.Get) return Task114RecipeRelay.Health();
                string id = await ProtectionRequestId(request, token).ConfigureAwait(false);
                sent.Add(id);
                return Task114RecipeRelay.Receipt(id, 42);
            }), clock);
            RequireProtection(next.FlushEventAsync(settings, direct.EventId).GetAwaiter().GetResult().Sent == 1,
                "自动配额阻塞了同源定向手动线索。");
            var batch = next.FlushAsync(settings, explicitRequest: true).GetAwaiter().GetResult();
            var rows = outbox.ListPending();
            RequireProtection(batch.Sent == 2 && sent.SequenceEqual([direct.EventId, explicitManual.EventId, recipe.EventId]) &&
                rows.Count == 2 && rows.Single(row => row.EventId == limited.EventId) is { LastError: "auto-quota", Attempts: 1 } paused &&
                paused.NextRetryUtc == clock.GetUtcNow().AddMinutes(7) && rows.Single(row => row.EventId == waiting.EventId).Attempts == 0,
                "显式批量没有跳过暂停的自动事件，或改变了手动队列顺序。");
            clock.Advance(TimeSpan.FromMinutes(7));
            RequireProtection(next.FlushAsync(settings).GetAwaiter().GetResult().Sent == 2 &&
                sent.Skip(3).SequenceEqual([limited.EventId, waiting.EventId]), "自动条目到期后无法按原顺序恢复。");
        });

        test("TASK-061 429 未知长度超限正文只读取 4 KiB 并沿用全源限流", () =>
        {
            var clock = new RelayClock();
            var outbox = new TelemetryOutbox(Path.Combine(work, "quota-body-limit"), clock);
            var automatic = ProtectionClue(".dat", clock);
            var manual = ProtectionClue(".arc", clock, "manual");
            RequireProtection(outbox.Enqueue(automatic) && outbox.EnqueueManual(manual), "无法创建 429 正文边界夹具。");
            using var body = new ProtectionMeteredStream(Encoding.UTF8.GetBytes(GlobalQuotaResponse + new string(' ', 4096)));
            using var relay = new TelemetryRelayClient(outbox, new ProtectionRelay((_, _) =>
            {
                var response = ProtectionThrottled();
                response.Content = new StreamContent(body);
                return Task.FromResult(response);
            }), clock);
            var settings = new UserSettings { TelemetryEnabled = true };
            var automaticResult = relay.FlushAsync(settings).GetAwaiter().GetResult();
            var manualResult = relay.FlushEventAsync(settings, manual.EventId).GetAwaiter().GetResult();
            RequireProtection(body.BytesRead is > 0 and <= 4096 && outbox.ListPending().First().LastError == "http-429" &&
                automaticResult.NextRetryUtc == clock.GetUtcNow().AddMinutes(7) &&
                manualResult.NextRetryUtc == automaticResult.NextRetryUtc && manualResult.Sent == 0,
                "429 正文未有界识别，或不完整正文被误判为仅限自动配额。");
        });

        test("TASK-061 自动配额响应不为手动线索留下阻塞其重试的冷却", () =>
        {
            var clock = new RelayClock();
            var outbox = new TelemetryOutbox(Path.Combine(work, "mislabeled-quota"), clock);
            var manual = ProtectionClue(".dat", clock, "manual");
            RequireProtection(outbox.EnqueueManual(manual), "无法写入手动线索。");
            int requests = 0;
            using var relay = new TelemetryRelayClient(outbox, new ProtectionRelay((_, _) =>
                Task.FromResult(++requests == 1 ? ProtectionThrottled(GlobalQuotaResponse) : ProtectionAccepted())), clock);
            var settings = new UserSettings();
            RequireProtection(relay.FlushEventAsync(settings, manual.EventId).GetAwaiter().GetResult() is { Deferred: 1, Sent: 0 } &&
                relay.FlushEventAsync(settings, manual.EventId).GetAwaiter().GetResult().Sent == 1 && requests == 2,
                "自动配额响应留下了端点级或单条手动冷却。");
        });

        test("TASK-061 历史无来源和默认自动信封经手动入队后按手动提交给 Worker", () =>
        {
            var clock = new RelayClock();
            var outbox = new TelemetryOutbox(Path.Combine(work, "legacy-manual-wire"), clock);
            var legacy = ProtectionClue(".dat", clock) with { SubmissionMode = null };
            var inferredAutomatic = ProtectionClue(".arc", clock);
            RequireProtection(outbox.EnqueueManual(legacy) && outbox.EnqueueManual(inferredAutomatic), "无法载入两种手动记录。");
            var original = new Dictionary<string, string>
            {
                [legacy.EventId] = outbox.ReadPendingJson(legacy.EventId)!,
                [inferredAutomatic.EventId] = outbox.ReadPendingJson(inferredAutomatic.EventId)!
            };
            int posted = 0;
            using var relay = new TelemetryRelayClient(outbox, new ProtectionRelay(async (request, token) =>
            {
                byte[] bytes = await request.Content!.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                var sent = TelemetrySanitizer.ReadValidated(bytes);
                ++posted;
                string expected = original[sent.EventId];
                RequireProtection(outbox.ReadPendingJson(sent.EventId) == expected, "投递改变了已经审核和保存的原信封。");
                var queued = TelemetrySanitizer.ReadValidated(Encoding.UTF8.GetBytes(expected));
                RequireProtection(sent.UserNote == queued.UserNote && sent.FingerprintHash == queued.FingerprintHash &&
                    JsonElement.DeepEquals(sent.Payload, queued.Payload), "标注手动来源改变了载荷、附言或指纹。");
                // The Worker checks the wire field before consulting old note/kind heuristics.
                return sent.SubmissionMode == "manual" ? ProtectionAccepted() : ProtectionThrottled(GlobalQuotaResponse);
            }), clock);
            var settings = new UserSettings();
            var direct = relay.FlushEventAsync(settings, legacy.EventId).GetAwaiter().GetResult();
            var batch = relay.FlushAsync(settings, explicitRequest: true).GetAwaiter().GetResult();
            RequireProtection(direct.Sent == 1 && batch.Sent == 1 && posted == 2 && outbox.ListPending().Count == 0,
                "已批准的手动线索发出的来源不正确，被 Worker 的自动配额阻挡。");
        });

        test("TASK-061 关窗取消 429 正文读取时保留已收到的 Retry-After", () =>
        {
            var clock = new RelayClock();
            var outbox = new TelemetryOutbox(Path.Combine(work, "cancelled-limit-body"), clock);
            var automatic = ProtectionClue(".dat", clock);
            RequireProtection(outbox.Enqueue(automatic), "无法创建自动线索。");
            using var closed = new CancellationTokenSource();
            using var relay = new TelemetryRelayClient(outbox, new ProtectionRelay((_, _) =>
            {
                var response = ProtectionThrottled();
                response.Content = new ProtectionCancelledBody(closed);
                return Task.FromResult(response);
            }), clock);
            var result = relay.FlushAsync(new UserSettings { TelemetryEnabled = true }, token: closed.Token).GetAwaiter().GetResult();
            var pending = outbox.ListPending().Single();
            RequireProtection(result.Status == "cancelled" && pending is { LastError: "http-429", IsSending: false } &&
                pending.NextRetryUtc == clock.GetUtcNow().AddMinutes(7) && outbox.GetSummary().LastResult == null,
                "读 429 正文时取消导致已知冷却丢失、占用租约或破坏摘要。");
        });
    }

    private static void RunTelemetryPanel(string work, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-061 WPF 自动 429 行温和排队，立即发送成功交付手动线索和配方", () =>
        {
            string portable = Path.Combine(work, "quota-panel");
            var settingsStore = new UserSettingsStore(UserSettingsStore.GetDefaultPath(portable));
            var outbox = new TelemetryOutbox(portable);
            var ordinary = ProtectionClue(".dat");
            var automatic = ProtectionClue(".arc");
            var waiting = ProtectionClue(".bin");
            var manual = ProtectionClue(".cpk", mode: "manual");
            var recipe = ProtectionRecipe(work, "quota-panel-recipe");
            RequireProtection(outbox.Enqueue(ordinary), "无法写入普通 429 样本。");
            using (var relay = new TelemetryRelayClient(outbox, new ProtectionRelay((_, _) =>
                Task.FromResult(ProtectionThrottled("""{"ok":false,"code":"rate_limited"}""")))))
            {
                pump(relay.FlushAsync(new UserSettings { TelemetryEnabled = true, TelemetryEndpointUrl = "https://other.example.invalid/v1/events" }));
            }
            RequireProtection(outbox.Enqueue(automatic) && outbox.Enqueue(waiting) && outbox.EnqueueManual(manual) &&
                outbox.EnqueueRecipe(recipe), "无法创建 WPF 发件箱夹具。");
            var requested = new List<string>();
            var panel = new TelemetrySettingsPanel();
            panel.Configure(settingsStore, outbox, CancellationToken.None);
            panel.CreateTelemetryHandler = () => new ProtectionRelay(async (request, token) =>
            {
                if (request.Method == HttpMethod.Get) return Task114RecipeRelay.Health();
                string id = await ProtectionRequestId(request, token).ConfigureAwait(false);
                requested.Add(id);
                return id == automatic.EventId ? ProtectionThrottled(GlobalQuotaResponse) : Task114RecipeRelay.Receipt(id, 42);
            });
            var window = new Window { Content = panel, Width = 900, Height = 760, ShowActivated = false, ShowInTaskbar = false };
            try
            {
                window.Show();
                pump(panel.RefreshAsync());
                var send = Find<Button>(panel, "FlushTelemetryButton");
                var list = Find<ListBox>(panel, "TelemetryPendingList");
                RequireProtection(send.IsEnabled && list.Items.Count == 5, "WPF 未读出全部待发线索。");
                Click(send);
                Wait(pump, () => send.IsEnabled);
                var status = Find<TextBlock>(panel, "TelemetryStatusText");
                RequireProtection(requested.SequenceEqual([automatic.EventId, manual.EventId, recipe.EventId]) &&
                    list.Items.Count == 3 && status.Text.Contains("已发送 2 条", StringComparison.Ordinal) &&
                    outbox.GetSentReceipt(recipe.EventId)?.IssueNumber == 42, "显式 UI 发送未跳过自动配额，或丢失已签收配方。");
                RequireProtection(!status.Text.Contains("拒收", StringComparison.Ordinal) &&
                    !status.Text.Contains("错误", StringComparison.Ordinal), "仅自动配额延期时使用了报错语气。");
                for (int i = 0; i < 2; ++i)
                {
                    list.ScrollIntoView(list.Items[i]);
                    list.UpdateLayout();
                    var texts = ProtectionVisualText((DependencyObject)list.ItemContainerGenerator.ContainerFromIndex(i)).ToArray();
                    RequireProtection(texts.Any(text => text.Contains("排队中", StringComparison.Ordinal)) &&
                        texts.All(text => !text.Contains("最近错误", StringComparison.Ordinal) && !text.Contains("中转请求过多", StringComparison.Ordinal)),
                        "自动 IP 429 或自动配额行显示了错误提示。");
                }
            }
            finally { window.Close(); }
        });
    }

    private static ScanResult ProtectionScan(string extension) => new() { FilesVisited = 1, ExtensionCounts = new() { [extension] = 1 } };

    private static TelemetryEventEnvelope ProtectionClue(string extension, TimeProvider? clock = null, string mode = "auto")
    {
        var clue = TelemetrySanitizer.CreateUnknownEngine(ProtectionScan(extension), submissionMode: mode);
        return clock == null ? clue : clue with { CreatedUtc = clock.GetUtcNow().UtcDateTime.ToString("O") };
    }

    private static TelemetryEventEnvelope ProtectionRecipe(string work, string label)
    {
        var fixture = new EngineFixture(work, label);
        var recipe = fixture.Store.ConfirmProposal(fixture.Propose("配额隔离测试配方"));
        return TelemetrySanitizer.CreateLocalEngineRecipe(fixture.Store, recipe.Id);
    }

    private static void AwaitProtection(Task task) => task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();

    private static void RequireProtection(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static HttpResponseMessage ProtectionAccepted() => new(HttpStatusCode.Accepted)
    {
        Content = new StringContent("""{"ok":true,"status":"created","issueNumber":42}""", Encoding.UTF8, "application/json")
    };

    private static HttpResponseMessage ProtectionThrottled(string? body = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(7));
        if (body != null) response.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return response;
    }

    private static async Task<string> ProtectionRequestId(HttpRequestMessage request, CancellationToken token)
    {
        using var parsed = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        return parsed.RootElement.GetProperty("eventId").GetString()!;
    }

    private static IEnumerable<string> ProtectionVisualText(DependencyObject node)
    {
        if (node is TextBlock text) yield return text.Text;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            foreach (string child in ProtectionVisualText(VisualTreeHelper.GetChild(node, i))) yield return child;
    }

    private sealed class ProtectionRelay(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            reply(request, cancellationToken);
    }

    private sealed class ProtectionMeteredStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        internal int BytesRead { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = Read(buffer.Span);
            BytesRead += read;
            return ValueTask.FromResult(read);
        }
    }

    private sealed class ProtectionCancelledBody(CancellationTokenSource caller) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            caller.Cancel();
            return Task.FromCanceled<Stream>(cancellationToken);
        }
    }
}
