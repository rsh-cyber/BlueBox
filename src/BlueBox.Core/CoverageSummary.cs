namespace BlueBox.Core;

public sealed record CoverageSummary(int Primary, int Unknown, int Auxiliary, int Temporary, int PrimaryGaps,
    int UnreadablePrimary, int RecognizedArchives, int ZeroExports)
{
    public int Peripheral { get; init; }
    public int ReadablePeripheral { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IncludesProgramSources { get; init; }
    private string PrimaryLabel => IncludesProgramSources ? "主体来源" : "主体封包";
    public string Description => $"已识别{PrimaryLabel} {Primary:N0} 个（目录已读 {RecognizedArchives:N0}，未读 {UnreadablePrimary:N0}），" +
        $"用途待核 {Unknown:N0} 个，已确认辅助文件 {Auxiliary:N0} 个" +
        (Peripheral > 0 ? $"，外围来源 {Peripheral:N0} 个（已读 {ReadablePeripheral:N0}）" : "");
    [System.Text.Json.Serialization.JsonIgnore]
    public string? NeedsSourceReview => (Primary, RecognizedArchives, Unknown, Peripheral) switch
    {
        (0, _, > 0, > 0) => $"主体封包待核，已读外围来源 {ReadablePeripheral:N0} 个",
        (0, _, > 0, _) => "主体封包待核",
        (0, _, 0, > 0) => "仅识别到外围来源",
        (> 0, 0, _, _) => $"已识别 {Primary:N0} 个{PrimaryLabel}，目录均未读通",
        _ => null
    };
    public static CoverageSummary From(ProjectDocument document) => From(document.PackageCoverage, document.AuxiliarySources.Count);

    public static CoverageSummary From(IEnumerable<PackageCoverage> rows, int auxiliary)
    {
        bool includesProgramSources = false;
        int peripheral = 0, readablePeripheral = 0;
        int primary = 0, unknown = 0, temporary = 0, gaps = 0, unreadable = 0, zero = 0;
        foreach (var row in rows)
        {
            if (row.Temporary) { temporary++; continue; }
            if (row.SourceRole == "peripheral")
            {
                peripheral++;
                if (row.DirectoryReadable) readablePeripheral++;
                continue;
            }
            if (row.SourceRole == "unknown") { unknown++; continue; }
            primary++;
            includesProgramSources |= row.IsProgramSource;
            if (row.Incomplete) gaps++;
            if (!row.DirectoryReadable) unreadable++;
            if (row.DiagnosticCode == "zero-export") zero++;
        }
        return new(primary, unknown, auxiliary, temporary, gaps, unreadable, primary - unreadable, zero)
            { Peripheral = peripheral, ReadablePeripheral = readablePeripheral, IncludesProgramSources = includesProgramSources };
    }

    public static bool HasOutput(ProjectSession project) => project.Lines.Count > 0 ||
        (project.Document.HasVerifiedOutput ?? project.Assets.Any(a =>
            project.Document.Engine != "Kirikiri / XP3" || !PackageCoverage.IsBootstrap(a.Name)));

    public (string Outcome, string? Reason, int ExitCode) Classify(bool usable, bool otherIssues)
    {
        if (!usable) return ("no-result", "no-usable-output", 1);
        if (PrimaryGaps > 0) return ("partial", "primary-incomplete", 2);
        if (Unknown > 0) return ("partial", "unclassified-source", 2);
        return otherIssues ? ("partial", "review-required", 2) : ("completed", null, 0);
    }

    public static string NoEntryReason(ScanResult scan, bool scoped)
    {
        if (scoped) return "excluded-by-scope";
        if (scan.Truncated || scan.DepthLimited || scan.ProbeLimited || scan.SkippedDirectories > 0 || scan.AccessFailures > 0)
            return "scan-incomplete";
        if (scan.FilesVisited == 0) return "empty-source";
        var reasons = ExtractionGap.Collect(scan.Candidates.SelectMany(c => c.PackageCoverage), scan: true)
            .Where(g => g.Role == "primary").Select(g => g.Reasons[0]).Distinct().Take(2).ToArray();
        return reasons switch
        {
            ["unsupported-version"] => "unsupported-version",
            ["directory-locked"] => "directory-locked",
            ["name-index"] => "name-index",
            [] => "no-recognized-entry",
            _ => "directory-unavailable"
        };
    }

    public static string NoEntryMessage(string reason) => reason switch
    {
        "excluded-by-scope" => "排除清单提取需要由清点结果约束的 YU-RIS 入口。",
        "empty-source" => "所选目录没有可扫描的文件。",
        "scan-incomplete" => "扫描未完成，请核对访问权限和扫描范围。",
        "unsupported-version" => "已识别封包，当前读取器尚不支持此版本。",
        "directory-locked" => "已识别封包，受保护的目录未能读取。",
        "name-index" => "名称索引未通过校验，成员提取未开始。",
        "directory-unavailable" => "已识别封包，但无法取得可提取目录，详见逐包缺口。",
        _ => "所选来源尚无可提取入口。"
    };

    public static string Detail(PackageCoverage row)
    {
        if (row.SourceRole == "unknown")
            return $"{row.Source} · 用途待核 · {row.FileSize?.ToString() ?? "未知"} 字节 · 文件头 {row.HeaderHex ?? "未知"}" +
                $" · PE {row.IsPe switch { true => "是", false => "否", null => "未知" }}" +
                (row.LooksLikeText == true ? " · 疑似文本" : "");
        string result = row.Attempted ? $" · 已导出 {row.Exported:N0}，拒绝 {row.RejectedEntries:N0}" : "";
        if (!row.Attempted && row.NeedsXp3CoExtraction)
            result += $" · 占位 {row.PlaceholderEntries:N0}，拒收 {row.RejectedEntries:N0} · {PackageCoverage.ProtectedXp3Hint}";
        if (row.Xp3Protection is { } xp)
        {
            result += $" · 启动项 {Math.Max(0,row.DirectoryEntries-row.ContentEntries):N0} · 内容导出 {row.ExportedContent:N0}" +
                $" · {xp.Status} · 配置 {xp.VerifiedProfile ?? "待核"} · 扫描抽验匹配 {xp.MatchingSamples}/{xp.VoteSamples}";
            if (xp.Status == "profile-unverified") result += " · 需核对发行版或文件完整性";
            if (xp.UnverifiedByExtension is { Count: > 0 } extensions)
                result += " · 未验证 " + string.Join("、", extensions.Take(8).Select(p => $"{p.Key} {p.Value}"));
            if (xp.UnverifiedSample is { Length: > 0 } names)
                result += " · " + string.Join("、", names.Take(20));
        }
        return $"{row.Source} · {row.Format} · 目录 {row.DirectoryEntries:N0} 项{result} {row.Warning}".TrimEnd();
    }
}
