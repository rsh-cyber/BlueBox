using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using BlueBox.Core;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Desktop;

internal sealed class CoTraceStep : IDisposable
{
    internal const string Prefix = "BlueBox.CoTrace.";
    private readonly string profile, leasePath;
    private readonly CoTraceLimits limits;
    private readonly Dictionary<string,FileStream> pins = new(StringComparer.OrdinalIgnoreCase);
    private readonly FileStream lease;
    private bool registered, binCreated, sampleCreated, tempCreated, disposed;
    internal string BinDir { get; }
    internal string SampleRoot { get; }
    internal string TempRoot { get; }
    internal SecurityIdentifier Sid { get; }
    internal bool CleanupFailed { get; private set; }

    private static string Bin(string root, string id) => Path.Combine(root, ".trace-bin-" + id);
    private static string Sample(string root, string id) => Path.Combine(root, "steps", id + "-sample");
    private static string Temp(string root, string id) => Path.Combine(root, "steps", id + "-temp");

    internal CoTraceStep(string root, CoTraceLimits limits)
    {
        this.limits = limits;
        limits.Validate();
        root = CoWorkerImage.LocalPath(root);
        Directory.CreateDirectory(CoWorkerImage.LocalPath(Path.Combine(root,"steps")));
        string id = Guid.NewGuid().ToString("N");
        profile = Prefix + id;
        Sid = CoWorkerSandbox.DeriveSid(profile);
        BinDir = Bin(root,id);
        SampleRoot = Sample(root,id);
        TempRoot = Temp(root,id);
        leasePath = Path.Combine(root, ".trace-" + id + ".lease");
        lease = new FileStream(leasePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            lease.Write(Encoding.ASCII.GetBytes(profile));
            lease.Flush(true);
            using var identity = WindowsIdentity.GetCurrent();
            // The second ACE also names our user, never the sandbox SID.
            CoWorkerSandbox.CreatePrivateDirectory(BinDir, identity.User!, writable: false);
            binCreated = true;
            CoWorkerSandbox.CreatePrivateDirectory(SampleRoot, Sid, writable: false);
            sampleCreated = true;
            CoWorkerSandbox.CreatePrivateDirectory(TempRoot, Sid, writable: true);
            tempCreated = true;
            Directory.CreateDirectory(CoWorkerImage.LocalPath(Path.Combine(TempRoot, "Packages", profile, "AC", "Temp")));
        }
        catch { Dispose(); throw; }
    }

    internal void RegisterProfile()
    {
        CoWorkerSandbox.Register(profile, Sid);
        registered = true;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    private static void CheckPath(FileStream file, string expected)
    {
        CoTracePlanBuilder.RequireSingleLink(file, "input-changed");
        var path = new StringBuilder(32768);
        uint n = GetFinalPathNameByHandleW(file.SafeFileHandle, path, (uint)path.Capacity, 0);
        if (n == 0 || n >= path.Capacity || !path.ToString().Equals(@"\\?\" + CoWorkerImage.LocalPath(expected),
            StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("input-changed");
    }

    internal void StageSamples(CoTracePlan plan, CancellationToken token)
    {
        string root = CoTracePlanBuilder.Root(plan.SourceRoot);
        var files = plan.Files;
        if (files.Length is 0 or > 1024 || files[0].Kind != "executable" ||
            plan.ExecutableRelativePath != files[0].RelativePath || plan.ExecutableSha256 != files[0].Sha256 ||
            files.Skip(1).Any(f => f.Kind is not ("companion" or "archive")) ||
            files.Any(f => f.Bytes < 0 || f.Bytes > limits.MaxSampleBytes) ||
            files.Sum(f => f.Bytes) != plan.TotalBytes || plan.TotalBytes > limits.MaxSampleBytes)
            throw new InvalidDataException("invalid-trace-plan");
        var drive = new DriveInfo(SampleRoot);
        if (drive.AvailableFreeSpace - plan.TotalBytes < limits.FreeDiskFloor) throw new IOException("disk-floor");
        byte[] buffer = new byte[131072];
        foreach (var item in files)
        {
            token.ThrowIfCancellationRequested();
            string rel = CoTracePlanBuilder.Relative(item.RelativePath);
            string expected = CoTracePlanBuilder.Source(root, rel);
            if (!expected.Equals(item.SourcePath,StringComparison.OrdinalIgnoreCase) || pins.ContainsKey(rel))
                throw new InvalidDataException("input-changed");
            using var source = File.OpenRead(expected);
            CheckPath(source, expected);
            if (source.Length != item.Bytes) throw new InvalidDataException("input-changed");
            string dest = CoWorkerImage.LocalPath(SafeFiles.Child(SampleRoot,rel));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using (var copy = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                CheckPath(copy,dest);
                int length;
                while ((length = source.Read(buffer)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (copy.Position + length > item.Bytes) throw new InvalidDataException("input-changed");
                    hash.AppendData(buffer,0,length);
                    copy.Write(buffer,0,length);
                }
                if (copy.Length != item.Bytes || Convert.ToHexStringLower(hash.GetHashAndReset()) != item.Sha256)
                    throw new InvalidDataException("input-changed");
            }
            var pin = File.OpenRead(dest);
            pins.Add(rel,pin);
            CheckPath(pin,dest);
            if (pin.Length != item.Bytes || !SafeFiles.HashStream(pin,token).Equals(item.Sha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("input-changed");
            pin.Position = 0;
            if (item.Kind == "executable" && CoTracePlanBuilder.Architecture(pin) != plan.Arch)
                throw new InvalidDataException("input-changed");
        }
    }

    internal string? ReadPrefix(string relativePath, long offset)
    {
        var file = pins[CoTracePlanBuilder.Relative(relativePath)];
        Span<byte> bytes = stackalloc byte[16];
        if (offset < 0 || offset >= file.Length) return null;
        int n = RandomAccess.Read(file.SafeFileHandle, bytes, offset);
        return n > 0 ? Convert.ToHexString(bytes[..n]) : null;
    }

    internal long MeasureTempBytes(long cap)
    {
        if (!tempCreated || !Directory.Exists(TempRoot)) return 0;
        long total = 0;
        int entries = 0;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(TempRoot));
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            IEnumerable<FileSystemInfo> children;
            try { children = dir.EnumerateFileSystemInfos(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var item in children)
            {
                if (++entries > 4096) return cap + 1;
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (item is DirectoryInfo sub) pending.Push(sub);
                else if (item is FileInfo file)
                {
                    try { total += file.Length; }
                    catch (IOException) { }
                    if (total > cap) return total;
                }
            }
        }
        return total;
    }

    private static void ClearReadOnly(string path)
    {
        if (!Directory.Exists(path)) return;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(path));
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            if ((dir.Attributes & FileAttributes.ReadOnly) != 0)
                Attempt(() => dir.Attributes &= ~FileAttributes.ReadOnly);
            IEnumerable<FileSystemInfo> children;
            try { children = dir.EnumerateFileSystemInfos(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var item in children)
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (item is DirectoryInfo sub) pending.Push(sub);
                else if (item is FileInfo file && (file.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System)) != 0)
                    Attempt(() => file.Attributes = FileAttributes.Normal);
            }
        }
    }

    // Never use a path supplied by lease content. Reject links at the root;
    // clear ReadOnly on regular descendants without following reparse points before deletion.
    private static void RemoveTree(string path)
    {
        CoWorkerImage.LocalPath(path);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                ClearReadOnly(path);
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 3)
            {
                Thread.Sleep(25 << attempt);
            }
        }
    }

    private static bool Attempt(Action action)
    {
        try { action(); return true; }
        catch (Exception) { return false; }
    }

    internal static void Recover(string stagingRoot)
    {
        string root = CoWorkerImage.LocalPath(stagingRoot);
        if (!Directory.Exists(root)) return;
        foreach (string file in Directory.EnumerateFiles(root, ".trace-*.lease"))
        {
            string name = Path.GetFileName(file);
            if (name.Length != 45 || !Guid.TryParseExact(name[7..^6],"N",out var guid)) continue;
            string id = guid.ToString("N");
            if (name != ".trace-" + id + ".lease") continue;
            Attempt(() =>
            {
                using (var claim = new FileStream(CoWorkerImage.LocalPath(file), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    byte[] marker = Encoding.ASCII.GetBytes(Prefix + id);
                    if (claim.Length != marker.Length) return;
                    byte[] bytes = new byte[marker.Length];
                    claim.ReadExactly(bytes);
                    if (!bytes.AsSpan().SequenceEqual(marker)) return;
                    bool ok = Attempt(() => CoWorkerSandbox.Unregister(Prefix + id));
                    ok &= Attempt(() => RemoveTree(Sample(root,id)));
                    ok &= Attempt(() => RemoveTree(Temp(root,id)));
                    ok &= Attempt(() => RemoveTree(Bin(root,id)));
                    if (!ok) return;
                }
                File.Delete(file);
            });
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        bool ok = true;
        if (registered) ok &= Attempt(() => CoWorkerSandbox.Unregister(profile));
        foreach (var file in pins.Values) ok &= Attempt(file.Dispose);
        if (sampleCreated) ok &= Attempt(() => RemoveTree(SampleRoot));
        if (tempCreated) ok &= Attempt(() => RemoveTree(TempRoot));
        if (binCreated) ok &= Attempt(() => RemoveTree(BinDir));
        ok &= Attempt(lease.Dispose);
        ok &= Attempt(() => File.Delete(leasePath));
        CleanupFailed = !ok;
    }
}
