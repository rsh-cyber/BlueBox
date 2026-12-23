using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Core;

// One proof belongs to one policy, never to the process, the wire or a staging journal.
// Keep the original content digest immutable. A metadata-only change may refresh the
// stamp only after a successful strong comparison against that digest.
internal sealed class CoPackageProof
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public long Creation, Access, Write, Change;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out BasicInfo info, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle file, IntPtr volumeName,
        uint volumeNameSize, out uint serial, out uint maximumComponentLength, out uint fileSystemFlags,
        StringBuilder fileSystemName, uint fileSystemNameSize);

    private readonly record struct Stamp(string Identity, long Length, long Write, long Change, uint Attributes);

    private static Stamp? ReadStamp(FileStream file)
    {
        // NTFS ChangeTime also changes on an in-place edit followed by restoration of mtime.
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var fileSystem = new StringBuilder(32);
            if (!GetVolumeInformationByHandleW(file.SafeFileHandle, IntPtr.Zero, 0, out _, out _, out _,
                    fileSystem, (uint)fileSystem.Capacity) ||
                !fileSystem.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase) ||
                !GetFileInformationByHandleEx(file.SafeFileHandle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>()) ||
                basic.Change <= 0) return null;
            return new(ProbeSource.WindowsIdentity(file.SafeFileHandle), file.Length, basic.Write, basic.Change, basic.Attributes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return null; }
    }

    private readonly object gate = new();
    private readonly string path;
    private readonly string digest;
    private Stamp? last;
    private int strongReads = 1;
    internal int StrongReads => Volatile.Read(ref strongReads);

    private CoPackageProof(string path, string digest, Stamp? stamp)
    {
        this.path = path;
        this.digest = digest;
        last = stamp;
    }

    internal static (string Hash, long Length, CoPackageProof? Proof) HashAndCapture(FileStream file, CancellationToken token)
    {
        var preStamp = ReadStamp(file);
        long preLen = file.Length;
        file.Position = 0;
        string hash = SafeFiles.HashStream(file, token);
        var postStamp = ReadStamp(file);
        long postLen = file.Length;
        file.Position = 0;
        if (preLen != postLen) throw new InvalidDataException("input-changed");
        return (hash, preLen, preStamp != null && preStamp == postStamp ? new(file.Name, hash, preStamp) : null);
    }

    internal CoPackageProof Fork()
    {
        lock (gate) return new(path, digest, last);
    }

    internal bool Verify(FileStream file, string expected, CancellationToken token, bool force = false)
    {
        if (!string.Equals(file.Name, path, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(expected, digest, StringComparison.OrdinalIgnoreCase)) return false;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            var stamp = ReadStamp(file);
            if (!force && stamp != null && stamp == last) return true;
            last = null;
            long length = file.Length;
            file.Position = 0;
            Interlocked.Increment(ref strongReads);
            if (!string.Equals(SafeFiles.HashStream(file, token), digest, StringComparison.OrdinalIgnoreCase)) return false;
            var after = ReadStamp(file);
            if (file.Length != length || stamp != null && after != null && stamp != after) return false;
            if (stamp == after) last = stamp;
            return true;
        }
    }
}
