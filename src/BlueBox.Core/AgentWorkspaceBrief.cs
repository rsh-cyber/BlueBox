using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

public sealed record AgentWorkspaceBrief(string Summary, string Text)
{
    public static string ProposalGuide => ProposalInstructions(BlindTestMode.IsActive);

    private static string ProposalInstructions(bool blind) => "按具体封包选择入口。官方识别器命中后读取、校验或导出异常，以及蓝匣自身的故障，使用「问题反馈」。" +
        "用 bluebox_issue_proposal_prepare 传入实际报告，按 data.guidance 分流，引用 data.evidence.facts 中的证据编号填写 data.template，" +
        "再将完整模板作为 draft 交给 bluebox_issue_proposal_submit。待审稿保存在本机，用户确认后进入发件箱，由用户手动发送。\n" +
        (blind ? "陌生引擎只查随包通用工具。验证后用 bluebox_local_engine_propose 提交本轮新方案到「本机引擎」供用户审核，不读取历史记录。\n" :
            "官方库未命中的陌生引擎，先查「本机引擎」。取得已验真的样本和项目后，用 bluebox_local_engine_propose 提交读取方案，供用户确认启用。\n") +
        "提交本机方案前用 local-engine preflight --recipe-kind 加实际执行类型获取模板，再附 --proposal 核对字段。ai-recipe 不能 dry-run，需独立复现。核对 sourceRoutes 和 completion。扫描受限先补扫。退出 2 为部分完成，ok 为真也要报告缺口。单文件 decode 可附脱敏诊断。\n" +
        "跨会话用 bluebox_issue_proposal_list 和 bluebox_issue_proposal_show 核对草稿。用 bluebox_issue_proposal_revise 提交最新 id、revision、draft。";

    private const string IntakeGuide = AgentToolGuidance.Capabilities + "\n" + AgentToolGuidance.DialogueKinds + "\n" +
        "先把可用的对白、旁白、选项和带语音对白各取一条做小样。小样通过后仍要检查正式清单。\n" +
        AgentToolGuidance.Preflight + AgentToolGuidance.StrictIngest + "\n" +
        AgentToolGuidance.Patch + "\n" + AgentToolGuidance.Review;
    private const string FollowUpGuide =
        AgentToolGuidance.Diagnostics + "\n" +
        "入库或整理后用 diagnose <项目> --summary 复查，保留 sourceCoverage、completion、scriptRecovery、scriptAcceptance、recommendedActions 和 toolHints，即使为空也保留。只有用户明确只需媒体时才加 --media-only。\n" +
        "疑似编译剧本分别核对原件、解析和可回查文字。分类完成、草稿有效或一条文案入库都不能证明整组已读。无专用工具先用 probe <原件或暂存目录> --mode script。\n" +
        "有可重复结构时，选信息较多的原件和对照，试读一个显示片段。授权内可在本轮工作目录写小型验证程序。记录原件哈希、位置和失败原因。单份为空换同组样本，跨文件复验后再扩大。\n" +
        "外部探索先限 1 MiB 或 15 秒。缺原件、证据冲突、无新进展、权限或预算不足时停止该分支，交代已试范围和缺口。分报原件、图片、音频、静态文字、剧情验收与语音关联，勿把菜单、清单或乱码计为剧情。\n" +
        "同轮写操作串行。登记外部执行用 --receipts <回执目录> workspace --record-external <JSON 文件路径>，不要内联 JSON。" +
        "脚本生成或修改入库清单时追加 --script-file <脚本> --manifest-file <最终清单>。核对 receiptChain.state。保留原始回执位置，自报不作独立验证。";

    public static string ToolGuide(string packageRoot, bool blind, bool project = false)
    {
        string task = project ? "补全已有项目" : "查找文件签名";
        string example = project ? "patch" : "probe";
        string exe = "'" + Path.GetFullPath("bluebox-cli.exe", packageRoot).Replace("'", "''") + "'" +
            (blind && BlindRoundPaths.Current?.RoundId is { } id ? $" --round {id} --receipts auto" : "");
        string scope = blind ? " --source official" : "";
        var request = new Dictionary<string, object> { ["query"] = task, ["limit"] = 3 };
        if (blind) request["source"] = "official";
        return "工具库 · 主体待核、零产物或诊断有缺口时，在自写脚本前先查工具。db query 只查格式。" +
            (blind ? "本轮只查随包官方通用工具，禁止历史资料和现成解法。" : "") +
            "\n宿主已挂载 MCP 时用 bluebox_tool_search " + JsonSerializer.Serialize(request, DataJson.LineOptions) +
            "，选中后用 bluebox_tool_get 读取详情。否则用 PowerShell 执行下列命令。\n" +
            $"& {exe} tool-library search{scope} --query '{task}' --limit 3\n" +
            $"核对 {example} 的前提，检索与详情不计作实际执行\n& {exe} tool-library get {example}\n" +
            "先核对来源、范围与 toolHints[].action，读取官方详情中的 data.executionGuide。ready 时按本轮命令执行，同范围同指纹证据复用回执。缺前提写明缺项，只为未覆盖部分自写脚本。\n" +
            IntakeGuide + "\n" + FollowUpGuide +
            (blind ? "" : "\n需要时用 bluebox_tool_manage 维护本机工具，保存不会执行或投稿。可用 bluebox_compatibility_search 核对发行版证据，外部资料只作线索。");
    }

    public static string McpConfiguration(string portableRoot) => JsonSerializer.Serialize(new
    {
        mcpServers = new
        {
            bluebox = new { command = Path.GetFullPath("bluebox-cli.exe", portableRoot),
                args = BlindRoundPaths.Current?.RoundId is { } round
                    ? new[] { "--round", round, "--receipts", "auto", "--mcp" } : new[] { "--mcp" } }
        }
    }, DataJson.Options);

    public static string SourceDescription(ProjectDocument document)
    {
        var origin = document.CoExtraction;
        string source = origin?.Origin == "ingest" ? "AI 共解入库" : document.Imported ? "导入项目（只读）" : "原生项目";
        return origin?.Patches?.Count is > 0 and var count ? $"{source} · 已应用 {count} 个 AI 补丁" : source;
    }

    public static AgentWorkspaceBrief FromDiagnosis(string portableRoot, string projectRoot, AgentResult diagnosis) =>
        FromDiagnosis(portableRoot, projectRoot, diagnosis, BlindTestMode.IsActive ? ExtractionSource.CurrentRuntime : null);

    internal static AgentWorkspaceBrief FromDiagnosis(string portableRoot, string projectRoot, AgentResult diagnosis,
        ExtractionRuntime? blindRuntime)
    {
        var data = JsonSerializer.SerializeToElement(diagnosis.Data, DataJson.LineOptions);
        var round = BlindRoundPaths.Current;
        if (blindRuntime != null && (!CanContinueBlindProject(data, blindRuntime) ||
            round != null && !SafeFiles.Within(projectRoot, round.Projects)))
        {
            const string restart = "请打开「提取资源」，选择原始游戏文件夹重新扫描，选择全新输出目录，再复制本次扫描的共解简报。";
            return new(restart, restart + "\n\n" + BlindTestMode.AgentInstructions);
        }
        var packages = data.GetProperty("packages");
        var dialogue = data.GetProperty("dialogue");
        long Number(JsonElement item, string key) => item.GetProperty(key).GetInt64();
        bool currentNativeRows = packages.TryGetProperty("totalPackages", out var total)
            ? total.ValueKind == JsonValueKind.Number && total.GetInt64() > 0
            : packages.TryGetProperty("unreadablePackages", out var unread) && unread.ValueKind == JsonValueKind.Number && unread.GetInt64() > 0;
        bool hasSourceLedger = data.TryGetProperty("sourceCoverage", out var ledger) && ledger.ValueKind == JsonValueKind.Object && ledger.TryGetProperty("description", out _);
        string inventory = "原生逐包覆盖未记录";
        if (hasSourceLedger) inventory = ledger.GetProperty("description").GetString() ?? inventory;
        else if (currentNativeRows)
            inventory = data.TryGetProperty("coverageSummary", out var coverage) && coverage.ValueKind == JsonValueKind.Object &&
                coverage.TryGetProperty("description", out var description) ? description.GetString() ?? inventory :
                $"未读封包 {Number(packages, "unreadablePackages"):N0} 个";
        string extractionSource = data.TryGetProperty("extractionSourceDescription", out var recordedSource)
            ? recordedSource.GetString() ?? ExtractionSource.Describe(null)
            : ExtractionSource.Describe(null);
        string summary = extractionSource + "\n" + inventory + "\n" +
            (currentNativeRows ?
                $"未导出条目 {Number(packages, "unexportedEntries"):N0} 个 · " : "") +
            $"待分类资源 {Number(data.GetProperty("classification"), "pendingAssets"):N0} 个\n" +
            $"文案 {Number(dialogue, "lines"):N0} 条 · 具名 {Number(dialogue, "namedLines"):N0} 条 · " +
            $"说话人 {Number(dialogue, "distinctSpeakers"):N0} 位 · 已关联语音 {Number(dialogue, "voiceLinks"):N0} 条";
        if (data.TryGetProperty("scriptAcceptance", out var acceptance) && acceptance.ValueKind == JsonValueKind.Object &&
            acceptance.TryGetProperty("description", out var auditDescription) && auditDescription.ValueKind == JsonValueKind.String)
            summary += "\n" + auditDescription.GetString();
        else if (acceptance.ValueKind == JsonValueKind.Object)
        {
            string Count(string key) => acceptance.TryGetProperty(key, out var count) && count.ValueKind == JsonValueKind.Number &&
                count.TryGetInt64(out var n) ? $"{n:N0}" : "未知";
            summary += $"\n源剧本 · 正文 {Count("messages")} · 选项 {Count("choices")} · 缺失 {Count("missingEntries")} · " +
                $"已核语音 {Count("verifiedVoiceBindings")}/{Count("explicitVoiceReferences")}";
        }
        bool recoveryKnown = data.TryGetProperty("scriptRecovery", out var recovery) && recovery.ValueKind == JsonValueKind.Object;
        string Field(string key) => recoveryKnown && recovery.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null
            ? value.ToString() : "未知";
        if (recoveryKnown)
            summary += $"\n剧本候选 {Field("candidates")} · 已映射 {Field("mappedFiles")} · 静态片段 {Field("staticFragments")} · 待核 {Field("unresolved")}";
        var brief = new StringBuilder().AppendLine("蓝匣项目缺口简报").AppendLine(projectRoot)
            .AppendLine(summary).AppendLine()
            .Append("completion ").AppendLine(data.TryGetProperty("completion",out var completion) ? completion.GetRawText() : "未知")
            .AppendLine($"scriptRecovery {Field("state")} · 冲突 {Field("conflicts")} · 抽查截断 {Field("truncated")}");
        if (round?.RoundId != null) brief.Append("本轮回执目录建议使用 ").AppendLine(Path.Combine(round.Evidence,"receipts"));
        brief.AppendLine("recommendedActions");
        var actions = data.GetProperty("recommendedActions");
        foreach (var action in actions.EnumerateArray())
            brief.AppendLine($"• {action.GetProperty("id").GetString()}（{Number(action, "count"):N0}） {action.GetProperty("description").GetString()}");
        if (actions.GetArrayLength() == 0) brief.AppendLine("[] 本次未列出建议，验收范围仍需单独核对。");
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        brief.AppendLine().AppendLine($"PowerShell：& {Quote(Path.GetFullPath("bluebox-cli.exe", round?.Package ?? portableRoot))}{round?.CliPrefix.TrimEnd()} diagnose {Quote(projectRoot)} --summary")
            .Append("MCP：bluebox_diagnose ").AppendLine(JsonSerializer.Serialize(new { project = projectRoot, summary = true }, DataJson.LineOptions));
        if (blindRuntime == null && data.TryGetProperty("localEngineMatches", out var records) && records.ValueKind == JsonValueKind.Array && records.GetArrayLength() > 0)
            AppendLocalEngines(brief, records.Deserialize<LocalEngineMatch[]>(DataJson.LineOptions) ?? []);
        brief.AppendLine("toolHints");
        if (data.TryGetProperty("toolHints", out var hints) && hints.ValueKind==JsonValueKind.Array && hints.GetArrayLength()>0)
        {
            foreach (var h in hints.EnumerateArray().Take(5))
            {
                if (h.TryGetProperty("next",out var next)) brief.AppendLine(next.GetString());
                if (!h.TryGetProperty("action",out var a) || a.ValueKind!=JsonValueKind.Object) continue;
                if (a.TryGetProperty("state",out var state) && state.GetString()=="ready" &&
                    a.TryGetProperty("cli",out var command)) brief.AppendLine(command.GetString());
                else if (a.TryGetProperty("requires",out var needs)) brief.Append("所需输入 ").AppendLine(needs.GetString());
                if (a.TryGetProperty("stop",out var stop)) brief.AppendLine(stop.GetString());
            }
            if (hints.GetArrayLength()>5) brief.AppendLine("其余提示见完整诊断。");
        }
        else brief.AppendLine("[]");
        if (actions.GetArrayLength() != 0)
        {
            brief.AppendLine().AppendLine("有已验证的补充素材和清单后才考虑 patch。不支持的替换另建项目。")
                .AppendLine(ToolGuide(round?.Package ?? portableRoot, blindRuntime != null, project: true));
        }
        else brief.AppendLine(FollowUpGuide);
        if (blindRuntime != null)
        {
            if (round != null) brief.AppendLine().AppendLine(round.Describe());
            brief.AppendLine().AppendLine().Append(BlindTestMode.AgentInstructions);
        }
        brief.AppendLine().AppendLine().Append(ProposalInstructions(blindRuntime != null));

        return new(summary + $"\n建议核对 {actions.GetArrayLength()} 项", brief.ToString());
    }

    private static bool CanContinueBlindProject(JsonElement data, ExtractionRuntime runtime)
    {
        if (!runtime.BlindTest || runtime.CoreSha256 is not { Length: 64 } currentHash ||
            data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("extractionSource", out var record) || record.ValueKind != JsonValueKind.Object)
            return false;
        try
        {
            var source = record.Deserialize<ExtractionSource>(DataJson.LineOptions);
            return source is { Operation: "extract" or "ingest", EarlierSourceUnknown: false, Runs.Length: > 0 } &&
                string.IsNullOrWhiteSpace(source.EvidenceNote) &&
                source.Runs.All(run => run is { BlindTest: true } &&
                    string.Equals(currentHash, run.CoreSha256, StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException) { return false; }
    }

    public static bool NeedsKirikiriEdition(GameCandidate? candidate) =>
        candidate is { EngineId: "kirikiri", Root.Length: > 0 } &&
        ExtractionGap.Collect(candidate.PackageCoverage.Where(row => row.SourceRole != "peripheral" &&
            row.Source.EndsWith(".xp3", StringComparison.OrdinalIgnoreCase)), scan: true)
            .Any(gap => gap.Reasons.Any(reason => reason is "name-index" or "profile-unverified" or "directory-unreadable"
                or "directory-blocked" or "directory-partial"));

    public AgentWorkspaceBrief WithKirikiriEdition(string root, CancellationToken token = default)
    {
        try
        {
            var report = KirikiriEditionInventory.Inspect(root, token: token);
            if (report.StaticCandidateCount == 0) return this;
            string hint = report.AgentHint();
            return new(Summary + "\n" + hint, Text + "\n" + hint + "\n用 bluebox_kirikiri_inspect 只读核对逐包证据。");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
        {
            const string hint = "\n发行版盘点未完成，请核对游戏目录及访问权限。";
            return new(Summary + hint, Text + hint);
        }
    }

    public static AgentWorkspaceBrief FromScan(string portableRoot, ScanResult scan, GameCandidate? candidate,
        string? plannedOutput = null, bool includeEdition = true)
    {
        var brief = FromScan(portableRoot, scan, candidate, plannedOutput, BlindRoundPaths.Current);
        return includeEdition && NeedsKirikiriEdition(candidate) ? brief.WithKirikiriEdition(candidate!.Root) : brief;
    }

    internal static AgentWorkspaceBrief FromScan(string portableRoot, ScanResult scan, GameCandidate? candidate,
        string? plannedOutput, BlindRoundPaths? blind)
    {
        ArgumentNullException.ThrowIfNull(scan);
        string targetRoot = !string.IsNullOrWhiteSpace(candidate?.Root) ? candidate!.Root : scan.SelectedFolder;
        string trimmed = Path.TrimEndingDirectorySeparator(targetRoot);
        string title = !string.IsNullOrWhiteSpace(candidate?.Title) ? candidate!.Title
            : Path.GetFileName(trimmed) is { Length: > 0 } name ? name : targetRoot;
        if (blind != null && (string.IsNullOrWhiteSpace(plannedOutput) || !SafeFiles.Within(plannedOutput, blind.Projects) ||
            Directory.Exists(plannedOutput) || File.Exists(plannedOutput)))
            plannedOutput = ProjectOutput.Plan(candidate ?? new GameCandidate { Root = targetRoot, Title = title }, blind.Projects);
        string engineLabel = candidate != null
            ? (string.IsNullOrWhiteSpace(candidate.Engine) ? "未知引擎" : candidate.Engine)
            : scan.FolderKind == "installer" ? "安装包目录（未找到已安装资源）" : "未识别到内置提取入口";
        var inventory = candidate == null ? null : new ScanSourceOverview(candidate);
        var coverage = inventory?.Coverage;
        string statusLine = candidate == null
            ? engineLabel
            : inventory?.NeedsSourceReview is { } review ? review
            : coverage is { Unknown: > 0 } ? $"{engineLabel}（部分来源可读，另有 {coverage.Unknown:N0} 个来源待核）"
            : candidate.CanExtract ? $"{engineLabel}（支持内置提取，可进一步排查缺口）"
            : candidate.CanTrial ? $"{engineLabel}（未确认入口，适合 AI 共解分析）"
            : candidate.CanStart ? $"{engineLabel}（仅部分可读来源，适合 AI 共解）"
            : $"{engineLabel}（暂不支持内置提取，适合 AI 共解）";

        string protection = inventory != null ? PackageCoverage.ProtectionSummary(inventory.Rows) : "";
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
                (inventory != null ? $"\n{inventory.Description}" : "")
        };
        if (topExts.Length > 0) summaryLines.Add("主要扩展名：" + string.Join("、", topExts));
        if (protection.Length > 0) summaryLines.Add(protection);
        string hint = candidate?.Warnings.FirstOrDefault() is { Length: > 0 } warning ? warning : scan.Guidance;
        if (!string.IsNullOrWhiteSpace(hint)) summaryLines.Add("提示：" + hint);
        string summary = string.Join("\n", summaryLines);

        var brief = new StringBuilder()
            .AppendLine("蓝匣待共解作品简报（提取界面当前读取）")
            .AppendLine($"作品：{title}")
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
        if (inventory is { Rows.Count: > 0 })
        {
            brief.AppendLine().AppendLine("封包检查：");
            var rows = inventory.Rows.Where(p => !p.Temporary)
                .OrderBy(p => p.SourceRole == "unknown" || !p.DirectoryReadable ? 0 : p.SourceRole == "peripheral" ? 2 : 1)
                .ThenByDescending(p => p.FileSize ?? 0).ToList();
            foreach (var pkg in rows.Take(16))
            {
                string role = pkg.PeripheralKind ?? (pkg.SourceRole == "unknown" ? "用途待核" : pkg.IsProgramSource ? "主体程序资源" : "主体封包");
                brief.AppendLine($"• {pkg.Source} · {role} · {pkg.Format} · {(pkg.DirectoryReadable ? $"目录可读 {pkg.DirectoryEntries:N0} 项" : "目录未读")}");
            }
            if (rows.Count > 16) brief.AppendLine($"另有 {rows.Count - 16:N0} 个来源，详见完整扫描报告。");
        }
        if (candidate is { Warnings.Count: > 0 })
        {
            brief.AppendLine().AppendLine("待核项：");
            foreach (var note in candidate.Warnings.Take(10))
                brief.AppendLine("• " + note);
        }
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        string cli = Path.GetFullPath("bluebox-cli.exe", blind?.Package ?? portableRoot);
        if (blind != null) brief.AppendLine().AppendLine(blind.Describe());
        string scanState = blind == null ? "" : " --portable-root " + Quote(blind.State);
        string source = scan.SelectedDiscImage ?? (string.IsNullOrWhiteSpace(scan.SelectedFolder) ? targetRoot : scan.SelectedFolder);
        string output = string.IsNullOrWhiteSpace(plannedOutput) ? "<workspace 输出位置下的新项目子目录>" : plannedOutput;
        var entrances = AgentCommands.Entrances(scan);
        int entrance = candidate == null ? -1 : Array.IndexOf(entrances, candidate);
        bool needsExploration = candidate?.CanExtract != true || coverage is { Unknown: > 0 } or { NeedsSourceReview: not null };
        string inspectPath = scan.SelectedDiscImage ?? targetRoot;
        brief.AppendLine()
            .AppendLine($"PowerShell：& {Quote(cli)}{blind?.CliPrefix.TrimEnd()} inspect {Quote(inspectPath)}")
            .AppendLine($"PowerShell：& {Quote(cli)}{blind?.CliPrefix.TrimEnd()} scan {Quote(source)}{scanState}")
            .Append("MCP：bluebox_inspect ").AppendLine(JsonSerializer.Serialize(new { path = inspectPath }, DataJson.LineOptions))
            .Append("MCP：bluebox_scan ").AppendLine(JsonSerializer.Serialize(new { sourceRoot = source }, DataJson.LineOptions));
        if (candidate?.CanStart == true && entrance >= 0)
        {
            string nativeOutput = output;
            if (needsExploration)
            {
                string? parent = string.IsNullOrWhiteSpace(plannedOutput) ? null : Path.GetDirectoryName(plannedOutput);
                nativeOutput = string.IsNullOrWhiteSpace(parent) ? "<独立原生基线目录>" :
                    ProjectOutput.Plan(new GameCandidate { Root = targetRoot, Title = title + "-原生基线" }, parent);
            }
            brief.AppendLine(needsExploration ? "先将可读来源提取到独立基线目录，记录逐包导出数。" : "使用扫描命中的入口提取到新项目。")
                .AppendLine($"PowerShell：& {Quote(cli)}{blind?.CliPrefix.TrimEnd()} extract {Quote(source)} --entrance {entrance} --output {Quote(nativeOutput)}{(needsExploration ? "" : " --register")}")
                .Append("MCP：bluebox_extract ").AppendLine(JsonSerializer.Serialize(new
                {
                    sourceRoot = source, entrance, output = nativeOutput, register = !needsExploration
                }, DataJson.LineOptions));
        }
        if (needsExploration)
        {
            brief.AppendLine(ToolGuide(blind?.Package ?? portableRoot, blind != null));
            if (candidate != null && scan.SelectedDiscImage == null && !AgentSourceRouting.Limited(scan) &&
                scan.FolderKind != "installer" && !candidate.PackageCoverage.Any(p=>p.SourceRole=="primary" && p.DirectoryReadable))
            {
                foreach (var file in AgentSourceRouting.PendingPrograms(candidate).Take(3))
                {
                    if (!SafeFiles.Within(file.Path, targetRoot)) continue;
                    var action = AgentToolGuidance.Overlay(file.Path,cli);
                    brief.AppendLine("主体待核时先确认附加区，已有同范围回执则复用。")
                        .AppendLine($"& {Quote(cli)}{blind?.CliPrefix.TrimEnd()} inspect {Quote(file.Path)}")
                        .AppendLine(action.Cli)
                        .AppendLine(JsonSerializer.Serialize(action.Mcp,DataJson.LineOptions))
                        .AppendLine(action.IfMissing);
                }
            }
            brief.AppendLine("有外部暂存产物后，用 ingest 验真并新建项目。有已核实增量和补丁清单时用 patch，保存 data.snapshotId 供回滚。")
                .AppendLine("先在暂存根准备 ingest-manifest.json，填写 nativeBaselineProject、provenance.tool 和 assetHints 的 sourcePackage/sourceKind。报告放在证据目录。成员归属未核时保留未知。")
                .Append("MCP：bluebox_ingest ").AppendLine(JsonSerializer.Serialize(new
                {
                    stagedDir = blind?.Staging ?? "<外部暂存目录>",
                    output, title, sourceRoot = targetRoot, strict = true, summary = true, register = true
                }, DataJson.LineOptions));
        }
        if (!needsExploration) brief.AppendLine(FollowUpGuide);
        if (blind == null && candidate != null)
            AppendLocalEngines(brief, candidate.LocalEngineMatches.Concat(candidate.AdditionalEntrances.SelectMany(entry => entry.LocalEngineMatches)));
        if (blind != null) brief.AppendLine().AppendLine().Append(BlindTestMode.AgentInstructions);
        brief.AppendLine().AppendLine().Append(ProposalInstructions(blind != null));

        if (candidate?.CanExtract != true || coverage is { Unknown: > 0 })
            brief.AppendLine().Append("提交本机引擎提案时请遵守「投稿给蓝匣」脱敏规范。" +
                "说明中禁止本地路径、用户名、凭据和脚本代码块，companionHints 仅写单段标识，整条配方不超过 32 KiB。" +
                "结合 warnings 与 data.submissionPreflight 的字段、规则及阶段定位预警，有实测依据的更正可复用同一 lineageId 修订草稿。");
        return new(summary, brief.ToString());
    }

    public static string LocalEngineDescription(LocalEngineMatch match) => match.LineageId is { Length: > 0 } lineage
        ? $"{match.Name}（谱系编号 {lineage} · v{match.Revision}）" : match.Name;

    private static void AppendLocalEngines(StringBuilder brief, IEnumerable<LocalEngineMatch> matches)
    {
        var records = matches.DistinctBy(match => match.Id).ToArray();
        if (records.Length == 0) return;
        brief.AppendLine().AppendLine().AppendLine("本机引擎库已确认的方案");
        foreach (var record in records)
            brief.AppendLine($"• {LocalEngineDescription(record)} · 记录 ID {record.Id}");
        brief.Append("调用 bluebox_local_engine_list，按记录 ID 查看算法说明和线索，再对当前来源进行离线核对。");
    }
}
