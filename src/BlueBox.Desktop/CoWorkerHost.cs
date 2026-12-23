using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Desktop;

internal sealed record CoWorkerLimits(int TimeoutMs = 5000, long MemoryBytes = 67108864, long OutputBytes = 1048576,
    int OutputFiles = 16, long FreeDiskFloor = 67108864);

internal sealed record CoWorkerResult(bool Ok, string Code, int Value = 0, string IsolationMode = "none",
    int ProcessId = 0, long Bytes = 0, int Files = 0, string? Detail = null);

internal sealed partial class CoWorkerHost : ICoTaskExecutor, ICoHxExecutor, ICoTraceExecutor, ICoEmuExecutor, IDisposable
{
    private sealed record Reply(bool Ok, string Code, int Value);
    private static readonly JsonSerializerOptions RequestJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly CoWorkerImage image;
    private readonly CoWorkerLimits limits;
    private readonly string root;
    private readonly string? input;
    private readonly string? inputHash;
    private readonly bool fixture, disabled;
    private readonly object consentGate = new();
    private CancellationTokenSource? grant;
    private bool disposed;
    private int started, active, peak, registered;

    internal int ProfileRegistrationCount => Volatile.Read(ref registered);
    internal bool ProfileConsentGranted { get { lock (consentGate) return grant != null; } }

    internal int ActualProcessStartCount => Volatile.Read(ref started);
    internal int ActiveProcesses => Volatile.Read(ref active);
    internal int MaxConcurrentProcesses => Volatile.Read(ref peak);
    internal string IsolationMode => ActualProcessStartCount > 0 ? CoWorkerSandbox.IsolationMode : "none";
    internal string WorkerSha256 => image.Sha256;
    internal CoWorkerLimits Limits => limits;
    internal string? AvailabilityError => image.Error;
    internal event Action<int>? ProcessStarted;

    internal CoWorkerHost(string workerDir, string stagingRoot, string? approvedInput = null,
        CoWorkerLimits? limits = null, bool fixture = false, bool disableIsolation = false,
        bool allowCoWorkerAppContainerProfile = false, string? traceDir = null, CoTraceLimits? traceLimits = null,
        string? emuDir = null, CoEmuLimits? emuLimits = null)
    {
        this.fixture = fixture;
        disabled = disableIsolation;
        this.limits = limits ?? new();
        root = stagingRoot;
        image = new CoWorkerImage(workerDir, fixture);
        InitTraceHost(traceDir, traceLimits);
        InitEmuHost(emuDir, emuLimits);
        SetProfileConsent(allowCoWorkerAppContainerProfile);
        if (approvedInput != null)
        {
            input = CoWorkerImage.LocalPath(approvedInput);
            inputHash = SafeFiles.HashFile(input);
        }
    }

    internal void SetProfileConsent(bool allowed)
    {
        lock (consentGate)
        {
            if (disposed) return;
            if (allowed)
            {
                grant ??= new CancellationTokenSource();
                traceHost?.SetProfileConsent(true);
                emuHost?.SetProfileConsent(true);
            }
            else Revoke();
        }
    }

    private void Revoke()
    {
        traceHost?.SetProfileConsent(false);
        emuHost?.SetProfileConsent(false);
        grant?.Cancel();
        grant?.Dispose();
        grant = null;
        verifiedProfile = null;
        preparedProfile = null;
    }

    internal static void Recover(string stagingRoot) => CoWorkerStep.Recover(stagingRoot);

    public async Task<CoTaskOutput> ExecuteAsync(CoTaskCommand command, CancellationToken token)
    {
        string action = command.ToolId!;
        if (action is "mock-inspect" or "mock-verify")
            return await CoTaskPolicy.SimulatedExecutor.ExecuteAsync(command, token).ConfigureAwait(false);
        var result = await RunAsync(command.CallId!, action, value: command.Limit ?? 0, token: token).ConfigureAwait(false);
        return new(result.Ok, result.Bytes, result.Files, $"{action}-{command.Limit}", FailureCode: result.Ok ? null : result.Code);
    }

    internal async Task<CoWorkerResult> RunAsync(string callId, string action, string? probePath = null,
        int value = 0, CancellationToken token = default)
    {
        CancellationTokenSource cancellation;
        lock (consentGate)
        {
            if (disposed) return new(false, "cancelled");
            if (grant == null) return new(false, "profile-consent-required");
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, grant.Token);
        }
        using (cancellation)
            return await Task.Run(() => Run(callId, action, probePath, value, cancellation.Token)).ConfigureAwait(false);
    }

    private CoWorkerResult Run(string id, string action, string? probePath, int value, CancellationToken token,
        Derivation? derivation = null)
    {
        var limits = derivation == null ? this.limits : DeriveLimits;
        if ((action == CoHxPlan.Action) != (derivation != null) || derivation != null && fixture)
            return new(false, "out-of-scope");
        if (image.Error != null) return new(false, image.Error);
        if (disabled || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) || !Environment.Is64BitProcess)
            return new(false, "isolation-unavailable");
        if (limits is { TimeoutMs: <= 0 } or { MemoryBytes: <= 0 } or { OutputBytes: < 0 } or { OutputFiles: < 0 }
            or { FreeDiskFloor: < 0 } || !CoWorkerStep.ValidId(id) || value < 0 ||
            action is not ("echo" or "fail" or CoHxPlan.Action) && !(fixture && action is
                "timeout" or "crash" or "probe-read-file" or "probe-write-file" or "probe-connect-tcp" or
                "probe-spawn-child" or "probe-env" or "probe-profile-paths" or "alloc-memory" or "write-bytes" or "write-files") ||
            probePath != null && (!fixture || action is not ("probe-read-file" or "probe-write-file")))
            return new(false, "out-of-scope");

        int pid = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            string localRoot = CoWorkerImage.LocalPath(root);
            var drive = new DriveInfo(Path.GetPathRoot(localRoot)!);
            if (!drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                return new(false, "isolation-unavailable", Detail: "staging-requires-ntfs");
            byte[] bytes = image.OpenPinned();
            long free = drive.AvailableFreeSpace;
            if (free < limits.FreeDiskFloor || free - limits.FreeDiskFloor < bytes.Length ||
                free - limits.FreeDiskFloor - bytes.Length < limits.OutputBytes)
                return new(false, "disk-low");

            using var step = new CoWorkerStep(localRoot, id);
            using (var binary = new FileStream(step.Image, FileMode.CreateNew, FileAccess.Write)) binary.Write(bytes);
            using var pin = File.OpenRead(step.Image);
            if (Convert.ToHexString(SHA256.HashData(pin)) != image.Sha256) return new(false, "worker-invalid");
            if (derivation != null && drive.AvailableFreeSpace - limits.FreeDiskFloor - limits.OutputBytes <
                derivation.Data.Dll.Length + derivation.Input.Length) return new(false, "disk-low");
            using var dll = derivation == null ? null : CoWorkerStep.PinCopy(step.Bootstrap, derivation.Data.Dll);
            using var parameters = derivation == null ? null : CoWorkerStep.PinCopy(step.Input, derivation.Input);
            string path = probePath ?? "";
            if (probePath == null && action is "probe-read-file" or "probe-write-file")
            {
                if (input == null) return new(false, "out-of-scope");
                using var source = File.OpenRead(CoWorkerImage.LocalPath(input));
                // Only the small approved test input is copied. Never change ACLs on the source.
                if (source.Length > 1048576 || drive.AvailableFreeSpace - limits.FreeDiskFloor < source.Length)
                    return new(false, "input-refused");
                using (var destination = new FileStream(step.Input, FileMode.CreateNew, FileAccess.Write))
                    source.CopyTo(destination);
                if (SafeFiles.HashFile(step.Input) != inputHash) return new(false, "input-changed");
                path = step.Input;
            }
            byte[] request = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { action, input = path, value }, RequestJson) + "\n");
            if (request.Length > 4096) return new(false, "invalid-request");
            using var writer = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable, 8192);
            using var reader = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable, 8192);
            using var child = new CoWorkerSandbox.Child();
            // Revocation cancels the original token even if a later task authorizes a new session.
            lock (consentGate)
            {
                token.ThrowIfCancellationRequested();
                step.RegisterProfile();
                Interlocked.Increment(ref registered);
            }
            child.Start(step.Image, step.Work, step.Sid, limits.MemoryBytes, writer, reader, token);
            pid = child.Id;
            Interlocked.Increment(ref started);
            int count = Interlocked.Increment(ref active);
            int prior = MaxConcurrentProcesses;
            while (count > prior && Interlocked.CompareExchange(ref peak, count, prior) != prior)
                prior = MaxConcurrentProcesses;
            var timer = Stopwatch.StartNew();
            ProcessStarted?.Invoke(pid);
            writer.Write(request);
            writer.Dispose();

            // The fixed-size reply fits in the pipe buffer. A stalled or oversized producer is killed on timeout.
            while (true)
            {
                bool exited = child.Exited(10);
                if (token.IsCancellationRequested) return new(false, "cancelled", 0, CoWorkerSandbox.IsolationMode, pid);
                if (timer.ElapsedMilliseconds >= limits.TimeoutMs) return new(false, "timeout", 0, CoWorkerSandbox.IsolationMode, pid);
                if (drive.AvailableFreeSpace < limits.FreeDiskFloor) return new(false, "disk-low", 0, CoWorkerSandbox.IsolationMode, pid);
                var usage = Measure(step.Work);
                if (usage.Error != null) return new(false, usage.Error, 0, CoWorkerSandbox.IsolationMode, pid, usage.Bytes, usage.Files);
                if (!exited) continue;
                uint exit = child.ExitCode;
                if (exit != 0)
                    return new(false, exit switch
                    {
                        0xC0000005 => "crashed",
                        0xC0000135 or 0xC0000142 => "isolation-unavailable",
                        _ => "worker-exit"
                    }, unchecked((int)exit), CoWorkerSandbox.IsolationMode, pid,
                        Detail: $"0x{exit:X8}");
                byte[] data = new byte[512];
                int size = reader.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
                if (size is 0 or 512) return new(false, "invalid-reply", 0, CoWorkerSandbox.IsolationMode, pid);
                var reply = JsonSerializer.Deserialize<Reply>(data.AsSpan(0, size), CoTaskWire.Json);
                if (reply == null || !CoWorkerStep.ValidId(reply.Code)) return new(false, "invalid-reply", 0, CoWorkerSandbox.IsolationMode, pid);
                if (derivation != null)
                {
                    if (!reply.Ok) return new(false, KnownDeriveFailure(reply.Code), reply.Value, CoWorkerSandbox.IsolationMode, pid);
                    if (reply.Code != "derived" || usage.Files != 1 || usage.Bytes != reply.Value || reply.Value <= 0)
                        return new(false, "invalid-output", ProcessId: pid);
                    try { derivation.ReadProfile(step.Derived, reply.Value); }
                    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                    { return new(false, "invalid-profile", ProcessId: pid); }
                }
                return new(reply.Ok, reply.Code, reply.Value, CoWorkerSandbox.IsolationMode, pid, usage.Bytes, usage.Files);
            }
        }
        catch (OperationCanceledException) { return new(false, "cancelled", IsolationMode: pid > 0 ? CoWorkerSandbox.IsolationMode : "none", ProcessId: pid); }
        catch (Exception e) when (e is IOException or Win32Exception or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or JsonException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            string detail = e is Win32Exception win
                ? $"{win.Message} ({win.NativeErrorCode}, 0x{win.NativeErrorCode:X8})" : $"{e.GetType().Name} (0x{e.HResult:X8})";
            string code = e.Message == "worker-invalid" ? "worker-invalid" : "isolation-unavailable";
            return new(false, code, IsolationMode: pid > 0 ? CoWorkerSandbox.IsolationMode : "none", ProcessId: pid, Detail: detail);
        }
        finally { if (pid != 0) Interlocked.Decrement(ref active); }
    }

    private (long Bytes, int Files, string? Error) Measure(string work)
    {
        int files = 0;
        long bytes = 0;
        foreach (var entry in new DirectoryInfo(work).EnumerateFileSystemInfos())
        {
            if (entry is not FileInfo file || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return (bytes, files, "invalid-output");
            if (++files > limits.OutputFiles) return (bytes, files, "output-files");
            bytes = checked(bytes + file.Length);
            if (bytes > limits.OutputBytes) return (bytes, files, "output-bytes");
        }
        return (bytes, files, null);
    }

    public void Dispose()
    {
        lock (consentGate)
        {
            if (disposed) return;
            disposed = true;
            Revoke();
            traceHost?.Dispose();
            emuHost?.Dispose();
        }
    }
}
