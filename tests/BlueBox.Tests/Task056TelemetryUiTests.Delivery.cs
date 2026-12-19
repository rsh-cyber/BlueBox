using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static partial class Task056TelemetryUiTests
{
    private static void RunDelivery(string root, Action<string, Action> test)
    {
        test("TASK-056 无附言的手动反馈只投递指定事件并保留独立回执", () =>
        {
            string portable = Path.Combine(root, "delivery-single");
            var clock = new DeliveryClock();
            var outbox = new TelemetryOutbox(portable, clock);
            var automatic = CreateDeliveryEvent(".arc", clock);
            var manual = CreateDeliveryEvent(clock: clock);
            RequireDelivery(outbox.Enqueue(automatic) && manual.UserNote == null && outbox.EnqueueManual(manual),
                "Could not queue the unrelated event and the no-note manual report.");

            outbox = new TelemetryOutbox(portable, clock);
            var sentIds = new List<string?>();
            using var relay = new TelemetryRelayClient(outbox, new DeliveryHandler(async (request, token) =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token).ConfigureAwait(false));
                sentIds.Add(body.RootElement.GetProperty("eventId").GetString());
                return DeliveryAccepted(sentIds.Count == 1 ? 12 : 27);
            }), clock);
            var settings = new UserSettings();
            var result = relay.FlushEventAsync(settings, manual.EventId).GetAwaiter().GetResult();
            RequireDelivery(!settings.TelemetryEnabled && result.Sent == 1 && sentIds.SequenceEqual([manual.EventId]) &&
                outbox.ListPending().Single().EventId == automatic.EventId && outbox.GetSentReceipt(automatic.EventId) == null,
                "The one-off action did not send exactly its own report with long-term consent disabled.");

            RequireDelivery(relay.FlushEventAsync(settings, automatic.EventId).GetAwaiter().GetResult().Sent == 1 &&
                outbox.GetSummary().LastIssueNumber == 27 &&
                new TelemetryOutbox(portable, clock).GetSentReceipt(manual.EventId) is
                    { Status: "created", IssueNumber: 12, SentUtc: var sentUtc } && sentUtc == clock.GetUtcNow(),
                "The exact report receipt was replaced when another event was delivered.");
        });

        test("TASK-056 手动反馈持久化后不参与自动指纹去重", () =>
        {
            string portable = Path.Combine(root, "delivery-manual-dedup");
            var outbox = new TelemetryOutbox(portable);
            var original = CreateDeliveryEvent();
            var manual = CreateDeliveryEvent();
            RequireDelivery(outbox.Enqueue(original) && original.FingerprintHash == manual.FingerprintHash &&
                outbox.EnqueueManual(manual) && outbox.DeletePending(original.EventId),
                "The pending automatic fingerprint suppressed the no-note manual report.");

            using var cancellation = new CancellationTokenSource();
            using var cancellingRelay = new TelemetryRelayClient(outbox, new DeliveryHandler((_, _) =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<HttpResponseMessage>(cancellation.Token);
            }));
            var settings = new UserSettings();
            RequireDelivery(cancellingRelay.FlushEventAsync(settings, manual.EventId, cancellation.Token)
                .GetAwaiter().GetResult().Status == "cancelled", "The caller could not cancel a manual send.");

            outbox = new TelemetryOutbox(portable);
            var automatic = CreateDeliveryEvent();
            RequireDelivery(outbox.Enqueue(automatic) && !outbox.Enqueue(CreateDeliveryEvent()) &&
                outbox.DeletePending(automatic.EventId),
                "The pending manual report suppressed an automatic report or weakened automatic deduplication.");
            using var relay = new TelemetryRelayClient(outbox, new DeliveryHandler((_, _) =>
                Task.FromResult(DeliveryAccepted(12))));
            RequireDelivery(relay.FlushEventAsync(settings, manual.EventId).GetAwaiter().GetResult().Sent == 1 &&
                new TelemetryOutbox(portable).Enqueue(CreateDeliveryEvent()),
                "A durable manual receipt suppressed a later automatic report.");
        });

        test("TASK-056 定向发送遵守事件退避和中转限流", () =>
        {
            var clock = new DeliveryClock();
            var outbox = new TelemetryOutbox(Path.Combine(root, "delivery-backoff"), clock);
            var first = CreateDeliveryEvent(".dat", clock);
            var second = CreateDeliveryEvent(".arc", clock);
            RequireDelivery(outbox.EnqueueManual(first) && outbox.Enqueue(second), "Could not queue both reports.");

            int requests = 0;
            using var relay = new TelemetryRelayClient(outbox, new DeliveryHandler((_, _) =>
            {
                if (++requests == 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                if (requests != 2) return Task.FromResult(DeliveryAccepted(12));
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(20));
                return Task.FromResult(limited);
            }), clock);
            var settings = new UserSettings();
            var retryAt = clock.GetUtcNow().AddMinutes(1);
            RequireDelivery(relay.FlushEventAsync(settings, first.EventId).GetAwaiter().GetResult().NextRetryUtc == retryAt &&
                relay.FlushEventAsync(settings, first.EventId).GetAwaiter().GetResult() is
                    { Status: "deferred", NextRetryUtc: var eventRetry } && eventRetry == retryAt && requests == 1,
                "The requested event could bypass its stored backoff or did not report the retry time.");
            clock.Advance(TimeSpan.FromMinutes(1));
            var resetAt = clock.GetUtcNow().AddMinutes(20);
            RequireDelivery(relay.FlushEventAsync(settings, first.EventId).GetAwaiter().GetResult().NextRetryUtc == resetAt &&
                relay.FlushEventAsync(settings, second.EventId).GetAwaiter().GetResult() is
                    { Status: "deferred", NextRetryUtc: var relayRetry } && relayRetry == resetAt && requests == 2,
                "A different requested event could bypass the relay's stored rate limit.");
            clock.Advance(TimeSpan.FromMinutes(20));
            RequireDelivery(relay.FlushEventAsync(settings, first.EventId).GetAwaiter().GetResult().Sent == 1 &&
                requests == 3 && outbox.ListPending().Single() is { Attempts: 0 } pending && pending.EventId == second.EventId,
                "The targeted request did not resume in isolation after the limit expired.");
        });

        test("TASK-056 定向发送不会重复投递已取得租约的事件", () =>
        {
            string portable = Path.Combine(root, "delivery-active-lease");
            var outbox = new TelemetryOutbox(portable);
            var manual = CreateDeliveryEvent();
            RequireDelivery(outbox.EnqueueManual(manual), "Could not queue the report.");

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var background = new TelemetryRelayClient(outbox, new DeliveryHandler(async (_, token) =>
            {
                started.SetResult();
                await release.Task.WaitAsync(token).ConfigureAwait(false);
                return DeliveryAccepted(12);
            }));
            using var targeted = new TelemetryRelayClient(new TelemetryOutbox(portable), new DeliveryHandler((_, _) =>
                throw new InvalidOperationException("Another sender already owns this report.")));
            var sending = background.FlushAsync(new UserSettings { TelemetryEnabled = true });
            try
            {
                started.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                var waiting = CreateDeliveryEvent(".arc");
                RequireDelivery(outbox.Enqueue(waiting) && outbox.ListPending().Any(item => item.EventId == manual.EventId && item.IsSending) &&
                    !outbox.DeletePending(manual.EventId, preserveInFlight: true) && outbox.ClearPending(preserveInFlight: true) == 1,
                    "Desktop queue management treated a request already in-flight as unsent.");
                RequireDelivery(targeted.FlushEventAsync(new UserSettings(), manual.EventId).GetAwaiter().GetResult().Sent == 0,
                    "The targeted send received credit before the in-flight request finished.");
            }
            finally { release.TrySetResult(); }
            RequireDelivery(sending.GetAwaiter().GetResult().Sent == 1 &&
                outbox.GetSentReceipt(manual.EventId)?.IssueNumber == 12 && outbox.GetSummary().SentCount == 1,
                "The in-flight report did not commit a single receipt.");
        });
    }

    private static TelemetryEventEnvelope CreateDeliveryEvent(string extension = ".dat", TimeProvider? clock = null)
    {
        var envelope = TelemetrySanitizer.CreateUnknownEngine(new ScanResult
        {
            FilesVisited = 1,
            ExtensionCounts = new() { [extension] = 1 }
        });
        return clock == null ? envelope : envelope with { CreatedUtc = clock.GetUtcNow().UtcDateTime.ToString("O") };
    }

    private static HttpResponseMessage DeliveryAccepted(int issue) => new(HttpStatusCode.Accepted)
    {
        Content = new StringContent($$"""{"ok":true,"status":"created","issueNumber":{{issue}},"count":1}""",
            Encoding.UTF8, "application/json")
    };

    private static void RequireDelivery(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class DeliveryHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }

    private sealed class DeliveryClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan duration) => _now += duration;
    }
}
