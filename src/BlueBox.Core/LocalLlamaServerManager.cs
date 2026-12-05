using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Core;

public sealed record LocalServerStatus(
    bool IsRunning,
    string? ModelId,
    string? ModelDisplayName,
    string? BaseUrl,
    string AccelerationMode,
    string Message);

public sealed record LocalEngineProbeResult(bool Success, IReadOnlyList<string> Devices, string Summary);

public sealed class LocalLlamaServerManager : IDisposable
{
    private static readonly Regex ProbeDeviceLine = new(
        @"^[A-Za-z][A-Za-z0-9_.-]*: \S.* \([0-9]+ MiB, [0-9]+ MiB free\)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex KnownDeviceName = new(
        @"^(Vulkan|CUDA|ROCm|HIP|SYCL|Metal|OpenCL|CANN|MUSA|WebGPU|Kompute|LevelZero)[0-9]*$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _healthClient;
    private readonly Func<string, string, LocalModelEntry, int, bool, ProcessStartInfo>? _startInfoFactory;
    private readonly Func<string, ProcessStartInfo>? _probeStartInfoFactory;
    private readonly object _logLock = new();
    private readonly Queue<string> _recentLogs = new();
    private IntPtr _jobHandle;
    private Process? _process;
    private LocalServerStatus _status = new(false, null, null, null, "", "未启动");
    private bool _disposed;

    public LocalLlamaServerManager(HttpMessageHandler? healthHandler = null)
        : this(healthHandler, null) { }

    internal LocalLlamaServerManager(
        HttpMessageHandler? healthHandler,
        Func<string, string, LocalModelEntry, int, bool, ProcessStartInfo>? startInfoFactory,
        Func<string, ProcessStartInfo>? probeStartInfoFactory = null)
    {
        _startInfoFactory = startInfoFactory;
        _probeStartInfoFactory = probeStartInfoFactory;
        _healthClient = new HttpClient(healthHandler ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(3),
        };
        if (OperatingSystem.IsWindows())
            _jobHandle = CreateKillOnCloseJob();
    }

    public event EventHandler<LocalServerStatus>? StatusChanged;

    public LocalServerStatus CurrentStatus => _status;

    public bool IsRunning => _status.IsRunning && _process is { HasExited: false };

    public async Task<LocalEngineProbeResult> ProbeEngineAsync(
        LocalTranslationCatalog catalog,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (!catalog.IsEngineBundled)
            return new(false, [], $"未找到内置离线引擎 {LocalTranslationCatalog.EngineExecutableName}。");

        var output = new ProbeOutput();
        var errors = new ProbeOutput();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
        int exitCode;
        try
        {
            exitCode = await Task.Run(() =>
            {
                var info = _probeStartInfoFactory?.Invoke(catalog.EngineExecutablePath) ??
                    new ProcessStartInfo(catalog.EngineExecutablePath) { WorkingDirectory = catalog.EngineDirectory };
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                info.RedirectStandardOutput = true;
                info.RedirectStandardError = true;
                info.StandardOutputEncoding = Encoding.UTF8;
                info.StandardErrorEncoding = Encoding.UTF8;
                info.ArgumentList.Add("--list-devices");
                using var probeJob = OperatingSystem.IsWindows()
                    ? new SafeFileHandle(CreateKillOnCloseJob(), ownsHandle: true) : null;
                return MediaToolProcess.Run(info, deadline.Token, async (process, token) =>
                {
                    if (probeJob is { IsInvalid: false })
                    {
                        // If the OS forbids nested jobs, the process runner still attempts a tree kill.
                        try { _ = AssignProcessToJobObject(probeJob, process.SafeHandle); }
                        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
                    }
                    await Task.WhenAll(output.DrainAsync(process.StandardOutput, token), errors.DrainAsync(process.StandardError, token),
                        WaitForProbeExit()).ConfigureAwait(false);
                    return process.ExitCode;

                    async Task WaitForProbeExit()
                    {
                        try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
                        finally
                        {
                            // Descendants can keep redirected handles open after the primary exits.
                            probeJob?.Dispose();
                        }
                    }
                });
            }, deadline.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure("本地引擎自检超时。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            return Failure("无法执行本地引擎自检。", error.Message);
        }

        if (exitCode != 0) return Failure($"本地引擎自检失败（退出码 {exitCode}）。");

        string[] devices = output.Devices.Concat(errors.Devices)
            .DistinctBy(device => device.Key, StringComparer.OrdinalIgnoreCase).Select(device => device.Value)
            .ToArray();
        if (devices.Length == 0)
            return new(true, [], "引擎自检通过 · 未检测到独立加速设备，将自动使用纯 CPU 推理。");
        string descriptions = string.Join("、", devices.Take(4)) + (devices.Length > 4 ? " 等" : "");
        return new(true, devices, $"引擎自检通过 · 检测到 {devices.Length} 个加速设备：{descriptions}");

        LocalEngineProbeResult Failure(string message, string? reason = null)
        {
            string? tail = errors.Lines().LastOrDefault() ?? output.Lines().LastOrDefault() ?? reason;
            if (string.IsNullOrWhiteSpace(tail)) return new(false, [], message);
            tail = tail.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return new(false, [], message + " " + (tail.Length > 240 ? tail[^240..] : tail));
        }
    }

    private sealed class ProbeOutput
    {
        private const int MaxChars = 16 * 1024;
        private const int MaxDeviceLineChars = 300;
        private const int MaxDevices = 64;
        private readonly StringBuilder _tail = new();
        private readonly StringBuilder _line = new();
        private readonly Dictionary<string, string> _devices = new(StringComparer.OrdinalIgnoreCase);
        private bool _truncated;
        private bool _longLine;
        private bool _inListing;

        internal IReadOnlyDictionary<string, string> Devices => _devices;

        internal async Task DrainAsync(StreamReader reader, CancellationToken token)
        {
            char[] buffer = new char[1024];
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
            {
                lock (_tail)
                {
                    int excess = _tail.Length + read - MaxChars;
                    if (excess > 0)
                    {
                        _tail.Remove(0, excess);
                        _truncated = true;
                    }
                    _tail.Append(buffer, 0, read);
                }
                CaptureDevices(buffer.AsSpan(0, read));
            }
            FinishLine();
        }

        private void CaptureDevices(ReadOnlySpan<char> chars)
        {
            while (!chars.IsEmpty)
            {
                int newline = chars.IndexOfAny('\r', '\n');
                var fragment = newline < 0 ? chars : chars[..newline];
                _longLine |= _line.Length + fragment.Length > MaxDeviceLineChars;
                if (!_longLine) _line.Append(fragment);
                if (newline < 0) return;
                FinishLine();
                chars = chars[(newline + 1)..];
            }
        }

        private void FinishLine()
        {
            if (_longLine) _inListing = false;
            else if (_line.Length > 0)
            {
                string line = _line.ToString().Trim();
                if (line.Equals("Available devices:", StringComparison.OrdinalIgnoreCase)) _inListing = true;
                else if (!ProbeDeviceLine.IsMatch(line)) _inListing = false;
                else if (_devices.Count < MaxDevices)
                {
                    string name = line[..line.IndexOf(':')];
                    // A known name also permits devices reported separately on stderr.
                    if (!name.StartsWith("CPU", StringComparison.OrdinalIgnoreCase) &&
                        !name.StartsWith("ggml_", StringComparison.OrdinalIgnoreCase) &&
                        (_inListing || KnownDeviceName.IsMatch(name)))
                        _devices.TryAdd(name, line);
                }
            }
            _line.Clear();
            _longLine = false;
        }

        internal string[] Lines()
        {
            string text;
            bool truncated;
            lock (_tail)
            {
                text = _tail.ToString();
                truncated = _truncated;
            }
            if (truncated)
            {
                int newline = text.IndexOfAny(['\r', '\n']);
                if (newline >= 0) text = text[(newline + 1)..];
            }
            return text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        }
    }

    public async Task<LocalServerStatus> StartAsync(
        LocalTranslationCatalog catalog,
        LocalModelEntry entry,
        CancellationToken cancellationToken = default,
        TimeSpan? startupTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(entry);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!catalog.IsEngineBundled)
                throw new FileNotFoundException($"未找到内置离线引擎 {LocalTranslationCatalog.EngineExecutableName}。", catalog.EngineExecutablePath);

            string modelPath = catalog.GetModelFilePath(entry);
            if (!File.Exists(modelPath) || !LocalTranslationCatalog.HasGgufMagic(modelPath))
                throw new FileNotFoundException($"本地模型文件不存在或格式无效：{entry.DisplayName}", modelPath);

            if (IsRunning && string.Equals(_status.ModelId, entry.Id, StringComparison.OrdinalIgnoreCase))
                return _status;

            StopUnlocked();

            TimeSpan limit = startupTimeout ?? TimeSpan.FromSeconds(90);

            // 1. Try GPU acceleration (Vulkan auto-offload) first
            SetStatus(new(false, entry.Id, entry.DisplayName, null, "GPU 加速", $"正在启动并装载 {entry.DisplayName}（GPU 加速）…"));
            var gpuResult = await TryLaunchModeAsync(catalog.EngineExecutablePath, modelPath, entry, useGpu: true, limit, cancellationToken)
                .ConfigureAwait(false);
            if (gpuResult != null)
                return gpuResult;

            cancellationToken.ThrowIfCancellationRequested();

            // 2. Automatic CPU fallback when Vulkan/GPU fails or runs out of VRAM
            SetStatus(new(false, entry.Id, entry.DisplayName, null, "纯 CPU 回退", $"GPU 加速启动失败，正在自动回退到纯 CPU 模式装载 {entry.DisplayName}…"));
            var cpuResult = await TryLaunchModeAsync(catalog.EngineExecutablePath, modelPath, entry, useGpu: false, limit, cancellationToken)
                .ConfigureAwait(false);
            if (cpuResult != null)
                return cpuResult;

            string tail = RecentLogSummary();
            string message = string.IsNullOrWhiteSpace(tail)
                ? "本地引擎未能就绪（GPU 与 CPU 模式均启动失败）。"
                : $"本地引擎未能就绪：{tail}";
            SetStatus(new(false, null, null, null, "", message));
            throw new InvalidOperationException(message);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            StopUnlocked();
            SetStatus(new(false, null, null, null, "", "已停止本地引擎并释放显存/内存。"));
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { StopUnlocked(); } catch { }
        _healthClient.Dispose();
        if (_jobHandle != IntPtr.Zero)
        {
            CloseHandle(_jobHandle);
            _jobHandle = IntPtr.Zero;
        }
        _gate.Dispose();
    }

    internal static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<LocalServerStatus?> TryLaunchModeAsync(
        string exePath,
        string modelPath,
        LocalModelEntry entry,
        bool useGpu,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        int port = AllocateFreeLoopbackPort();
        string baseUrl = $"http://127.0.0.1:{port}/v1";
        string healthUrl = $"http://127.0.0.1:{port}/health";

        lock (_logLock) _recentLogs.Clear();

        ProcessStartInfo startInfo;
        if (_startInfoFactory != null)
        {
            startInfo = _startInfoFactory(exePath, modelPath, entry, port, useGpu);
        }
        else
        {
            startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Path.GetDirectoryName(exePath)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("--model");
            startInfo.ArgumentList.Add(modelPath);
            startInfo.ArgumentList.Add("--host");
            startInfo.ArgumentList.Add("127.0.0.1");
            startInfo.ArgumentList.Add("--port");
            startInfo.ArgumentList.Add(port.ToString());
            startInfo.ArgumentList.Add("--ctx-size");
            startInfo.ArgumentList.Add("2048");
            startInfo.ArgumentList.Add("--alias");
            startInfo.ArgumentList.Add(entry.Id);
            startInfo.ArgumentList.Add("--n-gpu-layers");
            startInfo.ArgumentList.Add(useGpu ? "99" : "0");
            if (!useGpu)
            {
                startInfo.ArgumentList.Add("--device");
                startInfo.ArgumentList.Add("none");
            }
        }

        Process? proc = null;
        try
        {
            proc = Process.Start(startInfo);
            if (proc == null) return null;

            if (OperatingSystem.IsWindows() && _jobHandle != IntPtr.Zero)
                AssignProcessToJobObject(_jobHandle, proc.Handle);

            proc.OutputDataReceived += (_, e) => RecordLog(e.Data);
            proc.ErrorDataReceived += (_, e) => RecordLog(e.Data);
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _process = proc;

            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < timeout)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (proc.HasExited)
                {
                    StopUnlocked();
                    return null;
                }

                try
                {
                    using var resp = await _healthClient.GetAsync(healthUrl, cancellationToken).ConfigureAwait(false);
                    if (resp.StatusCode == HttpStatusCode.OK)
                    {
                        string mode = useGpu ? "GPU 加速（Vulkan）" : "纯 CPU（已自动回退）";
                        var ready = new LocalServerStatus(true, entry.Id, entry.DisplayName, baseUrl, mode,
                            $"运行中 · {entry.DisplayName} · {mode} · 127.0.0.1:{port}");
                        SetStatus(ready);
                        proc.EnableRaisingEvents = true;
                        proc.Exited += (_, _) =>
                        {
                            if (ReferenceEquals(_process, proc))
                                SetStatus(new(false, null, null, null, "", "本地引擎进程已退出。"));
                        };
                        return ready;
                    }
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { }

                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }

            StopUnlocked();
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StopUnlocked();
            SetStatus(new(false, null, null, null, "", "已取消启动本地引擎。"));
            throw;
        }
        catch
        {
            StopUnlocked();
            return null;
        }
    }

    private void StopUnlocked()
    {
        var proc = _process;
        _process = null;
        if (proc == null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(5000);
            }
        }
        catch { }
        finally
        {
            proc.Dispose();
        }
    }

    private void RecordLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_logLock)
        {
            if (_recentLogs.Count >= 20) _recentLogs.Dequeue();
            _recentLogs.Enqueue(line.Trim());
        }
    }

    private string RecentLogSummary()
    {
        lock (_logLock)
        {
            return _recentLogs.Count == 0 ? "" : _recentLogs.Last();
        }
    }

    private void SetStatus(LocalServerStatus status)
    {
        _status = status;
        StatusChanged?.Invoke(this, status);
    }

    private static IntPtr CreateKillOnCloseJob()
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            }
        };
        int len = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        IntPtr ptr = Marshal.AllocHGlobal(len);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)len))
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
        return job;
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle hJob, SafeProcessHandle hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
