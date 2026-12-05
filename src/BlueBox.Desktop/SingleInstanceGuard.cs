using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace BlueBox.Desktop;

internal sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultMutexName = @"Global\BlueBox.Desktop.SingleInstance.v1";
    public const string AlreadyRunningMessage = "已有蓝匣实例正在运行，请关掉后重试。";

    private readonly string _mutexName;
    private readonly bool _checkExistingBlueBoxWindows;

    private Mutex? _mutex;
    private bool _ownsMutex;
    private int _disposed;

    public SingleInstanceGuard(
        string mutexName = DefaultMutexName,
        bool checkExistingBlueBoxWindows = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mutexName);
        _mutexName = mutexName;
        _checkExistingBlueBoxWindows = checkExistingBlueBoxWindows;
    }

    public bool TryAcquire(TimeSpan? waitTimeout = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_ownsMutex) return true;

        TimeSpan timeout = waitTimeout ?? TimeSpan.FromMilliseconds(400);
        Mutex? mutex = null;
        bool acquired = false;
        try
        {
            mutex = new Mutex(initiallyOwned: false, _mutexName);
            try
            {
                acquired = mutex.WaitOne(timeout);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Another instance (for example running elevated) already holds this Global mutex.
            mutex?.Dispose();
            return false;
        }

        if (!acquired)
        {
            mutex.Dispose();
            return false;
        }

        if (_checkExistingBlueBoxWindows && HasExistingBlueBoxWindow())
        {
            try { mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
            mutex.Dispose();
            return false;
        }

        _mutex = mutex;
        _ownsMutex = true;
        return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        Mutex? mutex = Interlocked.Exchange(ref _mutex, null);
        if (mutex != null)
        {
            if (_ownsMutex)
            {
                _ownsMutex = false;
                try { mutex.ReleaseMutex(); }
                catch (ApplicationException) { }
                catch (ObjectDisposedException) { }
            }
            mutex.Dispose();
        }
    }

    private static bool HasExistingBlueBoxWindow()
    {
        bool found = false;
        uint currentPid = (uint)Environment.ProcessId;
        _ = EnumWindows((hwnd, lParam) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == currentPid) return true;

            string title = ReadWindowTitle(hwnd);
            if (!title.StartsWith("蓝匣", StringComparison.Ordinal)) return true;

            string className = ReadWindowClass(hwnd);
            if (!className.StartsWith("HwndWrapper[", StringComparison.Ordinal)) return true;
            if (className.StartsWith("HwndWrapper[BlueBox.Tests", StringComparison.OrdinalIgnoreCase)) return true;

            if (!IsBlueBoxGuiProcess(pid, className)) return true;

            found = true;
            return false;
        }, 0);

        return found;
    }

    private static bool IsBlueBoxGuiProcess(uint pid, string className)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            string name = process.ProcessName;
            if (name.Equals("BlueBox.Tests", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return className.StartsWith("HwndWrapper[BlueBox", StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string ReadWindowTitle(nint hwnd)
    {
        int length = GetWindowTextLength(hwnd);
        if (length <= 0) return "";
        var buffer = new StringBuilder(length + 1);
        _ = GetWindowText(hwnd, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    private static string ReadWindowClass(nint hwnd)
    {
        var buffer = new StringBuilder(256);
        int written = GetClassName(hwnd, buffer, buffer.Capacity);
        return written > 0 ? buffer.ToString(0, written) : "";
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hWnd, StringBuilder lpClassName, int nMaxCount);
}
