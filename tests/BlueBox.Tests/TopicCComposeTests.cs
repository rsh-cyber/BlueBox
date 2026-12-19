using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCComposeTests
{
    private static string Worker => Environment.GetEnvironmentVariable("BLUEBOX_COWORKER_DIR")
        ?? Path.Combine(AppContext.BaseDirectory, "tools", "co-worker");

    private static CoTaskBinding Binding(string source, string stage, Dictionary<string, string> paths) =>
        new("scan", Guid.NewGuid().ToString("N"), "", "", source, 0, "task085", "", stage,
            paths, ["mock-inspect"], new(TimeSpan.FromMinutes(30), 64, 4L << 30, 4096, 2));

    private static CoTaskCommand Compose(CoTaskPolicy task, string call, string? path = null, bool layers = false,
        int? max = null, string? name = null, int? id = null) =>
        new("invoke", task.TaskId, call, ToolId: CoHxPlan.Compose, Scope: path == null ? "staged" : "single",
            ContainerPath: path, DiffName: name, LayerId: id, ExportLayers: layers, MaxImages: max);

    private static CoTaskReply Send(CoTaskPolicy task, CoTaskCommand command) =>
        task.HandleAsync(command).GetAwaiter().GetResult();

    private static IEnumerable<T> Rows<T>(string stage, string call, string kind)
    {
        foreach (string line in File.ReadLines(Path.Combine(stage, "co-compose-manifest.jsonl")))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            if (row.GetProperty("callId").GetString() == call && row.GetProperty("kind").GetString() == kind)
                yield return row.GetProperty("data").Deserialize<T>(CoTaskWire.Json)!;
        }
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        Directory.CreateDirectory(root);
        var before = TopicCCompatTests.LibraryState();
        TopicCComposePlanTests.Run(root, test);
        TopicCComposeCatalogTests.Run(root, test);
        TopicCComposeNameTests.Run(root, test);
        TopicCComposePixelTests.Run(root, test);
        TopicCComposeVp8Tests.Run(root, test);
        TopicCComposeGuardTests.Run(root, test);
        test("TASK-092 verified CSV preview separates archive versions before any PIMG and survives signed replay",
            () => PreviewSession(Path.Combine(root, "preview")));
        test("TASK-092 CSV suggestions stay within owner, edition, archive, hash and bounded preview",
            () => PreviewGuards(Path.Combine(root, "preview-guards")));
        RunPaging(root, test);
        test("TASK-097 physical PNG reuse across map versions, explicit patch layers and durable CG classification",
            () => CatalogVersions(root));
        test("TASK-097 catalog collisions require an exact original and unique matching source with complete layers",
            CatalogSelectionGuards);
        test("TASK-085 single card extracts, composes, exports exact layers, reconciles CSV and repairs damaged PNG",
            () => Session(root));
        test("TASK-085 typed scope and paths reject traversal, absolute inputs and cross-tool fields", Contract);
        test("TASK-085 card cancel and stop settle partial output and debit only published images",
            () => Interrupt(root));
        RunControlled(root, test);
        test("TASK-085 profiles and local engine library unchanged", () =>
            Require(before.SequenceEqual(TopicCCompatTests.LibraryState()), "Changed profiles or library."));
    }

    private static void Contract()
    {
        var single = new CoTaskCommand("invoke", "task", "id", ToolId: CoHxPlan.Compose, Scope: "single",
            ContainerPath: "images/cg.psb");
        CoTaskCommand[] bad =
        [
            single with { ContainerPath = null }, single with { ContainerPath = "../outside.psb" },
            single with { ContainerPath = "d:/x.psb" }, single with { ContainerPath = "a/CON.pimg" },
            single with { ContainerPath = "a.txt" }, single with { DiffName = "a/b" },
            single with { DiffName = "x", LayerId = 3 }, single with { LayerId = -1 },
            single with { PackageId = "pkg" }, single with { MaxImages = 1 }, single with { Scope = "staged" },
            single with { ContainerPath = null, Scope = "staged", MaxImages = 0 },
            single with { DiffMapPath = "\\\\s\\a.csv" }, single with { CgListPath = "../foo.csv" },
            single with { Limit = 1 }, single with { MemberIndex = 0 }, single with { CandidateNames = ["x"] },
            single with { Scope = "package", PackageId = "p", ToolId = CoHxPlan.Extract }
        ];
        Require(single.ValidExtractionOptions() && bad.All(c => !c.ValidExtractionOptions()), "Unexpected wire acceptance.");
        try
        {
            JsonSerializer.Deserialize<CoTaskCommand>("""{"action":"invoke","script":"no"}""", CoTaskWire.Json);
            throw new InvalidOperationException("Unknown parameter accepted.");
        }
        catch (JsonException) { }
    }

    private static void Session(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source-c06")).FullName;
        string stage = Path.Combine(root, "stage-c06");
        string package = Path.Combine(source, "fixture.xp3");
        var original = TopicCComposePlanTests.Fixture("grouped");
        Task067Xp3ModernTests.WriteCoPackedPlain(package, ("event.psb", original),
            ("other.pimg", TopicCComposePlanTests.Fixture("duplicate")),
            ("cglist.csv", "thumb,tag1,tag2"u8.ToArray()),
            ("imagediffmap.csv", "tag1,event,diff,face\ntag2,not-here,diff,missing"u8.ToArray()));
        string holder = Path.Combine(source, "placeholder.exe");
        File.WriteAllText(holder, "not executable");
        string[] tools = [CoHxPlan.Extract, CoHxPlan.Compose];
        var binding = Binding(source, stage, new() { ["demo"] = package }) with
        {
            HxPlan = new(new string('A', 32), new string('B', 64), SafeFiles.HashFile(holder), ["demo"]),
            Components = new() { [CoHxPlan.Component] = holder }, Tools = tools
        };
        using var worker = new CoWorkerHost(Worker, stage);
        using var task = new CoTaskPolicy(binding, worker);
        Require(!task.Decide(true, ["demo"], tools, CoWritePolicy.CreateProject, false, [CoHxPlan.Component]) &&
            task.Decide(true, ["demo"], tools, CoWritePolicy.StageOnly, false, [CoHxPlan.Component]), "Card scope failure.");
        worker.SetProfileConsent(true);
        var extraction = Send(task, new("invoke", task.TaskId, "extract", "demo", CoHxPlan.Extract, Scope: "package"));
        Require(extraction.Ok && extraction.Step?.HxExtract?.ExtractedCount == 4, "Synthetic extraction failed.");
        worker.SetProfileConsent(false);
        File.Copy(Path.Combine(stage, "extract", "event.psb"), Path.Combine(stage, "extract", "untrusted.psb"));
        Require(!Send(task, Compose(task, "foreign", "untrusted.psb")).Ok, "Unsigned stage input accepted.");
        var single = Send(task, Compose(task, "first", "event.psb", layers: true, name: "detail"));
        Require(single.Ok && single.Step?.HxCompose is { ContainerCount: 1, ComposedCount: 1, ExportedLayerCount: 4,
            CatalogAudit: { MappedMatched: 1, MappedMissingContainer: 1 } }, "First output failed: " + single.Code);
        var layers = Rows<CoPimgOutput>(stage, "first", "exported-layer").ToArray();
        var format = Rows<CgCatalogFormat>(stage, "first", "catalog-format").Single();
        Require(format.RowCount == 2 && format.PropertyKeys["diff"] == 2 &&
            format.Examples.Single().Columns.SequenceEqual(["tag1", "event", "diff", "face"]) &&
            Rows<CgDefinition>(stage, "first", "catalog-definition").Count() == 2 &&
            Rows<CgCatalogDetail>(stage, "first", "catalog").Single(d => d.Status == "mapped-matched")
                .LayerIds.SequenceEqual([10, 11]), "Incomplete or unreadable catalog journal.");
        var container = PsbPimgComposition.Read(new MemoryStream(original));
        Require(layers.Length == 4 && layers.All(r =>
        {
            var slot = container.Select(null, r.LayerId).Target.Resource!;
            return File.ReadAllBytes(SafeFiles.Child(stage, r.RelativePath))
                .AsSpan().SequenceEqual(original.AsSpan((int)slot.Offset, slot.Length));
        }), "Layer bytes changed.");
        var png = Rows<CoPimgOutput>(stage, "first", "composed").Single();
        var comparison = CompareBases(stage, new() { ["event.psb"] = container }, [png]).Single();
        Require(comparison is { Preserved: true, BaseVisible: 4, OutputVisible: 4, LostBasePixels: 0,
            OutsideChanged: 0, ChangedPixels: 2 }, "Unaffected base pixels changed or patch pixels missing.");
        string path = SafeFiles.Child(stage, png.RelativePath);
        Require(png.Proof == PsbPimgComposer.Reopen(path, 2, 2), "Published PNG changed.");
        var ambiguous = Send(task, Compose(task, "ambiguous", "other.pimg", name: "face"));
        Require(!ambiguous.Ok && ambiguous.Code == "ambiguous-layer", "Ambiguous layer silently selected.");
        Require(Send(task, Compose(task, "numeric", "other.pimg", id: 11)).Ok, "Numeric selection failed.");
        var batch = Send(task, Compose(task, "batch", layers: true));
        Require(batch.Ok && batch.Step?.HxCompose is { ContainerCount: 2, LayerCount: 9, DiffPlanCount: 8,
            UnresolvedCount: 0, ComposedCount: 6, SkippedExistingCount: 2,
            ExportedLayerCount: 4, SkippedLayerCount: 4 } &&
            Rows<CoPimgOutput>(stage, "batch", "composed").Any(o => o.Collision), "Conflict or batch failure.");
        var before = task.Snapshot();
        var again = Send(task, Compose(task, "resume", layers: true));
        Require(again.Ok && again.Step?.HxCompose is { SkippedExistingCount: 8, SkippedLayerCount: 8, BytesWritten: 0 } &&
            again.Task?.FilesLeft == before.FilesLeft && again.Task.BytesLeft == before.BytesLeft, "Resume charged twice.");
        var bound = CoTaskWire.BoundHistory(again, 2);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(bound, CoTaskWire.Json);
        Require(bound.Task?.HasCondensedHistory == true && bound.Task.Steps.All(s => s.HxCompose == null) &&
            bound.Step?.HxCompose != null && JsonSerializer.SerializeToUtf8Bytes(
                JsonSerializer.Deserialize<CoTaskReply>(bytes, CoTaskWire.Json), CoTaskWire.Json).SequenceEqual(bytes),
            "Signed reply changed during roundtrip.");
        File.WriteAllText(path, "damaged");
        var repair = Send(task, Compose(task, "repair", "event.psb", id: 12));
        Require(repair.Ok && repair.Step?.HxCompose?.ComposedCount == 1 && PsbPimgComposer.Reopen(path, 2, 2) == png.Proof &&
            task.Snapshot().FilesLeft == before.FilesLeft - 1 && task.Snapshot().BytesLeft == before.BytesLeft - png.Bytes &&
            Rows<CoPimgOutput>(stage, "repair", "composed").Single().Repaired, "Damaged output not repaired.");
        string input = Path.Combine(stage, "extract", "event.psb");
        Require(File.ReadAllBytes(input).SequenceEqual(original), "Changed original.");
        File.WriteAllBytes(input, new byte[original.Length]);
        Require(Send(task, Compose(task, "changed", "event.psb")).Code == "input-changed", "Source tamper accepted.");
        var finish = Send(task, new("finish", task.TaskId));
        Require(finish.Ok && finish.Task?.Counters is { UserDecisionCount: 1, ExtraConsentPromptCount: 0,
            WriteCount: 0, RegisterCount: 0 } && worker.ActualProcessStartCount == 0 &&
            !Directory.EnumerateFiles(stage, "*.part", SearchOption.AllDirectories).Any(), "Stage-only invariant.");
        DataJson.Save(Path.Combine(root, "composition-session.json"), new
        {
            initial = single.Step!.HxCompose, expanded = batch.Step!.HxCompose, resumed = again.Step!.HxCompose,
            repaired = repair.Step!.HxCompose, finish.Task!.Counters, worker.ActualProcessStartCount
        });
    }

    private static void Interrupt(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "interrupt-source")).FullName;
        string stage = Path.Combine(root, "interrupt-stage");
        string package = Path.Combine(source, "fixture.xp3"), holder = Path.Combine(source, "placeholder.exe");
        // Zero directory checksums are inferred from segment trailers only for multi-entry packages.
        Task067Xp3ModernTests.WriteCoPackedPlain(package, ("event.psb", TopicCComposePlanTests.Fixture()),
            ("note.txt", "unchanged"u8.ToArray()));
        File.WriteAllText(holder, "not executable");
        string[] tools = [CoHxPlan.Extract, CoHxPlan.Compose];
        var binding = Binding(source, stage, new() { ["demo"] = package }) with
        {
            HxPlan = new(new string('A', 32), new string('B', 64), SafeFiles.HashFile(holder), ["demo"]),
            Components = new() { [CoHxPlan.Component] = holder }, Tools = tools
        };
        Action? interrupt = null;
        int writes = 0;
        using var worker = new CoWorkerHost(Worker, stage)
        {
            CompositionLimits = new(Writing: () => { if (++writes == 2) interrupt!(); })
        };
        using var task = new CoTaskPolicy(binding, worker);
        Require(task.Decide(true, ["demo"], tools, CoWritePolicy.StageOnly, false, [CoHxPlan.Component]), "Grant.");
        worker.SetProfileConsent(true);
        Require(Send(task, new("invoke", task.TaskId, "start", "demo", CoHxPlan.Extract, Scope: "package")).Ok, "Stage.");
        worker.SetProfileConsent(false);
        foreach (string call in new[] { "cancel-one", "stop-all" })
        {
            var prior = task.Snapshot();
            writes = 0;
            interrupt = call == "cancel-one" ? () => Require(task.CancelStep(call), "Cancel failed.") : task.Stop;
            var result = Send(task, Compose(task, call));
            var current = task.Snapshot();
            var published = Rows<CoPimgOutput>(stage, call, "composed").Single();
            Require(!result.Ok && result.Step is { State: CoStepState.Cancelled, HxCompose.ComposedCount: 1 } &&
                current.State == (call == "cancel-one" ? CoTaskState.Active : CoTaskState.Stopped) &&
                prior.BytesLeft - current.BytesLeft == published.Bytes && prior.FilesLeft - current.FilesLeft == 1 &&
                PsbPimgComposer.Reopen(SafeFiles.Child(stage, published.RelativePath), 2, 2) == published.Proof &&
                !Directory.EnumerateFiles(stage, "*.part", SearchOption.AllDirectories).Any(), "Bad partial settlement.");
        }
        Require(!Send(task, Compose(task, "late")).Ok && worker.ActualProcessStartCount == 0, "Stopped task restarted.");
    }

    static partial void RunControlled(string root, Action<string, Action> test);
}
