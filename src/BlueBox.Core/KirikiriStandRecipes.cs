using System.Security.Cryptography;
using System.Text.Json;

namespace BlueBox.Core;

// Automatic recipes are distinct from user-confirmed recipes. The PBD and all active PNGs
// have to remain present in this project and agree with the same host member evidence.
internal static class KirikiriStandRecipes
{
    internal const string Source = "kirikiri-pbd";
    private const int MaxRecipes = 1000; // ProjectCompositionService limit, including manual recipes.

    internal static int Refresh(ProjectSession project, CancellationToken token)
    {
        var recipes = project.Document.CompositionRecipes;
        int capacity = MaxRecipes - recipes.Count(r => r.Source != Source);
        var current = Discover(project, token).Take(Math.Max(0, capacity)).ToArray();
        token.ThrowIfCancellationRequested();
        recipes.RemoveAll(r => r.Source == Source);
        recipes.AddRange(current);
        return current.Length;
    }

    internal static int Count(ProjectSession project, CancellationToken token)
    {
        var recorded = project.Document.CompositionRecipes.Where(r => r.Source == Source)
            .ToLookup(r => r.Id, StringComparer.OrdinalIgnoreCase);
        if (recorded.Count == 0) return 0;
        return Discover(project, token).Count(r => recorded[r.Id].Count() == 1 &&
            SameRecipe(recorded[r.Id].Single(), r));
    }

    internal static bool Matches(ProjectSession project, CompositionRecipe recipe, CancellationToken token) =>
        !string.IsNullOrEmpty(recipe.PbdTableAssetId) &&
        Discover(project, token, recipe.PbdTableAssetId).Any(current => SameRecipe(recipe, current));

    private static bool SameRecipe(CompositionRecipe recipe, CompositionRecipe current) =>
        recipe.Id == current.Id && Identity(recipe) == current.Id;

    // Content-addressed, so refreshing the same table after an unrelated patch preserves
    // both the recipe ID and the link to any compositions the user has already rendered.
    private static string Identity(CompositionRecipe recipe) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            recipe.ProjectId, recipe.Source, recipe.Method, recipe.PbdTableAssetId, recipe.PbdTableSha256, recipe.Layers
        }, DataJson.LineOptions)).AsSpan(0, 16));

    private static IEnumerable<CompositionRecipe> Discover(ProjectSession project, CancellationToken token, string? tableId = null)
    {
        token.ThrowIfCancellationRequested();
        if (project.Document.Imported || !project.Assets.Any(a => a.ExternalMediaFormat == "pbd" &&
                a.KirikiriStandMemberName != null)) yield break;
        var sets = KirikiriStandParser.Discover(project, token, hostOnly: true, tableId: tableId);
        if (sets.Count == 0) yield break;
        var tables = project.Assets.Where(a => a.ExternalMediaFormat == "pbd")
            .ToLookup(a => a.RawPath, KirikiriStandImages.PathComparer);
        var images = project.Assets.Where(a => a.Kind == "image" && a.KirikiriStandMemberName is { Length: > 0 })
            .ToLookup(a => a.Id, StringComparer.OrdinalIgnoreCase);
        foreach (var set in sets)
        {
            token.ThrowIfCancellationRequested();
            if (tables[set.TablePath].Count() != 1) continue;
            CompositionRecipe? recipe;
            try { recipe = Create(project, tables[set.TablePath].Single(), set, images, token); }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or
                ArgumentException or NotSupportedException or OverflowException) { continue; }
            if (recipe != null) yield return recipe;
        }
    }

    private static CompositionRecipe? Create(ProjectSession project, AssetRecord table, KirikiriStandSet set,
        ILookup<string, AssetRecord> images, CancellationToken token)
    {
        // An absent visible layer must not turn a partial stack into a complete portrait.
        // Optional hidden layers stay available for interactive selection in the stand browser.
        var active = set.Layers.Where(l => l.Visible && l.Opacity > 0).ToArray();
        if (active.Length is 0 or > 256) return null;
        var specs = new List<CompositionLayerSpec>(active.Length);
        var bounds = new List<(int, int, int, int)>(active.Length);
        foreach (var layer in KirikiriStandPresets.OrderBottomToTop(set, active))
        {
            token.ThrowIfCancellationRequested();
            if (layer.ImagePath is not { } path || layer.AssetId is not { } id || images[id].Count() != 1 ||
                !Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase)) return null;
            var image = images[id].Single();
            var header = MultiLayerPortraitComposer.ReadHeader(path, token);
            if (header.Format != MultiLayerPortraitComposer.LayerFormat.Png ||
                layer.Width > 0 && header.Width != layer.Width || layer.Height > 0 && header.Height != layer.Height)
                return null;
            bounds.Add((layer.Left, layer.Top, header.Width, header.Height));
            specs.Add(new()
            {
                AssetId = id, LayerId = layer.LayerId, Name = layer.Name, Sha256 = image.PreviewSha256,
                Left = layer.Left, Top = layer.Top, Opacity = layer.Opacity
            });
        }
        _ = MultiLayerPortraitComposer.GetCanvas(bounds);
        var recipe = new CompositionRecipe
        {
            ProjectId = project.Document.ProjectId, Source = Source, Method = "multi-alpha",
            Name = SafeFiles.Slug("PBD_" + set.CharacterName), PbdTableAssetId = table.Id,
            PbdTableSha256 = table.Sha256, Layers = specs
        };
        recipe.Id = Identity(recipe);
        return recipe;
    }
}
