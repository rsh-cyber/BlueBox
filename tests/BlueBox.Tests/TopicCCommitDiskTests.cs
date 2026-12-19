using System.IO;
using System.Buffers.Binary;
using BlueBox.Core;
using static Task029CliTests;

internal static partial class TopicCIntakeCommitTests
{
    private static void DiskTests(string root, Action<string, Action> test)
    {
        test("TASK-094 combined and independent volume checks abort before any copy", () => Shortfall(root));
        test("TASK-094 single private payload, original remains independent, no duplicate intake", () => Peak(root));
        test("TASK-094 disk pressure changes while writing, reserve protected", () => Pressure(root));
        foreach (var (stage, category, retry, fault) in new (string, string, string, Exception)[]
        {
            ("ingest-copy","disk-space-low","free-space-first",new IOException("full",unchecked((int)0x80070070))),
            ("organize","disk-space-low","free-space-first",new IOException("full",unchecked((int)0x80070027))),
            ("atomic-publish","path-locked","unlock-or-retry",new IOException("lock",unchecked((int)0x80070020))),
            ("organize","io-error","retry-now",new IOException()),
            ("ingest-copy","cancelled","recover-from-stage",new OperationCanceledException()),
            ("reopen-verify","timeout","retry-now",new TimeoutException()),
            ("register","registration-busy","unlock-or-retry",new IOException("busy")),
            ("ingest-copy","access-denied","unlock-or-retry",new UnauthorizedAccessException())
        })
        {
            test($"TASK-094 {stage} retains passed preflight and reports {category}", () =>
            {
                var p = Fixture(Area(root));
                var script = SafeFiles.HashFile(p.Script);
                bool once = true;
                int registrations = 0;
                var bridge = new CoTaskCommitBridge(p.Portable, _ => registrations++)
                {
                    Fault = name =>
                    {
                        if (name == stage && once) { once = false; throw fault; }
                    }
                };
                var r = bridge.Finish(p.Binding, CoWritePolicy.CreateProject, true, p.Batch, default);
                bool published = stage is "reopen-verify" or "register";
                Require(r is { PreflightPassed:true, PreflightState:"passed", ManifestBytes:>0, DialogueBytes:>0,
                    WrittenAssets:0, WrittenDialogues:0, CleanupState:"cleaned", Registered:false } &&
                    r.Written == published && r.ErrorCategory == category && r.FailedStage == stage &&
                    r.RetryClass == retry && r.Advice()?.Length > 0 && registrations == 0 &&
                    Directory.Exists(p.Binding.PlannedOutputRoot) == published && script == SafeFiles.HashFile(p.Script), r.ToString());
                NoPartial(p);
                var recovered = bridge.Finish(p.Binding, CoWritePolicy.CreateProject, true, p.Batch, default);
                Require(recovered is { Status:"completed", FailedStage:"none", ErrorCategory:"none", Registered:true,
                    WrittenAssets:3, WrittenDialogues:1 } && registrations == 1 && (!published || r.ProjectId == recovered.ProjectId),
                    "unexpected retry " + recovered);
            });
        }
        if (Environment.GetEnvironmentVariable("BLUEBOX_094_LEGACY") is { Length: > 0 } state)
            test("TASK-094 read-only legacy recognition with no host seal", () =>
            {
                string stage = Path.Combine(state, "Data", "co-tasks", "bfd8fa6ec2aa4b6c8252c4a060cc4696");
                var info = CoStageRecovery.Inspect(state, stage);
                Require(info is { Protected:true, ExternalOnly:true, Published:false } &&
                    info.Reason.Contains("唯一未建库成果") && !File.Exists(Path.Combine(stage,CoStageRecovery.FileName)), "legacy classification");
                DataJson.Save(Path.Combine(root, "legacy-inspection.json"), new { info.Protected, info.ExternalOnly, info.Published, info.Reason });
            });
    }

    private static void NoPartial(Packet p) => Require(
        !Directory.EnumerateDirectories(p.Binding.StagingRoot,".intake-*").Any() &&
        !Directory.EnumerateDirectories(Path.GetDirectoryName(p.Binding.PlannedOutputRoot)!,".bluebox-ingest-*").Any(),
        "private copy left behind");

    private static void Shortfall(string root)
    {
        var p = Fixture(Area(root));
        var measurements = new List<CoVolumeEstimate[]>();
        foreach (string fail in new[] { "combined", "prepare", "project" })
        {
            var bridge = new CoTaskCommitBridge(p.Portable)
            {
                ReserveFloor = 999,
                Probe = path =>
                {
                    string id = fail == "combined" ? fail : path == p.Binding.StagingRoot ? "prepare" : "project";
                    return new(id, id == fail ? 8192 : 1L << 35, 4096);
                },
                AfterPreflight = () => throw new InvalidOperationException()
            };
            var r = bridge.Finish(p.Binding, CoWritePolicy.CreateProject, false, p.Batch, default);
            Require(r is { FailedStage:"disk-check", ErrorCategory:"disk-space-low", PreflightState:"failed",
                Written:false, CleanupState:"not-needed", ManifestBytes:0, DialogueBytes:0, RetryClass:"free-space-first" } &&
                r.Volumes.Length == (fail == "combined" ? 1 : 2) && r.Volumes.Single(v => v.ShortfallBytes > 0).Role == fail &&
                r.ShortfallBytes == r.EstimatedPeakBytes + 999 - 8192 &&
                !Directory.Exists(p.Binding.PlannedOutputRoot), r.ToString());
            NoPartial(p);
            measurements.Add(r.Volumes);
        }
        Require(measurements[0][0].EstimatedPeakBytes == measurements[1].Sum(v => v.EstimatedPeakBytes), "volume accounting");
        DataJson.Save(Path.Combine(root,"task094-volumes.json"), measurements);
    }

    private static void Pressure(string root)
    {
        var p = Fixture(Area(root));
        int queries = 0;
        bool started = false;
        var b = new CoTaskCommitBridge(p.Portable)
        {
            Fault = step => started = step == "organize",
            Probe = _ => new("mock", started && ++queries > 1 ? 8 : 1L << 35, 4096)
        };
        var r = b.Finish(p.Binding, CoWritePolicy.CreateProject, false, p.Batch, default);
        Require(r is { FailedStage:"organize", ErrorCategory:"disk-space-low", PreflightState:"passed",
            CleanupState:"cleaned", Written:false } && queries > 1 && !Directory.Exists(p.Binding.PlannedOutputRoot), r.ToString());
        NoPartial(p);
    }

    private static void Peak(string root)
    {
        var p = Fixture(Area(root));
        byte[] wave = Task030PatchTests.Wave();
        Array.Resize(ref wave, (16 << 20) + 44);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(4), wave.Length - 8);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(40), wave.Length - 44);
        var audio = p.Batch.Members[1];
        string path = Path.Combine(p.Binding.StagingRoot, "extract", audio.RelativePath);
        File.WriteAllBytes(path, wave);
        var hash = SafeFiles.HashFile(path);
        string adler = MappedPayload.Adler(wave).ToString("X8");
        p.Batch.Members[1] = audio with { Identity = audio.Identity with { ExpectedAdler32 = adler },
            Bytes = wave.Length, Sha256 = hash, ActualAdler32 = adler };
        long privateBytes = 0, metadata = 0;
        var b = new CoTaskCommitBridge(p.Portable)
        {
            Fault = step =>
            {
                if (step != "atomic-publish") return;
                var intake = Directory.GetDirectories(p.Binding.StagingRoot, ".intake-*").Single();
                Require(!Directory.Exists(Path.Combine(intake, "extract")) && !Directory.Exists(Path.Combine(intake,"composed")), "payload in intake");
                metadata = Directory.EnumerateFiles(intake,"*",SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
                var tmp = Directory.GetDirectories(Path.GetDirectoryName(p.Binding.PlannedOutputRoot)!, ".bluebox-ingest-*").Single();
                using var original = File.OpenRead(path);
                string sourceId = ProbeSource.WindowsIdentity(original.SafeFileHandle);
                var ids = new HashSet<string>();
                foreach (string file in Directory.EnumerateFiles(tmp,"*",SearchOption.AllDirectories))
                {
                    using var s = File.OpenRead(file);
                    string id = ProbeSource.WindowsIdentity(s.SafeFileHandle);
                    Require(id != sourceId, "linked back into stage");
                    if (ids.Add(id)) privateBytes += s.Length;
                }
            }
        };
        var r = b.Finish(p.Binding, CoWritePolicy.CreateProject, false, p.Batch, default);
        long payload = p.Batch.Members.Sum(m => m.Bytes);
        Require(r.Status == "completed" && metadata > 0 && metadata < 65536 && privateBytes >= payload &&
            privateBytes + metadata < payload * 1.15 && hash == SafeFiles.HashFile(path), r + $" {metadata}/{privateBytes}");
        NoPartial(p);
        DataJson.Save(Path.Combine(root,"task094-peak.json"), new { payload, metadata, privateBytes,
            beforeMinimum = 2 * payload, observedAtPublish = privateBytes + metadata,
            multiple = (privateBytes + metadata) / (double)payload, r.Volumes });
    }
}
