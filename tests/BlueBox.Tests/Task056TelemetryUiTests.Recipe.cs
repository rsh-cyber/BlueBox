using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task051LocalEngineUiTests;
using EngineFixture = Task051LocalEngineUiTests.Fixture;

internal static partial class Task056TelemetryUiTests
{
    private static void RunRecipe(string root, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-056 WPF 仅为签章有效的正式记录显示投稿，取消零副作用", () =>
        {
            var fixture = new EngineFixture(root, "task056-recipe-cancel");
            var verified = fixture.Store.ConfirmProposal(fixture.Propose("验真封包"));
            var tampered = fixture.Store.ConfirmProposal(fixture.Propose("待篡改封包"));
            fixture.Propose("待确认封包");
            string records = Path.Combine(Path.GetDirectoryName(fixture.Settings)!, "engine-library", "local-engines.jsonl");
            var rows = File.ReadAllLines(records).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
            rows.Single(row => (string?)row["id"] == tampered.Id)["name"] = "被篡改的正式记录";
            File.WriteAllLines(records, rows.Select(row => row.ToJsonString(DataJson.LineOptions)));

            UseWindow(fixture, window =>
            {
                using var handler = new RecipeMockHandler();
                var panel = Panel(window);
                window.CreateTelemetryHandler = () => handler;
                string? preview = null;
                string? presentedId = null;
                panel.ConfirmShareRecipe = (record, json) =>
                {
                    presentedId = record.Id;
                    preview = json;
                    return (false, null);
                };
                OpenPanel(window, pump, pending: 1);
                Check(Confirmed(window).Items.Count == 1 && Pending(window).ItemTemplate.LoadContent() is FrameworkElement draft &&
                    draft.FindName("ShareEngineRecipeButton") == null, "待确认记录或篡改记录被列入投稿入口。");
                Button button = RecipeButton(window);
                Check(button.IsVisible && button.IsEnabled && Equals(button.Content, "提交到发件箱"), "签章有效的记录没有配方入队按钮。");
                Click(button);
                Wait(pump, () => preview != null && button.IsEnabled);
                using var json = JsonDocument.Parse(preview!);
                Check(presentedId == verified.Id && json.RootElement.GetProperty("kind").GetString() == "local-engine-recipe" &&
                    json.RootElement.GetProperty("payload").GetProperty("name").GetString() == verified.Name &&
                    !HasLocalRecipeData(preview!), "弹窗未预览选中的脱敏配方。");
                Check(handler.Bodies.Length == 0 && !Directory.Exists(RecipeQueueDirectory(fixture)), "取消投稿仍写入发件箱或发起请求。");
            });
        });

        test("TASK-056 WPF 确认配方后仅入队，显式发送保留预览和安全附言", () =>
        {
            var fixture = new EngineFixture(root, "task056-recipe-send");
            fixture.Store.ConfirmProposal(fixture.Propose("验真封包"));
            var outbox = new TelemetryOutbox(RecipePortableRoot(fixture));
            var unrelated = TelemetrySanitizer.CreateUnknownEngine(new ScanResult { FilesVisited = 1, ExtensionCounts = new() { [".bx51"] = 1 } });
            Check(outbox.Enqueue(unrelated), "无法准备验证单条投递范围的发件箱夹具。");

            UseWindow(fixture, window =>
            {
                using var handler = new RecipeMockHandler();
                var panel = Panel(window);
                window.CreateTelemetryHandler = () => handler;
                string? preview = null;
                const string note = "已复核目录结构。";
                panel.ConfirmShareRecipe = (_, json) => { preview = json; return (true, note); };
                OpenPanel(window, pump, pending: 0);
                Button button = RecipeButton(window);
                Click(button);
                Wait(pump, () => button.IsEnabled && RecipeStatus(window).Contains("已移入发件箱", StringComparison.Ordinal));
                var pending = outbox.ListPending();
                string recipeId = pending.Single(row => row.Kind == "local-engine-recipe").EventId;
                string queued = outbox.ReadPendingJson(recipeId)!;
                var approved = JsonNode.Parse(queued)!.AsObject();
                Check(handler.Bodies.Length == 0 && pending.Any(row => row.EventId == unrelated.EventId) &&
                    (string?)approved["userNote"] == note && !HasLocalRecipeData(queued), "配方入队发出了请求、丢失附言或包含私有字段。");
                approved.Remove("userNote");
                Check(preview != null && JsonNode.DeepEquals(approved, JsonNode.Parse(preview)), "审核之后，同一配方信封的已预览内容发生改变。");

                var settings = OpenRecipeOutbox(window, pump);
                Click(settings, "FlushTelemetryButton");
                Wait(pump, () => Find<TextBlock>(settings, "TelemetrySummaryText").Text.Contains("Issue #12", StringComparison.Ordinal));
                Check(handler.Bodies.Length == 2 && handler.Bodies.Contains(queued) && outbox.GetSentReceipt(recipeId)?.IssueNumber == 12 &&
                    outbox.ListPending().Count == 0 && !new UserSettingsStore(fixture.Settings).Read().TelemetryEnabled,
                    "立即发送改变了配方、缺少回执或改变了长期授权。");
            });
        });

        test("TASK-056 WPF 拒绝含本地盘符路径的投稿附言", () =>
        {
            var fixture = new EngineFixture(root, "task056-recipe-private-note");
            fixture.Store.ConfirmProposal(fixture.Propose("验真封包"));
            UseWindow(fixture, window =>
            {
                using var handler = new RecipeMockHandler();
                var panel = Panel(window);
                window.CreateTelemetryHandler = () => handler;
                const string privatePath = @"C:\private\game";
                panel.ConfirmShareRecipe = (_, _) => (true, $"样本目录 {privatePath}");
                OpenPanel(window, pump, pending: 0);
                Button button = RecipeButton(window);
                Click(button);
                Wait(pump, () => button.IsEnabled && RecipeStatus(window).Contains("本地路径", StringComparison.Ordinal));
                Check(!RecipeStatus(window).Contains(privatePath, StringComparison.Ordinal) && handler.Bodies.Length == 0 &&
                    !Directory.Exists(RecipeQueueDirectory(fixture)), "不安全的附言仍被公开、写入发件箱或投递。");
            });
        });

        test("TASK-056 WPF 记录在预览过程中被移除时要求重新核验", () =>
        {
            var fixture = new EngineFixture(root, "task056-recipe-stale");
            fixture.Store.ConfirmProposal(fixture.Propose("将在预览后移除的封包"));
            UseWindow(fixture, window =>
            {
                using var handler = new RecipeMockHandler();
                var panel = Panel(window);
                window.CreateTelemetryHandler = () => handler;
                bool removed = false;
                panel.ConfirmShareRecipe = (record, _) =>
                {
                    removed = fixture.Store.DeleteRecord(record.Id);
                    return (true, null);
                };
                OpenPanel(window, pump, pending: 0);
                Button button = RecipeButton(window);
                Click(button);
                Wait(pump, () => button.IsEnabled && RecipeStatus(window).Contains("重新确认", StringComparison.Ordinal));
                Check(removed && handler.Bodies.Length == 0 && !Directory.Exists(RecipeQueueDirectory(fixture)), "已失效的记录仍被入队或投递。");
            });
        });

        test("TASK-056 WPF 等待发件箱响应时可刷新引擎库，关窗取消请求并保留队列", () =>
        {
            var fixture = new EngineFixture(root, "task056-recipe-shutdown");
            fixture.Store.ConfirmProposal(fixture.Propose("验真封包"));
            UseWindow(fixture, window =>
            {
                using var handler = new RecipeMockHandler(waitForCancellation: true);
                var panel = Panel(window);
                window.CreateTelemetryHandler = () => handler;
                panel.ConfirmShareRecipe = (_, _) => (true, null);
                OpenPanel(window, pump, pending: 0);
                Click(RecipeButton(window));
                Wait(pump, () => RecipeStatus(window).Contains("已移入发件箱", StringComparison.Ordinal));
                Check(handler.Bodies.Length == 0, "配方入队提前发起了请求。");
                Click(OpenRecipeOutbox(window, pump), "FlushTelemetryButton");
                Wait(pump, () => handler.Bodies.Length == 1);

                OpenPanel(window, pump, pending: 0);
                var refresh = Find<Button>(panel, "RefreshEnginesButton");
                Check(refresh.IsEnabled && RecipeButton(window).IsEnabled, "发件箱请求占用了本机引擎库操作。");
                Click(refresh);
                Wait(pump, () => refresh.IsEnabled && Status(window) == "已刷新本机引擎库。");
                Check(!handler.Canceled.Task.IsCompleted && handler.Bodies.Length == 1, "刷新引擎库中断或重复发出了投递。");

                window.Close();
                pump(handler.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(3)));
                Wait(pump, () => !window.IsVisible);
                var outbox = new TelemetryOutbox(RecipePortableRoot(fixture));
                var waiting = outbox.ListPending().Single();
                Check(!waiting.IsSending && outbox.GetDueEventIds().Contains(waiting.EventId),
                    "关闭窗口后待发投稿仍被旧进程租约占用。");
            });
        });
    }

    private static Button RecipeButton(MainWindow window) => ItemButton(Confirmed(window), "ShareEngineRecipeButton");

    private static TelemetrySettingsPanel OpenRecipeOutbox(MainWindow window, Action<Task> pump)
    {
        Click(window, "NavSettings");
        Click(window, "NavTelemetrySettings");
        var settings = Find<TelemetrySettingsPanel>(window, "TelemetrySettingsView");
        Wait(pump, () => settings.IsVisible && Find<Button>(settings, "FlushTelemetryButton").IsEnabled);
        return settings;
    }

    private static string RecipeStatus(MainWindow window) => Find<TextBlock>(Panel(window), "EngineRecipeShareStatus").Text;

    private static string RecipePortableRoot(EngineFixture fixture) => Path.GetDirectoryName(Path.GetDirectoryName(fixture.Settings)!)!;

    private static string RecipeQueueDirectory(EngineFixture fixture) => Path.Combine(RecipePortableRoot(fixture), "Data", "telemetry");

    private static bool HasLocalRecipeData(string json) =>
        json.Contains("sourcePackagePath", StringComparison.OrdinalIgnoreCase) ||
        json.Contains("boundProjectPath", StringComparison.OrdinalIgnoreCase) ||
        json.Contains("confirmSeal", StringComparison.OrdinalIgnoreCase) ||
        json.Contains("recipeReceipt", StringComparison.OrdinalIgnoreCase);

    private sealed class RecipeMockHandler(bool waitForCancellation = false) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _bodies = new();
        internal string[] Bodies => _bodies.ToArray();
        internal TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get) return Task114RecipeRelay.Health();
            string body = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            _bodies.Enqueue(body);
            if (waitForCancellation)
            {
                try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Canceled.TrySetResult();
                    throw;
                }
            }
            return Task114RecipeRelay.Receipt(JsonNode.Parse(body)!["eventId"]!.GetValue<string>());
        }
    }
}
