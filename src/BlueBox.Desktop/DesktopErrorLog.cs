using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace BlueBox.Desktop;

internal enum DesktopErrorSource
{
    Dispatcher,
    AppDomain,
    UnobservedTask
}

internal static class DesktopErrorLog
{
    private const int MaxLogBytes = 32 * 1024;
    private const int MaxReportCharacters = MaxLogBytes / 3;
    private const int MaxExceptions = 8;
    private const int MaxFramesPerException = 24;
    private const int MaxSymbolLength = 192;
    private const string Truncation = "… 诊断已截短。";

    internal static bool CanRecoverUiFailure(Exception exception)
    {
        for (int depth = 0; depth < MaxExceptions; depth++)
        {
            if (exception is not (IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException))
                return false;
            if (exception.InnerException is not { } inner)
                return true;
            exception = inner;
        }
        return false;
    }

    internal static bool TryWrite(string baseDirectory, DesktopErrorSource source, Exception? failure, bool terminating)
    {
        string? temporary = null;
        try
        {
            if (!IsPlainDirectoryTree(baseDirectory)) return false;
            string data = Path.Combine(baseDirectory, "Data");
            if (ReadAttributes(data) is null) Directory.CreateDirectory(data);
            if (!IsPlainDirectoryTree(data)) return false;

            string log = Path.Combine(data, "last-error.log");
            if (!CanReplaceLog(log)) return false;
            byte[] report = Encoding.UTF8.GetBytes(Format(source, failure, terminating));

            // Unique sibling files keep simultaneous writes independent and leave a complete last report.
            string pending = Path.Combine(data, $".last-error-{Guid.NewGuid():N}.tmp");
            using (var file = File.Open(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporary = pending;
                file.Write(report);
            }

            if (!IsPlainDirectoryTree(data) || !CanReplaceLog(log)) return false;
            File.Move(pending, log, overwrite: true);
            temporary = null;
            return true;
        }
        catch (Exception)
        {
            // Diagnostics must never obscure or replace the original failure.
            return false;
        }
        finally
        {
            if (temporary is not null)
            {
                try
                {
                    if (IsPlainDirectoryTree(Path.GetDirectoryName(temporary)!)) File.Delete(temporary);
                }
                catch (Exception) { }
            }
        }
    }

    private static bool IsPlainDirectoryTree(string path)
    {
        for (DirectoryInfo? directory = new(path); directory is not null; directory = directory.Parent)
        {
            FileAttributes attributes = File.GetAttributes(directory.FullName);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                return false;
        }
        return true;
    }

    private static FileAttributes? ReadAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static bool CanReplaceLog(string path) => ReadAttributes(path) is not { } attributes ||
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    private static string Format(DesktopErrorSource source, Exception? failure, bool terminating)
    {
        string origin = source switch
        {
            DesktopErrorSource.Dispatcher => "DispatcherUnhandledException",
            DesktopErrorSource.AppDomain => "AppDomain.UnhandledException",
            DesktopErrorSource.UnobservedTask => "TaskScheduler.UnobservedTaskException",
            _ => "未处理异常"
        };
        var report = new StringBuilder(1024);
        report.Append("蓝匣 ").AppendLine(typeof(DesktopErrorLog).Assembly.GetName().Version?.ToString());
        report.Append("UTC ").AppendLine(DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        report.Append("来源：").AppendLine(origin);
        report.Append("进程：").Append(Environment.ProcessId).Append("  线程：").AppendLine(Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture));
        report.Append("退出状态：").AppendLine(terminating ? "交由运行时处理" : "允许继续运行");
        if (failure is not null)
        {
            int remaining = MaxExceptions;
            AppendException(report, failure, 0, ref remaining);
        }
        else
            report.AppendLine("运行时没有提供 Exception 实例。");

        if (report.Length > MaxReportCharacters)
        {
            report.Length = MaxReportCharacters - Truncation.Length - 2 * Environment.NewLine.Length;
            report.AppendLine().AppendLine(Truncation);
        }
        return report.ToString();
    }

    private static void AppendException(StringBuilder report, Exception failure, int depth, ref int remaining)
    {
        if (remaining == 0 || report.Length >= MaxReportCharacters) return;
        remaining--;
        report.Append(' ', depth * 2).Append("异常：");
        AppendSymbol(report, failure.GetType().FullName);
        report.AppendLine();

        // Extract method symbols only. Exception messages, data, source paths and arguments can contain private input.
        var stack = new StackTrace(failure, fNeedFileInfo: false);
        for (int i = 0; i < Math.Min(stack.FrameCount, MaxFramesPerException) && report.Length < MaxReportCharacters; i++)
        {
            var method = stack.GetFrame(i)?.GetMethod();
            if (method is null) continue;
            report.Append(' ', depth * 2 + 2).Append("at ");
            if (method.DeclaringType is { } type)
            {
                AppendSymbol(report, type.FullName);
                report.Append('.');
            }
            AppendSymbol(report, method.Name);
            report.AppendLine();
        }
        if (stack.FrameCount > MaxFramesPerException)
            report.Append(' ', depth * 2 + 2).AppendLine(Truncation);

        if (failure is AggregateException aggregate)
        {
            foreach (Exception inner in aggregate.InnerExceptions)
            {
                if (remaining == 0 || report.Length >= MaxReportCharacters)
                {
                    report.Append(' ', depth * 2 + 2).AppendLine(Truncation);
                    break;
                }
                AppendException(report, inner, depth + 1, ref remaining);
            }
        }
        else if (failure.InnerException is { } inner)
        {
            if (remaining == 0)
                report.Append(' ', depth * 2 + 2).AppendLine(Truncation);
            else
                AppendException(report, inner, depth + 1, ref remaining);
        }
    }

    private static void AppendSymbol(StringBuilder report, string? symbol)
    {
        if (string.IsNullOrEmpty(symbol))
        {
            report.Append("未知");
            return;
        }
        foreach (char character in symbol.AsSpan(0, Math.Min(symbol.Length, MaxSymbolLength)))
            report.Append(char.IsLetterOrDigit(character) || character is '.' or '_' or '+' or '<' or '>' or '`' or '|' ? character : '?');
        if (symbol.Length > MaxSymbolLength) report.Append('…');
    }
}
