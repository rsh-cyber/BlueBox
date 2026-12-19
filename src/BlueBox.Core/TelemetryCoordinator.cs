namespace BlueBox.Core;

/// <summary>Optional collection entry points for scan and extraction hosts.</summary>
public sealed class TelemetryCoordinator : IAsyncDisposable
{
    private readonly UserSettingsStore _settings;
    private readonly TelemetryOutbox _outbox;
    private readonly Func<HttpMessageHandler>? _createHandler;
    private TelemetryRelayClient? _relay;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _gate = new();
    private Task? _background;
    private TaskCompletionSource<bool>? _startup;
    private bool _flushRequested;
    private bool _startupRequested;
    private bool _disposed;

    public TelemetryCoordinator(string portableRoot, string? settingsPath = null, HttpMessageHandler? handler = null)
        : this(portableRoot, settingsPath, handler, createHandler: null) { }

    public TelemetryCoordinator(string portableRoot, string? settingsPath, HttpMessageHandler? handler,
        Func<HttpMessageHandler>? createHandler)
    {
        _settings = new UserSettingsStore(settingsPath ?? UserSettingsStore.GetDefaultPath(portableRoot));
        _outbox = new TelemetryOutbox(portableRoot, settingsPath: settingsPath);
        _createHandler = createHandler;
        if (handler != null) _relay = new TelemetryRelayClient(_outbox, handler);
    }

    /// <summary>Runs a startup check once and reports whether it reached the relay.</summary>
    public Task<bool> ScheduleStartupFlush()
    {
        lock (_gate)
        {
            if (_disposed) return Task.FromResult(false);
            if (_startup != null) return _startup.Task;
            _startup = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _startupRequested = true;
            _background ??= Task.Run(SendPendingAsync);
            return _startup.Task;
        }
    }

    public bool TryCollectUnknownEngine(ScanResult scan, CancellationToken token = default)
        => TryCollect(settings => settings.TelemetryCollectUnknownEngines,
            () => scan.CanReportUnknownEngine ? TelemetrySanitizer.CreateUnknownEngine(scan, token: token, submissionMode: "auto") : null, token);

    public bool TryCollectExtractFailure(TelemetryExtractFailure failure, CancellationToken token = default)
        => TryCollect(settings => settings.TelemetryCollectExtractFailures,
            () => TelemetrySanitizer.CreateExtractFailure(failure, token: token), token);

    private bool TryCollect(Func<UserSettings, bool> categoryEnabled, Func<TelemetryEventEnvelope?> create, CancellationToken token)
    {
        lock (_gate)
            if (_disposed) return false;
        if (token.IsCancellationRequested) return false;
        try
        {
            var settings = _settings.Read();
            if (!settings.TelemetryEnabled || !categoryEnabled(settings)) return false;
            _ = TelemetryEndpoint.Resolve(settings.TelemetryEndpointUrl);
            var envelope = create();
            if (envelope == null || token.IsCancellationRequested) return false;
            settings = _settings.Read();
            if (!settings.TelemetryEnabled || !categoryEnabled(settings)) return false;
            _ = TelemetryEndpoint.Resolve(settings.TelemetryEndpointUrl);
            bool enqueued = _outbox.TryEnqueueAutomatic(envelope);

            lock (_gate)
            {
                if (!_disposed)
                {
                    _flushRequested = true;
                    _background ??= Task.Run(SendPendingAsync);
                }
            }
            return enqueued;
        }
        catch (Exception error) when (IsOptionalFailure(error))
        {
            return false;
        }
    }

    private async Task SendPendingAsync()
    {
        while (true)
        {
            bool startupOnly;
            TaskCompletionSource<bool>? startup;
            lock (_gate)
            {
                if (_disposed || !_flushRequested && !_startupRequested)
                {
                    if (_startupRequested) _startup?.TrySetResult(false);
                    _background = null;
                    return;
                }
                startupOnly = !_flushRequested;
                startup = _startupRequested ? _startup : null;
                _flushRequested = false;
                _startupRequested = false;
            }
            bool reachedRelay = false;
            try
            {
                var settings = _settings.Read();
                if (!settings.TelemetryEnabled || startupOnly && !_outbox.HasDueAutomaticEvents()) continue;
                var endpoint = TelemetryEndpoint.Resolve(settings.TelemetryEndpointUrl);
                if (_shutdown.IsCancellationRequested) continue;
                var relay = _relay ??= new TelemetryRelayClient(_outbox, _createHandler?.Invoke());
                bool AllowNextRequest()
                {
                    var current = _settings.Read();
                    return current.TelemetryEnabled && TelemetryEndpoint.Resolve(current.TelemetryEndpointUrl).Equals(endpoint);
                }
                if (startupOnly && !AllowNextRequest()) continue;
                var sending = startupOnly
                    ? relay.FlushStartupAsync(settings, _shutdown.Token, AllowNextRequest)
                    : relay.FlushAsync(settings, token: _shutdown.Token, allowNextRequest: AllowNextRequest);
                reachedRelay = true;
                await sending.ConfigureAwait(false);
            }
            catch (Exception error) when (IsOptionalFailure(error))
            {
                // A failed optional send must not interrupt the caller's scan or extraction.
            }
            finally { startup?.TrySetResult(reachedRelay); }
        }
    }

    private static bool IsOptionalFailure(Exception error)
        => error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or OperationCanceledException
            or System.Security.SecurityException;

    public Task WaitForIdleAsync()
    {
        lock (_gate) return _background ?? Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        Task pending;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            pending = _background ?? Task.CompletedTask;
        }
        try
        {
            await _shutdown.CancelAsync().ConfigureAwait(false);
            await pending.ConfigureAwait(false);
        }
        finally
        {
            _relay?.Dispose();
            _shutdown.Dispose();
        }
    }
}
