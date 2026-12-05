using System.Diagnostics;
using System.Net;

namespace BlueBox.Core;

internal sealed class TranslationHttpRetry : IDisposable
{
    private const int MaxRetries = 2;
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(30);
    private readonly TimeSpan budget;
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly CancellationTokenSource timeout;
    private readonly int backoffMilliseconds;
    private readonly Func<TimeSpan, CancellationToken, Task> wait;

    internal TranslationHttpRetry(int timeoutSeconds, CancellationToken cancellationToken, int backoffMilliseconds = 300,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        budget = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 600));
        this.backoffMilliseconds = backoffMilliseconds;
        wait = delayAsync ?? Task.Delay;
        timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(budget);
    }

    internal CancellationToken Token => timeout.Token;
    internal bool IsCancellationRequested => timeout.IsCancellationRequested;
    internal static bool CanRetry(int attempt) => attempt < MaxRetries;

    // A missing response means this attempt backed off. Response bodies always belong to the caller.
    internal async Task<HttpResponseMessage?> SendAttemptAsync(HttpClient client, HttpRequestMessage request, int attempt,
        bool retryRateLimitWithoutHeader = true)
    {
        RemainingOrCancel();
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Token).ConfigureAwait(false);
        }
        catch (HttpRequestException error) when (CanRetry(attempt) && IsTransient(error, retryRateLimitWithoutHeader))
        {
            await WaitAsync(Backoff(attempt)).ConfigureAwait(false);
            return null;
        }

        var retryAfter = response.Headers.RetryAfter;
        if (!CanRetry(attempt) || !CanRetryStatus(response.StatusCode, retryRateLimitWithoutHeader || retryAfter != null))
            return response;

        TimeSpan delay = Backoff(attempt);
        var requested = retryAfter?.Delta ?? retryAfter?.Date - DateTimeOffset.UtcNow;
        if (requested is TimeSpan next && next > delay)
            delay = next <= MaxRetryAfter ? next : MaxRetryAfter;
        response.Dispose();
        await WaitAsync(delay).ConfigureAwait(false);
        return null;
    }

    internal async Task WaitAsync(TimeSpan delay)
    {
        TimeSpan remaining = RemainingOrCancel();
        await wait(delay < remaining ? delay : remaining, Token).ConfigureAwait(false);
        RemainingOrCancel();
    }

    private TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds(backoffMilliseconds * (attempt + 1));

    private TimeSpan RemainingOrCancel()
    {
        TimeSpan remaining = budget - Stopwatch.GetElapsedTime(started);
        if (remaining <= TimeSpan.Zero) timeout.Cancel();
        Token.ThrowIfCancellationRequested();
        return remaining;
    }

    private static bool IsTransient(HttpRequestException error, bool retryRateLimitWithoutHeader) =>
        error.StatusCode is HttpStatusCode status
            ? CanRetryStatus(status, retryRateLimitWithoutHeader)
            : error.HttpRequestError is HttpRequestError.Unknown or HttpRequestError.NameResolutionError
                or HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded;

    private static bool CanRetryStatus(HttpStatusCode status, bool retryRateLimit) =>
        status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout ||
        (status == HttpStatusCode.TooManyRequests && retryRateLimit);

    public void Dispose() => timeout.Dispose();
}
