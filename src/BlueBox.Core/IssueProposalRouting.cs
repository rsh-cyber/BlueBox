namespace BlueBox.Core;

public static partial class IssueProposalRouting
{
    public static string? TargetId(IssueEvidence evidence) => Associated(evidence, "target-source", "index") ??
        Associated(evidence, "target-package", "index");

    private static string? Associated(IssueEvidence evidence, string role, string key)
    {
        var marker = evidence.Facts.FirstOrDefault(f => f.Name.StartsWith("entry", StringComparison.Ordinal) &&
            f.Name.EndsWith(".role", StringComparison.Ordinal) && f.Value == role);
        return marker == null ? null : evidence.Facts.FirstOrDefault(f => f.Name == marker.Name[..^4] + key)?.Value;
    }

    public static string TargetSummary(IssueEvidence evidence)
    {
        if (TargetId(evidence) is not { } id) return "";
        var role = Associated(evidence, "target-source", "index") != null ? "target-source" : "target-package";
        var reason = Associated(evidence, role, "reasonCode") ?? "review";
        var choice = Associated(evidence, role, "diagnosticCode") == "user-selected" ? "手动选包" : "按故障优先级选包";
        var content = Associated(evidence, "content-sha256", "index");
        var edition = Associated(evidence, "edition", "index");
        var build = Associated(evidence, "extractor", "sourceRole") switch
        {
            "blind-test" => "盲测构建", "standard" => "常规构建", _ => "构建待核"
        };
        var operation = Associated(evidence, "extractor", "reader") switch
        {
            "ingest" => "外部共解入库", "diagnostic-attempt" => "诊断尝试", "extract" => "蓝匣提取", _ => "处理来源待核"
        };
        var core = Associated(evidence, "extractor", "index");
        return $"{choice} · {SelectionLabel(reason)} · 相对名摘要 {id[..Math.Min(id.Length, 16)]}" +
            $" · 内容 SHA-256 {(content is { Length: 64 } ? content : "待核")}" +
            $" · 发行版 {(edition is null or "unknown" ? "待核" : edition)}" +
            $" · {operation} · {build} · 最近记录的 Core {(core is { Length: 64 } ? core[..16] : "待核")}";
    }

    public static IssueDraft DraftFor(IssueEvidence evidence)
    {
        var draft = new IssueDraft { EvidenceId = evidence.EvidenceId, Category = "bug",
            EvidenceRefs = evidence.Facts.Select(f => f.Id).ToArray() };
        if (evidence.Command is not ("extract" or "diagnose")) return draft;
        var fields = evidence.Facts.ToLookup(f => f.Name, f => f.Value, StringComparer.Ordinal);
        string? Value(string key) => fields[key].FirstOrDefault();
        var lines = new List<string>();
        string? title = null;
        var sources = new HashSet<string>(StringComparer.Ordinal);
        if (TargetId(evidence) != null)
        {
            bool primaryGroup = Associated(evidence, "target-source", "index") != null;
            string parent = primaryGroup ? "source1." : "package1.";
            string reason = Associated(evidence, primaryGroup ? "target-source" : "target-package", "reasonCode") ?? "review";
            string format = Value(parent + "format") ?? Value(parent + "extension") ?? "封包";
            if (reason != "review")
            {
                lines.Add(TargetSummary(evidence));
                bool stopped = Value(parent + "attempted") == "false";
                string stage = reason == "name-index" ? "名称索引未通过，配置是否适用仍待核对" : SelectionLabel(reason);
                if (stopped || reason is "directory-unreadable" or "directory-partial")
                {
                    title = $"{format} {SelectionLabel(reason)}";
                    lines.Add($"{format} 目录阶段 · {stage}。目录拒绝 {Value(parent + "rejectedEntries") ?? "待核"} 项。" +
                        (stopped ? "成员提取未开始，导出和未导出数待核。" : "成员处理情况见逐包记录。"));
                    if (Value(parent + "xp3.status") == "profile-unverified") lines.Add("XP3 配置未验证。");
                }
                else if (!evidence.Facts.Any(f => f.Value is "source-failure" or "package-failure"))
                {
                    title = $"{format} {stage}";
                    lines.Add($"{format} · {stage}。目录 {Value(parent + "directoryEntries") ?? "待核"} 项，" +
                        $"已导出 {Value(parent + "exported") ?? "待核"} 项，未导出 {Value(parent + "unexported") ?? "待核"} 项。");
                }
                if (evidence.Missing.Contains("additionalFacts")) lines.Add("报告事实超出上限，仅列部分，已优先保留目标包。");
            }
        }
        var children = evidence.Facts.Where(f => f.Name.EndsWith(".role", StringComparison.Ordinal) && f.Value == "derived-output")
            .Select(f => f.Name[..^4]).ToLookup(prefix => Value(prefix + "index"), prefix => Value(prefix + "exported"));
        foreach (var fact in evidence.Facts.Where(f => f.Name.StartsWith("entry", StringComparison.Ordinal) &&
            f.Name.EndsWith(".role", StringComparison.Ordinal) && f.Value is "source-failure" or "package-failure"))
        {
            string prefix = fact.Name[..^4];
            string parent = (fact.Value == "source-failure" ? "source" : "package") + Value(prefix + "index") + ".";
            string? stage = Value(prefix + "diagnosticCode"), reason = Value(prefix + "reasonCode");
            if (!ArchiveDiagnostic.Allowed(stage, reason)) continue;
            if (sources.Add(parent))
            {
                string source = Value(parent + "format") ?? Value(parent + "extension") ?? "封包";
                lines.Add($"来源 {Value(prefix + "index")}（{source}）　目录 {Value(parent + "directoryEntries") ?? "未知"} 项，已导出 {Value(parent + "exported") ?? "未知"} 项，未导出 {Value(parent + "unexported") ?? "未知"} 项。");
                if (Value(parent + "xp3.status") != null)
                    lines.Add($"XP3 配置校验　{Value(parent + "xp3.status")}，匹配样本 {Value(parent + "xp3.matchingSamples") ?? "未知"}，投票样本 {Value(parent + "xp3.voteSamples") ?? "未知"}。");
            }
            string member = Value(prefix + "extension") is { } ext ? $"（{ext}）" : "";
            string observed = reason switch
            {
                "unsupported-version" => "PSB 图层索引版本暂未支持", "index-validation-failed" => "PSB 资源索引校验失败",
                "index-unreadable" => "PSB 资源索引读取失败", "wrapper-unreadable" => "PSB 外层容器展开失败",
                "layer-decode-failed" => "PSB 图层解码失败", "viewer-generation-failed" => "PSB 查看副本生成失败",
                "no-entry-produced" => "目录可读，读取器未产出成员，具体原因未记录",
                "profile-unverified" => "XP3 受保护成员的配置尚未验证", "payload-validation-failed" => "成员载荷校验失败",
                "member-unavailable" => "目录成员缺失", "archive-read-failed" => "封包读取中断",
                "reason-unrecorded" => "成员被拒绝，旧记录未保存阶段或原因", _ => "读取器拒绝成员"
            };
            title ??= $"{Value(parent + "format") ?? "封包"} {observed}{member}";
            string? count = Value(prefix + "rejectedEntries") ?? Value(prefix + "unexported") ?? Value(prefix + "xp3.protectedEntries");
            lines.Add($"{observed}{member}{(count == null ? "" : $"，{count} 项")}。");
            if (Value(prefix + "exported") is string raw)
            {
                string? derived = children[prefix[5..^1]].FirstOrDefault();
                lines.Add($"受影响原件本次保留 {raw} 个，关联派生文件本次产出 {derived ?? "未知"} 个。");
            }
        }
        if (lines.Count == 0) return draft;
        // The receiver also receives all structured facts. Keep the editable narrative within its existing limit.
        string actual = string.Join("\n", lines);
        if (actual.Length > 1100) actual = actual[..actual.LastIndexOf('\n', 1100)] + "\n其余项目见证据明细。";
        return draft with { Title = title ?? "封包提取待核",
            Reproduction = "选择游戏文件夹，使用扫描命中的读取器提取，再查看结果中的逐包记录。",
            Actual = actual, Expected = "支持的成员能正常导出，原件保留情况和可用的派生资源均可核对。",
            Impact = "上述来源仍有成员或处理步骤待核。",
            ProposedChange = "核查所列失败步骤，并在结果中说明可用产物和未完成原因。",
            Acceptance = "用同一发行版重试，逐包核对原件、派生文件和失败原因，并抽验目标资源是否可用。",
            MissingEvidence = "发行版和补丁状态可在复现步骤补充。文件可用性仍需单独抽验。" };
    }

    // A project may be marked independent after zero exports, or local after a single fallback.
    // Preserve the official route whenever a primary source has its own recognized reader.
    public static bool HasOfficialSource(IEnumerable<PackageCoverage> coverage) =>
        coverage.Any(row => row.SourceRole == "primary" && row.Format != LocalEngineFallback.Format);

    public static bool HasLocalSource(IEnumerable<PackageCoverage> coverage) =>
        coverage.Any(row => !row.Temporary && row.Format == LocalEngineFallback.Format);

    // A report can cover several readers. Only the user knows which source the draft concerns.
    public static string Guidance(IssueEvidence evidence)
    {
        string routing = GuidanceForReport(evidence);
        return BlindTestMode.IsActive ? BlindTestMode.ProposalGuidance + routing : routing;
    }

    private static string GuidanceForReport(IssueEvidence evidence)
    {
        if (evidence.Command == "decode")
            return evidence.Facts.FirstOrDefault(f => f.Name == "reasonCode")?.Value switch
            {
                "input-truncated" => "输入可能截断，先比较原件长度和完整性。确认完整后仍可复现再提交问题反馈。",
                "format-mismatch" => "请先核对格式和文件特征。当前输入与所选格式可能不匹配。",
                "decoder-rejected" => "解码器拒绝了输入，请核对完整性、发行版和格式。完整样本仍被拒绝时提交问题反馈。",
                _ when evidence.Facts.Any(f => f.Name == "ok" && f.Value == "true") => "已有解码结果，请先打开产物核验。仅在发现异常时准备问题反馈。",
                _ => "核对解码参数、文件和输出权限。仅在可复现的软件异常时准备问题反馈。"
            };
        if (evidence.Command is "workspace" or "project register" or "voice-align")
            return "登记、资源库或语音对齐等软件功能异常，请使用「问题反馈」。";
        if (evidence.Command == "local-engine propose")
        {
            if (evidence.Facts.Any(f => f.Name == "submissionPreflight.rule"))
                return "本机引擎草稿已保存。若对投稿预警有疑问，可通过「问题反馈」报告预检字段、规则和阶段，保留本机原值。";
            return "先核对来源绑定与入库或补丁凭据，条件已满足仍被误拒时可提交问题反馈。";
        }

        string? reason = evidence.Facts.FirstOrDefault(f => f.Name == "reasonCode")?.Value;
        if (reason is "empty-source" or "excluded-by-scope" or "scan-incomplete" ||
            evidence.Facts.Any(f => f.Name is "truncated" or "probeLimited" or "depthLimited" && f.Value == "true" ||
                f.Name is "skippedDirectories" or "accessFailures" && long.TryParse(f.Value, out long n) && n > 0))
            return "请先核对输入目录、权限和扫描范围，排除漏扫后仍有软件异常可提交问题反馈。";
        if (reason == "no-recognized-entry")
            return "请先确认目标是主体资源，官方库未命中的陌生引擎优先走本机引擎，已支持的识别器失效可提交问题反馈。";

        return "请分来源核对，官方识别器命中后处理异常用问题反馈，未命中的陌生引擎用本机引擎，辅助文件先排除。";
    }
}
