using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

public sealed record AgentWorkspaceBrief(string Summary, string Text)
{
    public static string McpConfiguration(string portableRoot) => JsonSerializer.Serialize(new
    {
        mcpServers = new
        {
            bluebox = new { command = Path.GetFullPath("bluebox-cli.exe", portableRoot), args = new[] { "--mcp" } }
        }
    }, DataJson.Options);

    public static string SourceDescription(ProjectDocument document)
    {
        var origin = document.CoExtraction;
        string source = origin?.Origin == "ingest" ? "AI 共解入库" : document.Imported ? "导入项目（只读）" : "原生项目";
        return origin?.Patches?.Count is > 0 and var count ? $"{source} · 已应用 {count} 个 AI 补丁" : source;
    }

    public static AgentWorkspaceBrief FromDiagnosis(string portableRoot, string projectRoot, AgentResult diagnosis)
    {
        var data = JsonSerializer.SerializeToElement(diagnosis.Data, DataJson.LineOptions);
        var packages = data.GetProperty("packages");
        var dialogue = data.GetProperty("dialogue");
        long Number(JsonElement item, string key) => item.GetProperty(key).GetInt64();
        string summary = $"未读封包 {Number(packages, "unreadablePackages"):N0} 个 · " +
            $"未导出条目 {Number(packages, "unexportedEntries"):N0} 个 · " +
            $"待分类资源 {Number(data.GetProperty("classification"), "pendingAssets"):N0} 个\n" +
            $"文案 {Number(dialogue, "lines"):N0} 条 · 具名 {Number(dialogue, "namedLines"):N0} 条 · " +
            $"说话人 {Number(dialogue, "distinctSpeakers"):N0} 位 · 已关联语音 {Number(dialogue, "voiceLinks"):N0} 条";
        var brief = new StringBuilder().AppendLine("蓝匣项目缺口简报").AppendLine(projectRoot)
            .AppendLine(summary).AppendLine().AppendLine("recommendedActions");
        var actions = data.GetProperty("recommendedActions");
        foreach (var action in actions.EnumerateArray())
            brief.AppendLine($"• {action.GetProperty("id").GetString()}（{Number(action, "count"):N0}） {action.GetProperty("description").GetString()}");
        if (actions.GetArrayLength() == 0) brief.AppendLine("本次诊断未列出待核项。");
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        brief.AppendLine().AppendLine($"PowerShell：& {Quote(Path.GetFullPath("bluebox-cli.exe", portableRoot))} diagnose {Quote(projectRoot)}")
            .Append("MCP：bluebox_diagnose ").Append(JsonSerializer.Serialize(new { project = projectRoot }, DataJson.LineOptions));
        return new(summary + $"\n建议核对 {actions.GetArrayLength()} 项", brief.ToString());
    }

    public static AgentWorkspaceBrief FromScan(string portableRoot, ScanResult scan, GameCandidate? candidate, string? plannedOutput = null)
    {
        ArgumentNullException.ThrowIfNull(scan);
        string targetRoot = !string.IsNullOrWhiteSpace(candidate?.Root) ? candidate!.Root : scan.SelectedFolder;
        string trimmed = Path.TrimEndingDirectorySeparator(targetRoot);
        string title = !string.IsNullOrWhiteSpace(candidate?.Title) ? candidate!.Title
            : Path.GetFileName(trimmed) is { Length: > 0 } name ? name : targetRoot;
        string engineLabel = candidate != null
            ? (string.IsNullOrWhiteSpace(candidate.Engine) ? "未知引擎" : candidate.Engine)
            : scan.FolderKind == "installer" ? "安装包目录（未找到已安装资源）" : "未识别到内置提取入口";
        string statusLine = candidate == null
            ? engineLabel
            : candidate.CanExtract ? $"{engineLabel}（支持内置提取，可进一步排查缺口）"
            : candidate.CanTrial ? $"{engineLabel}（未确认入口，适合 AI 共解分析）"
            : candidate.CanStart ? $"{engineLabel}（仅部分可读来源，适合 AI 共解）"
            : $"{engineLabel}（暂不支持内置提取，适合 AI 共解）";

        string protection = candidate != null ? PackageCoverage.ProtectionSummary(candidate.PackageCoverage) : "";
        int unreadablePackages = candidate?.PackageCoverage.Count(p => !p.Temporary && !p.DirectoryReadable) ?? 0;
        int mainPackages = candidate?.PackageCoverage.Count(p => !p.Temporary) ?? 0;
        var topExts = scan.ExtensionCounts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .Select(pair => $"{(string.IsNullOrEmpty(pair.Key) ? "(无扩展名)" : pair.Key)}({pair.Value:N0})")
            .ToArray();

        var summaryLines = new List<string>
        {
            $"源目录：{targetRoot}",
            $"扫描清点：{scan.FilesVisited:N0} 个文件 · 检查文件头 {scan.HeadersChecked:N0} 次 · 候选入口 {scan.Candidates.Count:N0} 组" +
                (mainPackages > 0 ? $" · 封包 {mainPackages:N0} 个（未读 {unreadablePackages:N0} 个）" : "")
        };
        if (topExts.Length > 0) summaryLines.Add("主要扩展名：" + string.Join("、", topExts));
        if (protection.Length > 0) summaryLines.Add(protection);
        string hint = candidate?.Warnings.FirstOrDefault() is { Length: > 0 } warning ? warning : scan.Guidance;
        if (!string.IsNullOrWhiteSpace(hint)) summaryLines.Add("提示：" + hint);
        string summary = string.Join("\n", summaryLines);

        var brief = new StringBuilder()
            .AppendLine("蓝匣待共解作品简报（提取界面当前读取）")
            .AppendLine($"作品：{title}")
            .AppendLine($"源目录：{targetRoot}")
            .AppendLine($"识别状态：{statusLine}");
        if (!string.IsNullOrWhiteSpace(plannedOutput))
            brief.AppendLine($"建议输出目录：{plannedOutput}");
        brief.AppendLine(summary);
        if (candidate is { Evidence.Count: > 0 })
        {
            brief.AppendLine().AppendLine("识别依据：");
            foreach (var item in candidate.Evidence.Take(12))
                brief.AppendLine($"• {item.Path}：{item.Description}");
        }
        if (candidate is { PackageCoverage.Count: > 0 })
        {
            brief.AppendLine().AppendLine("封包检查：");
            foreach (var pkg in candidate.PackageCoverage.Where(p => !p.Temporary).Take(16))
                brief.AppendLine($"• {pkg.Source} · {pkg.Format} · {(pkg.DirectoryReadable ? $"目录可读 {pkg.DirectoryEntries:N0} 项" : "目录未读")}");
        }
        if (candidate is { Warnings.Count: > 0 })
        {
            brief.AppendLine().AppendLine("待核项：");
            foreach (var note in candidate.Warnings.Take(10))
                brief.AppendLine("• " + note);
        }
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        string cli = Path.GetFullPath("bluebox-cli.exe", portableRoot);
        brief.AppendLine()
            .AppendLine($"PowerShell：& {Quote(cli)} inspect {Quote(targetRoot)}")
            .AppendLine($"PowerShell：& {Quote(cli)} scan {Quote(targetRoot)}")
            .Append("MCP：bluebox_inspect ").AppendLine(JsonSerializer.Serialize(new { path = targetRoot }, DataJson.LineOptions))
            .Append("MCP：bluebox_scan ").AppendLine(JsonSerializer.Serialize(new { gameDir = targetRoot }, DataJson.LineOptions))
            .Append("MCP：bluebox_ingest ").Append(JsonSerializer.Serialize(new
            {
                stagedDir = "<外部暂存目录>",
                output = string.IsNullOrWhiteSpace(plannedOutput) ? "<新项目输出目录>" : plannedOutput,
                title,
                sourceRoot = targetRoot,
                register = true
            }, DataJson.LineOptions));
        return new(summary, brief.ToString());
    }
}
