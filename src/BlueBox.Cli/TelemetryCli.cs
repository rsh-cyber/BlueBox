using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Cli;

internal static class TelemetryCli
{
    internal static async Task<AgentResult> RunAsync(string portableRoot, CommandLine options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string settingsPath = options.Get("--settings-path") ?? UserSettingsStore.GetDefaultPath(portableRoot);
        var outbox = new TelemetryOutbox(portableRoot, settingsPath: settingsPath);
        var settings = new UserSettingsStore(settingsPath);
        switch (options.Name)
        {
            case "telemetry status":
                return Status(outbox, settings.Read());
            case "telemetry list":
                return new(new { events = outbox.ListPending() });
            case "telemetry show":
                string json = outbox.ReadPendingJson(options.Input!)
                    ?? throw new ArgumentException("找不到此待发送线索。");
                using (var document = JsonDocument.Parse(json))
                    return new(document.RootElement.Clone());
            case "telemetry export":
                return Export(portableRoot, outbox, options);
            case "telemetry clear":
                return new(new { cleared = outbox.ClearPending() });
            case "telemetry flush":
                var preferences = settings.Read();
                _ = TelemetryEndpoint.Resolve(preferences.TelemetryEndpointUrl);
                using (var relay = new TelemetryRelayClient(outbox))
                {
                    var flush = await relay.FlushAsync(preferences, explicitRequest: true, token: token);
                    if (flush.Status == "cancelled") throw new OperationCanceledException(token);
                    if (flush.Status == "outbox-error") throw new IOException("无法读取或更新遥测发件箱。");
                    int code = flush.Status != "completed" || flush.Dropped != 0 || flush.Deferred != 0 ? 2 : 0;
                    return new(flush, code);
                }
            default:
                throw new ArgumentException("未知遥测命令。");
        }
    }

    private static AgentResult Status(TelemetryOutbox outbox, UserSettings settings)
    {
        string? endpoint = null;
        try { endpoint = TelemetryEndpoint.Resolve(settings.TelemetryEndpointUrl).AbsoluteUri; }
        catch (ArgumentException) { }
        var summary = outbox.GetSummary();
        return new(new
        {
            enabled = settings.TelemetryEnabled,
            collectUnknownEngines = settings.TelemetryCollectUnknownEngines,
            collectExtractFailures = settings.TelemetryCollectExtractFailures,
            endpointUrl = endpoint,
            endpointValid = endpoint != null,
            hasCustomEndpoint = !string.IsNullOrEmpty(settings.TelemetryEndpointUrl),
            summary.PendingCount, summary.SentCount, summary.DroppedCount,
            summary.LastSentUtc, summary.LastAttemptUtc, summary.LastResult, summary.LastIssueNumber
        });
    }

    private static AgentResult Export(string portableRoot, TelemetryOutbox outbox, CommandLine options)
    {
        string destination = AgentCommands.ReportDestination(options.Input!, mutates: false, operationOutput: null);
        new AgentCommands(portableRoot).CheckPortableReportTarget(destination);
        new AgentCommands(AppContext.BaseDirectory).CheckPortableReportTarget(destination);
        LocalEngineCli.CheckSettingsReport(options, destination);
        return new(new { path = destination, exported = outbox.ExportPendingBundle(destination) });
    }
}
