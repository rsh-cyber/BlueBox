using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task051LocalEngineUiTests;
using EngineFixture = Task051LocalEngineUiTests.Fixture;
using RelayClock = BlueBox.Tests.Task055TelemetryCoreTests.RelayClock;

internal static class Task059TelemetryOutboxUxAndReliabilityTests
{
    private const string SubmitText = "提交到发件箱";
    private const string MoveText = "移动到发件箱";
    private const string FooterHint = "发件箱在设置中的反馈与改进，可以将经验传递给蓝匣官方，感谢支持";

    internal static void Run(string root, Action<string, Action> test, Action<Task> pump)
    {
        string work = Path.Combine(root, "task059-telemetry");
        RunDesktop(work, test, pump);
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try { RunRelay(work, test); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static void RunDesktop(string work, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-059 WPF 真实配方弹窗左右布局，移入仅入队，立即发送绕过本地退避", () =>
        {
            var fixture = new EngineFixture(work, "recipe-window");
            var record = fixture.Store.ConfirmProposal(fixture.Propose("配方窗口样本"));
            var settings = new UserSettingsStore(fixture.Settings);
            var outbox = new TelemetryOutbox(Portable(fixture));
            var bodies = new ConcurrentQueue<string>();
            UseWindow(fixture, window =>
            {
                window.CreateTelemetryHandler = () => new MockRelay(async (request, token) =>
                {
                    if (request.Method == HttpMethod.Get) return Task114RecipeRelay.Health();
                    string body = await request.Content!.ReadAsStringAsync(token).ConfigureAwait(false);
                    bodies.Enqueue(body);
                    return bodies.Count == 1 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) :
                        Task114RecipeRelay.Receipt(JsonNode.Parse(body)!["eventId"]!.GetValue<string>());
                });
                int updates = 0;
                Panel(window).TelemetryQueueChanged += (_, _) => updates++;
                OpenPanel(window, pump, pending: 0);
                var submit = ItemButton(Confirmed(window), "ShareEngineRecipeButton");
                Check(Equals(submit.Content, SubmitText) && AutomationProperties.GetName(submit) == $"{SubmitText} · {record.Name}",
                    "配方入口按钮或辅助名称未同步。");
                const string note = "已核对目录结构。";
                string preview = MoveThroughDialog(window, submit, note, pump);
                Wait(pump, () => submit.IsEnabled &&
                    Find<TextBlock>(Panel(window), "EngineRecipeShareStatus").Text.Contains("已移入发件箱", StringComparison.Ordinal));
                var pending = outbox.ListPending().Single();
                string queued = outbox.ReadPendingJson(pending.EventId)!;
                var expected = JsonNode.Parse(preview)!.AsObject();
                expected["userNote"] = note;
                Check(bodies.IsEmpty && updates == 1 && pending.Kind == "local-engine-recipe" && pending.Attempts == 0 &&
                    JsonNode.DeepEquals(expected, JsonNode.Parse(queued)) && !settings.Read().TelemetryEnabled,
                    "移动配方产生网络副作用，或没有保留审核内容、附言及队列刷新。");

                var view = OpenSettingsOutbox(window, pump);
                Click(view, "FlushTelemetryButton");
                Wait(pump, () => Find<Button>(view, "FlushTelemetryButton").IsEnabled &&
                    outbox.ListPending().Single().LastError == "http-5xx");
                Check(outbox.ListPending().Single().NextRetryUtc > DateTimeOffset.UtcNow,
                    "预期首次手动投递得到本地退避。");
                Click(view, "FlushTelemetryButton");
                Wait(pump, () => Find<TextBlock>(view, "TelemetrySummaryText").Text.Contains("Issue #12", StringComparison.Ordinal));
                Check(bodies.Count == 2 && bodies.All(body => body == queued) && outbox.GetSentReceipt(pending.EventId)?.IssueNumber == 12 &&
                    outbox.ListPending().Count == 0 && !settings.Read().TelemetryEnabled,
                    "设置页立即发送没有绕过本地退避、改变了已审核字节，或改变了授权。");
            });
        });

        test("TASK-059 桌面启动仅补发到期自动线索，保留配方、手动线索与退避项", () =>
        {
            var fixture = new EngineFixture(work, "startup-mixed");
            new UserSettingsStore(fixture.Settings).UpdateTelemetryPreferences(enabled: true);
            var outbox = new TelemetryOutbox(Portable(fixture));
            var record = fixture.Store.ConfirmProposal(fixture.Propose("启动保留的配方"));
            var recipe = TelemetrySanitizer.CreateLocalEngineRecipe(fixture.Store, record.Id);
            var manual = Clue(".manual");
            var waiting = Clue(".waiting");
            var automatic = Clue(".auto");
            Check(outbox.EnqueueRecipe(recipe) && outbox.EnqueueManual(manual) && outbox.Enqueue(waiting) && outbox.Enqueue(automatic),
                "无法准备混合发件箱。");
            MarkLocalRetry(outbox, waiting.EventId);
            var requests = new ConcurrentQueue<string>();
            var window = StartupWindow(fixture.Settings, () => new MockRelay(async (request, token) =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token).ConfigureAwait(false));
                requests.Enqueue(body.RootElement.GetProperty("eventId").GetString()!);
                return Accepted();
            }));
            try
            {
                window.Show();
                pump(WaitForReceipt(outbox, automatic.EventId));
                Check(requests.SequenceEqual([automatic.EventId]) &&
                    outbox.ListPending().Select(item => item.EventId).ToHashSet().SetEquals([recipe.EventId, manual.EventId, waiting.EventId]),
                    "启动补发漏发了到期自动线索，或发送了配方、手动线索、未到期线索。");
            }
            finally { CloseStartupWindow(window, pump); }
        });

        test("TASK-059 桌面关窗取消在途启动补发并释放租约", () =>
        {
            string portable = Path.Combine(work, "startup-close");
            string settings = UserSettingsStore.GetDefaultPath(portable);
            new UserSettingsStore(settings).UpdateTelemetryPreferences(enabled: true);
            var outbox = new TelemetryOutbox(portable);
            var clue = Clue();
            Check(outbox.Enqueue(clue), "无法准备待补发线索。");
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var window = StartupWindow(settings, () => new MockRelay(async (_, token) =>
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancelled.TrySetResult();
                    throw;
                }
                throw new InvalidOperationException("接收等待意外结束。");
            }));
            try
            {
                window.Show();
                pump(started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                Check(outbox.ListPending().Single().IsSending, "启动请求没有占用投递租约。");
                CloseStartupWindow(window, pump);
                pump(cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3)));
                Check(outbox.ListPending().Single() is { Attempts: 0, IsSending: false }, "关闭后启动请求仍占用队列或进入退避。");
            }
            finally { CloseStartupWindow(window, pump); }
        });

        foreach (bool enabledBeforeConstruction in new[] { true, false })
        {
            test($"TASK-059 启动补发按加载时授权并静默刷新已打开的发件箱（构造时启用 {enabledBeforeConstruction}）", () =>
            {
                string portable = Path.Combine(work, $"startup-refresh-{enabledBeforeConstruction}");
                string path = UserSettingsStore.GetDefaultPath(portable);
                var settings = new UserSettingsStore(path);
                settings.UpdateTelemetryPreferences(enabled: enabledBeforeConstruction);
                var outbox = new TelemetryOutbox(portable);
                Check(outbox.Enqueue(Clue()), "无法创建发件箱刷新夹具。");
                var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var window = StartupWindow(path, () => new MockRelay(async (_, token) =>
                {
                    started.TrySetResult();
                    await reply.Task.WaitAsync(token).ConfigureAwait(false);
                    return Accepted();
                }));
                try
                {
                    settings.UpdateTelemetryPreferences(enabled: true);
                    window.Show();
                    pump(started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                    Click(window, "NavSettings");
                    Click(window, "NavTelemetrySettings");
                    var view = Find<TelemetrySettingsPanel>(window, "TelemetrySettingsView");
                    var list = Find<ListBox>(view, "TelemetryPendingList");
                    var send = Find<Button>(view, "FlushTelemetryButton");
                    Wait(pump, () => view.IsVisible && list.Items.Count == 1 && !send.IsEnabled);
                    reply.SetResult();
                    pump(WaitForFeedback());

                    async Task WaitForFeedback()
                    {
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        try
                        {
                            while (list.Items.Count != 0 ||
                                !Find<TextBlock>(view, "TelemetrySummaryText").Text.Contains("Issue #12", StringComparison.Ordinal))
                                await Task.Delay(20, deadline.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            throw new InvalidDataException("启动补发已收到回执，但设置页仍显示旧队列。");
                        }
                    }
                }
                finally
                {
                    reply.TrySetResult();
                    CloseStartupWindow(window, pump);
                }
            });
        }

        test("TASK-059 桌面关闭遥测、缺失或空发件箱时启动零请求零写盘", () =>
        {
            foreach (string mode in new[] { "disabled", "missing", "absent", "empty" })
            {
                string portable = Path.Combine(work, "startup-" + mode);
                string settings = UserSettingsStore.GetDefaultPath(portable);
                new UserSettingsStore(settings).UpdateTelemetryPreferences(enabled: mode != "disabled");
                string root = Path.Combine(portable, "Data", "telemetry");
                string queue = Path.Combine(root, "outbox");
                if (mode == "disabled") Check(new TelemetryOutbox(portable).Enqueue(Clue()), "无法准备关闭场景。");
                if (mode == "empty") Directory.CreateDirectory(queue);
                if (mode != "missing")
                {
                    Directory.CreateDirectory(root);
                    // OpenQueue would remove this interrupted-write marker.
                    string marker = Path.Combine(root, "state.json." + new string('a', 32) + ".tmp");
                    File.WriteAllText(marker, "fixture");
                }
                bool hadQueue = Directory.Exists(queue);
                bool hadRoot = Directory.Exists(root);
                var before = SnapshotFiles(root);
                int handlers = 0;
                var window = StartupWindow(settings, () =>
                {
                    Interlocked.Increment(ref handlers);
                    return new MockRelay((_, _) => throw new InvalidOperationException("无可自动补发条目却发生请求。"));
                });
                try
                {
                    window.Show();
                    pump(window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle).Task);
                }
                finally { CloseStartupWindow(window, pump); }
                Check(handlers == 0 && Directory.Exists(root) == hadRoot && Directory.Exists(queue) == hadQueue &&
                    SnapshotFiles(root).SequenceEqual(before), $"启动探测改动了 {mode} 发件箱或创建了中转。");
            }
        });
    }

    private static void RunRelay(string work, Action<string, Action> test)
    {
        test("TASK-059 无到期自动线索的启动探测保持原队列字节及修改时间", () =>
        {
            var fixture = new EngineFixture(work, "startup-ineligible");
            new UserSettingsStore(fixture.Settings).UpdateTelemetryPreferences(enabled: true);
            string portable = Portable(fixture);
            string telemetry = Path.Combine(portable, "Data", "telemetry");
            var outbox = new TelemetryOutbox(portable);
            var record = fixture.Store.ConfirmProposal(fixture.Propose("仅本地配方"));
            var recipe = TelemetrySanitizer.CreateLocalEngineRecipe(fixture.Store, record.Id);
            var waiting = Clue(".waiting");
            var corrupt = Clue(".corrupt");
            Check(outbox.EnqueueRecipe(recipe) && outbox.EnqueueManual(Clue(".manual")) &&
                outbox.Enqueue(waiting) && outbox.Enqueue(corrupt), "无法创建不可补发的启动夹具。");
            MarkLocalRetry(outbox, waiting.EventId);
            File.WriteAllText(Directory.GetFiles(Path.Combine(telemetry, "outbox"), $"*_{corrupt.EventId}.json").Single(), "{");
            var before = SnapshotFiles(telemetry);
            var coordinator = new TelemetryCoordinator(portable, fixture.Settings, handler: null,
                createHandler: () => throw new InvalidOperationException("无到期自动线索却创建了中转。"));
            try
            {
                var startup = coordinator.ScheduleStartupFlush();
                Check(!startup.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() &&
                    SnapshotFiles(telemetry).SequenceEqual(before), "只读启动探测修复或改写了队列。");
            }
            finally { coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        });

        test("TASK-059 启动预检后撤回授权时仍零写盘零请求", () =>
        {
            string portable = Path.Combine(work, "startup-revoked");
            var settings = new UserSettingsStore(UserSettingsStore.GetDefaultPath(portable));
            settings.UpdateTelemetryPreferences(enabled: true);
            string telemetry = Path.Combine(portable, "Data", "telemetry");
            Check(new TelemetryOutbox(portable).Enqueue(Clue()), "无法创建撤权夹具。");
            var before = SnapshotFiles(telemetry);
            int initialized = 0;
            int requests = 0;
            var coordinator = new TelemetryCoordinator(portable, settingsPath: null, handler: null, createHandler: () =>
            {
                initialized++;
                settings.UpdateTelemetryPreferences(enabled: false);
                return new MockRelay((_, _) =>
                {
                    requests++;
                    return Task.FromResult(Accepted());
                });
            });
            try
            {
                bool reachedRelay = coordinator.ScheduleStartupFlush().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Check(initialized == 1 && !settings.Read().TelemetryEnabled && !reachedRelay &&
                    requests == 0 && SnapshotFiles(telemetry).SequenceEqual(before), "启动创建中转期间撤权后仍写入了租约。");
            }
            finally { coordinator.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        });

        test("TASK-059 自动批量跳过配方，仍可发送无附言手动线索和显式配方", () =>
        {
            var fixture = new EngineFixture(work, "relay-recipe");
            var record = fixture.Store.ConfirmProposal(fixture.Propose("投递策略样本"));
            var outbox = new TelemetryOutbox(Portable(fixture));
            var recipe = TelemetrySanitizer.CreateLocalEngineRecipe(fixture.Store, record.Id);
            var secondRecipe = TelemetrySanitizer.CreateLocalEngineRecipe(fixture.Store, record.Id);
            var manual = Clue(".manual");
            Check(outbox.EnqueueRecipe(recipe) && outbox.EnqueueRecipe(secondRecipe) && outbox.EnqueueManual(manual), "无法创建配方投递夹具。");
            var sent = new List<string>();
            using var relay = new TelemetryRelayClient(outbox, new MockRelay(async (request, token) =>
            {
                if (request.Method == HttpMethod.Get) return Task114RecipeRelay.Health();
                using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token).ConfigureAwait(false));
                sent.Add(body.RootElement.GetProperty("eventId").GetString()!);
                return Task114RecipeRelay.Receipt(sent[^1]);
            }));
            var enabled = new UserSettings { TelemetryEnabled = true };
            Check(relay.FlushAsync(enabled).GetAwaiter().GetResult().Sent == 1 && sent.SequenceEqual([manual.EventId]) &&
                outbox.ListPending().All(row => row.Kind == "local-engine-recipe" && row.Attempts == 0 && !row.IsSending),
                "后台批量发送了配方，或破坏了既有手动线索补发。");
            Check(relay.FlushEventAsync(new UserSettings(), recipe.EventId).GetAwaiter().GetResult().Sent == 1 &&
                relay.FlushAsync(new UserSettings(), explicitRequest: true).GetAwaiter().GetResult().Sent == 1 &&
                sent.SequenceEqual([manual.EventId, recipe.EventId, secondRecipe.EventId]),
                "定向或显式批量投递不能发送配方。");
        });

        test("TASK-114 旧服务不投配方，弱回执或事件不符时保留批准字节，升级后仅凭匹配回执确认", () =>
        {
            var fixture = new EngineFixture(work, "recipe-confirmation");
            var record = fixture.Store.ConfirmProposal(fixture.Propose("投递回执样本"));
            var recipe = TelemetrySanitizer.CreateLocalEngineRecipe(fixture.Store, record.Id, "补充说明");
            var outbox = new TelemetryOutbox(Portable(fixture));
            Check(outbox.EnqueueRecipe(recipe), "配方入队失败。");
            string queued = outbox.ReadPendingJson(recipe.EventId)!;
            int posts = 0;
            bool enabled = false;
            string? response = null;
            using var relay = new TelemetryRelayClient(outbox, new MockRelay(async (request, token) =>
            {
                if (request.Method == HttpMethod.Get)
                {
                    Check(request.RequestUri?.AbsolutePath == "/health" && request.Content == null, "能力查询带有投稿数据。");
                    return enabled ? Task114RecipeRelay.Health() : new(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"ok":true,"githubConfigured":true,"kvConfigured":true,"supportedKinds":["local-engine-recipe"]}""")
                    };
                }
                posts++;
                Check(await request.Content!.ReadAsStringAsync(token).ConfigureAwait(false) == queued, "重试改变了原稿。");
                return response == null ? Task114RecipeRelay.Receipt(recipe.EventId) :
                    new(posts % 2 == 1 ? HttpStatusCode.OK : HttpStatusCode.Accepted) { Content = new StringContent(response) };
            }));
            TelemetryFlushResult Send() => relay.FlushAsync(new UserSettings(), explicitRequest: true).GetAwaiter().GetResult();
            Check(Send().CapabilityDeferred == 1 && posts == 0 && outbox.ReadPendingJson(recipe.EventId) == queued, "旧服务仍接收了配方。");
            enabled = true;
            foreach (var bad in new[] { "", "not-json", "{}", """{"ok":true,"status":"created","issueNumber":2}""",
                """{"ok":true,"status":"created","issueNumber":2,"eventId":"wrong"}""",
                JsonSerializer.Serialize(new { ok = false, status = "aggregated", issueNumber = 1, eventId = recipe.EventId }),
                JsonSerializer.Serialize(new { ok = true, status = "queued", issueNumber = 1, eventId = recipe.EventId }),
                JsonSerializer.Serialize(new { ok = true, status = "created", issueNumber = 0, eventId = recipe.EventId }) })
            {
                response = bad;
                Check(Send() is { Sent: 0, Deferred: 1, CapabilityDeferred: 0 } && outbox.ReadPendingJson(recipe.EventId) == queued &&
                    outbox.GetSentReceipt(recipe.EventId) == null, "未核实配方被标记成功或丢失。");
            }
            response = null;
            Check(Send().Sent == 1 && posts == 9 && outbox.GetSentReceipt(recipe.EventId)?.IssueNumber == 12, "配方确认后状态错误。");
        });

        foreach (string error in new[] { "network", "http-5xx" })
        {
            test($"TASK-059 {error} 仅显式批量绕过退避，自动与定向仍等到期", () =>
            {
                var clock = new RelayClock();
                var outbox = new TelemetryOutbox(Path.Combine(work, "relay-" + error), clock);
                var clue = Clue(clock: clock);
                Check(outbox.Enqueue(clue), "无法创建线索夹具。");
                int requests = 0;
                using var relay = new TelemetryRelayClient(outbox, new MockRelay((_, _) =>
                {
                    if (++requests > 1) return Task.FromResult(Accepted());
                    if (error == "network") throw new HttpRequestException("fixture");
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                }), clock);
                var settings = new UserSettings { TelemetryEnabled = true };
                var initial = relay.FlushAsync(settings).GetAwaiter().GetResult();
                var waiting = outbox.ListPending().Single();
                Check(initial.Deferred == 1 && waiting.LastError == error && waiting.NextRetryUtc > clock.GetUtcNow(),
                    "瞬态错误未建立本地退避。");
                Check(relay.FlushAsync(settings).GetAwaiter().GetResult().Sent == 0 &&
                    relay.FlushEventAsync(settings, clue.EventId).GetAwaiter().GetResult().NextRetryUtc == waiting.NextRetryUtc && requests == 1,
                    "后台或定向命令绕过了本地退避。");
                Check(relay.FlushAsync(settings, explicitRequest: true).GetAwaiter().GetResult().Sent == 1 && requests == 2 &&
                    outbox.GetSentReceipt(clue.EventId)?.IssueNumber == 12, "显式批量仍被本地退避挡住。");
            });
        }

        test("TASK-059 显式批量遵守同源 429，切换中转仍等待单条 429 冷却", () =>
        {
            var clock = new RelayClock();
            var outbox = new TelemetryOutbox(Path.Combine(work, "relay-429"), clock);
            var limited = Clue(".limited", clock);
            var waiting = Clue(".fresh", clock);
            Check(outbox.Enqueue(limited) && outbox.Enqueue(waiting), "无法创建限流夹具。");
            int calls = 0;
            using var relay = new TelemetryRelayClient(outbox, new MockRelay((_, _) =>
            {
                if (++calls > 1) return Task.FromResult(Accepted());
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(9));
                return Task.FromResult(response);
            }), clock);
            var first = new UserSettings { TelemetryEndpointUrl = "https://first.invalid/v1/events" };
            var other = new UserSettings { TelemetryEndpointUrl = "https://other.invalid/v1/events" };
            var resume = clock.GetUtcNow().AddMinutes(9);
            Check(relay.FlushAsync(first, explicitRequest: true).GetAwaiter().GetResult().NextRetryUtc == resume &&
                relay.FlushAsync(first, explicitRequest: true).GetAwaiter().GetResult().NextRetryUtc == resume && calls == 1,
                "显式批量突破端点级 Retry-After。");
            Check(relay.FlushAsync(other, explicitRequest: true).GetAwaiter().GetResult().Sent == 1 && calls == 2 &&
                outbox.ListPending().Single() is { LastError: "http-429" } row && row.EventId == limited.EventId,
                "切换端点绕过了单条 429 或阻塞无关条目。");
            clock.Advance(TimeSpan.FromMinutes(9));
            Check(relay.FlushAsync(first, explicitRequest: true).GetAwaiter().GetResult().Sent == 1 && calls == 3,
                "限流到期后仍无法投递。");
        });

        test("TASK-059 并发清空在途条目后仍持久化端点 429 冷却", () =>
        {
            var clock = new RelayClock();
            string portable = Path.Combine(work, "relay-429-cleared");
            var outbox = new TelemetryOutbox(portable, clock);
            Check(outbox.Enqueue(Clue(clock: clock)), "无法创建在途限流夹具。");
            var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var first = new TelemetryRelayClient(outbox, new MockRelay((_, token) => response.Task.WaitAsync(token)), clock);
            var settings = new UserSettings { TelemetryEnabled = true, TelemetryEndpointUrl = "https://cleared.invalid/v1/events" };
            var sending = first.FlushAsync(settings);
            try
            {
                Check(outbox.ListPending().Single().IsSending && outbox.ClearPending() == 1 &&
                    outbox.Enqueue(Clue(".replacement", clock)), "无法模拟 CLI 清空及新线索入队。");
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(8));
                response.SetResult(limited);
                var resume = clock.GetUtcNow().AddMinutes(8);
                Check(sending.GetAwaiter().GetResult().NextRetryUtc == resume, "未识别在途请求的限流时间。");
                int requests = 0;
                using var reopened = new TelemetryRelayClient(new TelemetryOutbox(portable, clock), new MockRelay((_, _) =>
                {
                    requests++;
                    return Task.FromResult(Accepted());
                }), clock);
                var paused = reopened.FlushAsync(settings, explicitRequest: true).GetAwaiter().GetResult();
                Check(paused.Status == "deferred" && paused.NextRetryUtc == resume && requests == 0,
                    "被清空的原事件导致端点冷却丢失。");
                clock.Advance(TimeSpan.FromMinutes(8));
                Check(reopened.FlushAsync(settings, explicitRequest: true).GetAwaiter().GetResult().Sent == 1 && requests == 1,
                    "端点冷却结束后补发未恢复。");
            }
            finally
            {
                if (!response.Task.IsCompleted) response.TrySetCanceled();
            }
        });

        foreach (bool timeout in new[] { false, true })
        {
            test($"TASK-059 请求期限覆盖假时钟 {(timeout ? "21 秒超时" : "15 秒成功")}", () =>
            {
                var clock = new RelayClock();
                var outbox = new TelemetryOutbox(Path.Combine(work, $"relay-timeout-{timeout}"), clock);
                var clue = Clue(clock: clock);
                Check(outbox.Enqueue(clue), "无法创建超时夹具。");
                using var relay = new TelemetryRelayClient(outbox, new MockRelay(async (_, token) =>
                {
                    var waiting = Task.Delay(Timeout.InfiniteTimeSpan, token);
                    clock.Advance(TimeSpan.FromSeconds(15));
                    Check(!waiting.IsCompleted, "15 秒请求被提前取消。");
                    if (!timeout) return Accepted();
                    clock.Advance(TimeSpan.FromSeconds(4));
                    Check(!waiting.IsCompleted, "20 秒期限前请求被取消。");
                    clock.Advance(TimeSpan.FromSeconds(2));
                    Check(waiting.IsCanceled, "超过 20 秒仍未取消请求。");
                    await waiting.ConfigureAwait(false);
                    return Accepted();
                }), clock);
                var result = relay.FlushAsync(new UserSettings { TelemetryEnabled = true }).GetAwaiter().GetResult();
                if (timeout)
                    Check(result.Deferred == 1 && outbox.ListPending().Single() is { Attempts: 1, LastError: "timeout" } row &&
                        row.NextRetryUtc == clock.GetUtcNow().AddMinutes(1), "超时未保留待发条目或未进入退避。");
                else Check(result.Sent == 1 && outbox.GetSentReceipt(clue.EventId)?.IssueNumber == 12, "15 秒请求未获正常回执。");
            });
        }
    }

    private static string MoveThroughDialog(MainWindow owner, Button submit, string note, Action<Task> pump)
    {
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = new DispatcherTimer(DispatcherPriority.Background, owner.Dispatcher) { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) =>
        {
            var dialog = owner.OwnedWindows.OfType<Window>().FirstOrDefault(window => window.IsVisible);
            if (dialog == null) return;
            timer.Stop();
            try
            {
                Check(dialog.Title == SubmitText, "配方弹窗标题仍指向直接发送。");
                dialog.Width = dialog.MinWidth;
                dialog.UpdateLayout();
                var footer = Descendants<TextBlock>(dialog).Single(text => text.Text == FooterHint);
                var cancel = Descendants<Button>(dialog).Single(button => Equals(button.Content, "取消"));
                var move = Descendants<Button>(dialog).Single(button => Equals(button.Content, MoveText));
                Check(footer.TranslatePoint(new Point(footer.ActualWidth, 0), dialog).X <= cancel.TranslatePoint(new Point(), dialog).X &&
                    footer.VerticalAlignment == VerticalAlignment.Center && footer.TextWrapping == TextWrapping.Wrap &&
                    footer.FontSize <= 12 && footer.Margin.Right >= 12, "说明小字未在取消键左侧可换行布局。");
                var fields = Descendants<TextBox>(dialog).ToArray();
                string json = fields.Single(field => field.IsReadOnly).Text;
                fields.Single(field => !field.IsReadOnly).Text = note;
                Click(move);
                result.TrySetResult(json);
            }
            catch (Exception error)
            {
                result.TrySetException(error);
                if (dialog.IsVisible) dialog.Close();
            }
        };
        timer.Start();
        try
        {
            Click(submit);
            pump(result.Task.WaitAsync(TimeSpan.FromSeconds(8)));
            return result.Task.GetAwaiter().GetResult();
        }
        finally { timer.Stop(); }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject node) where T : DependencyObject
    {
        if (node is T element) yield return element;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            foreach (var child in Descendants<T>(VisualTreeHelper.GetChild(node, i))) yield return child;
    }

    private static TelemetrySettingsPanel OpenSettingsOutbox(MainWindow window, Action<Task> pump)
    {
        Click(window, "NavSettings");
        Click(window, "NavTelemetrySettings");
        var view = Find<TelemetrySettingsPanel>(window, "TelemetrySettingsView");
        Wait(pump, () => view.IsVisible && Find<Button>(view, "FlushTelemetryButton").IsEnabled);
        return view;
    }

    private static MainWindow StartupWindow(string settings, Func<HttpMessageHandler> handler) =>
        new(settingsPath: settings) { ShowActivated = false, ShowInTaskbar = false, CreateTelemetryHandler = handler };

    private static void CloseStartupWindow(MainWindow window, Action<Task> pump)
    {
        if (window.IsVisible) window.Close();
        Wait(pump, () => !window.IsVisible);
    }

    private static async Task WaitForReceipt(TelemetryOutbox outbox, string id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (outbox.GetSentReceipt(id) == null) await Task.Delay(20, timeout.Token);
    }

    private static void MarkLocalRetry(TelemetryOutbox outbox, string id)
    {
        var lease = outbox.TryLease(id) ?? throw new InvalidOperationException("无法保留测试事件。");
        Check(outbox.Complete(lease, TelemetryDeliveryOutcome.Retry, "http-5xx", nextRetryUtc: DateTimeOffset.UtcNow.AddHours(1)),
            "无法设置退避夹具。");
    }

    private static (string Path, DateTime ModifiedUtc, string Sha256)[] SnapshotFiles(string root) =>
        !Directory.Exists(root) ? [] : Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => (path, File.GetLastWriteTimeUtc(path), Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))))
            .ToArray();

    private static string Portable(EngineFixture fixture) => Path.GetDirectoryName(Path.GetDirectoryName(fixture.Settings)!)!;

    private static TelemetryEventEnvelope Clue(string extension = ".dat", TimeProvider? clock = null)
    {
        var clue = TelemetrySanitizer.CreateUnknownEngine(new ScanResult { FilesVisited = 1, ExtensionCounts = new() { [extension] = 1 } });
        return clock == null ? clue : clue with { CreatedUtc = clock.GetUtcNow().UtcDateTime.ToString("O") };
    }

    private static HttpResponseMessage Accepted() => new(HttpStatusCode.Accepted)
    {
        Content = new StringContent("""{"ok":true,"status":"created","issueNumber":12}""")
    };

    private sealed class MockRelay(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}

internal static class Task114RecipeRelay
{
    internal static HttpResponseMessage Health() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"ok":true,"kvConfigured":true,"githubConfigured":true,"recipeReceipts":true,"supportedKinds":["local-engine-recipe"]}""")
    };

    internal static HttpResponseMessage Receipt(string eventId, int issueNumber = 12) => new(HttpStatusCode.Accepted)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { ok = true, status = "created", issueNumber, eventId }))
    };
}
