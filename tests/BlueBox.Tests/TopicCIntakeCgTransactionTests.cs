using System.IO;
using BlueBox.Core;
using static Task029CliTests;

internal static partial class TopicCIntakeCommitTests
{
    private static string[] CgFiles(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(f => Path.GetRelativePath(root, f) + "=" + SafeFiles.HashFile(f)).ToArray();

    private static void CgRollbackBoundary(string root)
    {
        string path = CreateCgFixture(root), portable = Area(root);
        string id = ProjectRepository.Open(path).Lines.Single().Id;
        string Apply(string translation)
        {
            string patch = Area(root);
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new
            {
                schemaVersion = 1, dialoguePatches = new[] { new { id, translation, evidence = "manual" } }
            });
            return CoExtractionPatchService.Patch(path, patch, portable).SnapshotId!;
        }
        string first = Apply("第一次翻译");
        Require(ProjectCgResumeService.Resume(path, "priority", 1, false) is { Added: 1, Remaining: 14 },
            "Could not append a page after a translation patch.");
        string second = Apply("第二次翻译");
        var files = CgFiles(path);
        RequireThrows(() => CoExtractionPatchService.Rollback(path, first, portable));
        Require(files.SequenceEqual(CgFiles(path)) && ProjectRepository.Open(path).Lines.Single().Translation == "第二次翻译",
            "Crossing a CG version changed live files or patch history.");
        CoExtractionPatchService.Rollback(path, second, portable);
        Require(ProjectRepository.Open(path).Lines.Single().Translation == "第一次翻译" &&
            ProjectCgResumeService.Inspect(path) is { Completed: 2, Remaining: 14 } &&
            ProjectCgResumeService.Resume(path, "priority") is { Added: 1, Reused: 1, Remaining: 13 },
            "Rolling back a later edit invalidated the retained page.");
    }

    private static void CgRecovery(string root)
    {
        string path = CreateCgFixture(root);
        var before = CgFiles(path);
        int assets = ProjectRepository.Open(path).Assets.Count;
        for (int stop = 1; stop <= 12; stop++)
        {
            ProjectCgJournal.InterruptAfter.Value = stop;
            try
            {
                ProjectCgResumeService.Resume(path, "priority", 1, false);
                throw new InvalidOperationException("Missing interrupted publish at " + stop);
            }
            catch (ProjectCgJournal.SimulatedStop) { }
            finally { ProjectCgJournal.InterruptAfter.Value = 0; }
            Require(ProjectCgJournal.Pending(path), "No durable journal after interrupted page.");
            if (stop == 2)
            {
                string marker = Path.Combine(path, "诊断", "cg-pending.bin");
                byte[] saved = File.ReadAllBytes(marker);
                File.WriteAllBytes(marker, [0xFF]);
                var changed = CgFiles(path);
                RequireThrows(() => ProjectRepository.Open(path));
                Require(changed.SequenceEqual(CgFiles(path)), "Invalid journal was executed.");
                File.WriteAllBytes(marker, saved);
            }
            var session = ProjectRepository.Open(path);
            var info = ProjectCgResumeService.Inspect(path);
            Require(!ProjectCgJournal.Pending(path), "Reopen did not retire page journal.");
            if (info.Completed == 1)
            {
                Require(info.Remaining == 15 && before.SequenceEqual(CgFiles(path)),
                    "Partial image or index remained at step " + stop);
                continue;
            }
            Require(stop >= 9 && info is { Completed: 2, Remaining: 14 } && session.Assets.Count == assets + 1 &&
                !Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                    .Any(f => f.EndsWith(".bak", StringComparison.Ordinal) || f.EndsWith(".part", StringComparison.Ordinal)) &&
                ProjectCgResumeService.Resume(path, "priority") is { Added: 1, Reused: 1 },
                "Committed page was incomplete or not resumable.");
            return;
        }
        throw new InvalidOperationException("Commit boundary was never reached.");
    }

    private static void CgAppendBoundary(CoTaskBinding binding, string portable, CoCommitBatch batch)
    {
        string root = binding.ProjectRoot;
        var original = DigestIndexes(root);
        string catalog = SafeFiles.HashFile(Path.Combine(root, CgCatalog));
        var bridge = new CoTaskCommitBridge(portable);
        Require(bridge.BindProject(binding), "Missing patch binding.");
        var delta = bridge.Finish(binding, CoWritePolicy.PatchProject, false, batch, default);
        Require(delta is { Written: true, AddedAssets: 1 }, "CG patch failed: " + delta);
        var evidence = ProjectRepository.Open(root).Document.CoExtraction!.HostEvidence!;
        Require(evidence.CgCoverage is { UniqueImages: 2, RemainingPlans: 14 } &&
            evidence.CgPatchBatches?.Length == 1 && evidence.CgCoverage.ResumeCatalogSha256 == catalog &&
            SafeFiles.HashFile(Path.Combine(root, CgCatalog)) == catalog,
            "New page replaced the active catalog, double-counted reuse or missed its stack.");
        string tag = batch.Images.Single(i => i.CatalogTag != "first").CatalogTag!;
        Require(ProjectCgResumeService.Resume(root, tag) is { Added: 0, Reused: 1 },
            "Resuming redrew a verified patch output.");
        CoExtractionPatchService.Rollback(root, delta.SnapshotId, portable);
        Require(original.SequenceEqual(DigestIndexes(root)) && ProjectCgResumeService.Inspect(root).Remaining == 15 &&
            ProjectCgResumeService.Resume(root, tag) is { Added: 1, Remaining: 14 },
            "Rollback did not restore the prior catalog and asset set.");
    }

    private static void CgLedger(string root)
    {
        var rows = Fixture(Area(root)).Batch.Members;
        var id = rows[0].Identity;
        var batch = new CoPackageLedger(id.Archive, id.ArchiveSha256, 4, 1, 1, 0,
            new() { ["bad"] = 1 }, [new(rows[1].Identity.OuterIndex, "bad")]);
        var clean = batch with { RejectedCount = 0, Reasons = [], Details = [] };
        var blank = new CoHostEvidence([], null, []);
        var first = ProjectCgPatch.MergeLedger(blank, null, [batch], [rows[0]]);
        var second = ProjectCgPatch.MergeLedger(blank, first, [clean], [rows[1]]);
        var again = ProjectCgPatch.MergeLedger(blank, second, [batch], [rows[0]]);
        Require(again.PackageLedger.Single() is { VerifiedCount: 2, RejectedCount: 0, UnselectedCount: 2 } &&
            again.VerifiedPackages!.Single().Indexes.SequenceEqual([1, 2]) &&
            again.LastPackageBatch!.Single() is { VerifiedCount: 1, RejectedCount: 1 },
            "A retry or a subset downgraded the cumulative ledger.");
    }
}
