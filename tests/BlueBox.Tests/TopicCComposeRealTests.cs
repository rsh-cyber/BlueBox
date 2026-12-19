using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCComposeTests
{
    // Only the explicitly approved acceptance fixture may enter the isolation path.
    private static readonly Dictionary<string, string> Archives = new()
    {
        ["data"] = "BD6CD740E508EF6B1310AFF303F85E4371E2B657C767E95A9758A33A867C5179",
        ["patch"] = "4A567E122CC14D8E6720D5FB02D7C0CB2BFC18C76A3E64679E4888D002EC2303",
        ["evimage"] = "9C6611EA99BDEE9925CCCB6782A9D9403CE30C9EAA3415CC3525E2AFC8E12C1F"
    };

    static partial void RunControlled(string root, Action<string, Action> test)
    {
        string? folder = Environment.GetEnvironmentVariable("BLUEBOX_TEST_C03_ANGELS_JP");
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_C06_ALLOW_REAL") != "1" ||
            string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            Console.WriteLine("SKIP TASK-085 controlled samples (requires BLUEBOX_TEST_C06_ALLOW_REAL=1 and Angels JP)");
            return;
        }
        string? stella = Environment.GetEnvironmentVariable("BLUEBOX_TEST_TASK067_REAL");
        if (string.IsNullOrWhiteSpace(stella) || !Directory.Exists(stella))
            Console.WriteLine("SKIP TASK-085 Stella (sample unavailable)");
        else test("TASK-085 Stella remains on the ordinary route with zero workers", () =>
        {
            var report = KirikiriEditionInventory.Inspect(stella);
            string stage = Path.Combine(root, "control-c06");
            using var worker = new CoWorkerHost(Worker, stage);
            var binding = Binding(report.ResolvedRoot, stage, new() { ["evimage"] = Path.Combine(report.ResolvedRoot, "evimage.xp3") });
            var prepared = CoHxPlan.Prepare(binding, report, default, out var error);
            DataJson.Save(Path.Combine(root, "control.json"), new { report.EditionId, report.RecommendedRoute,
                report.Packages, specialized = prepared.HxPlan != null, worker.ActualProcessStartCount,
                worker.ProfileRegistrationCount, worker.ProfileInitializations });
            Require(ReferenceEquals(prepared, binding) && error == null && prepared.HxPlan == null &&
                report.RecommendedRoute == "normal-readonly" && report.Packages.Length == 11 &&
                report.Packages.All(p => p.Stage == "official-profile-matched") &&
                worker.ActualProcessStartCount == 0 && !Directory.Exists(stage), "Unexpected special route.");
        });
        test("TASK-085 Angels: catalog probes, first verified full image, interleaved batch and zero-cost replay",
            () => Angels(root, folder));
    }

    private static CoHxReceipt[] Members(string stage)
    {
        string manifest = Path.Combine(stage, "co-extract-manifest.jsonl");
        return File.ReadLines(manifest).Select(line => JsonSerializer.Deserialize<CoHxReceipt>(line, CoTaskWire.Json)!)
            .Where(r => r.Status == "verified").ToArray();
    }

    private static Dictionary<string, string> ProbeCatalogs(CoTaskPolicy task, string root, string stage,
        List<string> failures)
    {
        string[] catalogs = ["cglist.csv", "imagediffmap.csv"];
        string[] folders = ["", "main/", "system/", "csv/", "data/", "allage/", "scenario/", "config/", "script/"];
        string[] salts = ["", "xp3hnp"];
        string[] candidates = folders.SelectMany(prefix => catalogs.Select(file => prefix + file)).ToArray();
        var hashes = (from name in candidates
                      let split = name.LastIndexOf('/') + 1
                      from domain in split == 0 ? new[] { "" } : new[] { "", name[..split], name[..(split - 1)] }
                      from salt in salts
                      let file = domain == "" ? name : name[split..]
                      select new { name, domain, file, salt, fileHash = Xp3HxNameResolver.FileHash(file, salt),
                          domainHash = Xp3HxNameResolver.DomainHash(domain, salt) }).ToArray();
        var report = new List<object>();
        var selections = new Dictionary<string, string>();
        void Save() => DataJson.Save(Path.Combine(root, "candidates.json"), new { folders, salts, report, selections, failures });
        foreach (string id in new[] { "data", "patch" })
        {
            // A member lookup authenticates the entire index before selection. A miss writes no unrelated payload.
            var probe = new CoTaskCommand("invoke", task.TaskId, "probe-" + id, id, CoHxPlan.Extract,
                Scope: "member", FileHash: Xp3HxNameResolver.FileHash("cglist.csv", "xp3hnp"),
                CandidateNames: candidates.Except(Xp3HxNameResolver.BuiltIns, StringComparer.OrdinalIgnoreCase).ToArray());
            var reply = Send(task, probe);
            var stats = reply.Step?.HxExtract?.Packages.SingleOrDefault();
            if (stats is not { AuthenticatedRecords: > 0 } || (!reply.Ok && reply.Code != "unresolved-mapping"))
            {
                // A failed index is not a negative name lookup. Preserve the failure, continue independent
                // image checks, and fail acceptance after collecting their results in this one grant.
                failures.Add($"{id}: {reply.Code}");
                report.Add(new { archive = id + ".xp3", reply.Code, stats, status = "probe-failed" });
                Save();
                if (reply.Code is "cancelled" or "stopped" or "input-changed" or "disk-space-low" or "budget-exceeded")
                    throw new InvalidDataException(reply.Code);
                continue;
            }
            var hits = stats.CandidateLocations.Where(m => hashes.Any(h => h.fileHash == m.FileHash)).ToArray();
            if (stats.AuthenticatedRecords != (id == "data" ? 1949 : 1716) || hits.Length != 2)
                failures.Add($"{id}: unexpected index or catalog count");
            var probes = hashes.Select(h => new { h.name, h.domain, h.file, h.salt, h.fileHash, h.domainHash,
                fileHits = hits.Where(m => m.FileHash == h.fileHash).Select(m => m.Index).ToArray(),
                paired = hits.Where(m => m.Path == h.name && m.FileHash == h.fileHash &&
                    m.DomainHash == h.domainHash).Select(m => m.Index).ToArray() });
            var found = new List<object>();
            foreach (var hit in hits)
            {
                if (!Members(stage).Any(r => r.Identity.Archive == id + ".xp3" && r.Identity.OuterIndex == hit.Index))
                {
                    var extracted = Send(task, probe with { CallId = $"csv-{id}-{hit.Index}", FileHash = null,
                        MemberIndex = hit.Index });
                    if (!extracted.Ok)
                    {
                        failures.Add($"{id}/{hit.Index}: {extracted.Code}");
                        found.Add(new { hit.Index, extracted.Code, status = "extraction-failed" });
                        if (extracted.Code is "cancelled" or "stopped" or "input-changed" or "disk-space-low" or "budget-exceeded")
                            throw new InvalidDataException(extracted.Code);
                        continue;
                    }
                }
                var receipt = Members(stage).Single(r => r.Identity.Archive == id + ".xp3" && r.Identity.OuterIndex == hit.Index);
                var file = SafeFiles.Child(Path.Combine(stage, "extract"), receipt.RelativePath);
                Require(receipt.Bytes <= KirikiriCgDiffCatalog.MaxBytes && SafeFiles.HashFile(file) == receipt.Sha256,
                    "Unverifiable CSV input.");
                string kind = Path.GetFileName(hashes.First(h => h.fileHash == hit.FileHash).name);
                byte[] bytes = File.ReadAllBytes(file);
                CgCatalogResult check;
                try
                {
                    check = KirikiriCgDiffCatalog.Audit(kind == catalogs[0] ? bytes : null,
                        kind == catalogs[1] ? bytes : null, []);
                }
                catch (InvalidDataException)
                {
                    failures.Add($"{id}/{hit.Index}: invalid-catalog");
                    found.Add(new { hit.Index, receipt.Sha256, receipt.Bytes, status = "invalid-catalog" });
                    continue;
                }
                string expected = (id == "data" ? "main/" : "") + kind;
                bool paired = hit.Path == expected && receipt.RelativePath == expected &&
                    receipt.NameSource == "candidate-hash" && hashes.Any(h => h.name == expected &&
                    h.salt == "xp3hnp" && h.domainHash == hit.DomainHash && h.fileHash == hit.FileHash);
                found.Add(new { kind, hit.Index, hit.DomainHash, hit.FileHash, hit.Path, receipt.NameSource, paired,
                    receipt.RelativePath, receipt.Sha256, receipt.Bytes, parsed = check.Summary, check.Format });
                if (!paired) { failures.Add($"{id}/{hit.Index}: {expected} pair not proven"); continue; }
                // Never silently choose a conflicting entry from one package. Patch supersedes the base for this test only.
                if (hits.Count(m => hashes.Any(h => h.fileHash == m.FileHash && Path.GetFileName(h.name) == kind)) == 1)
                    selections[kind] = receipt.RelativePath;
                else selections.Remove(kind);
            }
            report.Add(new { archive = id + ".xp3", stats.ArchiveSha256, stats.OuterEntryCount, stats.AuthenticatedRecords,
                stats.MappedCount, stats.CandidateFileHits, stats.CandidatePairHits, probes, found });
            Save();
        }
        return selections;
    }

    private static void Angels(string root, string folder)
    {
        var before = TopicCIsolationTests.ReadProfiles();
        Require(before is { Packages: 0, Mappings: 0 } && TopicCIsolationTests.WorkerIds().Length == 0, "Isolation baseline.");
        var report = KirikiriEditionInventory.Inspect(folder);
        string stage = SafeFiles.Child(root, "angels-" + Guid.NewGuid().ToString("N"));
        AgentPaths.KeepDisjoint(report.ResolvedRoot, stage);
        var paths = Archives.Keys.ToDictionary(id => id, id => Path.Combine(report.ResolvedRoot, id + ".xp3"));
        Require(report.EditionId == "DCDAC6A2D2D9AE91B16EEF842824622D" &&
            paths.All(kv => SafeFiles.HashFile(kv.Value) == Archives[kv.Key]), "Unexpected sample.");
        var binding = CoHxPlan.Prepare(Binding(report.ResolvedRoot, stage, paths), report, default, out var diagnostic);
        Require(!Directory.Exists(stage) && binding.Tools.Contains(CoHxPlan.Compose) && binding.HxPlan is
            { BootstrapSha256: "236966CECBE545A115C6DBB60AE569104204ACE2433E0F507FA6091809CD8EE5",
              SourceSha256: "FF58C3677A7C7D586475032A9B4F248C6079D373C81F9BD4DFB0850FB75B2BF7",
              Packages.Length: 3 }, "Unapproved component or package " + diagnostic);
        try
        {
            using var worker = new CoWorkerHost(Worker, stage);
            Require(worker.AvailabilityError == null, worker.AvailabilityError ?? "Missing worker.");
            using var task = new CoTaskPolicy(binding, worker);
            Require(task.Decide(true, [.. paths.Keys], [CoHxPlan.Extract, CoHxPlan.Compose], CoWritePolicy.StageOnly,
                false, [CoHxPlan.Component]), "Card approval failed.");
            worker.SetProfileConsent(true);
            var failures = new List<string>();
            var selections = ProbeCatalogs(task, root, stage, failures);
            DataJson.Save(Path.Combine(root, "derivation.json"), new { worker.ActualProcessStartCount,
                worker.ProfileInitializations, worker.ProfileRegistrationCount, worker.IsolationMode,
                worker.WorkerSha256, worker.LastDerivation, failures });
            string? list = selections.GetValueOrDefault("cglist.csv");
            string? map = selections.GetValueOrDefault("imagediffmap.csv");
            var extract = Send(task, new("invoke", task.TaskId, "first-member", "evimage", CoHxPlan.Extract,
                Scope: "member", MemberIndex: 1));
            var first = Members(stage).Single(r => r.Identity.Archive == "evimage.xp3");
            Require(extract.Ok && first is { Bytes: 57215949, Magic: "PSB", ActualAdler32: "B6270B5A",
                Sha256: "43A1B12D31BA46706C870B85EBC6938A3FDD2777C9DAAFE8404ACBE1A167AC3E" },
                "Single member proof changed.");
            using (var header = new BinaryReader(File.OpenRead(SafeFiles.Child(Path.Combine(stage, "extract"), first.RelativePath))))
            {
                header.BaseStream.Position = 4;
                DataJson.Save(Path.Combine(root, "diagnostics.json"), new { first, version = header.ReadUInt16(),
                    flags = header.ReadUInt16(), tableOffsets = Enumerable.Range(0, 8).Select(_ => header.ReadUInt32()).ToArray() });
            }
            var firstModel = Describe(stage, first);
            DataJson.Save(Path.Combine(root, "first-model.json"), Evidence(firstModel));
            var single = Send(task, Compose(task, "single", first.RelativePath, layers: true, name: "ev101ae")
                with { CgListPath = list, DiffMapPath = map });
            var output = Rows<CoPimgOutput>(stage, "single", "composed").SingleOrDefault();
            var layers = Rows<CoPimgOutput>(stage, "single", "exported-layer").ToArray();
            var reopened = output == null ? null : PsbPimgComposer.Reopen(SafeFiles.Child(stage, output.RelativePath),
                firstModel.Width, firstModel.Height);
            bool rawVerified = layers.Length == firstModel.Layers.Count(l => l.Resource != null) && layers.Length > 0 &&
                layers.All(l => SafeFiles.HashFile(SafeFiles.Child(stage, l.RelativePath)) == l.FileSha256);
            DataJson.Save(Path.Combine(root, "first.json"), new { first, single.Code, single.Step?.HxCompose,
                chain = output?.StackLayerIds, output, reopened, rawVerified, layers });
            if (!single.Ok || output == null || output.Proof != reopened || reopened is not { Width: 1920, Height: 1080, NonTransparentPixels: > 0 } ||
                !rawVerified || output.CatalogTag != "ev101ae" || !output.StackLayerNames.SequenceEqual(["Aa", "Ae"]))
                failures.Add("First complete ev101ae or raw layers failed: " + single.Code);

            var more = Send(task, new("invoke", task.TaskId, "five-members", "evimage", CoHxPlan.Extract,
                Scope: "package", MaxMembers: 5));
            worker.SetProfileConsent(false);
            var originals = Members(stage).Where(r => r.Identity.Archive == "evimage.xp3").ToArray();
            Require(more.Ok && originals.Length == 5 && originals.All(r => r.Magic == "PSB") &&
                more.Step?.HxExtract is { ExtractedCount: 4, SkippedExistingCount: 1 }, "Five-container extraction failed.");
            var models = originals.ToDictionary(o => o.RelativePath, o => Describe(stage, o));
            DataJson.Save(Path.Combine(root, "layers.json"), originals.Select(o => new
                { original = o, model = Evidence(models[o.RelativePath]) }));
            var pairs = originals.Select(o =>
            {
                string expected = $"ev{100 + o.Identity.OuterIndex}a.pimg";
                bool paired = o.NameSource == "candidate-hash" && o.RelativePath == expected &&
                    o.Identity.DomainHash == Xp3HxNameResolver.DomainHash("", "xp3hnp") &&
                    o.Identity.FileHash == Xp3HxNameResolver.FileHash(expected, "xp3hnp");
                return new { o.Identity.OuterIndex, o.Identity.DomainHash, o.Identity.FileHash, expected,
                    o.RelativePath, o.NameSource, paired, o.Sha256 };
            }).ToArray();
            var fields = models.Values.SelectMany(m => m.Layers).SelectMany(l => l.FieldKeys)
                .GroupBy(k => k).ToDictionary(g => g.Key, g => g.Count());
            int preCatalogPartial = models.Values.SelectMany(m => m.Plans).Count(p => p.Error == "partial-layer-without-base");
            DataJson.Save(Path.Combine(root, "names.json"), new { pairs, fields, preCatalogPartial });
            if (pairs.Any(p => !p.paired) || !pairs.Select(p => p.OuterIndex).Order().SequenceEqual([1, 2, 3, 4, 5]))
                failures.Add("Missing exact name pairs in the five authenticated members.");
            var request = Compose(task, "batch", max: 32) with { CgListPath = list, DiffMapPath = map };
            var batch = Send(task, request);
            var results = Rows<CoPimgOutput>(stage, "batch", "composed")
                .Concat(Rows<CoPimgOutput>(stage, "batch", "skipped-existing")).ToArray();
            var details = Rows<CgCatalogDetail>(stage, "batch", "catalog").ToArray();
            var format = Rows<CgCatalogFormat>(stage, "batch", "catalog-format").SingleOrDefault();
            var audit = batch.Step?.HxCompose?.CatalogAudit;
            var matched = details.Where(d => d.Status == "mapped-matched").ToDictionary(d => d.Tag,
                StringComparer.OrdinalIgnoreCase);
            var coverage = originals.Select(o => new { o.RelativePath,
                layers = models[o.RelativePath].Layers.Length,
                matches = matched.Values.Count(d => d.Container == o.RelativePath),
                orderedStacks = matched.Values.Count(d => d.Container == o.RelativePath && d.LayerIds.Length > 1),
                inGallery = matched.Values.Count(d => d.Container == o.RelativePath && d.InCgList) }).ToArray();
            if (list != "cglist.csv" || map != "imagediffmap.csv" ||
                format is not { RowCount: 4272, UnknownRows: 0 } ||
                audit is not { TagCount: 4699, MappingCount: 4272, MappedMatched: > 0, MatchedStacks: > 0,
                    UnknownEntries: 0, InvalidStacks: 0, AmbiguousEntries: 0, MappedMissingLayer: 0 } ||
                coverage.Any(c => c.orderedStacks == 0 || c.inGallery == 0) ||
                !matched.TryGetValue("ev102ab", out var ab) || !ab.LayerNames.SequenceEqual(["Aa", "Ab"]) ||
                !matched.TryGetValue("ev102ae", out var ae) || !ae.LayerNames.SequenceEqual(["Aa", "Ae"]))
                failures.Add("Incomplete tag, layer or ordered stack coverage.");
            DataJson.Save(Path.Combine(root, "csv-audit.json"), new { selections, failures,
                format, audit, coverage, details, anonymous = originals.Count(o => o.NameSource == "anonymous"),
                sampleSize = originals.Length });
            var comparisons = CompareBases(stage, models, results).ToArray();
            DataJson.Save(Path.Combine(root, "pixel-coverage.json"), comparisons);
            int verified = 0, fullFrames = 0, ordered = 0;
            foreach (var row in results)
            {
                var model = models[row.Source];
                var png = PsbPimgComposer.Reopen(SafeFiles.Child(stage, row.RelativePath), model.Width, model.Height);
                if (png == row.Proof && png.NonTransparentPixels > 0) verified++;
                if (row.CatalogTag == null || !matched.TryGetValue(row.CatalogTag, out var plan) ||
                    plan.Container != row.Source || !plan.LayerIds.SequenceEqual(row.StackLayerIds) ||
                    !plan.LayerNames.SequenceEqual(row.StackLayerNames) || plan.LayerIds.Length == 0) continue;
                var bottom = model.Layers.Single(l => l.LayerId == plan.LayerIds[0]);
                if (!bottom.CoversCanvas(model.Width, model.Height) || png is not { Width: 1920, Height: 1080 } ||
                    !comparisons.Any(c => c.Source == row.Source && c.Tag == row.CatalogTag && c.Preserved)) continue;
                fullFrames++;
                if (plan.LayerIds.Length > 1) ordered++;
            }
            var groups = results.GroupBy(row => (row.Source, Base: row.StackLayerIds.FirstOrDefault()))
                .Select(group => new { group.Key.Source, group.Key.Base, images = group.Count(),
                    distinctPixels = group.Select(o => o.Proof!.PixelSha256).Distinct().Count() }).ToArray();
            DataJson.Save(Path.Combine(root, "batch.json"), new { batch.Code, batch.Step?.HxCompose,
                verified, fullFrames, ordered, fullyVisible = comparisons.Count(c => c.OutputVisible == 1920 * 1080),
                results, groups });
            var prior = task.Snapshot();
            var replay = Send(task, request with { CallId = "resume" });
            var done = Send(task, new("finish", task.TaskId));
            var after = TopicCIsolationTests.ReadProfiles();
            var remaining = TopicCIsolationTests.WorkerIds();
            int parts = Directory.GetFiles(stage, "*.part", SearchOption.AllDirectories).Length;
            int unchanged = originals.Count(o =>
                SafeFiles.HashFile(SafeFiles.Child(Path.Combine(stage, "extract"), o.RelativePath)) == o.Sha256);
            var previous = prior.Steps.Select(s => new { s.CallId, s.Reason, s.HxExtract, s.HxCompose });
            DataJson.Save(Path.Combine(root, "real.json"), new { report.EditionId, before, after, remaining, parts,
                worker.ActualProcessStartCount, worker.ProfileInitializations, worker.ProfileRegistrationCount,
                worker.IsolationMode, worker.WorkerSha256, worker.LastDerivation, previous, unchanged, verified, fullFrames, ordered, failures,
                initialBudget = binding.Budget, beforeReplay = new { prior.BytesLeft, prior.FilesLeft },
                replay = replay.Step?.HxCompose, done.Task?.BytesLeft, done.Task?.FilesLeft, done.Task?.Counters,
                uniqueOutputs = results.Append(output).OfType<CoPimgOutput>().DistinctBy(r => r.RelativePath).Count() });
            Require(after == before && remaining.Length == 0 && parts == 0 && unchanged == 5 &&
                worker.ActualProcessStartCount == 1 && worker.ProfileInitializations == 1 && worker.ProfileRegistrationCount == 1 &&
                worker.IsolationMode == "appcontainer-zero-cap" &&
                done.Task?.Counters is { UserDecisionCount: 1, ExtraConsentPromptCount: 0, WriteCount: 0, RegisterCount: 0 },
                "Isolation, source preservation or decision counter failed.");
            Require(batch.Ok && batch.Step?.HxCompose is { ContainerCount: 5, UnresolvedCount: 0,
                    SkippedExistingCount: 1 } page &&
                page.ComposedCount == Math.Min(32, page.DiffPlanCount - 1) &&
                results.Length == page.ComposedCount + 1 && page.RemainingPlans == page.DiffPlanCount - results.Length &&
                verified == results.Length &&
                fullFrames == results.Length && ordered > 0 && results.Any(r => r.CatalogTag == "ev102ae") &&
                results.Any(r => r.CatalogTag == "ev101ae" && r.Proof == reopened) &&
                results.Select(r => r.Source).Distinct().Count() == 5 &&
                groups.Any(g => g.images > 1 && g.distinctPixels > 1) &&
                groups.All(g => g.images == g.distinctPixels), "Incomplete or indistinguishable batch: " + batch.Code);
            int left = batch.Step!.HxCompose!.RemainingPlans;
            Require(replay.Ok && done.Ok && replay.Step?.HxCompose is { UnresolvedCount: 0 } reuse &&
                reuse.SkippedExistingCount == verified && reuse.ComposedCount == Math.Min(32, left) &&
                reuse.RemainingPlans == left - reuse.ComposedCount && reuse.HasMore == (left > 32) &&
                (reuse.BytesWritten == 0) == (left == 0) &&
                prior.BytesLeft - reuse.BytesWritten == done.Task?.BytesLeft &&
                prior.FilesLeft - reuse.ComposedCount == done.Task.FilesLeft, "Next page charged reused plans or missed new output.");
            Require(failures.Count == 0, "Incomplete catalog probes: " + string.Join(", ", failures));
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(SafeFiles.CheckProjectPath(root, stage), recursive: true);
        }
        Require(!Directory.Exists(stage), "Unexpected temporary output.");
    }

    private sealed record FrameCoverage(string Source, string? Tag, int BaseId, string BasePixelSha256,
        int BaseVisible, int OutputVisible, int LostBasePixels, int OutsideChanged, int ChangedPixels,
        bool CoversCanvas, bool Preserved);

    // Reopen the published PNG, compare it to the separately decoded original base, and never
    // infer an opaque background for artwork whose original base itself contains transparency.
    private static IEnumerable<FrameCoverage> CompareBases(string stage, Dictionary<string, PimgContainer> models,
        CoPimgOutput[] results)
    {
        foreach (var group in results.Where(r => r.StackLayerIds.Length != 0)
            .GroupBy(r => (r.Source, BaseId: r.StackLayerIds[0])))
        {
            var model = models[group.Key.Source];
            var root = model.Select(null, group.Key.BaseId);
            using var input = File.OpenRead(SafeFiles.Child(Path.Combine(stage, "extract"), group.Key.Source));
            var rendered = PsbPimgComposer.Render(input, model, root);
            var bg = PsbPimgRaster.Png(rendered.Png, default);
            bool canvas = root.Stack.Length == 1 && root.Target.CoversCanvas(model.Width, model.Height) &&
                bg.Width == model.Width && bg.Height == model.Height;
            foreach (var row in group)
            {
                var png = PsbPimgRaster.Png(File.ReadAllBytes(SafeFiles.Child(stage, row.RelativePath)), default);
                var patches = row.StackLayerIds.Skip(1).Select(id => model.Select(null, id).Target).ToArray();
                int lost = 0, outside = 0, changed = 0, visible = 0;
                for (int i = 0; i < bg.Bgra.Length; i += 4)
                {
                    if (bg.Bgra[i + 3] != 0) visible++;
                    if (png.Bgra[i + 3] < bg.Bgra[i + 3]) lost++;
                    if (png.Bgra.AsSpan(i, 4).SequenceEqual(bg.Bgra.AsSpan(i, 4))) continue;
                    changed++;
                    int x = i / 4 % bg.Width, y = i / 4 / bg.Width;
                    bool inside = false;
                    foreach (var layer in patches)
                        if (x >= layer.Left && y >= layer.Top && x < layer.Left + layer.Width && y < layer.Top + layer.Height)
                        {
                            inside = true;
                            break;
                        }
                    if (!inside) outside++;
                }
                int output = row.Proof!.NonTransparentPixels;
                bool preserved = canvas && visible > 0 && output >= visible && lost == 0 && outside == 0 &&
                    (patches.Length == 0 ? changed == 0 : changed > 0);
                yield return new(row.Source, row.CatalogTag, group.Key.BaseId, rendered.PixelSha256,
                    visible, output, lost, outside, changed, canvas, preserved);
            }
        }
    }

    private static PimgContainer Describe(string stage, CoHxReceipt row)
    {
        using var file = File.OpenRead(SafeFiles.Child(Path.Combine(stage, "extract"), row.RelativePath));
        return PsbPimgComposition.Read(file);
    }

    private static object Evidence(PimgContainer model) => new { model.Width, model.Height, model.Layers,
        fieldKeys = model.Layers.SelectMany(l => l.FieldKeys).Distinct().Order().ToArray(),
        plans = model.Plans.Select(p => new { p.Target.LayerId, p.Error, p.AmbiguousName,
            chain = p.Stack.Select(l => l.LayerId) }) };
}
