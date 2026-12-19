using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed partial class TelemetryOutbox
{
    private const int MaxStateBytes = 512 * 1024;
    private const int MaxSentEvents = 2048;
    private const int MaxRelayRetries = 32;
    private const int MaxAutoEnqueuedTimestamps = 32;
    private static readonly EnumerationOptions RegularFiles = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false
    };
    private static readonly JsonSerializerOptions StateJson = new(DataJson.LineOptions)
    {
        PropertyNameCaseInsensitive = false,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private QueueSnapshot OpenQueue(DateTimeOffset now)
    {
        AgentPaths.Output(queueRoot, directory: true);
        var state = ReadState();
        var files = new SortedDictionary<string, QueueFile>(StringComparer.Ordinal);
        var retainedReceipts = new HashSet<string>(StringComparer.Ordinal);
        int blockedCount = 0;
        if (Directory.Exists(telemetryRoot))
        {
            foreach (var path in Directory.EnumerateFiles(telemetryRoot, "state.json.*.tmp", RegularFiles))
                if (ReplacementBaseName(Path.GetFileName(path)) == "state.json") _ = TryRemovePath(path);
        }
        if (Directory.Exists(queueRoot))
        {
            foreach (var path in Directory.EnumerateFiles(queueRoot, "*", RegularFiles))
            {
                string name = Path.GetFileName(path);
                if (!TryParseQueueName(name, out var file))
                {
                    if (ReplacementBaseName(name) is { } target && TryParseQueueName(target, out _))
                        _ = TryRemovePath(path);
                    continue;
                }
                var delivery = state.Events.GetValueOrDefault(file.EventId);
                bool receipt = delivery is { Terminal: true } && delivery.FileName == file.Name;
                if (receipt || now - file.EnqueuedUtc >= EventLifetime && !HasActiveLease(state, file, now))
                {
                    if (!TryRemoveFile(file))
                    {
                        if (receipt) retainedReceipts.Add(file.Name);
                        if (blockedCount < MaxPending) blockedCount++;
                    }
                    continue;
                }
                files.Add(file.Name, file);
                if (files.Count > MaxPending)
                {
                    var oldest = files.Values.First(candidate => !HasActiveLease(state, candidate, now));
                    RemoveFile(state, oldest);
                    files.Remove(oldest.Name);
                }
            }
        }

        var unique = new HashSet<string>(StringComparer.Ordinal);
        var pending = new List<QueueFile>(files.Count);
        foreach (var file in files.Values)
        {
            if (unique.Add(file.EventId)) pending.Add(file);
            else RemoveFile(state, file);
        }
        while (pending.Count + blockedCount > MaxPending)
        {
            int index = pending.FindIndex(file => !HasActiveLease(state, file, now));
            if (index < 0) break;
            RemoveFile(state, pending[index]);
            pending.RemoveAt(index);
        }
        retainedReceipts.UnionWith(pending.Select(file => file.Name));
        foreach (var (id, delivery) in state.Events.ToArray())
            if (!retainedReceipts.Contains(delivery.FileName)) state.Dirty |= state.Events.Remove(id);
        foreach (var (id, sent) in state.SentEvents.ToArray())
            if (now - sent.SentUtc >= DeduplicationWindow) state.Dirty |= state.SentEvents.Remove(id);
        state.Dirty |= state.AutoEnqueuedUtc.RemoveAll(time => now - time >= AutomaticDay) > 0;
        state.Dirty |= RemoveExpiredRetries(state.RelayRetries, now);
        state.Dirty |= RemoveExpiredRetries(state.AutoRelayRetries, now);
        SaveStateChanges(state);
        return new(state, pending, blockedCount);
    }

    private OutboxState ReadState()
    {
        var bytes = ReadLimited(AgentPaths.Output(statePath, directory: false), MaxStateBytes);
        if (bytes == null) return new();
        try
        {
            var state = JsonSerializer.Deserialize<OutboxState>(bytes, StateJson);
            if (state == null || state.SchemaVersion != 1 || state.SentCount < 0 || state.DroppedCount < 0 ||
                state.LastIssueNumber is <= 0 ||
                (state.LastResult != null && !IsDeliveryResult(TelemetryDeliveryOutcome.Sent, state.LastResult) &&
                    !IsDeliveryResult(TelemetryDeliveryOutcome.Dropped, state.LastResult) &&
                    !IsDeliveryResult(TelemetryDeliveryOutcome.Retry, state.LastResult)) ||
                state.Events.Count > MaxPending || state.SentEvents.Count > MaxSentEvents ||
                state.AutoEnqueuedUtc.Count > MaxAutoEnqueuedTimestamps ||
                !ValidRetries(state.RelayRetries) || !ValidRetries(state.AutoRelayRetries) ||
                state.SentEvents.Any(item => !IsValidReceipt(item.Key, item.Value)) ||
                state.Events.Any(item => !IsValidDelivery(item.Key, item.Value)))
                throw new InvalidDataException("The telemetry delivery state is invalid.");
            return state;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The telemetry delivery state is invalid.", error);
        }
    }

    private void SaveStateChanges(OutboxState state)
    {
        if (state.Dirty) SaveState(state);
    }

    private void SaveState(OutboxState state)
    {
        if (state.SentEvents.Count > MaxSentEvents)
            foreach (var entry in state.SentEvents.OrderByDescending(item => item.Value.SentUtc).Skip(MaxSentEvents).ToArray())
                state.SentEvents.Remove(entry.Key);
        TrimRelayRetries(state.RelayRetries);
        TrimRelayRetries(state.AutoRelayRetries);
        using var writes = SafeFiles.ProtectProjectWrites(portableRoot);
        SafeFiles.WriteReplacement(AgentPaths.Output(statePath, directory: false), stream =>
        {
            JsonSerializer.Serialize(stream, state, StateJson);
            FlushReplacement(stream);
        });
        state.Dirty = false;
    }

    private static bool ValidRetries(Dictionary<string, DateTimeOffset> retries) =>
        retries.Count <= MaxRelayRetries && retries.Keys.All(key => IsLowerHex(key, 64));

    private static bool RemoveExpiredRetries(Dictionary<string, DateTimeOffset> retries, DateTimeOffset now)
    {
        bool removed = false;
        foreach (var (key, resume) in retries.ToArray())
            if (resume <= now) removed |= retries.Remove(key);
        return removed;
    }

    private static void TrimRelayRetries(Dictionary<string, DateTimeOffset> retries)
    {
        if (retries.Count > MaxRelayRetries)
            foreach (var entry in retries.OrderByDescending(item => item.Value).Skip(MaxRelayRetries).ToArray())
                retries.Remove(entry.Key);
    }

    private static bool IsValidDelivery(string id, DeliveryState? delivery) =>
        delivery != null && TryParseQueueName(delivery.FileName, out var file) && file.EventId == id &&
        delivery.Attempts >= 0 &&
        delivery.RecipeReceipt is null or { Length: > 0 and <= TelemetryRecipeReceipt.MaxReceiptLength } &&
        (delivery.LeaseToken == null ? delivery.LeaseUntilUtc == null :
            IsLowerHex(delivery.LeaseToken, 32) && delivery.LeaseUntilUtc != null && !delivery.Terminal) &&
        (delivery.LastError == null ? delivery.NextRetryUtc == null :
            IsDeliveryResult(TelemetryDeliveryOutcome.Retry, delivery.LastError) && delivery.NextRetryUtc != null && !delivery.Terminal);

    private static bool IsValidReceipt(string id, SentReceipt? receipt) =>
        IsLowerHex(id, 32) && receipt != null && IsDeliveryResult(TelemetryDeliveryOutcome.Sent, receipt.Status) &&
        receipt.IssueNumber is not <= 0 && (receipt.DeduplicationKey == null || IsLowerHex(receipt.DeduplicationKey, 64));

    private static bool HasActiveLease(OutboxState state, QueueFile file, DateTimeOffset now)
        => state.Events.GetValueOrDefault(file.EventId) is { LeaseUntilUtc: { } expires } delivery &&
            delivery.FileName == file.Name && expires > now;

    private static bool IsDeliveryResult(TelemetryDeliveryOutcome outcome, string result) => outcome switch
    {
        TelemetryDeliveryOutcome.Sent => result is "created" or "aggregated" or "deduplicated" or "accepted",
        TelemetryDeliveryOutcome.Dropped => result is "http-400" or "http-413" or "http-415",
        TelemetryDeliveryOutcome.Retry => result is AutoQuotaRetry or "http-429" or "http-5xx" or "http-redirect" or "http-unexpected" or "network" or "timeout",
        _ => false
    };

    private static string EndpointKey(string value)
    {
        string key = value.ToLowerInvariant();
        if (!IsLowerHex(key, 64)) throw new ArgumentException("Invalid telemetry relay endpoint key.", nameof(value));
        return key;
    }

    private static bool IsLowerHex(string? value, int length) =>
        value?.Length == length && value.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;

    private static string? ReplacementBaseName(string name) =>
        name.Length > 37 && name[^37] == '.' && name.EndsWith(".tmp", StringComparison.Ordinal) &&
        IsLowerHex(name[^36..^4], 32) ? name[..^37] : null;

    private static bool TryParseQueueName(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out QueueFile? file)
    {
        file = null;
        if (name.Length != FileTimestampLength + 1 + 32 + 5 || name[FileTimestampLength] != '_' ||
            !name.EndsWith(".json", StringComparison.Ordinal)) return false;
        string id = name[(FileTimestampLength + 1)..^5];
        if (!IsLowerHex(id, 32) ||
            !DateTimeOffset.TryParseExact(name.AsSpan(0, FileTimestampLength), FileTimestampFormat,
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var enqueuedUtc)) return false;
        file = new(name, id, enqueuedUtc);
        return true;
    }

    private string CheckedQueuePath(QueueFile file) => AgentPaths.Output(Path.Combine(queueRoot, file.Name), directory: false);

    private void RemoveFile(OutboxState state, QueueFile file)
    {
        File.Delete(CheckedQueuePath(file));
        if (state.Events.GetValueOrDefault(file.EventId)?.FileName == file.Name)
            state.Dirty |= state.Events.Remove(file.EventId);
    }

    private bool TryRemoveFile(QueueFile file) => TryRemovePath(Path.Combine(queueRoot, file.Name));

    private static bool TryRemovePath(string path)
    {
        try
        {
            File.Delete(AgentPaths.Output(path, directory: false));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static byte[]? ReadLimited(string path, int maxBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > maxBytes) throw new InvalidDataException("Telemetry file exceeds its size limit.");
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() >= 0) throw new InvalidDataException("Telemetry file changed during validation.");
            return bytes;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private sealed record QueueFile(string Name, string EventId, DateTimeOffset EnqueuedUtc);
    private sealed record QueueSnapshot(OutboxState State, List<QueueFile> Files, int BlockedCount);
    private sealed record SentReceipt(DateTimeOffset SentUtc, string Status, long? IssueNumber, string? DeduplicationKey);

    private sealed class OutboxState
    {
        [JsonRequired]
        public int SchemaVersion { get; set; } = 1;
        public long SentCount { get; set; }
        public long DroppedCount { get; set; }
        public DateTimeOffset? LastSentUtc { get; set; }
        public DateTimeOffset? LastAttemptUtc { get; set; }
        public string? LastResult { get; set; }
        public long? LastIssueNumber { get; set; }
        public Dictionary<string, SentReceipt> SentEvents { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTimeOffset> RelayRetries { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTimeOffset> AutoRelayRetries { get; set; } = new(StringComparer.Ordinal);
        public List<DateTimeOffset> AutoEnqueuedUtc { get; set; } = [];
        public Dictionary<string, DeliveryState> Events { get; set; } = new(StringComparer.Ordinal);
        [JsonIgnore]
        public bool Dirty { get; set; }
    }

    private sealed class DeliveryState
    {
        public required string FileName { get; init; }
        public int Attempts { get; set; }
        public DateTimeOffset? NextRetryUtc { get; set; }
        public string? LastError { get; set; }
        public string? LeaseToken { get; set; }
        public DateTimeOffset? LeaseUntilUtc { get; set; }
        public string? RecipeReceipt { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsManual { get; init; }
        public bool Terminal { get; set; }
    }
}
