using System.Globalization;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Core.Workflows;

namespace BlueBox.Cli;

internal sealed class CommandLine(string name, string? input, Dictionary<string, string?> options,
    LocalEngineProposal? proposal = null, JsonElement voiceRule = default, JsonElement issueInput = default,
    ToolLibraryCli.Change? toolChange = null, JsonElement preflight = default, JsonElement emuRequest = default,
    LocalEngineOracleRequest? oracleRequest = null)
{
    internal ToolLibraryCli.Change? ToolChange { get; } = toolChange;
    internal string Name { get; } = name;
    internal string? Input { get; } = input;
    internal LocalEngineProposal? Proposal { get; } = proposal;
    internal LocalEngineOracleRequest? OracleRequest { get; } = oracleRequest;
    internal JsonElement VoiceRule { get; } = voiceRule;
    internal JsonElement Preflight { get; } = preflight;
    internal JsonElement IssueInput { get; } = issueInput;
    internal JsonElement EmuRequest { get; } = emuRequest;
    private static readonly JsonSerializerOptions EmuJson = new(CoTaskWire.Json)
    {
        RespectRequiredConstructorParameters = true
    };
    // MCP binds these fields after schema validation. Parse deliberately has no noninteractive co commands.
    internal bool IsCoTask => Name.StartsWith("co ", StringComparison.Ordinal);
    internal CoTaskCommand ToCoTask() => new(Name[3..], Get("--task-id"), Get("--call-id"),
        Get("--package-id"), Get("--tool-id"), Number("--limit"), Get("--scope"), Number("--member-index"),
        Get("--file-hash"), Get("--stored-name"), Number("--max-members"),
        Get("--use-hx-names") is { } useNames ? bool.Parse(useNames) : null,
        Get("--candidate-names") is { } names ? JsonSerializer.Deserialize<string[]>(names) : null,
        ContainerPath: Get("--container-path"), DiffName: Get("--diff-name"), MaxImages: Number("--max-images"),
        ExportLayers: Get("--export-layers") is { } export ? bool.Parse(export) : null,
        CgListPath: Get("--cg-list-path"), DiffMapPath: Get("--diff-map-path"), LayerId: Number("--layer-id"),
        MaxScripts: Number("--max-scripts"), MaxVoices: Number("--max-voices"), VoicePackageId: Get("--voice-package-id"),
        VoiceScope: Get("--voice-scope"), TraceTimeoutMs: Number("--trace-timeout-ms"),
        TraceMaxEvents: Number("--trace-max-events"), EmuRequest: EmuRequest.ValueKind == JsonValueKind.Undefined
            ? null : EmuRequest.Deserialize<CoEmuRequestSpec>(EmuJson));
    internal bool IsLocalEngine => Name.StartsWith("local-engine ", StringComparison.Ordinal);
    internal bool IsTelemetry => Name.StartsWith("telemetry ", StringComparison.Ordinal);
    internal bool IsLocalEngineManagement => Name is "local-engine confirm" or "local-engine delete" or "local-engine reject"
        or "local-engine rollback" or "local-engine withdraw";
    internal bool Has(string key) => options.ContainsKey(key);
    internal string? Get(string key) => options.GetValueOrDefault(key);
    internal ExtractionMode ExtractionPolicy => ValidateExtractionPolicy(options);
    internal static ExtractionMode ValidateExtractionPolicy(Dictionary<string, string?> values)
    {
        var selected = new[] { "--skip-existing", "--resume", "--retry-failed" }.Where(values.ContainsKey).ToArray();
        return selected switch
        {
            [] => ExtractionMode.Default,
            ["--skip-existing"] => ExtractionMode.SkipExisting,
            ["--resume"] => ExtractionMode.Resume,
            ["--retry-failed"] => ExtractionMode.RetryFailed,
            _ => throw new ArgumentException("--skip-existing、--resume 和 --retry-failed 一次只能指定一种。")
        };
    }

    private static readonly HashSet<string> GlobalOptions = new(StringComparer.Ordinal)
        { "--pretty", "--quiet", "--output-json" };
    private static readonly HashSet<string> ValueOptions = new(StringComparer.Ordinal)
        { "--output-json", "--target-package", "--engine", "--ext", "--magic", "--max-files", "--depth", "--exclude-source-list",
          "--reader-plan", "--output", "--entrance", "--format", "--sample-limit", "--rules", "--project", "--manifest",
          "--title", "--source-root", "--patch", "--snapshot", "--settings-path", "--portable-root", "--proposal", "--request",
          "--types", "--total-bytes", "--literal-hex", "--strings-min", "--source-id", "--detail-skip", "--select",
          "--mode", "--reference", "--anchor", "--offset", "--length", "--rva", "--count", "--scan-bytes", "--max-hits", "--sample-bytes", "--xor-hex", "--expected-size", "--rule",
          "--stage", "--input-kind", "--recipe-kind", "--has-project", "--has-dialogue", "--has-reference", "--has-patch", "--review-id", "--query", "--limit", "--category", "--source", "--runtime", "--extension", "--id", "--revision", "--kind", "--capability" };
    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal)
        { "--skip-existing", "--resume", "--retry-failed",
          "--pretty", "--quiet", "--stats", "--hash", "--no-compose", "--no-semantic", "--parse-text",
          "--register", "--save-rules", "--no-decode", "--summary", "--media-only", "--struct-hint", "--apply", "--quick", "--timings", "--strict", "--preflight" };

    internal static CommandLine Parse(string[] args, ref string command)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        var words = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string key = args[i];
            if (!key.StartsWith("--", StringComparison.Ordinal))
            {
                words.Add(key);
                if (words.Count == 1) command = key;
                else if (words.Count == 2 && words[0] is "db" or "rules" or "local-engine" or "telemetry" or "project" or "issue-proposal" or "tool-library" or "compatibility" or "kirikiri")
                    command = words[0] + " " + key;
                continue;
            }
            string? value = null;
            if (ValueOptions.Contains(key))
            {
                if (++i == args.Length || args[i].StartsWith("--", StringComparison.Ordinal) ||
                    (key != "--source-root" && string.IsNullOrWhiteSpace(args[i])))
                    throw new ArgumentException("缺少选项的值：" + key);
                value = string.IsNullOrWhiteSpace(args[i]) ? null : args[i];
            }
            else if (!Flags.Contains(key)) throw new ArgumentException("未知选项：" + key);
            if (!values.TryAdd(key, value)) throw new ArgumentException("选项重复：" + key);
        }

        var (required, allowed) = command switch
        {
            "capabilities" => (1, new[] { "--summary" }),
            "workspace" => (1, new[] { "--settings-path" }),
            "project register" => (3, new[] { "--settings-path" }),
            "issue-proposal prepare" => (3, new[] { "--portable-root", "--target-package" }),
            "issue-proposal submit" or "issue-proposal show" => (3, new[] { "--portable-root" }),
            "issue-proposal list" => (2, new[] { "--portable-root" }),
            "issue-proposal revise" => (3, new[] { "--portable-root", "--id", "--revision" }),
            "tool-library search" => (2, new[] { "--portable-root", "--query", "--limit", "--offset", "--category", "--extension", "--magic", "--engine", "--runtime", "--source", "--no-semantic", "--stage", "--input-kind", "--recipe-kind", "--has-project", "--has-dialogue", "--has-reference", "--has-patch" }),
            "tool-library list" => (2, new[] { "--portable-root", "--limit", "--offset", "--category", "--runtime", "--source" }),
            "tool-library get" or "tool-library manage" => (3, new[] { "--portable-root" }),
            "compatibility search" => (2, new[] { "--query", "--limit" }),
            "db query" => (2, new[] { "--engine", "--ext", "--magic", "--stats", "--portable-root", "--kind", "--capability" }),
            "rules export" => (2, new[] { "--rules", "--project" }),
            "inspect" => (2, new[] { "--max-files", "--depth", "--hash" }),
            "kirikiri inspect" => (3, new[] { "--hash" }),
            "probe" => (2, ProbeKeys),
            "pe" => (2, new[] { "--mode", "--source-root", "--rva", "--count", "--length", "--struct-hint" }),
            "scan" => (2, new[] { "--exclude-source-list", "--reader-plan", "--portable-root" }),
            "extract" => (2, new[] { "--output", "--no-compose", "--no-semantic", "--entrance", "--exclude-source-list",
                "--skip-existing", "--resume", "--retry-failed",
                "--reader-plan", "--rules", "--register", "--settings-path", "--portable-root" }),
            "decode" => (2, new[] { "--output", "--format", "--xor-hex", "--expected-size" }),
            "diagnose" => (2, new[] { "--sample-limit", "--detail-skip", "--portable-root", "--summary", "--media-only", "--quick", "--timings" }),
            "organize" => (2, new[] { "--parse-text", "--rules", "--register", "--settings-path" }),
            "ingest" => (2, new[] { "--output", "--manifest", "--title", "--engine", "--source-root", "--rules",
                "--save-rules", "--no-decode", "--register", "--settings-path", "--strict", "--review-id", "--summary" }),
            "patch" => (2, new[] { "--patch", "--rules", "--no-decode", "--register", "--settings-path", "--portable-root", "--preflight", "--summary" }),
            "voice-align" => (2, new[] { "--mode", "--rule", "--apply", "--sample-limit", "--rules", "--register", "--settings-path" }),
            "rollback" => (2, new[] { "--snapshot", "--register", "--settings-path", "--portable-root" }),
            "local-engine list" => (2, new[] { "--portable-root", "--settings-path" }),
            "local-engine preflight" => (2, new[] { "--recipe-kind", "--proposal" }),
            "local-engine dry-run" => (3, new[] { "--proposal", "--sample-limit" }),
            "local-engine verify-oracle" => (3, new[] { "--request" }),
            "local-engine propose" => (3, new[] { "--portable-root", "--settings-path", "--project", "--proposal" }),
            "local-engine confirm" or "local-engine reject" or "local-engine delete" or "local-engine withdraw" or "local-engine rollback"
                => (3, new[] { "--portable-root", "--settings-path" }),
            "telemetry status" or "telemetry list" or "telemetry clear" or "telemetry flush"
                => (2, new[] { "--portable-root", "--settings-path" }),
            "telemetry show" or "telemetry export" => (3, new[] { "--portable-root", "--settings-path" }),
            _ => throw new ArgumentException("未知或缺少命令。运行 capabilities 查看支持的操作。")
        };
        if (words.Count != required) throw new ArgumentException("命令参数数量无效。");
        if (command == "extract") ValidateExtractionPolicy(values);
        if ((command.StartsWith("tool-library ", StringComparison.Ordinal) || command == "compatibility search") && values.ContainsKey("--output-json"))
            throw new ArgumentException("工具及兼容性资料命令仅使用标准输出。");
        if (command == "issue-proposal revise" && (!values.ContainsKey("--id") || !values.ContainsKey("--revision")))
            throw new ArgumentException("修订需提供 --id 和 --revision。");
        foreach (string option in values.Keys)
            if (!GlobalOptions.Contains(option) && !allowed.Contains(option, StringComparer.Ordinal))
                throw new ArgumentException("该命令不接受选项：" + option);
        if (command is "extract" or "decode" or "ingest" && !values.ContainsKey("--output"))
            throw new ArgumentException("缺少必需的 --output 选项。");
        if (command == "patch" && !values.ContainsKey("--patch"))
            throw new ArgumentException("缺少必需的 --patch 选项。");
        if (command == "voice-align")
        {
            if (!values.ContainsKey("--mode"))
            {
                if (values.Keys.Any(option => !GlobalOptions.Contains(option) && option != "--sample-limit"))
                    throw new ArgumentException("匹配或应用规则需指定 voice-align <项目> --mode match --rule <规则文件>。");
                values.Add("--mode", "inspect");
                values.Add("implicit-inspect", null);
            }
            ValidateVoiceAlignment(values, values.ContainsKey("--rule"));
        }
        if (command == "probe") ValidateProbe(values);
        bool localEngine = command.StartsWith("local-engine ", StringComparison.Ordinal);
        bool telemetry = command.StartsWith("telemetry ", StringComparison.Ordinal);
        if (command == "local-engine preflight")
        {
            if (!values.ContainsKey("--recipe-kind")) throw new ArgumentException("请传入 --recipe-kind。");
            if (values.ContainsKey("--output-json")) throw new ArgumentException("local-engine preflight 仅返回标准输出。");
        }
        if (command == "local-engine dry-run")
        {
            if (!values.ContainsKey("--proposal")) throw new ArgumentException("local-engine dry-run 需要 --proposal。");
            if (values.ContainsKey("--output-json")) throw new ArgumentException("local-engine dry-run 仅向标准输出返回结果，不接受 --output-json。");
        }
        if (command == "local-engine verify-oracle")
        {
            if (!values.ContainsKey("--request")) throw new ArgumentException("local-engine verify-oracle 需要 --request。");
            if (values.ContainsKey("--output-json")) throw new ArgumentException("local-engine verify-oracle 仅向标准输出返回结果，不接受 --output-json。");
        }
        if (command == "local-engine propose" && (!values.ContainsKey("--proposal") || !values.ContainsKey("--project")))
            throw new ArgumentException("local-engine propose 需要 --project 与 --proposal。");
        if ((localEngine || telemetry) && values.ContainsKey("--settings-path") && values.ContainsKey("--portable-root"))
            throw new ArgumentException("--portable-root 与 --settings-path 只能选择一个。");
        if (!localEngine && !telemetry && command is not ("workspace" or "project register") && values.ContainsKey("--settings-path") && !values.ContainsKey("--register"))
            throw new ArgumentException("--settings-path 需要 --register。");
        string? input = command switch
        {
            "capabilities" or "workspace" or "db query" or "rules export" or "local-engine list" or "local-engine preflight" => null,
            "telemetry status" or "telemetry list" or "telemetry clear" or "telemetry flush" => null,
            "telemetry show" or "telemetry export" or "project register" or "kirikiri inspect" => words[2],
            "issue-proposal prepare" or "issue-proposal submit" or "issue-proposal show" => words[2],
            "issue-proposal list" or "tool-library search" or "tool-library list" or "compatibility search" => null,
            "tool-library get" or "tool-library manage" or "issue-proposal revise" => words[2],
            _ when localEngine => words[2],
            _ => words[1]
        };
        if (command == "pe") ValidatePe(values, input!);
        return new(command, input, values);
    }

    internal static void ValidatePe(Dictionary<string, string?> values, string path)
    {
        if (values.ContainsKey("--output-json")) throw new ArgumentException("pe 仅向标准输出返回结果。");
        string? root = values.GetValueOrDefault("--source-root");
        if (values.ContainsKey("--source-root") && string.IsNullOrWhiteSpace(root))
            throw new ArgumentException("pe 的 sourceRoot 不可为空。");
        PeStaticAnalyzer.ValidatePathShape(path, root);

        string? mode = values.GetValueOrDefault("--mode");
        bool hasRva = values.ContainsKey("--rva"), hasCount = values.ContainsKey("--count"),
            hasLength = values.ContainsKey("--length"), hasHint = values.ContainsKey("--struct-hint");
        bool NumberInRange(string key, int maximum) =>
            !values.ContainsKey(key) || int.TryParse(values.GetValueOrDefault(key), NumberStyles.None,
                CultureInfo.InvariantCulture, out int number) && number >= 1 && number <= maximum;
        if (mode == "info" && !hasRva && !hasCount && !hasLength && !hasHint) return;
        if (mode == "disasm" && hasRva && PeStaticAnalyzer.TryParseRva(values.GetValueOrDefault("--rva"), out _) &&
            !hasLength && !hasHint && NumberInRange("--count", 256)) return;
        if (mode == "slice" && hasRva && PeStaticAnalyzer.TryParseRva(values.GetValueOrDefault("--rva"), out _) &&
            !hasCount && NumberInRange("--length", 16384)) return;
        throw new ArgumentException("pe 需要合法的 info、disasm 或 slice 参数组合及 RVA 范围。");
    }

    private static readonly Dictionary<string, string[]> ProbeFields = new(StringComparer.Ordinal)
    {
        ["slice"] = ["--anchor", "--offset", "--length", "--struct-hint"],
        ["signatures"] = ["--anchor", "--offset", "--scan-bytes", "--max-hits", "--types",
            "--total-bytes", "--literal-hex", "--strings-min", "--source-id", "--detail-skip"],
        ["xor-scan"] = ["--anchor", "--offset", "--sample-bytes"],
        ["range"] = ["--offset", "--reference"],
        ["pixels"] = ["--reference"],
        ["manifest"] = [],
        ["audio"] = ["--offset", "--source-id"],
        ["ranges"] = ["--source-root", "--manifest", "--select"],
        ["script"] = ["--select", "--sample-bytes", "--offset", "--total-bytes", "--detail-skip", "--source-id"],
        ["script-map"] = []
    };

    private static readonly string[] ProbeKeys = ["--mode", .. ProbeFields.Values.SelectMany(keys => keys).Distinct()];
    internal static string[] ProbeModes => [.. ProbeFields.Keys];

    internal static void ValidateProbe(Dictionary<string, string?> values, Func<string, string>? mcpName = null)
    {
        if (!values.ContainsKey("--mode")) throw new ArgumentException("缺少必需的 --mode 选项。");
        if (values.ContainsKey("--output-json")) throw new ArgumentException("probe 仅向标准输出返回结果，不接受 --output-json。");
        var mode = values["--mode"];
        if (mode == null || !ProbeFields.TryGetValue(mode, out var allowed))
            throw new ArgumentException($"无效的 probe mode {mode}。可选模式为 {string.Join("、", ProbeModes)}。");
        string Display(string key) => mcpName?.Invoke(key) ?? key;
        foreach (var key in values.Keys)
        {
            if (key == "--mode" || GlobalOptions.Contains(key) || allowed.Contains(key)) continue;
            string fields = string.Join("、", allowed.Prepend("--mode").Select(Display).Prepend("path"));
            string modes = string.Join("、", ProbeFields.Where(p => p.Value.Contains(key)).Select(p => p.Key));
            throw new ArgumentException($"probe mode={mode} 不接受 {Display(key)}。请移除此参数，当前模式允许 {fields}。" +
                $"{Display(key)} 仅适用于 {modes} 模式。");
        }
        if (mode == "range" && (!values.ContainsKey("--offset") || !values.ContainsKey("--reference")))
            throw new ArgumentException($"range 需要 {Display("--reference")} 和绝对字节偏移 {Display("--offset")}。");
        if (mode == "ranges" && string.IsNullOrWhiteSpace(values.GetValueOrDefault("--source-root")))
            throw new ArgumentException($"ranges 需要 {Display("--source-root")}。");
        if (values.ContainsKey("--detail-skip") && !values.ContainsKey("--source-id"))
            throw new ArgumentException($"续取明细必须附带原 {Display("--source-id")}。");
    }

    internal static void ValidateVoiceAlignment(Dictionary<string, string?> values, bool hasRule)
    {
        string? mode = values.GetValueOrDefault("--mode");
        if (mode is not ("inspect" or "match")) throw new ArgumentException("voice-align 需要 --mode inspect 或 --mode match。");
        bool apply = values.ContainsKey("--apply");
        if (values.ContainsKey("--output-json"))
            throw new ArgumentException("voice-align 仅向标准输出返回 JSON，只读模式不接受报告写入。");
        if (mode == "inspect" && (apply || hasRule))
            throw new ArgumentException("inspect 为只读侦察模式，不接受匹配规则或应用选项。");
        if (!apply && (values.ContainsKey("--rules") || values.ContainsKey("--register") || values.ContainsKey("--settings-path")))
            throw new ArgumentException("语音侦察及试配为只读，整理和登记选项仅用于正式应用。");
        if (mode == "match" && !hasRule) throw new ArgumentException("voice-align match 需要规则对象或 --rule JSON 文件。");
    }

    internal int? Number(string key)
    {
        if (Get(key) is not {} text) return null;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value))
            throw new ArgumentException("选项需要非负整数：" + key);
        return value;
    }

    internal long? LongNumber(string key)
    {
        if (Get(key) is not {} text) return null;
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long value))
            throw new ArgumentException("选项需要非负整数：" + key);
        return value;
    }
}
