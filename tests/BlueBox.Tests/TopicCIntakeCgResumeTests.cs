using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeCommitTests
{
    private const string CgCatalog = ProjectCgResumeService.CatalogFile;

    private static void CgResumeTests(string root, Action<string, Action> test)
    {
        test("TASK-113 deferred catalog requires an explicit pair and resumes offline after reopen",
            () => CgSelection(root));
        test("TASK-113 individual host, resumed and external CG evidence survives reopen and rollback",
            () => SeedCgFixture(root, false, checkRoles: true));
        test("TASK-112 rollback refuses independent CG pages before any write, preserves later snapshots",
            () => CgRollbackBoundary(root));
        test("TASK-112 CG page reopens atomically at every rename and rejects a modified journal",
            () => CgRecovery(root));
        test("TASK-112 host CG patch keeps the active catalog and covers exactly its own stack",
            () => SeedCgFixture(root, true));
        test("TASK-112 same-package patches preserve distinct members, retries and rejection recovery",
            () => CgLedger(root));
        test("TASK-100 initial host catalog, filtered CG append, cancellation, resume, idempotence and preserved user edits",
            () => AppendCg(root));
        test("TASK-100 project CG rejects changed inputs and identity, and protects the volume floor",
            () => GuardCg(root));
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_100_CG_PROJECT") is { Length: > 0 } source)
            test("TASK-100 read-only four-input legacy copy, ev111ma to ev111ml verified pixel by pixel",
                () => ReplayCg(root, source));
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_100_DISCOVER") is { Length: > 0 } project)
            test("TASK-100 read-only full legacy plan discovery with existing image verification",
                () => DiscoverCg(root, project));
    }

    // Seed the project through the actual host intake so the first image and its provenance
    // are those of a normal co-extraction. The subsequent service receives the project only.
    internal static string CreateCgFixture(string root) => SeedCgFixture(root, false);

    private static string SeedCgFixture(string root, bool patch, bool defer = false, bool checkRoles = false)
    {
        var packet = Fixture(Area(root));
        var binding = packet.Binding;
        var host = new CoPimgStage();
        var script = packet.Batch.Members[0].Identity;
        var source = new CoHxTarget("demo", binding.Packages["demo"], script.ArchiveSha256, script.Archive);
        foreach (var row in packet.Batch.Members) host.RememberExtraction("fixture", source, row);
        string update = binding.Packages["patch"] = Path.Combine(binding.SourceRoot, "patch.xp3");
        File.WriteAllText(update, "synthetic patch");
        var sample = script with { Archive = "patch.xp3", ArchiveSha256 = SafeFiles.HashFile(update) };
        var target = new CoHxTarget("patch", update, sample.ArchiveSha256, sample.Archive);
        void Add(string path, byte[] bytes, int index, string magic)
        {
            var digest = SafeFiles.WriteNew(SafeFiles.Child(binding.StagingRoot, "extract/" + path), bytes);
            var id = sample with { OuterIndex = index, StoredName = path, ExpectedAdler32 = MappedPayload.Adler(bytes).ToString("X8") };
            host.RememberExtraction("fixture", target, new(id, "verified", bytes.Length, digest, id.ExpectedAdler32,
                magic, path, "outer-plain"));
        }
        string[] tags = ["first", "priority1", "priority2", .. Enumerable.Range(3, 9).Select(i => "extra" + i)];
        var map = string.Join("\n", tags.Select((tag, index) => $"{tag},event,seton,M{(char)('a' + index)}:base"));
        Add("event.pimg", TopicCComposePlanTests.Fixture("patch-extra"), 3, "PSB");
        Add("cglist.csv", Encoding.UTF8.GetBytes("thumb," + string.Join(',', tags)), 4, "CSV");
        Add("imagediffmap.csv", Encoding.UTF8.GetBytes(map), 5, "CSV");
        if (defer) Add("other/cglist.csv", "thumb,first,priority1"u8.ToArray(), 6, "CSV");
        var page = host.Compose(binding.StagingRoot, sample.EditionId, [source, target],
            new("invoke", "fixture", "first", ToolId: CoHxPlan.Compose, Scope: "staged", MaxImages: 1,
                CgListPath: defer ? null : "cglist.csv", DiffMapPath: defer ? null : "imagediffmap.csv"), 1L << 20, 16, default);
        var batch = host.Snapshot("fixture", sample.EditionId, [source, target]) with { Audit = packet.Batch.Audit };
        Require(defer ? page is { SelectionRequired: true, ComposedCount: 0 } :
            page is { ComposedCount: 1, RemainingPlans: 15 } && batch.Images.Single().CatalogTag == "first",
            $"Unexpected first page. {page.Status} {page.ComposedCount}/{page.RemainingPlans}");
        var receipt = new CoTaskCommitBridge(packet.Portable).Finish(binding, CoWritePolicy.CreateProject, false, batch, default);
        string path = binding.PlannedOutputRoot;
        Require(receipt is { Written: true, VoiceLinks: 1 } &&
            (defer ? receipt is { VerifiedImages: 0, PendingCgSelection.SharedMapPairs.Length: 2 } :
                receipt.VerifiedImages == 1 && File.Exists(SafeFiles.Child(path, CgCatalog))),
            "Missing host CG catalog. " + receipt.Status);
        if (checkRoles) CgRoles(root, path, packet.Portable);
        if (patch)
        {
            var next = host.Compose(binding.StagingRoot, sample.EditionId, [source, target],
                new("invoke", "fixture", "second", ToolId: CoHxPlan.Compose, Scope: "staged", MaxImages: 1,
                    CgListPath: "cglist.csv", DiffMapPath: "imagediffmap.csv"), 1L << 20, 16, default);
            Require(next.ComposedCount == 1, "Could not compose a second stack: " + next.Status);
            var delta = host.Snapshot("fixture", sample.EditionId, [source, target]) with { Audit = null };
            var second = binding with { ProjectRoot = path, ProjectId = receipt.ProjectId };
            CgAppendBoundary(second, packet.Portable, delta);
        }
        // The extraction and source trees are not part of the project and cannot be used to resume.
        Directory.Move(binding.StagingRoot, binding.StagingRoot + "-offline");
        Directory.Move(binding.SourceRoot, binding.SourceRoot + "-offline");
        return path;
    }

    private sealed class CgReports(Action<CgResumeProgress> observe) : IProgress<CgResumeProgress>
    {
        public void Report(CgResumeProgress value) => observe(value);
    }

    private static void AppendCg(string root)
    {
        string path = CreateCgFixture(root);
        var before = ProjectRepository.Open(path);
        var line = before.Lines.Single();
        CoExtractionProject.ApplyTranslation(line, "用户翻译", "manual");
        CoExtractionProject.ApplySpeaker(line, "用户角色", "manual");
        CoExtractionProject.Save(before, default);
        string rules = Path.Combine(path, OrganizeRules.FileName);
        File.WriteAllText(rules, """{"schemaVersion":1,"categoryFolders":{"其他音频":"保留音频"}}""");
        OrganizeRules.ValidateFile(rules, path);
        var edited = DigestIndexes(path);
        var info = ProjectCgResumeService.Inspect(path);
        Require(info is { Completed: 1, Remaining: 15, EstimatedBytes: > 0, FreeBytes: > 0 },
            "Project reopened without the pending catalog or volume estimate.");
        var first = ProjectCgResumeService.Resume(path, "priority", maxImages: 1, autoContinue: false);
        var second = ProjectCgResumeService.Resume(path, "priority", maxImages: 1);
        var priority = ProjectRepository.Open(path);
        Require(first is { Added: 1, Remaining: 14 } && second is { Added: 1, Remaining: 13 } &&
            priority.Assets.Where(a => !before.Assets.Any(old => old.Id == a.Id))
                .Select(a => Path.GetFileNameWithoutExtension(a.Name)).Order().SequenceEqual(["priority1", "priority2"]),
            "Prefix filter appended an unrelated stack, consumed a repeat, or missed a requested tag.");
        using var pause = new CancellationTokenSource();
        var steps = new List<CgResumeProgress>();
        var stopped = ProjectCgResumeService.Resume(path, maxImages: 2, progress: new CgReports(step =>
        {
            steps.Add(step);
            // One image has already been staged in batch two; only batch one may survive.
            if (step is { Added: 2, BatchCompleted: 1, Verifying: false }) pause.Cancel();
        }), token: pause.Token);
        var partial = ProjectRepository.Open(path);
        var covered = partial.Document.CoExtraction!.HostEvidence!.CgCoverage!;
        Require(stopped is { Status: "cancelled", Added: 2, Remaining: 11 } &&
            steps.Any(s => s.Verifying) && steps.Any(s => s.BatchTotal == 2 && s.BatchCompleted > 0) &&
            !Directory.EnumerateFiles(path, "*.part", SearchOption.AllDirectories).Any() &&
            covered.UniqueImages == 3 + stopped.Added && covered.RemainingPlans == 13 - stopped.Added &&
            partial.Assets.Count == priority.Assets.Count + stopped.Added,
            "Cancellation did not retain exactly the committed images and counters.");
        var finished = ProjectCgResumeService.Resume(path, maxImages: 2);
        var project = ProjectRepository.Open(path);
        _ = new ProjectBrowseView(project, default);
        var cards = project.Assets.Where(a => a.BrowseCategory == "CG").ToArray();
        Require(finished is { Status: "completed", Remaining: 0, Completed: 16 } &&
            finished.Added == stopped.Remaining && cards.Length == 16 &&
            cards.All(a => a.CanPreview && PsbPimgComposer.Reopen(a.RawPath, 2, 2).FileSha256 == a.Sha256) &&
            project.Assets.Select(a => a.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() == project.Assets.Count &&
            project.Document.CoExtraction!.HostEvidence!.CgCoverage is { UniqueImages: 16, RemainingPlans: 0 },
            "Completed CGs were missing, duplicated, unverified or not visible in the CG group.");
        var hashes = DigestIndexes(path);
        using var groups = JsonDocument.Parse(File.ReadAllBytes(SafeFiles.Child(path, "分类索引.json")));
        var indexed = groups.RootElement.GetProperty("CG").EnumerateArray()
            .Select(item => item.GetProperty("name").GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var appended = cards.Where(a => before.Assets.All(old => old.Id != a.Id)).ToArray();
        Require(appended.Length == 15 && appended.All(a => indexed.Contains(a.Name) &&
            SafeFiles.HashFile(SafeFiles.Child(path, ProjectOrganizer.Folder + "/CG/" + Path.GetFileName(a.Name))) == a.Sha256),
            "Published assets are absent from the category index or organized CG directory.");
        Require(hashes[2] == edited[2] && hashes[4] == edited[4] &&
            project.Lines.Single() is { Speaker: "用户角色", Translation: "用户翻译", VoicePaths.Count: 1 } &&
            before.Assets.All(a => project.Assets.Single(now => now.Id == a.Id).Sha256 == a.Sha256 &&
                SafeFiles.HashFile(a.RawPath) == a.Sha256), "A user edit, voice link, rule or original changed.");
        var replay = ReplayWithoutWrites(project, null, 16);
        DataJson.Save(Path.Combine(root, "task100-cg-resume.json"), new
        {
            synthetic = true, info, first, second, stopped, progressReports = steps.Count, finished, replay,
            uniqueCg = cards.Length, indexedAndOrganized = appended.Length, interruptedBatchPartFiles = 0,
            originalsChecked = before.Assets.Count, dialogueAndRulesUnchanged = true
        });
    }

    private static CgResumeResult ReplayWithoutWrites(ProjectSession project, string? tag, int expected)
    {
        var files = project.Assets.Select(a => a.RawPath).Concat(Indexes.Append(CgCatalog)
            .Select(index => SafeFiles.Child(project.Root, index))).Where(File.Exists).ToArray();
        var times = files.Select(File.GetLastWriteTimeUtc).ToArray();
        var before = DigestIndexes(project.Root);
        var repeat = ProjectCgResumeService.Resume(project.Root, tag);
        Require(repeat is { Added: 0, AddedBytes: 0 } && repeat.Reused == expected &&
            times.SequenceEqual(files.Select(File.GetLastWriteTimeUtc)) && before.SequenceEqual(DigestIndexes(project.Root)),
            $"Re-run changed existing files or miscounted reuse ({repeat.Status}, {repeat.Reused}/{expected}).");
        return repeat;
    }

    private static void GuardCg(string root)
    {
        string path = CreateCgFixture(root);
        var project = ProjectRepository.Open(path);
        var before = DigestIndexes(path);
        void MustRefuse(string? expectedId = null)
        {
            try { ProjectCgResumeService.Resume(path, expectedProjectId: expectedId); }
            catch (Exception error) when (error is InvalidDataException or IOException)
            {
                Require(before.SequenceEqual(DigestIndexes(path)), "Refused CG operation changed indexes.");
                return;
            }
            throw new InvalidOperationException("Untrusted CG input accepted.");
        }
        MustRefuse("different-project");
        // Deny replacement of the last file after the earlier index and image renames.
        // A failed publish must restore all old bytes, including the organized copies.
        string[] Snapshot() => Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(f => Path.GetRelativePath(path, f) + "=" + SafeFiles.HashFile(f)).ToArray();
        var files = Snapshot();
        using (File.OpenRead(project.ProjectFile)) MustRefuse();
        Require(files.SequenceEqual(Snapshot()), "A late write failure left partial CG outputs or changed existing files.");
        string[] tamper = ["extract/event.pimg", "extract/cglist.csv", "extract/imagediffmap.csv",
            project.Assets.Single(a => a.Id.StartsWith("composed/", StringComparison.Ordinal)).Id];
        foreach (string file in tamper.Select(id => project.Assets.Single(a => a.Id == id).RawPath)
            .Append(SafeFiles.Child(path, CgCatalog)))
        {
            var bytes = File.ReadAllBytes(file);
            try
            {
                bytes[^1] ^= 1;
                File.WriteAllBytes(file, bytes);
                MustRefuse();
            }
            finally
            {
                bytes[^1] ^= 1;
                File.WriteAllBytes(file, bytes);
            }
        }
        var old = ProjectCgResumeService.VolumeProbe.Value;
        try
        {
            ProjectCgResumeService.VolumeProbe.Value = _ => new("test-volume", CoCommitIo.DefaultFloor - 1, 4096);
            var watch = Stopwatch.StartNew();
            var low = ProjectCgResumeService.Resume(path);
            Require(low is { Status: "disk-space-low", Added: 0, AddedBytes: 0 } &&
                watch.Elapsed < TimeSpan.FromSeconds(5) && before.SequenceEqual(DigestIndexes(path)) &&
                ProjectRepository.Open(path).Assets.Count == project.Assets.Count, "Slow, missing or destructive disk refusal.");
            DataJson.Save(Path.Combine(root, "task100-cg-guards.json"), new
            {
                synthetic = true, rejectedChangedInputCount = tamper.Length + 1, wrongProjectRejected = true,
                lockedHeaderRollback = true, unchangedFiles = files.Length,
                low.Status, low.AddedBytes, floor = CoCommitIo.DefaultFloor, elapsedMs = watch.ElapsedMilliseconds
            });
        }
        finally { ProjectCgResumeService.VolumeProbe.Value = old; }
    }
}
