using System.Reflection;
using System.Text.Json;

namespace BlueBox.Core;

/// <summary>Canonical resource names and bounded, read-only routing for on-demand agent guidance.</summary>
public static class AgentGuideCatalog
{
    public const string ProjectSchemaUri = "bluebox://skill/references/project_schema.md";
    public const string OrganizeRulesUri = "bluebox://skill/references/organize_rules.md";
    public const string SandboxHxv4Uri = "bluebox://skill/references/sandbox_hxv4_guide.md";
    public const string SandboxTraceUri = "bluebox://skill/references/sandbox_trace_guide.md";
    public const string FailureAttributionUri = "bluebox://skill/references/failure_attribution.md";
    public const string IssueAndIntakeUri = "bluebox://skill/references/issue_and_intake_guide.md";

    public static IReadOnlyList<string> NewReferenceUris { get; } = Array.AsReadOnly<string>(
        [SandboxHxv4Uri, SandboxTraceUri, FailureAttributionUri, IssueAndIntakeUri]);
    public static IReadOnlyList<string> AllReferenceUris { get; } = Array.AsReadOnly<string>(
        [OrganizeRulesUri, ProjectSchemaUri, .. NewReferenceUris]);

    public static string ForHint(string reason, string tool) => reason switch
    {
        "issue-feedback" or "only-if-staged" or "unmapped-external-assets" or "project-correction" or
            "script-evidence" or "voice-evidence" or "image-evidence" or "audio-range" => IssueAndIntakeUri,
        "unconfirmed-overlay" or "confirm-source-before-local-engine" => SandboxTraceUri,
        _ => FailureAttributionUri
    };

    public static string? ForOutcome(string command, int exitCode, string? failureReason, object? data)
    {
        bool co = command.StartsWith("co ", StringComparison.Ordinal);
        // Co replies arrive as an already serialized JsonElement. Do not serialize the
        // potentially large result again, including on the normal success path.
        var json = data is JsonElement element ? element : default;
        if (exitCode == 0 && failureReason == null)
        {
            if (command == "local-engine propose")
                return HasSubmissionPreflight(data, json) ? FailureAttributionUri : null;
            if (!co) return null;

            var step = Field(json, "step");
            var trace = Field(step, "traceReport");
            var emu = Field(step, "emuReport");
            string? stop = Text(trace, "stopReason");
            string? stepState = Text(step, "state");
            string? stepReason = Text(step, "reason");
            // "exited" is the native probe's normal exit code.
            if (trace.ValueKind == JsonValueKind.Object &&
                (stepState == "failed" || (!string.IsNullOrEmpty(stop) &&
                    stop is not ("completed" or "process-exited" or "exited" or "timeout" or "max-events"))))
                return SandboxTraceUri;
            if (emu.ValueKind == JsonValueKind.Object && (stepState == "failed" ||
                Field(emu, "ok").ValueKind == JsonValueKind.False || Text(emu, "stopReason") is { } emuStop && emuStop != "returned"))
                return SandboxTraceUri;

            var task = Field(json, "task");
            var commit = Field(task, "hxCommit");
            string? failedStage = Text(commit, "failedStage");
            if (Text(commit, "preflightState") == "disk-space-low" ||
                Text(commit, "errorCategory") == "disk-space-low" ||
                (!string.IsNullOrEmpty(failedStage) && failedStage != "none") ||
                Text(task, "publicationState") == "published-pending-registration")
                return FailureAttributionUri;

            var compose = Field(step, "hxCompose");
            if (Text(compose, "status") is "ambiguous-catalog" or "partial" ||
                Flag(compose, "selectionRequired") || Flag(compose, "quotaBlocked") ||
                Text(Field(step, "hxExtract"), "status") == "partial" ||
                Text(Field(step, "hxPipeline"), "status") == "partial" || stepReason == "partial")
                return SandboxHxv4Uri;

            if (stepState == "failed")
                return Text(step, "toolId") == CoEmuContract.Action || IsTraceBoundary(stepReason) ? SandboxTraceUri : FailureAttributionUri;

            string? taskState = Text(task, "state");
            string? taskReason = Text(task, "reason");
            if (taskState is "stopped" or "expired" or "invalidated" or "rejected" or "denied" ||
                (!string.IsNullOrEmpty(taskReason) &&
                 taskReason is not ("active" or "completed" or "finished" or "pending" or "ok" or "none")))
                return IsTraceBoundary(taskReason) ? SandboxTraceUri : FailureAttributionUri;

            return null;
        }

        if (co)
        {
            var step = Field(json, "step");
            return Text(step, "toolId") == CoEmuContract.Action || Field(step, "emuReport").ValueKind == JsonValueKind.Object ||
                IsTraceBoundary(failureReason) || IsTraceBoundary(Text(json, "code")) ||
                IsTraceBoundary(Text(step, "reason")) || IsTraceBoundary(Text(Field(step, "traceReport"), "stopReason"))
                ? SandboxTraceUri : FailureAttributionUri;
        }
        if (exitCode == 2 && failureReason == null &&
            command is "ingest" or "patch" or "voice-align" or "issue-proposal prepare" or "issue-proposal submit" or "issue-proposal revise")
            return IssueAndIntakeUri;
        return FailureAttributionUri;
    }

    private static bool HasSubmissionPreflight(object? data, JsonElement json)
    {
        if (data is JsonElement) return HasValue(Field(json, "submissionPreflight"));
        // The local-engine proposal result is an anonymous object. Inspect only the
        // diagnostic property, never enumerate the proposal or serialize its payload.
        if (data == null) return false;
        try
        {
            var type = data.GetType();
            var property = type.GetProperty("submissionPreflight", BindingFlags.Public | BindingFlags.Instance)
                ?? type.GetProperty("SubmissionPreflight", BindingFlags.Public | BindingFlags.Instance);
            object? value = property?.GetValue(data);
            return value switch
            {
                null or false => false,
                true => true,
                JsonElement field => HasValue(field),
                string text => !string.IsNullOrWhiteSpace(text),
                ValueType => false,
                _ => true
            };
        }
        catch (Exception e) when (e is TargetInvocationException or AmbiguousMatchException or MemberAccessException or MethodAccessException)
        {
            return false;
        }
    }

    private static bool HasValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False or JsonValueKind.Number => false,
        JsonValueKind.Object => value.EnumerateObject().MoveNext(),
        JsonValueKind.Array => value.GetArrayLength() > 0,
        JsonValueKind.String => !string.IsNullOrWhiteSpace(value.GetString()),
        JsonValueKind.True => true,
        _ => false
    };

    private static bool IsTraceBoundary(string? code) => code != null &&
        (code.StartsWith("launch-failed-", StringComparison.Ordinal) ||
         code.StartsWith("host-launch-failed-", StringComparison.Ordinal) ||
         code.StartsWith("target-exit-", StringComparison.Ordinal) ||
         code.StartsWith("trace-", StringComparison.Ordinal) ||
         code.StartsWith("emu-", StringComparison.Ordinal) ||
         code is "temp-budget-exceeded" or "initial-breakpoint-missing" or "arch-mismatch" or
             "executable-missing" or "target-unhandled-exception" or "pin-failed" or "invalid-sid" or "access-denied");

    private static JsonElement Field(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var field) ? field : default;

    private static string? Text(JsonElement node, string name) =>
        Field(node, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;

    private static bool Flag(JsonElement node, string name) => Field(node, name).ValueKind == JsonValueKind.True;
}
