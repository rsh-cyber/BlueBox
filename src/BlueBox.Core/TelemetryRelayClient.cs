using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record TelemetryFlushResult(
    string Status, int Sent = 0, int Dropped = 0, int Deferred = 0, DateTimeOffset? NextRetryUtc = null)
{
    [JsonIgnore] public int AutoQuotaDeferred { get; init; }
    [JsonIgnore] public int CapabilityDeferred { get; init; }
}

public sealed class TelemetryRelayClient : IDisposable
{
    private const int ReceiptLimit = 4096;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private readonly TelemetryOutbox _outbox;
    private readonly HttpClient _client;
    private readonly TimeProvider _clock;
    private readonly bool _allowHttp;

    public TelemetryRelayClient(TelemetryOutbox outbox, HttpMessageHandler? handler = null, TimeProvider? clock = null)
    {
        _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
        _clock = clock ?? TimeProvider.System;
        _allowHttp = handler != null;
        _client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            // One linked deadline in DeliverAsync covers the request and receipt body.
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public Task<TelemetryFlushResult> FlushAsync(UserSettings settings, bool explicitRequest = false,
        CancellationToken token = default, Func<bool>? allowNextRequest = null) =>
        FlushCoreAsync(settings, explicitRequest ? TelemetryDeliveryMode.ExplicitBatch : TelemetryDeliveryMode.AutomaticBatch,
            targetEventId: null, token, allowNextRequest);

    internal Task<TelemetryFlushResult> FlushStartupAsync(UserSettings settings, CancellationToken token, Func<bool> allowNextRequest) =>
        FlushCoreAsync(settings, TelemetryDeliveryMode.StartupAutomatic, targetEventId: null, token, allowNextRequest);

    public Task<TelemetryFlushResult> FlushEventAsync(UserSettings settings, string eventId, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(eventId);
        return FlushCoreAsync(settings, TelemetryDeliveryMode.Targeted, eventId, token, allowNextRequest: null);
    }

    private async Task<TelemetryFlushResult> FlushCoreAsync(UserSettings settings, TelemetryDeliveryMode mode,
        string? targetEventId, CancellationToken token, Func<bool>? allowNextRequest)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.TelemetryEnabled && (mode is TelemetryDeliveryMode.AutomaticBatch or TelemetryDeliveryMode.StartupAutomatic))
            return new("disabled");
        if (token.IsCancellationRequested) return new("cancelled");

        Uri endpoint;
        try { endpoint = TelemetryEndpoint.Resolve(settings.TelemetryEndpointUrl, allowHttp: _allowHttp); }
        catch (Exception error) when (error is ArgumentException or FormatException) { return new("invalid-endpoint"); }

        // Rate limits apply to the origin. Persist its hash instead of the endpoint URL.
        string endpointKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint.GetLeftPart(UriPartial.Authority))));
        int sent = 0, dropped = 0, deferred = 0, autoQuotaDeferred = 0, capabilityDeferred = 0;
        DateTimeOffset? nextRetryUtc = null;

        try
        {
            if (_outbox.GetRelayRetryUtc(endpointKey) is { } pausedUntil)
                return new("deferred", NextRetryUtc: pausedUntil);

            string[] eventIds = targetEventId == null ? _outbox.GetDueEventIds(mode, includeAutoQuotaDeferred: true) : [targetEventId];
            foreach (string eventId in eventIds)
            {
                if (token.IsCancellationRequested) return Result("cancelled");
                var lease = _outbox.TryLease(eventId, endpointKey, out var eventRetryUtc, out bool waitedForAutoQuota, mode);
                if (lease == null)
                {
                    if (waitedForAutoQuota)
                    {
                        deferred++;
                        autoQuotaDeferred++;
                        RememberRetry(eventRetryUtc);
                    }
                    else if (targetEventId != null) nextRetryUtc = eventRetryUtc;
                    continue;
                }
                if (!MaySend(allowNextRequest))
                {
                    _outbox.Release(lease);
                    return Result("stopped");
                }

                Delivery delivery;
                try { delivery = await DeliverAsync(endpoint, lease, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    _outbox.Release(lease);
                    return Result("cancelled");
                }

                bool rateLimited = delivery.Status == "http-429";
                bool autoQuota = delivery.Status == TelemetryOutbox.AutoQuotaRetry;
                if (_outbox.Complete(lease, delivery.Outcome, delivery.Status, delivery.IssueNumber, delivery.NextRetryUtc,
                    rateLimited || autoQuota ? endpointKey : null, mode))
                {
                    switch (delivery.Outcome)
                    {
                        case TelemetryDeliveryOutcome.Sent:
                            sent++;
                            break;
                        case TelemetryDeliveryOutcome.Dropped:
                            dropped++;
                            break;
                        case TelemetryDeliveryOutcome.Retry:
                            deferred++;
                            if (delivery.MissingCapability) capabilityDeferred++;
                            if (autoQuota && lease.IsAutomatic) autoQuotaDeferred++;
                            RememberRetry(delivery.NextRetryUtc);
                            break;
                    }
                }

                if (rateLimited)
                {
                    nextRetryUtc = delivery.NextRetryUtc;
                    return Result(token.IsCancellationRequested ? "cancelled" : "deferred");
                }
                if (autoQuota && token.IsCancellationRequested) return Result("cancelled");
            }

            if (_outbox.GetRelayRetryUtc(endpointKey) is { } concurrentlyPausedUntil)
                nextRetryUtc = concurrentlyPausedUntil;
            return Result(nextRetryUtc.HasValue ? "deferred" : "completed");
        }
        catch (Exception error) when (IsStorageError(error))
        {
            return Result("outbox-error");
        }

        void RememberRetry(DateTimeOffset? retryUtc)
        {
            if (retryUtc != null && (nextRetryUtc == null || retryUtc < nextRetryUtc)) nextRetryUtc = retryUtc;
        }

        TelemetryFlushResult Result(string status) =>
            new(status, sent, dropped, deferred, nextRetryUtc) { AutoQuotaDeferred = autoQuotaDeferred, CapabilityDeferred = capabilityDeferred };
    }

    public void Dispose() => _client.Dispose();

    private async Task<Delivery> DeliverAsync(Uri endpoint, TelemetryDeliveryLease lease, CancellationToken token)
    {
        using var timeout = new CancellationTokenSource(RequestTimeout, _clock);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(lease.RequestJson) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        int priorAttempts = lease.Attempts;

        try
        {
            token.ThrowIfCancellationRequested();
            if ((lease.IsCommunityTool || lease.IsRecipe) &&
                await CheckManualSupportAsync(endpoint, lease, cancellation.Token).ConfigureAwait(false) is { } held)
                return held;
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token)
                .ConfigureAwait(false);
            int statusCode = (int)response.StatusCode;
            switch (statusCode)
            {
                case 200:
                case 202:
                    if (lease.IsCommunityTool || lease.IsRecipe)
                        return await ReadManualReceiptAsync(response.Content, lease, cancellation.Token).ConfigureAwait(false);
                    return await ReadReceiptAsync(response.Content, cancellation.Token).ConfigureAwait(false);
                case 400:
                case 413:
                case 415:
                    // An older endpoint may not recognize this private inbox yet. Keep the reviewed
                    // copy available for a manual retry, withdrawal or individual offline export.
                    if (lease.IsCommunityTool || lease.IsRecipe) return Retry("http-unexpected", priorAttempts);
                    return new(TelemetryDeliveryOutcome.Dropped, "http-" + statusCode.ToString(CultureInfo.InvariantCulture));
                case 429:
                    return await ReadRateLimitAsync(response, priorAttempts, cancellation.Token).ConfigureAwait(false);
                case >= 300 and < 400:
                    return Retry("http-redirect", priorAttempts);
                case >= 500 and < 600:
                    return Retry("http-5xx", priorAttempts);
                default:
                    return Retry("http-unexpected", priorAttempts);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Retry("timeout", priorAttempts);
        }
        catch (TimeoutException)
        {
            return Retry("timeout", priorAttempts);
        }
        catch (Exception error) when (IsTransportError(error))
        {
            return Retry("network", priorAttempts);
        }
    }

    private async Task<Delivery?> CheckManualSupportAsync(Uri endpoint, TelemetryDeliveryLease lease, CancellationToken token)
    {
        var unsupported = Retry("http-unexpected", lease.Attempts) with { MissingCapability = true };
        if (endpoint.Query.Length != 0 || endpoint.AbsolutePath != "/v1/events") return unsupported;
        using var response = await _client.GetAsync(new Uri(endpoint, "/health"),
            HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if ((int)response.StatusCode == 429) return Retry("http-429", lease.Attempts, response.Headers);
        if ((int)response.StatusCode >= 500) return Retry("http-5xx", lease.Attempts);
        if (!response.IsSuccessStatusCode) return unsupported;
        var body = await ReadBoundedBodyAsync(response.Content, allowOverflowProbe: true, token).ConfigureAwait(false);
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            string kind = lease.IsRecipe ? "local-engine-recipe" : CommunityToolSubmission.Kind;
            bool Has(string key) => root.TryGetProperty(key, out var enabled) && enabled.ValueKind == JsonValueKind.True;
            // Tool review needs private KV only. Recipes additionally require upstream posting and event-bound receipts.
            if (root.ValueKind == JsonValueKind.Object && Has("kvConfigured") &&
                (lease.IsRecipe ? Has("ok") && Has("githubConfigured") && Has("recipeReceipts") : Has("privateToolReview")) &&
                root.TryGetProperty("supportedKinds", out var kinds) && kinds.ValueKind == JsonValueKind.Array &&
                kinds.EnumerateArray().Any(k => k.ValueKind == JsonValueKind.String && k.ValueEquals(kind))) return null;
        }
        catch (JsonException) { }
        return unsupported;
    }

    private async Task<Delivery> ReadManualReceiptAsync(HttpContent content, TelemetryDeliveryLease lease, CancellationToken token)
    {
        var body = await ReadBoundedBodyAsync(content, allowOverflowProbe: true, token).ConfigureAwait(false);
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True &&
                root.TryGetProperty("eventId", out var id) && id.ValueKind == JsonValueKind.String && id.ValueEquals(lease.EventId) &&
                root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String)
            {
                if (lease.IsCommunityTool && status.GetString() is "accepted" or "deduplicated" &&
                    root.TryGetProperty("review", out var review) && review.ValueKind == JsonValueKind.String && review.ValueEquals("private"))
                    return new(TelemetryDeliveryOutcome.Sent, status.GetString()!);
                if (lease.IsRecipe && status.GetString() is "created" or "aggregated" or "deduplicated" &&
                    root.TryGetProperty("issueNumber", out var number) && number.ValueKind == JsonValueKind.Number &&
                    number.TryGetInt64(out long issue) && issue is > 0 and <= 9007199254740991L)
                    return new(TelemetryDeliveryOutcome.Sent, status.GetString()!, IssueNumber: issue);
            }
        }
        catch (JsonException) { }
        return Retry("http-unexpected", lease.Attempts);
    }

    private static async Task<Delivery> ReadReceiptAsync(HttpContent content, CancellationToken token)
    {
        var accepted = new Delivery(TelemetryDeliveryOutcome.Sent, "accepted");
        var body = await ReadBoundedBodyAsync(content, allowOverflowProbe: true, token).ConfigureAwait(false);
        if (body.IsEmpty) return accepted;
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return accepted;
            string? status = root.TryGetProperty("status", out var statusValue) && statusValue.ValueKind == JsonValueKind.String
                ? statusValue.GetString() : null;
            long? issue = root.TryGetProperty("issueNumber", out var issueValue) && issueValue.ValueKind == JsonValueKind.Number &&
                issueValue.TryGetInt64(out long issueNumber) && issueNumber > 0 ? issueNumber : null;
            return new(TelemetryDeliveryOutcome.Sent,
                status is "created" or "aggregated" or "deduplicated" ? status : "accepted", IssueNumber: issue);
        }
        catch (JsonException) { return accepted; }
    }

    private async Task<Delivery> ReadRateLimitAsync(HttpResponseMessage response, int priorAttempts, CancellationToken bodyToken)
    {
        string status = "http-429";
        try
        {
            var body = await ReadBoundedBodyAsync(response.Content, allowOverflowProbe: false, bodyToken).ConfigureAwait(false);
            if (!body.IsEmpty)
            {
                using var json = JsonDocument.Parse(body, new JsonDocumentOptions { AllowDuplicateProperties = false });
                var root = json.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var code) &&
                    code.ValueKind == JsonValueKind.String && code.ValueEquals("global_auto_quota_reached"))
                    status = TelemetryOutbox.AutoQuotaRetry;
            }
        }
        catch (Exception error) when (error is JsonException or TimeoutException or OperationCanceledException || IsTransportError(error))
        {
            // The status and Retry-After remain authoritative if the response body is unavailable.
        }
        return Retry(status, priorAttempts, response.Headers);
    }

    internal static async Task<ReadOnlyMemory<byte>> ReadBoundedBodyAsync(HttpContent content, bool allowOverflowProbe, CancellationToken token)
    {
        long? advertisedLength = content.Headers.ContentLength;
        if (advertisedLength > ReceiptLimit) return default;
        using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[ReceiptLimit + (allowOverflowProbe ? 1 : 0)];
        int length = 0;
        while (length < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
            if (count == 0) break;
            length += count;
        }
        // Without a probe or a known exact length, a filled buffer may be only a prefix.
        return length > ReceiptLimit || !allowOverflowProbe && length == ReceiptLimit && advertisedLength != ReceiptLimit
            ? default : buffer.AsMemory(0, length);
    }

    private Delivery Retry(string status, int priorAttempts, HttpResponseHeaders? headers = null)
        => new(TelemetryDeliveryOutcome.Retry, status, NextRetryUtc: RetryTime(_clock.GetUtcNow(), priorAttempts, headers));

    internal static DateTimeOffset RetryTime(DateTimeOffset now, int priorAttempts, HttpResponseHeaders? headers = null)
    {
        var delay = priorAttempts switch
        {
            0 => TimeSpan.FromMinutes(1),
            1 => TimeSpan.FromMinutes(10),
            2 => TimeSpan.FromHours(1),
            _ => TimeSpan.FromDays(1)
        };
        var retryAt = AddDelay(now, delay);
        if (headers != null && ReadRetryAfter(headers, now) is { } serverRetryAt && serverRetryAt > retryAt)
            retryAt = serverRetryAt;
        return retryAt;
    }

    private static DateTimeOffset? ReadRetryAfter(HttpResponseHeaders headers, DateTimeOffset now)
    {
        var retry = headers.RetryAfter;
        if (retry?.Date is { } date) return date;
        if (retry?.Delta is { } delay) return AddDelay(now, delay);
        if (!headers.TryGetValues("Retry-After", out var values) || values.FirstOrDefault()?.Trim() is not { Length: > 0 } seconds ||
            !seconds.All(char.IsAsciiDigit)) return null;

        // An all-digit delay can be valid HTTP even if it exceeds the built-in header parser's range.
        ulong maximum = (ulong)((DateTimeOffset.MaxValue - now).Ticks / TimeSpan.TicksPerSecond);
        if (!ulong.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out ulong delta) || delta > maximum)
            return DateTimeOffset.MaxValue;
        return now + TimeSpan.FromTicks((long)delta * TimeSpan.TicksPerSecond);
    }

    private static DateTimeOffset AddDelay(DateTimeOffset now, TimeSpan delay) =>
        delay >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + delay;

    private static bool MaySend(Func<bool>? allowNextRequest)
    {
        try { return allowNextRequest?.Invoke() ?? true; }
        catch (Exception error) when (error is ArgumentException or FormatException || IsStorageError(error)) { return false; }
    }

    private static bool IsStorageError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException or JsonException;

    private static bool IsTransportError(Exception error) =>
        error is HttpRequestException or IOException or SocketException or AuthenticationException;

    private readonly record struct Delivery(TelemetryDeliveryOutcome Outcome, string Status,
        long? IssueNumber = null, DateTimeOffset? NextRetryUtc = null, bool MissingCapability = false);
}
