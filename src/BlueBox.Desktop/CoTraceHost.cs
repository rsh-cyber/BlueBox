using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Desktop;

internal sealed class CoTraceHost : IDisposable
{
    private readonly string root;
    private readonly CoTraceImage image;
    private readonly CoTraceLimits limits;
    private readonly SemaphoreSlim slot = new(1,1);
    private readonly object gate = new();
    private CancellationTokenSource? consent;
    private bool disposed;

    internal CoTraceHost(string imageRoot, string stagingRoot, CoTraceLimits? limits = null)
    {
        this.limits = limits ?? new();
        this.limits.Validate();
        image = new CoTraceImage(imageRoot);
        root = Path.TrimEndingDirectorySeparator(CoWorkerImage.LocalPath(stagingRoot));
    }

    internal void SetProfileConsent(bool allowed)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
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
            disposed = true;
            Revoke();
        }
    }

    internal CoTraceLimits Limits => limits;

    internal Task<CoTraceRunResult> RunAsync(CoTracePlan plan, CancellationToken token = default) =>
        RunAsync(plan, null, token);

    internal async Task<CoTraceRunResult> RunAsync(CoTracePlan plan, CoTraceLimits? overrideLimits, CancellationToken token = default)
    {
        if (overrideLimits != null)
        {
            try { overrideLimits.Validate(); }
            catch (ArgumentOutOfRangeException) { return new(false, "invalid-request"); }
            if (overrideLimits.TimeoutMs > limits.TimeoutMs || overrideLimits.MemoryLimitMb > limits.MemoryLimitMb ||
                overrideLimits.MaxEvents > limits.MaxEvents || overrideLimits.MaxSampleBytes > limits.MaxSampleBytes ||
                overrideLimits.MaxReportBytes > limits.MaxReportBytes || overrideLimits.FreeDiskFloor < limits.FreeDiskFloor)
                return new(false, "out-of-scope");
        }
        CancellationTokenSource session;
        lock (gate)
        {
            if (consent == null) return new(false,"profile-consent-required");
            session = CancellationTokenSource.CreateLinkedTokenSource(token,consent.Token);
        }
        using (session)
        {
            try
            {
                plan = plan with { Files = [..plan.Files], Warnings = [..plan.Warnings] };
                await slot.WaitAsync(session.Token).ConfigureAwait(false);
                try { return await Task.Run(() => RunStep(plan, overrideLimits ?? limits, session.Token)).ConfigureAwait(false); }
                finally { slot.Release(); }
            }
            catch (OperationCanceledException) { return new(false,"cancelled"); }
            catch (InvalidDataException e)
            {
                return new(false, e.Message switch
                {
                    "input-changed" or "invalid-trace-stream" or "invalid-trace-image" or "invalid-trace-plan" or
                    "report-budget-exceeded" or "reparse-point" => e.Message,
                    _ => "trace-rejected"
                });
            }
            catch (Win32Exception e) { return new(false,"trace-launch-failed",Detail: $"host-launch-failed-{e.NativeErrorCode}"); }
            catch (IOException e) { return new(false,e.Message == "disk-floor" ? "disk-floor" : "trace-io-failed"); }
            catch (Exception) { return new(false,"trace-failed"); }
        }
    }

    private async Task<CoTraceRunResult> RunStep(CoTracePlan plan, CoTraceLimits effectiveLimits, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763) || !Environment.Is64BitProcess)
            return new(false,"isolation-unavailable");
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(root)!);
            if (!drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                return new(false,"isolation-unavailable",Detail:"staging-requires-ntfs");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(false,"isolation-unavailable",Detail:"staging-drive-unavailable");
        }
        string source = CoTracePlanBuilder.Root(plan.SourceRoot);
        static bool Under(string parent, string child) =>
            !Path.IsPathRooted(Path.GetRelativePath(parent,child)) &&
            Path.GetRelativePath(parent,child).Split(Path.DirectorySeparatorChar)[0] != "..";
        if (Under(source,root) || Under(root,source)) throw new InvalidDataException("invalid-trace-plan");
        byte[] binary = image.OpenPinned(plan.Arch);
        CoTraceStep.Recover(root);
        var step = new CoTraceStep(root,effectiveLimits);
        CoTraceRunResult result;
        try
        {
            string tracer = Path.Combine(step.BinDir,CoTraceImage.Name(plan.Arch));
            using var pin = CoWorkerStep.PinCopy(tracer,binary);
            step.StageSamples(plan,token);
            token.ThrowIfCancellationRequested();
            byte[] request = JsonSerializer.SerializeToUtf8Bytes(new
            {
                targetExe = SafeFiles.Child(step.SampleRoot,plan.ExecutableRelativePath),
                sampleRoot = step.SampleRoot,
                scratchRoot = step.TempRoot,
                appContainerSid = step.Sid.Value,
                timeoutMs = effectiveLimits.TimeoutMs,
                memoryLimitMb = effectiveLimits.MemoryLimitMb,
                maxEvents = effectiveLimits.MaxEvents
            });
            if (request.Length >= 8192) throw new InvalidDataException("invalid-trace-plan");
            step.RegisterProfile();
            var cluster = new CoTraceClusterer(plan,effectiveLimits);
            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(token);
            watchdog.CancelAfter(effectiveLimits.TimeoutMs + 3000);
            const long maxTempBytes = 128L << 20;
            int tempExceeded = 0;
            using var monitorDone = new CancellationTokenSource();
            var monitor = Task.Run(async () =>
            {
                try
                {
                    while (!monitorDone.IsCancellationRequested)
                    {
                        await Task.Delay(150, monitorDone.Token).ConfigureAwait(false);
                        if (step.MeasureTempBytes(maxTempBytes) > maxTempBytes ||
                            new DriveInfo(step.TempRoot).AvailableFreeSpace < effectiveLimits.FreeDiskFloor)
                        {
                            Interlocked.Exchange(ref tempExceeded, 1);
                            watchdog.Cancel();
                            return;
                        }
                    }
                }
                catch (OperationCanceledException) { }
            }, CancellationToken.None);
            int id;
            CoTraceRawEvent summary;
            try
            {
                using var process = new Tracer();
                process.Start(tracer,step.BinDir,watchdog.Token);
                id = process.Id;
                uint code = await process.Exchange(request, cluster, watchdog.Token).ConfigureAwait(false);
                summary = cluster.Complete(code);
            }
            catch (Exception) when (watchdog.IsCancellationRequested)
            {
                monitorDone.Cancel();
                try { await monitor.ConfigureAwait(false); } catch { }
                token.ThrowIfCancellationRequested();
                return Volatile.Read(ref tempExceeded) != 0
                    ? new(false, "temp-budget-exceeded", Detail: "temp-budget-exceeded")
                    : new(false, "trace-watchdog-timeout");
            }
            finally
            {
                monitorDone.Cancel();
                try { await monitor.ConfigureAwait(false); } catch { }
            }
            token.ThrowIfCancellationRequested();
            var report = cluster.BuildReport(step.ReadPrefix);
            token.ThrowIfCancellationRequested();
            string? detail = !summary.Ok ? SafeStageCode(summary.Code) :
                report.Diagnostics.UnhandledException != null ? "target-unhandled-exception" :
                report.Target.ExitCode is >= 0xC0000000 ? $"target-exit-{report.Target.ExitCode.Value:x8}" :
                report.StopReason == "error" ? "target-observation-error" : null;
            bool observed = summary.Ok && detail == null;
            result = new(observed, observed ? "ok" : "trace-target-failed", report, report.IsolationMode, id, detail);
            if (result.Ok && (Volatile.Read(ref tempExceeded) != 0 || step.MeasureTempBytes(maxTempBytes) > maxTempBytes))
                result = result with { Ok = false, Code = "temp-budget-exceeded", Detail = "temp-budget-exceeded" };
        }
        finally { step.Dispose(); }
        return step.CleanupFailed ? result with { Ok = false, Code = "trace-cleanup-failed", Detail = result.Detail ?? result.Code } : result;
    }

    // Policy receipts accept logical IDs up to 64 characters. Native phase codes
    // are well below that limit, and raw paths or message text never cross it.
    internal static string? SafeStageCode(string? value) =>
        value is { Length: > 0 and <= 64 } && value != "ok" &&
        value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-') ? value : null;

    internal static void Consume(Stream output, CoTraceClusterer cluster)
    {
        byte[] line = new byte[2048], block = new byte[8192];
        int count = 0, read;
        while ((read = output.Read(block)) != 0)
        {
            for (int i = 0; i < read; i++)
            {
                byte b = block[i];
                if (b == '\n')
                {
                    cluster.AcceptLine(line.AsMemory(0,count));
                    count = 0;
                }
                else
                {
                    if (count == line.Length - 1) throw CoTraceRawEvent.Invalid();
                    line[count++] = b;
                }
            }
        }
        if (count != 0 || !cluster.HasSummary) throw CoTraceRawEvent.Invalid();
    }

    // The trusted native debugger runs with the caller's normal token. Its own
    // target job and AppContainer are created by the debugger, never here.
    private sealed class Tracer : IDisposable
    {
        private readonly AnonymousPipeServerStream input = new(PipeDirection.Out,HandleInheritability.Inheritable);
        private readonly AnonymousPipeServerStream output = new(PipeDirection.In,HandleInheritability.Inheritable);
        private readonly AnonymousPipeServerStream error = new(PipeDirection.In,HandleInheritability.Inheritable);
        private readonly SafeFileHandle job = CreateJobObjectW(0,0);
        private SafeFileHandle? process;
        internal int Id { get; private set; }

        internal void Start(string image, string cwd, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Check(!job.IsInvalid,"create-job");
            var limits = new JobLimits { Flags = KillOnClose };
            Check(SetInformationJobObject(job,9,ref limits,Marshal.SizeOf<JobLimits>()),"job-limits");
            using var attributes = new Attributes();
            // Attach the job during creation, so even loss of the host before ResumeThread is covered.
            nint jobs = attributes.Allocate(nint.Size);
            Marshal.WriteIntPtr(jobs, job.DangerousGetHandle());
            attributes.Add(JobList, jobs, nint.Size);
            var startup = new StartupInfoEx
            {
                Size = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100, Attributes = attributes.List,
                Input = input.ClientSafePipeHandle.DangerousGetHandle(),
                Output = output.ClientSafePipeHandle.DangerousGetHandle()
            };
            startup.Error = error.ClientSafePipeHandle.DangerousGetHandle();
            nint handles = attributes.Allocate(3 * nint.Size);
            Marshal.WriteIntPtr(handles, startup.Input);
            Marshal.WriteIntPtr(handles, nint.Size, startup.Output);
            Marshal.WriteIntPtr(handles, 2 * nint.Size, startup.Error);
            attributes.Add(HandleList, handles, 3 * nint.Size);
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            string environment = $"LOCALAPPDATA={cwd}\0SystemRoot={windows}\0TEMP={cwd}\0TMP={cwd}\0USERPROFILE={cwd}\0\0";
            nint env = attributes.Allocate(environment.Length * sizeof(char));
            Marshal.Copy(environment.ToCharArray(), 0, env, environment.Length);
            token.ThrowIfCancellationRequested();
            if (!File.Exists(image) || !Directory.Exists(cwd)) throw new InvalidDataException("missing-stage");
            Check(CreateProcessW(image, new StringBuilder($"\"{image}\""), 0, 0, true, Suspended | UnicodeEnvironment | ExtendedStartup | NoWindow,
                env, cwd, ref startup, out var info), "create-suspended");
            process = new SafeFileHandle(info.Process, true);
            using var thread = new SafeFileHandle(info.Thread, true);
            Id = info.ProcessId;
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            error.DisposeLocalCopyOfClientHandle();
            if (!IsProcessInJob(process, job, out bool member) || !member)
            {
                TerminateProcess(process,1);
                throw new InvalidDataException("unexpected-job");
            }
            token.ThrowIfCancellationRequested();
            Check(ResumeThread(thread) == 1, "resume");
        }

        private void Terminate()
        {
            if (!job.IsInvalid && !TerminateJobObject(job,1) && process != null)
                TerminateProcess(process,1);
        }

        internal async Task<uint> Exchange(byte[] request, CoTraceClusterer cluster, CancellationToken token)
        {
            using var cancellation = token.Register(Terminate);
            Exception? failure = null;
            Task Pump(Action action) => Task.Factory.StartNew(() =>
            {
                try { action(); }
                catch (Exception e)
                {
                    Interlocked.CompareExchange(ref failure,e,null);
                    Terminate();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            // Anonymous pipes are synchronous Win32 handles. Each direction has
            // an independent pump, so a full stdout can never block stdin/stderr.
            await Task.WhenAll(
                Pump(() => Consume(output,cluster)),
                Pump(() => { if (error.ReadByte() >= 0) throw CoTraceRawEvent.Invalid(); }),
                Pump(() =>
                {
                    using (input)
                    {
                        input.Write(request);
                        input.WriteByte(10);
                    }
                })).ConfigureAwait(false);
            Check(WaitForSingleObject(process!,uint.MaxValue) == 0,"wait-tracer");
            token.ThrowIfCancellationRequested();
            if (failure != null) throw failure;
            Check(GetExitCodeProcess(process!,out uint code),"tracer-exit");
            return code;
        }

        public void Dispose()
        {
            if (process != null)
            {
                if (WaitForSingleObject(process,0) != 0)
                {
                    Terminate();
                    WaitForSingleObject(process,uint.MaxValue);
                }
                process.Dispose();
            }
            job.Dispose();
            input.Dispose();
            output.Dispose();
            error.Dispose();
        }
    }

    private const string Kernel = "kernel32.dll";
    private const int AttributeCount = 2, HandleList = 0x20002, JobList = 0x2000D;
    private const uint KillOnClose = 0x2000;
    private const uint Suspended = 0x4, UnicodeEnvironment = 0x400, ExtendedStartup = 0x80000, NoWindow = 0x08000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public ushort Show, ReservedLength;
        public nint ReservedBytes, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint WorkingMin, WorkingMax;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
        public ulong Reads, Writes, Other, ReadBytes, WrittenBytes, OtherBytes;
        public nuint ProcessBytes, JobBytes, PeakProcessBytes, PeakJobBytes;
    }

    [DllImport(Kernel, SetLastError = true)] private static extern SafeFileHandle CreateJobObjectW(nint security, nint name);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref JobLimits limits, int size);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, out bool member);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nuint size);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, uint flags, nuint key, nint value, nuint size, nint previous, nint returned);
    [DllImport(Kernel)] private static extern void DeleteProcThreadAttributeList(nint attributes);
    [DllImport(Kernel, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, nint processAttributes, nint threadAttributes,
        bool inherit, uint flags, nint environment, string cwd, ref StartupInfoEx startup, out ProcessInfo info);
    [DllImport(Kernel, SetLastError = true)] private static extern uint ResumeThread(SafeFileHandle thread);
    [DllImport(Kernel, SetLastError = true)] private static extern bool TerminateProcess(SafeFileHandle process, uint code);
    [DllImport(Kernel, SetLastError = true)] private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint code);
    [DllImport(Kernel, SetLastError = true)] private static extern uint WaitForSingleObject(SafeFileHandle process, uint timeout);
    [DllImport(Kernel, SetLastError = true)] private static extern bool TerminateJobObject(SafeFileHandle job, uint code);

    private static void Check(bool result, string operation)
    {
        if (!result) throw new Win32Exception(Marshal.GetLastWin32Error(), operation);
    }

    private sealed class Attributes : IDisposable
    {
        private readonly List<nint> values = [];
        internal nint List { get; }

        internal Attributes()
        {
            nuint size = 0;
            InitializeProcThreadAttributeList(0, AttributeCount, 0, ref size);
            nint list = Marshal.AllocHGlobal(checked((nint)size));
            if (!InitializeProcThreadAttributeList(list, AttributeCount, 0, ref size))
            {
                int error = Marshal.GetLastWin32Error();
                Marshal.FreeHGlobal(list);
                throw new Win32Exception(error, "startup-list");
            }
            List = list;
        }

        internal nint Allocate(int size)
        {
            nint memory = Marshal.AllocHGlobal(size);
            values.Add(memory);
            return memory;
        }

        internal void Add(int key, nint value, int size) =>
            Check(UpdateProcThreadAttribute(List, 0, (nuint)key, value, (nuint)size, 0, 0), "attribute-" + key);

        public void Dispose()
        {
            DeleteProcThreadAttributeList(List);
            Marshal.FreeHGlobal(List);
            foreach (nint value in values) Marshal.FreeHGlobal(value);
        }
    }
}
