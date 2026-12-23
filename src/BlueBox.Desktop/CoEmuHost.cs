using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using BlueBox.Core;

namespace BlueBox.Desktop;

internal sealed record CoEmuRunResult(bool Ok, string Code, CoEmuReport? Report = null,
    string IsolationMode = "none", int ProcessId = 0);

internal sealed class CoEmuHost : IDisposable
{
    private static readonly JsonSerializerOptions NativeJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private readonly string root;
    private readonly CoEmuImage image;
    private readonly SemaphoreSlim slot = new(1, 1);
    private readonly object gate = new();
    private CancellationTokenSource? consent;
    private bool disposed;
    private int started, registered, active;
    internal CoEmuLimits Limits { get; }
    internal int ActualProcessStartCount => Volatile.Read(ref started);
    internal int ProfileRegistrationCount => Volatile.Read(ref registered);
    internal int ActiveProcesses => Volatile.Read(ref active);
    internal event Action<int>? ProcessStarted;

    internal CoEmuHost(string imageRoot, string stagingRoot, CoEmuLimits? limits = null)
    {
        Limits = limits ?? new();
        Limits.Validate();
        image = new CoEmuImage(imageRoot);
        root = Path.TrimEndingDirectorySeparator(CoWorkerImage.LocalPath(stagingRoot));
    }

    internal void SetProfileConsent(bool allowed)
    {
        lock (gate)
        {
            if (disposed) return;
            if (allowed) consent ??= new();
            else Revoke();
        }
    }

    private void Revoke()
    {
        var old = consent;
        consent = null;
        old?.Cancel();
        old?.Dispose();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            Revoke();
        }
    }

    internal Task<CoEmuRunResult> RunAsync(CoEmuPlan plan, CoEmuRequestSpec request, CancellationToken token = default) =>
        RunAsync(plan, Limits, request, token);

    internal async Task<CoEmuRunResult> RunAsync(CoEmuPlan plan, CoEmuLimits limits, CoEmuRequestSpec request,
        CancellationToken token = default)
    {
        CancellationTokenSource session;
        lock (gate)
        {
            if (disposed) return new(false, "cancelled");
            if (consent == null) return new(false, "profile-consent-required");
            session = CancellationTokenSource.CreateLinkedTokenSource(token, consent.Token);
        }
        using (session)
        {
            try
            {
                limits.Validate();
                if (limits.MaxInstructions > Limits.MaxInstructions || limits.MaxMemOps > Limits.MaxMemOps ||
                    limits.TimeoutMs > Limits.TimeoutMs || limits.MemoryLimitBytes > Limits.MemoryLimitBytes ||
                    limits.MaxTargetPeBytes > Limits.MaxTargetPeBytes || limits.FreeDiskFloor < Limits.FreeDiskFloor)
                    return new(false, "out-of-scope");
                // Detach caller-owned arrays before waiting for the serial execution slot.
                if (!request.IsValid()) return new(false, "invalid-request");
                byte[] spec = JsonSerializer.SerializeToUtf8Bytes(request, CoTaskWire.Json);
                if (spec.Length > CoTaskWire.RequestBytes) return new(false, "invalid-request");
                request = JsonSerializer.Deserialize<CoEmuRequestSpec>(spec, CoTaskWire.Json)!;
                plan = plan with { Files = [..plan.Files], Warnings = [..plan.Warnings] };
                string? error = request.ValidateAgainst(plan, limits);
                if (error != null) return new(false, error);
                limits = request.EffectiveLimits(limits);
                await slot.WaitAsync(session.Token).ConfigureAwait(false);
                try { return await Task.Run(() => RunStep(plan, limits, request, session.Token)).ConfigureAwait(false); }
                finally { slot.Release(); }
            }
            catch (InvalidDataException e) when (e.Message == "invalid-emu-limits" || e.Message == "invalid-request")
            { return new(false, "invalid-request"); }
            catch (Exception e) { return Failure(e); }
        }
    }

    private static CoEmuRunResult Failure(Exception e) => e switch
    {
        OperationCanceledException => new(false, "cancelled"),
        InvalidDataException when e.Message is "component-unavailable" or "input-changed" or "invalid-request" or
            "out-of-scope" or "unsupported-arch" or "invalid-pe" or "emu-cleanup-failed" or "isolation-unavailable" => new(false, e.Message),
        IOException when e.Message == "disk-floor" => new(false, "disk-floor"),
        _ => new(false, "emu-failed")
    };

    private static bool Under(string parent, string child)
    {
        string rel = Path.GetRelativePath(parent, child);
        return !Path.IsPathRooted(rel) && rel.Split(Path.DirectorySeparatorChar)[0] != "..";
    }

    private async Task<CoEmuRunResult> RunStep(CoEmuPlan plan, CoEmuLimits limits, CoEmuRequestSpec request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) || !Environment.Is64BitProcess)
            return new(false, "isolation-unavailable");
        CoEmuStep.StagingDrive(root);
        string source;
        try { source = CoTracePlanBuilder.Root(plan.SourceRoot); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        { return new(false, "input-changed"); }
        if (Under(source, root) || Under(root, source)) return new(false, "out-of-scope");
        var target = plan.Files.Single(f => f.RelativePath.Equals(request.TargetPe.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
        byte[] binary = image.OpenPinned();
        long needed = binary.Length + target.Bytes + (request.Inputs ?? []).Where(x => x.Kind == "file-slice").Sum(x => (long)x.Length!.Value);
        CoEmuStep.Recover(root);
        var step = new CoEmuStep(root, limits, needed);
        CoEmuRunResult result;
        try
        {
            string exe = step.StageImage(binary);
            CoEmuRequestSpec staged = step.StageSamples(plan, target, request, token);
            byte[] line = JsonSerializer.SerializeToUtf8Bytes(new
            {
                sampleRoot = step.SampleRoot,
                targetPe = staged.TargetPe,
                limits = new { limits.MaxInstructions, limits.MaxMemOps, limits.TimeoutMs },
                staged.AllowMemoryCrt, staged.Inputs, staged.Output, staged.Scratch, staged.MemoryWrites, staged.Calls, staged.Readbacks
            }, NativeJson);
            // Native transport has its own path metadata and a separate fixed limit.
            if (line.Length >= (560 << 10)) throw new InvalidDataException("invalid-request");
            byte[] wire = new byte[line.Length + 1];
            line.CopyTo(wire, 0);
            wire[^1] = (byte)'\n';
            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(token);
            watchdog.CancelAfter(limits.TimeoutMs + 3000);
            using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable, 8192);
            using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable, 8192);
            using var error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable, 8192);
            using var child = new CoWorkerSandbox.Child();
            int pid = 0;
            try
            {
                lock (gate)
                {
                    watchdog.Token.ThrowIfCancellationRequested();
                    step.RegisterProfile();
                    Interlocked.Increment(ref registered);
                }
                child.Start(exe, step.BinDir, step.Sid, limits.MemoryLimitBytes, input, output, error, watchdog.Token);
                pid = child.Id;
                Interlocked.Increment(ref started);
                Interlocked.Increment(ref active);
                using var termination = watchdog.Token.Register(() => Kill(child));
                ProcessStarted?.Invoke(pid);
                byte[] raw = await Exchange(child, input, output, error, wire).ConfigureAwait(false);
                watchdog.Token.ThrowIfCancellationRequested();
                while (!child.Exited(0))
                {
                    await Task.Delay(10, watchdog.Token).ConfigureAwait(false);
                }
                int exit = unchecked((int)child.ExitCode);
                if (exit is 0 or 3)
                {
                    var report = CoEmuReport.ParseNative(raw, exit, target, request, limits);
                    result = new(report.Ok, report.Code, report, report.IsolationMode, pid);
                }
                else result = new(false, "emu-failed", IsolationMode: CoWorkerSandbox.IsolationMode, ProcessId: pid);
            }
            catch (Exception) when (watchdog.IsCancellationRequested)
            {
                result = new(false, token.IsCancellationRequested ? "cancelled" : "emu-watchdog-timeout",
                    IsolationMode: pid == 0 ? "none" : CoWorkerSandbox.IsolationMode, ProcessId: pid);
            }
            catch (Exception e)
            {
                result = Failure(e) with { IsolationMode = pid == 0 ? "none" : CoWorkerSandbox.IsolationMode, ProcessId = pid };
            }
            finally
            {
                if (pid != 0) Interlocked.Decrement(ref active);
            }
        }
        catch (Exception e) { result = Failure(e); }
        finally { step.Dispose(); }
        return step.CleanupFailed ? result with { Ok = false, Code = "emu-cleanup-failed" } : result;
    }

    private static void Kill(CoWorkerSandbox.Child child)
    {
        try { child.Terminate(); }
        catch (Win32Exception) { }
        catch (ObjectDisposedException) { }
    }

    // AnonymousPipeServerStream uses synchronous Windows pipe handles. Dedicated pumps
    // keep the reads, write and watchdog independent of both one another and UI work.
    internal static async Task<byte[]> Exchange(CoWorkerSandbox.Child child, Stream input, Stream output, Stream error, byte[] wire)
    {
        Task<T> Pump<T>(Func<T> operation) => Task.Factory.StartNew(() =>
        {
            try { return operation(); }
            catch { Kill(child); throw; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var stdout = Pump(() => ReadOutput(output));
        var stderr = Pump(() =>
        {
            if (error.ReadByte() != -1) throw new InvalidDataException("emu-stderr");
            return true;
        });
        var stdin = Pump(() =>
        {
            using (input) { input.Write(wire); input.Flush(); }
            return true;
        });
        await Task.WhenAll(stdout, stderr, stdin).ConfigureAwait(false);
        return await stdout.ConfigureAwait(false);
    }

    private static byte[] ReadOutput(Stream output)
    {
        byte[] block = new byte[8192];
        using var result = new MemoryStream();
        bool ended = false;
        int read;
        while ((read = output.Read(block)) != 0)
        {
            if (ended || result.Length + read > CoEmuContract.MaxNativeResponseBytes) throw new InvalidDataException("invalid-emu-report");
            var span = block.AsSpan(0, read);
            int newline = span.IndexOf((byte)'\n');
            if (span.Contains((byte)'\r') || newline >= 0 && newline != read - 1) throw new InvalidDataException("invalid-emu-report");
            ended = newline >= 0;
            result.Write(span);
        }
        if (!ended) throw new InvalidDataException("invalid-emu-report");
        return result.ToArray();
    }
}
