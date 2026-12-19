using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicCComposeCatalogTests
{
    private static PimgLayer Layer(int id, string name, int? diff = null) =>
        new(id - 1, id, name, diff, null, 0, 0, 2, 2, 255, true, 0, "normal", new(id, 0, 32, "PNG", id + ".png"));

    internal static void Run(string root, Action<string, Action> test)
    {
        const string list = """
            # comment,ignored
            :gallery,ignored
            *meta,ignored
            "画像,1",*A<10:0:center>|b?unlock,*C, a ,d,E,F
            "画像,2",a, E
            """;
        const string diff = """
            # comment
            a,SCENE.pimg,foo,42,diff,昼
            A,scene.PIMG,DIFF,昼,FOO,42
            b,absent,diff,夜
            C,scene,diff,朝
            d,scene,diff,昼
            D,scene,diff,夜
            d,scene,diff,昼
            E,scene,diff,夕
            """;
        var sample = PsbPimgComposition.Plan(2, 2, [
            Layer(1, "夜"), Layer(2, "昼", 1), Layer(3, "夕", 2), Layer(4, "夕", 1), Layer(5, "外", 1)
        ], default);
        var encodings = new (string Name, Func<string, byte[]> Encode)[]
        {
            ("UTF-8", Encoding.UTF8.GetBytes),
            ("UTF-8-BOM", s => [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(s)]),
            ("UTF-16LE", s => [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(s)]),
            ("UTF-16BE", s => [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes(s)]),
            ("UTF-16LE", Encoding.Unicode.GetBytes),
            ("UTF-16BE", Encoding.BigEndianUnicode.GetBytes),
            ("CP932", DataJson.Japanese.GetBytes),
            ("Kirikiri-0", s => Task039bStandPresetTests.EncodeTextStream(s, 0)),
            ("Kirikiri-1", s => Task039bStandPresetTests.EncodeTextStream(s, 1)),
            ("Kirikiri-2", s => Task039bStandPresetTests.EncodeTextStream(s, 2))
        };
        foreach (var (name, encode) in encodings)
            test($"TASK-085 gallery and diff catalog syntax, dedupe, conflicts and alignment {name} ({encode(list).Length} bytes)", () =>
            {
                var audit = KirikiriCgDiffCatalog.Audit(encode(list), encode(diff), [("ev/scene.psb", false, sample)]);
                Require(audit.Summary == new CoHxCatalogAudit(6, 5, 1, 1, 1, 1, 2, 1, name, name) { MatchedStacks = 1 } &&
                    audit.Details.Select(r => r.Status).SequenceEqual(["mapped-matched", "mapped-missing-container",
                        "mapped-missing-layer", "ambiguous-diff-entry", "ambiguous-layer", "unmapped-tag", "container-extra-diff"]) &&
                    audit.Details[0] is { Tag: "A", LayerId: 2, Diff: "昼", Thumbnail: "画像,1" } &&
                    audit.Details[0].LayerIds.SequenceEqual([1, 2]) &&
                    audit.Details[^1].Diff == "外", $"Incorrect {name} catalog summary {audit.Summary}.");
                if (name == "Kirikiri-2") DataJson.Save(Path.Combine(root, "catalog-synthetic.json"), audit);
            });

        test("TASK-100 unsupported multi-container expressions never count as missing files or authorize one side", () =>
        {
            var audit = KirikiriCgDiffCatalog.Audit(null,
                "a,ec__logo_dot|scene.pimg,diff,x\nb,absent,diff,x\nc,scene,diff,x"u8.ToArray(),
                [("scene.pimg", false, PsbPimgComposition.Plan(2, 2, [Layer(1, "x")], default))]);
            Require(audit.Summary is { UnsupportedMultiContainerCount: 1, MappedMissingContainer: 1, MappedMatched: 1 }
                && audit.Details[0] is { Status: "unsupported-multi-container", Plan: null }
                && audit.Details[1] is { Status: "mapped-missing-container", Plan: null }
                && audit.Details[2] is { Status: "mapped-matched", Plan: not null },
                "A multi-container expression was mistaken for a missing or valid single source.");
        });
        test("TASK-085 anonymous PSBs never claim CSV names and duplicate container basenames cannot bind", () =>
        {
            byte[] map = "a,scene,diff,x\nb,ev/scene,diff,x"u8.ToArray();
            var pimg = PsbPimgComposition.Plan(2, 2, [Layer(1, "x")], default);
            var hidden = KirikiriCgDiffCatalog.Audit(null, map, [("ev/scene.psb", true, pimg)]);
            var duplicate = KirikiriCgDiffCatalog.Audit(null, map,
                [("ev/scene.psb", false, pimg), ("other/scene.pimg", false, pimg)]);
            Require(hidden.Summary is { TagCount: 0, MappedMatched: 0, MappedMissingContainer: 2 } &&
                duplicate.Summary is { AmbiguousEntries: 1, MappedMatched: 1 } &&
                duplicate.Details.Single(r => r.Tag == "b") is { Container: "ev/scene.psb", InCgList: false },
                "Unproven container association.");
        });
        test("TASK-085 seton keeps all columns, attributes and order and audits invalid stacks without guessing", () =>
        {
            const string map = """
                full,scene,note,"a,b",seton,detail:face:base,diff,detail,mode,X
                FULL,SCENE,mode,X,DIFF,detail,seton,detail:face:base,note,"a,b"
                subset,scene,seton,detail:base
                partial,scene,diff,face
                backwards,scene,seton,base:face
                missing,scene,seton,notHere:base
                duplicate,scene,seton,face:FACE:base
                clash,scene,seton,face:base,diff,detail
                repeated,scene,seton,face:base,SETON,detail:base
                unknown,scene,mode,Y
                dangling,scene,seton,face:base,mode
                gap,scene,seton,face::base
                """;
            using var stream = new MemoryStream(TopicCComposePlanTests.Fixture("csv-stack"), false);
            var model = PsbPimgComposition.Read(stream);
            var audit = KirikiriCgDiffCatalog.Audit(null, Encoding.UTF8.GetBytes(map), [("scene.pimg", false, model)]);
            var row = audit.Definitions[0];
            Require(audit.Definitions.Length == 12 && audit.Format is { RowCount: 12, UnknownRows: 3 } &&
                audit.Format.ColumnCounts[10] == 2 && audit.Format.PropertyKeys["seton"] == 11 &&
                audit.Format.LayerDepths[3] == 4 &&
                row.Columns.SequenceEqual(["full", "scene", "note", "a,b", "seton", "detail:face:base",
                    "diff", "detail", "mode", "X"]) && row.Properties.Count == 4 && row.Properties["MODE"] == "X" &&
                row.LayerNames.SequenceEqual(["base", "face", "detail"]) &&
                audit.Definitions[8].Columns[5] == "detail:base" && audit.Definitions[10].Columns[^1] == "mode",
                "CSV column, property or stack order lost.");
            Require(audit.Summary is { MappingCount: 11, MappedMatched: 2, MatchedStacks: 2, UnknownEntries: 3,
                    InvalidStacks: 2, AmbiguousEntries: 3, MappedMissingLayer: 1 } &&
                audit.Details.Select(r => r.Status).SequenceEqual([
                    "mapped-matched", "mapped-matched", "partial-layer-without-base", "partial-layer-without-base",
                    "mapped-missing-layer", "ambiguous-diff-entry", "ambiguous-diff-entry", "ambiguous-diff-entry",
                    "unknown-diff-format", "unknown-diff-format", "unknown-diff-format"]) &&
                audit.Details[0].LayerIds.SequenceEqual([10, 11, 12]) && audit.Details[1].LayerIds.SequenceEqual([10, 12]) &&
                audit.Details.Skip(2).All(r => r.Plan == null && r.LayerIds.Length == 0),
                $"Incorrect ordered catalog matches: {audit.Summary}.");
        });
        test("TASK-085 verified seton catalogs resolve orphan patches by tag and resume distinct same-top plans",
            () => CheckStage(root));
        test("TASK-085 absent tables, extended-key conflicts and malformed streams have distinct results", () =>
        {
            var noMap = KirikiriCgDiffCatalog.Audit("a,X"u8.ToArray(), null, []);
            var conflict = KirikiriCgDiffCatalog.Audit(null, "x,a,diff,b,key,1\nX,a,diff,b,key,2"u8.ToArray(), []);
            Require(noMap.Summary is { UnmappedTags: 1, DiffMapEncoding: "absent" } &&
                    conflict.Details.Single().Status == "ambiguous-diff-entry", "Incorrect missing or conflicting table.");
            var mixed = KirikiriCgDiffCatalog.Audit(null, Encoding.UTF8.GetBytes("t,scene,diff,昼\nT,scene,diff,外"),
                [("scene.psb", false, sample)]);
            Require(mixed.Summary is { AmbiguousEntries: 1, ContainerExtraDiffs: 2, MappedMatched: 0 } &&
                mixed.Details.Skip(1).All(row => row.Diff == "夕"), "Conflict targets miscounted as absent.");
            string oversized = new string('x', 65_536) + "," + string.Join("|", Enumerable.Range(0, 257));
            foreach (byte[] invalid in new byte[][] { [0xfe, 0xfe, 2, 0xff, 0xfe], [0xff, 0xfe, 0x80],
                "x,\"unclosed"u8.ToArray(), Encoding.UTF8.GetBytes(oversized) })
            {
                try { _ = KirikiriCgDiffCatalog.Audit(invalid, null, []); }
                catch (InvalidDataException) { continue; }
                throw new Exception("Malformed catalog accepted.");
            }
        });
    }

    private static void CheckStage(string root)
    {
        string folder = Path.Combine(root, "catalog-stage-" + Guid.NewGuid().ToString("N"));
        string extract = Directory.CreateDirectory(Path.Combine(folder, "extract")).FullName;
        var stage = new CoPimgStage();
        var targets = new List<CoHxTarget>();
        void Add(string relative, byte[] bytes, string magic, string archive)
        {
            string path = Path.Combine(extract, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            string hash = SafeFiles.HashFile(path);
            var target = targets.Find(t => t.RelativePath == archive);
            if (target == null)
            {
                target = new("fixture", path, hash, archive);
                targets.Add(target);
            }
            var id = new CoHxMemberIdentity("edition", archive, target.Sha256, relative == "main/cglist.csv" ? 2 : 1,
                relative, -1, 0, "", "", MappedPayload.Adler(bytes).ToString("X8"));
            stage.Remember(new CoHxReceipt(id, "verified", bytes.LongLength, hash, id.ExpectedAdler32,
                magic, relative, "outer-plain"));
        }

        CoHxComposeSummary Compose(string call, string? tag = null)
        {
            var command = new CoTaskCommand("invoke", "fixture", call, ToolId: CoHxPlan.Compose,
                Scope: tag == null ? "staged" : "single", ContainerPath: tag == null ? null : "scene.pimg", DiffName: tag);
            return stage.Compose(folder, "edition", targets.ToArray(), command, 1 << 20, 16, default);
        }

        Add("scene.pimg", TopicCComposePlanTests.Fixture("csv-stack"), "PSB", "evimage.xp3");
        var bare = Compose("bare");
        Require(bare is { CatalogAudit: null, ComposedCount: 1, UnresolvedCount: 3 } &&
            bare.UnresolvedReasons.GetValueOrDefault("partial-layer-without-base") == 3,
            "A standalone local patch was published without a catalog base.");
        Add("main/imagediffmap.csv", """
            smile,scene,seton,face:base
            plain,scene,seton,detail:base
            event,scene,seton,detail:face:base
            alias,scene,seton,detail:face:base
            hidden,scene,seton,off:base
            """u8.ToArray(), "CSV", "data.xp3");
        Add("main/cglist.csv", "thumb,smile,plain,event,alias,hidden"u8.ToArray(), "CSV", "data.xp3");
        var single = Compose("single", "event");
        Require(single is { Status: "verified", ComposedCount: 1, UnresolvedCount: 0,
                CatalogAudit: { TagCount: 5, MappedMatched: 5, MatchedStacks: 5 } },
            $"Explicit CSV tag not resolved: {single.Status} {single.CatalogAudit}.");
        var batch = Compose("batch");
        Require(batch is { Status: "verified", ComposedCount: 3, SkippedExistingCount: 2, UnresolvedCount: 0 },
            $"Effective stack count or reuse mismatch: {batch.Status} {batch.ComposedCount}/{batch.SkippedExistingCount}.");

        var outputs = new List<CoPimgOutput>();
        foreach (string line in File.ReadLines(Path.Combine(folder, batch.Manifest)))
        {
            using var json = JsonDocument.Parse(line);
            var row = json.RootElement;
            if (row.GetProperty("kind").GetString() != "composed") continue;
            var output = row.GetProperty("data").Deserialize<CoPimgOutput>(CoTaskWire.Json)!;
            Require(PsbPimgComposer.Reopen(Path.Combine(folder, output.RelativePath), 2, 2) == output.Proof &&
                output.Proof is { OpaquePixels: 4, NonTransparentPixels: 4 }, "CSV output proof changed.");
            if (row.GetProperty("callId").GetString() == "single")
                Require(output.CatalogTag == "event", "Explicit tag selected another stack.");
            outputs.Add(output);
        }
        var plain = outputs.Single(o => o.CatalogTag == "plain");
        var full = outputs.Single(o => o.CatalogTag == "event");
        Require(outputs.Count == 5 && outputs.Select(o => o.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 5 &&
            plain.LayerId == 12 && full.LayerId == 12 && plain.Proof!.PixelSha256 != full.Proof!.PixelSha256 &&
            plain.StackLayerIds.SequenceEqual([10, 12]) && full.StackLayerIds.SequenceEqual([10, 11, 12]) &&
            full.StackLayerNames.SequenceEqual(["base", "face", "detail"]),
            "Plans with the same target were confused or a duplicate stack was republished.");
        var resumed = Compose("resumed");
        Require(resumed is { Status: "verified", ComposedCount: 0, SkippedExistingCount: 5, BytesWritten: 0, UnresolvedCount: 0 } &&
            Directory.GetFiles(Path.Combine(folder, "composed"), "*.png", SearchOption.AllDirectories).Length == 5,
            "Repeat composition rewrote or lost a catalog output.");
    }
}
