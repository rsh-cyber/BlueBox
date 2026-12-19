using System.Text.Json;

namespace BlueBox.Core;

// Relative names belong only to the local package picker. Never put these objects into a proposal or telemetry.
public sealed record IssuePackageChoice(string Source, string Reason)
{
    public override string ToString() => $"{Source}  ·  {IssueProposalRouting.SelectionLabel(Reason)}";
}

public static partial class IssueProposalRouting
{
    public static bool NameIndexFailure(PackageCoverage row) =>
        !row.Attempted && NameIndexFailure(row.Format, row.Warning);

    internal static bool NameIndexFailure(string? format, string? warning) =>
        format?.StartsWith("XP3", StringComparison.OrdinalIgnoreCase) == true && warning != null &&
        (warning.Contains("未找到通过结构校验的索引配置", StringComparison.Ordinal) ||
         warning.Contains("名称索引尚未验真", StringComparison.Ordinal) ||
         warning.Contains("名称索引校验失败", StringComparison.Ordinal) ||
         warning.Contains("索引区块声明无效", StringComparison.Ordinal) ||
         warning.Contains("索引区块类型冲突", StringComparison.Ordinal));

    public static string PackageReason(PackageCoverage row) => PackageReason(row.Attempted, row.DirectoryReadable,
        row.DirectoryIsPartial, NameIndexFailure(row), Math.Max(row.RejectedEntries, row.ObservedRejectedEntries),
        row.Xp3Protection?.Status == "profile-unverified", row.Unexported > row.ExistingNotVerified,
        row.Diagnostics is { Length: > 0 });

    internal static string PackageReason(bool? attempted, bool? readable, bool partial, bool indexFailed,
        long rejected, bool profile, bool gap, bool diagnostics) =>
        indexFailed ? "name-index" : readable == false ? "directory-unreadable" :
        attempted == false && rejected > 0 ? "directory-blocked" : partial ? "directory-partial" :
        profile ? "profile-unverified" : rejected > 0 || diagnostics ? "entry-review" :
        gap && attempted != false ? "missing-output" : "review";

    public static int PackagePriority(string reason, string? role) =>
        (role == "peripheral" ? 10 : 0) + (reason switch
        {
            "name-index" => 0, "directory-blocked" => 1, "directory-unreadable" => 2,
            "directory-partial" => 3, "profile-unverified" => 4, "entry-review" => 5,
            "missing-output" => 6, _ => 7
        });

    public static string SelectionLabel(string reason) => reason switch
    {
        "name-index" => "名称索引未通过", "directory-blocked" => "目录成员受阻",
        "directory-unreadable" => "目录不可读", "directory-partial" => "目录不完整",
        "profile-unverified" => "配置未验证", "entry-review" => "成员处理待查",
        "missing-output" => "有未导出记录", _ => "查阅记录"
    };

    public static string? PackageId(string? source) =>
        Relative(source) is { } relative ? IssueProposalEvidence.Hash(relative.ToUpperInvariant()) : null;

    internal static string? Relative(string? source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > 4096 || source.Contains(':') || source.Any(char.IsControl)) return null;
        var relative = source.Replace('\\', '/');
        return relative.Split('/').Any(part => part is "" or "." or "..") ? null : relative;
    }

    public static IReadOnlyList<IssuePackageChoice> PackageChoices(JsonElement report) =>
        IssueProposalEvidence.Targets(report).Select(t => new IssuePackageChoice(t.Source, t.Reason)).ToArray();
}

internal static partial class IssueProposalEvidence
{
    internal sealed record Target(JsonElement Row, string Group, string Source, string Reason);

    internal static IEnumerable<Target> Targets(JsonElement report)
    {
        if (Text(report, "command") is not ("extract" or "diagnose" or "scan")) yield break;
        var data = Field(report, "data");
        foreach (var (rows, group) in new[] { (Field(Field(data, "packages"), "coverage"), "source"),
            (Field(data, "packageCoverage"), "package") })
        {
            if (rows.ValueKind != JsonValueKind.Array) continue;
            foreach (var row in rows.EnumerateArray())
            {
                if (IssueProposalRouting.Relative(Text(row, "source")) is not { } source ||
                    Field(row, "temporary").ValueKind == JsonValueKind.True ||
                    Text(row, "sourceRole") is "temporary" or "unknown" or "auxiliary" ||
                    Text(row, "format") is null or "" or "待识别封包" or LocalEngineFallback.Format) continue;
                bool? Flag(string name) => Field(row, name).ValueKind switch
                {
                    JsonValueKind.True => true, JsonValueKind.False => false, _ => null
                };
                var reason = IssueProposalRouting.PackageReason(Flag("attempted"), Flag("directoryReadable"),
                    Flag("directoryIsPartial") == true, Flag("attempted") == false &&
                    IssueProposalRouting.NameIndexFailure(Text(row, "format"), Text(row, "warning")),
                    Count(Field(row, "rejectedEntries")) ?? 0, Text(Field(row, "xp3Protection"), "status") == "profile-unverified",
                    Count(Field(row, "unexported")) > (Count(Field(row, "existingNotVerified")) ?? 0),
                    Field(row, "diagnostics") is { ValueKind: JsonValueKind.Array } steps && steps.GetArrayLength() > 0);
                yield return new(row, group, source, reason);
            }
        }
    }

    // The v1 receiver accepts only a fixed vocabulary. These typed entry rows use role + index as
    // their identity, with the first package row in the corresponding group as the target.
    private static void CaptureTarget(Target target, JsonElement data, bool manual, Dictionary<string, int> positions,
        Action<string, string> add)
    {
        static string? Digest(string? value) =>
            value is { Length: 64 } && value.All(char.IsAsciiHexDigit) ? value.ToLowerInvariant() : null;
        string Entry(string role, string index)
        {
            int id = positions.GetValueOrDefault("entry") + 1;
            positions["entry"] = id;
            string prefix = $"entry{id}.";
            add(prefix + "role", role);
            add(prefix + "index", index);
            return prefix;
        }

        var prefix = Entry("target-" + target.Group, IssueProposalRouting.PackageId(target.Source)!);
        add(prefix + "reasonCode", target.Reason);
        add(prefix + "diagnosticCode", manual ? "user-selected" : "priority-selected");
        string? digest = Digest(Text(target.Row, "sourceSha256")) ?? Digest(Text(target.Row, "packageSha256"));
        Entry("content-sha256", digest ?? "unknown");
        var release = Text(data, "edition") ?? Text(target.Row, "edition");
        Entry("edition", release is "DLsite" or "Steam" or "DMM" or "retail" or "disc" ? release : "unknown");
        var extraction = Field(data, "extractionSource");
        var runs = Field(extraction, "runs");
        var runtime = runs.ValueKind == JsonValueKind.Array && runs.GetArrayLength() > 0 ? runs[runs.GetArrayLength() - 1]
            : Field(data, "runtime");
        string extractor = Entry("extractor", Digest(Text(runtime, "coreSha256")) ?? "unknown");
        if (Text(extraction, "operation") is "extract" or "diagnostic-attempt" or "ingest")
            add(extractor + "reader", Text(extraction, "operation")!);
        if (Text(runtime, "coreVersion") is { } version && TelemetrySanitizer.IsIssueVersion(version))
            add(extractor + "format", version);
        if (Field(runtime, "blindTest").ValueKind is JsonValueKind.True or JsonValueKind.False)
            add(extractor + "sourceRole", Field(runtime, "blindTest").GetBoolean() ? "blind-test" : "standard");
        if (runs.ValueKind == JsonValueKind.Array)
            add(extractor + "directoryEntries", runs.GetArrayLength().ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static Target? ChooseTarget(JsonElement report, string? requested)
    {
        if (requested == null)
            return Targets(report).Where(t => t.Reason != "review")
                .OrderBy(t => IssueProposalRouting.PackagePriority(t.Reason, Text(t.Row, "sourceRole")))
                .ThenByDescending(t => Math.Max(Count(Field(t.Row, "rejectedEntries")) ?? 0,
                    Count(Field(t.Row, "unexported")) ?? 0)).FirstOrDefault();
        bool exact = requested.StartsWith("./", StringComparison.Ordinal) || requested.StartsWith(".\\", StringComparison.Ordinal);
        var target = IssueProposalRouting.Relative(exact ? requested[2..] : requested) ??
            throw new ArgumentException("请选择报告内的相对封包名。");
        var matches = Targets(report).Where(t => t.Source.Equals(target, StringComparison.OrdinalIgnoreCase) ||
            !exact && !target.Contains('/') && Path.GetFileName(t.Source).Equals(target, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length switch
        {
            1 => matches[0],
            0 => throw new ArgumentException("报告中没有这个官方来源。请核对相对封包名和完整逐包记录。陌生引擎请用本机引擎。"),
            _ => throw new ArgumentException("报告中有同名来源。请选择带子目录的相对封包名。")
        };
    }
}
