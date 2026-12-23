using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

public static class PluginStates
{
    public const string Active = "active";
    public const string Disabled = "disabled";
    public const string Failed = "failed";
}

public static class PluginReasonCodes
{
    public const string Ready = "READY";
    public const string ManifestMissing = "PLUGIN_MANIFEST_MISSING";
    public const string ManifestInvalid = "PLUGIN_MANIFEST_INVALID";
    public const string IdMismatch = "PLUGIN_ID_MISMATCH";
    public const string UnsafePath = "PLUGIN_UNSAFE_PATH";
    public const string IntegrityFailed = "PLUGIN_INTEGRITY_FAILED";
    public const string AppVersionUnsupported = "APP_VERSION_UNSUPPORTED";
    public const string EntryInvalid = "PLUGIN_ENTRY_INVALID";
    public const string EntryMissing = "PLUGIN_ENTRY_MISSING";
    public const string ProcessStartFailed = "PLUGIN_PROCESS_START_FAILED";
    public const string ProbeTimeout = "PLUGIN_PROBE_TIMEOUT";
    public const string ProbeFailed = "PLUGIN_PROBE_FAILED";
    public const string RiskConsentRequired = "PLUGIN_RISK_CONSENT_REQUIRED";
    public const string OperationFailed = "PLUGIN_OPERATION_FAILED";

    public static string DefaultMessage(string? reasonCode) => reasonCode switch
    {
        Ready => "插件状态正常。",
        ManifestMissing => "插件目录缺少清单文件 plugin.manifest.json。",
        ManifestInvalid => "插件清单格式无效，请检查 plugin.manifest.json。",
        IdMismatch => "插件目录名与清单中的 id 不一致。",
        UnsafePath => "插件目录包含符号链接或重解析点，无法加载。",
        IntegrityFailed => "插件文件完整性校验未通过。",
        AppVersionUnsupported => "当前蓝匣版本不满足该插件的兼容要求。",
        EntryInvalid => "插件入口配置无效或文件类型不受支持。",
        EntryMissing => "找不到插件声明的入口文件。",
        ProcessStartFailed => "插件试跑进程启动失败。",
        ProbeTimeout => "插件试跑超时，已中止进程。",
        ProbeFailed => "插件试跑失败，已保持停用。",
        RiskConsentRequired => "需先确认当前版本的风险提示后才能启用。",
        _ => "插件检查或启用失败。"
    };
}

public sealed record PluginDiagnostic
{
    public string ReasonCode { get; init; } = PluginReasonCodes.Ready;
    public string Stage { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Diagnostic { get; init; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ExitCode { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ElapsedMs { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorType { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DateTime OccurredUtc { get; init; }
}

public static class PluginDiagnosticsHelper
{
    public const int DefaultDiagnosticLimit = 4096;

    private static readonly Regex AnsiPattern = new(@"\x1b\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled | RegexOptions.NonBacktracking);
    private static readonly Regex SecretPattern = new(
        @"(?ix)(\b(?:api[_-]?key|authorization|cookie|password|secret|(?:access[_-]?|refresh[_-]?)?token|credential)[""']?\s*[:=]\s*(?:(?:bearer|basic)\s+)?)(?:""[^""\r\n]*""|'[^'\r\n]*'|[^\s,;}&]+)|(\bbearer\s+)[^\s,;}&]+|\bsk-[\w.-]{6,}",
        RegexOptions.Compiled | RegexOptions.NonBacktracking);
    private static readonly Regex UrlAuthPattern = new(@"([a-zA-Z][a-zA-Z0-9+.-]*://)[^/\s@]+@", RegexOptions.Compiled | RegexOptions.NonBacktracking);
    private static readonly Regex ControlCharsPattern = new(@"[\x00-\x08\x0b-\x1f\x7f]", RegexOptions.Compiled | RegexOptions.NonBacktracking);

    public static string SanitizeText(string? raw, int maxChars = DefaultDiagnosticLimit)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string text = AnsiPattern.Replace(raw, "");
        text = SecretPattern.Replace(text, m =>
        {
            string prefix = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : "";
            return prefix + "[REDACTED]";
        });
        text = UrlAuthPattern.Replace(text, "$1[REDACTED]@");
        text = ControlCharsPattern.Replace(text, "").Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        return BoundText(text, maxChars);
    }

    public static string BoundText(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        string marker = $"\n[已截断：原始共 {text.Length} 字符]\n";
        if (maxChars <= marker.Length) return marker[..Math.Max(0, maxChars)];
        int kept = maxChars - marker.Length;
        int head = kept / 2;
        int tail = kept - head;
        return string.Concat(text.AsSpan(0, head), marker, text.AsSpan(text.Length - tail));
    }

    public static PluginDiagnostic Create(
        string reasonCode,
        string stage,
        string? summary = null,
        string? diagnostic = null,
        int? exitCode = null,
        double? elapsedMs = null,
        string? errorType = null)
    {
        string finalSummary = string.IsNullOrWhiteSpace(summary)
            ? PluginReasonCodes.DefaultMessage(reasonCode)
            : SanitizeText(summary, 512);
        string finalDiag = SanitizeText(string.IsNullOrWhiteSpace(diagnostic) ? finalSummary : diagnostic);
        return new PluginDiagnostic
        {
            ReasonCode = reasonCode,
            Stage = stage,
            Summary = finalSummary,
            Diagnostic = finalDiag,
            ExitCode = exitCode,
            ElapsedMs = elapsedMs is double ms ? Math.Round(ms, 1) : null,
            ErrorType = errorType,
            OccurredUtc = DateTime.UtcNow
        };
    }

    public static PluginDiagnostic FromException(
        Exception error,
        string reasonCode,
        string stage,
        string? summary = null)
    {
        var chain = new StringBuilder();
        Exception? current = error;
        int depth = 0;
        while (current is not null && depth < 8)
        {
            if (depth > 0) chain.Append("\nCaused by ");
            chain.Append(current.GetType().Name).Append(": ").Append(current.Message);
            current = current.InnerException;
            depth++;
        }
        return Create(
            reasonCode,
            stage,
            summary ?? PluginReasonCodes.DefaultMessage(reasonCode),
            chain.ToString(),
            errorType: error.GetType().Name);
    }

    public static string FormatCopyableReport(
        string pluginId,
        string? pluginName,
        string? version,
        PluginDiagnostic diagnostic)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"插件：{pluginName ?? pluginId} ({pluginId}) v{version ?? "0.0.0"}");
        sb.AppendLine($"状态：失败");
        sb.AppendLine($"原因码：{diagnostic.ReasonCode}");
        if (!string.IsNullOrWhiteSpace(diagnostic.Stage))
            sb.AppendLine($"阶段：{diagnostic.Stage}");
        if (diagnostic.ExitCode is int code)
            sb.AppendLine($"退出码：{code}");
        if (diagnostic.ElapsedMs is double ms)
            sb.AppendLine($"耗时：{ms:F1} ms");
        if (!string.IsNullOrWhiteSpace(diagnostic.ErrorType))
            sb.AppendLine($"异常类型：{diagnostic.ErrorType}");
        sb.AppendLine($"摘要：{diagnostic.Summary}");
        if (!string.IsNullOrWhiteSpace(diagnostic.Diagnostic))
        {
            sb.AppendLine("诊断详情：");
            sb.AppendLine(diagnostic.Diagnostic);
        }
        return sb.ToString().TrimEnd();
    }
}
