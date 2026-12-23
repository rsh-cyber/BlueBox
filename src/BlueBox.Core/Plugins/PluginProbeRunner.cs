using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BlueBox.Core;

public sealed record PluginProbeResult(
    bool Success,
    string ReasonCode,
    PluginDiagnostic? Diagnostic,
    double ElapsedMs,
    string? StdoutTail = null);

public static class PluginProbeRunner
{
    public const int DefaultProbeTimeoutMs = 5000;
    public const int MinProbeTimeoutMs = 500;
    public const int MaxProbeTimeoutMs = 15000;
    private const int StreamCaptureLimitChars = 4096;

    public static PluginProbeResult RunEnableProbe(
        string installRoot,
        string pluginDir,
        PluginPackageManifest manifest,
        bool isOfficial,
        string? currentAppVersion = null,
        CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();

        // Stage 1: directory & file integrity
        string? integrityError = PluginInstaller.VerifyInstalledFilesInternal(pluginDir, manifest, isOfficial);
        if (integrityError is not null)
        {
            watch.Stop();
            var diag = PluginDiagnosticsHelper.Create(
                PluginReasonCodes.IntegrityFailed,
                "plugin.integrity",
                "插件文件完整性校验未通过。",
                integrityError,
                elapsedMs: watch.Elapsed.TotalMilliseconds);
            return new PluginProbeResult(false, diag.ReasonCode, diag, watch.Elapsed.TotalMilliseconds);
        }

        // Stage 2: app version compatibility
        if (!PluginMetadataValidator.IsCompatibleWithApp(manifest.MinAppVersion, manifest.MaxAppVersion, currentAppVersion))
        {
            watch.Stop();
            string cur = currentAppVersion ?? AppUpdateService.CurrentVersion;
            string req = manifest.MaxAppVersion is null
                ? $"{manifest.MinAppVersion} 及以上"
                : $"{manifest.MinAppVersion} – {manifest.MaxAppVersion}";
            var diag = PluginDiagnosticsHelper.Create(
                PluginReasonCodes.AppVersionUnsupported,
                "plugin.compatibility",
                $"需要蓝匣 {req}（当前版本 {cur}）。",
                $"minAppVersion={manifest.MinAppVersion}, maxAppVersion={manifest.MaxAppVersion ?? "(none)"}, currentAppVersion={cur}",
                elapsedMs: watch.Elapsed.TotalMilliseconds);
            return new PluginProbeResult(false, diag.ReasonCode, diag, watch.Elapsed.TotalMilliseconds);
        }

        // Stage 3: optional entry validation
        if (string.IsNullOrWhiteSpace(manifest.Entry))
        {
            watch.Stop();
            return new PluginProbeResult(true, PluginReasonCodes.Ready, null, watch.Elapsed.TotalMilliseconds);
        }

        string entryPath;
        try
        {
            UpdateInstallPathPolicy.ValidateRelative(manifest.Entry);
            string candidate = SafeFiles.Child(pluginDir, manifest.Entry);
            if (!File.Exists(candidate))
            {
                watch.Stop();
                var diag = PluginDiagnosticsHelper.Create(
                    PluginReasonCodes.EntryMissing,
                    "plugin.entry",
                    $"找不到插件入口文件：{manifest.Entry}",
                    $"期望入口文件不存在：{manifest.Entry}",
                    elapsedMs: watch.Elapsed.TotalMilliseconds);
                return new PluginProbeResult(false, diag.ReasonCode, diag, watch.Elapsed.TotalMilliseconds);
            }
            entryPath = PluginInstaller.EnsurePlainFile(candidate, mustExist: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            watch.Stop();
            var diag = PluginDiagnosticsHelper.FromException(
                error,
                PluginReasonCodes.EntryInvalid,
                "plugin.entry",
                $"插件入口路径无效：{manifest.Entry}");
            return new PluginProbeResult(false, diag.ReasonCode, diag, watch.Elapsed.TotalMilliseconds);
        }

        // Stage 4: launch dry-run probe in an isolated Windows Job Object
        ProcessStartInfo? psi = BuildProbeStartInfo(entryPath, pluginDir, manifest, currentAppVersion, out string? launcherError);
        if (psi is null)
        {
            watch.Stop();
            var diag = PluginDiagnosticsHelper.Create(
                PluginReasonCodes.EntryInvalid,
                "plugin.entry",
                launcherError ?? "不支持的插件入口文件类型。",
                launcherError,
                elapsedMs: watch.Elapsed.TotalMilliseconds);
            return new PluginProbeResult(false, diag.ReasonCode, diag, watch.Elapsed.TotalMilliseconds);
        }

        int timeoutMs = Math.Clamp(manifest.ProbeTimeoutMs ?? DefaultProbeTimeoutMs, MinProbeTimeoutMs, MaxProbeTimeoutMs);
        return ExecuteProbeProcess(psi, manifest, timeoutMs, watch, cancellationToken);
    }

    private static ProcessStartInfo? BuildProbeStartInfo(
        string entryPath,
        string pluginDir,
        PluginPackageManifest manifest,
        string? currentAppVersion,
        out string? error)
    {
        error = null;
        string ext = Path.GetExtension(entryPath).ToLowerInvariant();
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = pluginDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        switch (ext)
        {
            case ".exe":
                psi.FileName = entryPath;
                break;
            case ".cmd":
            case ".bat":
                psi.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                psi.ArgumentList.Add("/d");
                psi.ArgumentList.Add("/c");
                psi.ArgumentList.Add(entryPath);
                break;
            case ".ps1":
                psi.FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                psi.ArgumentList.Add("-NoProfile");
                psi.ArgumentList.Add("-NonInteractive");
                psi.ArgumentList.Add("-ExecutionPolicy");
                psi.ArgumentList.Add("Bypass");
                psi.ArgumentList.Add("-File");
                psi.ArgumentList.Add(entryPath);
                break;
            default:
                error = $"不支持的插件入口文件类型：{ext}（目前支持 .exe / .cmd / .bat / .ps1）。";
                return null;
        }

        if (manifest.ProbeArgs is not null)
        {
            foreach (string arg in manifest.ProbeArgs)
                psi.ArgumentList.Add(arg);
        }

        psi.Environment["BLUEBOX_PLUGIN_ID"] = manifest.Id;
        psi.Environment["BLUEBOX_PLUGIN_VERSION"] = manifest.Version;
        psi.Environment["BLUEBOX_PLUGIN_DIR"] = pluginDir;
        psi.Environment["BLUEBOX_PLUGIN_MODE"] = "probe";
        psi.Environment["BLUEBOX_APP_VERSION"] = currentAppVersion ?? AppUpdateService.CurrentVersion;
        return psi;
    }

    private static PluginProbeResult ExecuteProbeProcess(
        ProcessStartInfo psi,
        PluginPackageManifest manifest,
        int timeoutMs,
        Stopwatch watch,
        CancellationToken cancellationToken)
    {
        IntPtr jobHandle = IntPtr.Zero;
        Process? process = null;
        try
        {
            process = new Process { StartInfo = psi };
            if (!process.Start())
            {
                watch.Stop();
                var diag = PluginDiagnosticsHelper.Create(
                    PluginReasonCodes.ProcessStartFailed,
                    "plugin.probe",
                    "无法启动插件试跑进程。",
                    $"启动入口失败：{manifest.Entry}",
                    elapsedMs: watch.Elapsed.TotalMilliseconds);
                return new PluginProbeResult(false, diag.ReasonCode, diag, watch.Elapsed.TotalMilliseconds);
            }

            if (OperatingSystem.IsWindows())
                jobHandle = TryAttachKillOnCloseJob(process);

            try { process.StandardInput.Close(); }
            catch { }

            Task<string> stdoutTask = ReadBoundedAsync(process.StandardOutput, StreamCaptureLimitChars);
            Task<string> stderrTask = ReadBoundedAsync(process.StandardError, StreamCaptureLimitChars);

            bool exited;
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeoutCts.CancelAfter(timeoutMs);
                try
                {
                    process.WaitForExitAsync(timeoutCts.Token).GetAwaiter().GetResult();
                    exited = true;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    exited = false;
                }
            }

            if (!exited)
            {
                KillProcessTree(process, jobHandle);
                WaitDrain(stdoutTask, stderrTask);
                watch.Stop();
                string details = FormatProcessOutput(stdoutTask, stderrTask, $"入口 {manifest.Entry} 在 {timeoutMs} ms 内未退出，已强制中止。");
                var diag = PluginDiagnosticsHelper.Create(
                    PluginReasonCodes.ProbeTimeout,
                    "plugin.probe",
                    $"插件试跑超时（超过 {timeoutMs} ms）。",
                    details,
                    elapsedMs: watch.Elapsed.TotalMilliseconds);
                return new PluginProbeResult(false, diag.ReasonCode, diag, watch.Elapsed.TotalMilliseconds);
            }

            WaitDrain(stdoutTask, stderrTask);
            int exitCode = process.ExitCode;
            watch.Stop();
            string stdoutTail = PluginDiagnosticsHelper.SanitizeText(stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : "", 2048);

            if (exitCode != 0)
            {
                string details = FormatProcessOutput(stdoutTask, stderrTask, $"入口 {manifest.Entry} 返回非零退出码 {exitCode}。");
                var diag = PluginDiagnosticsHelper.Create(
                    PluginReasonCodes.ProbeFailed,
                    "plugin.probe",
                    $"插件试跑失败（退出码 {exitCode}）。",
                    details,
                    exitCode: exitCode,
                    elapsedMs: watch.Elapsed.TotalMilliseconds);
                return new PluginProbeResult(false, diag.ReasonCode, diag, watch.Elapsed.TotalMilliseconds, stdoutTail);
            }

            return new PluginProbeResult(true, PluginReasonCodes.Ready, null, watch.Elapsed.TotalMilliseconds, stdoutTail);
        }
        catch (OperationCanceledException)
        {
            if (process is not null)
                KillProcessTree(process, jobHandle);
            throw;
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            if (process is not null)
                KillProcessTree(process, jobHandle);
            watch.Stop();
            var diag = PluginDiagnosticsHelper.FromException(
                error,
                PluginReasonCodes.ProcessStartFailed,
                "plugin.probe",
                $"无法启动插件入口：{manifest.Entry}");
            return new PluginProbeResult(false, diag.ReasonCode, diag, watch.Elapsed.TotalMilliseconds);
        }
        finally
        {
            if (jobHandle != IntPtr.Zero)
                CloseHandle(jobHandle);
            process?.Dispose();
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        char[] buf = new char[1024];
        bool truncated = false;
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
            {
                if (sb.Length < maxChars * 2)
                {
                    int take = Math.Min(read, maxChars * 2 - sb.Length);
                    sb.Append(buf, 0, take);
                    if (take < read) truncated = true;
                }
                else
                {
                    truncated = true;
                }
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        string text = sb.ToString();
        return truncated ? PluginDiagnosticsHelper.BoundText(text, maxChars) : text;
    }

    private static void WaitDrain(Task<string> stdoutTask, Task<string> stderrTask)
    {
        try { Task.WaitAll([stdoutTask, stderrTask], 500); }
        catch { }
    }

    private static string FormatProcessOutput(Task<string> stdoutTask, Task<string> stderrTask, string header)
    {
        string stderr = stderrTask.IsCompletedSuccessfully ? PluginDiagnosticsHelper.SanitizeText(stderrTask.Result, 2500) : "";
        string stdout = stdoutTask.IsCompletedSuccessfully ? PluginDiagnosticsHelper.SanitizeText(stdoutTask.Result, 1500) : "";
        var sb = new StringBuilder();
        sb.Append(header);
        if (!string.IsNullOrEmpty(stderr))
            sb.Append("\nstderr：\n").Append(stderr);
        if (!string.IsNullOrEmpty(stdout))
            sb.Append("\nstdout：\n").Append(stdout);
        return sb.ToString();
    }

    private static void KillProcessTree(Process process, IntPtr jobHandle)
    {
        try
        {
            if (jobHandle != IntPtr.Zero)
                TerminateJobObject(jobHandle, 1);
        }
        catch { }
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private static IntPtr TryAttachKillOnCloseJob(Process process)
    {
        IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
            int size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ptr, (uint)size))
                {
                    CloseHandle(job);
                    return IntPtr.Zero;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
            if (!AssignProcessToJobObject(job, process.Handle))
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }
            return job;
        }
        catch
        {
            CloseHandle(job);
            return IntPtr.Zero;
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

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
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
