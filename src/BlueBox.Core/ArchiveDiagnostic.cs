using System.Text.Json;

namespace BlueBox.Core;

// Counts describe the observed step. A retained file has not necessarily been decoded or viewed.
public sealed record ArchiveDiagnostic(string Stage, string Reason, long Count, string? Extension = null,
    long? RetainedOriginals = null, long? DerivedOutputs = null)
{
    internal const int Limit = 8;
    private static readonly HashSet<string> Extensions = new((
        ".pimg .psb .dpak .psbz .psp .pbd .png .jpg .jpeg .webp .bmp .gif .tlg .dds .tga .ogg .wav .opus " +
        ".mp3 .flac .m4a .wma .mid .mp4 .mpg .mpeg .wmv .avi .webm .ogv .mkv .m4v .ks .tjs .txt .csv " +
        ".json .xml .scn .s .scr .mes .rpy .rpyc .lua .bin .dat .xp3 .arc .pak").Split(' '), StringComparer.Ordinal);
    internal static string SafeExtension(string value) => Extensions.Contains(value.ToLowerInvariant()) ? value.ToLowerInvariant() : "other";
    public static bool KnownProfile(string? value) => value is "profile-unverified" or "profile-verified" or "payloads-verified";

    internal static string Classify(string stage, string message) => stage switch
    {
        "psb-wrapper" => "wrapper-unreadable",
        "psb-index" when message == "PSB 版本待支持。" => "unsupported-version",
        "psb-index" when message == "PSB 已登记的表参数均未通过索引校验。" => "index-validation-failed",
        "psb-index" => "index-unreadable",
        "psb-layer" => "layer-decode-failed",
        "psb-viewer" => "viewer-generation-failed",
        "directory-member" => "member-unavailable",
        "archive-read" => "archive-read-failed",
        _ when message is "Adler32 不符，文件可能损坏或需要专用过滤器" or "XP3 载荷未通过已命中配置的 Adler32 或媒体校验" => "payload-validation-failed",
        _ => "reader-rejected"
    };

    internal static bool Allowed(string? stage, string? reason) => (stage, reason) switch
    {
        ("psb-index","unsupported-version" or "index-validation-failed" or "index-unreadable") => true,
        ("psb-wrapper","wrapper-unreadable") or ("psb-layer","layer-decode-failed") or ("psb-viewer","viewer-generation-failed") => true,
        ("entry-payload","payload-validation-failed" or "reader-rejected") or ("directory-member","member-unavailable") => true,
        ("archive-read","archive-read-failed") or ("entry-output","no-entry-produced") or ("xp3-profile","profile-unverified") => true,
        ("entry-report","reason-unrecorded") or ("summary","additional-observations") => true,
        _ => false
    };

    internal static ArchiveDiagnostic[]? Measure(IReadOnlyList<PackageEntryRejection>? failures,
        IEnumerable<AssetRecord> raw, IEnumerable<AssetRecord> assets, IReadOnlySet<string>? verified, bool archiveError)
    {
        if (failures is not { Count: > 0 } && !archiveError) return null;
        var result = new List<ArchiveDiagnostic>();
        if (archiveError) result.Add(new("archive-read", "archive-read-failed", 1));
        // Match the emitted parent name within this package and this run, independent of source-wide totals.
        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var derived = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (verified != null && failures?.Any(f => f.Parent != null) == true)
        {
            foreach (var asset in raw) retained.Add(asset.Name.Replace('\\','/'));
            foreach (var asset in assets)
                if (asset.ParentResource is string parent && verified.Contains(asset.Id))
                {
                    string key = parent.Replace('\\','/');
                    derived[key] = derived.GetValueOrDefault(key) + 1;
                }
        }
        foreach (var group in (failures ?? []).GroupBy(f =>
            (f.Stage, f.Reason, Ext: SafeExtension(Path.GetExtension(f.Parent ?? f.Name))))
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Stage, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Reason, StringComparer.Ordinal).ThenBy(g => g.Key.Ext, StringComparer.Ordinal))
        {
            var parents = group.Where(f => f.Parent != null).Select(f => f.Parent!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            bool measured = parents.Length > 0 && verified != null;
            result.Add(new(group.Key.Stage, group.Key.Reason, group.LongCount(), group.Key.Ext,
                measured ? parents.LongCount(retained.Contains) : null, measured ? parents.Sum(p => derived.GetValueOrDefault(p)) : null));
        }
        return Bound(result);
    }

    public static ArchiveDiagnostic[] ForRow(PackageCoverage row) => Describe(row.Diagnostics, row.Attempted,
        row.DirectoryReadable, row.Exported, row.Unexported, row.ExistingNotVerified, row.RejectedEntries,
        row.RejectedSample?.ByExtension ?? row.RejectedByExtension, row.Xp3Protection?.Status, row.Xp3Protection?.ProtectedEntries ?? 0,
        row.Xp3Protection?.UnverifiedByExtension);

    internal static ArchiveDiagnostic[] Describe(ArchiveDiagnostic[]? measured, bool attempted, bool readable, long exported,
        long unexported, long existing, long rejected, IReadOnlyDictionary<string,int>? byExtension, string? status, long protectedEntries, IReadOnlyDictionary<string,int>? unverifiedTypes)
    {
        var details = new List<ArchiveDiagnostic>();
        if (status == "profile-unverified" && attempted && protectedEntries > 0)
        {
            var types = (unverifiedTypes ?? new Dictionary<string,int>()).Where(p => p.Value > 0)
                .GroupBy(p => SafeExtension(p.Key)).Select(g => (Ext: g.Key, Count: g.Sum(p => (long)p.Value)))
                .OrderByDescending(x => x.Count).ThenBy(x => x.Ext, StringComparer.Ordinal).ToArray();
            if (types.Length == 0 || types.Sum(x => x.Count) > protectedEntries)
                details.Add(new("xp3-profile", "profile-unverified", protectedEntries));
            else
                foreach (var type in types) details.Add(new("xp3-profile", "profile-unverified", type.Count, type.Ext));
        }
        details.AddRange((measured ?? []).Where(d => d != null && d.IsValid()));
        if (rejected > 0 && !(measured?.Any(d => d is { Stage: not "archive-read" } && d.IsValid()) ?? false))
        {
            long remaining = rejected;
            foreach (var group in (byExtension ?? new Dictionary<string,int>()).Where(x => x.Value > 0)
                .GroupBy(x => SafeExtension(x.Key)).Select(g => (Ext: g.Key, Count: g.Sum(p => (long)p.Value)))
                .OrderByDescending(g => g.Count).ThenBy(g => g.Ext, StringComparer.Ordinal))
            {
                long n = Math.Min(remaining, group.Count);
                if (n == 0) break;
                details.Add(new("entry-report", "reason-unrecorded", n, group.Ext));
                remaining -= n;
            }
            if (remaining > 0) details.Add(new("entry-report", "reason-unrecorded", remaining));
        }
        if (details.Count == 0 && attempted && readable && exported == 0 && unexported > 0 && existing == 0)
            details.Add(new("entry-output", "no-entry-produced", unexported));
        return Bound(details);
    }

    private static ArchiveDiagnostic[] Bound(List<ArchiveDiagnostic> items)
    {
        if (items.Count <= Limit) return items.ToArray();
        long overflow = 0;
        foreach (var item in items.Skip(Limit - 1)) overflow += Math.Min(item.Count, long.MaxValue - overflow);
        return [.. items.Take(Limit - 1), new("summary", "additional-observations", overflow)];
    }

    internal static ArchiveDiagnostic? FromJson(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        string? Text(string key) => item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        long? Number(string key) => item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long n) ? n : null;
        string? stage = Text("stage"), reason = Text("reason"), ext = Text("extension");
        long? raw = Number("retainedOriginals"), derived = Number("derivedOutputs");
        if (stage == null || reason == null || Number("count") is not long count ||
            (item.TryGetProperty("extension", out var e) && e.ValueKind != JsonValueKind.Null && ext == null) ||
            (item.TryGetProperty("retainedOriginals", out var r) && r.ValueKind != JsonValueKind.Null && raw == null) ||
            (item.TryGetProperty("derivedOutputs", out var d) && d.ValueKind != JsonValueKind.Null && derived == null)) return null;
        var detail = new ArchiveDiagnostic(stage, reason, count, ext, raw, derived);
        return detail.IsValid() ? detail : null;
    }

    internal bool IsValid() => Allowed(Stage, Reason) && Count > 0 &&
        (Extension == null || Extension == "other" || Extensions.Contains(Extension)) &&
        (RetainedOriginals, DerivedOutputs) switch
        {
            (null,null) => true,
            (>= 0, >= 0) => Stage.StartsWith("psb-", StringComparison.Ordinal) && RetainedOriginals <= Count,
            _ => false
        };
}
