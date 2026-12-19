using System.Runtime.InteropServices;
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

    private readonly record struct Stamp(string Identity, long Length, long Write, long Change, uint Attributes);

    private static Stamp? ReadStamp(FileStream file)
    {
        // ProbeSource.Id includes absolute path, volume/file ID, length and last-write time.
        // NTFS ChangeTime also changes on an in-place edit followed by restoration of mtime.
        if (!OperatingSystem.IsWindows() ||
            !GetFileInformationByHandleEx(file.SafeFileHandle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>()) ||
            basic.Change <= 0) return null;
        return new(ProbeSource.Id(file), file.Length, basic.Write, basic.Change, basic.Attributes);
    }

    private readonly object gate = new();
    private readonly string path;
    private readonly string digest;
    private Stamp? last;
    internal int StrongReads { get; private set; }

    internal CoPackageProof(FileStream file, string sha256)
    {
        path = file.Name;
        digest = sha256;
        last = ReadStamp(file);
        StrongReads = 1;
    }

    internal bool Verify(FileStream file, string expected, CancellationToken token, bool force = false)
    {
        if (file.Name != path || expected != digest) return false;
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            var stamp = ReadStamp(file);
            if (!force && stamp != null && stamp == last) return true;
            last = null;
            file.Position = 0;
            StrongReads++;
            if (SafeFiles.HashStream(file, token) != digest) return false;
            if (stamp == ReadStamp(file)) last = stamp;
            return true;
        }
    }
}
