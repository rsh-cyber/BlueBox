namespace BlueBox.Core;

public sealed record IntakeFormatGroup(string Package, string Format, string Description, int Count)
{
    public bool ContentVerified => false;
}

public sealed record OriginalVideo(string Package, string Format, string RelativePath, string ConversionHint);

public sealed record IntakeFormatSummary(IntakeFormatGroup[] DeferredConversions, IntakeFormatGroup[] UnverifiedContainers,
    OriginalVideo[] OriginalVideos)
{
    internal const string Deferred = "原件已保留，跳过转换";
    internal const string VideoHint = "可在「视频」页选择原件，点击「另存 MP4」尝试转码。原件保留。";
    internal static bool IsOriginalVideo(AssetRecord asset) =>
        asset is { Kind: "video", ExternalMediaFormat: "wmv" or "asf", VideoMp4: "", VideoIssue: "", Error: "" };

    // The binding carries the canonical package name even if the external label was absent.
    internal static IntakeFormatGroup[] Group(IEnumerable<AssetRecord> assets, bool deferred) =>
        assets.Where(a => deferred ? a.State == Deferred : a.ContentVerified == false)
            .GroupBy(a => (Package: a.SourceBinding?.Source ?? a.Package, Format: a.ExternalMediaFormat!))
            .OrderBy(g => g.Key.Package, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Key.Format, StringComparer.Ordinal)
            .Select(g => new IntakeFormatGroup(g.Key.Package, g.Key.Format,
                deferred ? "专用格式已保留原件，入库时跳过转换。" : g.First().Category + "已识别结构，内容未核验。", g.Count()))
            .ToArray();

    internal static IntakeFormatSummary? Measure(string root, List<AssetRecord> assets)
    {
        var deferred = Group(assets, true);
        var containers = Group(assets, false);
        var videos = assets.Where(a => IsOriginalVideo(a) && SafeFiles.Within(a.RawPath, root))
            .Select(a => new OriginalVideo(a.SourceBinding?.Source ?? a.Package, a.ExternalMediaFormat!,
                ExternalIntake.Relative(root, a.RawPath), VideoHint)).ToArray();
        return deferred.Length + containers.Length + videos.Length == 0 ? null : new(deferred, containers, videos);
    }
}
