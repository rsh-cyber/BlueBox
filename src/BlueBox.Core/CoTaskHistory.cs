using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

// Desktop diagnostics only. Never pass a binding, broker message, exception, path or
// user-supplied text to the serializer. History is not a grant or a recovery checkpoint.
internal sealed class CoTaskHistory(string stateRoot, string? stage, params string[] protectedRoots)
{
    internal const int Limit = 200;
    internal const string FileName = "co-task-history.jsonl";
    private readonly string? taskKey = Key(stage);
    private readonly string[] guards = [stage ?? "", .. protectedRoots];
    private enum Event { Created, Authorization, Checkpoint, Publication, Registration, ProjectOpened, StageCleared }
    private enum Outcome { Success, Failed, Denied, NotRequested, NotReached }
    private enum Mode { SimulationOnly, StageOnly, CommitReady, TraceOnly }

    private sealed record Entry(DateTimeOffset AtUtc, Event Event, Outcome Outcome, string? TaskKey,
        string? ProjectKey = null, Mode? Mode = null, CoWritePolicy? Policy = null, bool? RegisterOnSuccess = null,
        long? BudgetBytes = null, int? BudgetFiles = null, int? MaxAttempts = null,
        long? FileCount = null, long? ReleasedBytes = null, int? MaxTraceAttempts = null, int? MaxEmuAttempts = null);

    private static readonly JsonSerializerOptions Options = new(DataJson.LineOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower, allowIntegerValues: false) }
    };

    private static string? Key(string? value) => string.IsNullOrEmpty(value) ? null :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..20];

    internal void Created() => Append(new(DateTimeOffset.UtcNow, Event.Created, Outcome.Success, taskKey));

    internal void Authorization(bool approved, bool native, CoWritePolicy policy, bool register, CoTaskBudget budget,
        bool readOnly = false, int? maxTraceAttempts = null, int? maxEmuAttempts = null) =>
        Append(approved
            ? new(DateTimeOffset.UtcNow, Event.Authorization, Outcome.Success, taskKey,
                Mode: readOnly ? Mode.TraceOnly : !native ? Mode.SimulationOnly : policy == CoWritePolicy.StageOnly ? Mode.StageOnly : Mode.CommitReady,
                Policy: policy, RegisterOnSuccess: register, BudgetBytes: budget.MaxBytes,
                BudgetFiles: budget.MaxFiles, MaxAttempts: budget.MaxAttempts,
                MaxTraceAttempts: maxTraceAttempts, MaxEmuAttempts: maxEmuAttempts)
            : new(DateTimeOffset.UtcNow, Event.Authorization, Outcome.Denied, taskKey));

    internal void Checkpoint(bool saved) => Append(new(DateTimeOffset.UtcNow, Event.Checkpoint,
        saved ? Outcome.Success : Outcome.Failed, taskKey));

    internal void Result(CoHxCommitSummary result, bool register, bool registrationOnly = false)
    {
        string? projectKey = Key(result.ProjectId);
        var now = DateTimeOffset.UtcNow;
        var registration = new Entry(now, Event.Registration,
            result.Registered ? Outcome.Success : !register ? Outcome.NotRequested :
            result.FailedStage == "register" || result.Status == "registration-pending" ? Outcome.Failed : Outcome.NotReached,
            taskKey, projectKey);
        if (registrationOnly) Append(registration);
        else Append(new(now, Event.Publication, result.Written ? Outcome.Success : Outcome.Failed, taskKey, projectKey),
            registration);
    }

    internal void Opened(string projectId) =>
        Append(new(DateTimeOffset.UtcNow, Event.ProjectOpened, Outcome.Success, taskKey, Key(projectId)));

    internal void Cleared(long files, long bytes) =>
        Append(new(DateTimeOffset.UtcNow, Event.StageCleared, Outcome.Success, taskKey, FileCount: files, ReleasedBytes: bytes));

    private void Append(Entry entry, Entry? second = null)
    {
        try
        {
            string path = AgentPaths.Output(Path.Combine(stateRoot, "Data", FileName), false);
            if (BlindRoundPaths.Current is { } round) round.CheckOutput(path, round.State);
            foreach (string root in guards)
                if (!string.IsNullOrWhiteSpace(root)) AgentPaths.KeepDisjoint(root, path);

            using var mutex = new Mutex(false, (OperatingSystem.IsWindows() ? @"Global\" : "") +
                "BlueBox.History." + Key(path.ToUpperInvariant()));
            try { if (!mutex.WaitOne(TimeSpan.FromMilliseconds(250))) return; }
            catch (AbandonedMutexException) { }
            try
            {
                var rows = Read(path);
                rows.Enqueue(entry);
                if (second != null) rows.Enqueue(second);
                while (rows.Count > Limit) rows.Dequeue();
                SafeFiles.WriteReplacement(path, stream =>
                {
                    foreach (var row in rows)
                    {
                        JsonSerializer.Serialize(stream, row, Options);
                        stream.WriteByte((byte)'\n');
                    }
                });
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or WaitHandleCannotBeOpenedException
            or NotSupportedException or JsonException or CryptographicException)
        {
            // An unavailable local history must never change the task, grant or publication result.
        }
    }

    private static Queue<Entry> Read(string path)
    {
        static bool IsKey(string? value) => value == null || value is { Length: 20 } && value.All(char.IsAsciiHexDigit);
        var rows = new Queue<Entry>(Limit + 1);
        if (!File.Exists(path)) return rows;
        using var file = File.OpenRead(path);
        if (file.Length > 256 * 1024) return rows;
        using var reader = new StreamReader(file, Encoding.UTF8);
        while (reader.ReadLine() is { } line)
        {
            // Do not copy arbitrary older or corrupt JSON back into the file.
            try
            {
                if (JsonSerializer.Deserialize<Entry>(line, Options) is not { } row ||
                    !IsKey(row.TaskKey) || !IsKey(row.ProjectKey) || row.AtUtc == default) continue;
                rows.Enqueue(row);
                if (rows.Count > Limit) rows.Dequeue();
            }
            catch (JsonException) { }
        }
        return rows;
    }
}
