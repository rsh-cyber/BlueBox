namespace BlueBox.Core;

internal static class IntakeDiagnostics
{
    // Binary mappings deliberately stay provisional. They do not by themselves invalidate ordinary dialogue.
    internal static bool WitnessFailed(ScriptAcceptance? a) => a is { OrdinaryState: "needs-review" }
        or { HostScripts.Conflicts: > 0 }
        or { BinaryMappings.State: "conflict" } or { BinaryMappings: not null, UncheckedDialogueScripts: > 0 };

    internal static List<IntakeIssue> Summarize(DialogueReview review, IReadOnlyList<AssetRecord> assets,
        ScriptAcceptance? acceptance, int rejected)
    {
        var issues = review.Issues.ToList();
        if (rejected > review.Rejected)
            issues.Add(new("source-rejected", "sourceScript", "源脚本内容、行号或来源核验失败，详见入库诊断。",
                rejected - review.Rejected));
        if (acceptance?.BinaryMappings is { State: "mapped" } && !WitnessFailed(acceptance))
            issues.Add(new("script-coverage", "scriptMaps", "编译映射已核对，剧本语义与整作覆盖仍待核。", 1, "warning"));
        else if (acceptance?.State == "needs-review")
            issues.Add(new("script-review", "scriptAcceptance", "剧本覆盖范围或对应关系仍待复核。", 1, "warning"));
        int unsupported = 0, failed = 0;
        foreach (var asset in assets)
        {
            if (asset.Error == ExternalMediaProbe.UnsupportedFormat) unsupported++;
            else if (asset.Error.Length > 0) failed++;
        }
        if (unsupported > 0) issues.Add(new("unknown-format", "assets", "原件已保留，格式未匹配。", unsupported, "warning"));
        if (failed > 0) issues.Add(new("asset-check-failed", "assets", "资产内容未通过核验。", failed, "warning"));
        foreach (var group in IntakeFormatSummary.Group(assets, deferred: true))
            issues.Add(new("conversion-deferred", "assets", $"{group.Package} · {group.Format} · {group.Description}", group.Count, "warning"));
        foreach (var group in IntakeFormatSummary.Group(assets, deferred: false))
            issues.Add(new("structure-only", "assets", $"{group.Package} · {group.Description}", group.Count, "warning"));
        return issues;
    }

    internal static AgentResult Blocked(DialogueReview review, string state, string reason, DialogueDeclined? decline = null)
    {
        var issues = decline == null ? review.Issues.ToList() : Summarize(review, [], decline.Acceptance, decline.Rejected);
        if (state == "review-changed") issues.Insert(0, new("review-changed", "reviewId", reason));
        return new(new
        {
            state, published = false, registration = (string?)null,
            dialogueReview = review, imported = 0, rejected = decline?.Rejected ?? review.Rejected,
            stagedLines = decline?.Imported, scriptAcceptance = decline?.Acceptance
        }, 2, [reason, .. issues.Select(i => $"{i.Field} · {i.Count} 条 · {i.Message}").Where(x => !x.EndsWith(reason, StringComparison.Ordinal))])
            { Issues = issues };
    }
}
