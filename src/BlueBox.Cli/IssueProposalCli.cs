using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Cli;

internal static class IssueProposalCli
{
    private const string Prepare = "issue-proposal prepare";
    private static readonly string[] Required = ["evidenceId", "category", "title", "reproduction", "actual",
        "expected", "impact", "proposedChange", "acceptance", "evidenceRefs"];

    internal static object Schema(string command)
    {
        if (command == Prepare)
            return new { type = "object", properties = new {
                targetPackage = new { type = "string", minLength = 1, description = "Exact relative package source in the report. Disambiguate duplicate basenames with the relative folder." },
                report = new { type = "object",
                description = "A structured BlueBox result envelope (schemaVersion, command, data or error). Check data.guidance for routing before using data.writingGuide to fill data.template locally." } },
                required = new[] { "report" }, additionalProperties = false };
        static object RequiredText(int maxLength) => new { type = "string", minLength = 1, maxLength, pattern = @"\S" };
        var properties = new Dictionary<string, object>
        {
            ["evidenceId"] = new { type = "string", minLength = 64, maxLength = 64, pattern = "^[0-9a-f]{64}$",
                description = "Use the unchanged evidenceId from prepare." },
            ["category"] = new { type = "string", @enum = new[] { "bug", "compatibility", "feature" } },
            ["title"] = RequiredText(120), ["reproduction"] = RequiredText(2000),
            ["actual"] = RequiredText(1200), ["expected"] = RequiredText(1200),
            ["impact"] = RequiredText(800), ["proposedChange"] = RequiredText(1200),
            ["acceptance"] = RequiredText(1600),
            ["inference"] = new { type = "string", maxLength = 800 },
            ["missingEvidence"] = new { type = "string", maxLength = 800 },
            ["evidenceRefs"] = new { type = "array", minItems = 1, maxItems = 64,
                items = new { type = "string", pattern = "^E([1-9]|[1-5][0-9]|6[0-4])$" },
                description = "Copy the IDs of relevant facts present in this report's data.evidence.facts." },
            ["revision"] = new { type = "integer", minimum = 1, maximum = int.MaxValue,
                description = "Omit on creation. To edit a pending draft use its current revision." }
        };
        var draft = new { type = "object", description = "Completed data.template from prepare, within 64 KiB of UTF-8 JSON. Text limits count UTF-16 code units. Keep private paths, identifiers and credentials out. Exclude writingGuide and the original report.",
            properties, required = Required, additionalProperties = false };
        if (command == "issue-proposal revise")
            return new { type = "object", properties = new { draft,
                    id = new { type = "string", pattern = "^[0-9a-f]{32}$" },
                    revision = new { type = "integer", minimum = 1, maximum = int.MaxValue } },
                required = new[] { "id", "revision", "draft" }, additionalProperties = false };
        return new { type = "object", properties = new { draft }, required = new[] { "draft" }, additionalProperties = false };
    }

    private static object WritingGuide(string command) => new
    {
        title = BlindTestMode.IsActive
            ? "写测试构建、主体识别数与可观察的结果。根因尚待核对时，用“指定构建读取 X/Y 个主体封包”等事实起题。"
            : "写明触发条件、故障环节和可观察的异常，一次聚焦一个问题。",
        category = "官方识别器命中后处理错误选 bug，已支持格式的发行版差异选 compatibility。通用软件故障选 bug，新需求选 feature。官方库未命中的陌生引擎优先走本机引擎。",
        reproduction = "写故障版本、平台、发行版来源类别及补丁状态（适用时，公开作品名需用户同意）、最小前置条件、脱敏命令与开关或界面步骤。已有封包故障会预填事实，可直接核对。用“输入目录”等代称替代路径。",
        actual = "引用已核实的事实编号，记录退出码、错误码和实际副作用。区分 0、null、缺失和未验证。" + (command switch
        {
            "scan" => "核对入口、重复关系、扫描限制、漏识别的来源类型与数量。区分未尝试和导出失败。",
            "extract" => "按封包角色和格式列目录项、内容导出、未导出及拒绝数。按资源类型写抽验方法、通过和失败数、未验证范围，核实项目落盘和登记。",
            "diagnose" => "列主体缺口、待识别来源、各类资源数与缺失依赖。写抽验方法、通过和失败数及未验证范围。",
            "workspace" => "对比磁盘上的项目与库中记录，说明移动前后是否可见、可打开。",
            "project register" => "核对项目清单、登记前后记录数、重复登记及重启后是否可用。",
            "local-engine propose" => "写项目生成方式、来源绑定、入库或补丁记录是否存在、预检结果及拒绝原因码。",
            "voice-align" => "写调用模式、规则是否启用、候选与匹配数量、是否实际写入，记录抽验通过和失败数。",
            "decode" => "写明格式、输入完整性依据、成功产物数和拒绝阶段。截断或格式不适用请先核对原件，完整样本也被拒绝才作为兼容性问题。不要附文件路径、字节、掩码和原始异常。",
            _ => "列出触发操作前后的状态及验证方法。"
        }),
        expected = BlindTestMode.IsActive
            ? "按本次盲测的能力范围写可验证的预期。记录界面是否区分主体与外围文件；配置是否应随包提供，引用已获准的发布依据或列入待核。"
            : "说明正确行为和依据。对同一输入比较不同版本或工具时标明来源和结果。补充能正常工作的相近场景，缺少对照时写待验证。",
        impact = "量化复现次数、涉及范围和受阻操作。提取问题分清主体缺失、辅助文件和用途待核的来源。",
        proposedChange = "写希望改变的行为和应保留的正常行为。",
        acceptance = "给出复测操作、能判定通过或失败的数值或状态，以及正常对照的回归条件。",
        inference = "单列原因推断及依据，避免把猜测写进实际结果。",
        missingEvidence = "列出影响判断的未知项和可在本机完成的最小核查。勿附文件、原始字节、日志或隐私数据。",
        evidenceRefs = "仅引用本报告 facts 中与问题相关的编号。另行实测或用户自述须标明来源。"
    };

    internal static CommandLine Bind(string command, JsonElement arguments)
    {
        string key = command == Prepare ? "report" : "draft";
        if (command == "issue-proposal revise")
        {
            if (arguments.ValueKind != JsonValueKind.Object || arguments.EnumerateObject().Count() != 3 ||
                !arguments.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String ||
                !arguments.TryGetProperty("revision", out var revision) || revision.ValueKind != JsonValueKind.Number ||
                !revision.TryGetInt32(out var number) || number < 1 ||
                !arguments.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.Object)
                throw McpError.Parameters("Expected id, current revision and draft.");
            return new(command, null, new(StringComparer.Ordinal) { ["--id"] = id.GetString(), ["--revision"] = revision.GetRawText() },
                issueInput: draft.Clone());
        }
        Dictionary<string,string?> options = new(StringComparer.Ordinal);
        if (command == Prepare && arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("targetPackage", out var target))
        {
            if (target.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(target.GetString()))
                throw McpError.Parameters("targetPackage requires a relative package name.");
            options.Add("--target-package", target.GetString());
        }
        if (arguments.ValueKind != JsonValueKind.Object || arguments.EnumerateObject().Count() != 1 + options.Count ||
            !arguments.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.Object)
            throw McpError.Parameters("Expected one object argument: " + key);
        return new(command, null, options, issueInput: value.Clone());
    }

    internal static AgentResult Execute(IssueProposalStore store, CommandLine options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool fromMcp = options.IssueInput.ValueKind != JsonValueKind.Undefined;
        switch (options.Name)
        {
            case Prepare:
                string? target = options.Get("--target-package");
                var evidence = fromMcp ? store.Prepare(options.IssueInput, targetPackage: target) : store.PrepareFile(options.Input!, target);
                var template = IssueProposalRouting.DraftFor(evidence);
                return new(new { evidence.EvidenceId, evidence, template, required = Required,
                    writingGuide = WritingGuide(evidence.Command),
                    guidance = IssueProposalRouting.Guidance(evidence) +
                        "按事实编号填写 evidenceRefs，将推断及待补证据单列。保存草稿后由用户在桌面审核。" });
            case "issue-proposal submit":
            case "issue-proposal revise":
                var pending = options.Name == "issue-proposal revise"
                    ? store.RevisePending(options.Get("--id")!, options.Number("--revision")!.Value, options.IssueInput, options.Input)
                    : fromMcp ? store.Submit(options.IssueInput) : store.SubmitFile(options.Input!);
                return new(new { pending.ProposalId, pending.Revision, pending.Status, pending.IssueNumber,
                    reviewRequired = pending.Status == "pending-review", sent = pending.Status == "delivered" });
            case "issue-proposal list":
                return new(new { proposals = store.List().Select(item => new { item.ProposalId, item.Revision,
                    item.Status, item.Draft.Title, item.UpdatedUtc, item.IssueNumber }).ToArray() });
            case "issue-proposal show":
                return new(store.Get(options.Input!));
            default:
                throw new ArgumentException("未知问题反馈命令。");
        }
    }
}
