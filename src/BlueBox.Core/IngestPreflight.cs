using System.Text.Json;

namespace BlueBox.Core;

// Counts include candidate files after manifest.ignore / dialogue and before media validation.
// Source paths and the baseline are declarations here. Only ingest opens and verifies them.
public sealed record IngestPreflightReport(int StagedFiles, int CandidateAssets, int UnmappedCandidates,
    string[] ExcludedReports, bool HasNativeBaseline, bool HasTool, string[] Warnings)
{
    public int UnmappedBeforeExclusion => UnmappedCandidates + ExcludedReports.Length;
    public bool HasSourceRoot { get; init; }
    public ScriptRecoveryReport? ScriptRecovery { get; init; }
    public DialogueReview? DialogueReview { get; init; }
    public ScriptMappingReview? BinaryMappings { get; init; }
    public bool DiscoveryIncomplete => ScriptRecovery?.Truncated == true;
}

public static class IngestPreflight
{
    public static IngestPreflightReport Inspect(string stagedPath, CancellationToken token = default) =>
        ExternalIngest.Inspect(stagedPath, token);
}

internal static partial class ExternalIngest
{
    internal static IngestPreflightReport Inspect(string stagedPath, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string staged = AgentPaths.Input(stagedPath, directory: true);
        string file = SafeFiles.Child(staged, ManifestName);
        string hash = "";
        var manifest = File.Exists(file) ? ReadJson<Manifest>(AgentPaths.Input(file, directory: false), 16 * 1024 * 1024, out hash) : null;
        if (manifest != null && manifest.SchemaVersion != 1) throw new InvalidDataException("入库清单 schemaVersion 必须为 1。");
        CheckProvenance(manifest?.Provenance);
        var scan = ReadStaging(staged, file, null, manifest, hash, token);
        var warnings = scan.Warnings;
        warnings.InsertRange(0, scan.Review.Issues.Select(p => $"{p.Field} · {p.Count:N0} 条 · 第 {p.Record} 条。{p.Message}"));
        bool baseline = !string.IsNullOrWhiteSpace(manifest?.NativeBaselineProject);
        bool tool = !string.IsNullOrWhiteSpace(manifest?.Provenance?.Tool);
        bool root = !string.IsNullOrWhiteSpace(manifest?.SourceRoot);
        int unmapped = scan.Files.Count(f => f.SourcePackage == null);
        if (manifest == null) warnings.Add("暂存根目录缺少 ingest-manifest.json，请先建立入库清单。");
        if (!root) warnings.Add("清单未声明 sourceRoot，入库时请用 --source-root 指定原游戏目录。");
        if (scan.Excluded.Length != 0)
            warnings.Add($"排除提取报告前有 {unmapped + scan.Excluded.Length} 项未声明来源。");
        if (scan.Files.Length == 0) warnings.Add("没有候选资源，请核对暂存目录和 ignore。");
        warnings.AddRange(ExternalIntakeQuality.SourceWarnings(baseline, tool, unmapped));
        return new(scan.Files.Length + scan.Excluded.Length, scan.Files.Length, unmapped, scan.Excluded,
            baseline, tool, warnings.ToArray()) { HasSourceRoot = root, DialogueReview = scan.Review,
                BinaryMappings = scan.BinaryMappings, ScriptRecovery = ScriptDiscovery.Staged(staged, scan.Files, token) };
    }

    private static void CheckSourceHint(string staged, string relative, Hint hint)
    {
        ExternalAssetEvidence.Validate(staged, relative, hint.ByteExact, hint.SourceOffset, hint.SourceLength, hint.ImageEvidence, hint.TextRole);
        if (hint.SourcePackage == null && hint.SourceKind == null && hint.SourceOffset == null && hint.SourceLength == null) return;
        if (string.IsNullOrWhiteSpace(hint.SourcePackage) || hint.SourceKind is not ("member" or "derived"))
            throw new InvalidDataException(relative + "：sourcePackage 和 sourceKind（member / derived）必须成对提供。");
        _ = SafeFiles.Child(staged, hint.SourcePackage); // Validate syntax only. Do not open a game path.
        if ((hint.SourceOffset != null || hint.SourceLength != null) &&
            (hint.SourceOffset is not long start || hint.SourceLength is not long length ||
             start < 0 || length <= 0 || start > long.MaxValue - length))
            throw new InvalidDataException(relative + "：sourceOffset 和 sourceLength 必须成对提供且区段有效。");
    }

    private static bool IsExtractionReport(string path, Dictionary<string, string> inputs, CancellationToken token)
    {
        // A game can contain JSON with the same name. Require a matching staged output digest.
        // Never open the paths supplied by the report itself.
        using var stream = File.OpenRead(path);
        if (stream.Length > 16 * 1024 * 1024) return false;
        try
        {
            using var doc = JsonDocument.Parse(stream, new() { MaxDepth = 24, AllowDuplicateProperties = false });
            var report = doc.RootElement;
            if (report.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(Text(report, "source")) ||
                Text(report, "sourceSha256") is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) ||
                !report.TryGetProperty("sourceBytes", out var bytes) || bytes.ValueKind != JsonValueKind.Number ||
                !bytes.TryGetInt64(out long size) || size <= 0 ||
                !report.TryGetProperty("summary", out var summary) || summary.ValueKind != JsonValueKind.Object) return false;
            foreach (string key in new[] { "images", "audio" })
            {
                if (!report.TryGetProperty(key, out var rows) || rows.ValueKind != JsonValueKind.Array) continue;
                foreach (var row in rows.EnumerateArray())
                {
                    token.ThrowIfCancellationRequested();
                    if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("offset", out _) ||
                        Text(row, "file") is not { } relative || Text(row, "fileSha256") is not { Length: 64 } digest ||
                        !inputs.TryGetValue(relative.Replace('\\', '/'), out var source) || Names.Equals(path, source)) continue;
                    using var sample = File.OpenRead(AgentPaths.Input(source, directory: false));
                    if (sample.Length > 64 * 1024 * 1024) continue;
                    return Names.Equals(SafeFiles.HashStream(sample, token), digest);
                }
            }
        }
        catch (JsonException) { return false; }
        return false;

        static string? Text(JsonElement item, string key) =>
            item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
