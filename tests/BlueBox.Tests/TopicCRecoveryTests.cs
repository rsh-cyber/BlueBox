using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeTests
{
    private static void RecoveryTests(string root, Action<string, Action> test)
    {
        string Area() => Directory.CreateDirectory(Path.Combine(root, "recovery-" + Guid.NewGuid().ToString("N"))).FullName;
        test("TASK-094 host atomic checkpoint tracks publication and registration retry",
            () => Pipeline(Area(), interrupt: false, managed: true));
        test("TASK-094 stage-only checkpoint, evidence or same-size tampering denied, successful alternate-target recovery once",
            () => RestoreVerified(Area()));
        test("TASK-094 missing or changed package requires strict external import, never host signature",
            () => RestoreExternal(Area()));
        test("TASK-094 legacy extract, compose and script journals are cross-checked without authorizing claims",
            () => RestoreJournals(Area()));
        test("TASK-094 interrupted checkpoint replacement after publish preserves project and prevents duplication",
            () => RestoreLockedCheckpoint(Area()));
        test("TASK-094 managed legacy trees protected, junction rejected, explicit external import deduplicated",
            () => RestoreLegacy(Area()));
    }

    private static (string Root, string Stage) PrepareRecovery(string work)
    {
        Pipeline(work, interrupt: true, managed: true);
        var root = Path.Combine(work, "portable");
        string stage = Directory.GetDirectories(Path.Combine(root, "Data", "co-tasks")).Single();
        Require(CoStageRecovery.Inspect(root, stage) is { Protected: true, ExternalOnly: false, Published: false } &&
            !Directory.EnumerateFiles(stage, "*.part").Any(), "Checkpoint or atomic cleanup missing.");
        string text = File.ReadAllText(Path.Combine(stage, CoStageRecovery.FileName));
        using var doc = JsonDocument.Parse(text);
        var data = doc.RootElement;
        Require(data.GetProperty("schemaVersion").GetInt32() == 1 &&
            data.GetProperty("originals").GetArrayLength() == 5 &&
            data.GetProperty("images").GetArrayLength() == 1 &&
            data.GetProperty("allowedPackages").GetArrayLength() == 2 &&
            data.GetProperty("scripts").GetProperty("boundLines").GetInt32() == 1 &&
            !new[] { "pairing", "token", "pipeName", "drip_program", "secret" }
                .Any(field => text.Contains(field, StringComparison.OrdinalIgnoreCase)), "Checkpoint shape or redaction failed.");
        return (root, stage);
    }

    private static void RestoreVerified(string work)
    {
        var (root, stage) = PrepareRecovery(work);
        string output = Path.Combine(work, "alternate", "result");
        int registered = 0;
        CoHxCommitSummary Recover(string path) => CoStageRecovery.Restore(root, stage, path, false, _ => registered++, default);
        string checkpoint = Path.Combine(stage, CoStageRecovery.FileName);
        var originalState = File.ReadAllBytes(checkpoint);
        string json = File.ReadAllText(checkpoint);
        File.WriteAllText(checkpoint, json.Replace("\"registerOnSuccess\":false", "\"registerOnSuccess\":true"));
        Require(Recover(output).Status == "verification-failed", "Edited policy trusted.");
        File.WriteAllBytes(checkpoint, originalState);
        foreach (string file in new[]
        {
            checkpoint,
            Directory.EnumerateFiles(Path.Combine(stage,"extract"), "*", SearchOption.AllDirectories).First(),
            Directory.EnumerateFiles(Path.Combine(stage,"composed"), "*", SearchOption.AllDirectories).First(),
            Path.Combine(stage, "co-script-voice-manifest.jsonl")
        })
        {
            var bytes = File.ReadAllBytes(file);
            var altered = bytes.ToArray();
            altered[0] ^= 1;
            File.WriteAllBytes(file, altered);
            try
            {
                var result = Recover(output);
                Require(result is { Status: "verification-failed", Written: false } &&
                    !Directory.Exists(output) && registered == 0, "Substitution accepted " + result.Status);
            }
            finally { File.WriteAllBytes(file, bytes); }
        }
        string invented = Path.Combine(stage, "extra.jsonl");
        File.WriteAllText(invented, "{}\n");
        Require(Recover(output).Status == "verification-failed", "Unlisted evidence accepted.");
        File.Delete(invented);

        var success = Recover(output);
        Require(success is { Status: "completed", Written: true, Registered: true, Dialogue: 5, VoiceLinks: 1 } &&
            registered == 1 && !Directory.Exists(Path.Combine(work, "output")) &&
            ProjectRepository.Open(output).Document.CoExtraction?.IntakeVerification == "host-verified" &&
            CoStageRecovery.Inspect(root, stage) is { Protected: false, Published: true, Registered: true },
            "Verified host recovery failed: " + success.Status);
        var formal = ProjectRepository.Open(output);
        void ProveCleanup() => CoStageRecovery.VerifyCleanup(root, stage, formal,
            Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(stage, file).Replace('\\', '/')), true, default);
        void DenyCleanup()
        {
            try { ProveCleanup(); }
            catch (InvalidDataException) { return; }
            throw new Exception("Unpublished file or missing project member permitted cleanup.");
        }
        // This fixture supplies a user-managed input to skip native acquisition. It must
        // remain protected until the test itself moves its own fixture out of the stage.
        DenyCleanup();
        File.Move(Path.Combine(stage, "drip_program.json"), Path.Combine(work, "retained-test-input.json"));
        ProveCleanup();
        var removed = formal.Assets.First(a => a.Name.Replace('\\', '/').StartsWith("extract/", StringComparison.Ordinal));
        formal.Assets.Remove(removed);
        DenyCleanup();
        formal.Assets.Add(removed);
        string another = Path.Combine(work, "duplicate");
        File.WriteAllBytes(checkpoint, originalState);
        Require(Recover(another).Status == "already-published" && registered == 1 && !Directory.Exists(another),
            "A stale checkpoint permitted a duplicate project.");
    }

    private static void RestoreExternal(string work)
    {
        var (root, stage) = PrepareRecovery(work);
        string output = Path.Combine(work, "external");
        string source = Path.Combine(work, "source", "scn.xp3");
        byte[] bytes = File.ReadAllBytes(source);
        bytes[^1] ^= 1;
        File.WriteAllBytes(source, bytes);
        int calls = 0;
        CoHxCommitSummary Import(bool external) =>
            CoStageRecovery.Restore(root, stage, output, external, _ => calls++, default);
        Require(Import(false).Status == "external-required" && !Directory.Exists(output), "Changed source trusted.");
        File.Delete(source);
        Require(Import(false).Status == "external-required" && !Directory.Exists(output), "Missing source trusted.");
        var recovered = Import(true);
        Require(recovered is { Status: "completed", Registered: true, Dialogue: 0 } && calls == 1 &&
            ProjectRepository.Open(output).Document.CoExtraction?.IntakeVerification == "external-unverified",
            "Wrong external provenance: " + recovered.Status);
    }

    private static void RestoreJournals(string work)
    {
        var (root, stage) = PrepareRecovery(work);
        File.Delete(Path.Combine(stage, CoStageRecovery.FileName));
        string output = Path.Combine(work, "recovered");
        CoHxCommitSummary Import() => CoStageRecovery.Restore(root, stage, output, true, _ => { }, default);
        string original = Path.Combine(stage, "co-extract-manifest.jsonl");
        byte[] before = File.ReadAllBytes(original);
        File.AppendAllText(original, "{}\n");
        Require(Import().Status == "verification-failed" && !Directory.Exists(output), "Forged legacy row accepted.");
        File.WriteAllBytes(original, before);
        var receipt = Import();
        Require(receipt is { Status: "completed", AddedAssets: 6, Registered: true, Dialogue: 0 } &&
            ProjectRepository.Open(output).Document.CoExtraction?.IntakeVerification == "external-unverified",
            "Legacy pipeline journals failed strict import: " + receipt.Status);
    }

    private static void RestoreLockedCheckpoint(string work)
    {
        var (root, stage) = PrepareRecovery(work);
        string output = Path.Combine(work, "published");
        int calls = 0;
        FileStream? lease = null;
        try
        {
            var first = CoStageRecovery.Restore(root, stage, output, false, _ =>
            {
                calls++;
                lease = File.OpenRead(Path.Combine(stage, CoStageRecovery.FileName));
            }, default);
            Require(first is { Status: "checkpoint-failed", Written: true, Registered: true, FailedStage: "atomic-publish" } &&
                !Directory.EnumerateFiles(stage, "*.part").Any(), "Interrupted receipt misreported " + first.Status);
        }
        finally { lease?.Dispose(); }
        string alternate = Path.Combine(work, "another");
        var repeated = CoStageRecovery.Restore(root, stage, alternate, false, _ => calls++, default);
        Require(repeated.Status == "already-published" && calls == 1 && !Directory.Exists(alternate) &&
            ProjectRepository.Open(output).Document.ProjectId == repeated.ProjectId, "Publication marker lost.");
    }

    private static void RestoreLegacy(string work)
    {
        var binding = TopicCStageTests.Binding(work);
        string stage = binding.StagingRoot;
        using var task = new CoTaskPolicy(binding);
        task.Stop();
        var extract = Directory.CreateDirectory(Path.Combine(stage, "extract")).FullName;
        File.WriteAllBytes(Path.Combine(extract, "voice.wav"), Task030PatchTests.Wave());
        var preview = CoStageStorage.Measure(work, task, []);
        Require(preview.Info is { Protected: true, ExternalOnly: true }, "Legacy stage exposed cleanup.");
        try
        {
            CoStageStorage.Clear(work, task, preview, []);
            throw new Exception("Unique output cleanup succeeded.");
        }
        catch (InvalidOperationException) { }
        string output = Path.Combine(work, "legacy-project");
        int calls = 0;
        void Register(ProjectSession _) { if (++calls == 1) throw new IOException(); }
        CoHxCommitSummary Recover(string source, bool external = true) =>
            CoStageRecovery.Restore(work, source, output, external, Register, default);
        Require(Recover(stage, false).Status == "external-required" && calls == 0 &&
            Recover(extract).Status == "verification-failed", "Legacy or non-managed stage was trusted.");
        string link = Path.Combine(stage, "foreign");
        Task045EngineUpdateHardeningTests.CreateJunction(link, binding.SourceRoot);
        try { Require(Recover(stage).Status == "verification-failed" && !Directory.Exists(output), "Junction followed."); }
        finally { Directory.Delete(link); }
        var first = Recover(stage);
        var second = Recover(stage);
        Require(first is { Status: "registration-pending", Written: true, Registered: false } &&
            second is { Status: "completed", Registered: true } && first.ProjectId == second.ProjectId &&
            Recover(stage).Status == "already-published" && calls == 2 &&
            ProjectRepository.Open(output).Document.CoExtraction?.IntakeVerification == "external-unverified",
            "Legacy registration retry failed: " + first.Status + "/" + second.Status);
        // Binding() adds arbitrary scratch files for the pre-publication lifecycle test.
        // They were never admitted, so even this current card must retain them.
        try
        {
            _ = CoStageStorage.Measure(work, task, []);
            throw new Exception("Published current card allowed unregistered scratch files.");
        }
        catch (InvalidDataException) { }
        File.Delete(Path.Combine(stage, "test.bin"));
        File.Delete(Path.Combine(stage, "scratch", "second"));
        Directory.Delete(Path.Combine(stage, "scratch"));
        var released = CoStageStorage.Measure(work, task, []);
        Require(released.Info is { Published: true, Protected: false }, "Verified project did not unlock cleanup.");
        CoStageStorage.Clear(work, task, released, []);
        Require(!Directory.Exists(stage) && File.Exists(Path.Combine(output, "bluebox.project.json")),
            "Project affected by cleanup.");
    }
}
