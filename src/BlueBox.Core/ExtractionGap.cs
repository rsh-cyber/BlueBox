namespace BlueBox.Core;

/// <summary>Observations can overlap. Never sum rejected, missing, unverified or child counts.</summary>
public sealed record ExtractionGap(string Source, string Role, string Format, string? ReaderKey, string Stage,
    string State, string[] Reasons, long? Total, long? Exported, long? Unexported, int? Rejected, long? ExistingNotVerified,
    ArchiveDiagnostic[] Details, string NextAction)
{
    public Xp3MediaReview? MediaReview { get; init; }

    public string Description => $"{Source} · {Label(Reasons[0])}" +
        (State == "not-attempted" ? " · 成员提取未开始" : "") +
        (Unexported is > 0 ? $" · 未导出 {Unexported:N0}" : "") +
        (Rejected is > 0 ? $" · 拒绝记录 {Rejected:N0}" : "") +
        (Details.Any(d => d.RetainedOriginals != null) ? " · " + string.Join("、", Details.Where(d => d.RetainedOriginals != null)
            .Select(d => $"{d.Extension} 保留原件 {d.RetainedOriginals:N0}，派生 {d.DerivedOutputs?.ToString("N0") ?? "待核"}")) : "") +
        $" · {NextAction}" +
        (MediaReview is {} review ? $" · 独立媒体核查 {review.Recorded}/{review.Count} · {review.Report}" : "");

    public static ExtractionGap[] Collect(IEnumerable<PackageCoverage> rows, bool scan = false) =>
        rows.Where(r => !r.Temporary).Select(r => Describe(r, scan)).OfType<ExtractionGap>()
            .OrderBy(g => IssueProposalRouting.PackagePriority(g.Stage == "name-index" ? g.Stage : g.Reasons[0], g.Role))
            .ThenBy(g => g.Source, StringComparer.OrdinalIgnoreCase).ToArray();

    private static ExtractionGap? Describe(PackageCoverage row, bool scan)
    {
        bool attempted = !scan && row.Attempted;
        bool index = IssueProposalRouting.NameIndexFailure(row);
        int rejected = Math.Max(row.ObservedRejectedEntries, row.RejectedEntries);
        bool profile = row.Xp3Protection?.Status == "profile-unverified";
        bool unknown = row.SourceRole == "unknown";
        var details = attempted ? ArchiveDiagnostic.ForRow(row) : [];
        var reasons = new List<string>();
        string warning = row.Warning ?? "";
        if (index) reasons.Add("name-index");
        if (warning.Contains("不支持 Godot PCK v", StringComparison.Ordinal)) reasons.Add("unsupported-version");
        if (warning.Contains("Godot PCK", StringComparison.Ordinal) && warning.Contains("加密目录", StringComparison.Ordinal))
            reasons.Add("directory-locked");
        if (unknown) reasons.Add("unclassified-source");
        else if (!row.DirectoryReadable) reasons.Add("directory-unreadable");
        if (!attempted && rejected > 0) reasons.Add("directory-blocked");
        if (row.DirectoryIsPartial) reasons.Add("directory-partial");
        if (profile) reasons.Add("profile-unverified");
        if (attempted && row.DiagnosticCode == "zero-export") reasons.Add("zero-export");
        reasons.AddRange(details.Select(d => d.Reason));
        if (attempted && row.ExistingNotVerified > 0) reasons.Add("not-verified");
        if (attempted && row.Unexported > row.ExistingNotVerified) reasons.Add("missing-output");
        if (!scan && !attempted && row.DirectoryReadable && row.Unexported > 0) reasons.Add("not-attempted");
        if (reasons.Count == 0) return null;
        bool knownTotal = row.DirectoryReadable && !row.DirectoryIsPartial && !unknown &&
            (row.DirectoryEntries > 0 || rejected == 0 && !index);
        string stage = index ? "name-index" : unknown ? "identify" :
            !row.DirectoryReadable || row.DirectoryIsPartial || !attempted && rejected > 0 ? "directory" :
            details.FirstOrDefault()?.Stage ?? (profile ? "xp3-profile" : attempted ? "entry-output" : "scan");
        string state = !attempted ? "not-attempted" : row.Exported == 0 ? "no-output" :
            row.Unexported > 0 ? "partial" : "review";
        return new(row.Source, row.SourceRole, row.Format, row.ReaderKey, stage, state, reasons.Distinct().ToArray(),
            knownTotal ? row.DirectoryEntries : null, attempted ? row.Exported : null,
            attempted && knownTotal ? row.Unexported : null, attempted || rejected > 0 ? rejected : null,
            attempted ? row.ExistingNotVerified : null, details, Next(reasons[0])) { MediaReview = row.MediaReview };
    }

    private static string Label(string reason) => reason switch
    {
        "unsupported-version" => "当前不支持此版本", "directory-locked" => "目录受保护",
        "unclassified-source" => "来源用途待核", "zero-export" => "未导出任何成员",
        "not-attempted" => "未执行提取", "not-verified" => "已有文件未核验",
        "payload-validation-failed" => "成员内容校验失败", "reason-unrecorded" => "旧记录缺少具体原因",
        "layer-decode-failed" => "图层解码未通过", "index-validation-failed" => "资源索引校验失败",
        "reader-rejected" => "读取器拒绝成员", "archive-read-failed" => "读取封包时中断",
        _ => IssueProposalRouting.SelectionLabel(reason)
    };

    private static string Next(string reason) => reason switch
    {
        "unclassified-source" => "先核实用途与官方库命中情况",
        "unsupported-version" or "directory-locked" => "核对发行版、封包版本及目录状态",
        "not-verified" => "对照原始文件和现有项目，保留手工修改",
        "name-index" or "profile-unverified" or "directory-blocked" => "核对发行版、配置适用性与原包完整性，反馈时选中此包",
        "payload-validation-failed" => "核查成员校验、文件签名和解码结果",
        "layer-decode-failed" or "index-validation-failed" => "对照原件与派生图层，反馈发生错误的资源类型",
        "not-attempted" => "复核入口与本次提取范围",
        _ => "复核包目录、来源版本及读取器诊断，原因不明时提交该包反馈"
    };
}
