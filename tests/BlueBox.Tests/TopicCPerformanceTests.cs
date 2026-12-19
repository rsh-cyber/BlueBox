using System.Diagnostics;
using System.IO;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicCPerformanceTests
{
    internal static void Sources(string root)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "source-benchmark")).FullName;
        string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        var data = new byte[1 << 20];
        var paths = new Dictionary<string, string>();
        for (int i = 0; i < 13; ++i)
        {
            data[0] = (byte)i;
            string name = "pkg" + i;
            string path = Path.Combine(source, name + ".xp3");
            File.WriteAllBytes(path, data);
            paths.Add(name, path);
        }
        const int calls = 5;
        var binding = new CoTaskBinding("scan", "synthetic", "", "", source, 0, "local", "",
            Path.Combine(work, "stage"), paths, ["mock-inspect"], new(TimeSpan.FromMinutes(5), 16, 2048, 16, 1));
        CoTaskPolicy Open()
        {
            var policy = new CoTaskPolicy(binding);
            Require(policy.Decide(true, [.. paths.Keys], binding.Tools, CoWritePolicy.StageOnly, false), "Consent failed.");
            return policy;
        }
        static CoTaskReply Invoke(CoTaskPolicy task, string id) =>
            task.HandleAsync(new("invoke", task.TaskId, id, "pkg0", "mock-inspect")).GetAwaiter().GetResult();
        static CoTaskReply Finish(CoTaskPolicy task) => task.HandleAsync(new("finish", task.TaskId)).GetAwaiter().GetResult();

        // Replay the prior full-hash schedule on the same byte set. Include capture, both
        // checks for each invocation and the final check, with no native game execution.
        int before = 0;
        var digest = new Dictionary<string, string>();
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < 2 + 2 * calls; i++)
            foreach (var path in paths.Values)
            {
                using var stream = File.OpenRead(AgentPaths.Input(path, false));
                string hash = SafeFiles.HashStream(stream, default);
                before++;
                Require(digest.TryAdd(path, hash) || digest[path] == hash, "Baseline bytes changed.");
            }
        double beforeMs = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        using var cached = Open();
        for (int i = 0; i < calls; ++i) Require(Invoke(cached, "call" + i).Ok, "Invocation failed.");
        int during = cached.PackageStrongReads;
        Require(Finish(cached).Ok, "Finish rejected.");
        double afterMs = timer.Elapsed.TotalMilliseconds;
        int after = cached.PackageStrongReads;
        Require(during == paths.Count && after == 2 * paths.Count, $"Missing reuse or final validation {during}/{after}");

        using var changed = Open();
        string first = paths["pkg0"];
        File.SetLastWriteTimeUtc(first, File.GetLastWriteTimeUtc(first).AddMinutes(-10));
        Require(Invoke(changed, "timestamp").Ok && changed.PackageStrongReads == 14 &&
            Invoke(changed, "reused").Ok && changed.PackageStrongReads == 14, "Stamp not refreshed after successful recheck.");
        var time = File.GetLastWriteTimeUtc(first);
        data[0] = 99;
        File.WriteAllBytes(first, data);
        File.SetLastWriteTimeUtc(first, time);
        Require(!Invoke(changed, "tampered").Ok && changed.Snapshot().State == CoTaskState.Invalidated,
            "Restoring mtime concealed an in-place change.");
        using var fresh = Open();
        Require(fresh.PackageStrongReads == 13, "A new task inherited a previous proof.");
        File.AppendAllText(first, "changed");
        Require(!Finish(fresh).Ok && fresh.Snapshot().State == CoTaskState.Invalidated, "Finish accepted tampering.");
        DataJson.Save(Path.Combine(work, "source-perf.json"), new
        {
            packages = paths.Count, bytesPerPackage = data.Length, calls, during,
            before = new { mode = "replay-original-hash-schedule", hashes = before, bytes = (long)before * data.Length, ms = beforeMs },
            after = new { mode = "task-policy-mock-including-final-strong-check", hashes = after, bytes = (long)after * data.Length, ms = afterMs }
        });
    }
}

internal static partial class TopicCIntakeCommitTests
{
    private static void AudioBenchmark(string root)
    {
        var binding = Create(Fixture(Area(root)));
        var project = ProjectRepository.Open(binding.ProjectRoot);
        var audio = project.Assets.Single(a => a.Kind == "audio");
        const int lines = 3;
        int before = 0;
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < lines; ++i)
        {
            Require(CoExtractionProject.BindVoice(project, new(), audio, default), "Baseline binding failed.");
            before++;
        }
        double beforeMs = timer.Elapsed.TotalMilliseconds;
        var cache = new CoExtractionProject.VoiceProofCache();
        timer.Restart();
        for (int i = 0; i < lines; ++i)
        {
            var line = new DialogueLine();
            Require(CoExtractionProject.BindVoice(project, line, audio, default, cache) &&
                line.VoicePaths.Count == 1 && line.ExternalVoiceSha256 == audio.Sha256, "Repeated voice binding failed.");
        }
        double afterMs = timer.Elapsed.TotalMilliseconds;
        int after = cache.VerificationCount;
        Require(after == 1 && CoExtractionProject.BindTracks(project, new(), [audio, audio], default, cache)
            && cache.VerificationCount == 1, "Repeated audio rechecked.");
        var original = audio.Sha256;
        audio.Sha256 = new string('F', 64);
        Require(!CoExtractionProject.BindVoice(project, new(), audio, default, cache) && cache.VerificationCount == 2,
            "Changed SHA-256 reused a cached audio claim.");
        audio.Sha256 = original;
        var fresh = new CoExtractionProject.VoiceProofCache();
        Require(CoExtractionProject.BindVoice(project, new(), audio, default, fresh) && fresh.VerificationCount == 1,
            "A second transaction skipped verification.");
        DataJson.Save(Path.Combine(root, "binding-perf.json"), new
        {
            lines, tracks = 1, before = new { checks = before, ms = beforeMs }, after = new { checks = after, ms = afterMs }
        });
    }
}
