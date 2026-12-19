using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCExtractTests
{
    // Only the explicit opt-in test command reaches this fixture. A sample path alone is read-only.
    internal static void CheckSabbat(string root, string folder)
    {
        var before = TopicCIsolationTests.ReadProfiles();
        Require(before is { Packages: 0, Mappings: 0 } && TopicCIsolationTests.WorkerIds().Length == 0,
            "Isolation baseline is not clean.");
        var edition = KirikiriEditionInventory.Inspect(folder);
        string stage = SafeFiles.Child(root, "stage-" + Guid.NewGuid().ToString("N"));
        AgentPaths.KeepDisjoint(edition.ResolvedRoot, stage);
        var paths = new Dictionary<string, string>
        {
            ["steam"] = Path.Combine(edition.ResolvedRoot, "steam.xp3"),
            ["scn"] = Path.Combine(edition.ResolvedRoot, "scn.xp3")
        };
        Require(edition.RecommendedRoute == "co-extract-candidate" && edition.Packages.Length == 15 &&
            edition.Packages.All(p => p.Family == "Hxv4") &&
            edition.Packages.Single(p => p.RelativePath == "steam.xp3").ProtectedEntries == 3 &&
            edition.Packages.Single(p => p.RelativePath == "scn.xp3").ProtectedEntries == 26 &&
            SafeFiles.HashFile(paths["steam"]) == "9EF6E5D20C4F03F3B1A93B72C42E9625A45206B0859B8823F718CD0E152B76EE" &&
            SafeFiles.HashFile(paths["scn"]) == "1D468ADA1BC063665294844C1F6F1A677651D15296E2CE90E70814FE74DCE9CE",
            "Unexpected Steam edition or source packages.");
        var binding = CoHxPlan.Prepare(Binding(edition.ResolvedRoot, stage, paths) with
        {
            BuildId = "task105", Tools = ["mock-inspect"],
            Budget = new(TimeSpan.FromMinutes(2), 1, 64L << 20, 32, 1)
        }, edition, default, out var diagnostic);
        const string program = "SabbatOfTheWitch.exe";
        Require(binding.HxPlan is
            { BootstrapSha256: "F642C927F245D3025E059E79EDFE538C68B5CAC1826C17C0C2EF398F6AD894B3",
              SourceSha256: "5A36B8C04B5881E43E48B467B137E0D0294B2AB961A49DC73752EDDD3CA3E666",
              Packages.Length: 2 } && binding.Components.Count == 1 &&
            binding.Components[CoHxPlan.Component] == Path.Combine(edition.ResolvedRoot, program) &&
            !Directory.Exists(stage), "Unexpected bootstrap source or scope: " + diagnostic);

        try
        {
            using var worker = new CoWorkerHost(Worker, stage);
            Require(worker.AvailabilityError == null, worker.AvailabilityError ?? "Worker unavailable.");
            using var task = new CoTaskPolicy(binding, worker);
            Require(task.Decide(true, [.. paths.Keys], [CoHxPlan.Extract], CoWritePolicy.StageOnly, false,
                [CoHxPlan.Component]), "Stage-only approval failed.");
            CoTaskReply reply;
            worker.SetProfileConsent(true);
            try { reply = Invoke(task, "sabbat-two-archives"); }
            finally { worker.SetProfileConsent(false); }
            var finish = task.HandleAsync(new("finish", task.TaskId)).GetAwaiter().GetResult();
            var after = TopicCIsolationTests.ReadProfiles();
            int remaining = TopicCIsolationTests.WorkerIds().Length;
            int leases = Directory.EnumerateFiles(stage, ".worker-*.lease", SearchOption.AllDirectories).Count();
            var summary = reply.Step?.HxExtract;
            string manifest = Path.Combine(stage, "co-extract-manifest.jsonl");
            CoHxReceipt[] rows = File.Exists(manifest) ? File.ReadLines(manifest)
                .Select(line => JsonSerializer.Deserialize<CoHxReceipt>(line, CoTaskWire.Json)!).ToArray() : [];
            var proofs = rows.Where(p => p.Status == "verified").ToArray();
            var checks = proofs.Select(row =>
            {
                string file = SafeFiles.CheckProjectPath(stage, SafeFiles.Child(stage, "extract/" + row.RelativePath));
                byte[] data = File.ReadAllBytes(file);
                string adler = MappedPayload.Adler(data).ToString("X8");
                return new
                {
                    row.Identity.Archive, row.Identity.OuterIndex, row.Bytes, row.Magic,
                    adlerVerified = adler == row.ActualAdler32 && adler == row.Identity.ExpectedAdler32,
                    contentVerified = data.LongLength == row.Bytes && Convert.ToHexString(SHA256.HashData(data)) == row.Sha256
                };
            }).ToArray();
            var scripts = CoScriptVoiceStage.Audit(stage, proofs.Where(p => p.Identity.Archive == "scn.xp3").ToArray(),
                null, null, default, publish: false);
            var text = scripts.Summary;
            var result = worker.LastDerivation;
            DataJson.Save(Path.Combine(root, "sabbat.json"), new
            {
                edition.EditionId, program, worker.WorkerSha256, worker.IsolationMode,
                worker.ActualProcessStartCount, worker.ProfileRegistrationCount, worker.ProfileInitializations,
                derivation = new { result?.Ok, result?.Code }, reply.Ok, reply.Code, finishOk = finish.Ok,
                decisions = finish.Task?.Counters.UserDecisionCount, before, after, remaining, leases,
                status = summary?.Status, summary?.StatusCounts,
                packages = summary?.Packages.Select(p => new
                {
                    p.Archive, p.OuterEntryCount, p.ProtectedCount, p.AuthenticatedRecords, p.BootstrapSkippedCount,
                    p.MappedCount, p.ExtractedCount, p.BytesWritten, p.FailedCount, p.StatusCounts, p.MagicCounts,
                    p.ChecksumSource, adlerPassed = checks.Count(c => c.Archive == p.Archive && c.adlerVerified),
                    hashesPassed = checks.Count(c => c.Archive == p.Archive && c.contentVerified)
                }),
                failures = rows.Where(p => p.Status != "verified")
                    .Select(p => new { p.Identity.Archive, p.Identity.OuterIndex, p.Status }),
                scenario = new
                {
                    text.PsbScenarios, text.KagScripts, text.UnknownScriptCandidates, text.ScenarioCatalogs,
                    text.LocatedLines, text.NamedLineCount, text.SpeakerCount, text.VoiceReferences, text.SkippedRows
                }
            });
            Require(before == after && remaining == 0 && leases == 0 &&
                worker.IsolationMode == "appcontainer-zero-cap" && worker.ActualProcessStartCount == 1 &&
                worker.ProfileRegistrationCount == 1, "Worker isolation or cleanup failure.");
            Require(result?.Ok == true && worker.ProfileInitializations == 1 && reply.Ok && finish.Ok &&
                finish.Task?.Counters is { UserDecisionCount: 1, ExtraConsentPromptCount: 0, RegisterCount: 0 } &&
                summary is { Status: "verified", Packages.Count: 2, FailedCount: 0, UnresolvedCount: 0 } &&
                summary.Packages.All(p => p.AuthenticatedRecords > 0 && p.MappedCount == p.ProtectedCount &&
                    p.ExtractedCount == p.TargetCount && p.ExtractedCount >= p.ProtectedCount) &&
                checks.Length == summary.ExtractedCount && checks.Length >= 29 &&
                checks.All(c => c.adlerVerified && c.contentVerified) &&
                checks.Select(c => (c.Archive, c.OuterIndex)).Distinct().Count() == checks.Length,
                $"Controlled result: {result?.Code}/{reply.Code}/{summary?.Status}.");
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(SafeFiles.CheckProjectPath(root, stage), true);
        }
    }
}
