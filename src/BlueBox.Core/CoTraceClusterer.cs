using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public sealed class CoTraceClusterer
{
    internal const string ZeroArchiveReadTimeoutWarning =
        "本次探测超时且未观测到封包读取，目标可能停留在启动弹窗、初始化异常或偶发竞态；如仍有探测额度可复跑一次对照。";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly CoTracePlan plan;
    private readonly CoTraceLimits limits;
    private readonly Dictionary<string, CoTraceSampleFile> archives;
    private sealed class ModuleKeyComparer : IEqualityComparer<(string Name, bool IsSystem)>
    {
        public bool Equals((string Name, bool IsSystem) x, (string Name, bool IsSystem) y) =>
            x.IsSystem == y.IsSystem && Names.Equals(x.Name, y.Name);

        public int GetHashCode((string Name, bool IsSystem) key) =>
            HashCode.Combine(Names.GetHashCode(key.Name), key.IsSystem);
    }

    private readonly Dictionary<(string Name, bool IsSystem), CoTraceModuleInfo> modules = new(new ModuleKeyComparer());
    private readonly Dictionary<string, CoTraceMissingFile> missing = new(Names);
    private readonly Dictionary<string, Archive> reads = new(Names);
    private int total, rawReads, filtered;
    private string? exception;
    private CoTraceRawEvent? summary;
    internal bool HasSummary => summary != null;

    public CoTraceClusterer(CoTracePlan plan, CoTraceLimits? limits = null)
    {
        this.plan = plan;
        this.limits = limits ?? new();
        this.limits.Validate();
        archives = plan.Files.Where(x => x.Kind == "archive").ToDictionary(x => Normalize(x.RelativePath), Names);
    }

    private static string Normalize(string text) => text.Replace('\\','/');
    private static bool Protected(string pattern) => pattern is "header-probe" or "sequential-head" or "sequential-tail";

    private sealed class Segment(long offset, string mode, bool header = false, bool afterSeekBack = false)
    {
        public long Start = offset, End = offset, Bytes;
        public int Count, Updated;
        private long gaps;
        private bool reversed;
        private readonly Dictionary<string,int> callers = new(Names);
        public long Distance(long start, long end)
        {
            if (start < End && end > Start) return 0;
            return start >= End && start - End <= 4096 ? start - End : long.MaxValue;
        }

        public void Append(CoTraceRawEvent e, int index)
        {
            if (Count > 0 && !header && e.Offset < Start) reversed = true;
            gaps += Math.Max(0, e.Offset - End);
            Start = Math.Min(Start, e.Offset);
            End = Math.Max(End, e.Offset + e.Length);
            Bytes = checked(Bytes + e.Length);
            Count++;
            Updated = index;
            callers[e.Caller!] = callers.GetValueOrDefault(e.Caller!) + 1;
        }

        public void Merge(Segment other)
        {
            // A terminal overlap can combine coverage, but cannot manufacture
            // a forward sequence from out-of-order random points.
            reversed |= other.reversed || other.Updated < Updated;
            End = Math.Max(End, other.End);
            Count += other.Count;
            Bytes = checked(Bytes + other.Bytes);
            Updated = Math.Max(Updated, other.Updated);
            gaps += other.gaps;
            foreach (var (caller,n) in other.callers) callers[caller] = callers.GetValueOrDefault(caller) + n;
        }

        public CoTraceReadCluster Describe(long size)
        {
            string pattern = mode == "map" ? "mapped-view" :
                header ? "header-probe" :
                size > 0 && End >= size - 4096 && Start >= size / 2 ? "sequential-tail" :
                reversed ? "random-entries" :
                // A jump back from the tail followed by a second disjoint probe
                // is a random lookup in the fixture, not a forward header scan.
                afterSeekBack && Start <= 4096 && Count == 2 && gaps > 0 ? "random-entries" :
                Start <= 4096 && Count >= 2 ? "sequential-head" :
                Count >= 3 && gaps <= (Count - 1L) * 4096 ? "sequential-mid" : "random-entries";
            return new(0, Start, End, Count, Bytes, pattern, mode, callers.MaxBy(x => x.Value).Key, null);
        }
    }

    private sealed class Streams(string mode)
    {
        private readonly List<Segment> active = [], completed = [];
        private Segment? header;
        private long lastEnd;
        public void Add(CoTraceRawEvent e, int index)
        {
            if (mode == "file" && e.Offset == 0 && e.Length <= 512)
            {
                (header ??= new(0, mode, true)).Append(e,index);
                return;
            }
            Segment? best = null;
            long nearest = long.MaxValue;
            foreach (var s in active)
            {
                long distance = s.Distance(e.Offset, e.Offset + e.Length);
                if (distance < nearest) { nearest = distance; best = s; }
            }
            if (best == null)
            {
                if (active.Count == 4)
                {
                    var stale = active.MinBy(s => s.Updated)!;
                    active.Remove(stale);
                    completed.Add(stale);
                }
                active.Add(best = new(e.Offset, mode, afterSeekBack: e.Offset < lastEnd));
            }
            lastEnd = e.Offset + e.Length;
            best.Append(e, index);
        }

        public IEnumerable<CoTraceReadCluster> Finish(long size)
        {
            if (header != null) yield return header.Describe(size);
            Segment? current = null;
            // Sorting happens only after the four arrival-order streams have settled.
            foreach (var s in completed.Concat(active).OrderBy(x => x.Start))
            {
                if (current == null) current = s;
                else if (current.End >= s.Start) current.Merge(s);
                else { yield return current.Describe(size); current = s; }
            }
            if (current != null) yield return current.Describe(size);
        }
    }

    private sealed class Archive(CoTraceSampleFile file)
    {
        private readonly Streams sequential = new("file"), mappings = new("map");
        public long Bytes;
        public int Calls;
        public void Add(CoTraceRawEvent e, int index)
        {
            (e.Mode == "map" ? mappings : sequential).Add(e,index);
            Bytes = checked(Bytes + e.Length);
            Calls++;
        }
        public CoTraceArchiveRead Finish(Func<string,long,string?>? prefix, ref int dropped)
        {
            var clusters = sequential.Finish(file.Bytes).Concat(mappings.Finish(file.Bytes))
                .OrderByDescending(x => Protected(x.Pattern)).ThenByDescending(x => x.TotalBytes).ToArray();
            dropped += clusters.Skip(32).Sum(x => x.ReadCount);
            var kept = clusters.Take(32).OrderBy(x => x.Offset).Select((x,index) =>
            {
                string? value = prefix?.Invoke(file.RelativePath,x.Offset);
                if (value != null && (value.Length is 0 or > 32 || value.Length % 2 != 0 || !value.All(char.IsAsciiHexDigit)))
                    throw new InvalidDataException("invalid-prefix");
                return x with { Index = index, FilePrefixHex = value };
            }).ToArray();
            return new(file.RelativePath,file.Bytes,Calls,Bytes,kept);
        }
    }

    public void Add(CoTraceRawEvent e)
    {
        if (summary != null) throw CoTraceRawEvent.Invalid();
        e.Validate();
        if (e.Type == "summary")
        {
            if (e.Events != total || e.Truncated && total != limits.MaxEvents ||
                e.Ok && total == limits.MaxEvents && !e.Truncated) throw CoTraceRawEvent.Invalid();
            summary = e;
            return;
        }
        total++;
        switch (e.Type)
        {
            case "module":
                modules[(e.Name!, e.IsSystem)] = new(e.Name!, e.Size, e.IsSystem);
                break;
            case "missing":
                string path = Normalize(e.RelPath!);
                missing[path] = new(path, (missing.GetValueOrDefault(path)?.OpenAttempts ?? 0) + 1, $"0x{e.Status:X8}");
                break;
            case "read":
                rawReads++;
                if (!archives.TryGetValue(Normalize(e.RelPath!),out var sample)) { filtered++; break; }
                if (!reads.TryGetValue(sample.RelativePath,out var archive)) reads.Add(sample.RelativePath, archive = new(sample));
                archive.Add(e,total);
                break;
            case "exception" when !e.FirstChance:
                exception = $"{e.Code} {e.Module}+{e.Rva}";
                break;
        }
    }

    internal void AcceptLine(ReadOnlyMemory<byte> line)
    {
        var e = CoTraceRawEvent.Parse(line);
        if (total >= limits.MaxEvents && e.Type != "summary") throw CoTraceRawEvent.Invalid();
        Add(e);
    }

    internal CoTraceRawEvent Complete(uint exitCode)
    {
        if (summary == null || exitCode != (summary.Ok ? 0u : 3u)) throw CoTraceRawEvent.Invalid();
        return summary;
    }

    private bool built;
    public CoTraceReport BuildReport(Func<string,long,string?>? readPrefixHex = null)
    {
        if (built) throw new InvalidOperationException("report-already-built");
        built = true;
        var mods = modules.Values.OrderBy(x => x.IsSystem).ThenBy(x => x.Name, Names).Take(128).ToArray();
        var misses = missing.Values.OrderByDescending(x => x.OpenAttempts).Take(64).ToArray();
        // The tracer stops immediately at the ceiling; only a lower bound is knowable.
        int dropped = (summary?.Truncated == true ? 1 : 0) + modules.Count - mods.Length + missing.Count - misses.Length;
        var groups = reads.Values.OrderByDescending(x => x.Bytes).ToArray();
        dropped += groups.Skip(32).Sum(x => x.Calls);
        var output = new List<CoTraceArchiveRead>();
        foreach (var group in groups.Take(32)) output.Add(group.Finish(readPrefixHex,ref dropped));

        var warnings = plan.Warnings.Take(16).ToList();
        int omittedWarnings = Math.Max(0, plan.Warnings.Length - 16);
        if (summary?.StopReason == "timeout" && output.Count == 0 && rawReads == 0 && archives.Count > 0 &&
            !warnings.Contains(ZeroArchiveReadTimeoutWarning))
        {
            if (warnings.Count == 16)
            {
                warnings.RemoveAt(warnings.Count - 1);
                omittedWarnings++;
            }
            // Fit removes warnings from the tail. Keep the retry diagnostic first.
            warnings.Insert(0, ZeroArchiveReadTimeoutWarning);
        }
        dropped += omittedWarnings;
        var report = new CoTraceReport(summary?.StopReason ?? "exited", summary?.ElapsedMs ?? 0,
            new(plan.ExecutableRelativePath, plan.ExecutableSha256[..12].ToLowerInvariant(),
                plan.Arch == CoTraceArch.X86 ? "x86" : "x64", summary?.ExitCode),
            mods, misses, output.ToArray(), new(exception,total,rawReads,dropped,filtered), warnings.ToArray());
        return Fit(Sanitize(report, plan.SourceRoot), limits.MaxReportBytes);
    }

    internal static CoTraceReport Sanitize(CoTraceReport report, string sourceRoot)
    {
        string root = Normalize(sourceRoot);
        string user = Environment.UserName;
        var userToken = user.Length == 0 ? null : new Regex(
            $@"(?:^|[^\p{{L}}\p{{Nd}}]){Regex.Escape(user)}(?:$|[^\p{{L}}\p{{Nd}}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        int count = report.Diagnostics.FilteredOutEvents;
        string Clean(string value)
        {
            string text = Normalize(value);
            if (text.StartsWith('/') || text.Contains("//",StringComparison.Ordinal) || text.Any(char.IsControl) ||
                text.Split('/').Contains("..") || Regex.IsMatch(text, @"[a-z]:/|(?:^|/)(?:device|users)/|%(?:userprofile|appdata|localappdata)%",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
                root.Length > 0 && text.Contains(root,StringComparison.OrdinalIgnoreCase) ||
                userToken?.IsMatch(text) == true)
            { count++; return "[redacted]"; }
            if (text.Length <= 256) return text;
            return text[..(char.IsHighSurrogate(text[255]) ? 255 : 256)];
        }
        string? Maybe(string? s) => s == null ? null : Clean(s);
        var t = report.Target;
        return report with
        {
            StopReason = Clean(report.StopReason),
            Target = new(Clean(t.Executable),Clean(t.Sha256Prefix),Clean(t.Arch),t.ExitCode),
            LoadedModules = report.LoadedModules.Select(x => x with { Name = Clean(x.Name) }).ToArray(),
            MissingFiles = report.MissingFiles.Select(x => x with
                { RelativePath = Clean(x.RelativePath), NtStatus = Clean(x.NtStatus) }).ToArray(),
            ArchiveReads = report.ArchiveReads.Select(a => a with
            {
                RelativePath = Clean(a.RelativePath),
                Clusters = a.Clusters.Select(x => x with { Pattern = Clean(x.Pattern), Mode = Clean(x.Mode),
                    Caller = Clean(x.Caller), FilePrefixHex = Maybe(x.FilePrefixHex) }).ToArray()
            }).ToArray(),
            Warnings = report.Warnings.Select(Clean).ToArray(),
            Diagnostics = report.Diagnostics with
                { UnhandledException = Maybe(report.Diagnostics.UnhandledException), FilteredOutEvents = count }
        };
    }

    private static CoTraceReport Fit(CoTraceReport report, int budget)
    {
        // Re-measure between priorities: dropping a last cluster also drops
        // the archive envelope, which may already bring the report under budget.
        int excess;
        while ((excess = report.ToUtf8().Length - budget) > 0)
        {
            int removed = 0;
            void Drop<T>(T item, int cost = 1)
            {
                excess -= JsonSerializer.SerializeToUtf8Bytes(item,JsonSerializerOptions.Web).Length;
                removed += cost;
            }
            int m = report.LoadedModules.Length, w = report.Warnings.Length, f = report.MissingFiles.Length;
            var omit = new HashSet<CoTraceReadCluster>(ReferenceEqualityComparer.Instance);
            void DropClusters(Func<CoTraceReadCluster,bool> select)
            {
                var candidates = report.ArchiveReads.SelectMany(a => a.Clusters).Where(select).OrderBy(x => x.TotalBytes);
                foreach (var cluster in candidates)
                {
                    if (excess <= 0) break;
                    omit.Add(cluster);
                    Drop(cluster,cluster.ReadCount);
                }
            }
            while (excess > 0 && m > 0 && report.LoadedModules[m-1].IsSystem) Drop(report.LoadedModules[--m]);
            if (removed == 0) DropClusters(x => x.Pattern == "random-entries");
            if (removed == 0)
            {
                while (excess > 0 && w > 0) Drop(report.Warnings[--w]);
            }
            if (removed == 0)
            {
                while (excess > 0 && m > 0) Drop(report.LoadedModules[--m]);
            }
            if (removed == 0)
            {
                while (excess > 0 && f > 0) Drop(report.MissingFiles[--f]);
            }
            if (removed == 0) DropClusters(x => !Protected(x.Pattern));
            if (removed == 0) DropClusters(x => Protected(x.Pattern));
            if (removed == 0) throw new InvalidDataException("report-budget-exceeded");
            report = report with
            {
                LoadedModules = report.LoadedModules[..m], Warnings = report.Warnings[..w], MissingFiles = report.MissingFiles[..f],
                ArchiveReads = report.ArchiveReads.Select(a => a with
                {
                    Clusters = a.Clusters.Where(x => !omit.Contains(x)).Select((x,i) => x with { Index = i }).ToArray()
                }).Where(a => a.Clusters.Length != 0).ToArray(),
                Diagnostics = report.Diagnostics with { TruncatedEvents = report.Diagnostics.TruncatedEvents + removed }
            };
        }
        return report;
    }
}
