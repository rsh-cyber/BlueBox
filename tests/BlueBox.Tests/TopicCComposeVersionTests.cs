using System.IO;
using System.Text;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCComposeTests
{
    private static void CatalogVersions(string root)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "cg-versions")).FullName;
        string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        string portable = Directory.CreateDirectory(Path.Combine(work, "portable")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(work, "stage")).FullName;
        var host = new CoPimgStage();
        var targets = new Dictionary<string, CoHxTarget>();
        int index = 0;
        void Add(string archive, string path, byte[] bytes, string? original = null)
        {
            if (!targets.TryGetValue(archive, out var target))
            {
                string package = Path.Combine(source, archive);
                File.WriteAllText(package, "synthetic " + archive);
                target = new(Path.GetFileNameWithoutExtension(archive), package, SafeFiles.HashFile(package), archive);
                targets.Add(archive, target);
            }
            string file = SafeFiles.Child(stage, "extract/" + path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, bytes);
            var id = new CoHxMemberIdentity("edition", archive, target.Sha256, ++index, original ?? path,
                -1, 0, "", "", MappedPayload.Adler(bytes).ToString("X8"));
            host.RememberExtraction("task", target, new(id, "verified", bytes.Length, SafeFiles.HashFile(file),
                id.ExpectedAdler32, path.EndsWith(".csv", StringComparison.Ordinal) ? "CSV" : "PSB",
                path, "outer-plain", Collision: original != null, OriginalResolvedPath: original ?? ""));
        }
        const string list = "main/cglist.csv", map = "main/imagediffmap.csv";
        const string updateList = "main/cglist__idx9_12345678.csv", updateMap = "main/imagediffmap__idx8_87654321.csv";
        const string collision = "ev111a__idx215_541ADAEC.pimg";
        Add("data.xp3", list, "thumb,smile,plain,event,hidden,reverse"u8.ToArray());
        Add("data.xp3", map, Encoding.UTF8.GetBytes(PageMap));
        Add("evimage.xp3", "scene.pimg", TopicCComposePlanTests.Fixture("csv-stack"));
        Add("evimage.xp3", "ev111a.pimg", TopicCComposePlanTests.Fixture());
        Add("patch.xp3", collision, TopicCComposePlanTests.Fixture("patch-extra"), "ev111a.pimg");
        var tags = Enumerable.Range(0, 12).Select(i => "M" + (char)('a' + i)).ToArray();
        string additions = string.Join("\n", tags.Select(name => $"ev111{name},ev111a,seton,{name}:base"));
        Add("patch.xp3", updateList, Encoding.UTF8.GetBytes("thumb,smile,plain,event,hidden,reverse," +
            string.Join(",", tags.Select(name => "ev111" + name))), list);
        Add("patch.xp3", updateMap, Encoding.UTF8.GetBytes(PageMap + "\n" + additions +
            "\npipe,ev111a|scene,diff,base\norphan,ev111a,diff,Ma"), map);
        var all = targets.Values.ToArray();
        var snapshots = new List<CoStepProgress>();
        CoHxComposeSummary Run(string call, string? cg, string? diff, int? max = null, string? tag = null) =>
            host.Compose(stage, "edition", all, new("invoke", "task", call, ToolId: CoHxPlan.Compose,
                Scope: tag == null ? "staged" : "single", ContainerPath: tag == null ? null : "scene.pimg",
                DiffName: tag, CgListPath: cg, DiffMapPath: diff, MaxImages: max) { ReportProgress = snapshots.Add },
                8 << 20, 64, default);
        int Files() => Directory.GetFiles(Path.Combine(stage, "composed"), "*.png", SearchOption.AllDirectories).Length;
        Require(Run("ask", null, null) is { Status: "ambiguous-catalog", BytesWritten: 0 },
            "The host guessed a catalog version.");
        var main = Run("main", list, map);
        Require(main is { ComposedCount: 14, UniqueImages: 14, UncomposableCount: 12 } && Files() == 14,
            $"Main page included unbacked patches: {main.Status}/{main.ComposedCount}/{main.UncomposableCount}.");
        var same = Run("alias", updateList, updateMap, tag: "event");
        Require(same is { ComposedCount: 0, SkippedExistingCount: 1, CrossCatalogReused: 1, UniqueImages: 14,
            BytesWritten: 0 } && same.CatalogSha256 != main.CatalogSha256 && Files() == 14,
            "The same stack on another table rewrote a PNG.");
        var first = Run("patch", updateList, updateMap, 1);
        var checkpoint = host.Snapshot("task", "edition", all);
        Require(first is { ComposedCount: 1, SkippedExistingCount: 14, CrossCatalogReused: 14,
                UniqueImages: 15, RemainingPlans: 11, EstimatedRemainingBytes: > 0, HasMore: true,
                CatalogAudit: { MappedMatched: 17, MappedMissingContainer: 0, UnsupportedMultiContainerCount: 1,
                    InvalidStacks: 1 } } &&
            checkpoint.CgCoverage is { UniqueImages: 15, CrossCatalogReused: 14, RemainingPlans: 11,
                Catalogs: [{ DiffMapPackage: "data.xp3" }, { DiffMapPackage: "patch.xp3", ReusedImages: 14 }] } &&
            snapshots.Last() is { UniqueImages: 15, RemainingPlans: 11, CrossCatalogReused: 14,
                ReusedItems: 14, EstimatedRemainingBytes: > 0 } && Files() == 15,
            $"Wrong patch progress: {first.Status}/{first.UniqueImages}/{first.CrossCatalogReused}/{first.CatalogAudit}.");
        var rest = Run("finish", updateList, updateMap);
        var batch = host.Snapshot("task", "edition", all);
        var additionsOnly = batch.Images.Where(i => i.Source == collision && i.LayerId >= 14).ToArray();
        Require(rest is { ComposedCount: 11, SkippedExistingCount: 15, RemainingPlans: 0, UniqueImages: 26 } &&
            batch.Images.Length == 26 && Files() == 26 && batch.Images.Select(i => i.PlanId).Distinct().Count() == 26 &&
            batch.CgCoverage is { UniqueImages: 26, CrossCatalogReused: 14, RemainingPlans: 0 } &&
            additionsOnly.Length == 12 && additionsOnly.Select(i => i.StackLayerNames.Last()).Order().SequenceEqual(tags) &&
            additionsOnly.All(i => i.StackLayerIds.SequenceEqual([10, i.LayerId]) && i.CatalogSha256 == rest.CatalogSha256),
            "Physical publication duplicated a stack, lost a patch layer or claimed an orphan.");
        var replay = Run("replay", updateList, updateMap);
        Require(replay is { ComposedCount: 0, SkippedExistingCount: 26, UniqueImages: 26, BytesWritten: 0 } &&
            Files() == 26, "Replay consumed new bytes.");
        var single = host.Compose(stage, "edition", all, new("invoke", "task", "logical", ToolId: CoHxPlan.Compose,
            Scope: "single", ContainerPath: "ev111a.pimg", DiffName: "ev111Ma", DiffMapPath: updateMap,
            CgListPath: updateList), 8 << 20, 64, default);
        Require(single is { SkippedExistingCount: 1, BytesWritten: 0, ContainerCount: 1 } &&
            Rows<CoPimgOutput>(stage, "logical", "skipped-existing").Single().Source == collision,
            "A selected single patch tag used the colliding original's physical name.");

        string output = Path.Combine(work, "project");
        var binding = Binding(source, stage, all.ToDictionary(t => t.PackageId, t => t.Path)) with { PlannedOutputRoot = output };
        var receipt = new CoTaskCommitBridge(portable).Finish(binding, CoWritePolicy.CreateProject, false,
            batch with { Audit = new(new(), [], [], [], []) }, default);
        Require(receipt is { Written: true, Diagnosed: true }, "Synthetic CG intake failed: " + receipt);
        var project = ProjectRepository.Open(output);
        _ = new ProjectBrowseView(project, default);
        var patch = project.Assets.Where(a => a.Name.StartsWith("composed/", StringComparison.Ordinal) &&
            a.SourceBinding?.Source == "patch.xp3").ToArray();
        Require(patch.Length == 16 && patch.All(a => a.BrowseCategory == "CG") &&
            project.Assets.Count(a => a.Name.StartsWith("composed/", StringComparison.Ordinal)) == 26,
            "Host-verified patch CGs lost their event role or duplicated their assets.");
        // No sidecar or output is supplied to the planner here. The verified CSV, same-name
        // sibling and exact base-layer content must identify the collision in the selected patch.
        var legacy = new ProjectSession
        {
            Root = project.Root, Document = project.Document,
            Assets = project.Assets.Where(a => a.Id.StartsWith("extract/", StringComparison.Ordinal)).ToList()
        };
        var recovered = ProjectCgResumePlanner.Build(legacy, null, null, default);
        Require(recovered is { UnsupportedMultiContainerCount: 1 } && recovered.Plans.Count(p =>
                p.Tag.StartsWith("ev111M", StringComparison.Ordinal) && p.ContainerAssetId == "extract/" + collision &&
                p.Package == "patch.xp3" && p.OutputAssetId == null) == 12,
            "The project-only planner lost patch stacks in a legacy collision.");
        var image = patch.Single(a => a.Id == additionsOnly.Single(i => i.CatalogTag == "ev111Ma").RelativePath);
        legacy.Assets.Add(image);
        var matched = ProjectCgResumePlanner.Build(legacy, null, null, default)?.Plans.Single(p => p.Tag == "ev111Ma");
        Require(matched is { OrderedLayerIds: [10, 14] } && matched.OutputAssetId == image.Id &&
            matched.OutputSha256 == image.Sha256, "A legacy image was not proven against the exact ordered stack.");
        patch[0].ExternalClassification = new(null, null, "compose-pimg #1 sha256=" + new string('0', 64));
        ResourceGroups.Apply(project);
        Require(patch[0].BrowseCategory != "CG", "Mismatched evidence granted a CG role.");
        project.Document.CoExtraction!.IntakeVerification = "external-unverified";
        ResourceGroups.Apply(project);
        Require(patch.All(a => a.BrowseCategory != "CG"), "External text alone granted a host composition role.");
        DataJson.Save(Path.Combine(root, "cg-version-reuse.json"), new
        {
            synthetic = true, main, same, first, checkpoint.CgCoverage, rest, replay, patchImages = patch.Length,
            patchTargets = additionsOnly.Select(i => new { i.Source, i.CatalogTag, i.StackLayerNames }),
            uniqueFiles = Files(), committedImages = batch.Images.Length
        });
    }

    private static void CatalogSelectionGuards()
    {
        using var source = new MemoryStream(TopicCComposePlanTests.Fixture());
        using var patch = new MemoryStream(TopicCComposePlanTests.Fixture("patch-extra"));
        var main = PsbPimgComposition.Read(source);
        var extra = PsbPimgComposition.Read(patch);
        const string path = "ev111a.pimg", a = "first.pimg", b = "second.pimg";
        var aliases = new Dictionary<string, string> { [a] = path, [b] = path };
        byte[] map = "m,ev111a,seton,Ma:base"u8.ToArray();
        CoHxCatalogAudit Audit(params string[] selected) => KirikiriCgDiffCatalog.Audit(null, map,
            [(path, false, main), (a, false, extra), (b, false, extra)], aliases: aliases,
            selectedSource: selected.ToHashSet()).Summary;
        Require(Audit().AmbiguousEntries == 1 && Audit(a, b).AmbiguousEntries == 1 &&
            Audit(path).MappedMissingLayer == 1 && Audit(a).MappedMatched == 1,
            "Unselected, ambiguous or incomplete patches produced a false match.");
        aliases[a] = "other/ev111a.pimg";
        Require(Audit(a).AmbiguousEntries == 1, "Matching basenames in different directories were treated as the same original.");
    }
}
