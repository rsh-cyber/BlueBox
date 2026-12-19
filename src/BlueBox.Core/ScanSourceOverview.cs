namespace BlueBox.Core;

public sealed record ScanSourceType(string Extension, int Count, long DirectoryEntries);

/// <summary>Final scan coverage for the selected entrance and any entrances extracted with it.</summary>
public sealed class ScanSourceOverview
{
    public IReadOnlyList<PackageCoverage> Rows { get; }
    public CoverageSummary Coverage { get; }
    public IReadOnlyList<ScanSourceType> Types { get; }
    public long DirectoryEntries { get; }
    public string Description { get; }
    public string? ProtectedXp3Review { get; }
    public string? NeedsSourceReview => ProtectedXp3Review ?? Coverage.NeedsSourceReview;

    public ScanSourceOverview(GameCandidate game)
    {
        var entries = new[] { game }.Concat(game.AdditionalEntrances).ToArray();
        Rows = entries.Length == 1 ? game.PackageCoverage : entries.SelectMany(e => e.PackageCoverage)
            .GroupBy(row => row.Source.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(row => row.DirectoryReadable)
                .ThenBy(row => row.SourceRole == "unknown").First()).ToArray();
        var paths = Rows.Select(row => row.Source.Replace('\\', '/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int auxiliary = entries.SelectMany(e => e.AuxiliarySources.Keys).Select(path => path.Replace('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count(path => !paths.Contains(path));
        Coverage = CoverageSummary.From(Rows, auxiliary);
        var counted = Rows.Where(row => !row.Temporary).ToArray();
        Types = counted.GroupBy(row => Path.GetExtension(row.Source).TrimStart('.').ToUpperInvariant())
            .Select(group => new ScanSourceType(group.Key.Length == 0 ? "无后缀" : group.Key, group.Count(), group.Sum(row => row.DirectoryEntries)))
            .OrderByDescending(type => type.Count).ThenBy(type => type.Extension, StringComparer.Ordinal).ToArray();
        DirectoryEntries = Types.Sum(type => type.DirectoryEntries);
        Description = Coverage.Description;
        int blocked = counted.Count(row => row.NeedsXp3CoExtraction);
        if (blocked > 0)
        {
            ProtectedXp3Review = $"{blocked:N0} 个受保护的 XP3 封包需走 AI 共解";
            Description += $"\n其中 {blocked:N0} 个 XP3 为{PackageCoverage.ProtectedXp3Hint}";
        }
        if (counted.Length > 0)
        {
            string types = string.Join("；", Types.Select(type => $"{type.Extension} {type.Count:N0} 个 / {type.DirectoryEntries:N0} 项"));
            Description += $"\n封包检查表共 {counted.Length:N0} 个来源（按文件后缀：{types}），共记录 {DirectoryEntries:N0} 个目录条目";
            long sampled = counted.Sum(row => (long)row.Sampled);
            if (sampled > 0)
            {
                long verified = counted.Sum(row => (long)row.Verified);
                // The ordinary probe can verify startup.tjs even when every protected member is blocked.
                if (blocked > 0)
                {
                    long payloads = counted.Where(row => row.Format.StartsWith("XP3", StringComparison.Ordinal))
                        .Sum(row => (long)row.VerifiedContent);
                    Description += $"，条目抽验通过 {verified:N0}/{sampled:N0} 项，其中 XP3 主体资源通过 {payloads:N0} 项";
                }
                else Description += $"，内容抽验通过 {verified:N0}/{sampled:N0} 项";
            }
        }
        if (Coverage.Temporary > 0) Description += $"，另列 {Coverage.Temporary:N0} 个临时文件";
    }
}
