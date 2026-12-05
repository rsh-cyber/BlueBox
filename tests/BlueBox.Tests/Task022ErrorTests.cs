using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using BlueBox.Desktop;

internal static class Task022ErrorTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string fixtures = Path.Combine(root, "task022-errors-" + Guid.NewGuid().ToString("N"));

        test("TASK-022 全局异常写入便携目录并保留脱敏调用栈", () =>
        {
            string portable = CreatePortable(fixtures, "sanitized");
            Exception failure;
            try
            {
                ThrowDiagnosticFailure();
                throw new Exception("没有触发预期的测试异常。");
            }
            catch (FileNotFoundException ex)
            {
                ex.Data["password"] = "TASK022_PRIVATE_DATA";
                failure = new InvalidDataException("TASK022_PRIVATE_OUTER", ex);
            }

            Check(Write(portable, "Dispatcher", failure), "未写入便携错误日志。");
            string report = ReadLog(portable);
            Check(report.Contains("蓝匣") && report.Contains("UTC") &&
                  report.Contains("DispatcherUnhandledException") && report.Contains("线程"), "诊断缺少来源或运行上下文。");
            Check(report.Contains(nameof(InvalidDataException)) && report.Contains(nameof(FileNotFoundException)) &&
                  report.Contains(nameof(ThrowDiagnosticFailure)), "诊断缺少内部异常或可读调用方法。");
            Check(!report.Contains("TASK022_PRIVATE") && !report.Contains("Task022ErrorTests.cs") &&
                  !report.Contains(portable), "日志包含异常消息、输入路径或源码位置。");
        });

        test("TASK-022 全局异常日志替换超限内容并限制异常链大小", () =>
        {
            string portable = CreatePortable(fixtures, "bounded");
            Directory.CreateDirectory(Path.Combine(portable, "Data"));
            File.WriteAllText(LogPath(portable), new string('x', 128 * 1024));
            Exception failure = new InvalidOperationException("TASK022_PRIVATE_DEEP_LEAF");
            for (int i = 0; i < 128; i++)
                failure = new IOException(new string('密', 2048), failure);

            Check(Write(portable, "AppDomain", failure, terminating: true), "无法替换超限日志。");
            Check(new FileInfo(LogPath(portable)).Length is > 0 and <= 32 * 1024, "日志超出字节上限。");
            string report = ReadLog(portable);
            Check(report.Contains("AppDomain.UnhandledException") && report.Contains("IOException") &&
                  report.Contains("退出"), "终止诊断没有记录故障来源和退出上下文。");
            Check(!report.Contains(new string('x', 100)) && !report.Contains("密"), "保留了超限旧日志或异常消息。");
        });

        test("TASK-022 并发全局异常报告保留一份完整的 UTF-8 诊断", () =>
        {
            string portable = CreatePortable(fixtures, "concurrent");
            int writes = 0;
            Parallel.For(0, 24, _ =>
            {
                var error = new AggregateException(new IOException("TASK022_PRIVATE_IO"),
                    new InvalidOperationException("TASK022_PRIVATE_TASK"));
                if (Write(portable, "UnobservedTask", error)) Interlocked.Increment(ref writes);
            });

            Check(writes > 0, "并发写入时没有成功的诊断。");
            string report = ReadLog(portable);
            Check(report.Split("TaskScheduler.UnobservedTaskException").Length == 2 &&
                  report.Contains(nameof(AggregateException)) && report.Contains(nameof(IOException)) &&
                  report.Contains(nameof(InvalidOperationException)) && report.EndsWith(Environment.NewLine),
                "并发诊断发生截断、交错或遗漏任务异常。");
            Check(Directory.EnumerateFileSystemEntries(Path.Combine(portable, "Data")).Count() == 1,
                "并发写入留下了临时日志。");
        });

        test("TASK-022 日志位置不可写时保留原有文件", () =>
        {
            string portable = CreatePortable(fixtures, "locked");
            string data = Path.Combine(portable, "Data");
            File.WriteAllText(data, "原有 Data 文件");
            Check(!Write(portable, "AppDomain", new IOException()), "把普通 Data 文件当成了目录。");
            Check(File.ReadAllText(data) == "原有 Data 文件", "修改了不可用的 Data 路径。");

            File.Delete(data);
            Directory.CreateDirectory(data);
            string log = LogPath(portable);
            File.WriteAllText(log, "上一次诊断");
            using (File.Open(log, FileMode.Open, FileAccess.Read, FileShare.None))
                Check(!Write(portable, "AppDomain", new IOException()), "被独占的旧日志遭到替换。");
            Check(File.ReadAllText(log) == "上一次诊断" && Directory.EnumerateFileSystemEntries(data).Count() == 1,
                "写入失败后修改了旧日志或留下临时文件。");
        });

        test("TASK-022 全局错误日志拒绝经目录联接重定向到其他目录", () =>
        {
            string portable = CreatePortable(fixtures, "redirected");
            string target = CreatePortable(fixtures, "target");
            string data = Path.Combine(portable, "Data");
            CreateJunction(data, target);
            try
            {
                Check(!Write(portable, "Dispatcher", new FileNotFoundException()), "日志经 Data 联接写到了其他目录。");
                Check(!Directory.EnumerateFileSystemEntries(target).Any(), "日志修改了联接目标。");
            }
            finally
            {
                Directory.Delete(data);
            }
        });

        test("TASK-022 界面只恢复明确的文件、数据和取消异常", () =>
        {
            foreach (Exception error in new Exception[]
            {
                new FileNotFoundException(), new UnauthorizedAccessException(),
                new InvalidDataException(), new OperationCanceledException()
            })
                Check(CanRecover(error), "无法恢复常见操作错误 " + error.GetType().Name);

            foreach (Exception error in new Exception[]
            {
                new InvalidOperationException(), new NullReferenceException(), new OutOfMemoryException(),
                new IOException("包装异常", new AccessViolationException())
            })
                Check(!CanRecover(error), "可能导致不安全的继续执行 " + error.GetType().Name);
        });
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDiagnosticFailure() => throw new FileNotFoundException(
        "TASK022_PRIVATE_EXCEPTION https://example.invalid/?token=secret", @"D:\TASK022_PRIVATE_PATH\秘密.txt");

    private static string CreatePortable(string fixtures, string name) => Directory.CreateDirectory(Path.Combine(fixtures, name)).FullName;

    private static string LogPath(string portable) => Path.Combine(portable, "Data", "last-error.log");

    private static string ReadLog(string portable) => new UTF8Encoding(false, true).GetString(File.ReadAllBytes(LogPath(portable)));

    private static MethodInfo GetLogMethod(string name) => typeof(App).Assembly.GetType("BlueBox.Desktop.DesktopErrorLog")?
        .GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("蓝匣尚未提供全局错误日志写入和恢复判断。");

    private static bool Write(string portable, string source, Exception failure, bool terminating = false)
    {
        MethodInfo write = GetLogMethod("TryWrite");
        object origin = Enum.Parse(write.GetParameters()[1].ParameterType, source);
        return (bool)write.Invoke(null, [portable, origin, failure, terminating])!;
    }

    private static bool CanRecover(Exception error) => (bool)GetLogMethod("CanRecoverUiFailure").Invoke(null, [error])!;

    private static void CreateJunction(string link, string target)
    {
        string QuotePowerShell(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        string command = "$ErrorActionPreference = 'Stop'\nNew-Item -ItemType Junction -Path " + QuotePowerShell(link) +
            " -Target " + QuotePowerShell(target) + " | Out-Null";
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            CreateNoWindow = true,
            UseShellExecute = false,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(command)) }
        }) ?? throw new InvalidOperationException("无法启动目录联接测试。");
        if (!process.WaitForExit(10000))
        {
            process.Kill();
            throw new TimeoutException("创建测试目录联接超时。");
        }
        Check(process.ExitCode == 0 && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0,
            "未能创建测试目录联接。");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
