using System.Diagnostics;
using System.IO;
using BlueBox.Core;

internal static class Task042SubprocessTests
{
    internal const string ChildArgument = "--task042-media-child";

    internal static int RunChild(string[] args)
    {
        if (args.Length != 2) return 2;
        if (args[1] == "hang")
        {
            Thread.Sleep(TimeSpan.FromSeconds(30));
            return 3;
        }
        if (args[1] != "normal") return 2;
        Console.Write("known-out");
        Console.Error.Write("known-error");
        return 7;
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-042 子进程截止时可打断未响应的读端并等待退出", () =>
        {
            int childId = 0;
            using var caller = new CancellationTokenSource();
            var watch = Stopwatch.StartNew();
            try
            {
                MediaToolProcess.Run(Sample("hang"), caller.Token, (process, _) =>
                {
                    childId = process.Id;
                    caller.CancelAfter(TimeSpan.FromMilliseconds(150));
                    return process.StandardOutput.ReadLineAsync();
                });
                throw new InvalidDataException("没有取消挂起的管道读取。");
            }
            catch (OperationCanceledException) when (caller.IsCancellationRequested) { }

            Check(childId > 0 && watch.Elapsed < TimeSpan.FromSeconds(5), "取消没有在限定时间内结束。");
            Check(HasExited(childId), "取消后测试子进程仍在运行。");
        });

        test("TASK-042 子进程遇到采集错误时保留原始异常并关闭子进程", () =>
        {
            int childId = 0;
            try
            {
                MediaToolProcess.Run(Sample("hang"), CancellationToken.None, (process, _) =>
                {
                    childId = process.Id;
                    return Task.FromException<int>(new InvalidDataException("fixture-evidence"));
                });
                throw new InvalidDataException("没有传播采集错误。");
            }
            catch (InvalidDataException error) when (error.Message == "fixture-evidence") { }
            Check(childId > 0 && HasExited(childId), "采集出错后测试子进程仍在运行。");
        });

        test("TASK-042 子进程正常退出保留标准输出、错误输出和退出码", () =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var result = MediaToolProcess.Run(Sample("normal"), deadline.Token, async (process, token) =>
            {
                var output = process.StandardOutput.ReadToEndAsync(token);
                var errors = process.StandardError.ReadToEndAsync(token);
                await process.WaitForExitAsync(token).ConfigureAwait(false);
                return (process.ExitCode, await output.ConfigureAwait(false), await errors.ConfigureAwait(false));
            });
            Check(result == (7, "known-out", "known-error"), "退出码或日志被误吞。");
        });

        test("TASK-042 按已探测视频时长限制转码时间并处理缺失或异常时长", () =>
        {
            Check(VideoConversionService.ConversionTimeout(double.NaN) == TimeSpan.FromSeconds(120) &&
                VideoConversionService.ConversionTimeout(-1) == TimeSpan.FromSeconds(120) &&
                VideoConversionService.ConversionTimeout(5) == TimeSpan.FromSeconds(120) &&
                VideoConversionService.ConversionTimeout(250) > TimeSpan.FromSeconds(120) &&
                VideoConversionService.ConversionTimeout(double.MaxValue) == TimeSpan.FromSeconds(1800),
                "转码超时超过允许区间或没有按时长变化。");
        });

        test("TASK-042 视频临时文件尚被占用时清理不覆盖原错误", () =>
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "task042-media-cleanup")).FullName;
            string path = Path.Combine(folder, "scratch.mp4");
            File.WriteAllBytes(path, [1, 2, 3]);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                VideoConversionService.DeleteTemporaryOutput(path);
                Check(File.Exists(path), "对占用中的临时文件产生了意外副作用。");
            }
            VideoConversionService.DeleteTemporaryOutput(path);
            Check(!File.Exists(path), "解除占用后没有清理临时输出。");
        });
    }

    private static ProcessStartInfo Sample(string mode)
    {
        string host = Environment.ProcessPath ?? throw new InvalidOperationException("找不到当前测试宿主。");
        var info = new ProcessStartInfo(host)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(Task042SubprocessTests).Assembly.Location);
        info.ArgumentList.Add(ChildArgument);
        info.ArgumentList.Add(mode);
        return info;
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
