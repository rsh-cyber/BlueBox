using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicCComposeGuardTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-085 PIMG free space drops after one publication, journal and continuation survive", () =>
        {
            var fixture = new Probe(root);
            int writes = 0;
            var limits = new CoPimgLimits(Available: () => writes == 0 ? long.MaxValue : 256L << 20,
                Writing: () => writes++);
            var partial = fixture.Compose(limits: limits);
            Require(writes == 1, "An output was written after space ran out.");
            fixture.CheckPartial(partial, "disk-space-low");
            fixture.Resume();
        });

        test("TASK-085 PIMG file quota preserves the first image and resumes the rest", () =>
        {
            var fixture = new Probe(root);
            fixture.CheckPartial(fixture.Compose(files: 1), "budget-exceeded");
            fixture.Resume();
        });

        test("TASK-085 PIMG encoded byte quota is checked before the first write", () =>
        {
            var fixture = new Probe(root);
            int writes = 0;
            var summary = fixture.Compose(bytes: 1, limits: new(Writing: () => writes++));
            Require(summary is { Status: "partial", ComposedCount: 0, BytesWritten: 0, QuotaBlocked: true,
                HasMore: false, CanResume: false, RemainingPlans: 4, EstimatedRemainingBytes: > 0 } && writes == 0 &&
                fixture.Outputs("composed").Length == 0, "A PNG was written beyond its encoded byte budget.");
            fixture.CheckClean();
        });

        test("TASK-095 CG exact fit, safe byte stop, bounded retry and monotone render/reuse counters", () =>
        {
            var progress = new List<CoStepProgress>();
            var full = new Probe(root);
            var baseline = full.Compose(progress: progress.Add);
            Require(baseline is { CompletedPlans: 4, RemainingPlans: 0, EstimatedRemainingBytes: 0, QuotaBlocked: false } &&
                Monotone(progress) && progress[^1] is { CompletedItems: 4, TotalItems: 4, NewlyProduced: 4, ReusedItems: 0 }
                && progress[^1].WrittenBytes == baseline.BytesWritten, "Missing live CG progress.");
            var exact = new Probe(root).Compose(bytes: baseline.BytesWritten);
            Require(exact is { QuotaBlocked: false, CompletedPlans: 4, HasMore: false, RemainingPlans: 0 } &&
                exact.BytesWritten == baseline.BytesWritten, "Exact fit blocked.");
            var fixture = new Probe(root);
            var page = fixture.Compose(bytes: baseline.BytesWritten - 1);
            Require(page is { Status: "partial", QuotaBlocked: true, CompletedPlans: 3, RemainingPlans: 1,
                CanResume: false, HasMore: false, SampleLimited: true, UnresolvedCount: 0, QuotaHint: not null } &&
                page.EstimatedRemainingBytes + page.BytesWritten == baseline.BytesWritten &&
                fixture.Outputs("composed").Length == 3, "Byte block became a failure or a resumable page.");
            progress.Clear();
            var retry = fixture.Compose(bytes: page.EstimatedRemainingBytes - 1, progress: progress.Add);
            Require(retry is { QuotaBlocked: true, CompletedPlans: 3, SkippedExistingCount: 3, RemainingPlans: 1,
                CanResume: false, HasMore: false, BytesWritten: 0 } && Monotone(progress) &&
                progress[^1] is { CompletedItems: 3, TotalItems: 4, NewlyProduced: 0, ReusedItems: 3, WrittenBytes: 0 },
                "Unchanged budget allowed a retry loop or charged a reused output.");
            fixture.CheckClean();

            static bool Monotone(List<CoStepProgress> ticks) =>
                ticks.All(p => p.LastProgressAtUtc != null && p.CompletedItems == p.NewlyProduced + p.ReusedItems &&
                    p.CompletedItems <= p.TotalItems) &&
                ticks.Zip(ticks.Skip(1)).All(t => t.First.CompletedItems <= t.Second.CompletedItems &&
                    t.Second.CompletedItems <= t.First.CompletedItems + 1 && t.First.WrittenBytes <= t.Second.WrittenBytes);
        });

        test("TASK-085 PIMG cancel mid PNG drops only the incomplete file, next call continues", () =>
        {
            var fixture = new Probe(root);
            using var operation = new CancellationTokenSource();
            using var session = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(operation.Token, session.Token);
            int writes = 0;
            var partial = fixture.Compose(token: linked.Token, limits: new(Writing: () =>
            {
                if (++writes == 2) operation.Cancel();
            }));
            Require(writes == 2 && !session.IsCancellationRequested, "Operation cancellation was not isolated.");
            fixture.CheckPartial(partial, "cancelled");
            fixture.Resume();
        });

        test("TASK-085 PIMG session stop mid raw layer preserves only verified bytes and blocks new work", () =>
        {
            var fixture = new Probe(root);
            using var session = new CancellationTokenSource();
            using var operation = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(operation.Token, session.Token);
            int writes = 0;
            var partial = fixture.Compose(raw: true, token: linked.Token, limits: new(Writing: () =>
            {
                if (++writes == 2) session.Cancel();
            }));
            Require(writes == 2 && !operation.IsCancellationRequested, "Stop did not interrupt the second write.");
            fixture.CheckPartial(partial, "cancelled", raw: true);
            var stopped = fixture.Compose(raw: true, token: session.Token);
            Require(stopped is { Status: "cancelled", ExportedLayerCount: 0, ComposedCount: 0, BytesWritten: 0 } &&
                fixture.Outputs("layers").Length == 1 && fixture.Outputs("composed").Length == 0,
                "Stopped session continued publishing.");
            fixture.CheckClean();
        });

        test("TASK-085 PIMG rejects a same-length staged file replacement", () =>
        {
            var fixture = new Probe(root);
            byte[] bytes = File.ReadAllBytes(fixture.Input);
            bytes[^1] ^= 1;
            File.WriteAllBytes(fixture.Input, bytes);
            var result = fixture.Compose(raw: true);
            Require(result is { Status: "input-changed", ComposedCount: 0, ExportedLayerCount: 0, BytesWritten: 0 } &&
                File.ReadAllBytes(fixture.Input).AsSpan().SequenceEqual(bytes), "Replacement input accepted or changed.");
            fixture.CheckClean(expectOriginal: false);
        });

        test("TASK-085 PIMG rejects a reparse point even when its target is inside the test directory", () =>
        {
            var fixture = new Probe(root);
            string link = Path.Combine(fixture.Root, "composed");
            string target = Directory.CreateDirectory(Path.Combine(fixture.Root, "untouched")).FullName;
            try
            {
                Task045EngineUpdateHardeningTests.CreateJunction(link, target);
                var result = fixture.Compose();
                Require(result is { Status: "unsafe-path", ComposedCount: 0, BytesWritten: 0 } &&
                    !Directory.EnumerateFileSystemEntries(target).Any(), "Output escaped through a reparse point.");
            }
            finally
            {
                if (Directory.Exists(link) && File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint))
                    Directory.Delete(link);
            }
            fixture.CheckClean();
        });
    }

    private sealed class Probe
    {
        private readonly CoPimgStage stage = new();
        private readonly CoHxTarget target;
        internal string Root { get; }
        internal string Input { get; }

        internal Probe(string root)
        {
            Root = Path.Combine(root, "guard-" + Guid.NewGuid().ToString("N"));
            Input = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "extract")).FullName, "guard.psb");
            byte[] bytes = TopicCComposePlanTests.Fixture();
            File.WriteAllBytes(Input, bytes);
            string hash = SafeFiles.HashFile(Input);
            target = new("fixture", Input, hash, "fixture.xp3");
            var id = new CoHxMemberIdentity("edition", target.RelativePath, hash, 1, "original", 0, 1, "", "",
                MappedPayload.Adler(bytes).ToString("X8"));
            stage.Remember(new CoHxReceipt(id, "verified", bytes.LongLength, hash, id.ExpectedAdler32,
                "PSB", "guard.psb", "anonymous"));
        }

        internal CoHxComposeSummary Compose(long bytes = 1 << 20, int files = 16, bool raw = false,
            CancellationToken token = default, CoPimgLimits? limits = null, Action<CoStepProgress>? progress = null)
        {
            var command = new CoTaskCommand("invoke", "fixture", Guid.NewGuid().ToString("N"),
                ToolId: CoHxPlan.Compose, Scope: "staged", ExportLayers: raw) { ReportProgress = progress };
            return stage.Compose(Root, "edition", [target], command, bytes, files, token, limits);
        }

        internal string[] Outputs(string kind)
        {
            string folder = Path.Combine(Root, kind);
            return Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories) : [];
        }

        internal void CheckPartial(CoHxComposeSummary result, string reason, bool raw = false)
        {
            string[] files = Outputs(raw ? "layers" : "composed");
            Require(result.Status == reason && result.UnresolvedReasons.GetValueOrDefault(reason) == 1 &&
                result.ExportedLayerCount == (raw ? 1 : 0) && result.ComposedCount == (raw ? 0 : 1) &&
                files.Length == 1 && result.BytesWritten == new FileInfo(files[0]).Length &&
                Outputs(raw ? "composed" : "layers").Length == 0, $"Partial output mismatch: {result.Status}.");
            var saved = JsonSerializer.Deserialize<CoHxComposeSummary>(File.ReadAllBytes(Path.Combine(Root, result.Summary)),
                CoTaskWire.Json);
            Require(saved != null && saved.Status == reason && saved.BytesWritten == result.BytesWritten &&
                File.ReadLines(Path.Combine(Root, result.Manifest)).Last().Contains(reason, StringComparison.Ordinal),
                "Partial result missing from the saved journal or summary.");
            CheckClean();
        }

        internal void Resume()
        {
            var resumed = Compose(files: 3);
            Require(resumed is { Status: "verified", ComposedCount: 3, SkippedExistingCount: 1, UnresolvedCount: 0 } &&
                Outputs("composed").Length == 4, $"Continuation failed: {resumed.Status}.");
            CheckClean();
        }

        internal void CheckClean(bool expectOriginal = true) =>
            Require((!expectOriginal || SafeFiles.HashFile(Input) == target.Sha256) &&
                !Directory.EnumerateFiles(Root, "*.part", SearchOption.AllDirectories).Any(),
                "Staged input was changed or a partial output was left behind.");
    }
}
