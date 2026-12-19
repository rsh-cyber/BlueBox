using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record TelemetryPendingEvent(string EventId, string Kind, DateTimeOffset CreatedUtc, string FingerprintHash,
    int Attempts, DateTimeOffset? NextRetryUtc, string? LastError, int SizeBytes)
{
    [JsonIgnore] public bool IsSending { get; init; }
    [JsonIgnore] public string? ToolName { get; init; }
    [JsonIgnore] public int? ToolRevision { get; init; }
    public string? SubmissionMode { get; init; }
}

public sealed record TelemetryOutboxSummary(int PendingCount, long SentCount, long DroppedCount, DateTimeOffset? LastSentUtc,
    DateTimeOffset? LastAttemptUtc, string? LastResult, long? LastIssueNumber, bool HasCustomEndpoint);

public sealed record TelemetrySentEvent(DateTimeOffset SentUtc, string Status, long? IssueNumber);

internal enum TelemetryDeliveryOutcome { Sent, Dropped, Retry }
internal enum TelemetryDeliveryMode { Targeted, AutomaticBatch, ExplicitBatch, StartupAutomatic }

internal sealed record TelemetryDeliveryLease(string EventId, string Token, int Attempts, byte[] Json, byte[] RequestJson,
    bool IsAutomatic, bool IsCommunityTool, bool IsRecipe = false);

public sealed partial class TelemetryOutbox
{
    private const int MaxPending = 100;
    private const int MaxAutomaticPerHour = 2;
    private const int MaxAutomaticPerDay = 5;
    internal const string AutoQuotaRetry = "auto-quota";
    private const string RecipeKind = "local-engine-recipe";
    private const string UnknownEngineKind = "unknown-engine";
    private const string FileTimestampFormat = "yyyyMMddHHmmssfff";
    private const int FileTimestampLength = 17;
    private static readonly TimeSpan EventLifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan DeduplicationWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan AutomaticHour = TimeSpan.FromHours(1);
    private static readonly TimeSpan AutomaticDay = TimeSpan.FromDays(1);
    private readonly string portableRoot;
    private readonly string telemetryRoot;
    private readonly string queueRoot;
    private readonly string statePath;
    private readonly string settingsPath;
    private readonly TimeProvider clock;
    private readonly TelemetryOutbox? toolQueue;
    private TelemetryOutbox? ExistingTools => toolQueue != null && Directory.Exists(toolQueue.telemetryRoot) ? toolQueue : null;

    public TelemetryOutbox(string portableRoot, TimeProvider? clock = null, string? settingsPath = null)
        : this(portableRoot, clock, settingsPath, tools: false) { }

    private TelemetryOutbox(string portableRoot, TimeProvider? clock, string? settingsPath, bool tools)
    {
        this.portableRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(portableRoot));
        this.clock = clock ?? TimeProvider.System;
        // Older clients remove unrecognized events and their receipts when opening the normal
        // queue. Keep approved scripts physically separate across upgrades and rollbacks.
        telemetryRoot = Path.Combine(this.portableRoot, "Data", tools ? "community-tool-posts" : "telemetry");
        queueRoot = Path.Combine(telemetryRoot, "outbox");
        statePath = Path.Combine(telemetryRoot, "state.json");
        this.settingsPath = settingsPath == null ? UserSettingsStore.GetDefaultPath(this.portableRoot) : Path.GetFullPath(settingsPath);
        if (!tools) toolQueue = new(this.portableRoot, this.clock, this.settingsPath, tools: true);
    }

    public bool Enqueue(TelemetryEventEnvelope envelope) => Enqueue(envelope, isManual: false);

    internal bool TryEnqueueAutomatic(TelemetryEventEnvelope envelope) =>
        Enqueue(envelope, isManual: false, enforceAutomaticQuota: true);

    public bool EnqueueRecipe(TelemetryEventEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Kind != RecipeKind)
            throw new ArgumentException("Expected a local engine recipe.", nameof(envelope));
        return Enqueue(envelope);
    }

    public bool EnqueueManual(TelemetryEventEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Kind != UnknownEngineKind)
            throw new ArgumentException("Expected an unknown engine report.", nameof(envelope));
        return Enqueue(envelope, isManual: true);
    }

    internal bool EnqueueReviewedTool(TelemetryEventEnvelope envelope)
    {
        if (envelope.Kind != CommunityToolSubmission.Kind || envelope.SubmissionMode != "manual")
            throw new ArgumentException("需要已确认的本机工具投稿。", nameof(envelope));
        return toolQueue!.Enqueue(envelope, isManual: true);
    }

    private bool Enqueue(TelemetryEventEnvelope envelope, bool isManual, bool enforceAutomaticQuota = false)
    {
        byte[] json = TelemetrySanitizer.ValidateAndSerialize(envelope);
        // The persisted receipt format signs the whole envelope, including its kind. Keep the
        // original state field so earlier clients can still read unrelated delivery records.
        bool tool = envelope.Kind == CommunityToolSubmission.Kind;
        if (tool != (toolQueue == null) || (tool && !isManual))
            throw new InvalidDataException("工具投稿只能在预览确认后入队。");
        string? recipeReceipt = tool ? TelemetryRecipeReceipt.Create(json)
            : envelope.Kind == RecipeKind ? envelope.LocalRecipeReceipt : null;
        if ((tool || envelope.Kind == RecipeKind) && !TelemetryRecipeReceipt.Matches(recipeReceipt, json))
            throw new InvalidDataException("The queued recipe requires a verified local receipt.");
        using var gate = Enter();
        var now = clock.GetUtcNow();
        if (now - EventTime(envelope) >= EventLifetime) return false;
        var queue = OpenQueue(now);
        if (queue.Files.Any(file => file.EventId == envelope.EventId) || queue.State.Events.ContainsKey(envelope.EventId) ||
            queue.State.SentEvents.ContainsKey(envelope.EventId))
            return false;
        bool automatic = IsAutomatic(envelope, isManual);
        bool reserveAutomatic = automatic && enforceAutomaticQuota;
        if (reserveAutomatic && (queue.State.AutoEnqueuedUtc.Count >= MaxAutomaticPerDay ||
            queue.State.AutoEnqueuedUtc.Count(time => now - time < AutomaticHour) >= MaxAutomaticPerHour))
            return false;
        if (automatic)
        {
            string fingerprint = DeduplicationKey(envelope);
            if (queue.State.SentEvents.Values.Any(receipt => receipt.DeduplicationKey == fingerprint) ||
                queue.Files.Any(file => now - file.EnqueuedUtc < DeduplicationWindow &&
                    ReadEntry(queue.State, file, now) is { IsAutomatic: true } entry &&
                    DeduplicationKey(entry.Envelope) == fingerprint))
                return false;
        }

        // Preserve FIFO order even when many producers enqueue in the same clock tick.
        if (queue.BlockedCount >= MaxPending) return false;
        var stamp = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMillisecond, TimeSpan.Zero);
        if (queue.Files.LastOrDefault() is { } last && last.EnqueuedUtc >= stamp)
            stamp = last.EnqueuedUtc.AddMilliseconds(1);
        string name = stamp.ToString(FileTimestampFormat, CultureInfo.InvariantCulture) + "_" + envelope.EventId + ".json";
        using var writes = SafeFiles.ProtectProjectWrites(portableRoot);
        while (queue.Files.Count + queue.BlockedCount >= MaxPending)
        {
            if (tool) return false;
            int index = queue.Files.FindIndex(file => !HasActiveLease(queue.State, file, now));
            if (index < 0) return false;
            RemoveFile(queue.State, queue.Files[index]);
            queue.Files.RemoveAt(index);
        }
        if (recipeReceipt != null || isManual)
        {
            // Recovery prunes the metadata if the queue file never becomes visible.
            queue.State.Events[envelope.EventId] = new() { FileName = name, RecipeReceipt = recipeReceipt, IsManual = isManual };
            queue.State.Dirty = true;
        }
        string destination = AgentPaths.Output(Path.Combine(queueRoot, name), directory: false);
        if (reserveAutomatic)
        {
            // Reserve under the queue gate before the payload becomes visible.
            queue.State.AutoEnqueuedUtc.Add(now.ToUniversalTime());
            queue.State.Dirty = true;
        }
        SaveStateChanges(queue.State);
        try
        {
            SafeFiles.WriteReplacement(destination, stream =>
            {
                stream.Write(json);
                FlushReplacement(stream);
            });
        }
        catch when (reserveAutomatic && !File.Exists(destination))
        {
            queue.State.AutoEnqueuedUtc.RemoveAt(queue.State.AutoEnqueuedUtc.Count - 1);
            SaveState(queue.State);
            throw;
        }
        return true;
    }

    public TelemetryOutboxSummary GetSummary()
    {
        string? endpoint = new UserSettingsStore(AgentPaths.Output(settingsPath, directory: false)).Read().TelemetryEndpointUrl;
        using var gate = Enter();
        var now = clock.GetUtcNow();
        var queue = OpenQueue(now);
        var summary = new TelemetryOutboxSummary(queue.Files.Count(file => ReadEntry(queue.State, file, now) != null), queue.State.SentCount, queue.State.DroppedCount,
            queue.State.LastSentUtc, queue.State.LastAttemptUtc, queue.State.LastResult, queue.State.LastIssueNumber,
            !string.IsNullOrWhiteSpace(endpoint));
        if (ExistingTools?.GetSummary() is not { } other) return summary;
        bool latest = other.LastAttemptUtc > (summary.LastAttemptUtc ?? DateTimeOffset.MinValue);
        return summary with
        {
            PendingCount = summary.PendingCount + other.PendingCount,
            SentCount = summary.SentCount + Math.Min(other.SentCount, long.MaxValue - summary.SentCount),
            DroppedCount = summary.DroppedCount + Math.Min(other.DroppedCount, long.MaxValue - summary.DroppedCount),
            LastSentUtc = other.LastSentUtc > (summary.LastSentUtc ?? DateTimeOffset.MinValue) ? other.LastSentUtc : summary.LastSentUtc,
            LastAttemptUtc = latest ? other.LastAttemptUtc : summary.LastAttemptUtc,
            LastResult = latest ? other.LastResult : summary.LastResult,
            LastIssueNumber = latest ? null : summary.LastIssueNumber
        };
    }

    public TelemetrySentEvent? GetSentReceipt(string eventId)
    {
        if (!IsLowerHex(eventId, 32)) return null;
        using var gate = Enter();
        var receipt = OpenQueue(clock.GetUtcNow()).State.SentEvents.GetValueOrDefault(eventId);
        return receipt == null ? ExistingTools?.GetSentReceipt(eventId) : new(receipt.SentUtc, receipt.Status, receipt.IssueNumber);
    }

    public IReadOnlyList<TelemetryPendingEvent> ListPending()
    {
        using var gate = Enter();
        var now = clock.GetUtcNow();
        var queue = OpenQueue(now);
        var pending = new List<TelemetryPendingEvent>(queue.Files.Count);
        foreach (var file in queue.Files)
        {
            if (ReadEntry(queue.State, file, now) is not { } entry) continue;
            var delivery = queue.State.Events.GetValueOrDefault(file.EventId);
            pending.Add(new(file.EventId, entry.Envelope.Kind, EventTime(entry.Envelope), entry.Envelope.FingerprintHash,
                delivery?.Attempts ?? 0, delivery?.NextRetryUtc, delivery?.LastError, entry.Json.Length)
            {
                IsSending = HasActiveLease(queue.State, file, now),
                ToolName = entry.Envelope.Kind == CommunityToolSubmission.Kind ? entry.Envelope.Payload.GetProperty("name").GetString() : null,
                ToolRevision = entry.Envelope.Kind == CommunityToolSubmission.Kind ? entry.Envelope.Payload.GetProperty("revision").GetInt32() : null,
                SubmissionMode = entry.Envelope.SubmissionMode ?? (entry.Envelope.Kind == RecipeKind || delivery?.IsManual == true ? "manual" : "auto")
            });
        }
        if (ExistingTools is { } tools) pending.AddRange(tools.ListPending());
        return pending;
    }

    public string? ReadPendingJson(string eventId)
    {
        if (!IsLowerHex(eventId, 32)) return null;
        using var gate = Enter();
        var now = clock.GetUtcNow();
        var queue = OpenQueue(now);
        var file = queue.Files.Find(file => file.EventId == eventId);
        return file != null && ReadEntry(queue.State, file, now) is { } entry ? Encoding.UTF8.GetString(entry.Json)
            : ExistingTools?.ReadPendingJson(eventId);
    }

    public bool DeletePending(string eventId) => DeletePending(eventId, preserveInFlight: false);

    public bool DeletePending(string eventId, bool preserveInFlight)
    {
        if (!IsLowerHex(eventId, 32)) return false;
        using var gate = Enter();
        var now = clock.GetUtcNow();
        var queue = OpenQueue(now);
        var file = queue.Files.Find(file => file.EventId == eventId);
        if (file == null) return ExistingTools?.DeletePending(eventId, preserveInFlight) == true;
        if (preserveInFlight && HasActiveLease(queue.State, file, now)) return false;
        RemoveFile(queue.State, file);
        SaveStateChanges(queue.State);
        return true;
    }

    public int ClearPending() => ClearPending(preserveInFlight: false);

    public int ClearPending(bool preserveInFlight)
    {
        using var gate = Enter();
        var now = clock.GetUtcNow();
        var queue = OpenQueue(now);
        int removed = 0;
        foreach (var file in queue.Files)
        {
            if (preserveInFlight && HasActiveLease(queue.State, file, now)) continue;
            RemoveFile(queue.State, file);
            removed++;
        }
        SaveStateChanges(queue.State);
        return removed + (ExistingTools?.ClearPending(preserveInFlight) ?? 0);
    }

    public int ExportPendingBundle(string destinationPath)
    {
        string destination = AgentPaths.Output(destinationPath, directory: false);
        AgentPaths.KeepDisjoint(telemetryRoot, destination);
        if (toolQueue != null) AgentPaths.KeepDisjoint(toolQueue.telemetryRoot, destination);
        AgentPaths.KeepDisjoint(settingsPath, destination);
        if (File.Exists(destination)) throw new IOException("The telemetry export destination already exists.");

        var entries = new List<QueueEntry>();
        DateTimeOffset now;
        using (Enter())
        {
            now = clock.GetUtcNow();
            var queue = OpenQueue(now);
            foreach (var file in queue.Files)
                if (ReadEntry(queue.State, file, now) is { } entry && entry.Envelope.Kind != CommunityToolSubmission.Kind)
                    entries.Add(entry);
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new() { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", 1);
            writer.WriteString("exportedUtc", now.UtcDateTime);
            writer.WriteStartArray("events");
            foreach (var entry in entries)
            {
                using var document = JsonDocument.Parse(entry.Json);
                document.RootElement.WriteTo(writer);
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        using var writes = SafeFiles.ProtectProjectWrites(Path.GetPathRoot(destination)!);
        SafeFiles.WriteNew(AgentPaths.Output(destination, directory: false), buffer.ToArray());
        return entries.Count;
    }

    internal string[] GetDueEventIds(TelemetryDeliveryMode mode = TelemetryDeliveryMode.Targeted, bool includeAutoQuotaDeferred = false)
    {
        using var gate = Enter();
        var now = clock.GetUtcNow();
        var queue = OpenQueue(now);
        return queue.Files.Where(file => IsDue(queue.State.Events.GetValueOrDefault(file.EventId), now, mode, includeAutoQuotaDeferred) &&
            ReadDeliverableEntry(queue.State, file, now, mode) != null).Select(file => file.EventId).ToArray();
    }

    internal bool HasDueAutomaticEvents()
    {
        // Startup can inspect an existing queue without repairing or initializing it.
        if (!Directory.Exists(queueRoot)) return false;
        using var gate = Enter();
        AgentPaths.Output(queueRoot, directory: true);
        if (!Directory.Exists(queueRoot)) return false;
        var now = clock.GetUtcNow();
        OutboxState? state = null;
        foreach (string path in Directory.EnumerateFiles(queueRoot, "*.json", RegularFiles))
        {
            if (!TryParseQueueName(Path.GetFileName(path), out var file) || now - file.EnqueuedUtc >= EventLifetime) continue;
            state ??= ReadState();
            var delivery = state.Events.GetValueOrDefault(file.EventId);
            if (delivery?.FileName != file.Name) delivery = null;
            if (delivery?.Terminal != true && IsDue(delivery, now, TelemetryDeliveryMode.StartupAutomatic) &&
                ReadDeliverableEntry(state, file, now, TelemetryDeliveryMode.StartupAutomatic, discardInvalid: false) != null)
                return true;
        }
        return false;
    }

    internal DateTimeOffset? GetRelayRetryUtc(string endpointKey)
    {
        endpointKey = EndpointKey(endpointKey);
        using var gate = Enter();
        var now = clock.GetUtcNow();
        return OpenQueue(now).State.RelayRetries.TryGetValue(endpointKey, out var resume) ? resume : null;
    }

    internal TelemetryDeliveryLease? TryLease(string eventId, string? endpointKey = null) =>
        TryLease(eventId, endpointKey, out _);

    internal TelemetryDeliveryLease? TryLease(string eventId, string? endpointKey, out DateTimeOffset? nextRetryUtc,
        TelemetryDeliveryMode mode = TelemetryDeliveryMode.Targeted) =>
        TryLease(eventId, endpointKey, out nextRetryUtc, out _, mode);

    internal TelemetryDeliveryLease? TryLease(string eventId, string? endpointKey, out DateTimeOffset? nextRetryUtc,
        out bool autoQuotaDeferred, TelemetryDeliveryMode mode)
    {
        nextRetryUtc = null;
        autoQuotaDeferred = false;
        if (!IsLowerHex(eventId, 32)) return null;
        if (endpointKey != null) endpointKey = EndpointKey(endpointKey);
        using var gate = Enter();
        var now = clock.GetUtcNow();
        var queue = OpenQueue(now);
        if (endpointKey != null && queue.State.RelayRetries.TryGetValue(endpointKey, out var relayRetry))
        {
            nextRetryUtc = relayRetry;
            return null;
        }
        var file = queue.Files.Find(file => file.EventId == eventId);
        var delivery = queue.State.Events.GetValueOrDefault(eventId);
        if (file == null)
            return mode == TelemetryDeliveryMode.Targeted && ExistingTools is { } tools
                ? tools.TryLease(eventId, endpointKey, out nextRetryUtc, out autoQuotaDeferred, mode) : null;
        if (!IsDue(delivery, now, mode, includeAutoQuotaDeferred: true))
        {
            if (delivery?.NextRetryUtc is { } retryUtc && retryUtc > now) nextRetryUtc = retryUtc;
            return null;
        }
        if (ReadDeliverableEntry(queue.State, file, now, mode) is not { } entry) return null;
        if (entry.IsAutomatic)
        {
            if (delivery is { LastError: AutoQuotaRetry, NextRetryUtc: { } eventRetry } && eventRetry > now)
                nextRetryUtc = eventRetry;
            if (endpointKey != null && queue.State.AutoRelayRetries.TryGetValue(endpointKey, out var autoRetry) &&
                (nextRetryUtc == null || autoRetry > nextRetryUtc))
                nextRetryUtc = autoRetry;
            if (nextRetryUtc != null)
            {
                autoQuotaDeferred = true;
                return null;
            }
        }

        // A legacy one-off confirmation may be recorded only in the delivery state.
        byte[] requestJson = delivery is { IsManual: true } && delivery.FileName == file.Name &&
            entry.Envelope.Kind == UnknownEngineKind && entry.Envelope.SubmissionMode != "manual"
            ? TelemetrySanitizer.ValidateAndSerialize(entry.Envelope with { SubmissionMode = "manual" })
            : entry.Json;
        delivery ??= new() { FileName = file.Name };
        delivery.LeaseToken = Guid.NewGuid().ToString("N");
        delivery.LeaseUntilUtc = now + LeaseDuration;
        queue.State.Events[eventId] = delivery;
        SaveState(queue.State);
        return new(eventId, delivery.LeaseToken, delivery.Attempts, entry.Json, requestJson, entry.IsAutomatic,
            entry.Envelope.Kind == CommunityToolSubmission.Kind, entry.Envelope.Kind == RecipeKind);
    }

    internal bool Complete(TelemetryDeliveryLease lease, TelemetryDeliveryOutcome outcome, string result,
        long? issueNumber = null, DateTimeOffset? nextRetryUtc = null, string? rateLimitedEndpoint = null,
        TelemetryDeliveryMode mode = TelemetryDeliveryMode.Targeted)
    {
        if (lease.IsCommunityTool && toolQueue != null)
            return toolQueue.Complete(lease, outcome, result, issueNumber, nextRetryUtc, rateLimitedEndpoint, mode);
        if (!IsDeliveryResult(outcome, result) || (outcome == TelemetryDeliveryOutcome.Retry) != nextRetryUtc.HasValue ||
            (issueNumber.HasValue && (outcome != TelemetryDeliveryOutcome.Sent || issueNumber <= 0)) ||
            (rateLimitedEndpoint != null && result is not ("http-429" or AutoQuotaRetry)))
            throw new ArgumentException("Invalid telemetry delivery result.", nameof(result));
        if (rateLimitedEndpoint != null) rateLimitedEndpoint = EndpointKey(rateLimitedEndpoint);

        using var gate = Enter();
        var now = clock.GetUtcNow();
        var queue = OpenQueue(now);
        var retries = result == AutoQuotaRetry ? queue.State.AutoRelayRetries : queue.State.RelayRetries;
        if (rateLimitedEndpoint != null && nextRetryUtc is { } retryUtc && retryUtc > now &&
            (!retries.TryGetValue(rateLimitedEndpoint, out var previous) || retryUtc > previous))
        {
            // The origin's pause applies even if another process cleared this event during delivery.
            retries[rateLimitedEndpoint] = retryUtc.ToUniversalTime();
            queue.State.Dirty = true;
        }

        var delivery = queue.State.Events.GetValueOrDefault(lease.EventId);
        var file = queue.Files.Find(file => file.EventId == lease.EventId);
        if (delivery == null || delivery.LeaseToken != lease.Token || delivery.LeaseUntilUtc <= now ||
            file == null || ReadEntry(queue.State, file, now) is not { } entry || !entry.Json.AsSpan().SequenceEqual(lease.Json))
        {
            SaveStateChanges(queue.State);
            return false;
        }

        delivery.Attempts = delivery.Attempts == int.MaxValue ? int.MaxValue : delivery.Attempts + 1;
        delivery.LeaseToken = null;
        delivery.LeaseUntilUtc = null;
        delivery.NextRetryUtc = nextRetryUtc?.ToUniversalTime();
        delivery.LastError = outcome == TelemetryDeliveryOutcome.Retry ? result : null;
        delivery.Terminal = outcome != TelemetryDeliveryOutcome.Retry;
        bool quietRateLimit = result == AutoQuotaRetry ||
            result == "http-429" && mode is (TelemetryDeliveryMode.AutomaticBatch or TelemetryDeliveryMode.StartupAutomatic);
        if (!quietRateLimit)
        {
            queue.State.LastAttemptUtc = now;
            queue.State.LastResult = result;
            queue.State.LastIssueNumber = issueNumber;
        }
        if (outcome == TelemetryDeliveryOutcome.Sent)
        {
            if (queue.State.SentCount < long.MaxValue) queue.State.SentCount++;
            queue.State.LastSentUtc = now;
            queue.State.SentEvents[lease.EventId] = new(now, result, issueNumber,
                entry.IsAutomatic ? DeduplicationKey(entry.Envelope) : null);
        }
        if (outcome == TelemetryDeliveryOutcome.Dropped && queue.State.DroppedCount < long.MaxValue)
            queue.State.DroppedCount++;
        // The durable terminal receipt suppresses the event even if unlinking fails or is interrupted.
        SaveState(queue.State);
        if (delivery.Terminal) _ = TryRemoveFile(file);
        return true;
    }

    internal bool Release(TelemetryDeliveryLease lease)
    {
        if (lease.IsCommunityTool && toolQueue != null) return toolQueue.Release(lease);
        using var gate = Enter();
        var queue = OpenQueue(clock.GetUtcNow());
        var delivery = queue.State.Events.GetValueOrDefault(lease.EventId);
        if (delivery == null || delivery.LeaseToken != lease.Token) return false;
        delivery.LeaseToken = null;
        delivery.LeaseUntilUtc = null;
        if (delivery.Attempts == 0 && delivery.RecipeReceipt == null && !delivery.IsManual)
            queue.State.Events.Remove(lease.EventId);
        SaveState(queue.State);
        return true;
    }

    private IDisposable Enter()
    {
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { return ProjectMutationGate.Enter(telemetryRoot, wait.Token); }
        catch (OperationCanceledException error) { throw new IOException("Timed out waiting for the telemetry queue.", error); }
    }

    private static bool IsDue(DeliveryState? state, DateTimeOffset now, TelemetryDeliveryMode mode, bool includeAutoQuotaDeferred = false) =>
        state == null || (state.LeaseUntilUtc == null || state.LeaseUntilUtc <= now) &&
        (state.NextRetryUtc == null || state.NextRetryUtc <= now ||
            (state.LastError == AutoQuotaRetry ? includeAutoQuotaDeferred :
                mode == TelemetryDeliveryMode.ExplicitBatch && state.LastError != "http-429"));

    private static bool IsAutomatic(TelemetryEventEnvelope envelope, bool isManual) =>
        !isManual && envelope.Kind != RecipeKind && (envelope.SubmissionMode == "auto" ||
            envelope.SubmissionMode == null && string.IsNullOrWhiteSpace(envelope.UserNote));

    private static DateTimeOffset EventTime(TelemetryEventEnvelope envelope) =>
        DateTimeOffset.Parse(envelope.CreatedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);

    private static string DeduplicationKey(TelemetryEventEnvelope envelope) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            envelope.AppVersion + "\n" + envelope.Kind + "\n" + envelope.FingerprintHash)));

    private QueueEntry? ReadDeliverableEntry(OutboxState state, QueueFile file, DateTimeOffset now,
        TelemetryDeliveryMode mode, bool discardInvalid = true)
    {
        if (mode != TelemetryDeliveryMode.Targeted && toolQueue == null) return null;
        if ((mode is TelemetryDeliveryMode.AutomaticBatch or TelemetryDeliveryMode.StartupAutomatic) &&
            state.Events.GetValueOrDefault(file.EventId) is { RecipeReceipt: not null } delivery && delivery.FileName == file.Name)
            return null;
        var entry = ReadEntry(state, file, now, discardInvalid);
        return mode switch
        {
            _ when mode != TelemetryDeliveryMode.Targeted && entry?.Envelope.Kind == CommunityToolSubmission.Kind => null,
            TelemetryDeliveryMode.StartupAutomatic when entry?.IsAutomatic != true => null,
            TelemetryDeliveryMode.AutomaticBatch when entry?.Envelope.Kind == RecipeKind => null,
            _ => entry
        };
    }

    private QueueEntry? ReadEntry(OutboxState state, QueueFile file, DateTimeOffset now, bool discardInvalid = true)
    {
        try
        {
            var json = ReadLimited(CheckedQueuePath(file), TelemetrySanitizer.MaxEventBytes);
            if (json == null) return null;
            var envelope = TelemetrySanitizer.ReadValidated(json);
            var delivery = state.Events.GetValueOrDefault(file.EventId);
            if (delivery?.FileName != file.Name) delivery = null;
            string? receipt = delivery?.RecipeReceipt;
            bool trusted = envelope.Kind switch
            {
                CommunityToolSubmission.Kind => delivery?.IsManual == true && TelemetryRecipeReceipt.Matches(receipt, json),
                RecipeKind => TelemetryRecipeReceipt.Matches(receipt, json),
                _ => receipt == null
            };
            if ((envelope.Kind == CommunityToolSubmission.Kind) == (toolQueue == null) && envelope.EventId == file.EventId &&
                (now - EventTime(envelope) < EventLifetime || HasActiveLease(state, file, now)) &&
                trusted)
                return new(envelope, json, IsAutomatic(envelope, delivery?.IsManual == true));
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or FormatException)
        {
            // An independently edited file must pass the same validation as a newly queued event.
        }
        if (discardInvalid) _ = TryRemoveFile(file);
        return null;
    }

    private static void FlushReplacement(Stream stream)
    {
        if (stream is FileStream file) file.Flush(flushToDisk: true);
    }

    private sealed record QueueEntry(TelemetryEventEnvelope Envelope, byte[] Json, bool IsAutomatic);
}
