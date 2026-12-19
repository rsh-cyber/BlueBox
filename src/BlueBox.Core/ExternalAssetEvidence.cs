using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

// A layout is an external statement, separate from observations made by BlueBox.
public sealed record ExternalImageEvidence(string DimensionsSource = "unknown", int? Width = null, int? Height = null,
    int? Stride = null, string? Channels = null, string? Palette = null, string? AlphaSource = null,
    string PlaneRole = "unknown", string? RelatedAsset = null, string Composition = "unknown",
    string? ReferencePath = null, string? ReferenceSource = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FrameGroup { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? FrameIndex { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? FrameCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? ColorKey { get; init; }
}

// Null counts mean no comparison was possible (for example a size mismatch), not zero errors.
public sealed record ExternalPixelComparison(string Difference, int? ColorMismatchPixels, int? AlphaMismatchPixels,
    int? FirstAlphaX, int? FirstAlphaY, byte? Alpha, byte? ReferenceAlpha);

public sealed record ExternalAssetReview(bool? ByteExact, string? RangeStatus, string? TextRole, ExternalImageEvidence? Image,
    string? LayoutStatus, string? PixelStatus, string? ReferenceSha256)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public ExternalPixelComparison? PixelComparison { get; init; }
    [JsonIgnore] public bool IsMetadata => TextRole is "reference-list" or "frame-description";
    [JsonIgnore] public bool HasConflict => RangeStatus == "mismatch" || LayoutStatus == "conflict" ||
        PixelStatus is "mismatch" or "dimension-mismatch";
}

internal static class ExternalAssetEvidence
{
    private static readonly string[] MediaSuffixes =
        [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".tlg", ".gal", ".wav", ".ogg", ".mp3", ".opus"];

    internal static void Validate(string root, string name, bool? exact, long? offset, long? length,
        ExternalImageEvidence? image, string? textRole)
    {
        if (exact == true && (offset == null || length == null))
            throw new InvalidDataException(name + " 的 byteExact 需要来源偏移与长度。");
        if (textRole is not (null or "script" or "reference-list" or "frame-description" or "unknown"))
            throw new InvalidDataException(name + " 的 textRole 不受支持。");
        if (image == null) return;
        if (image.FrameGroup != null || image.FrameIndex != null || image.FrameCount != null)
        {
            if (string.IsNullOrWhiteSpace(image.FrameGroup) || image.FrameGroup.Length > 512 ||
                image.FrameGroup.Any(char.IsControl) || image.FrameGroup.Contains(':') ||
                image.FrameGroup.Replace('\\','/').Split('/').Any(s => s is "" or "." or "..") ||
                image.FrameCount is not (>= 1 and <= 1_000_000) ||
                image.FrameIndex is not >= 1 || image.FrameIndex > image.FrameCount)
                throw new InvalidDataException("帧组标识、帧号和总帧数须同时提供，帧号从 1 开始且不能超过总数。");
        }
        if (image.ColorKey is { } key && (key.Length != 7 || key[0] != '#' || !key.Skip(1).All(char.IsAsciiHexDigit) ||
            image.AlphaSource is not ("header-color-key" or "color-key")))
            throw new InvalidDataException("色键须为 #RRGGBB，且 alphaSource 应声明色键来源。");
        if (textRole != null || image.DimensionsSource is not ("header" or "metadata" or "inferred" or "unknown") ||
            image.PlaneRole is not ("color" or "alpha" or "mask" or "composite" or "unknown") ||
            image.Composition is not ("complete" or "partial" or "unknown") ||
            (image.Width == null) != (image.Height == null) || image.Width is <= 0 || image.Height is <= 0 || image.Stride is <= 0 ||
            new[] { image.Channels, image.Palette, image.AlphaSource, image.ReferenceSource }.Any(
                s => s != null && (string.IsNullOrWhiteSpace(s) || s.Length > 512 || s.Any(char.IsControl))))
            throw new InvalidDataException(name + " 的图像布局证据不完整或字段不受支持。");
        if (image.RelatedAsset != null)
        {
            string related = SafeFiles.Child(root, image.RelatedAsset);
            if (related.Equals(SafeFiles.Child(root, name), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("图像的关联平面不能为自身。");
        }
        if ((image.ReferencePath == null) != (image.ReferenceSource == null))
            throw new InvalidDataException("独立参照需同时声明 referencePath 和 referenceSource。");
        if (image.ReferencePath != null)
        {
            _ = SafeFiles.Child(root, image.ReferencePath); // syntax only during manifest preflight
            if (!image.ReferencePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("独立参照必须是原始源根下的 PNG 文件。");
        }
    }

    // Measure the supplied file again on proposal and confirmation. Never import external pass/fail flags.
    internal static ExternalAssetReview? Measure(AssetRecord asset, string? gameRoot, bool? exact,
        ExternalImageEvidence? image, string? textRole, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (image != null && asset.Kind != "image" || textRole != null && asset.ExternalMediaFormat != "script-text")
            throw new InvalidDataException(asset.Id + " 的证据类型与实际文件不符。");
        string? range = null, layout = null, pixels = null, sha = null;
        ExternalPixelComparison? comparison = null;
        if (exact == true)
        {
            if (asset.SourceBinding is not { SourceOffset: long start, SourceLength: long length } binding || gameRoot == null)
                throw new InvalidDataException("原样核验需要已绑定的区段。");
            string source = AgentPaths.SourceMember(gameRoot, binding.Source, false);
            range = length == asset.StoredSize && Check("range", source, start).GetProperty("matches").GetBoolean()
                ? "match" : "mismatch";
        }
        if (exact == false) range = "not-applicable";
        if (asset.ExternalMediaFormat == "script-text")
            textRole = ClassifyText(asset, textRole, token);
        if (image != null)
        {
            int bpp = image.Channels?.ToUpperInvariant() switch
            {
                "BGR" or "RGB" => 3, "ARGB" or "ABGR" or "RGBA" or "BGRA" => 4,
                "L" or "A" or "GRAY" => 1, _ => 0
            };
            bool mismatch = image.Width is int w && (w != asset.Width || image.Height != asset.Height) ||
                bpp > 0 && image.Stride is int stride && stride < (long)asset.Width * bpp;
            layout = mismatch ? "conflict" : image.DimensionsSource is "inferred" or "unknown" ? "candidate" : "declared";
            if (image.ReferencePath != null)
            {
                if (gameRoot == null || asset.ExternalMediaFormat != "png" || image.ReferenceSource == null)
                    throw new InvalidDataException("独立像素核验需要原始源根、来源说明和静态 PNG。");
                string reference = AgentPaths.Input(AgentPaths.SourceMember(gameRoot, image.ReferencePath, false), directory: false);
                if (asset.SourceBinding is { } source && reference.Equals(AgentPaths.SourceMember(gameRoot, source.Source, false),
                    StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("不得使用该产物的同源封包作为独立参照。");
                using var input = File.OpenRead(reference);
                if (input.Length is < 33 or > 64 * 1024 * 1024) throw new InvalidDataException("独立参照应为不超过 64 MiB 的 PNG。");
                sha = SafeFiles.HashStream(input, token);
                if (asset.SourceBinding is { } bound && sha.Equals(bound.SourceSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("独立参照与绑定源文件内容相同，复制或改名不能建立独立对照。");
                var result = Check("pixels", reference, 0);
                pixels = result.GetProperty("status").GetString();
                // Older records have only the verdict and source fingerprint. Remeasure those
                // same fields on replay so a software upgrade alone does not invalidate them.
                if (asset.ExternalReview is not { PixelComparison: null })
                {
                    int? Count(string name) => result.TryGetProperty(name, out var count) ? count.GetInt32() : null;
                    var point = result.TryGetProperty("firstAlphaMismatch", out var item) && item.ValueKind == JsonValueKind.Object
                        ? item : (JsonElement?)null;
                    comparison = new(result.GetProperty("difference").GetString()!, Count("colorMismatchPixels"),
                        Count("alphaMismatchPixels"), point?.GetProperty("x").GetInt32(), point?.GetProperty("y").GetInt32(),
                        point?.GetProperty("alpha").GetByte(), point?.GetProperty("referenceAlpha").GetByte());
                }
            }
        }
        if (image == null && range == null && textRole == null) return null;
        return new(exact, range, textRole, image, layout, pixels, sha) { PixelComparison = comparison };

        JsonElement Check(string mode, string source, long offset) =>
            JsonSerializer.SerializeToElement(AgentMediaVerification.Probe(asset.RawPath, mode, source, offset, token).Data,
                DataJson.LineOptions);
    }

    private static string ClassifyText(AssetRecord asset, string? declared, CancellationToken token)
    {
        if (asset.StoredSize is > 0 and <= 1024 * 1024)
        {
            using var stream = File.OpenRead(asset.RawPath);
            string? content = ExternalMediaProbe.ReadText(stream, token);
            if (content != null)
            {
                string trimmed = content.Trim();
                if ((trimmed.StartsWith("<Frames", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) && trimmed.Contains("<Frames", StringComparison.OrdinalIgnoreCase))
                    && trimmed.Contains("</Frames>", StringComparison.OrdinalIgnoreCase)) return "frame-description";
                using var reader = new StringReader(content);
                int matches = 0;
                while (reader.ReadLine() is { } line)
                {
                    var item = line.Trim().Trim('"');
                    if (item.Length == 0) continue;
                    // Some lists append an integer frame number to a path.
                    int suffix = item.LastIndexOf('/');
                    if (suffix > 0 && suffix + 1 < item.Length &&
                        item.AsSpan(suffix + 1).IndexOfAnyExceptInRange('0', '9') < 0)
                        item = item[..suffix];
                    if (!MediaSuffixes.Any(ext => item.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
                        return declared ?? "unknown";
                    matches++;
                }
                if (matches >= 2) return "reference-list";
            }
        }
        return declared ?? "unknown";
    }
}
