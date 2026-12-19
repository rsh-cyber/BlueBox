using System.IO;
using BlueBox.Core;
using BlueBox.Core.Workflows;
using static Task029CliTests;

internal static partial class TopicCIntakeAuditTests
{
    private static void HostPbdRecipes(string root, bool offline = false)
    {
        if (offline) root = Path.Combine(root, "offline");
        string work = Path.Combine(root, "pbd-host");
        string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(work, "stage")).FullName;
        string portable = Directory.CreateDirectory(Path.Combine(work, "portable")).FullName;
        string output = Path.Combine(work, "project");
        var packages = new Dictionary<string, string>();
        var set = new Inputs(stage);
        const string archive = "fgimage.xp3";

        static byte[] Pixel(byte green) =>
            [.. "TLG5.0\0raw\x1a"u8, 3, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 18, 0, 0, 0,
                1, 1, 0, 0, 0, 0, 1, 1, 0, 0, 0, green, 1, 1, 0, 0, 0, 0];
        static Dictionary<string, object?> Layer(int id, int left = 0) => new()
        {
            ["name"] = "layer" + id, ["layer_type"] = 0, ["layer_id"] = id,
            ["left"] = left, ["top"] = 0, ["width"] = 1, ["height"] = 1
        };
        static byte[] Table(params object[] rows) => Task039bPbdCodecTests.EncodeNs0(rows);

        set.Add("hero.pbd", Table(Layer(9, 1), Layer(7)), archive);
        set.Add("hero_7.tlg", Pixel(10), archive);
        set.Add("hero_9.tlg", Pixel(20), archive);
        set.Add("npc.pbd", Table(Layer(3)), archive);
        set.Add("npc_3__idx5_12345678.tlg", Pixel(30), archive);
        set.Rows[^1] = set.Rows[^1] with { Collision = true, OriginalResolvedPath = "npc_3.tlg",
            Identity = set.Rows[^1].Identity with { StoredName = "npc_3.tlg" } };
        // Even a materialized file that looks like a perfect match cannot attest an anonymous layer.
        set.Add("ghost.pbd", Table(Layer(4)), archive);
        set.Add("ghost_4.tlg", Pixel(40), archive);
        set.Rows[^1] = set.Rows[^1] with { NameSource = "anonymous" };
        set.Add("000010_AABBCCDD.pbd", Table(Layer(1)), archive);
        set.Rows[^1] = set.Rows[^1] with { NameSource = "anonymous" };
        set.Add("000011_BBCCDD00.tlg", Pixel(50), archive);
        set.Rows[^1] = set.Rows[^1] with { NameSource = "anonymous" };
        set.Add("foreign.pbd", Table(Layer(5)), archive);
        set.Add("foreign_5.tlg", Pixel(60), "patch.xp3");
        set.Add("incomplete.pbd", Table(Layer(8), Layer(6)), archive);
        set.Add("incomplete_6.tlg", Pixel(70), archive);
        for (int i = 0; i < set.Rows.Count; i++)
        {
            var row = set.Rows[i];
            string name = row.Identity.Archive, file = Path.Combine(source, name);
            if (packages.TryAdd(name, file)) File.WriteAllText(file, "synthetic " + name);
            set.Rows[i] = row with { Identity = row.Identity with { ArchiveSha256 = SafeFiles.HashFile(file) } };
        }
        var binding = new CoTaskBinding("scan", Guid.NewGuid().ToString("N"), "", output, source, 0, "check-c07", "",
            stage, packages, [CoHxPlan.Extract], new(TimeSpan.FromMinutes(5), 20, 64L << 20, 128, 1));
        if (offline) binding = binding with { Budget = new(TimeSpan.Zero, 0, 0, 0, 0) };
        var result = new CoTaskCommitBridge(portable).Finish(binding, CoWritePolicy.CreateProject, false,
            new(set.Rows.ToArray(), [], null) { PreviewAllowance = offline ? CoStageRecovery.HostPreviewBudget : null }, default);
        Require(result is { Written: true, Diagnosed: true, Status: "completed" }, "PBD intake failed: " + result);
        var project = ProjectRepository.Open(output);
        var ready = HostTlgPreviews.Measure(project, default);
        var recipes = project.Document.CompositionRecipes;
        Require(ready is { PreviewableCount: 7, ComposableRecipeCount: 2, RawOnlyCount: 0 } &&
            project.Document.CoExtraction?.ImageReadiness == ready && recipes.Count == 2 &&
            recipes.All(r => r.Source == "kirikiri-pbd"), "Unexpected PBD/TLG counts: " + ready);
        var hero = recipes.Single(r => r.PbdTableAssetId == "extract/hero.pbd");
        var npc = recipes.Single(r => r.PbdTableAssetId == "extract/npc.pbd");
        var layers = ProjectCompositionService.ResolveMulti(project, hero);
        var image = WrappedPictures.DecodePngPixels(MultiLayerPortraitComposer.RenderPng(layers), default);
        Require(layers.Select(l => l.LayerId).SequenceEqual(["7", "9"]) && image.Width == 2 && image.Height == 1 &&
            image.Bgra[1] == 10 && image.Bgra[5] == 20 &&
            ProjectCompositionService.ResolveMulti(project, npc).Single().LayerId == "3",
            "Saved PBD recipe could not regenerate the expected pixels from the reopened project.");
        var sets = KirikiriStandParser.DiscoverInProject(project);
        Require(sets.All(s => s.CharacterName is "npc" or "hero" or "incomplete") &&
            sets.Single(s => s.CharacterName == "incomplete").Layers.Count(l => l.AssetId != null) == 1,
            "A cross-package or anonymous layer was bound, or a partial was lost.");
        hero.Layers![0].Left++;
        Require(KirikiriStandRecipes.Count(project, default) == 1, "Edited stack remained verified.");
        try { ProjectCompositionService.ResolveMulti(project, hero, checkHashes: false); throw new Exception("Forged PBD recipe accepted."); }
        catch (InvalidDataException) { }
        hero.Layers![0].Left--;
        var ids = recipes.Select(r => r.Id).ToArray();
        Require(KirikiriStandRecipes.Refresh(project, default) == 2 && ids.SequenceEqual(recipes.Select(r => r.Id)),
            "Repeated discovery duplicated or replaced verified recipes.");
        var original = project.Assets.Single(a => a.Id == "extract/hero_7.tlg");
        File.WriteAllBytes(original.RawPath, Pixel(99));
        Require(KirikiriStandRecipes.Count(project, default) == 1, "Original was not verified alongside preview.");
        DataJson.Save(Path.Combine(root, "pbd-recipes-098.json"), new
        {
            synthetic = true, ready, reopenedLayers = layers.Select(l => l.LayerId), image.Width, image.Height,
            renderedGreens = new[] { (int)image.Bgra[1], image.Bgra[5] }, anonymousBindings = 0,
            crossPackageBindings = 0, incompleteRecipes = 0, changedRecipeRejected = true, changedSourceRejected = true
        });
    }
}
