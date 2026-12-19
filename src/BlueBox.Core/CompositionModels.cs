using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed class CompositionRecipe
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "立绘";
    public string Method { get; set; } = "alpha";
    public string Source { get; set; } = "user-confirmed";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PbdTableAssetId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PbdTableSha256 { get; set; }
    public string BaseAssetId { get; set; } = "";
    public string OverlayAssetId { get; set; } = "";
    public string BaseSha256 { get; set; } = "";
    public string OverlaySha256 { get; set; } = "";
    public int X { get; set; }
    public int Y { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CompositionLayerSpec>? Layers { get; set; }
}

public sealed class CompositionLayerSpec
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AssetId { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RelativePath { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LayerId { get; set; }
    public string Name { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public int Left { get; set; }
    public int Top { get; set; }
    public int Opacity { get; set; } = 255;
}

public sealed class CompositionOutput
{
    public string RecipeId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Sha256 { get; set; } = "";
}
public sealed class CompositionReport
{
    public string ProjectId { get; set; } = "";
    public string ProjectTitle { get; set; } = "";
    public bool Requested { get; set; }
    public int Generated { get; set; }
    public int Failed { get; set; }
    public string Status { get; set; } = "";
    public List<string> Notes { get; set; } = [];
}

public static class ProjectOutput
{
    public static string Plan(GameCandidate game, string parent)
    {
        parent = System.IO.Path.GetFullPath(parent);
        if (parent.Equals(game.Root, StringComparison.OrdinalIgnoreCase) || SafeFiles.Within(parent, game.Root))
            throw new IOException("请选择游戏原目录之外的保存文件夹。");
        var name = SafeFiles.Slug(game.Title) + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var result = System.IO.Path.Combine(parent, name); var suffix = 2;
        while (Directory.Exists(result) || File.Exists(result))
            result = System.IO.Path.Combine(parent, name + "_" + suffix++);
        return result;
    }
}
