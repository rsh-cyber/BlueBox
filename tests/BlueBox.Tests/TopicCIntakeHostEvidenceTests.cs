using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeCommitTests
{
    private static void HostEvidence(string root)
    {
        var p = Fixture(Area(root));
        var stage = p.Binding.StagingRoot;
        var members = p.Batch.Members.ToList();
        CoHxReceipt Add(string path, byte[] data)
        {
            var template = members[0];
            var id = template.Identity with { OuterIndex = members.Count + 1, StoredName = path,
                ExpectedAdler32 = MappedPayload.Adler(data).ToString("X8") };
            var hash = SafeFiles.WriteNew(SafeFiles.Child(stage, "extract/" + path), data);
            var member = new CoHxReceipt(id, "verified", data.Length, hash, id.ExpectedAdler32,
                Xp3HxNameResolver.Magic(data), path, "outer-plain");
            members.Add(member);
            return member;
        }
        var unknown = Add("unchecked.txt", "configuration = 1;"u8.ToArray());
        var failed = new List<CoVoiceAudioProof>();
        for (int i = 1; i <= 15; i++)
        {
            var data = Task030PatchTests.Wave();
            data[^1] = (byte)i;
            var audio = Add($"failed-{i}.wav", data);
            // Deliberately use valid headers. The weak probe must not overturn the strict failure.
            failed.Add(new(audio.RelativePath, "unknown", 0, 0, 0, "audio-decode-failed", audio.Sha256)
            {
                Codec = "wav", DecodeStage = "decode", DeclaredFrames = 800, DecodedFrames = 800 - i,
                FailureReason = "frame-count-mismatch"
            });
        }
        var script = members[0];
        var audit = p.Batch.Audit! with
        {
            Audio = failed.ToArray(),
            Scripts = [new(script.RelativePath, script.Identity.Archive, script.Sha256, "kag", 1),
                new(unknown.RelativePath, unknown.Identity.Archive, unknown.Sha256, "unknown-script")]
        };
        var batch = new CoCommitBatch(members.ToArray(), [], audit)
        {
            CgCoverage = new(0, 0, 12, [new(new string('A', 64), "imagediffmap.csv", "patch.xp3", null, null, 0, 12)])
        };
        var result = new CoTaskCommitBridge(p.Portable).Finish(p.Binding, CoWritePolicy.CreateProject, false, batch, default);
        Require(result is { Status: "completed", VerifiedScripts: 1 }, "Host count or publication: " + result);
        Directory.Delete(stage, true);
        var project = ProjectRepository.Open(p.Binding.PlannedOutputRoot);
        var stored = project.Document.CoExtraction!.HostEvidence!;
        var review = ScriptWitnessAudit.Evaluate(project, default);
        var recovery = ScriptDiscovery.Project(project, default);
        Require(review is { State: "host-witnessed", HostScripts: { Verified: 1, Lines: 1, Conflicts: 0 },
                    UncheckedDialogueScripts: 0, UncheckedScriptAssets: > 0 } &&
                recovery.HostVerifiedScripts == 1 && stored.Scripts.Length == 1 &&
                stored.Scripts.Single().SourceSha256 == script.Sha256 &&
                stored.CgCoverage is { UniqueImages: 0, RemainingPlans: 12,
                    Catalogs: [{ DiffMapPackage: "patch.xp3", CatalogSha256.Length: 64 }] },
            "Unchecked script promoted or valid proof dropped: " + review);
        using var report = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(project.Root, "诊断", "外部共解入库.json")));
        var archived = report.RootElement.GetProperty("hostEvidence").Deserialize<CoHostEvidence>(DataJson.LineOptions)!;
        Require(archived.AudioFailures.SequenceEqual(stored.AudioFailures) && archived.CgCoverage!.RemainingPlans == 12 &&
            stored.AudioFailures.Length == 15 && failed.All(f => stored.AudioFailures.Contains(
                new("extract/" + f.RelativePath, f.Sha256, f.DecodeStage, f.Codec, f.DeclaredFrames, f.DecodedFrames, f.FailureReason))) &&
            stored.AudioFailures.All(f => project.Assets.Single(a => a.Name == f.RelativePath).Error.Contains("audio-decode-failed")),
            "Lost strict failure, frame or coverage information.");
        var row = project.Lines.Single();
        row.Original += "!";
        var changedRow = ScriptWitnessAudit.Evaluate(project, default);
        Require(changedRow is { State: "needs-review", HostScripts.Verified: 0, UncheckedDialogueScripts: 1 },
            "Changed script text was trusted.");
        project = ProjectRepository.Open(project.Root);
        var source = project.Assets.Single(a => a.Id == stored.Scripts.Single().SourceId);
        File.WriteAllText(source.RawPath, "fake");
        var changedSource = ScriptWitnessAudit.Evaluate(project, default);
        Require(changedSource is { State: "needs-review", HostScripts.Verified: 0 },
            "Changed original was trusted.");
        DataJson.Save(Path.Combine(root, "host-evidence-097.json"), new
        {
            deletedStage = !Directory.Exists(stage), candidates = audit.Scripts.Length, result.VerifiedScripts,
            review.HostScripts, review.UncheckedScriptAssets, stored.AudioFailures, stored.CgCoverage,
            changedRow = changedRow.HostScripts, changedSource = changedSource.HostScripts
        });
    }
}
