using System.Runtime.InteropServices;
using System.Text;

namespace BlueBox.Core;

public sealed record CoVolumeEstimate(string Role, long VolumeFreeBytes, long EstimatedPeakBytes,
    long ReserveFloorBytes, long ShortfallBytes);

// Scope is internal to a single synchronous host transaction. Never supplied by a manifest or wire client.
internal sealed class CoCommitIo : IDisposable
{
    internal readonly record struct Volume(string Id, long Free, long Cluster);
    private static readonly AsyncLocal<CoCommitIo?> Slot = new();
    internal static CoCommitIo? Current => Slot.Value;
    private readonly CoCommitIo? previous;
    private readonly string stage, target;
    private readonly Func<string, Volume> probe;
    private readonly long floor;
    private readonly Action<string>? inject;
    private readonly HashSet<string> temporary = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,(long Bytes,string Sha256)> inputs = new(StringComparer.OrdinalIgnoreCase);
    private string? bundle;
    private long untilNextCheck;
    private readonly Action<CoStepProgress>? report;
    private long writtenBytes, lastReported;
    private int completed, total, copiedAssets, stageCompleted;
    private int? stageTotal;
    private long lastProgressTick;
    internal CoVolumeEstimate[] Volumes { get; private set; } = [];
    internal string Step { get; private set; } = "preflight";
    internal string Cleanup => temporary.Count == 0 ? "not-needed" :
        temporary.Any(Directory.Exists) ? "partial-cleanup" : "cleaned";
    internal bool Passed { get; set; }
    internal const long DefaultFloor = 512L << 20;
    private long previewBudget, previewReserve, allocatedPreviews, cluster;
    private int fileBudget;
    internal bool HostPreviews { get; private set; }
    internal int PreviewFiles { get; private set; }
    internal long PreviewBytes { get; private set; }
    internal bool PreviewBudgetAvailable => PreviewFiles < fileBudget && PreviewBytes < previewBudget;

    internal void EnableHostPreviews(long bytes, int files)
    {
        HostPreviews = true;
        previewBudget = bytes;
        fileBudget = files;
    }

    // PNG size is known only after encoding. Charge the exact allocation before CreateNew,
    // expanding the initial estimate only by the difference. Low live space aborts the transaction.
    internal bool ReservePreview(int bytes)
    {
        if (!PreviewBudgetAvailable || bytes > previewBudget - PreviewBytes || Volumes.Length == 0) return false;
        long allocation = Align(bytes, cluster);
        long extra = Math.Max(0, checked(allocatedPreviews + allocation - previewReserve));
        var v = Volumes[^1];
        if (extra > v.VolumeFreeBytes - floor - v.EstimatedPeakBytes) return false;
        if (extra > 0)
        {
            Volumes[^1] = Estimate(v.Role, v.VolumeFreeBytes, checked(v.EstimatedPeakBytes + extra));
            previewReserve += extra;
        }
        untilNextCheck = 0;
        Check(allocation);
        allocatedPreviews += allocation;
        PreviewBytes += bytes;
        PreviewFiles++;
        return true;
    }
    internal CoCommitIo(string stage, string target, Func<string, Volume>? probe = null,
        long floor = DefaultFloor, Action<string>? inject = null, Action<CoStepProgress>? report = null)
    {
        this.stage = stage;
        this.target = target;
        this.probe = probe ?? Query;
        this.floor = floor;
        this.inject = inject;
        this.report = report;
        previous = Slot.Value;
        Slot.Value = this;
    }

    public void Dispose() => Slot.Value = previous;
    internal void Track(string tempRoot) => temporary.Add(tempRoot);
    internal void Bind(string root)
    {
        bundle = root;
        Track(root);
    }

    private bool Bound(string root) => bundle != null && string.Equals(Path.TrimEndingDirectorySeparator(root),
        bundle, StringComparison.OrdinalIgnoreCase);

    internal void Add(string name, long bytes, string digest) => inputs.Add(name, (bytes, digest));
    internal IEnumerable<string> VirtualFiles(string root) => Bound(root)
        ? inputs.Keys.Select(name => SafeFiles.Child(root, name)) : [];

    internal bool TryGet(string root, string relative, out (long Bytes, string Sha256) proof)
    {
        proof = default;
        return Bound(root) && inputs.TryGetValue(relative.Replace('\\','/'), out proof);
    }

    internal string Resolve(string root, string relative) =>
        AgentPaths.SourceMember(TryGet(root, relative, out _) ? stage : root, relative, false);

    internal void PlanAdmitted(IEnumerable<DialogueLine> lines, long snapshotBytes)
    {
        // Use only admitted assets. Reused patch members and executable exclusions are not copied.
        long views = inputs.Where(p => Path.GetExtension(p.Key).ToLowerInvariant() is
            ".txt" or ".ks" or ".csv" or ".json" or ".xml" or ".tjs" or ".ini").Sum(p => p.Value.Bytes);
        Plan(inputs.Values.Select(p => p.Bytes), lines, checked(snapshotBytes + views));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string path, StringBuilder volume, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpace(string path, out uint sectors, out uint bytes,
        out uint free, out uint total);

    private static Volume Query(string path)
    {
        // AgentPaths rejects reparse points including nested mount points. Resolve drive aliases by volume GUID.
        string root = Path.GetPathRoot(Path.GetFullPath(path))!;
        var id = new StringBuilder(128);
        var key = OperatingSystem.IsWindows() && GetVolumeNameForVolumeMountPoint(root, id, id.Capacity)
            ? id.ToString() : root;
        long cluster = OperatingSystem.IsWindows() && GetDiskFreeSpace(root, out uint sectors, out uint bytes, out _, out _)
            ? checked((long)sectors * bytes) : 65536;
        return new(key, new DriveInfo(root).AvailableFreeSpace, cluster);
    }

    private void Progress()
    {
        lastReported = writtenBytes;
        lastProgressTick = Environment.TickCount64;
        report?.Invoke(new(Step)
        {
            CompletedItems = completed, TotalItems = total,
            StageCompletedItems = stageTotal.HasValue ? stageCompleted : null, StageTotalItems = stageTotal,
            NewlyProduced = copiedAssets, WrittenBytes = writtenBytes, LastProgressAtUtc = DateTimeOffset.UtcNow
        });
    }

    internal void SetTotal(int count) => total = count;
    internal void Copied(int bytes)
    {
        writtenBytes = checked(writtenBytes + bytes);
        if (writtenBytes - lastReported >= 4L << 20) Progress();
    }

    internal void Accepted()
    {
        ++copiedAssets;
        ++completed;
        Progress();
    }

    // A view's exact length may become known only when its writer opens. Never count a skipped view.
    internal void AddItems(int count)
    {
        stageTotal = checked((stageTotal ?? 0) + count);
        total = checked(total + count);
    }

    internal void Advance()
    {
        ++completed;
        ++stageCompleted;
        if (stageCompleted == 1 || stageCompleted == stageTotal || stageCompleted % 128 == 0 ||
            Environment.TickCount64 - lastProgressTick >= 1000) Progress();
    }

    internal void Phase(string stageName, int? items = null)
    {
        Step = stageName;
        stageCompleted = 0;
        stageTotal = completed > copiedAssets ? 0 : null;
        if (items.HasValue) AddItems(items.Value);
        Progress();
        inject?.Invoke(stageName);
        if (stageName == "ingest-copy") Passed = true;
        if (stageName is "ingest-copy" or "organize" or "atomic-publish") Check();
    }

    internal void Plan(IEnumerable<long> lengths, IEnumerable<DialogueLine> lines, long patchSnapshot = 0)
    {
        Phase("disk-check");
        Volume source = probe(stage), project = probe(target);
        cluster = project.Cluster;
        checked
        {
            long count = 0, payload = 0, witness = 0, dialogues = 0;
            foreach (long size in lengths)
            {
                if (size < 0) throw new InvalidDataException();
                payload += Align(size, project.Cluster);
                count++;
            }
            foreach (var row in lines)
            {
                long text = Encoding.UTF8.GetByteCount(row.Original) + Encoding.UTF8.GetByteCount(row.Translation ?? "");
                witness += text + 48;
                dialogues += text * 2 + 272 + (row.VoicePaths.Count * 128L);
            }
            // Control manifest + JSONL + witness files in staging. Project-side raw data, witness,
            // organized names, asset index, diagnostics, expanded dialogue and rollback journal.
            long prepare = Align((1L << 20) + Math.Min(CoIntakeLimits.ManifestBytes, count * 448)
                + Math.Min(CoIntakeLimits.DialogueBytes, dialogues) + witness, source.Cluster);
            long targetBytes = payload + Align((4L << 20) + patchSnapshot + count * 6144L + witness + dialogues * 3, project.Cluster);
            Volumes = StringComparer.OrdinalIgnoreCase.Equals(source.Id, project.Id)
                ? [Estimate("combined", Math.Min(source.Free, project.Free), targetBytes + prepare)]
                : [Estimate("prepare", source.Free, prepare), Estimate("project", project.Free, targetBytes)];
            if (Volumes.Any(v => v.ShortfallBytes > 0)) throw new SpaceLow();
            if (PreviewBudgetAvailable)
            {
                var v = Volumes[^1];
                long estimate = inputs.Where(x => x.Key.EndsWith(".tlg", StringComparison.OrdinalIgnoreCase))
                    .Take(fileBudget).Sum(x => Align(x.Value.Bytes, project.Cluster));
                previewReserve = Math.Min(estimate, Math.Min(previewBudget, v.VolumeFreeBytes - floor - v.EstimatedPeakBytes));
                Volumes[^1] = Estimate(v.Role, v.VolumeFreeBytes, v.EstimatedPeakBytes + previewReserve);
            }
        }
    }

    private static long Align(long n, long cluster) => checked(((n + cluster - 1) / cluster) * cluster);
    private CoVolumeEstimate Estimate(string role, long free, long peak) =>
        new(role, free, peak, floor, Math.Max(0, checked(peak + floor - free)));

    internal void ReserveExtra(long bytes)
    {
        untilNextCheck = 0;
        var v = Volumes[^1];
        Volumes[^1] = Estimate(v.Role, v.VolumeFreeBytes, checked(v.EstimatedPeakBytes + bytes));
        if (Volumes[^1].ShortfallBytes > 0) throw new SpaceLow();
        Check(bytes);
    }

    internal void Check(long bytes = 0)
    {
        if (Volumes.Length == 0) return;
        if (bytes > 0 && (untilNextCheck -= bytes) > 0) return;

        var v = Volumes[^1];
        var free = probe(target).Free;
        long needed = Math.Max(bytes, 0);
        untilNextCheck = Math.Min(4L << 20, free - floor - needed);
        if (free < checked(floor + needed))
        {
            Volumes[^1] = v with { VolumeFreeBytes = free, ShortfallBytes = floor + needed - free };
            throw new SpaceLow();
        }
    }

    internal sealed class SpaceLow() : IOException("disk-space-low", unchecked((int)0x80070070));

    internal static CoCommitIo EnterExternal(string source, string target, CancellationToken token)
    {
        var io = new CoCommitIo(source, target);
        try
        {
            var lengths = new List<long>();
            foreach (var path in Directory.EnumerateFiles(source, "*", new EnumerationOptions
                { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                token.ThrowIfCancellationRequested();
                lengths.Add(new FileInfo(path).Length);
            }
            io.Plan(lengths, []);
            io.Phase("preflight");
            return io;
        }
        catch (Exception e)
        {
            e.Data[typeof(CoCommitIo)] = io;
            io.Dispose();
            throw;
        }
    }

    internal static string Category(Exception e, string stageName)
    {
        for (Exception? cause = e; cause != null; cause = cause.InnerException)
        {
            if (cause.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027)) return "disk-space-low";
            if (cause is UnauthorizedAccessException || cause.HResult == unchecked((int)0x80070005)) return "access-denied";
            if (cause is TimeoutException) return "timeout";
            if (cause is OperationCanceledException) return "cancelled";
            if (cause.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021))
                return stageName == "register" ? "registration-busy" : "path-locked";
        }
        if (stageName == "register" && e is IOException or InvalidOperationException) return "registration-busy";
        if (e is InvalidDataException or ArgumentException or System.Text.Json.JsonException or FileNotFoundException)
            return "verification-failed";
        return e is IOException ? "io-error" : "internal-error";
    }

    internal static CoHxCommitSummary FailedExternal(Exception ex)
    {
        var io = ex.Data[typeof(CoCommitIo)] as CoCommitIo ?? Current;
        var category = Category(ex, io?.Step ?? "ingest-copy");
        return new CoHxCommitSummary(category, "", 0, 0, 0, null, false, false)
            .Failed(io?.Step ?? "ingest-copy", category, io);
    }
}
