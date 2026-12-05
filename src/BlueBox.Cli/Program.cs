using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Cli;

internal static class Program
{
    internal sealed record ErrorDetail(string Type, string Message);
    internal sealed record Envelope(int SchemaVersion, string Command, bool Ok, int ExitCode, object? Data,
        IReadOnlyList<string> Warnings, ErrorDetail? Error);

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.FirstOrDefault() == UpdateManifestSigner.Argument)
            return UpdateManifestSigner.Run(args);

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
            return await new McpServer(input, output, new AgentCommands(AppContext.BaseDirectory)).RunAsync();
        }
        bool pretty = args.Contains("--pretty", StringComparer.Ordinal);
        bool quiet = args.Contains("--quiet", StringComparer.Ordinal);
        string command = "";
        string? report = null;
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        Envelope envelope;
        try
        {
            var options = CommandLine.Parse(args, ref command);
            var service = new AgentCommands(AppContext.BaseDirectory);
            bool mutates = command is "extract" or "decode" or "organize" or "ingest" or "patch" or "rollback";
            string? validatedReport = null;
            if (options.Get("--output-json") is {} path)
            {
                validatedReport = AgentCommands.ReportDestination(path, mutates, options.Get("--output"), options.Input,
                    options.Get("--exclude-source-list"), options.Get("--reader-plan"), options.Get("--rules"),
                    options.Get("--project"), options.Get("--manifest"), options.Get("--source-root"), options.Get("--patch"));
                if (command != "workspace")
                {
                    service.CheckPortableReportTarget(validatedReport);
                    if (!mutates) report = validatedReport;
                }
            }
            var result = await Execute(service, options, validatedReport, quiet ? null : new StderrProgress(), cancellation.Token);
            report = validatedReport;
            envelope = new(1, command, true, result.ExitCode, result.Data, result.Warnings ?? [], null);
        }
        catch (Exception error)
        {
            envelope = Failure(command, error);
        }
        finally { Console.CancelKeyPress -= cancel; }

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
        if (!quiet && envelope.Error is {} issue) Console.Error.WriteLine(issue.Message);
        using var stdout = Console.OpenStandardOutput();
        await stdout.WriteAsync(bytes);
        return envelope.ExitCode;
    }

    internal static Envelope Failure(string command, Exception error) =>
        new(1, command, false, error is ArgumentException ? 1 : 3, null, [],
            new(error.GetType().Name, error is OperationCanceledException ? "操作已取消。" : error.Message));

    private static byte[] Serialize(Envelope envelope, bool pretty)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(envelope, pretty ? DataJson.Options : DataJson.LineOptions);
        Array.Resize(ref json, json.Length + 1);
        json[^1] = (byte)'\n';
        return json;
    }

    internal static async Task<AgentResult> Execute(AgentCommands service, CommandLine options, string? report,
        IProgress<WorkProgress>? progress, CancellationToken token)
    {
        string input = options.Input ?? "";
        string? exclude = options.Get("--exclude-source-list"), reader = options.Get("--reader-plan");
        var projectOptions = new ProjectCommandOptions(options.Get("--rules"), options.Has("--register"), options.Get("--settings-path"), report);
        return options.Name switch
        {
            "capabilities" => service.Capabilities(),
            "workspace" => service.Workspace(projectOptions.SettingsPath, report),
            "db query" => service.Query(options.Get("--engine"), options.Get("--ext"), options.Get("--magic"), options.Has("--stats")),
            "rules export" => service.Rules(projectOptions.RulesPath, options.Get("--project")),
            "inspect" => service.Inspect(input, options.Number("--max-files") ?? 20_000, options.Number("--depth") ?? 10,
                options.Has("--hash"), progress, token),
            "scan" => service.Scan(input, exclude, reader, progress, token),
            "extract" => await service.ExtractAsync(input, options.Get("--output")!, !options.Has("--no-compose"),
                options.Number("--entrance"), exclude, reader, !options.Has("--no-semantic"), progress, token, projectOptions),
            "decode" => service.Decode(input, options.Get("--output")!, options.Get("--format") ?? "auto", token),
            "diagnose" => service.Diagnose(input, options.Number("--sample-limit") ?? 5, token),
            "organize" => service.Organize(input, options.Has("--parse-text"), progress, token, projectOptions),
            "ingest" => service.Ingest(input, options.Get("--output")!, options.Get("--manifest"), options.Get("--title"),
                options.Get("--engine"), options.Get("--source-root"), !options.Has("--no-decode"), options.Has("--save-rules"),
                projectOptions, progress, token),
            "patch" => service.Patch(input, options.Get("--patch")!, !options.Has("--no-decode"), projectOptions, token),
            "rollback" => service.Rollback(input, options.Get("--snapshot"), projectOptions, token),
            _ => throw new ArgumentException("未知命令。运行 capabilities 查看支持的操作。")
        };
    }

    private sealed class StderrProgress : IProgress<WorkProgress>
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
                Console.Error.WriteLine(update.Total > 0
                    ? $"{update.Stage} {update.Current}/{update.Total} {update.Message}"
                    : $"{update.Stage} {update.Message}");
            }
        }
    }
}
