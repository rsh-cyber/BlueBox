using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Cli;

internal static class Program
{
    internal sealed record ErrorDetail(string Type, string Message);
    internal sealed record Envelope(int SchemaVersion, string Command, bool Ok, int ExitCode,
        [property: System.Text.Json.Serialization.JsonPropertyOrder(1)] object? Data,
        [property: System.Text.Json.Serialization.JsonPropertyOrder(2)] IReadOnlyList<string> Warnings, ErrorDetail? Error)
    {
        public string AppVersion => AppUpdateService.CurrentVersion;
        public int OmittedWarnings { get; init; }
        public int WarningCount => Warnings.Count + OmittedWarnings;
        public bool Partial => ExitCode == 2;
        public IReadOnlyList<IntakeIssue> IssueSummary { get; init; } = [];
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? ReceiptId { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ManifestReceiptChain? ReceiptChain { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Guide { get; init; }
    }

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.FirstOrDefault() == UpdateManifestSigner.Argument)
            return UpdateManifestSigner.Run(args);
        if (args.FirstOrDefault() == PluginManifestSigner.CatalogArgument)
            return PluginManifestSigner.RunCatalog(args);
        if (args.FirstOrDefault() == PluginManifestSigner.PackageArgument)
            return PluginManifestSigner.RunPackage(args);

        bool explicitReceipts = args.Contains("--receipts") || args.Contains("--recheck");
        try { RoundControl.Configure(ref args); }
        catch (Exception error)
        {
            if (args.Contains(AgentMcpCatalog.Argument, StringComparer.Ordinal))
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
            var failure = Failure(args.FirstOrDefault() ?? "", error);
            using var stream = Console.OpenStandardOutput();
            await stream.WriteAsync(Serialize(failure, false));
            return failure.ExitCode;
        }

        if (args.Contains(AgentMcpCatalog.Argument, StringComparer.Ordinal))
        {
            if (args is not (["--mcp"] or ["--mcp", "--quiet"] or ["--quiet", "--mcp"]))
            {
                Console.Error.WriteLine("--mcp accepts only the optional --quiet flag.");
                return 1;
            }
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            Console.SetOut(TextWriter.Null);
            return await new McpServer(input, output, new AgentCommands(BlindRoundPaths.DefaultState)).RunAsync();
        }
        bool pretty = args.Contains("--pretty", StringComparer.Ordinal);
        bool quiet = args.Contains("--quiet", StringComparer.Ordinal);
        string command = "";
        string? report = null;
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        Envelope envelope;
        InvocationRecord? record = null;
        CommandLine? parsed = null;
        try
        {
            var options = CommandLine.Parse(args, ref command);
            parsed = options;
            if (command == "kirikiri inspect" && explicitReceipts)
                throw new ArgumentException("发行版只读盘点不接受 --receipts 或 --recheck。");
            RoundControl.CheckPaths(options);
            record = InvocationRecord.Begin("cli", options);
            string portableRoot = LocalEngineCli.ResolvePortableRoot(options);
            var service = new AgentCommands(portableRoot);
            bool mutates = options.IsLocalEngineManagement || command is "issue-proposal prepare" or "issue-proposal submit" or "issue-proposal revise" ||
                command is "extract" or "decode" or "organize" or "ingest" or "patch" or "rollback" or "local-engine propose"
                    or "telemetry clear" or "telemetry export" or "telemetry flush" or "project register";
            string? validatedReport = null;
            if (options.Get("--output-json") is {} path)
            {
                validatedReport = AgentCommands.ReportDestination(path, mutates,
                    command == "telemetry export" ? options.Input : options.Get("--output"),
                    options.IsLocalEngineManagement || options.IsTelemetry || command == "issue-proposal show" ? null : options.Input,
                    options.Get("--exclude-source-list"), options.Get("--reader-plan"), options.Get("--rules"),
                    options.Get("--project"), options.Get("--manifest"), options.Get("--source-root"), options.Get("--patch"),
                    options.Get("--proposal"));
                if (command != "workspace")
                {
                    service.CheckPortableReportTarget(validatedReport);
                    if (!portableRoot.Equals(AppContext.BaseDirectory, StringComparison.Ordinal))
                        new AgentCommands(AppContext.BaseDirectory).CheckPortableReportTarget(validatedReport);
                    if (options.IsLocalEngine || options.IsTelemetry) LocalEngineCli.CheckSettingsReport(options, validatedReport);
                    if (!mutates && command != "kirikiri inspect") report = validatedReport;
                }
            }
            var result = await Execute(service, options, validatedReport, quiet ? null : new StderrProgress(record), cancellation.Token,
                managementRoot: portableRoot);
            report = validatedReport;
            if (options.Has("implicit-inspect"))
                result = result with { Warnings = [.. result.Warnings ?? [], "已按只读模式执行。建议脚本显式使用 voice-align <项目> --mode inspect。"] };
            envelope = ResultEnvelope(command, result, options.Has("--summary"));
        }
        catch (Exception error)
        {
            envelope = Failure(command, error);
            bool failedInventory = command == "kirikiri" || command.StartsWith("kirikiri ", StringComparison.Ordinal) ||
                (command.Length == 0 && args.Contains("kirikiri", StringComparer.Ordinal));
            if (parsed == null && !failedInventory)
            {
                try { record = InvocationRecord.Begin("cli", null); }
                catch (Exception logging) when (logging is IOException or UnauthorizedAccessException or ArgumentException)
                { envelope = envelope with { Warnings = ["此次失败未能留证。"] }; }
            }
        }
        finally { Console.CancelKeyPress -= cancel; }

        if (record != null) envelope = record.Attach(envelope);
        byte[] bytes;
        try { bytes = Serialize(envelope, pretty); }
        catch (Exception error)
        {
            envelope = Failure(command, error);
            bytes = Serialize(envelope, pretty);
        }
        if (report != null)
        {
            try { AgentCommands.SaveReport(report, bytes); }
            catch (Exception error)
            {
                var prior = envelope;
                envelope = Failure(command, error) with
                {
                    Data = prior.Data,
                    Warnings = [.. prior.Warnings, "附加 JSON 报告写入失败，已完成的命令结果留在标准输出。"],
                };
                bytes = Serialize(envelope, pretty);
            }
        }
        if (!quiet && envelope.Error is {} issue)
        {
            Console.Error.WriteLine(issue.Message);
            record?.Message(issue.Message);
        }
        if (record?.Finish(envelope, bytes) is {} warning)
        {
            envelope = envelope with { Warnings = [.. envelope.Warnings, warning] };
            bytes = Serialize(envelope, pretty);
        }
        using var stdout = Console.OpenStandardOutput();
        await stdout.WriteAsync(bytes);
        return envelope.ExitCode;
    }

    internal static Envelope Failure(string command, Exception error) =>
        new(1, command, false, error is ArgumentException ? 1 : 3,
            command == "local-engine propose" && error.Data["proposalReason"] is string reason
                ? new { reasonCode = reason, guidance = error.Message } : command == "decode" ? error.Data["decodeEvidence"] : null, [],
            new(error.GetType().Name, error is OperationCanceledException ? "操作已取消。" :
                command == "pe" ? "PE 静态分析未完成。请核对参数、输入权限、路径范围与文件结构。" : error.Message))
            { Guide = AgentGuideCatalog.ForOutcome(command, error is ArgumentException ? 1 : 3, error.GetType().Name, null) };

    private static byte[] Serialize(Envelope envelope, bool pretty)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(envelope, pretty ? DataJson.Options : DataJson.LineOptions);
        Array.Resize(ref json, json.Length + 1);
        json[^1] = (byte)'\n';
        return json;
    }

    internal static Envelope ResultEnvelope(string command, AgentResult result, bool summary = false)
    {
        ErrorDetail? error = result.FailureReason is { } reason
            ? new ErrorDetail(reason, result.Warnings?.LastOrDefault() ?? "没有可用的提取结果。") : null;
        IReadOnlyList<string> all = result.Warnings ?? [];
        IReadOnlyList<string> visible = all;
        if (summary && command is ("ingest" or "patch") && all.Count > 0)
        {
            var notices = (result.Issues ?? []).Take(Math.Min(all.Count, 12))
                .Select(p => $"{p.Field} · {p.Count} 项 · {p.Message}").ToArray();
            visible = notices.Length == 0 ? ["有待核事项，请查完整结果。"] : notices;
        }
        return new(1, command, error == null, result.ExitCode, result.Data, visible, error)
            {
                IssueSummary = result.Issues ?? [], OmittedWarnings = all.Count - visible.Count,
                Guide = AgentGuideCatalog.ForOutcome(command, result.ExitCode, result.FailureReason, result.Data)
            };
    }

    internal static async Task<AgentResult> Execute(AgentCommands service, CommandLine options, string? report,
        IProgress<WorkProgress>? progress, CancellationToken token, string? managementRoot = null,
        CoTaskClient? coClient = null, string? pairingCode = null)
    {
        if (managementRoot == null) RoundControl.CheckPaths(options);
        if (options.Name == "kirikiri inspect")
        {
            token.ThrowIfCancellationRequested();
            var edition = KirikiriEditionInventory.Inspect(options.Input!, options.Has("--hash"), token);
            token.ThrowIfCancellationRequested();
            // Only enable an explicit report after both selected and resolved roots have been checked.
            if (report != null) AgentCommands.ReportDestination(report, false, null, edition.ResolvedRoot);
            return new AgentResult(edition, Warnings: edition.Warnings);
        }
        if (options.IsCoTask)
        {
            if (coClient == null || managementRoot != null)
                throw new ArgumentException("共解任务仅支持由桌面发起后使用 MCP 关联。");
            token.ThrowIfCancellationRequested();
            var reply = await coClient.SendAsync(options.ToCoTask(), pairingCode, token);
            var data = JsonSerializer.SerializeToElement(reply, CoTaskWire.Json);
            string failureMsg = reply.Code == "pipe-access-denied"
                ? "无法连接到运行中的蓝匣桌面端（pipe-access-denied）：当前 CLI/MCP 进程可能处于受限沙箱或隔离令牌中，被系统阻止访问宿主机命名管道。请在宿主侧配置蓝匣 MCP，或为本会话放开沙箱权限后重试。"
                : $"共解步骤未执行或未完成（{reply.Code}）。请查任务状态与停止条件。";
            return reply.Ok ? new AgentResult(data) :
                new AgentResult(data, 3, [failureMsg])
                { FailureReason = reply.Code };
        }
        using var writer = RoundControl.EnterOperation(options);
        using var watch = options.Name == "probe" && options.Get("--mode") is "signatures" or "ranges" or "script" or "script-map"
            ? new ExplorationBudget(token, progress) : null;
        if (watch != null) { token = watch.Token; progress = watch; }
        string input = options.Input ?? "";
        string? exclude = options.Get("--exclude-source-list"), reader = options.Get("--reader-plan");
        var projectOptions = new ProjectCommandOptions(options.Get("--rules"), options.Has("--register"), options.Get("--settings-path"), report);
        return options.Name switch
        {
            "capabilities" => service.Capabilities(options.Has("--summary")),
            "workspace" when RoundControl.ExternalStatement is { } statement => AgentEvidence.External(statement, RoundControl.ScriptFile, RoundControl.ManifestFile),
            "workspace" => service.Workspace(projectOptions.SettingsPath, report),
            "project register" => service.RegisterExistingProject(input, projectOptions.SettingsPath, report, token),
            "db query" => service.Query(options.Get("--engine"), options.Get("--ext"), options.Get("--magic"), options.Has("--stats"),
                options.Get("--kind"), options.Get("--capability"), token),
            "rules export" => service.Rules(projectOptions.RulesPath, options.Get("--project")),
            "inspect" => service.Inspect(input, options.Number("--max-files") ?? 20_000, options.Number("--depth") ?? 10,
                options.Has("--hash"), progress, token),
            "pe" => service.Pe(input, options.Get("--mode")!, options.Get("--source-root"),
                options.Get("--rva"), options.Number("--count"), options.Number("--length"), options.Has("--struct-hint"), token),
            "probe" => service.Probe(input, options.Get("--mode")!, options.Get("--anchor") ?? "head",
                options.LongNumber("--offset") ?? 0, options.Number("--length") ?? 256, options.Number("--scan-bytes") ?? 16 * 1024 * 1024,
                options.Number("--max-hits") ?? 64, options.Number("--sample-bytes") ?? (options.Get("--mode")=="script" ? 4096 : 16 * 1024), options.Has("--struct-hint"), token, options.Get("--reference"),
                new ProbeOptions(options.Get("--types"), options.Number("--total-bytes"), options.Get("--literal-hex"),
                    options.Number("--strings-min"), options.Get("--source-id"), options.LongNumber("--detail-skip") ?? 0,
                    options.Get("--source-root"), options.Get("--manifest"), options.Get("--select"), options.Has("--offset")), progress),
            "scan" => service.Scan(input, exclude, reader, progress, token),
            "extract" => await service.ExtractAsync(input, options.Get("--output")!, !options.Has("--no-compose"),
                options.Number("--entrance"), exclude, reader, !options.Has("--no-semantic"), progress, token, projectOptions, options.ExtractionPolicy),
            "decode" => service.Decode(input, options.Get("--output")!, options.Get("--format") ?? "auto",
                options.Get("--xor-hex"), options.Number("--expected-size"), token),
            "diagnose" => service.Diagnose(input, options.Number("--sample-limit") ?? 5, token, options.Has("--summary"), options.Has("--media-only"), options.Has("--quick"), options.Has("--timings"), options.Number("--detail-skip") ?? 0),
            "organize" => service.Organize(input, options.Has("--parse-text"), progress, token, projectOptions),
            "ingest" => service.Ingest(input, options.Get("--output")!, options.Get("--manifest"), options.Get("--title"),
                options.Get("--engine"), options.Get("--source-root"), !options.Has("--no-decode"), options.Has("--save-rules"),
                projectOptions, progress, token, options.Has("--strict"), options.Get("--review-id"), options.Has("--summary")),
            "patch" => service.Patch(input, options.Get("--patch")!, !options.Has("--no-decode"), projectOptions, token,
                options.Has("--preflight"), options.Has("--summary")),
            "voice-align" when options.Get("--mode") == "inspect" => service.VoiceAlignInspect(input,
                options.Number("--sample-limit") ?? AgentCommands.DefaultVoiceAlignmentSamples, token),
            "voice-align" when options.Get("--rule") is { } rule => service.VoiceAlignMatch(input, rule,
                !options.Has("--apply"), options.Number("--sample-limit") ?? AgentCommands.DefaultVoiceAlignmentSamples, projectOptions, token),
            "voice-align" => service.VoiceAlignMatch(input, options.VoiceRule,
                !options.Has("--apply"), options.Number("--sample-limit") ?? AgentCommands.DefaultVoiceAlignmentSamples, projectOptions, token),
            "rollback" => service.Rollback(input, options.Get("--snapshot"), projectOptions, token),
            "local-engine list" => service.LocalEngineList(token),
            "tool-library list" or "tool-library search" or "tool-library manage" or "tool-library get" or "compatibility search"
                => ToolLibraryCli.Execute(service, options, token),
            "issue-proposal prepare" or "issue-proposal submit" or "issue-proposal list" or "issue-proposal show" or "issue-proposal revise"
                => IssueProposalCli.Execute(service.IssueProposals, options, token),
            "local-engine preflight" => LocalEngineCli.Preflight(options, token),
            "local-engine dry-run" => service.DryRunLocalEngine(input,
                options.Proposal ?? LocalEngineCli.ReadProposalFile(options.Get("--proposal")!, token, dryRun: true),
                options.Number("--sample-limit") ?? 10, token),
            "local-engine verify-oracle" => VerifyOracle(service, input, options, token),
            "local-engine propose" => service.LocalEnginePropose(input, options.Get("--project")!,
                options.Proposal ?? LocalEngineCli.ReadProposalFile(options.Get("--proposal")!, token), token),
            "local-engine withdraw" => service.LocalEngineWithdraw(input, token),
            _ when options.IsLocalEngineManagement && managementRoot != null => LocalEngineCli.Manage(managementRoot, options, token),
            _ when options.IsTelemetry && managementRoot != null => await TelemetryCli.RunAsync(managementRoot, options, token),
            _ => throw new ArgumentException("未知命令。运行 capabilities 查看支持的操作。")
        };
    }

    private static AgentResult VerifyOracle(AgentCommands service, string input, CommandLine options, CancellationToken token)
    {
        var request = options.OracleRequest ?? LocalEngineCli.ReadOracleRequestFile(options.Get("--request")!, token);
        return service.VerifyOracleLocalEngine(input, request.Spec, request.Cases, token);
    }

    private sealed class StderrProgress(InvocationRecord? record) : IProgress<WorkProgress>
    {
        private readonly Stopwatch interval = Stopwatch.StartNew();
        private readonly object gate = new();
        private string lastStage = "";

        public void Report(WorkProgress update)
        {
            lock (gate)
            {
                if (update.Stage == lastStage && interval.ElapsedMilliseconds < 1000) return;
                lastStage = update.Stage;
                interval.Restart();
                string line = update.Total > 0
                    ? $"{update.Stage} {update.Current}/{update.Total} {update.Message}"
                    : $"{update.Stage} {update.Message}";
                Console.Error.WriteLine(line);
                record?.Message(line);
            }
        }
    }
}
