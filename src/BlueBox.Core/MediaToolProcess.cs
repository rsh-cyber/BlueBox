using System.ComponentModel;
using System.Diagnostics;

namespace BlueBox.Core;

internal static class MediaToolProcess
{
    internal static T Run<T>(ProcessStartInfo info, CancellationToken token, Func<Process, CancellationToken, Task<T>> capture)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException("无法启动 " + Path.GetFileName(info.FileName));
        using var input = info.RedirectStandardInput ? process.StandardInput.BaseStream : null;
        using var output = info.RedirectStandardOutput ? process.StandardOutput : null;
        using var error = info.RedirectStandardError ? process.StandardError : null;
        Task<T>? pending = null;
        try
        {
            pending = capture(process, token);
            // Redirected anonymous pipes may not honor cancellation once an OS read has started.
            return pending.WaitAsync(token).GetAwaiter().GetResult();
        }
        finally
        {
            if (pending is { IsCompletedSuccessfully: false }) ObserveFault(pending);
            StopAndWait(process);
        }
    }

    internal static void ObserveFault(Task pending) =>
        _ = pending.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private static void StopAndWait(Process process)
    {
        try
        {
            if (process.HasExited) return;
            process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or AggregateException) { }

        try { _ = process.WaitForExit(1000); }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
    }
}
