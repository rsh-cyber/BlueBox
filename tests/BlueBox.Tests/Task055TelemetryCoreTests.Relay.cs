using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static partial class Task055TelemetryCoreTests
{
    private static void RunRelay(string root, Action<string, Action> test)
    {
        test("TASK-055 中继默认关闭时不访问发件箱或网络", () =>
        {
            var portable = Path.Combine(root, "relay-disabled");
            var outbox = new TelemetryOutbox(portable);
            using var relay = new TelemetryRelayClient(outbox, new RelayHandler((_, _) =>
                throw new InvalidOperationException("Disabled telemetry tried to send a request.")));

            var result = relay.FlushAsync(new UserSettings()).GetAwaiter().GetResult();

            CheckRelay(result.Status == "disabled" && !Directory.Exists(Path.Combine(portable, "Data", "telemetry")),
                "Default telemetry accessed the outbox.");
        });

        test("TASK-055 中继拦截非法端点并保留待发事件", () =>
        {
            var clock = new RelayClock();
            var outbox = new TelemetryOutbox(Path.Combine(root, "relay-http-blocked"), clock);
            SeedRelay(outbox, clock);
            using var relay = new TelemetryRelayClient(outbox, new RelayHandler((_, _) =>
                throw new InvalidOperationException("An invalid endpoint tried to send a request.")), clock);

            var result = relay.FlushAsync(new UserSettings { TelemetryEndpointUrl = "file:///private" },
                explicitRequest: true).GetAwaiter().GetResult();

            CheckRelay(result.Status == "invalid-endpoint" && outbox.ListPending().Single().Attempts == 0,
                "An invalid endpoint changed the queued event.");
        });

        foreach (string workerStatus in new[] { "created", "aggregated", "deduplicated" })
        {
            test($"TASK-055 202 {workerStatus} 记录安全回执并出队", () =>
            {
                var clock = new RelayClock();
                var outbox = new TelemetryOutbox(Path.Combine(root, $"relay-{workerStatus}"), clock);
                string eventId = SeedRelay(outbox, clock);
                using var relay = new TelemetryRelayClient(outbox, new RelayHandler(async (request, token) =>
                {
                    CheckRelay(request.Method == HttpMethod.Post &&
                        request.RequestUri?.AbsoluteUri == "http://example.invalid/v1/events" &&
                        request.Content?.Headers.ContentType?.MediaType == "application/json",
                        "The relay sent an unexpected request.");
                    using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(token).ConfigureAwait(false));
                    CheckRelay(body.RootElement.GetProperty("eventId").GetString() == eventId,
                        "The relay did not send the queued event.");
                    return new(HttpStatusCode.Accepted) { Content = new StringContent(
                        $$"""{"ok":true,"status":"{{workerStatus}}","issueNumber":27,"count":1}""",
                        Encoding.UTF8, "application/json") };
                }), clock);

                var result = relay.FlushAsync(new UserSettings { TelemetryEndpointUrl = "http://example.invalid/v1/events" },
                    explicitRequest: true).GetAwaiter().GetResult();
                var summary = outbox.GetSummary();

                CheckRelay(result.Sent == 1 && summary.PendingCount == 0 && summary.SentCount == 1 &&
                    summary.LastResult == workerStatus && summary.LastIssueNumber == 27 && summary.LastSentUtc == clock.GetUtcNow(),
                    "The worker receipt was not reflected in durable state.");
            });
        }

        test("TASK-055 200 完成投递时只保留可信回执字段", () =>
        {
            var clock = new RelayClock();
            var outbox = new TelemetryOutbox(Path.Combine(root, "relay-untrusted-receipt"), clock);
            SeedRelay(outbox, clock);
            using var relay = new TelemetryRelayClient(outbox, new RelayHandler((_, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ok":true,"status":"C:/Users/PrivateName","issueNumber":"77"}""")
                })), clock);

            var result = relay.FlushAsync(new UserSettings { TelemetryEnabled = true }).GetAwaiter().GetResult();
            var summary = outbox.GetSummary();

            CheckRelay(result.Sent == 1 && summary.LastResult == "accepted" && summary.LastIssueNumber is null,
                "An arbitrary response string or untyped issue number reached outbox state.");
        });

        test("TASK-055 无长度响应的回执正文读取保持有界", () =>
        {
            var clock = new RelayClock();
            var outbox = new TelemetryOutbox(Path.Combine(root, "relay-large-receipt"), clock);
            SeedRelay(outbox, clock);
            var body = new RelayUnboundedStream();
            using var relay = new TelemetryRelayClient(outbox, new RelayHandler((_, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StreamContent(body) })), clock);

            var result = relay.FlushAsync(new UserSettings { TelemetryEnabled = true }).GetAwaiter().GetResult();

            CheckRelay(result.Sent == 1 && body.BytesRead is > 0 and <= 4097 && outbox.GetSummary().LastResult == "accepted",
                "The relay did not bound receipt parsing or failed to recognize the acceptance status.");
        });

        foreach (int statusCode in new[] { 400, 413, 415 })
        {
            test($"TASK-055 HTTP {statusCode} 永久拒收后丢弃事件", () =>
            {
                var clock = new RelayClock();
                var outbox = new TelemetryOutbox(Path.Combine(root, $"relay-drop-{statusCode}"), clock);
                SeedRelay(outbox, clock);
                using var relay = new TelemetryRelayClient(outbox, new RelayHandler((_, _) => Task.FromResult(
                    new HttpResponseMessage((HttpStatusCode)statusCode) { Content = new StringContent("private response") })), clock);

                var result = relay.FlushAsync(new UserSettings { TelemetryEnabled = true }).GetAwaiter().GetResult();
                var summary = outbox.GetSummary();

                CheckRelay(result.Dropped == 1 && summary.PendingCount == 0 && summary.DroppedCount == 1 &&
                    summary.LastResult == $"http-{statusCode}", "The rejected event stayed pending or exposed the response body.");
            });
        }

        foreach (bool absoluteDate in new[] { false, true })
        {
            test($"TASK-055 429 尊重 Retry-After {(absoluteDate ? "HTTP 日期" : "秒数")}", () =>
            {
                var clock = new RelayClock();
                var outbox = new TelemetryOutbox(Path.Combine(root, $"relay-retry-after-{absoluteDate}"), clock);
                SeedRelay(outbox, clock);
                int calls = 0;
                using var relay = new TelemetryRelayClient(outbox, new RelayHandler((_, _) =>
                {
                    if (++calls > 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                    var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    response.Headers.RetryAfter = absoluteDate
                        ? new RetryConditionHeaderValue(clock.GetUtcNow().AddMinutes(7))
                        : new RetryConditionHeaderValue(TimeSpan.FromMinutes(7));
                    return Task.FromResult(response);
                }), clock);
                var settings = new UserSettings { TelemetryEnabled = true };

                var result = relay.FlushAsync(settings).GetAwaiter().GetResult();
                var pending = outbox.ListPending().Single();
                CheckRelay(result.Deferred == 1 && pending.Attempts == 1 && pending.LastError == "http-429" &&
                    pending.NextRetryUtc == clock.GetUtcNow().AddMinutes(7), "The relay retried sooner than the server allowed.");
                clock.Advance(TimeSpan.FromMinutes(6));
                CheckRelay(relay.FlushAsync(settings, explicitRequest: true).GetAwaiter().GetResult().Sent == 0 && calls == 1,
                    "An explicit flush ignored Retry-After.");
                clock.Advance(TimeSpan.FromMinutes(1));
                CheckRelay(relay.FlushAsync(settings).GetAwaiter().GetResult().Sent == 1 && calls == 2,
                    "The deferred event could not be sent when due.");
            });
        }

        test("TASK-055 429 暂停对同一端点的后续批次", () =>
        {
            var clock = new RelayClock();
            var portable = Path.Combine(root, "relay-rate-limit-batch");
            var outbox = new TelemetryOutbox(portable, clock);
            SeedRelay(outbox, clock);
            SeedRelay(outbox, clock, 'b');
            int calls = 0;
            using var relay = new TelemetryRelayClient(outbox, new RelayHandler((_, _) =>
            {
                calls++;
                var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(7));
                return Task.FromResult(response);
            }), clock);
            var settings = new UserSettings { TelemetryEnabled = true, TelemetryEndpointUrl = "https://first.invalid/v1/events" };

            CheckRelay(relay.FlushAsync(settings).GetAwaiter().GetResult().Deferred == 1 && calls == 1 &&
                outbox.ListPending().Count(item => item.Attempts == 0) == 1, "The relay continued the rate-limited batch.");
            using var next = new TelemetryRelayClient(new TelemetryOutbox(portable, clock), new RelayHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))), clock);
            var paused = next.FlushAsync(settings, explicitRequest: true).GetAwaiter().GetResult();
            CheckRelay(paused.Status == "deferred" && paused.Sent == 0 && paused.NextRetryUtc == clock.GetUtcNow().AddMinutes(7),
                "A new relay ignored the endpoint's persisted rate limit.");

            settings.TelemetryEndpointUrl = "https://second.invalid/v1/events";
            CheckRelay(next.FlushAsync(settings).GetAwaiter().GetResult().Sent == 1,
                "Rate limiting the first endpoint incorrectly paused the second endpoint.");
        });

        test("TASK-055 503 500 和连接错误遵循 1m 10m 1h 24h 退避", () =>
        {
            var clock = new RelayClock();
            var portable = Path.Combine(root, "relay-backoff");
            var outbox = new TelemetryOutbox(portable, clock);
            SeedRelay(outbox, clock);
            int calls = 0;
            using var relay = new TelemetryRelayClient(outbox, new RelayHandler((_, _) => ++calls switch
            {
                1 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
                2 => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)),
                3 => throw new HttpRequestException("Private network error containing a personal path."),
                _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway))
            }), clock);
            var settings = new UserSettings { TelemetryEnabled = true };
            double[] minutes = [1, 10, 60, 1440, 1440];
            for (int attempt = 0; attempt < minutes.Length; attempt++)
            {
                var result = relay.FlushAsync(settings).GetAwaiter().GetResult();
                var pending = new TelemetryOutbox(portable, clock).ListPending().Single();
                CheckRelay(result.Deferred == 1 && pending.Attempts == attempt + 1 &&
                    pending.NextRetryUtc == clock.GetUtcNow().AddMinutes(minutes[attempt]) &&
                    pending.LastError == (attempt == 2 ? "network" : "http-5xx"), "The retry state or backoff interval was incorrect.");
                clock.Advance(TimeSpan.FromMinutes(minutes[attempt]));
            }
        });

        test("TASK-055 投递超时覆盖响应正文读取", () =>
        {
            var clock = new RelayClock();
            var outbox = new TelemetryOutbox(Path.Combine(root, "relay-timeout-body"), clock);
            SeedRelay(outbox, clock);
            using var relay = new TelemetryRelayClient(outbox, new RelayHandler((_, _) => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new RelayDelayedContent(clock) })), clock);

            var result = relay.FlushAsync(new UserSettings { TelemetryEnabled = true }).GetAwaiter().GetResult();
            var pending = outbox.ListPending().Single();

            CheckRelay(result.Deferred == 1 && pending.Attempts == 1 && pending.LastError == "timeout" &&
                pending.NextRetryUtc == clock.GetUtcNow().AddMinutes(1), "The request deadline did not cover reading the acknowledgement.");
        });

        test("TASK-055 HTTP 302 保留事件并且不跟随 Location", () =>
        {
            var clock = new RelayClock();
            var outbox = new TelemetryOutbox(Path.Combine(root, "relay-redirect"), clock);
            SeedRelay(outbox, clock);
            int calls = 0;
            using var relay = new TelemetryRelayClient(outbox, new RelayHandler((_, _) =>
            {
                calls++;
                var response = new HttpResponseMessage(HttpStatusCode.Redirect);
                response.Headers.Location = new Uri("https://different-host.invalid/private");
                return Task.FromResult(response);
            }), clock);

            var result = relay.FlushAsync(new UserSettings { TelemetryEnabled = true }).GetAwaiter().GetResult();
            var pending = outbox.ListPending().Single();

            CheckRelay(result.Deferred == 1 && calls == 1 && pending.LastError == "http-redirect",
                "A redirect was followed, persisted verbatim, or treated as a successful delivery.");
        });

        test("TASK-055 两个投递器不会同时投递同一事件", () =>
        {
            var clock = new RelayClock();
            var portable = Path.Combine(root, "relay-concurrent");
            var outbox = new TelemetryOutbox(portable, clock);
            SeedRelay(outbox, clock);
            var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var first = new TelemetryRelayClient(outbox, new RelayHandler((_, _) => response.Task), clock);
            using var second = new TelemetryRelayClient(new TelemetryOutbox(portable, clock), new RelayHandler((_, _) =>
                throw new InvalidOperationException("The concurrent relay used an event already in flight.")), clock);
            var settings = new UserSettings { TelemetryEnabled = true };

            var sending = first.FlushAsync(settings);
            CheckRelay(second.FlushAsync(settings).GetAwaiter().GetResult().Sent == 0, "The second relay sent the reserved event.");
            response.SetResult(new HttpResponseMessage(HttpStatusCode.OK));

            CheckRelay(sending.GetAwaiter().GetResult().Sent == 1 && outbox.GetSummary().SentCount == 1,
                "The first relay did not commit the acknowledgement.");
        });

        test("TASK-055 调用方取消立即释放投递占用且不增加尝试次数", () =>
        {
            var clock = new RelayClock();
            var outbox = new TelemetryOutbox(Path.Combine(root, "relay-cancelled"), clock);
            SeedRelay(outbox, clock);
            using var cancellation = new CancellationTokenSource();
            using var relay = new TelemetryRelayClient(outbox, new RelayHandler((_, token) =>
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Cancellation did not reach the request.");
            }), clock);
            var settings = new UserSettings { TelemetryEnabled = true };

            var result = relay.FlushAsync(settings, token: cancellation.Token).GetAwaiter().GetResult();
            CheckRelay(result.Status == "cancelled" && outbox.ListPending().Single().Attempts == 0,
                "Caller cancellation altered the event retry schedule.");
            using var next = new TelemetryRelayClient(outbox, new RelayHandler((_, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))), clock);
            CheckRelay(next.FlushAsync(settings).GetAwaiter().GetResult().Sent == 1,
                "The event remained occupied after cancellation.");
        });

        test("TASK-055 发送前读取授权失败时保留事件且释放投递占用", () =>
        {
            var clock = new RelayClock();
            var outbox = new TelemetryOutbox(Path.Combine(root, "relay-consent-error"), clock);
            SeedRelay(outbox, clock);
            int calls = 0;
            using var relay = new TelemetryRelayClient(outbox, new RelayHandler((_, _) =>
            {
                calls++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }), clock);
            var settings = new UserSettings { TelemetryEnabled = true };

            var result = relay.FlushAsync(settings, allowNextRequest: () => throw new IOException())
                .GetAwaiter().GetResult();

            CheckRelay(result.Status == "stopped" && outbox.ListPending().Single().Attempts == 0 && calls == 0,
                "A failed consent check attempted to send the event or change its retry schedule.");
            CheckRelay(relay.FlushAsync(settings).GetAwaiter().GetResult().Sent == 1,
                "The event remained occupied after the consent check failed.");
        });
    }

    private static string SeedRelay(TelemetryOutbox outbox, RelayClock clock, char fingerprint = 'a')
    {
        var envelope = TelemetrySanitizer.CreateUnknownEngine(new ScanResult()) with
        {
            CreatedUtc = clock.GetUtcNow().UtcDateTime.ToString("O"),
            FingerprintHash = new string(fingerprint, 64)
        };
        CheckRelay(outbox.Enqueue(envelope), "Could not seed the relay event.");
        return envelope.EventId;
    }

    private static void CheckRelay(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class RelayHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request, cancellationToken);
    }

    internal sealed class RelayClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);
        private RelayTimer? _timer;

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timer = new RelayTimer(callback, state, _now + dueTime);
            return _timer;
        }

        public void Advance(TimeSpan duration)
        {
            _now += duration;
            _timer?.FireIfDue(_now);
        }

        private sealed class RelayTimer(TimerCallback callback, object? state, DateTimeOffset deadline) : ITimer
        {
            private bool _disposed;

            public void FireIfDue(DateTimeOffset now)
            {
                if (_disposed || now < deadline) return;
                Dispose();
                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => _disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    private sealed class RelayDelayedContent(RelayClock clock) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new NotSupportedException();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            var waiting = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            clock.Advance(TimeSpan.FromSeconds(19));
            CheckRelay(!waiting.IsCompleted, "The relay timed out before twenty seconds.");
            clock.Advance(TimeSpan.FromSeconds(1));
            CheckRelay(waiting.IsCanceled, "The relay did not time out at twenty seconds.");
            await waiting.ConfigureAwait(false);
            return new MemoryStream();
        }
    }

    private sealed class RelayUnboundedStream : MemoryStream
    {
        public int BytesRead { get; private set; }
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (BytesRead >= 8192) throw new IOException("Receipt buffering exceeded the expected limit.");
            buffer.Span.Fill((byte)' ');
            BytesRead += buffer.Length;
            return ValueTask.FromResult(buffer.Length);
        }
    }
}
