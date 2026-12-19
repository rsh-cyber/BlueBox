using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCComposeTests
{
    private static void PreviewSession(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string stage = Path.Combine(root, "stage");
        string holder = Path.Combine(source, "holder.exe");
        File.WriteAllText(holder, "inert");
        string[] tools = [CoHxPlan.Extract, CoHxPlan.Compose, CoHxPlan.Audit, CoHxPlan.Pipeline];
        string[] packages = ["data", "patch", "event"];
        var paths = packages.ToDictionary(p => p, p => Path.Combine(source, p + ".xp3"));
        Task067Xp3ModernTests.WriteCoPackedPlain(paths["data"],
            ("main/cglist.csv", "thumb,tag"u8.ToArray()),
            ("main/imagediffmap.csv", "tag,scene,seton,face:base"u8.ToArray()));
        Task067Xp3ModernTests.WriteCoPackedPlain(paths["patch"],
            ("main/cglist.csv", Task039bStandPresetTests.EncodeTextStream("# ignore\nprivate_value,tag,other", 1)),
            ("main/imagediffmap.csv", Task039bStandPresetTests.EncodeTextStream(
                "tag,scene,seton,face:base\n\nother,scene,seton,detail:base", 2)));
        Task067Xp3ModernTests.WriteCoPackedPlain(paths["event"],
            ("scene.pimg", TopicCComposePlanTests.Fixture("csv-stack")), ("ignore.txt", "opaque"u8.ToArray()));
        var binding = Binding(source, stage, paths) with
        {
            HxPlan = new(new string('A', 32), new string('B', 64), SafeFiles.HashFile(holder), packages),
            Components = new() { [CoHxPlan.Component] = holder }, Tools = tools
        };
        using var worker = new CoWorkerHost(Worker, stage);
        using var task = new CoTaskPolicy(binding, worker);
        var query = new CoTaskCommand("invoke", task.TaskId, "tables", ToolId: CoHxPlan.Compose, Scope: "catalog");
        Require(query.ValidExtractionOptions() && !(query with { ExportLayers = true }).ValidExtractionOptions() &&
            !(query with { MaxImages = 1 }).ValidExtractionOptions() &&
            !(query with { DiffMapPath = "imagediffmap.csv" }).ValidExtractionOptions() &&
            !(query with { ContainerPath = "scene.pimg" }).ValidExtractionOptions() &&
            Send(task, query).Step == null, "Preview accepted write options or lacked permission.");
        Require(task.Decide(true, packages, tools, CoWritePolicy.StageOnly, false, [CoHxPlan.Component]), "Card failed.");
        void Extract(string package)
        {
            worker.SetProfileConsent(true);
            var step = Send(task, new("invoke", task.TaskId, "get-" + package, package, CoHxPlan.Extract, Scope: "package"));
            Require(step.Ok && step.Step?.HxExtract?.ExtractedCount == 2, "Failed " + package + " " + step.Code);
            worker.SetProfileConsent(false);
        }
        Extract("data");
        Extract("patch");
        string[] Files() => Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(p => p + ":" + SafeFiles.HashFile(p)).ToArray();
        var before = Files();
        var budget = task.Snapshot();
        var reply = Send(task, query);
        Require(reply.Ok && reply.Step?.HxCompose is { Status: "verified", Manifest: "", Summary: "",
            ComposedCount: 0, BytesWritten: 0, CatalogPreview: { Candidates.Length: 4, RecommendedPairs.Length: 2,
                VersionConflict: true, RejectedCount: 0, Truncated: false } } &&
            reply.Task?.FilesLeft == budget.FilesLeft && reply.Task.BytesLeft == budget.BytesLeft &&
            before.SequenceEqual(Files()) && worker.ActualProcessStartCount == 0, "Preview changed state: " + reply.Code);
        var replay = Send(task, new("result", task.TaskId, query.CallId));
        string wire = JsonSerializer.Serialize(CoTaskWire.BoundHistory(replay, 2), CoTaskWire.Json);
        var preview = JsonSerializer.Deserialize<CoTaskReply>(wire, CoTaskWire.Json)!.Step!.HxCompose!.CatalogPreview!;
        var pair = preview.RecommendedPairs.Single(p => p.Archive == "patch.xp3");
        var list = preview.Candidates.Single(t => t.RelativePath == pair.CgListPath);
        var map = preview.Candidates.Single(t => t.RelativePath == pair.DiffMapPath);
        Require(!wire.Contains("private_value", StringComparison.Ordinal) &&
            preview.Candidates.All(t => t.VersionConflict && t.Sha256 == SafeFiles.HashFile(
                SafeFiles.Child(stage, "extract/" + t.RelativePath))) &&
            preview.RecommendedPairs.Single(p => p.Archive == "data.xp3").MatchedTags == 1 && pair.MatchedTags == 2 &&
            list is { Kind: "cglist", Encoding: "Kirikiri-1", RowCount: 1, EntryCount: 2, Archive: "patch.xp3" } &&
            map is { Kind: "imagediffmap", Encoding: "Kirikiri-2", RowCount: 2, EntryCount: 2, Archive: "patch.xp3" },
            "Wrong version, encoding, row count or contents exposed.");
        DataJson.Save(Path.Combine(root, "catalog-preview.json"), preview);

        Extract("event");
        var conflict = Send(task, Compose(task, "ambiguous"));
        Require(!conflict.Ok && conflict.Code == "ambiguous-catalog" &&
            conflict.Step?.HxCompose?.CatalogPreview is { VersionConflict: true, ConflictReason: not null,
                RecommendedPairs.Length: 2 }, "Silently chose a CSV version.");
        worker.SetProfileConsent(true);
        var flow = Send(task, new("invoke", task.TaskId, "pipe-ambiguous", ToolId: CoHxPlan.Pipeline, MaxImages: 1));
        worker.SetProfileConsent(false);
        Require(!flow.Ok && flow.Code == "ambiguous-catalog" && flow.Step?.HxPipeline is
            { CompletedStages: [CoHxPlan.Extract], RemainingStages: [CoHxPlan.Compose, CoHxPlan.Audit],
                CatalogPreview: { VersionConflict: true, ConflictReason: not null, RecommendedPairs.Length: 2 } } &&
            flow.Step.HxCompose?.CatalogPreview?.RecommendedPairs.SequenceEqual(preview.RecommendedPairs) == true &&
            worker.ActualProcessStartCount == 0, "Pipeline lost catalog choices or prior progress: " + flow.Code);
        var explicitPair = Send(task, Compose(task, "pair", max: 1) with
            { CgListPath = pair.CgListPath, DiffMapPath = pair.DiffMapPath });
        Require(explicitPair.Ok && explicitPair.Step?.HxCompose?.CatalogAudit?.MappedMatched == 2,
            "Collision-resolved pair was not usable: " + explicitPair.Code);
        string file = SafeFiles.Child(stage, "extract/" + map.RelativePath);
        var bytes = File.ReadAllBytes(file);
        bytes[^1] ^= 1;
        File.WriteAllBytes(file, bytes);
        var changed = Send(task, query with { CallId = "recheck" });
        Require(changed.Step?.HxCompose is { Status: "partial", CatalogPreview: { RejectedCount: 1,
            Candidates.Length: 3, RecommendedPairs: [{ Archive: "data.xp3" }] } }, "Accepted a changed staged CSV.");
    }

    private static void PreviewGuards(string root)
    {
        var stage = new CoPimgStage();
        var targets = new List<CoHxTarget>();
        var progress = new List<CoStepProgress>();
        void Add(string archive, string relative, byte[] bytes, string owner = "task")
        {
            string path = SafeFiles.Child(root, "extract/" + relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            string hash = SafeFiles.HashFile(path);
            var target = targets.FirstOrDefault(t => t.RelativePath == archive);
            if (target == null) targets.Add(target = new("pkg" + targets.Count, path, hash, archive));
            var id = new CoHxMemberIdentity("edition", archive, target.Sha256, 1, relative, -1, -1,
                "", "", MappedPayload.Adler(bytes).ToString("X8"));
            stage.RememberExtraction(owner, target, new(id, "verified", bytes.Length, hash, id.ExpectedAdler32,
                "UTF-8", relative, "outer-plain"));
        }
        CoHxComposeSummary Check(string edition = "edition") => stage.Compose(root, edition, [.. targets],
            new("invoke", "task", "catalog", ToolId: CoHxPlan.Compose, Scope: "catalog")
                { ReportProgress = progress.Add }, 0, 0, default);
        Directory.CreateDirectory(root);
        Add("data.xp3", "a/cglist.csv", "thumb,x"u8.ToArray());
        Add("data.xp3", "a/imagediffmap.csv", "x,f,diff,a\nx,f,diff,b"u8.ToArray());
        Add("patch.xp3", "b/imagediffmap.csv", "x,f,diff,a"u8.ToArray());
        Add("private.xp3", "b/cglist.csv", "thumb,x"u8.ToArray(), "other-task");
        Add("broken.xp3", "c/imagediffmap.csv", [0xfe, 0xfe, 2, 0xff, 0xfe]);
        Require(Check("wrong") is { Status: "no-verified-input", CatalogPreview: null } &&
            Check().CatalogPreview is { Candidates.Length: 3, RecommendedPairs.Length: 0, RejectedCount: 1 },
            "Used an ambiguous entry or paired across hosts, editions or packages.");
        Require(progress.FirstOrDefault() is { Stage: CoHxPlan.Compose, CurrentPackageId: null },
            "Missing compose stage announcement for the catalog queue.");
        Require(progress.Any(p => p is { Stage: CoHxPlan.Compose, CurrentPackageId: "pkg0",
                PackageCount: 3, PackageIndex: 1, ProcessedMembers: 2 }),
            $"Expected two examined CSV members in the first of three packages ({progress.Count} updates).");
        Require(progress.All(p => p.CurrentPackageId is null or "pkg0" or "pkg1" or "pkg3"),
            "Progress exposed another task or a catalog value instead of a trusted package ID.");
        for (int i = 0; i < 8; ++i) Add("more.xp3", $"d{i}/cglist.csv", "thumb,x"u8.ToArray());
        Require(Check() is { Status: "partial", CatalogPreview: { Truncated: true, Candidates.Length: <= 8,
            RecommendedPairs.Length: 0 } }, "Unbounded or misleading shortened preview.");
    }
}
