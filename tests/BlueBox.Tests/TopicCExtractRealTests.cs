using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCExtractTests
{
    // Hash pins belong only to the opt-in acceptance fixture, never the reader.
    private static readonly Dictionary<string, string> Expected = new()
    {
        ["uipsd"] = "5001ACF6692B1C8794402316E5FC22F015EF450643DC7D662BAE58B31BA1DAA1",
        ["scn"] = "9C0EC9E1360A284C0035102B7211E124EC4FF43D1A5A93D5F4C01AEAA5BAB8D0",
        ["unencrypted"] = "1BDF9CD12D46DA1A72E0B0C9396716A0582EE071F7DDE8A6C4D4FD9D7DCEACFE",
        ["evimage"] = "9C6611EA99BDEE9925CCCB6782A9D9403CE30C9EAA3415CC3525E2AFC8E12C1F"
    };

    static partial void RunControlled(string root, Action<string, Action> test)
    {
        string? folder = Environment.GetEnvironmentVariable("BLUEBOX_TEST_C03_ANGELS_JP");
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_C05_ALLOW_REAL") != "1" ||
            string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            Console.WriteLine("SKIP TASK-084 controlled samples (requires BLUEBOX_TEST_C05_ALLOW_REAL=1 and Angels JP)");
            return;
        }

        string? stella = Environment.GetEnvironmentVariable("BLUEBOX_TEST_TASK067_REAL");
        if (string.IsNullOrWhiteSpace(stella) || !Directory.Exists(stella))
            Console.WriteLine("SKIP TASK-084 Stella (sample unavailable)");
        else test("TASK-084 official Stella never enters co-extraction", () =>
        {
            var report = KirikiriEditionInventory.Inspect(stella);
            string stage = Path.Combine(root, "stella-c05");
            using var worker = new CoWorkerHost(Worker, stage);
            var binding = Binding(report.ResolvedRoot, stage,
                new() { ["evimage"] = Path.Combine(report.ResolvedRoot, "evimage.xp3") }) with { Tools = ["mock-inspect"] };
            var prepared = CoHxPlan.Prepare(binding, report, default, out var error);
            DataJson.Save(Path.Combine(root, "control.json"), new { report.EditionId, report.RecommendedRoute,
                report.Packages, specialized = prepared.HxPlan != null, worker.ActualProcessStartCount,
                worker.ProfileRegistrationCount, worker.ProfileInitializations });
            Require(ReferenceEquals(prepared, binding) && error == null && prepared.HxPlan == null &&
                report.RecommendedRoute == "normal-readonly" && report.Packages.Length == 11 &&
                report.Packages.All(p => p.Stage == "official-profile-matched") &&
                worker.ActualProcessStartCount == 0 && !Directory.Exists(stage), "Unexpected special route.");
        });
        test("TASK-084 Angels JP: one grant and one isolated derivation for four packages and full checkpoint replay",
            () => ControlledEdition(root, folder));
    }

    private static void ControlledEdition(string root, string folder)
    {
        var before = TopicCIsolationTests.ReadProfiles();
        Require(before is { Packages: 0, Mappings: 0 } && TopicCIsolationTests.WorkerIds().Length == 0,
            "Isolation baseline is not clean.");
        var report = KirikiriEditionInventory.Inspect(folder);
        string stage = SafeFiles.Child(root, "angels-" + Guid.NewGuid().ToString("N"));
        AgentPaths.KeepDisjoint(report.ResolvedRoot, stage);
        var paths = Expected.Keys.ToDictionary(id => id, id => Path.Combine(report.ResolvedRoot, id + ".xp3"));
        Require(report.EditionId == "DCDAC6A2D2D9AE91B16EEF842824622D" &&
            paths.All(kv => SafeFiles.HashFile(kv.Value) == Expected[kv.Key]), "Unexpected acceptance sample.");
        var binding = CoHxPlan.Prepare(Binding(report.ResolvedRoot, stage, paths) with { Tools = ["mock-inspect"] },
            report, default, out var diagnostic);
        Require(!Directory.Exists(stage) && binding.Tools.Contains(CoHxPlan.Extract) && binding.HxPlan is
            { BootstrapSha256: "236966CECBE545A115C6DBB60AE569104204ACE2433E0F507FA6091809CD8EE5",
              SourceSha256: "FF58C3677A7C7D586475032A9B4F248C6079D373C81F9BD4DFB0850FB75B2BF7",
              Packages.Length: 4 }, "Unapproved component or package " + diagnostic);
        try
        {
            using var worker = new CoWorkerHost(Worker, stage);
            Require(worker.AvailabilityError == null, worker.AvailabilityError ?? "Missing worker.");
            using var task = new CoTaskPolicy(binding, worker);
            Require(task.Decide(true, [.. paths.Keys], [CoHxPlan.Extract], CoWritePolicy.StageOnly, false,
                [CoHxPlan.Component]), "Task card rejected.");
            // Apply a single aggregate cap in the explicit selection order. Fail closed if the inventory has changed.
            int[] expected = [136, 118, 252, 1];
            int[] outer = [137, 119, 252, 106];
            int[] protectedCounts = [136, 118, 0, 105];
            Require(paths.Keys.Select(id => report.Packages.Single(p => p.RelativePath == id + ".xp3").Entries)
                .SequenceEqual(outer), "Unexpected inventory.");
            worker.SetProfileConsent(true);
            var first = Invoke(task, "four-packages", limit: expected.Sum());
            var replay = first.Ok ? Invoke(task, "resume", limit: expected.Sum()) : null;
            worker.SetProfileConsent(false);
            var done = task.HandleAsync(new("finish", task.TaskId)).GetAwaiter().GetResult();
            var after = TopicCIsolationTests.ReadProfiles();
            var remaining = TopicCIsolationTests.WorkerIds();
            var initial = first.Step?.HxExtract;
            var repeated = replay?.Step?.HxExtract;
            string manifest = Path.Combine(stage, "co-extract-manifest.jsonl");
            CoHxReceipt[] rows = File.Exists(manifest) ? File.ReadLines(manifest)
                .Select(line => JsonSerializer.Deserialize<CoHxReceipt>(line, CoTaskWire.Json)!).ToArray() : [];
            var proofs = rows.Where(r => r.Status == "verified").ToArray();
            string extract = Path.Combine(stage, "extract");
            var large = proofs.SingleOrDefault(r => r.Identity is { Archive: "evimage.xp3", OuterIndex: 1 });
            int rehashed = proofs.Count(row =>
            {
                using var file = File.OpenRead(SafeFiles.CheckProjectPath(extract, SafeFiles.Child(extract, row.RelativePath)));
                return file.Length == row.Bytes && row.ActualAdler32 == row.Identity.ExpectedAdler32 &&
                    SafeFiles.HashStream(file, default) == row.Sha256;
            });
            var probes = Xp3HxNameResolver.BuiltIns.Select(name => new { name,
                fileHits = initial?.Packages.Sum(p => p.CandidateFileHits.GetValueOrDefault(name)),
                pairHits = initial?.Packages.Sum(p => p.CandidatePairHits.GetValueOrDefault(name)) }).ToArray();
            int parts = Directory.Exists(stage) ? Directory.GetFiles(stage, "*.part", SearchOption.AllDirectories).Length : 0;
            DataJson.Save(Path.Combine(root, "real.json"), new { report.EditionId, first.Ok, first.Code,
                worker.WorkerSha256, worker.IsolationMode, worker.ActualProcessStartCount, worker.ProfileRegistrationCount,
                worker.ProfileInitializations, worker.LastDerivation, before, after, remaining, parts, initial, repeated,
                task = done.Task?.Counters, done.Task?.BytesLeft, done.Task?.FilesLeft, probes, large, rehashed,
                distinct = proofs.Select(p => p.Identity).Distinct().Count(),
                distinctPaths = proofs.Select(p => p.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                failures = rows.Where(r => r.Status is not ("verified" or "skipped-existing")).Take(12),
                proofHashes = proofs.Select(p => new { p.Identity.Archive, p.Identity.OuterIndex, p.Bytes, p.OuterAdler32,
                    p.ActualAdler32, p.Sha256, p.NameSource, p.Magic, p.Collision }) });
            Require(before == after && remaining.Length == 0 && parts == 0 && worker.ActualProcessStartCount == 1 &&
                worker.ProfileRegistrationCount == 1 && worker.ProfileInitializations == 1 &&
                worker.IsolationMode == "appcontainer-zero-cap", "Isolation, cleanup or worker reuse failure.");
            Require(first.Ok && replay?.Ok == true && done.Ok && initial is
                { ExtractedCount: 507, SampleLimited: true, UnresolvedCount: 0, FailedCount: 0 } &&
                initial.Packages.Select(p => p.OuterEntryCount).SequenceEqual(outer) &&
                initial.Packages.Select(p => p.ProtectedCount).SequenceEqual(protectedCounts) &&
                initial.Packages.Select(p => p.MappedCount).SequenceEqual(protectedCounts) &&
                initial.Packages.Select(p => p.ExtractedCount).SequenceEqual(expected) &&
                repeated is { SkippedExistingCount: 507, ExtractedCount: 0, BytesWritten: 0, FailedCount: 0 } &&
                done.Task?.Counters is { UserDecisionCount: 1, ExtraConsentPromptCount: 0, RegisterCount: 0 } &&
                done.Task.BytesLeft == binding.Budget.MaxBytes - initial.BytesWritten && done.Task.FilesLeft == 493,
                $"Edition or replay failed: {first.Code}/{replay?.Code}, {initial?.Status}, {initial?.ExtractedCount}.");
            Require(rehashed == 507 && proofs.Select(p => p.Identity).Distinct().Count() == 507 &&
                proofs.Select(p => p.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 507 &&
                large is { Bytes: 57215949, Magic: "PSB", ActualAdler32: "B6270B5A",
                    Sha256: "43A1B12D31BA46706C870B85EBC6938A3FDD2777C9DAAFE8404ACBE1A167AC3E" },
                "Independent file check or prior single-member proof failed.");
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(SafeFiles.CheckProjectPath(root, stage), true);
        }
        Require(!Directory.Exists(stage), "Temporary extraction remains.");
    }
}
