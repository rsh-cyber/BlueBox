using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

// This metadata fingerprint is a short-lived cursor guard, not a file content hash.
internal static class ProbeSource
{
    internal static string Id(FileStream stream)
    {
        string value = $"{stream.Name}\n{stream.Length}\n{File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks}\n{Identity(stream)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    internal static void RequireDistinct(FileStream first, FileStream second)
    {
        if (Identity(first) == Identity(second)) throw new ArgumentException("核验对象不能引用同一个文件或其硬链接。");
    }

    internal static bool HasMultipleLinks(FileStream stream) => OperatingSystem.IsWindows() &&
        GetFileInformationByHandle(stream.SafeFileHandle, out var info) && info.Links > 1;

    internal static uint WindowsLinkCount(SafeFileHandle file) =>
        GetFileInformationByHandle(file, out var info) ? info.Links :
            throw new IOException("无法核对项目文件链接数。", new Win32Exception(Marshal.GetLastWin32Error()));

    private static string Identity(FileStream stream)
    {
        if (!OperatingSystem.IsWindows()) return Path.GetFullPath(stream.Name);
        return WindowsIdentity(stream.SafeFileHandle);
    }

    internal static string WindowsIdentity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("无法核对源文件标识。", new Win32Exception(Marshal.GetLastWin32Error()));
        return $"{info.Volume:X8}{info.IndexHigh:X8}{info.IndexLow:X8}";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, LengthHigh, LengthLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);
}
