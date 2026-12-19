using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public static class AgentEvidence
{
    private sealed record ExternalStatement(string ScriptSha256, string Status, long ElapsedMs, int? HostExitCode = null,
        long? ApprovalWaitMs = null, long? ProcessedBytes = null, int? Observations = null, string? OutputSha256 = null,
        bool TerminationConfirmed = false, string? ExecutionKind = null, string? Purpose = null,
        string[]? DependencySha256 = null, string[]? InputSha256 = null, string[]? OutputsSha256 = null,
        string? StopReason = null);

    // JSON belongs in a file. Avoid path validation errors containing a command-line payload.
    public static bool IsInlineStatement(string value)
    {
        var trimmed = value.AsSpan().Trim();
        return trimmed.IsEmpty || trimmed[0] == '{' || (trimmed[0] == '[' && trimmed[^1] == ']') ||
            trimmed.IndexOfAny('"', '\r', '\n') >= 0;
    }

    public static AgentResult External(string path) => External(path, null, null);

    public static AgentResult External(string path, string? scriptFile, string? manifestFile)
    {
        if (IsInlineStatement(path))
            throw new ArgumentException("--record-external 需要 JSON 文件路径。请先将声明保存到文件，盲测请保存在本轮 work 目录。");
        using var input = OpenStatement(path);
        if (input.Length is < 2 or > 8192) throw new ArgumentException("外部回执只接受 8 KiB 以内的简短 JSON。");
        ExternalStatement statement;
        try
        {
            statement = JsonSerializer.Deserialize<ExternalStatement>(input, new JsonSerializerOptions(DataJson.LineOptions)
            {
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
                RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
                PropertyNameCaseInsensitive = false, MaxDepth = 3
            }) ?? throw new JsonException();
        }
        catch (JsonException) { throw new ArgumentException("外部回执需要 scriptSha256、status 和 elapsedMs，不接受脚本正文或未声明的字段。"); }
        static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
        static bool ValidList(string[]? hashes) => hashes == null || hashes.Length <= 16 && hashes.All(Digest) &&
            hashes.Distinct(StringComparer.OrdinalIgnoreCase).Count() == hashes.Length;
        if (!ValidList(statement.DependencySha256) || !ValidList(statement.InputSha256) || !ValidList(statement.OutputsSha256))
            throw new ArgumentException("依赖、输入和输出指纹每组最多 16 个不同的 SHA-256。");
        if (statement.ExecutionKind is not (null or "file" or "interactive") ||
            statement.Purpose is not (null or "inspect" or "extract" or "decode" or "verify" or "ingest" or "other") ||
            statement.StopReason is not (null or "timeout" or "permission" or "unsupported" or "cancelled" or "error" or "no-progress" or "other"))
            throw new ArgumentException("外部回执的执行方式、任务用途或停止原因不受支持。");
        if (!Digest(statement.ScriptSha256) || statement.OutputSha256 != null && !Digest(statement.OutputSha256) ||
            statement.ElapsedMs < 0 || statement.ApprovalWaitMs < 0 || statement.ProcessedBytes < 0 || statement.Observations < 0 ||
            statement.Status is not ("completed" or "failed" or "cancelled" or "running" or "unknown"))
            throw new ArgumentException("请核对外部回执的 SHA-256、计数和运行状态。");
        string status = statement.Status switch
        {
            "completed" when statement.HostExitCode != 0 || statement.StopReason != null => "unknown",
            "cancelled" when !statement.TerminationConfirmed => "unknown",
            _ => statement.Status
        };
        object? fileEvidence = null;
        if (scriptFile != null || manifestFile != null)
        {
            if (scriptFile == null || manifestFile == null || status != "completed" || statement.ExecutionKind == "interactive")
                throw new ArgumentException("文件核对仅适用于双文件齐备、声明完成且 hostExitCode 为 0 的脚本。");
            fileEvidence = Observe(scriptFile, manifestFile, statement);
        }
        return new(new { kind = "external-script", authority = "self-reported", independentlyVerified = false, status, fileEvidence,
            statement, scope = "仅登记宿主提供的运行声明，未执行脚本，未独立验证结果。" });
    }

    public static string ManifestPathKey(string path)
    {
        string canonical = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()) canonical = canonical.ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static object Observe(string script, string manifest, ExternalStatement declaration)
    {
        string scriptSha256, manifestSha256, manifestKey;
        try
        {
            if (BlindRoundPaths.Current is { } round)
            {
                round.CheckOutput(script, round.Work);
                round.CheckOutput(manifest, round.Staging);
            }
            script = AgentPaths.Input(script, false);
            manifest = AgentPaths.Input(manifest, false);
            AgentPaths.KeepDisjoint(script, manifest);
            using var code = File.OpenRead(script);
            using var json = File.OpenRead(manifest);
            if (code.Length is < 1 or > 8 * 1024 * 1024 || json.Length is < 2 or > 16 * 1024 * 1024)
                throw new ArgumentException();
            scriptSha256 = Convert.ToHexString(SHA256.HashData(code));
            manifestSha256 = Convert.ToHexString(SHA256.HashData(json));
            manifestKey = ManifestPathKey(manifest);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new ArgumentException("无法核对脚本与清单。请使用两个不同的普通文件，脚本不超过 8 MiB，清单不超过 16 MiB。盲测限定本轮 work 和 staging。");
        }
        if (!scriptSha256.Equals(declaration.ScriptSha256, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("脚本文件与 scriptSha256 不匹配，请保留实际运行版本。");
        if (!manifestSha256.Equals(declaration.OutputSha256, StringComparison.OrdinalIgnoreCase) &&
            !(declaration.OutputsSha256 ?? []).Contains(manifestSha256, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("清单文件与输出 SHA-256 不匹配。请登记本次修改和最终版本。");
        return new { scriptSha256, manifestSha256, manifestKey,
            scope = "只核对登记时脚本与清单的内容摘要，不证明脚本实际执行或产生该文件。" };
    }

    private static FileStream OpenStatement(string path)
    {
        try
        {
            if (BlindRoundPaths.Current is { } round) round.CheckOutput(path, round.Work);
            return File.OpenRead(AgentPaths.Input(path, directory: false));
        }
        catch (UnauthorizedAccessException)
        {
            throw new ArgumentException("没有读取外部回执的权限，请核对 JSON 文件路径与本轮工作目录。");
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or NotSupportedException)
        {
            throw new ArgumentException("外部回执无法打开。请传入已有 JSON 文件路径，盲测仅允许本轮 work 目录。");
        }
    }

    public static string ValidateReceiptDirectory(string path, IEnumerable<string?> inputs)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("--receipts 需要独立目录的绝对路径。");
        string directory = Path.TrimEndingDirectorySeparator(AgentPaths.Output(path, directory: true));
        if (Directory.GetParent(directory) == null) throw new ArgumentException("不能使用磁盘根目录留证。");
        new AgentCommands(AppContext.BaseDirectory).CheckPortableReportTarget(directory);
        if (BlindRoundPaths.Current is { } round)
        {
            if (round.RoundId == null || !directory.Equals(Path.Combine(round.Evidence, "receipts"), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("盲测请先绑定轮次，再传 --receipts auto。");
            round.VerifyBinding();
        }
        foreach (var input in inputs)
            if (!string.IsNullOrWhiteSpace(input)) AgentPaths.KeepDisjoint(AgentPaths.Output(input), directory);
        return directory;
    }
}

/// <summary>Cooperative cancellation only. Never handles or terminates external processes.</summary>
public sealed class ExplorationBudget : IProgress<WorkProgress>, IDisposable
{
    public const int SampleBytes = 1024 * 1024;
    public const int TrialSeconds = 15;
    public const int ProgressSeconds = 5;
    public const int IdleSeconds = 30;
    public static object Policy => new
    {
        sampleBytes = SampleBytes, trialSeconds = TrialSeconds, progressSeconds = ProgressSeconds, idleSeconds = IdleSeconds,
        appliesTo = "试探先用 1 MiB 或 15 秒，先到即停。有新增证据才扩大。完整提取、回归和授权等待另计。",
        externalJobs = "外部任务由宿主限时，每 5 秒记录进展。连续 30 秒无新进展先查询，只取消本轮获授权的任务。无终止回执记为未知。"
    };
    private readonly CancellationTokenSource stop;
    private readonly IProgress<WorkProgress>? target;
    private readonly TimeSpan idle;
    private readonly TimeSpan interval;
    private long lastReport;
    private string? stage;
    private long maximum = -1;
    public CancellationToken Token => stop.Token;

    public ExplorationBudget(CancellationToken token, IProgress<WorkProgress>? target)
        : this(token, target, TimeSpan.FromSeconds(IdleSeconds), TimeSpan.FromSeconds(ProgressSeconds)) { }

    internal ExplorationBudget(CancellationToken token, IProgress<WorkProgress>? target, TimeSpan idle, TimeSpan interval)
    {
        stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        this.target = target;
        this.idle = idle;
        this.interval = interval;
        stop.CancelAfter(idle);
    }

    public void Report(WorkProgress value)
    {
        if (Token.IsCancellationRequested) return;
        long now = Environment.TickCount64;
        bool changed = stage != value.Stage;
        if (changed || value.Current > maximum)
        {
            stage = value.Stage;
            maximum = value.Current;
            stop.CancelAfter(idle);
        }
        if (changed || now - lastReport >= interval.TotalMilliseconds || value.Total > 0 && value.Current == value.Total)
        {
            lastReport = now;
            target?.Report(value);
        }
    }

    public void Dispose() => stop.Dispose();
}
