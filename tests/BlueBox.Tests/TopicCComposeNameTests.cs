using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static class TopicCComposeNameTests
{
    // Independent index vectors from ag-verify-2. All member payloads in these tests are synthetic.
    private const string Main = "F051058EFED71C42", Empty = "94D4A97C61498621";
    private const string MapHash = "092B4C129BF7BB55AD033CB0D55BBAC631F7C553CF1139FC773B0864F81ED137";
    private static readonly string[] Events =
    [
        "8585A4FBA8BA052B78E7AA8D50497DBC00B27C22DE21957CD6ABD41442F70CDE",
        "5485385588454BCD934043D63A4C43E8CE0FF088BAAA9DC65B9B11EED6D8316C",
        "01359ED19EB38672C0BFA44AE68983E262BFA9F0DF16B9E64501F6029B5E6659",
        "1323743A33530C74516D45237DF13F11F960FBADFFCF6E7D6605C44077931EEE",
        "73BF18F4282084D8C7306C8DC3335684C16502F052DD9EA436A83CABE045C919"
    ];

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-085 one grant resolves main/imagediffmap.csv then restores an authenticated PIMG and composes a CSV stack",
            () => Session(root));
        test("TASK-095 sample-first and catalog-first agree after reuse and trusted checkpoint recovery", () =>
        {
            var first = Session(Path.Combine(root, "map-first"));
            var late = Session(Path.Combine(root, "sample-first"), sampleFirst: true);
            Require(first == late && first.Hits == 1 && first.Missing == 0 && first.Plans > 0,
                "Catalog order changed plans, hits, missing counts or composed PNG digest.");
        });
        test("TASK-085 only live, scoped and unchanged catalog receipts seed exact hash pairs",
            () => Candidates(Path.Combine(root, "catalog-security")));
    }

    private static (int Plans, int Hits, int Missing, string Hash) Session(string root, bool sampleFirst = false)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "names-source")).FullName;
        string portable = Path.Combine(root, "portable");
        string stage = Directory.CreateDirectory(sampleFirst
            ? Path.Combine(portable, "Data", "co-tasks", Guid.NewGuid().ToString("N"))
            : Path.Combine(root, "names-stage")).FullName;
        string component = Path.Combine(source, "holder.exe");
        File.WriteAllText(component, "offline placeholder");
        File.WriteAllBytes(Path.Combine(stage, "drip_program.json"), TopicCDripTests.CreateJson());
        var paths = new Dictionary<string, string>
        {
            ["data"] = Path.Combine(source, "data.xp3"),
            ["event"] = Path.Combine(source, "evimage.xp3")
        };
        Task067Xp3ModernTests.WriteCoHx(paths["data"], "tag1,ev101a,seton,face:base"u8.ToArray(), 0,
            "valid-0", Main, MapHash);
        Task067Xp3ModernTests.WriteCoHx(paths["event"], TopicCComposePlanTests.Fixture("csv-stack"), 0,
            "valid-0", Empty, Events[0]);
        string[] tools = [CoHxPlan.Extract, CoHxPlan.Compose];
        var binding = new CoTaskBinding("scan", Guid.NewGuid().ToString("N"), "", "", source, 0, "task085-names",
            "", stage, paths, tools, new(TimeSpan.FromMinutes(2), 16, 4 << 20, 16, 2))
        {
            CheckpointRoot = sampleFirst ? portable : null,
            Components = new() { [CoHxPlan.Component] = component },
            HxPlan = new(new string('B', 32), new string('C', 64), SafeFiles.HashFile(component), [.. paths.Keys])
        };
        string workerDir = Environment.GetEnvironmentVariable("BLUEBOX_COWORKER_DIR")
            ?? Path.Combine(AppContext.BaseDirectory, "tools", "co-worker");
        using var worker = new CoWorkerHost(workerDir, stage);
        using var task = new CoTaskPolicy(binding, worker);
        Require(task.Decide(true, [.. paths.Keys], tools, CoWritePolicy.StageOnly, false, [CoHxPlan.Component]),
            "Catalog card rejected.");
        worker.SetProfileConsent(true);
        foreach (string id in sampleFirst ? paths.Keys.Reverse() : paths.Keys)
        {
            var result = task.HandleAsync(new("invoke", task.TaskId, "find-" + id, id, CoHxPlan.Extract,
                Scope: "member", MemberIndex: 1)).GetAwaiter().GetResult();
            Require(result.Ok && result.Step?.HxExtract?.ExtractedCount == 1, id + " extraction failed: " + result.Code);
        }
        if (sampleFirst)
        {
            for (int i = 0; i < 2; i++)
            {
                var reuse = task.HandleAsync(new("invoke", task.TaskId, "again-" + i, "event", CoHxPlan.Extract,
                    Scope: "package")).GetAwaiter().GetResult();
                // The full package also contains notice.txt. Only that extra member may spend bytes.
                var page = reuse.Step?.HxExtract;
                Require(reuse.Ok && page != null && page.SkippedExistingCount == i + 1 &&
                    page.ExtractedCount == 1 - i && page.BytesWritten == (i == 0 ? "notice"u8.Length : 0),
                    $"Package replay {i} failed: {reuse.Code}, new={page?.ExtractedCount}, " +
                    $"reused={page?.SkippedExistingCount}, bytes={page?.BytesWritten}.");
            }
        }
        worker.SetProfileConsent(false);
        var rows = File.ReadLines(Path.Combine(stage, "co-extract-manifest.jsonl"))
            .Select(line => JsonSerializer.Deserialize<CoHxReceipt>(line, CoTaskWire.Json)!).ToArray();
        if (sampleFirst)
        {
            var first = rows[0];
            var reused = rows.Skip(2).Where(r => r.Identity == first.Identity).ToArray();
            Require(rows.Length == 6 && first is { Status: "verified", NameSource: "anonymous",
                RelativePath: "evimage/000001_8585A4FB.psb" } && rows[1].RelativePath == "main/imagediffmap.csv" &&
                reused.Length == 2 && reused.All(r => r.Status == "skipped-existing" && r.NameSource == "anonymous" &&
                    r.RelativePath == first.RelativePath && r.Sha256 == first.Sha256) &&
                SafeFiles.HashFile(SafeFiles.Child(stage, "extract/" + first.RelativePath)) == first.Sha256 &&
                !File.Exists(Path.Combine(stage, "extract", "ev101a.pimg")), "Alias rewrote the original or receipt.");
        }
        else
            Require(rows.Length == 2 && rows.All(r => r is { Status: "verified", NameSource: "candidate-hash" }) &&
                rows[0].RelativePath == "main/imagediffmap.csv" && rows[1].RelativePath == "ev101a.pimg",
                "Did not recover both names from their domain and file hashes.");
        var compose = task.HandleAsync(new("invoke", task.TaskId, "compose", ToolId: CoHxPlan.Compose,
            Scope: "single", ContainerPath: "ev101a.pimg", DiffName: "tag1")).GetAwaiter().GetResult();
        DataJson.Save(Path.Combine(root, "catalog-name-lookup.json"), new { rows, compose.Code, hxCompose = compose.Step?.HxCompose });
        Require(compose.Ok && compose.Step?.HxCompose is { ComposedCount: 1, CatalogAudit.MappedMatched: 1 } &&
            worker.ActualProcessStartCount == 0 && worker.ProfileInitializations == 1 &&
            task.Snapshot().Counters is { UserDecisionCount: 1, ExtraConsentPromptCount: 0 },
            "Catalog lookup or ordered composition failed: " + compose.Code);
        var summary = compose.Step!.HxCompose!;
        string digest = SafeFiles.HashFile(Directory.GetFiles(Path.Combine(stage, "composed"), "*.png",
            SearchOption.AllDirectories).Single());
        if (sampleFirst)
        {
            Require(summary.ResolvedAliasCount == 1 && task.HandleAsync(new("finish", task.TaskId)).GetAwaiter()
                .GetResult().Ok && CoStageRecovery.Inspect(portable, stage) is { Protected: true, ExternalOnly: false },
                "Missing authenticated alias checkpoint.");
            var recovered = CoStageRecovery.Restore(portable, stage, Path.Combine(root, "recovered"),
                false, _ => { }, default);
            Require(recovered is { Status: "completed", Written: true, Registered: true },
                "Alias checkpoint recovery failed: " + recovered.Status);
        }
        return (summary.DiffPlanCount, summary.CatalogAudit!.MappedMatched, summary.CatalogAudit.MappedMissingContainer, digest);
    }

    private static void Candidates(string root)
    {
        var stage = new CoPimgStage();
        string folder = Directory.CreateDirectory(Path.Combine(root, "extract", "main")).FullName;
        string path = Path.Combine(folder, "imagediffmap.csv");
        var bases = Enumerable.Range(101, 5).Select(n => $"ev{n}a")
            .Concat(["EV101A", "ev101a.psb", "../escape", "NUL", @"other\event", "C:stream", new string('s', 121)]);
        byte[] bytes = Encoding.UTF8.GetBytes(string.Join("\n", bases.Select((b, i) => $"tag{i},{b},seton,face:base")));
        File.WriteAllBytes(path, bytes);
        var id = new CoHxMemberIdentity("edition", "data.xp3", new string('A', 64), 134, "sample.bin", 0, 134,
            Main, MapHash, MappedPayload.Adler(bytes).ToString("X8"));
        var target = new CoHxTarget("data", Path.Combine(root, "data.xp3"), id.ArchiveSha256, id.Archive);
        var row = new CoHxReceipt(id, "verified", bytes.Length, SafeFiles.HashFile(path), id.ExpectedAdler32,
            "UTF-8", "main/imagediffmap.csv", "candidate-hash");
        File.WriteAllText(Path.Combine(root, "co-extract-manifest.jsonl"), JsonSerializer.Serialize(row, CoTaskWire.Json));
        string[] Names(string edition = "edition", string task = "task") =>
            stage.CatalogCandidates(root, edition, task, default).ToArray();
        Require(Names().Length == 0 &&
            !stage.RememberExtraction("task", target with { Sha256 = new string('C', 64) }, row) &&
            !stage.RememberExtraction("task", target, row with { NameSource = "anonymous" }) &&
            !stage.RememberExtraction("task", target, row with { Identity = id with { DomainHash = Empty } }) &&
            !stage.RememberExtraction("task", target, row with { Status = "skipped-existing" }) && Names().Length == 0,
            "Untrusted checkpoint, archive, name or hash pair seeded catalog candidates.");
        Require(stage.RememberExtraction("task", target, row) && Names(task: "another").Length == 0 &&
            Names("foreign").Length == 0, "Catalog candidates crossed task or edition scope.");
        string[] names = Names();
        Require(names.Length == 10, "Invalid or duplicate candidate stems entered the host lookup.");
        var resolver = new Xp3HxNameResolver(catalogNames: names);
        var basic = new Xp3HxNameResolver();
        for (int i = 0; i < Events.Length; i++)
        {
            var item = id with { Archive = "evimage.xp3", DomainHash = Empty, FileHash = Events[i] };
            string expected = $"ev{101 + i}a.pimg";
            Require(Xp3HxNameResolver.FileHash(expected, "xp3hnp") == item.FileHash &&
                resolver.Resolve(item, true, "PSB").RelativePath == expected &&
                resolver.Resolve(item with { DomainHash = Main }, true, "PSB").NameSource == "anonymous" &&
                basic.Resolve(item, true, "PSB").NameSource == "anonymous" &&
                resolver.ProbeFiles(item.FileHash).Count == 0, "Missing or unscoped catalog match for " + expected);
        }
        var image = new CoHxReceipt(id with { Archive = "evimage.xp3", DomainHash = Empty, FileHash = Events[0] },
            "verified", 1, new string('C', 64), id.ExpectedAdler32, "PSB", "evimage/1.psb", "anonymous");
        var duplicate = image with { Identity = image.Identity with { Archive = "other.xp3" }, RelativePath = "other/1.psb" };
        var map2 = row with { RelativePath = "patch/imagediffmap.csv", Collision = true, OriginalResolvedPath = row.RelativePath };
        int Aliases(params CoHxReceipt[] receipts) => CoPimgStage.ResolveAliases(root, receipts, null, default).Count;
        Require(Aliases(row, image) == 1 && Aliases(row, image, duplicate) == 0 && Aliases(row, map2, image) == 0 &&
            Aliases(row, image with { Reason = "ambiguous-candidate" }) == 0 &&
            Aliases(row, image with { Identity = image.Identity with { DomainHash = Main } }) == 0 &&
            Aliases(row, image with { Identity = image.Identity with { EditionId = "foreign" } }) == 0,
            "A conflicting name, table, edition, domain or archive was bound.");
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        Require(Names().Length == 0 && Aliases(row, image) == 0, "Changed CSV supplied trusted candidates.");

        byte[] large = Encoding.UTF8.GetBytes(string.Join("\n", Enumerable.Range(0, 2200)
            .Select(i => $"t{i},asset{i},diff,base")));
        File.WriteAllBytes(path, large);
        string adler = MappedPayload.Adler(large).ToString("X8");
        var plain = row with
        {
            Identity = id with { StoredName = row.RelativePath, ArchiveSlot = -1, FilterFlag = -1,
                DomainHash = "", FileHash = "", ExpectedAdler32 = adler },
            Bytes = large.Length, Sha256 = SafeFiles.HashFile(path), ActualAdler32 = adler, NameSource = "outer-plain"
        };
        Require(stage.RememberExtraction("task", target, plain) && Names().Length == 4080,
            "Plain catalog discovery failed to reserve caller capacity.");
        var bounded = new Xp3HxNameResolver(candidateNames: Enumerable.Range(0, 16).Select(n => $"a{n}.csv"),
            catalogNames: Names());
        Require(bounded.ProbeFiles(Xp3HxNameResolver.FileHash("asset0.pimg", "xp3hnp")).Count == 0,
            "Derived names leaked into response probe dictionaries.");
    }
}
