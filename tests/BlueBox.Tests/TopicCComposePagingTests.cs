using System.Diagnostics;
using System.IO;
using System.Text;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCComposeTests
{
    private const string PageMap = """
        smile,scene,seton,face:base
        plain,scene,seton,detail:base
        event,scene,seton,detail:face:base
        hidden,scene,seton,off:base
        reverse,scene,seton,face:detail:base
        """;

    private static void RunPaging(string root, Action<string, Action> test)
    {
        test("TASK-091 CG pages advance on new PNGs only and verify ordered plans across catalogs",
            () => ComposePages(root));
        test("TASK-091 CG distinguishes non-image PSB, uncomposable stacks and decoder failures", () =>
        {
            var mixed = new PageProbe(root, ("motion.psb", TopicCComposePlanTests.Fixture("motion")),
                ("unknown.psb", TopicCComposePlanTests.Fixture("non-image")),
                ("anonymous.psb", PsbScenarioTests.ScenarioFixture(2)), ("image.psb", TopicCComposePlanTests.Fixture()));
            Require(mixed.Run() is { Status: "verified", ContainerCount: 1, NonPimgContainerCount: 3,
                ComposedCount: 4, UnresolvedCount: 0, DecodeFailed: 0 }, "Non-PIMG inflated decoder failures.");
            var bare = new PageProbe(root, ("bare.pimg", TopicCComposePlanTests.Fixture("csv-stack")));
            Require(bare.Run() is { Status: "partial", UncomposableCount: 3, ComposedCount: 1, DecodeFailed: 0, HasMore: false },
                "Orphan patches consumed the remaining queue or counted as decoder failures.");
            var corrupt = new PageProbe(root, ("damaged.pimg", TopicCComposePlanTests.Fixture("corrupt")));
            Require(corrupt.Run() is { NonPimgContainerCount: 0, DecodeFailed: > 0, HasMore: false },
                "Damaged image was mislabeled as a non-image PSB.");
        });
        test("TASK-091 CG grouped container verification saves reads and preserves all decoded pixels",
            () => MeasureContainerReads(root));
    }

    private static void ComposePages(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "cg-pages-source")).FullName;
        string stage = Path.Combine(root, "cg-pages-stage");
        string package = Path.Combine(source, "fixture.xp3");
        Task067Xp3ModernTests.WriteCoPackedPlain(package, ("scene.pimg", TopicCComposePlanTests.Fixture("csv-stack")),
            ("imagediffmap.csv", Encoding.UTF8.GetBytes(PageMap)),
            ("other.csv", Encoding.UTF8.GetBytes(PageMap.Replace("smile", "happy", StringComparison.Ordinal))));
        string holder = Path.Combine(source, "holder.exe");
        File.WriteAllText(holder, "inert");
        string[] tools = [CoHxPlan.Extract, CoHxPlan.Compose];
        var binding = Binding(source, stage, new() { ["demo"] = package }) with
        {
            HxPlan = new(new string('A', 32), new string('B', 64), SafeFiles.HashFile(holder), ["demo"]),
            Components = new() { [CoHxPlan.Component] = holder }, Tools = tools
        };
        using var worker = new CoWorkerHost(Worker, stage);
        using var task = new CoTaskPolicy(binding, worker);
        Require(task.Decide(true, ["demo"], tools, CoWritePolicy.StageOnly, false, [CoHxPlan.Component]), "Card failed.");
        worker.SetProfileConsent(true);
        var extraction = Send(task, new("invoke", task.TaskId, "extract", "demo", CoHxPlan.Extract, Scope: "package"));
        Require(extraction.Ok && extraction.Step?.HxExtract?.ExtractedCount == 3, "Synthetic extraction failed.");
        worker.SetProfileConsent(false);
        var pages = new List<CoHxComposeSummary>();
        var outputs = new List<CoPimgOutput>();
        for (int i = 0; i < 4; ++i)
        {
            string call = $"page-{i}";
            var before = task.Snapshot();
            var reply = Send(task, Compose(task, call, max: 2));
            var page = reply.Step?.HxCompose ?? throw new InvalidDataException(reply.Code);
            pages.Add(page);
            outputs.AddRange(Rows<CoPimgOutput>(stage, call, "composed"));
            Require(reply.Ok && page.DiffPlanCount == 6 && page.ComposedCount == (i < 3 ? 2 : 0) &&
                page.SkippedExistingCount == 2 * i && page.RemainingPlans == Math.Max(0, 4 - 2 * i) &&
                page.HasMore == (i < 2) && page.SampleLimited == page.HasMore &&
                task.Snapshot().FilesLeft == before.FilesLeft - page.ComposedCount &&
                task.Snapshot().BytesLeft == before.BytesLeft - page.BytesWritten && (page.BytesWritten == 0) == (i == 3),
                $"Page {i} made incorrect progress: {page.Status}, {page.ComposedCount} new, " +
                $"{page.SkippedExistingCount} reused, {page.RemainingPlans} remaining.");
        }
        Require(outputs.Count == 6 && outputs.All(o => o.PlanId?.Length == 64 && o.ContainerSha256?.Length == 64) &&
            outputs.Select(o => o.PlanId).Distinct().Count() == 6 &&
            outputs.Count(o => o.CatalogSha256?.Length == 64) == 5 &&
            outputs.Any(o => o.StackLayerIds.SequenceEqual([10, 11, 12])) &&
            outputs.Any(o => o.StackLayerIds.SequenceEqual([10, 12, 11])), "Ordered plan identity lost.");
        var damaged = outputs.Last();
        File.WriteAllText(SafeFiles.Child(stage, damaged.RelativePath), "corrupt");
        var repair = Send(task, Compose(task, "fix", max: 1));
        Require(repair.Ok && repair.Step?.HxCompose is { ComposedCount: 1, SkippedExistingCount: 5, HasMore: false } &&
            Rows<CoPimgOutput>(stage, "fix", "composed").Single() is { Repaired: true } fixedImage &&
            fixedImage.PlanId == damaged.PlanId && fixedImage.Proof == damaged.Proof, "Damaged PNG blocked a page.");
        var swapped = Send(task, Compose(task, "swapped", max: 1) with { DiffMapPath = "other.csv" });
        Require(swapped.Ok && swapped.Step?.HxCompose is { ComposedCount: 0, SkippedExistingCount: 6, RemainingPlans: 0,
                UniqueImages: 6, CrossCatalogReused: 6, BytesWritten: 0 } &&
            !Rows<CoPimgOutput>(stage, "swapped", "composed").Any() &&
            Rows<CoPimgOutput>(stage, "swapped", "skipped-existing").Single(o => o.CatalogTag == "happy") is { } alias &&
            outputs.Single(o => o.CatalogTag == "smile") is { } original && alias.PlanId == original.PlanId &&
            alias.RelativePath == original.RelativePath && alias.CatalogSha256 != original.CatalogSha256 &&
            worker.ActualProcessStartCount == 0, "Changed labels lost their provenance, duplicated a PNG or launched a worker.");
        DataJson.Save(Path.Combine(root, "cg-pages.json"), new { pages, repair = repair.Step?.HxCompose,
            swapped = swapped.Step?.HxCompose, plans = outputs.Select(o => new { o.PlanId, o.StackLayerIds }) });
    }

    private sealed class PageProbe
    {
        private readonly CoPimgStage stage = new();
        private readonly CoHxTarget target;
        internal string Root { get; }

        internal PageProbe(string root, params (string Name, byte[] Bytes)[] files)
        {
            Root = Path.Combine(root, "cg-" + Guid.NewGuid().ToString("N"));
            string extract = Directory.CreateDirectory(Path.Combine(Root, "extract")).FullName;
            foreach (var file in files) File.WriteAllBytes(Path.Combine(extract, file.Name), file.Bytes);
            string first = Path.Combine(extract, files[0].Name);
            target = new("demo", first, SafeFiles.HashFile(first), "fixture.xp3");
            int index = 0;
            foreach (var (name, bytes) in files)
            {
                var id = new CoHxMemberIdentity("edition", target.RelativePath, target.Sha256, ++index, name,
                    -1, 0, "", "", MappedPayload.Adler(bytes).ToString("X8"));
                stage.Remember(new CoHxReceipt(id, "verified", bytes.LongLength, SafeFiles.HashFile(Path.Combine(extract, name)),
                    id.ExpectedAdler32, name.EndsWith(".csv", StringComparison.Ordinal) ? "CSV" : "PSB", name, "outer-plain"));
            }
        }

        internal CoHxComposeSummary Run(CoPimgLimits? limits = null, Action<CoStepProgress>? report = null) =>
            stage.Compose(Root, "edition", [target], new("invoke", "task", "group", ToolId: CoHxPlan.Compose,
                Scope: "staged") { ReportProgress = report }, 1 << 24, 32, default, limits);
    }

    private static void MeasureContainerReads(string root)
    {
        byte[] bytes = TopicCComposePlanTests.Fixture("csv-stack");
        Array.Resize(ref bytes, 8 << 20); // Pad beyond the last resource to make full-container I/O measurable.
        byte[] map = Encoding.UTF8.GetBytes(PageMap);
        var probe = new PageProbe(root, ("scene.pimg", bytes), ("imagediffmap.csv", map));
        string path = Path.Combine(probe.Root, "extract", "scene.pimg");
        string digest = SafeFiles.HashFile(path);
        int beforeCount = 0, afterCount = 0;
        long beforeBytes = 0, afterBytes = 0;
        TimeSpan before = TimeSpan.Zero, after = TimeSpan.Zero;
        FileStream ReadVerified()
        {
            long start = Stopwatch.GetTimestamp();
            var file = File.OpenRead(SafeFiles.CheckProjectPath(probe.Root, SafeFiles.Child(probe.Root, "extract/scene.pimg")));
            try
            {
                Require(file.Length == bytes.Length && SafeFiles.HashStream(file, default) == digest, "Container changed.");
                file.Position = 0;
                beforeCount++;
                beforeBytes += file.Length;
                before += Stopwatch.GetElapsedTime(start);
                return file;
            }
            catch { file.Dispose(); throw; }
        }
        PimgContainer model;
        using (var source = ReadVerified()) model = PsbPimgComposition.Read(source);
        var mapped = KirikiriCgDiffCatalog.Audit(null, map, [("scene.pimg", false, model)], default)
            .Details.Where(d => d.Plan != null).Select(d => d.Plan!);
        var plans = mapped.Concat(model.Plans.Where(p => p.Error == null)).ToArray();
        var pixels = new List<string>();
        foreach (var plan in plans)
        {
            using var input = ReadVerified();
            pixels.Add(PsbPimgComposer.Render(input, model, plan).PixelSha256);
        }
        var progress = new List<CoStepProgress>();
        var result = probe.Run(new(ContainerVerified: (length, elapsed) =>
        {
            afterCount++;
            afterBytes += length;
            after += elapsed;
        }), progress.Add);
        Require(progress.FirstOrDefault() is { Stage: CoHxPlan.Compose, CurrentPackageId: null },
            $"Missing compose stage announcement for the render queue ({result.Status}).");
        Require(progress.LastOrDefault() is { Stage: CoHxPlan.Compose, CurrentPackageId: "demo", PackageIndex: 1,
            PackageCount: 1, ProcessedMembers: 1 }, "Six plans for one input counted as multiple members.");
        var outputs = Rows<CoPimgOutput>(probe.Root, "group", "composed").ToArray();
        Require(beforeCount == 7 && afterCount == 1 && outputs.Length == 6 && result.ComposedCount == 6 &&
            pixels.Order().SequenceEqual(outputs.Select(o => o.Proof!.PixelSha256).Order()),
            "Unexpected container opens or changed pixels.");
        DataJson.Save(Path.Combine(root, "cg-perf.json"), new
        {
            synthetic = true, plans = plans.Length, containerBytes = bytes.Length,
            method = "One padded PIMG, metadata plus six render plans. Elapsed time covers open, length, SHA-256 and rewind only.",
            before = new { opens = beforeCount, hashes = beforeCount, bytesRead = beforeBytes, elapsedMs = before.TotalMilliseconds },
            after = new { opens = afterCount, hashes = afterCount, bytesRead = afterBytes, elapsedMs = after.TotalMilliseconds },
            samePixels = true
        });
    }
}
