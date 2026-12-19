using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static partial class TopicCIntakeCommitTests
{
    private sealed record Packet(CoTaskBinding Binding, CoCommitBatch Batch, string Portable, string Script);
    private static readonly string[] Indexes = [CoExtractionPatchSnapshots.ProjectIndex, "assets.jsonl",
        CoExtractionProject.DialogueRelative, "分类索引.json", OrganizeRules.FileName];

    internal static void Run(string root, Action<string, Action> test)
    {
        DiskTests(root, test);
        PreviewTests(root, test);
        CgResumeTests(root, test);
        test("TASK-097 host evidence survives stage deletion and never verifies unchecked or changed scripts",
            () => HostEvidence(root));
        test("TASK-091 one verified voice may bind multiple lines within one transaction", () => AudioBenchmark(root));
        test("TASK-090 MZ bin excluded in both preflight and host commit, remaining assets reopen verified",
            () => ExcludeExecutable(Area(root)));
        test("TASK-090 recovered temporary intake and spoofed external manifest cannot inherit host verification",
            () => ExternalStamp(Area(root)));
        test("TASK-086 strict v1 intake budgets admit the exact boundary and reject the next byte or asset",
            () => Limits(Area(root)));
        test("TASK-086 ingest and patch reject unknown fields, unknown additions and oversized manifests",
            () => Strict(Area(root)));
        test("TASK-086 StageOnly never publishes and registration retry reuses the verified project",
            () => Registration(root));
        test("TASK-086 verified members reject a same-size replacement before and after preflight",
            () => Tamper(Area(root)));
        test("TASK-086 append-only patch preserves user edits, verified audio, rules and all original bytes",
            () => PatchFixture(Area(root)));
        test("TASK-086 concurrent edits, changed package bindings and conflicting asset names fail closed",
            () => Conflicts(Area(root)));
        test("TASK-086 untrusted snapshots do not roll back and an interrupted append restores the exact preimage",
            () => Recover(Area(root)));
        test("TASK-086 external intake, voice verification, append and rollback do not require native consent",
            () => External(Area(root)));
    }

    private static string Area(string root) =>
        Directory.CreateDirectory(Path.Combine(root, "intake-" + Guid.NewGuid().ToString("N"))).FullName;

    private static Packet Fixture(string work, string name = "scene", string body = "test")
    {
        string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(work, "stage-" + name)).FullName;
        string portable = Directory.CreateDirectory(Path.Combine(work, "portable")).FullName;
        string file = Path.Combine(source, "source.xp3");
        if (!File.Exists(file)) File.WriteAllText(file, "synthetic");
        var binding = new CoTaskBinding("scan", Guid.NewGuid().ToString("N"), "", Path.Combine(work, "project"),
            source, 0, "check-c07", "", stage, new() { ["demo"] = file }, [CoHxPlan.Extract],
            new(TimeSpan.FromMinutes(5), 20, 1024 * 1024, 128, 1));
        var script = Member(name + ".ks", Encoding.UTF8.GetBytes(body), 1, "UTF-8");
        var audio = Member(name + ".wav", Task030PatchTests.Wave(), 2, "WAV");
        File.WriteAllText(Path.Combine(stage, "extract", "not-authorized.txt"), "ignore");
        var row = new DialogueLine
        {
            Id = "sample", SourceScript = script.RelativePath, SourceLine = 1, ScriptOffset = 8,
            SourceScope = "source.xp3", Original = body, Speaker = "A", VoiceName = name, VoicePaths = [audio.RelativePath]
        };
        var audit = new CoScriptVoiceResult(new() { LocatedLines = 1, MainDialogueCount = 1 }, [row],
            [name], [script.RelativePath], [audio.RelativePath]);
        return new(binding, new([script, audio], [], audit), portable, Path.Combine(stage, "extract", script.RelativePath));

        CoHxReceipt Member(string path, byte[] bytes, int index, string magic)
        {
            var hash = SafeFiles.WriteNew(SafeFiles.Child(stage, "extract/" + path), bytes);
            var id = new CoHxMemberIdentity("fixture", "source.xp3", SafeFiles.HashFile(file), index, path,
                -1, 0, "", "", MappedPayload.Adler(bytes).ToString("X8"));
            return new(id, "verified", bytes.Length, hash, id.ExpectedAdler32, magic, path, "outer-plain");
        }
    }

    private static CoTaskBinding Create(Packet p)
    {
        var result = new CoTaskCommitBridge(p.Portable).Finish(p.Binding, CoWritePolicy.CreateProject, false, p.Batch, default);
        Require(result is { Written: true, Status: "completed", Assets: 3, BodyLines: 1, VoiceLinks: 1, Diagnosed: true },
            "Ingest failed: " + result);
        return p.Binding with { ProjectId = result.ProjectId, ProjectRoot = p.Binding.PlannedOutputRoot };
    }

    private static void Registration(string root)
    {
        var p = Fixture(Area(root));
        int calls = 0;
        var bridge = new CoTaskCommitBridge(p.Portable, _ => { if (++calls == 1) throw new IOException("busy"); });
        var staged = bridge.Finish(p.Binding, CoWritePolicy.StageOnly, false, p.Batch, default);
        Require(staged is { Status: "completed", Written: false, Registered: false } &&
            !Directory.Exists(p.Binding.PlannedOutputRoot) && calls == 0, "StageOnly wrote a project.");
        var first = bridge.Finish(p.Binding, CoWritePolicy.CreateProject, true, p.Batch, default);
        Require(first is { Status: "registration-pending", Written: true, Registered: false, Diagnosed: true,
            Assets: 3, Dialogue: 1, BodyLines: 1, NamedLines: 1, VoiceLinks: 1 } && calls == 1, "No pending receipt: " + first);
        var before = DigestIndexes(p.Binding.PlannedOutputRoot);
        var second = bridge.Finish(p.Binding, CoWritePolicy.CreateProject, true, new([], [], null), default);
        var third = bridge.Finish(p.Binding, CoWritePolicy.CreateProject, true, new([], [], null), default);
        var project = ProjectRepository.Open(p.Binding.PlannedOutputRoot);
        Require(second == third && second is { Status: "completed", Registered: true } && first.ProjectId == second.ProjectId &&
            calls == 2 && before.SequenceEqual(DigestIndexes(project.Root)) && project.Lines.Single().ScriptOffset == 8 &&
            project.Assets.All(a => a.SourceBinding?.Source == "source.xp3") &&
            project.Assets.All(a => !a.Name.Contains("not-authorized", StringComparison.Ordinal)),
            "Registration duplicated or changed the original project.");
        DataJson.Save(Path.Combine(root, "registration-retry.json"), new { staged, first, second, third, calls });
    }

    private static void Tamper(string work)
    {
        var packet = Fixture(work);
        foreach (bool late in new[] { false, true })
        foreach (string replacement in new[] { "gone", "longer" })
        {
            File.WriteAllText(packet.Script, "test");
            void Swap() => File.WriteAllText(packet.Script, replacement);
            var bridge = new CoTaskCommitBridge(packet.Portable) { AfterPreflight = late ? Swap : null };
            if (!late) Swap();
            var result = bridge.Finish(packet.Binding, CoWritePolicy.CreateProject, false, packet.Batch, default);
            Require(result is { Status: "input-changed", Written: false } && !Directory.Exists(packet.Binding.PlannedOutputRoot),
                "Source substitution accepted: " + result);
        }
        File.WriteAllText(packet.Script, "test");
        var bad = packet.Batch.Audit! with
        {
            Lines = Enumerable.Range(1, 9).Select(i => new DialogueLine { Kind = "choice", Original = "a", SourceLine = i }).ToArray()
        };
        var denied = new CoTaskCommitBridge(packet.Portable).Finish(packet.Binding, CoWritePolicy.CreateProject, false,
            packet.Batch with { Audit = bad }, default);
        Require(denied.Status == "script-body-missing" && !Directory.Exists(packet.Binding.PlannedOutputRoot), "Choices-only intake.");
    }

    private static void Limits(string work)
    {
        CoIntakeLimits.CheckAssets(200000);
        CoIntakeLimits.CheckDialogue(64L << 20);
        CoIntakeLimits.CheckManifest(16L << 20, false);
        CoIntakeLimits.CheckManifest(16L << 20, true);
        Reject("asset-limit", () => CoIntakeLimits.CheckAssets(200001));
        Reject("dialogue-size", () => CoIntakeLimits.CheckDialogue((64L << 20) + 1));
        Reject("ingest-size", () => CoIntakeLimits.CheckManifest((16L << 20) + 1, false));
        Reject("patch-size", () => CoIntakeLimits.CheckManifest((16L << 20) + 1, true));
        string manifest = Path.Combine(work, ExternalIngest.ManifestName);
        using (var stream = File.Create(manifest)) stream.SetLength((16L << 20) + 1);
        Reject("ingest-size", () => IngestPreflight.Inspect(work));
        File.WriteAllText(manifest, """{"schemaVersion":1,"dialogue":"rows.jsonl"}""");
        using (var stream = File.Create(Path.Combine(work, "rows.jsonl"))) stream.SetLength((64L << 20) + 1);
        Reject("dialogue-size", () => IngestPreflight.Inspect(work));
        static void Reject(string code, Action run)
        {
            try { run(); }
            catch (InvalidDataException error) when (error.Message.StartsWith(code, StringComparison.Ordinal)) { return; }
            throw new InvalidDataException("Missing limit " + code);
        }
    }

    private static void Strict(string work)
    {
        string project = Create(Fixture(work)).ProjectRoot;
        string stage = Area(work);
        string manifest = Path.Combine(stage, ExternalIngest.ManifestName);
        foreach (string json in new[] { """{"schemaVersion":1,"unknown":true}""",
                     """{"schemaVersion":1,"dialogue":[{"original":"text","evil":1}]}""" })
        {
            File.WriteAllText(manifest, json);
            RequireThrows(() => IngestPreflight.Inspect(stage));
        }
        string patch = Path.Combine(stage, "patch-manifest.json");
        foreach (string json in new[] { """{"schemaVersion":1,"unknown":true}""",
                     """{"schemaVersion":1,"addAssets":[{"path":"demo","evil":1}]}""" })
        {
            File.WriteAllText(patch, json);
            Require(PatchPreflight.Inspect(project, patch).Issues.Any(i => i.Code == "patch-manifest"), "Patch accepted unknown key.");
        }
        using (var stream = File.Create(patch)) stream.SetLength((16L << 20) + 1);
        Require(PatchPreflight.Inspect(project, patch).Issues.Any(i => i.Code == "patch-size"), "Patch accepted oversized manifest.");
    }

    private static void RequireThrows(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is ArgumentException or InvalidDataException or IOException or JsonException) { return; }
        throw new InvalidDataException("Expected rejection.");
    }

    private static void Conflicts(string work)
    {
        var p = Fixture(work);
        var existing = Create(p);
        var conflict = Fixture(Area(work), "scene", "changed");
        var binding = existing with { StagingRoot = conflict.Binding.StagingRoot };
        var result = new CoTaskCommitBridge(p.Portable).Finish(binding, CoWritePolicy.PatchProject, false, conflict.Batch, default);
        Require(result.Status == "asset-conflict", "Original replaced on name conflict: " + result);
        var add = Fixture(work, "newer");
        binding = existing with { StagingRoot = add.Binding.StagingRoot };
        var bridge = new CoTaskCommitBridge(p.Portable) { AfterPreflight = () =>
            File.WriteAllText(Path.Combine(existing.ProjectRoot, OrganizeRules.FileName), """{"schemaVersion":1}""") };
        Require(bridge.BindProject(binding), "Could not capture project binding.");
        var rejected = bridge.Finish(binding, CoWritePolicy.PatchProject, false, add.Batch, default);
        Require(rejected.Status == "concurrent-edit", "Concurrent rule edit ignored: " + rejected);
        var before = DigestIndexes(existing.ProjectRoot);
        bridge = new CoTaskCommitBridge(p.Portable) { AfterPreflight = () => File.WriteAllText(add.Script, "gone") };
        var change = bridge.Finish(binding, CoWritePolicy.PatchProject, false, add.Batch, default);
        Require(change.Status == "input-changed" && before.SequenceEqual(DigestIndexes(existing.ProjectRoot)),
            "Post-preflight substitution published: " + change);
        File.WriteAllText(add.Script, "test");
        File.WriteAllText(existing.Packages["demo"], "different");
        var wrongPackage = new CoTaskCommitBridge(p.Portable).Finish(binding, CoWritePolicy.PatchProject, false, add.Batch, default);
        Require(wrongPackage.Status == "source-mismatch" && before.SequenceEqual(DigestIndexes(existing.ProjectRoot)),
            "Changed source package accepted: " + wrongPackage);
    }

    private static void Recover(string work)
    {
        var fixture = Fixture(work);
        var existing = Create(fixture);
        var add = Fixture(work, "supplement");
        var before = DigestIndexes(existing.ProjectRoot);
        var bridge = new CoTaskCommitBridge(fixture.Portable);
        var result = bridge.Finish(existing with { StagingRoot = add.Binding.StagingRoot }, CoWritePolicy.PatchProject,
            false, add.Batch, default);
        Require(result is { Status: "completed", AddedDialogue: 1, SnapshotId.Length: 32 }, "Append failed: " + result);
        string id = result.SnapshotId!;
        string control = Path.Combine(existing.ProjectRoot, "诊断", "回滚快照", id, "snapshot.json");
        byte[] original = File.ReadAllBytes(control);
        File.WriteAllBytes(control, [.. original, 32]);
        var changed = DigestIndexes(existing.ProjectRoot);
        RequireThrows(() => CoExtractionPatchService.Rollback(existing.ProjectRoot, id, fixture.Portable));
        Require(changed.SequenceEqual(DigestIndexes(existing.ProjectRoot)), "Damaged snapshot modified live indexes.");
        File.WriteAllBytes(control, original);
        var history = CoExtractionPatchService.ReadNativeDocument(existing.ProjectRoot).CoExtraction!.Patches.Single();
        var store = new CoExtractionPatchSnapshots(existing.ProjectRoot);
        store.Start(new(1, existing.ProjectId, id, "apply", [new(id, history.SnapshotSha256)]));
        var recovered = CoExtractionPatchService.Rollback(existing.ProjectRoot, id, fixture.Portable);
        Require(recovered.SnapshotId == id && !store.HasPending() && before.SequenceEqual(DigestIndexes(existing.ProjectRoot)),
            "Interrupted apply did not recover the original indexes.");
        RequireThrows(() => CoExtractionPatchService.Rollback(existing.ProjectRoot, id, fixture.Portable));
    }

    private static void External(string work)
    {
        string intake = Area(work), portable = Area(work), output = Path.Combine(work, "project");
        File.WriteAllText(Path.Combine(intake, "scene.ks"), "hello");
        File.WriteAllBytes(Path.Combine(intake, "track.wav"), Task030PatchTests.Wave());
        DataJson.Save(Path.Combine(intake, ExternalIngest.ManifestName), new
        {
            schemaVersion = 1,
            dialogue = new[] { new { sourceScript = "scene.ks", sourceLine = 1, original = "hello",
                speaker = "A", voiceRelativePath = "track.wav" } }
        });
        var plan = ExternalIngest.Prepare(intake, output, portable, null, null, null, null, null, false, false, default);
        var initial = ExternalIngest.Run(plan, null, default, strict: true);
        Require(initial.Imported == 1 && ProjectRepository.Open(output).Lines.Single().VoicePaths.Count == 1,
            "External voice was not verified.");
        var before = DigestIndexes(output);
        string patch = Area(work);
        File.WriteAllText(Path.Combine(patch, "next.ks"), "next");
        DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new
        {
            schemaVersion = 1, addAssets = new[] { new { path = "next.ks" } },
            addDialogue = new[] { new { sourceScript = "next.ks", sourceLine = 1, original = "next", speaker = "B" } }
        });
        Require(PatchPreflight.Inspect(output, patch).CanProceed, "External patch preflight failed.");
        var applied = CoExtractionPatchService.Patch(output, patch, portable);
        Require(applied.AddedDialogue == 1 && ProjectRepository.Open(output).Lines.Count == 2, "External patch failed.");
        CoExtractionPatchService.Rollback(output, applied.SnapshotId, portable);
        Require(before.SequenceEqual(DigestIndexes(output)), "External rollback changed indexes.");
    }

    private static string[] DigestIndexes(string root) => Indexes.Select(index =>
        File.Exists(Path.Combine(root, index)) ? SafeFiles.HashFile(Path.Combine(root, index)) : "absent").ToArray();

    private static void PatchFixture(string work)
    {
        var original = Create(Fixture(work));
        var extra = Fixture(work, "bonus");
        AppendAndRestore(original with { StagingRoot = extra.Binding.StagingRoot }, extra.Batch, extra.Portable, work);
    }

    // The one authorized card already supplied the authenticated container and patch catalogs.
    // Reuse these three immutable inputs for the second artwork. No extraction or native step.
    internal static object PatchAndRollback(CoTaskBinding created, CoCommitBatch patch, string portableRoot, string evidenceRoot)
    {
        var rows = patch.Members.Where(r => r.RelativePath is "ev101a.pimg" or "cglist.csv" or "imagediffmap.csv").ToArray();
        var image = rows.Single(r => r.RelativePath == "ev101a.pimg");
        Require(rows.Length == 3, "Missing patch inputs.");
        var stage = new CoPimgStage();
        var targets = rows.Select(r => r.Identity).DistinctBy(id => id.Archive)
            .Select(id => new CoHxTarget(Path.GetFileNameWithoutExtension(id.Archive),
                SafeFiles.Child(created.SourceRoot, id.Archive), id.ArchiveSha256, id.Archive)).ToArray();
        string localId = Guid.NewGuid().ToString("N");
        foreach (var row in rows)
            stage.RememberExtraction(localId, targets.Single(t => t.RelativePath == row.Identity.Archive), row);
        var code = stage.Compose(created.StagingRoot, image.Identity.EditionId, targets,
            new("invoke", localId, "append-cg", ToolId: CoHxPlan.Compose, Scope: "single", ContainerPath: image.RelativePath,
                DiffName: "ev101aa", CgListPath: "cglist.csv", DiffMapPath: "imagediffmap.csv"),
            64L << 20, 1, default);
        Require(code is { Status: "verified", ComposedCount: 1 }, "Could not prepare second verified CG: " + code.Status);
        var next = stage.Batch(created.StagingRoot, localId, image.Identity.EditionId, targets, default);
        var extra = next.Images.Single();
        Require(extra.CatalogTag == "ev101aa" && extra.Proof is { Width: 1920, Height: 1080, OpaquePixels: 2073600 },
            "No complete supplementary CG.");
        string project = created.PlannedOutputRoot;
        var binding = created with { ProjectRoot = project, ProjectId = ProjectRepository.ReadLibraryHeader(project).ProjectId };
        return AppendAndRestore(binding, next, portableRoot, evidenceRoot);
    }

    private static object AppendAndRestore(CoTaskBinding binding, CoCommitBatch extra, string portable, string evidence)
    {
        string root = binding.ProjectRoot;
        var project = ProjectRepository.Open(root);
        const string sample = "TASK-086 用户译文";
        var edited = project.Lines.First(line => line.VoicePaths.Count > 0);
        CoExtractionProject.ApplyTranslation(edited, sample, "manual");
        CoExtractionProject.ApplySpeaker(edited, "用户指定角色", "manual");
        CoExtractionProject.Save(project, default);
        string rules = Path.Combine(root, OrganizeRules.FileName);
        Require(!File.Exists(rules), "Validation expected a fresh project, refused to replace existing rules.");
        File.WriteAllText(rules, """{"schemaVersion":1,"categoryFolders":{"其他音频":"用户音频"}}""");
        OrganizeRules.ValidateFile(rules, root);
        var before = DigestIndexes(root);
        var bridge = new CoTaskCommitBridge(portable);
        Require(bridge.BindProject(binding), "Patch binding failed.");
        var applied = bridge.Finish(binding, CoWritePolicy.PatchProject, false, extra, default);
        Require(applied is { Written: true, PreflightPassed: true, Status: "completed", Diagnosed: true,
            SnapshotId.Length: 32, AddedAssets: > 0 }, "Patch transaction failed: " + applied);
        var indexes = DigestIndexes(root);
        var second = bridge.Finish(binding, CoWritePolicy.PatchProject, false, extra, default);
        Require(applied == second && indexes.SequenceEqual(DigestIndexes(root)), "Repeated finish wrote another patch.");
        var current = ProjectRepository.Open(root);
        Require(current.Document.CoExtraction!.Patches.Count == 1 && SafeFiles.HashFile(rules) == before[4],
            "Wrong snapshot count or changed rules.");
        var currentAssets = current.Assets.ToDictionary(a => a.Id);
        int originals = project.Assets.Count(asset => currentAssets.TryGetValue(asset.Id, out var found) &&
            asset.Sha256 == found.Sha256 && SafeFiles.HashFile(found.RawPath) == asset.Sha256);
        int retained = 0;
        for (int i = 0; i < project.Lines.Count; i++)
        {
            var a = project.Lines[i];
            var b = current.Lines[i];
            if (a.Id == b.Id && a.Translation == b.Translation && a.Original == b.Original && a.Speaker == b.Speaker &&
                a.ExternalVoiceSha256 == b.ExternalVoiceSha256 && a.VoicePaths.SequenceEqual(b.VoicePaths)) retained++;
        }
        Require(originals == project.Assets.Count && retained == project.Lines.Count &&
            current.Lines.Any(l => l.Id == edited.Id && l.Translation == sample && l.Speaker == "用户指定角色" && l.VoicePaths.Count > 0),
            "Existing user project was not preserved.");
        var restored = CoExtractionPatchService.Rollback(root, applied.SnapshotId, portable);
        var after = DigestIndexes(root);
        Require(before.SequenceEqual(after) && restored.Project.Assets.Count == originals &&
            restored.Project.Lines.Count == retained && restored.Project.Document.CoExtraction!.Patches.Count == 0 &&
            current.Assets.Where(asset => !project.Assets.Any(a => a.Id == asset.Id)).All(a => !File.Exists(a.RawPath)),
            "Rollback did not restore the exact project.");
        var result = new
        {
            applied, repeatIdentical = applied == second, snapshots = 1, originals, retained,
            voicesRetained = project.Lines.Count(l => l.VoicePaths.Count > 0),
            translationPreserved = true, speakerPreserved = true, rulesPreserved = true,
            verifiedAppend = extra.Images.Select(i => new { i.CatalogTag, i.Proof }),
            indexNames = Indexes, before, after, exactRollback = true, restored.RemovedFiles,
            restoredAssets = restored.Project.Assets.Count, restoredDialogue = restored.Project.Lines.Count
        };
        DataJson.Save(Path.Combine(evidence, "patch-rollback.json"), result);
        return result;
    }
}
