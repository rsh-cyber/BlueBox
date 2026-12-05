using System.Diagnostics;
using System.Globalization;
using System.IO;
using BlueBox.Core;

internal static class Task043EngineProbeTests
{
    internal const string ChildArgument = "--task043-probe-child";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-043 本地引擎自检缺失程序时不尝试启动子进程", () =>
        {
            var catalog = new LocalTranslationCatalog(Path.Combine(root, "task043-probe", "missing"));
            using var manager = new LocalLlamaServerManager(null, null, _ =>
                throw new InvalidOperationException("缺失引擎时调用了启动钩子。"));
            var result = manager.ProbeEngineAsync(catalog).GetAwaiter().GetResult();
            Check(!result.Success && result.Devices.Count == 0 &&
                result.Summary.Contains(LocalTranslationCatalog.EngineExecutableName, StringComparison.Ordinal), "缺失引擎时未给出明确结果。");
        });

        test("TASK-043 无需 GGUF 即可识别多个加速设备并排除普通日志", () =>
        {
            var catalog = Sample(root, "devices");
            using var manager = new LocalLlamaServerManager(null, null, path =>
            {
                Check(path == catalog.EngineExecutablePath, "自检没有使用当前目录的引擎路径。");
                return CreateProbeProcess("devices");
            });
            var status = manager.CurrentStatus;
            Check(!catalog.GetAllModels().Any(catalog.IsDownloaded), "探测夹具预先存在 GGUF。");
            var result = manager.ProbeEngineAsync(catalog).GetAwaiter().GetResult();
            Check(result.Success &&
                result.Devices.SequenceEqual([
                    "Vulkan0: Test NVIDIA GPU (7899 MiB, 7131 MiB free)",
                    "Vulkan1: Test AMD GPU (16384 MiB, 15500 MiB free)"]) &&
                result.Summary.Contains("2 个加速设备", StringComparison.Ordinal),
                "设备数、驱动日志过滤或设备详情有误。");
            Check(manager.CurrentStatus == status, "自检修改了常驻服务状态。");
        });

        test("TASK-043 本地引擎自检在没有加速设备时返回纯 CPU 路径", () =>
        {
            using var manager = new LocalLlamaServerManager(null, null, _ => CreateProbeProcess("cpu"));
            var result = manager.ProbeEngineAsync(Sample(root, "cpu")).GetAwaiter().GetResult();
            Check(result.Success && result.Devices.Count == 0 && result.Summary.Contains("纯 CPU", StringComparison.Ordinal),
                "无显卡时没有保留纯 CPU 推理路径。");
        });

        test("TASK-043 本地引擎自检非零退出保留精简错误尾行", () =>
        {
            using var manager = new LocalLlamaServerManager(null, null, _ => CreateProbeProcess("failed"));
            var result = manager.ProbeEngineAsync(Sample(root, "failed")).GetAwaiter().GetResult();
            Check(!result.Success && result.Devices.Count == 0 &&
                result.Summary.Contains("7", StringComparison.Ordinal) &&
                result.Summary.Contains("fixture device enumeration failed", StringComparison.Ordinal) &&
                result.Summary.Length < 400, "非零退出码或错误尾行丢失，或错误输出未限制长度。");
        });

        test("TASK-043 本地引擎自检超时强杀子进程并保留最近诊断", () =>
        {
            var catalog = Sample(root, "timeout");
            string pidPath = Path.Combine(catalog.PortableRoot, $"probe-{Guid.NewGuid():N}.pid");
            using var manager = new LocalLlamaServerManager(null, null, _ => CreateProbeProcess("hang", pidPath));
            var watch = Stopwatch.StartNew();
            var result = manager.ProbeEngineAsync(catalog, timeout: TimeSpan.FromSeconds(3))
                .WaitAsync(TimeSpan.FromSeconds(7)).GetAwaiter().GetResult();
            Check(!result.Success && result.Summary.Contains("超时", StringComparison.Ordinal) &&
                result.Summary.Contains("fixture device enumeration in progress", StringComparison.Ordinal),
                "超时没有给出独立状态和截获的诊断尾行。");
            Check(watch.Elapsed < TimeSpan.FromSeconds(7) && HasExited(ReadPid(pidPath)), "超时后自检进程未及时退出。");
        });

        test("TASK-043 本地引擎自检传播主动取消并终止子进程", () =>
        {
            var catalog = Sample(root, "cancelled");
            string pidPath = Path.Combine(catalog.PortableRoot, $"probe-{Guid.NewGuid():N}.pid");
            using var manager = new LocalLlamaServerManager(null, null, _ => CreateProbeProcess("hang", pidPath));
            using var cancellation = new CancellationTokenSource();
            var pending = manager.ProbeEngineAsync(catalog, cancellation.Token, TimeSpan.FromSeconds(8));
            int? child = null;
            var watch = Stopwatch.StartNew();
            try
            {
                while (watch.Elapsed < TimeSpan.FromSeconds(5))
                {
                    if (TryReadPid(pidPath, out int pid))
                    {
                        child = pid;
                        break;
                    }
                    Thread.Sleep(20);
                }
                Check(child.HasValue, "自检取消夹具没有启动。");
            }
            finally { cancellation.Cancel(); }

            try
            {
                pending.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                throw new InvalidDataException("主动取消被当成普通自检失败。");
            }
            catch (OperationCanceledException error) when (error.CancellationToken == cancellation.Token) { }
            Check(HasExited(child.GetValueOrDefault()), "取消后自检进程未退出。");
        });

        test("TASK-043 自检主进程正常退出后清理仍在运行的派生进程", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var catalog = Sample(root, "descendants");
            string pidPath = Path.Combine(catalog.PortableRoot, $"probe-descendant-{Guid.NewGuid():N}.pid");
            using var manager = new LocalLlamaServerManager(null, null, _ => CreateProbeProcess("descendants", pidPath));
            try
            {
                var result = manager.ProbeEngineAsync(catalog, timeout: TimeSpan.FromSeconds(5))
                    .WaitAsync(TimeSpan.FromSeconds(8)).GetAwaiter().GetResult();
                Check(result.Success && result.Devices.Count == 0, "派生进程保留了管道，主进程正常退出未被识别。");
                int childId = ReadPid(pidPath);
                Check(SpinWait.SpinUntil(() => HasExited(childId), TimeSpan.FromSeconds(2)),
                    "自检主进程退出后仍有派生进程。");
            }
            finally
            {
                if (TryReadPid(pidPath, out int childId) && !HasExited(childId))
                {
                    using var descendant = Process.GetProcessById(childId);
                    try { descendant.Kill(); descendant.WaitForExit(1000); }
                    catch (InvalidOperationException) { }
                }
            }
        });
    }

    internal static ProcessStartInfo CreateProbeProcess(string scenario, string? pidPath = null)
    {
        string host = Environment.ProcessPath ?? throw new InvalidOperationException("找不到当前测试宿主。");
        var startInfo = new ProcessStartInfo(host);
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            startInfo.ArgumentList.Add(typeof(Task043EngineProbeTests).Assembly.Location);
        startInfo.ArgumentList.Add(ChildArgument);
        startInfo.ArgumentList.Add(scenario);
        if (pidPath != null) startInfo.ArgumentList.Add(pidPath);
        return startInfo;
    }

    internal static int RunChild(string[] args)
    {
        if (args.Length is < 3 or > 4 || args[^1] != "--list-devices") return 2;
        switch (args[1])
        {
            case "devices":
                Console.WriteLine("ggml_driver: cache information (128 MiB, 64 MiB free)");
                Console.WriteLine("Available devices:");
                Console.WriteLine("  Vulkan0: Test NVIDIA GPU (7899 MiB, 7131 MiB free)");
                Console.WriteLine("  Vulkan1: Test AMD GPU (16384 MiB, 15500 MiB free)");
                Console.Error.WriteLine("ggml_vulkan: found 2 Vulkan devices");
                Console.Error.WriteLine("  Vulkan0: Test NVIDIA GPU (7899 MiB, 7131 MiB free)");
                Console.Error.WriteLine("CPU: Samples (4096 MiB, 1024 MiB free)");
                Console.WriteLine(new string('z', 80_000));
                return 0;
            case "cpu":
                Console.WriteLine("Available devices:");
                Console.WriteLine("  (none)");
                Console.Error.WriteLine("ggml_vulkan: generic loader banner");
                return 0;
            case "failed":
                Console.Error.WriteLine(new string('x', 80_000));
                Console.Error.WriteLine("fixture device enumeration failed");
                return 7;
            case "hang":
                Console.Error.WriteLine("fixture device enumeration in progress");
                Console.Error.Flush();
                if (args.Length == 4) File.WriteAllText(args[2], Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                Thread.Sleep(TimeSpan.FromSeconds(25));
                return 3;
            case "descendants" when args.Length == 4:
                // Exceed the redirected pipe capacity so the process has joined the job before spawning.
                Console.WriteLine(new string('x', 80_000));
                Console.Out.Flush();
                var descendantInfo = CreateProbeProcess("owned-descendant");
                descendantInfo.UseShellExecute = false;
                descendantInfo.CreateNoWindow = true;
                descendantInfo.ArgumentList.Add("--list-devices");
                using (var descendant = Process.Start(descendantInfo) ?? throw new InvalidOperationException("派生进程未能启动。"))
                    File.WriteAllText(args[2], descendant.Id.ToString(CultureInfo.InvariantCulture));
                Console.WriteLine("Available devices:");
                Console.WriteLine("  (none)");
                return 0;
            case "owned-descendant":
                Thread.Sleep(TimeSpan.FromSeconds(25));
                return 3;
            default:
                return 2;
        }
    }

    private static LocalTranslationCatalog Sample(string root, string scenario)
    {
        var catalog = new LocalTranslationCatalog(Path.Combine(root, "task043-probe", scenario));
        Directory.CreateDirectory(catalog.EngineDirectory);
        File.WriteAllBytes(catalog.EngineExecutablePath, "MZ"u8.ToArray());
        return catalog;
    }

    private static int ReadPid(string path)
    {
        if (TryReadPid(path, out int pid)) return pid;
        throw new InvalidDataException("没有读到自检子进程的 PID。");
    }

    private static bool TryReadPid(string path, out int pid)
    {
        pid = 0;
        try { return int.TryParse(File.ReadAllText(path), NumberStyles.None, CultureInfo.InvariantCulture, out pid) && pid > 0; }
        catch (IOException) { return false; }
    }

    private static bool HasExited(int childId)
    {
        try
        {
            using var process = Process.GetProcessById(childId);
            return process.HasExited;
        }
        catch (ArgumentException) { return true; }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
