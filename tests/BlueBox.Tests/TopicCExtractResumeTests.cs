using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static class TopicCExtractResumeTests
{
    private const int Files = 16, Bytes = 4 << 20;
    private static readonly string FileHash = new('A', 64);

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-084 one card, two Hx archives and plain XP3, same-name identities, exact replay and zero-cost rerun",
            () => Scenario(root, "edition", Edition, multi: true));
        test("TASK-084 member selectors, hash-preserving tamper repair and stable identity across name changes",
            () => Scenario(root, "repair", Repair));
        test("TASK-084 byte budget stops at a verified checkpoint and rechecks it without charging",
            () => Scenario(root, "byte-budget", Budget, bytes: 6));
        test("TASK-084 file budget stops at a verified checkpoint and rechecks it without charging",
            () => Scenario(root, "file-budget", Budget, files: 1));
        test("TASK-085 patch flags preserve verified local identity and exact streamed bytes", () =>
            Scenario(root, "wide-local", s =>
            {
                var reply = s.Call("wide", "member", index: 1);
                Require(reply.Ok && Summary(reply) is { ExtractedCount: 1, FailedCount: 0 },
                    "Local patch member failed: " + reply.Code);
                var row = s.Rows().Single();
                byte[] expected = Task024ProjectTests.Picture(37);
                Require(row is { Status: "verified", Identity: { ArchiveSlot: 0, FilterFlag: 1, OuterIndex: 1 } } &&
                    row.ActualAdler32 == MappedPayload.Adler(expected).ToString("X8") &&
                    File.ReadAllBytes(SafeFiles.Child(s.Extract, row.RelativePath)).SequenceEqual(expected),
                    "Extension flags changed local slot selection or the extracted bytes.");
            }));
        foreach (var (variant, error) in new[] { ("tag", "mac-mismatch"), ("foreign-slot", "unresolved-mapping"),
            ("signed-foreign-slot", "unresolved-mapping"), ("wide-foreign-slot", "unresolved-mapping"),
            ("wide-out-of-range", "member-out-of-range"), ("wide-duplicate", "ambiguous-member"),
            ("wide-damaged-member", "adler-mismatch"),
            ("broken-segment", "corrupt-segment"), ("damaged-member", "adler-mismatch") })
        {
            test($"TASK-084 {variant} produces no successful receipt, published file or budget debit",
                () => Scenario(root, variant, s => Reject(s, error)));
        }
    }

    private sealed record Session(CoTaskPolicy Task, string Stage, string Source)
    {
        internal string Extract => Path.Combine(Stage, "extract");
        internal string Manifest => Path.Combine(Stage, "co-extract-manifest.jsonl");
        internal CoHxReceipt[] Rows() => !File.Exists(Manifest) ? [] : File.ReadLines(Manifest)
            .Select(line => JsonSerializer.Deserialize<CoHxReceipt>(line, CoTaskWire.Json)!).ToArray();
        internal CoTaskReply Call(string id, string scope, string? package = "alpha", int? index = null,
            string? hash = null, string? name = null, bool? names = null, int? limit = null) =>
            Task.HandleAsync(new("invoke", Task.TaskId, id, package, CoHxPlan.Extract, Scope: scope, MemberIndex: index,
                FileHash: hash, StoredName: name, MaxMembers: limit, UseHxNames: names)).GetAwaiter().GetResult();
    }

    private static void Scenario(string root, string variant, Action<Session> run, bool multi = false,
        long bytes = Bytes, int files = Files)
    {
        string folder = Path.Combine(root, "resume-" + variant);
        string source = Directory.CreateDirectory(Path.Combine(folder, "source")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(folder, "stage")).FullName;
        string component = Path.Combine(source, "holder.exe");
        File.WriteAllText(component, "offline fixture only");
        File.WriteAllBytes(Path.Combine(stage, "drip_program.json"), TopicCDripTests.CreateJson());
        var paths = new Dictionary<string, string> { ["alpha"] = Path.Combine(source, "alpha.xp3") };
        Task067Xp3ModernTests.WriteCoHx(paths["alpha"], Task024ProjectTests.Picture(37), 0, variant);
        if (multi)
        {
            paths["beta"] = Path.Combine(source, "beta.xp3");
            paths["plain"] = Path.Combine(source, "unencrypted.xp3");
            Task067Xp3ModernTests.WriteCoHx(paths["beta"], Task024ProjectTests.Picture(51), 1, "valid-1");
            Task067Xp3ModernTests.WriteCoPackedPlain(paths["plain"]);
        }
        var original = paths.Values.ToDictionary(path => path, path => SafeFiles.HashFile(path));
        var binding = new CoTaskBinding("scan", Guid.NewGuid().ToString("N"), "", "", source, 0, "task084-test",
            "", stage, paths, [CoHxPlan.Extract], new(TimeSpan.FromMinutes(2), 16, bytes, files, 2))
        {
            Components = new() { [CoHxPlan.Component] = component },
            HxPlan = new(new string('B', 32), new string('C', 64), SafeFiles.HashFile(component), [.. paths.Keys])
        };
        string workerDir = Environment.GetEnvironmentVariable("BLUEBOX_COWORKER_DIR")
            ?? Path.Combine(AppContext.BaseDirectory, "tools", "co-worker");
        using var worker = new CoWorkerHost(workerDir, stage);
        using var task = new CoTaskPolicy(binding, worker);
        Require(task.Decide(true, [.. paths.Keys], [CoHxPlan.Extract], CoWritePolicy.StageOnly, false,
            [CoHxPlan.Component]), "Multi-package card rejected.");
        var session = new Session(task, stage, source);
        worker.SetProfileConsent(true);
        run(session);
        worker.SetProfileConsent(false);
        Require(worker.ProfileInitializations == 1 && worker.ActualProcessStartCount == 0 && worker.ProfileRegistrationCount == 0 &&
            task.Snapshot().Counters is { UserDecisionCount: 1, ExtraConsentPromptCount: 0, RegisterCount: 0 } &&
            original.All(kv => SafeFiles.HashFile(kv.Key) == kv.Value) &&
            !Directory.EnumerateFiles(stage, "*.part", SearchOption.AllDirectories).Any() &&
            !Directory.EnumerateFiles(stage, "manifest.json", SearchOption.AllDirectories).Any(),
            "Stage-only extraction leaked resources, changed inputs, reloaded the profile or repeated a decision.");
    }

    private static CoHxExtractSummary Summary(CoTaskReply reply) =>
        reply.Step?.HxExtract ?? throw new InvalidDataException("Missing extraction receipt: " + reply.Code);

    private static void Edition(Session s)
    {
        var initial = s.Call("all", "edition", null);
        var summary = Summary(initial);
        var rows = s.Rows().Where(row => row.Status == "verified").ToArray();
        Require(initial.Ok && summary is { ExtractedCount: 6, FailedCount: 0, UnresolvedCount: 0, Packages.Count: 3 } &&
            summary.Packages.Single(p => p.Archive == "alpha.xp3") is { OuterEntryCount: 2, MappedCount: 1,
                PlainCount: 1, BootstrapSkippedCount: 0, ExtractedCount: 2 } &&
            summary.Packages.Single(p => p.Archive == "beta.xp3") is { OuterEntryCount: 3, MappedCount: 1,
                ProtectedCount: 1, PlainCount: 2, BootstrapSkippedCount: 1, ExtractedCount: 2 } &&
            summary.Packages.Single(p => p.Archive == "unencrypted.xp3") is { OuterEntryCount: 2,
                ChecksumSource: "zlib-trailers", ProtectedCount: 0, PlainCount: 2, ExtractedCount: 2 } &&
            summary.NameSources.GetValueOrDefault("outer-plain") == 4 &&
            summary.NameSources.GetValueOrDefault("anonymous") == 2 &&
            summary.MagicCounts.GetValueOrDefault("PNG") == 2 && rows.Length == 6,
            $"Bad edition receipt: {initial.Code}, {summary.Status}, {summary.ExtractedCount} extracted.");
        Require(rows.Select(r => r.Identity).Distinct().Count() == 6 &&
            rows.Select(r => r.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 6 &&
            rows.Single(r => r.Collision) is { OriginalResolvedPath: "notice.txt" } renamed &&
            renamed.RelativePath.StartsWith("notice__idx0_", StringComparison.Ordinal) &&
            rows.Any(r => r.RelativePath == "notice.txt"), "Same-name members were merged, overwritten or mislabeled.");
        foreach (var row in rows)
        {
            string path = SafeFiles.Child(s.Extract, row.RelativePath);
            byte[] expected = row.Identity.StoredName switch
            {
                "notice.txt" => "notice"u8.ToArray(),
                "sample.bin" => Task024ProjectTests.Picture(row.Identity.Archive == "alpha.xp3" ? (byte)37 : (byte)51),
                "piece.txt" => "hello, world"u8.ToArray(),
                "other.txt" => "untouched"u8.ToArray(),
                _ => throw new InvalidDataException("Unexpected member.")
            };
            Require(row.Identity.ArchiveSha256 == SafeFiles.HashFile(SafeFiles.Child(s.Source, row.Identity.Archive)) &&
                row.Identity.ExpectedAdler32 == MappedPayload.Adler(expected).ToString("X8") &&
                row.OuterAdler32 == (row.Identity.Archive == "unencrypted.xp3" ? "00000000" : row.ActualAdler32) &&
                row.ActualAdler32 == row.Identity.ExpectedAdler32 && row.Sha256 == SafeFiles.HashFile(path) &&
                File.ReadAllBytes(path).SequenceEqual(expected), "Original identity and verified output disagree.");
        }
        long bytes = rows.Sum(row => row.Bytes);
        Require(bytes == summary.BytesWritten && s.Task.Snapshot().BytesLeft == Bytes - bytes &&
            s.Task.Snapshot().FilesLeft == Files - 6 && File.Exists(Path.Combine(s.Stage, summary.Summary)),
            "The first run did not charge exactly its published files.");
        string wire = JsonSerializer.Serialize(initial, CoTaskWire.Json);
        Require(!wire.Contains(Path.GetPathRoot(s.Stage)![..2], StringComparison.OrdinalIgnoreCase) &&
            JsonSerializer.Deserialize<CoTaskReply>(wire, CoTaskWire.Json)?.Step?.HxExtract?.ExtractedCount == 6,
            "Wire reply leaked the drive or lost the extraction receipt.");

        string checkpoint = SafeFiles.HashFile(s.Manifest);
        var replay = s.Call("all", "edition", null);
        Require(replay.Step == initial.Step && SafeFiles.HashFile(s.Manifest) == checkpoint &&
            s.Task.Snapshot().Counters.ToolCallCount == 1 && s.Call("all", "package").Code == "call-id-conflict",
            "Replayed call ID wrote to the manifest or accepted a changed request.");
        // Once verified, the profile must remain bound to this task without reading the external file again.
        File.WriteAllText(Path.Combine(s.Stage, "drip_program.json"), "{}");
        var rerun = s.Call("rerun", "edition", null);
        Require(rerun.Ok && Summary(rerun) is { ExtractedCount: 0, SkippedExistingCount: 6, BytesWritten: 0 } &&
            s.Task.Snapshot().BytesLeft == Bytes - bytes && s.Task.Snapshot().FilesLeft == Files - 6 &&
            Directory.EnumerateFiles(s.Extract, "*", SearchOption.AllDirectories).Count() == 6,
            "New invocation did not reuse the six independent, verified checkpoints.");
        DataJson.Save(Path.Combine(Path.GetDirectoryName(s.Stage)!, "edition.json"), new { initial, rerun });
    }

    private static void Repair(Session s)
    {
        var first = s.Call("one", "member", index: 1);
        var receipt = s.Rows().Single(r => r.Status == "verified");
        Require(first.Ok && receipt.Identity is { OuterIndex: 1, StoredName: "sample.bin" } &&
            receipt.Identity.FileHash == FileHash && receipt.RelativePath == "alpha/000001_AAAAAAAA.png",
            "Member index did not retrieve the expected anonymous identity.");
        File.WriteAllText(Path.Combine(s.Stage, "HxNames.lst"), $"122436485A6C7E80:pictures\n{FileHash}:replacement.png\n");
        var again = s.Call("byhash", "member", hash: FileHash, names: true);
        Require(again.Ok && Summary(again) is { SkippedExistingCount: 1, BytesWritten: 0 },
            "A changed display name caused a second write of the same member.");
        string path = SafeFiles.Child(s.Extract, receipt.RelativePath);
        byte[] changed = File.ReadAllBytes(path);
        // Preserve both Adler sums using adjacent deltas +1,-2,+1. Only the old SHA-256 catches this edit.
        changed[0]++; changed[1] -= 2; changed[2]++;
        Require(MappedPayload.Adler(changed).ToString("X8") == receipt.ActualAdler32, "Invalid collision fixture.");
        File.WriteAllBytes(path, changed);
        var repaired = s.Call("byname", "member", name: "sample.bin");
        Require(repaired.Ok && Summary(repaired).ExtractedCount == 1 &&
            s.Rows().Any(row => row.Identity == receipt.Identity && row.ReplacedCorrupt && row.Sha256 == receipt.Sha256) &&
            File.ReadAllBytes(path).SequenceEqual(Task024ProjectTests.Picture(37)) &&
            s.Task.Snapshot().BytesLeft == Bytes - 2 * receipt.Bytes && s.Task.Snapshot().FilesLeft == Files - 2,
            "An equal-length Adler collision bypassed SHA-256 or was not repaired and charged.");
        var done = s.Call("finishpackage", "package");
        Require(done.Ok && Summary(done) is { ExtractedCount: 1, SkippedExistingCount: 1, BytesWritten: 6 },
            "Package completion failed to reuse the repaired member.");
        // Simulate an interrupt during append, keeping the last complete line intact.
        File.AppendAllText(s.Manifest, "{\"identity\":");
        var resumed = s.Call("resume", "package", limit: 1);
        Require(resumed.Ok && Summary(resumed) is { SampleLimited: true, SkippedExistingCount: 1, BytesWritten: 0 } &&
            s.Rows().Any(row => row.Identity == receipt.Identity && row.ReplacedCorrupt),
            "A torn final line destroyed a completed checkpoint or defeated maxMembers.");
    }

    private static void Budget(Session s)
    {
        var before = s.Task.Snapshot();
        var partial = s.Call("limited", "package");
        var charged = s.Task.Snapshot();
        Require(!partial.Ok && Summary(partial) is { Status: "budget-exceeded", ExtractedCount: 1, BytesWritten: 6 } &&
            charged.BytesLeft == before.BytesLeft - 6 && charged.FilesLeft == before.FilesLeft - 1 &&
            File.ReadAllText(Path.Combine(s.Extract, "notice.txt")) == "notice" &&
            Directory.EnumerateFiles(s.Extract, "*", SearchOption.AllDirectories).Count() == 1,
            "Budget stop discarded the checkpoint or charged the failed member.");
        var retry = s.Call("retry", "member", name: "notice.txt");
        Require(retry.Ok && Summary(retry) is { SkippedExistingCount: 1, ExtractedCount: 0, BytesWritten: 0 } &&
            s.Task.Snapshot().BytesLeft == charged.BytesLeft && s.Task.Snapshot().FilesLeft == charged.FilesLeft,
            "Existing member required a write reservation when budget was exhausted.");
    }

    private static void Reject(Session s, string error)
    {
        var reply = s.Call("reject", "member", index: 1);
        var summary = Summary(reply);
        if (error == "adler-mismatch")
            Require(summary.FailedMembers is [{ OuterIndex: 1, Status: "adler-mismatch" }] &&
                !summary.FailedMembersTruncated, "TASK-113 the single-member receipt lost its authenticated rejection.");
        Require(!reply.Ok && (summary.StatusCounts.GetValueOrDefault(error) == 1 || summary.Status == error) &&
            (error != "unresolved-mapping" || summary.UnresolvedCount == 1) &&
            summary is { ExtractedCount: 0, BytesWritten: 0 } &&
            (!Directory.Exists(s.Extract) || !Directory.EnumerateFiles(s.Extract, "*", SearchOption.AllDirectories).Any()) &&
            s.Rows().All(row => row.Status is not ("verified" or "skipped-existing")) &&
            s.Task.Snapshot() is { BytesLeft: Bytes, FilesLeft: Files },
            $"Unsafe or incorrect result for {error}, got {reply.Code}, {summary.Status}.");
    }
}

internal static partial class Task067Xp3ModernTests
{
    // Plain XP3 variant where the directory uses zero as a placeholder for every entry.
    internal static void WriteCoPackedPlain(string path, params (string Name, byte[] Data)[] supplied)
    {
        using var file = new BinaryWriter(File.Create(path));
        file.Write(Convert.FromHexString("5850330D0A200A1A8B6701"));
        file.Write(0L);
        using var data = new MemoryStream();
        using var directory = new BinaryWriter(data);
        if (supplied.Length == 0)
        {
            Add("piece.txt", ["hello, "u8.ToArray(), "world"u8.ToArray()]);
            Add("other.txt", ["untouched"u8.ToArray()]);
        }
        else foreach (var (name, bytes) in supplied) Add(name, [bytes]);
        long position = file.BaseStream.Position;
        file.Write((byte)0);
        file.Write(data.Length);
        file.Write(data.ToArray());
        file.BaseStream.Position = 11;
        file.Write(position);

        void Add(string name, byte[][] parts)
        {
            byte[][] packed = parts.Select(Zlib).ToArray();
            long offset = file.BaseStream.Position;
            foreach (byte[] part in packed) file.Write(part);
            WriteChunk(directory, "File", body =>
            {
                WriteChunk(body, "info", info =>
                {
                    info.Write(0u);
                    info.Write(parts.Sum(part => part.LongLength));
                    info.Write(packed.Sum(part => part.LongLength));
                    info.Write((ushort)name.Length);
                    info.Write(Encoding.Unicode.GetBytes(name));
                });
                WriteChunk(body, "segm", seg =>
                {
                    for (int i = 0; i < parts.Length; i++)
                    {
                        seg.Write(1u);
                        seg.Write(offset);
                        seg.Write(parts[i].LongLength);
                        seg.Write(packed[i].LongLength);
                        offset += packed[i].LongLength;
                    }
                });
                WriteChunk(body, "adlr", sum => sum.Write(0u));
            });
        }
    }
}
