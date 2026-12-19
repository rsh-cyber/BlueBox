using System.IO;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeTests
{
    private static void HostClockTests(string root, Action<string, Action> test)
    {
        test("TASK-095 host progress from disk check through registration stays monotonic on the status wire",
            () => FinishClock(Path.Combine(root, "host-progress"), "progress"));
        test("TASK-097 host progress covers all rows, blocked witness work, publication and reopen on the wire",
            () => TopicCIntakeCommitTests.HostProgress(Path.Combine(root, "host-progress-097")));
        foreach (string scenario in new[] { "cross-deadline", "stop", "host-timeout", "resume", "late-finish" })
            test("TASK-090 sealed host finish / " + scenario, () => FinishClock(Path.Combine(root, scenario), scenario));
    }

    private static void FinishClock(string root, string scenario)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
        string portable = Directory.CreateDirectory(Path.Combine(root, "portable")).FullName;
        string output = Path.Combine(root, "result");
        string component = Path.Combine(source, "holder.exe");
        File.WriteAllText(component, "inert");
        File.WriteAllBytes(Path.Combine(stage, "drip_program.json"), TopicCDripTests.CreateJson());
        string archive = Path.Combine(source, "scn.xp3");
        // This fixture uses the multi-entry, all-packed zlib trailer checksum convention.
        Task067Xp3ModernTests.WriteCoPackedPlain(archive, ("story.ks", "[speaker name=案内]台詞[p]"u8.ToArray()),
            ("readme.txt", "fixture"u8.ToArray()));
        var clock = new TopicCPolicyTests.Clock();
        CoTaskPolicy? owner = null;
        int preflights = 0, publications = 0, registrations = 0;
        var samples = new List<CoStepProgress>();
        var receipts = new List<CoHxCommitSummary>();
        CoTaskSnapshot? during = null, published = null;
        string? lateInvoke = null;
        var binding = new CoTaskBinding("scan", Guid.NewGuid().ToString("N"), "", output, source, 0, "task090", "",
            stage, new() { ["story"] = archive }, Tools, new(TimeSpan.FromMinutes(30), 8, 1 << 20, 32, 1))
        {
            Components = new() { [CoHxPlan.Component] = component },
            HxPlan = new(new string('A', 32), new string('B', 64), SafeFiles.HashFile(component), ["story"]),
            CommitBridge = new(portable, _ =>
            {
                if (++registrations == 1 && scenario == "resume") throw new IOException("library busy");
            })
            {
                Fault = phase =>
                {
                    if (scenario != "progress" && !(scenario == "resume" && phase is "reopen-verify" or "register")) return;
                    var status = Send(owner!, new("status", owner!.TaskId));
                    var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(status, CoTaskWire.Json);
                    var observed = System.Text.Json.JsonSerializer.Deserialize<CoTaskReply>(bytes, CoTaskWire.Json)!;
                    Require(observed.Task is { State: CoTaskState.Finalizing, FinalizingProgress.LastProgressAtUtc: not null } &&
                        observed.Task.FinalizingProgress.Stage == phase, "Missing live stage " + phase);
                    samples.Add(observed.Task!.FinalizingProgress!);
                    if (phase is "reopen-verify" or "register")
                    {
                        var receipt = observed.Task.HxCommit;
                        Require(receipt is { Written: true, Status: "verifying-publication" or "registration-pending",
                            FailedStage: "none", ErrorCategory: "none" }, "Live receipt reported failure.");
                        receipts.Add(receipt!);
                    }
                },
                AfterPreflight = () =>
                {
                    preflights++;
                    clock.Advance(TimeSpan.FromSeconds(scenario == "host-timeout" ? 1801 : 2));
                    during = owner!.Snapshot();
                    lateInvoke = Send(owner, new("invoke", owner.TaskId, "late", "story", CoHxPlan.Pipeline)).Code;
                    if (scenario == "stop") owner.Stop();
                    if (scenario == "resume" && preflights == 1) throw new IOException("interrupted before publication");
                },
                AfterPublication = () =>
                {
                    publications++;
                    published = owner!.Snapshot();
                    if (scenario == "resume") throw new IOException("interrupted before reopen");
                }
            }
        };
        using var worker = new CoWorkerHost(Worker, stage);
        using var task = owner = new CoTaskPolicy(binding, worker, clock);
        Require(task.Decide(true, ["story"], Tools, CoWritePolicy.CreateProject, true, [CoHxPlan.Component]), "Consent failed");
        worker.SetProfileConsent(true);
        var step = Send(task, new("invoke", task.TaskId, "story-step", "story", CoHxPlan.Pipeline));
        Require(step.Ok && step.Step?.HxScriptVoice?.MainDialogueCount == 1, "Missing synthetic receipts: " + step.Code);
        clock.Advance(TimeSpan.FromSeconds(scenario == "late-finish" ? 1800 : 1799));
        CoTaskReply Finish() => Send(task, new("finish", task.TaskId));
        var reply = Finish();
        if (scenario == "progress")
        {
            foreach (string required in new[] { "disk-check", "bundle-prepare", "ingest-copy", "organize",
                "atomic-publish", "reopen-verify", "register" })
                Require(samples.Any(p => p.Stage == required), "Missing phase " + required);
            Require(samples.Zip(samples.Skip(1)).All(s => s.Second.CompletedItems >= s.First.CompletedItems &&
                s.Second.WrittenBytes >= s.First.WrittenBytes && s.Second.TotalItems >= s.First.TotalItems &&
                s.Second.LastProgressAtUtc >= s.First.LastProgressAtUtc) &&
                samples[^1] is { WrittenBytes: > 0, CompletedItems: > 0 } &&
                samples[^1].CompletedItems == samples[^1].TotalItems &&
                reply.Task is { FinalizingProgress: null, HxCommit.VerifiedMembers: 2, HxCommit.VerifiedScripts: > 0 },
                "Finalization counters regressed or terminal progress leaked.");
            DataJson.Save(Path.Combine(root, "finalizing.json"), samples);
        }
        if (scenario == "late-finish")
        {
            Require(reply.Code == "expired" && preflights == 0 && !Directory.Exists(output), "Late admission.");
            return;
        }
        Require(lateInvoke == "expired" && worker.ActualProcessStartCount == 0, "Native access extended past expiry.");
        if (scenario is "stop" or "host-timeout")
        {
            Require(!reply.Ok && reply.Code == (scenario == "stop" ? "stopped" : "finish-timeout") &&
                reply.Task?.PublicationState == "unpublished" && !task.HasActiveWriter && publications == 0 &&
                registrations == 0 && !Directory.Exists(output) && !Directory.EnumerateDirectories(stage, ".intake-*").Any(),
                "Cancelled host continued: " + reply.Code);
            return;
        }
        Require(during is { State: CoTaskState.Finalizing, SecondsLeft: 0, HostSecondsLeft: 1798,
            PublicationState: "unpublished" }, "Native clock cancelled host.");
        if (scenario == "resume")
        {
            Require(!reply.Ok && !Directory.Exists(output) && reply.Task?.HostSecondsLeft == 1798, "Unexpected publish.");
            reply = Finish();
            Require(reply is { Code: "reopen-failed", Task.HostSecondsLeft: 1796,
                Task.HxCommit: { Written: true, Status: "reopen-failed", FailedStage: "reopen-verify", ErrorCategory: "io-error" } },
                "Did not preserve receipt or reset the deadline: " + reply.Code);
            var failure = reply.Task!.HxCommit!;
            var id = reply.Task!.HxCommit!.ProjectId;
            var next = Finish();
            Require(next.Code == "registration-pending" && next.Task?.PublicationState == "published-pending-registration" &&
                next.Task.HxCommit?.ProjectId == id && next.Task.HxCommit.Diagnosed, "Lost pending registration.");
            reply = Finish();
            Require(receipts.Count >= 4 && receipts.All(r => r.ProjectId == id) &&
                receipts[0].Status == "verifying-publication" && receipts[1].Status == "verifying-publication",
                "Retry retained a stale reopen failure or republished.");
            DataJson.Save(Path.Combine(root, "reopen-097.json"), new { receipts, failure, registration = next.Task!.HxCommit,
                completed = reply.Task!.HxCommit, publications, registrations });
        }
        var again = Finish();
        Require(published is { PublicationState: "published-pending-registration",
                HxCommit: { Written: true, Status: "verifying-publication", FailedStage: "none", ErrorCategory: "none" } } &&
            reply.Ok && reply.Task is { State: CoTaskState.Completed, PublicationState: "registered",
                Counters.WriteCount: 1, Counters.RegisterCount: 1, HxCommit.Diagnosed: true } &&
            again.Ok && again.Task?.HxCommit == reply.Task.HxCommit && publications == 1 &&
            registrations == (scenario == "resume" ? 2 : 1) && ProjectRepository.Open(output).Lines.Count == 1 &&
            Send(task, new("invoke", task.TaskId, "late-after", "story", CoHxPlan.Pipeline)).Code == "expired",
            "Publication was repeated or incomplete: " + reply.Code);
        DataJson.Save(Path.Combine(root, "clock.json"), new { during, published, lateInvoke, preflights, publications, registrations, reply, again });
    }
}

internal static partial class TopicCIntakeCommitTests
{
    internal static void HostProgress(string root)
    {
        const int count = 257;
        var body = Enumerable.Range(1, count).Select(i => $"第{i}段").ToArray();
        var p = Fixture(root, body: string.Join("\n", body));
        var source = p.Batch.Audit!.Lines.Single();
        var audit = p.Batch.Audit! with
        {
            Summary = new() { LocatedLines = count, MainDialogueCount = count },
            Lines = body.Select((line, i) => new DialogueLine
            {
                Id = $"line-{i}", SourceScript = source.SourceScript, SourceLine = i + 1, ScriptOffset = i,
                SourceScope = source.SourceScope, Original = line, Speaker = "A"
            }).ToArray()
        };
        var samples = new List<CoStepProgress>();
        var receipts = new List<CoHxCommitSummary>();
        using var heartbeat = new ManualResetEventSlim();
        int stalled = 0;
        CoTaskCommitBridge? bridge = null;
        bridge = new(p.Portable, _ => { })
        {
            ProgressReported = row =>
            {
                samples.Add(row);
                if (bridge?.Published is { } receipt) receipts.Add(receipt);
                if (row is { Stage: "witness-verify", StageCompletedItems: 0 } && ++stalled > 1)
                    heartbeat.Set();
            },
            Fault = stage =>
            {
                if (stage == "witness-verify" && !heartbeat.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("No heartbeat while waiting for witness verification.");
            }
        };
        var result = bridge.Finish(p.Binding, CoWritePolicy.CreateProject, true, p.Batch with { Audit = audit }, default);
        Require(result is { Status: "completed", Registered: true, Dialogue: count, NamedLines: count, Speakers: 1 } &&
            receipts.Any(r => r.Status == "verifying-publication") &&
            receipts.All(r => r.FailedStage == "none" && r.Status != "reopen-failed"), result.ToString());
        Require(samples.All(p => p.LastProgressAtUtc != null && p.CompletedItems <= p.TotalItems) &&
            samples.Zip(samples.Skip(1)).All(pair => pair.First.LastProgressAtUtc <= pair.Second.LastProgressAtUtc &&
                pair.First.CompletedItems <= pair.Second.CompletedItems && pair.First.TotalItems <= pair.Second.TotalItems &&
                pair.First.WrittenBytes <= pair.Second.WrittenBytes) && samples[^1].CompletedItems == samples[^1].TotalItems &&
            samples[^1].NewlyProduced == result.AddedAssets, "Commit counters regressed or counted views as assets.");
        foreach (string phase in new[] { "media-probe", "dialogue-bind", "intake-verify", "witness-verify", "dialogue-write", "index-save",
            "organize", "organize-text", "organize-manifest", "intake-report", "path-relocate",
            "final-dialogue-write", "final-index-save" })
        {
            var ticks = samples.Where(s => s.Stage == phase).ToList();
            Require(ticks.Count >= 3 && ticks[0].StageCompletedItems == 0 && ticks[^1].StageTotalItems > 0 &&
                ticks[^1].StageCompletedItems == ticks[^1].StageTotalItems &&
                ticks.Zip(ticks.Skip(1)).All(pair => pair.First.StageCompletedItems <= pair.Second.StageCompletedItems &&
                    pair.First.StageTotalItems <= pair.Second.StageTotalItems) &&
                MainWindow.DescribeFinalizingProgress(ticks[^1]).Contains("已处理"), "Missing phase progress " + phase);
            if (phase is "dialogue-write" or "final-dialogue-write")
                Require(ticks.Any(s => s.StageCompletedItems == 128) && ticks.Any(s => s.StageCompletedItems == 256) &&
                    ticks[^1].StageTotalItems == count, "Dialogue writes lacked intermediate positions.");
            if (phase == "witness-verify")
                Require(ticks[1].LastProgressAtUtc > ticks[0].LastProgressAtUtc &&
                    ticks[1].LastEffectiveProgressAtUtc != null && ticks[1].LastEffectiveProgressAtUtc == ticks[0].LastEffectiveProgressAtUtc &&
                    ticks[1].CompletedItems == ticks[0].CompletedItems && ticks[1].WrittenBytes == ticks[0].WrittenBytes,
                    "Heartbeat advanced a stalled counter.");
            if (phase == "media-probe")
                Require(ticks[^1].StageTotalItems == result.AddedAssets &&
                    ticks.All(s => s.LastEffectiveProgressAtUtc <= s.LastProgressAtUtc) &&
                    MainWindow.DescribeFinalizingProgress(ticks[^1]).Contains("媒体探测") &&
                    MainWindow.DescribeFinalizingProgress(ticks[^1]).Contains("心跳"), "Media probe phase or clock missing.");
        }
        DataJson.Save(Path.Combine(root, "finalizing-097.json"), new { samples, receipts, result });
    }

    private static void ExcludeExecutable(string root)
    {
        var p = Fixture(root);
        byte[] bytes = "MZ opaque executable"u8.ToArray();
        const string name = "member.bin";
        string sha = SafeFiles.WriteNew(SafeFiles.Child(p.Binding.StagingRoot, "extract/" + name), bytes);
        var identity = new CoHxMemberIdentity("fixture", "source.xp3", SafeFiles.HashFile(p.Binding.Packages.Values.Single()),
            3, name, -1, 0, "", "", MappedPayload.Adler(bytes).ToString("X8"));
        var bad = new CoHxReceipt(identity, "verified", bytes.Length, sha, identity.ExpectedAdler32, "bin", name, "outer-plain");
        var batch = p.Batch with { Members = [.. p.Batch.Members, bad] };
        var receipt = new CoTaskCommitBridge(p.Portable).Finish(p.Binding, CoWritePolicy.CreateProject, false, batch, default);
        Require(receipt is { Written: true, Diagnosed: true, Assets: 3, AddedAssets: 3, SkippedExecutableAssets: 1,
            ExclusionReason: "executable-or-shortcut", Status: "completed" }, "Executable exclusion mismatch: " + receipt);
        var project = ProjectRepository.Open(p.Binding.PlannedOutputRoot);
        Require(project.Document.CoExtraction is { IntakeVerification: "host-verified", Provenance.Note: "Host verified" } &&
            project.Assets.Count == 3 && project.Assets.All(a => a.Sha256 != sha) &&
            !Directory.EnumerateFiles(project.Root, name, SearchOption.AllDirectories).Any(), "Rejected MZ became a project asset.");
        foreach (var asset in project.Assets)
        {
            using var raw = File.OpenRead(asset.RawPath);
            if (asset.Kind == "script") Require(!ProbeSource.HasMultipleLinks(raw), "Editable script shares storage.");
            if (!asset.Name.StartsWith("extract/", StringComparison.Ordinal)) continue;
            using var staged = File.OpenRead(SafeFiles.Child(p.Binding.StagingRoot, asset.Name));
            ProbeSource.RequireDistinct(raw, staged);
            Require(!ProbeSource.HasMultipleLinks(staged), "Stage linked across trust domains.");
        }
        var external = ExternalIngest.Prepare(Path.Combine(p.Binding.StagingRoot, "extract"), Path.Combine(root, "other"),
            p.Portable, null, null, null, p.Binding.SourceRoot, null, false, false, default);
        Require(external.Files.All(a => a.Path != name) && external.Warnings.Any(s => s == name + ExternalMediaProbe.ExecutableWarning),
            "Preflight counted executable.");
        var actual = ExternalIngest.Run(external, null, default);
        Require(actual.Project.Assets.Count == external.Files.Count && actual.Project.Assets.All(a => a.Sha256 != sha),
            "External intake drifted from preflight.");
        DataJson.Save(Path.Combine(root, "excluded.json"), receipt);
    }

    private static void ExternalStamp(string root)
    {
        var p = Fixture(root);
        string salvage = Path.Combine(root, "salvage");
        var bridge = new CoTaskCommitBridge(p.Portable)
        {
            AfterPreflight = () =>
            {
                string staged = Directory.EnumerateDirectories(p.Binding.StagingRoot, ".intake-*").Single();
                // The private bundle now contains only control files and text witnesses.
                // Reconstruct a *separate*, untrusted external import from the synthetic fixture.
                foreach (string relative in p.Batch.Members.Select(m => "extract/" + m.RelativePath)
                    .Concat(p.Batch.Images.Select(i => i.RelativePath)))
                {
                    Require(!File.Exists(SafeFiles.Child(staged, relative)), "Duplicate asset in private bundle.");
                    string copy = SafeFiles.Child(salvage, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    File.Copy(SafeFiles.Child(p.Binding.StagingRoot, relative), copy);
                }
                foreach (string file in Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories))
                {
                    string copy = Path.Combine(salvage, Path.GetRelativePath(staged, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                    File.Copy(file, copy);
                }
                throw new IOException("recover staged inputs manually");
            }
        };
        var failed = bridge.Finish(p.Binding, CoWritePolicy.CreateProject, false, p.Batch, default);
        string manifest = Path.Combine(salvage, ExternalIngest.ManifestName);
        string text = File.ReadAllText(manifest);
        Require(!failed.Written && text.Contains("Pending verification") && !text.Contains("Host verified"),
            "Unverified bundle stamped early.");
        foreach (bool forged in new[] { false, true })
        {
            if (forged) File.WriteAllText(manifest, text.Replace("Pending verification", "Host verified"));
            string target = Path.Combine(root, forged ? "forged" : "external");
            var plan = ExternalIngest.Prepare(salvage, target, p.Portable, manifest, null, null,
                p.Binding.SourceRoot, null, false, false, default);
            _ = ExternalIngest.Run(plan, null, default, strict: true);
            var project = ProjectRepository.Open(target);
            Require(project.Document.CoExtraction is { IntakeVerification: "external-unverified", Provenance.Agent: "External" } &&
                !File.ReadAllText(project.ProjectFile).Contains("Host verified") &&
                !File.ReadAllText(Path.Combine(target, "诊断", "外部共解入库.json")).Contains("Host verified"),
                "External import inherited a host stamp.");
        }
    }
}
