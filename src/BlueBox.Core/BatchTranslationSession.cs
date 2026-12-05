using System.Diagnostics;

namespace BlueBox.Core;

public enum BatchTranslationPolicy { SkipExisting, OverwriteExisting }
public enum BatchTranslationItemStatus { Completed, Skipped, Failed }

public sealed record BatchTranslationProgress(int Completed, int Skipped, int Failed, int Total, string LineId,
    string SourceScript, string? Translation, BatchTranslationItemStatus Status);

public sealed record BatchTranslationFailure(string LineId, string SourceScript, string OriginalExcerpt, string ErrorMessage);

public sealed class BatchTranslationSession : IDisposable
{
    private readonly IReadOnlyList<DialogueLine> scriptOrder;
    private readonly (DialogueLine Line, int ScriptIndex)[] items;
    private readonly ITextTranslator translator;
    private readonly Func<DialogueLine, string?> confirmedTranslation;
    private readonly Func<DialogueLine, string, Task> saveTranslation;
    private readonly IReadOnlyList<GlossaryEntry> glossary;
    private readonly BatchTranslationPolicy policy;
    private readonly int contextWindow;
    private readonly int parallelism;
    private readonly TimeSpan requestInterval;
    private readonly object stateLock = new();
    private readonly object progressLock = new();
    private readonly SortedDictionary<int, (DialogueLine Line, BatchTranslationFailure Failure)> failures = [];
    private CancellationTokenSource? runningCancellation;
    private Task? cancellationCallbacks;
    private TaskCompletionSource? resumeSignal;
    private bool started;
    private bool finished;
    private bool cancelled;
    private bool disposed;
    private int completed;
    private int skipped;
    private long? lastRequest;

    public BatchTranslationSession(IReadOnlyList<DialogueLine> scriptOrder, IReadOnlyList<DialogueLine> workItems,
        TranslationSettings settings, ITextTranslator translator, Func<DialogueLine, string?> confirmedTranslation,
        Func<DialogueLine, string, Task> saveTranslation, IReadOnlyList<GlossaryEntry>? glossary = null,
        BatchTranslationPolicy policy = BatchTranslationPolicy.SkipExisting)
    {
        this.scriptOrder = scriptOrder;
        this.translator = translator;
        this.confirmedTranslation = confirmedTranslation;
        this.saveTranslation = saveTranslation;
        this.glossary = (glossary ?? settings.GlobalGlossary).ToArray();
        this.policy = policy;
        contextWindow = TextTranslationEngine.IsMachineTranslation(settings.PresetId) ? 0 : Math.Clamp(settings.ContextWindow, 0, 10);
        parallelism = contextWindow > 0 ? 1 : Math.Clamp(settings.MaxConcurrency, 1, 4);
        requestInterval = TimeSpan.FromMilliseconds(Math.Clamp(settings.RequestIntervalMs, 0, 10000));
        items = BindWorkItems(scriptOrder, workItems, contextWindow > 0);
    }

    public bool IsPaused
    {
        get { lock (stateLock) return resumeSignal != null; }
    }

    public bool IsCancelled
    {
        get { lock (stateLock) return cancelled || runningCancellation?.IsCancellationRequested == true; }
    }

    public IReadOnlyList<BatchTranslationFailure> Failures
    {
        get { lock (progressLock) return failures.Values.Select(item => item.Failure).ToArray(); }
    }

    public IReadOnlyList<DialogueLine> FailedItems
    {
        get { lock (progressLock) return failures.Values.Select(item => item.Line).ToArray(); }
    }

    public void Pause()
    {
        lock (stateLock)
        {
            if (!disposed && !finished && !cancelled && runningCancellation?.IsCancellationRequested != true)
                resumeSignal ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Resume()
    {
        lock (stateLock) ReleasePause();
    }

    public void Cancel()
    {
        lock (stateLock) CancelRunning();
    }

    public void Dispose()
    {
        lock (stateLock)
        {
            if (disposed) return;
            disposed = true;
            CancelRunning();
        }
    }

    public async Task RunAsync(Action<BatchTranslationProgress>? onProgress = null, Action<DialogueLine, string>? onDelta = null,
        CancellationToken cancellationToken = default, Action<DialogueLine>? onStarted = null)
    {
        CancellationTokenSource source;
        lock (stateLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (started) throw new InvalidOperationException("此批量翻译会话已启动。");
            started = true;
            if (cancelled || cancellationToken.IsCancellationRequested)
            {
                cancelled = finished = true;
                ReleasePause();
                return;
            }
            source = runningCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        }

        using (source)
        using (var requestTurn = new SemaphoreSlim(1))
        {
            try
            {
                var options = new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = source.Token };
                await Parallel.ForEachAsync(Enumerable.Range(0, items.Length), options, async (index, token) =>
                {
                    var (line, scriptIndex) = items[index];
                    await WaitUntilResumedAsync(token).ConfigureAwait(false);
                    var (status, translation, error) = await TranslateLineAsync(line, scriptIndex, requestTurn, onStarted, onDelta, token)
                        .ConfigureAwait(false);
                    Report(index, line, status, translation, error, onProgress);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested)
            {
                // Completed writes have been awaited by their workers.
            }
            finally
            {
                Task? callbacks;
                lock (stateLock)
                {
                    cancelled |= source.IsCancellationRequested;
                    finished = true;
                    ReleasePause();
                    runningCancellation = null;
                    callbacks = cancellationCallbacks;
                }
                if (callbacks != null)
                {
                    try { await callbacks.ConfigureAwait(false); }
                    catch (AggregateException) { /* A provider callback cannot undo a completed write. */ }
                }
            }
        }
    }

    private async Task<(BatchTranslationItemStatus Status, string? Translation, string? Error)> TranslateLineAsync(DialogueLine line,
        int scriptIndex, SemaphoreSlim requestTurn, Action<DialogueLine>? onStarted, Action<DialogueLine, string>? onDelta,
        CancellationToken token)
    {
        string translation;
        try
        {
            if (policy == BatchTranslationPolicy.SkipExisting && confirmedTranslation(line) is { } existing &&
                !string.IsNullOrWhiteSpace(existing))
            {
                return (BatchTranslationItemStatus.Skipped, existing, null);
            }
            var context = TextTranslationEngine.CollectContextAt(scriptOrder, scriptIndex, contextWindow, confirmedTranslation);
            var request = new TranslationRequest(line.Original, line.Speaker, context, glossary);
            translation = await StartRequestAsync(line, request, requestTurn, onStarted, onDelta, token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(translation))
                throw new TranslationProviderException("翻译接口未返回可用的译文。");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            return (BatchTranslationItemStatus.Failed, null,
                error is TranslationProviderException ? error.Message : "当前句翻译失败，请检查模型和接口状态。");
        }

        try
        {
            // A returned translation has crossed the completion boundary. Persist it even if stop is now requested.
            await saveTranslation(line, translation).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return (BatchTranslationItemStatus.Failed, null, "当前句译文保存失败，请检查项目写入权限。");
        }
        return (BatchTranslationItemStatus.Completed, translation, null);
    }

    private async Task<string> StartRequestAsync(DialogueLine line, TranslationRequest request, SemaphoreSlim requestTurn,
        Action<DialogueLine>? onStarted, Action<DialogueLine, string>? onDelta, CancellationToken token)
    {
        await requestTurn.WaitAsync(token).ConfigureAwait(false);
        Task<string> inFlight;
        try
        {
            while (true)
            {
                await WaitUntilResumedAsync(token).ConfigureAwait(false);
                if (lastRequest is { } previous)
                {
                    var remaining = requestInterval - Stopwatch.GetElapsedTime(previous);
                    if (remaining > TimeSpan.Zero)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), token).ConfigureAwait(false);
                        continue;
                    }
                }
                lock (stateLock)
                {
                    token.ThrowIfCancellationRequested();
                    if (resumeSignal != null) continue;
                }

                onStarted?.Invoke(line);
                token.ThrowIfCancellationRequested();
                Action<string>? delta = onDelta == null ? null : part =>
                {
                    if (!token.IsCancellationRequested) onDelta(line, part);
                };
                try { inFlight = translator.TranslateAsync(request, delta, token); }
                finally { lastRequest = Stopwatch.GetTimestamp(); }
                break;
            }
        }
        finally
        {
            requestTurn.Release();
        }
        return await inFlight.ConfigureAwait(false);
    }

    private async Task WaitUntilResumedAsync(CancellationToken token)
    {
        while (true)
        {
            Task? wait;
            lock (stateLock)
            {
                token.ThrowIfCancellationRequested();
                wait = resumeSignal?.Task;
            }
            if (wait == null) return;
            await wait.WaitAsync(token).ConfigureAwait(false);
        }
    }

    private void CancelRunning()
    {
        if (cancelled || finished) return;
        cancelled = true;
        ReleasePause();
        cancellationCallbacks = runningCancellation?.CancelAsync();
    }

    private void ReleasePause()
    {
        resumeSignal?.TrySetResult();
        resumeSignal = null;
    }

    private void Report(int index, DialogueLine line, BatchTranslationItemStatus status, string? translation, string? error,
        Action<BatchTranslationProgress>? onProgress)
    {
        lock (progressLock)
        {
            switch (status)
            {
                case BatchTranslationItemStatus.Completed:
                    completed++;
                    break;
                case BatchTranslationItemStatus.Skipped:
                    skipped++;
                    break;
                case BatchTranslationItemStatus.Failed:
                    failures.Add(index, (line, new(line.Id, line.SourceScript, Excerpt(line), error!)));
                    break;
            }
            onProgress?.Invoke(new(completed, skipped, failures.Count, items.Length, line.Id, line.SourceScript, translation, status));
        }
    }

    private static string Excerpt(DialogueLine line)
    {
        const int maximum = 120;
        var text = line.Excerpt.Trim();
        if (text.Length <= maximum) return text;
        var cut = char.IsHighSurrogate(text[maximum - 1]) ? maximum - 1 : maximum;
        return text[..cut] + "…";
    }

    private static (DialogueLine Line, int ScriptIndex)[] BindWorkItems(IReadOnlyList<DialogueLine> scriptOrder,
        IReadOnlyList<DialogueLine> workItems, bool withContext)
    {
        if (!withContext) return workItems.Select(line => (line, -1)).ToArray();
        var byReference = new Dictionary<DialogueLine, int>(ReferenceEqualityComparer.Instance);
        var byIdentity = new Dictionary<(string Id, string Script), int>();
        for (var index = 0; index < scriptOrder.Count; index++)
        {
            var line = scriptOrder[index];
            byReference.TryAdd(line, index);
            if (!string.IsNullOrEmpty(line.Id)) byIdentity.TryAdd((line.Id, line.SourceScript), index);
        }
        return workItems.Select(line => (line,
            byReference.GetValueOrDefault(line, byIdentity.GetValueOrDefault((line.Id, line.SourceScript), -1)))).ToArray();
    }
}
