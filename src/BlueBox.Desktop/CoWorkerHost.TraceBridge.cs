using System.IO;
using BlueBox.Core;

namespace BlueBox.Desktop;

internal sealed partial class CoWorkerHost
{
    private CoTraceHost? traceHost;
    private string? traceAvailabilityError;
    internal string? TraceAvailabilityError => traceAvailabilityError;
    internal CoTraceLimits? TraceLimits => traceHost?.Limits;
    internal string? TracePreparationFailure { get; set; }

    private void InitTraceHost(string? traceDir, CoTraceLimits? traceLimits)
    {
        if (disabled) { traceAvailabilityError = "isolation-unavailable"; return; }
        if (traceDir == null && fixture) { traceAvailabilityError = "trace-unavailable"; return; }
        try
        {
            traceDir ??= Path.Combine(AppContext.BaseDirectory, "tools", "co-trace");
            traceHost = new CoTraceHost(traceDir, root, traceLimits);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            traceAvailabilityError = "trace-unavailable";
        }
    }

    public async Task<CoTaskOutput> ExecuteTraceAsync(string callId, CoTracePlan plan, CoTraceLimits limits, CancellationToken token)
    {
        static CoTaskOutput Failed(string code) => new(false, 0, 0, CoTraceContract.Action, FailureCode: code);
        CancellationTokenSource cancellation;
        CoTraceHost host;
        lock (consentGate)
        {
            if (disposed) return Failed("cancelled");
            if (grant == null) return Failed("profile-consent-required");
            if (traceHost == null) return Failed(traceAvailabilityError ?? "trace-unavailable");
            host = traceHost;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, grant.Token);
        }
        using (cancellation)
        {
            var result = await host.RunAsync(plan, limits, cancellation.Token).ConfigureAwait(false);
            return new CoTaskOutput(result.Ok, Bytes: 0, Files: 0, ArtifactIdentity: CoTraceContract.Action,
                FailureCode: result.Ok ? null : CoTraceHost.SafeStageCode(result.Detail) ?? result.Code) { TraceReport = result.Report };
        }
    }
}
