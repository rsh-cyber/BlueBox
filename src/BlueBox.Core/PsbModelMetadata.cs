using System.Text.Json.Serialization;

namespace BlueBox.Core;

internal sealed record PsbModelMetadata(int Version, int? CanvasWidth, int? CanvasHeight,
    PsbModelTexture[] Textures, PsbModelPart[] Parts, PsbModelMotion[] Motions, string[] Expressions,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ViewerModel = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Container { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public PsbModelPreview? Preview { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PreviewSkipReason { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int PreviewRendererRevision { get; init; }
}

internal sealed record PsbModelPreview(string PreviewFile, int Width, int Height, string? ObjectName, string? MotionName,
    int LayerCount, int VisibleLayers);

internal sealed record PsbModelTexture(string Name, int Width, int Height, int SourceWidth, int SourceHeight,
    string Format, int OffsetX, int OffsetY);

internal sealed record PsbModelPart(string Name, string[] Variants);

internal sealed record PsbModelMotion(string Group, string Name, int LayerCount, int? LastFrame, bool Difference = false);
