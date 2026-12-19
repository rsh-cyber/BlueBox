namespace BlueBox.Core;

/// <summary>Disjoint text categories. The legacy story count includes choices and must not certify a message body.</summary>
public sealed record DialogueLineCounts(int BodyLines, int ChoiceLines, int OtherTextLines, int PatchOnlyLines,
    int UnclassifiedLines, int BodyVoiceLinks)
{
    internal static bool IsBody(DialogueLine row) => !row.PatchOnly && row.Kind is "dialogue" or "narration" or "script-text" &&
        !string.IsNullOrWhiteSpace(row.Original);

    public static DialogueLineCounts From(IEnumerable<DialogueLine> lines, CancellationToken token = default)
    {
        int body = 0, choices = 0, other = 0, patch = 0, unknown = 0, voiced = 0;
        foreach (var row in lines)
        {
            token.ThrowIfCancellationRequested();
            if (row.PatchOnly) patch++;
            else if (IsBody(row))
            {
                body++;
                if (row.VoicePaths.Count > 0) voiced++;
            }
            else if (row.Kind == "choice") choices++;
            else if (!row.IsStoryText) other++;
            else unknown++;
        }
        return new(body, choices, other, patch, unknown, voiced);
    }

    public string Describe() => $"正文 {BodyLines:N0} 条 · 选项 {ChoiceLines:N0} 条 · 其他文本 {OtherTextLines:N0} 条 · " +
        $"仅补丁 {PatchOnlyLines:N0} 条 · 未分类 {UnclassifiedLines:N0} 条 · 正文已关联语音 {BodyVoiceLinks:N0} 条（未验证播放）";
}

internal sealed record DialogueEvidence(int ScriptAssets, long UnexportedCandidates, int BinaryCandidates,
    int IncompleteSources, int? FailedScripts, int? ParsedScripts, int? UncheckedScripts, bool? CheckTruncated,
    string? DialogueUnavailableReason, string? NextAction)
{
    // A package name alone, in particular patch.xp3, cannot establish that a scenario exists.
    private static bool ScenarioSuffix(string ext) => ext.ToLowerInvariant() is
        ".ks" or ".lsb" or ".bso" or ".ybn" or ".rpy" or ".rpyc" or ".scn" or ".cst" or ".hcb" or ".rlbc";

    internal static DialogueEvidence From(ProjectSession project, TextParsingReport? report, DialogueLineCounts counts,
        ScriptRecoveryReport? recovery = null, ScriptAcceptance? audit = null)
    {
        int scriptAssets = 0, binary = 0;
        foreach (var asset in project.Assets)
        {
            if (asset.ExternalReview?.IsMetadata == true) continue;
            if (asset.Kind == "script") scriptAssets++;
            if (asset.ExternalMediaFormat == "script-binary" ||
                asset.Kind == "script" && Path.GetExtension(asset.Name).ToLowerInvariant() is ".lsb" or ".bso" or ".ybn" or ".rpyc" or ".rlbc")
                binary++;
        }
        int scripts = Math.Max(report?.ScriptFiles ?? 0, scriptAssets);
        var packages = project.Document.PackageCoverage.Where(row => row.SourceRole is "primary" or "unknown").ToArray();
        long unexported = packages.Where(row => row.Unexported > 0 && row.UnexportedSample != null)
            .Sum(row => row.UnexportedSample!.ByExtension.Where(pair => ScenarioSuffix(pair.Key)).Sum(pair => (long)pair.Value));
        int incomplete = packages.Count(row => row.Incomplete);
        int? uncheckedScripts = report == null ? null : Math.Max(0, scripts - report.ParsedScripts - report.FailedScripts);
        int unresolved = recovery?.Unresolved ?? binary;
        (string? reason, string? action) = counts.BodyLines > 0 ? (null, null) :
            report?.State == "disabled" || project.Document.TextSupport == "disabled"
                ? ("disabled", "文案解析未启用。需要正文时启用解析并复查。") :
            report is { FailedScripts: > 0 } or { Errors.Count: > 0 }
                ? ("parse-failed", "脚本解析失败。核对文案解析报告和出错脚本。") :
            unexported > 0 ? ("candidate-not-exported", "目录里有未导出的候选剧本，先检查对应包的提取缺口。") :
            recovery is { Truncated: true } or { Conflicts: > 0 } || audit is { State: "needs-review" } ||
                incomplete > 0 || counts.UnclassifiedLines > 0
                ? ("incomplete-check", "来源、正文类型或核对范围不完整。先检查缺口和未核脚本。") :
            unresolved > 0 && (recovery?.Unresolved > 0 || report == null || uncheckedScripts > 0)
                ? ("compiled-pending", "有编译态剧本候选，先核对原件和消息记录。") :
            scripts == 0 && report?.ScriptFiles == 0 && counts.ChoiceLines == 0 && counts.PatchOnlyLines == 0
                ? ("no-candidates", "现有项目未发现可解析的剧本候选。检查来源和导出范围。") :
            report is { ParsedScripts: > 0, Pending.Count: 0 } && uncheckedScripts == 0 &&
                counts.PatchOnlyLines == 0 && report.ParsedScripts == scripts
                ? ("no-dialogue", "已解析的脚本中未见正文。核对选项、界面文字及其他来源。") :
            ("incomplete-check", "正文尚未核实。核对脚本来源、解析报告和缺失的消息记录。");
        return new(scriptAssets, unexported, binary, incomplete, report?.FailedScripts, report?.ParsedScripts,
            uncheckedScripts, recovery?.Truncated, reason, action);
    }
}
