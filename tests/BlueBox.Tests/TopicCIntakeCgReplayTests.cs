using System.Diagnostics;
using System.IO;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeCommitTests
{
    // Do not run a project open, upgrade, resume, cleanup or repair on a user's project.
    // The legacy planner reconstructs and verifies the stacks in memory using read handles.
    private static void DiscoverCg(string root, string source)
    {
        var watch = Stopwatch.StartNew();
        source = Path.GetFullPath(source);
        AgentPaths.KeepDisjoint(source, root);
        string Checked(string relative) => SafeFiles.CheckProjectPath(source, SafeFiles.Child(source, relative));
        string header = Checked(CoExtractionPatchSnapshots.ProjectIndex);
        string index = Checked("assets.jsonl");
        var document = DataJson.Load<ProjectDocument>(header);
        if (document.CoExtraction?.HostEvidence?.CgCoverage is not { UniqueImages: 560, RemainingPlans: 3757,
                ResumeCatalogSha256: null } coverage || File.Exists(Checked(CgCatalog)))
            throw new InvalidDataException("Expected the unmodified legacy host catalog.");
        string headerDigest = SafeFiles.HashFile(header), indexDigest = SafeFiles.HashFile(index);
        var project = new ProjectSession
        {
            Root = source, Document = document, Assets = DataJson.ReadLines<AssetRecord>(index).ToList()
        };
        Require(project.Assets.Count == document.AssetCount, "Legacy project asset count mismatch.");
        var catalog = ProjectCgResumePlanner.Build(project, null, null, default, (completed, total) =>
        {
            if (completed % 50 == 0 || completed == total)
                Console.WriteLine($"TASK-100 verified legacy inputs {completed}/{total}.");
        }) ?? throw new InvalidDataException("Legacy catalog not recoverable.");
        int completed = catalog.Plans.Count(plan => plan.OutputAssetId != null);
        int verified = completed + catalog.OtherCompleted.Length;
        int remaining = catalog.Plans.Length - completed;
        var patch = catalog.Plans.Where(plan => plan.Tag.StartsWith("ev111m", StringComparison.OrdinalIgnoreCase)).ToArray();
        string[] tags = Enumerable.Range(0, 12).Select(i => "ev111m" + (char)('a' + i)).ToArray();
        bool correctPatch = patch.Length == 12 && patch.All(p => p is { Package: "patch.xp3",
            ContainerAssetId: "extract/ev111a.pimg", Width: 1920, Height: 1080, OutputAssetId: null }) &&
            tags.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(patch.Select(p => p.Tag));
        bool unchanged = headerDigest == SafeFiles.HashFile(header) && indexDigest == SafeFiles.HashFile(index) &&
            !File.Exists(Checked(CgCatalog));
        DataJson.Save(Path.Combine(root, "task100-cg-discover.json"), new
        {
            mode = "read-only-in-memory", document.AssetCount, headerAndIndexUnchanged = unchanged,
            reportedCompleted = coverage.UniqueImages, reportedRemaining = coverage.RemainingPlans,
            containerCount = catalog.Containers.Length,
            anonymous = catalog.Containers.Count(item => item.LogicalName == null),
            plans = catalog.Plans.Length, completed, otherCompleted = catalog.OtherCompleted.Length,
            beforeDeduplication = catalog.Plans.Sum(p => 1 + (p.EquivalentPlans?.Length ?? 0)),
            duplicateKeys = catalog.Plans.Where(p => p.EquivalentPlans != null).Select(p =>
                new { p.Tag, p.ContainerAssetId, p.ContainerSha256, p.OrderedLayerIds, p.RenderVersion, p.EquivalentPlans }),
            verifiedImages = verified, remaining, differenceFromReported = remaining - coverage.RemainingPlans,
            catalog.UnsupportedMultiContainerCount, catalog.MappedMissingContainer, catalog.InvalidStacks,
            ev111m = new { count = patch.Length, correctPatch }, elapsedMs = watch.ElapsedMilliseconds
        });
        Require(unchanged && verified == coverage.UniqueImages && correctPatch && catalog.UnsupportedMultiContainerCount == 38,
            $"Discovery mismatch. Verified {verified}, pending {remaining}, patch plans {patch.Length}.");
    }

    // This opt-in check reads the old project's header and index, never opens it as a
    // session. Every mutable operation, including lock acquisition, targets the private copy.
    private static void ReplayCg(string root, string source)
    {
        AgentPaths.KeepDisjoint(source, root);
        string work = Area(root);
        try { ReplayCgCopy(root, work, source); }
        finally
        {
            if (SafeFiles.Within(work, root) && Directory.Exists(work))
            {
                AgentPaths.CheckProjectTree(work, default);
                Directory.Delete(work, recursive: true);
            }
        }
    }

    private static void ReplayCgCopy(string root, string work, string source)
    {
        const string list = "extract/cglist.csv", map = "extract/imagediffmap.csv";
        const string patch = "extract/ev111a.pimg", original = "extract/evimage/000011_541ADAEC.psb";
        string[] selected = [list, map, patch, original];
        string Checked(string relative) => SafeFiles.CheckProjectPath(source, SafeFiles.Child(source, relative));
        var header = DataJson.Load<ProjectDocument>(Checked(CoExtractionPatchSnapshots.ProjectIndex));
        if (header.CoExtraction is not { IntakeVerification: "host-verified",
            HostEvidence.CgCoverage: { UniqueImages: 560, RemainingPlans: 3757 } coverage } origin)
            throw new InvalidDataException("Unexpected legacy project.");
        var inputs = DataJson.ReadLines<AssetRecord>(Checked("assets.jsonl"))
            .Where(a => selected.Contains(a.Id, StringComparer.Ordinal)).ToDictionary(a => a.Id);
        Require(inputs.Count == selected.Length && inputs.All(pair => pair.Value.SourceBinding is { Kind: "member" } binding &&
            binding.Source == (pair.Key == original ? "evimage.xp3" : "patch.xp3")) &&
            inputs[patch].StoredSize == 65618811 && inputs[original].StoredSize == 60551651 &&
            inputs[list].StoredSize == 81947 && inputs[map].StoredSize == 239223, "Unexpected legacy source set.");
        var copy = new ProjectSession
        {
            Root = work,
            Document = new()
            {
                Title = "CG resume test", Engine = header.Engine, AssetCount = selected.Length, HasVerifiedOutput = true,
                CoExtraction = new()
                {
                    Origin = origin.Origin, IntakeVerification = origin.IntakeVerification, Provenance = origin.Provenance,
                    HostEvidence = new([], coverage with { UniqueImages = 0, CrossCatalogReused = 0 }, [])
                }
            }
        };
        using (var io = new CoCommitIo(root, work, floor: 24L << 30))
        {
            io.Plan(inputs.Values.Select(a => a.StoredSize), []);
            foreach (var id in selected)
            {
                var asset = inputs[id];
                string input = Checked("资源/" + id);
                string output = SafeFiles.Child(work, "资源/" + id);
                io.Check(asset.StoredSize);
                Require(input.Equals(asset.RawPath, StringComparison.OrdinalIgnoreCase) &&
                    new FileInfo(input).Length == asset.StoredSize &&
                    SafeFiles.CopyRange(input, 0, asset.StoredSize, output, default) == asset.Sha256,
                    "Legacy copy failed length or SHA-256 verification.");
                asset.RawPath = output;
                asset.PreviewPath = "";
                copy.Assets.Add(asset);
            }
        }
        CoExtractionProject.Save(copy, default);
        Require(!File.Exists(SafeFiles.Child(work, CgCatalog)), "Legacy test required an empty resume context.");

        const string prefix = "ev111m";
        var watch = Stopwatch.StartNew();
        var first = ProjectCgResumeService.Resume(work, prefix, maxImages: 6);
        var firstMs = watch.ElapsedMilliseconds;
        Require(first is { Added: 12, AddedBytes: > 0 } && File.Exists(SafeFiles.Child(work, CgCatalog)),
            $"Expected 12 new images on the legacy copy. {first.Status} {first.Added}");
        var project = ProjectRepository.Open(work);
        _ = new ProjectBrowseView(project, default);
        var outputByTag = project.Assets.Where(a => a.BrowseCategory == "CG")
            .ToDictionary(a => Path.GetFileNameWithoutExtension(a.Name), StringComparer.OrdinalIgnoreCase);
        Require(outputByTag.Count == 12 && project.Assets.Count == inputs.Count + 12,
            "Unrelated, duplicate or missing assets in the filtered project.");

        // Independent comparison with the CSV stack and patch container. The anonymous
        // original is deliberately never passed to this reference rendering path.
        using var stream = File.OpenRead(inputs[patch].RawPath);
        var container = PsbPimgComposition.Read(stream);
        var audit = KirikiriCgDiffCatalog.Audit(File.ReadAllBytes(inputs[list].RawPath), File.ReadAllBytes(inputs[map].RawPath),
            [("ev111a.pimg", false, container)]);
        Require(audit.Summary.UnsupportedMultiContainerCount == 38 &&
            audit.Details.Count(row => row.Status == "unsupported-multi-container") == 38,
            "Cross-container references were not reported separately.");
        var proofs = new List<object>();
        for (int i = 0; i < 12; i++)
        {
            string tag = prefix + (char)('a' + i);
            var actual = outputByTag[tag];
            var selectedPlan = audit.Details.Single(row => tag.Equals(row.Tag, StringComparison.OrdinalIgnoreCase));
            var expected = PsbPimgComposer.Render(stream, container, selectedPlan.Plan!);
            var proof = PsbPimgComposer.Reopen(SafeFiles.CheckProjectPath(work, actual.RawPath), 1920, 1080);
            Require(actual.SourceBinding is { Source: "patch.xp3", Kind: "derived" } && actual.CanPreview &&
                proof.NonTransparentPixels > 0 && proof.FileSha256 == actual.Sha256 && proof.PixelSha256 == expected.PixelSha256,
                "Invalid patch attribution or differing BGRA pixels for " + tag);
            proofs.Add(new { tag, selectedPlan.LayerIds, proof, referenceMatched = true });
        }
        watch.Restart();
        var replay = ReplayWithoutWrites(project, prefix, 12);
        var replayMs = watch.ElapsedMilliseconds;
        Require(inputs.Values.All(a => SafeFiles.HashFile(a.RawPath) == a.Sha256), "Private originals changed.");
        DataJson.Save(Path.Combine(root, "task100-cg-real.json"), new
        {
            source = "round-four-read-only-subset", inputs = inputs.Values.Select(a => new { a.Id, a.StoredSize, a.Sha256 }),
            originalContextAbsent = true, prefix, first, firstMs, replay, replayMs,
            audit.Summary.UnsupportedMultiContainerCount, verifiedPngCount = proofs.Count, proofs
        });
    }
}
