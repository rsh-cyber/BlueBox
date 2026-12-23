using System.IO;
using BlueBox.Core;

namespace BlueBox.Desktop;

internal sealed partial class CoWorkerHost
{
    private CoEmuHost? emuHost;
    internal string? EmuAvailabilityError { get; private set; }
    internal CoEmuLimits? EmuLimits => emuHost?.Limits;
    internal string? EmuPreparationFailure { get; set; }

    private void InitEmuHost(string? emuDir, CoEmuLimits? emuLimits)
    {
        if (disabled) { EmuAvailabilityError = "isolation-unavailable"; return; }
        if (emuDir == null && fixture) { EmuAvailabilityError = "component-unavailable"; return; }
        try
        {
            emuDir ??= Path.Combine(AppContext.BaseDirectory, "tools", "co-emu");
            emuHost = new CoEmuHost(emuDir, root, emuLimits);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException)
        {
            EmuAvailabilityError = "component-unavailable";
        }
    }

    public async Task<CoTaskOutput> ExecuteEmuAsync(string callId, CoEmuPlan plan, CoEmuLimits limits,
        CoEmuRequestSpec request, CancellationToken token)
    {
        static CoTaskOutput Failed(string code) => new(false, 0, 0, CoEmuContract.Action, FailureCode: code);
        CoEmuHost host;
        CancellationTokenSource cancellation;
        lock (consentGate)
        {
            if (disposed) return Failed("cancelled");
            if (emuHost == null) return Failed(EmuAvailabilityError ?? "component-unavailable");
            if (grant == null) return Failed("profile-consent-required");
            host = emuHost;
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, grant.Token);
        }
        using (cancellation)
        {
            var result = await host.RunAsync(plan, limits, request, cancellation.Token).ConfigureAwait(false);
            return new CoTaskOutput(result.Ok, 0, 0, CoEmuContract.Action,
                FailureCode: result.Ok ? null : result.Code) { EmuReport = result.Report };
        }
    }
}
