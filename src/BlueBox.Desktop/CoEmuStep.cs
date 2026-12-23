using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using BlueBox.Core;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Desktop;

internal sealed class CoEmuStep : IDisposable
{
    internal const string Prefix = "BlueBox.CoEmu.";
    private readonly string profile, leasePath;
    private readonly FileStream lease;
    private readonly List<FileStream> pins = [];
    private bool registered, binCreated, sampleCreated, disposed;
    internal string BinDir { get; }
    internal string SampleRoot { get; }
    internal SecurityIdentifier Sid { get; }
    internal bool CleanupFailed { get; private set; }

    private static string Bin(string root, string id) => Path.Combine(root, ".emu-bin-" + id);
    private static string Sample(string root, string id) => Path.Combine(root, "steps", id + "-emu-sample");

    internal static DriveInfo StagingDrive(string root)
    {
        var drive = new DriveInfo(Path.GetPathRoot(CoWorkerImage.LocalPath(root))!);
        if (drive.DriveType != DriveType.Fixed || !drive.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("isolation-unavailable");
        return drive;
    }

    internal CoEmuStep(string root, CoEmuLimits limits, long stagingBytes)
    {
        limits.Validate();
        root = CoWorkerImage.LocalPath(root);
        var drive = StagingDrive(root);
        if (stagingBytes < 0 || stagingBytes > (64L << 20) + (128L << 10) + CoEmuImage.MaxImageBytes)
            throw new InvalidDataException("invalid-request");
        if (drive.AvailableFreeSpace - stagingBytes < limits.FreeDiskFloor) throw new IOException("disk-floor");

        Directory.CreateDirectory(CoWorkerImage.LocalPath(Path.Combine(root, "steps")));
        string id = Guid.NewGuid().ToString("N");
        profile = Prefix + id;
        Sid = CoWorkerSandbox.DeriveSid(profile);
        BinDir = Bin(root, id);
        SampleRoot = Sample(root, id);
        leasePath = Path.Combine(root, ".emu-" + id + ".lease");
        lease = new FileStream(leasePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        try
        {
            lease.Write(Encoding.ASCII.GetBytes(profile));
            lease.Flush(true);
            CoWorkerSandbox.CreatePrivateDirectory(BinDir, Sid, writable: false);
            binCreated = true;
            CoWorkerSandbox.CreatePrivateDirectory(SampleRoot, Sid, writable: false);
            sampleCreated = true;
        }
        catch
        {
            Dispose();
            if (CleanupFailed) throw new InvalidDataException("emu-cleanup-failed");
            throw;
        }
    }

    internal void RegisterProfile()
    {
        CoWorkerSandbox.Register(profile, Sid);
        registered = true;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    internal static void CheckPath(FileStream file, string expected)
    {
        CoTracePlanBuilder.RequireSingleLink(file, "input-changed");
        if ((File.GetAttributes(file.SafeFileHandle) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("input-changed");
        var path = new StringBuilder(32768);
        uint count = GetFinalPathNameByHandleW(file.SafeFileHandle, path, (uint)path.Capacity, 0);
        if (count == 0 || count >= path.Capacity || !path.ToString().Equals(@"\\?\" + CoWorkerImage.LocalPath(expected),
            StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("input-changed");
    }

    internal string StageImage(byte[] image)
    {
        string path = CoWorkerImage.LocalPath(Path.Combine(BinDir, CoEmuImage.Name));
        var pin = CoWorkerStep.PinCopy(path, image);
        pins.Add(pin);
        CheckPath(pin, path);
        return path;
    }

    private void StageTarget(CoEmuSampleFile target, FileStream source, CancellationToken token)
    {
        string path = CoWorkerImage.LocalPath(SafeFiles.Child(SampleRoot, target.RelativePath));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        source.Position = 0;
        byte[] buffer = new byte[128 * 1024];
        using (var dest = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            CheckPath(dest, path);
            long left = target.Bytes;
            while (left != 0)
            {
                token.ThrowIfCancellationRequested();
                int length = (int)Math.Min(buffer.Length, left);
                source.ReadExactly(buffer.AsSpan(0, length));
                dest.Write(buffer, 0, length);
                left -= length;
            }
        }
        var pin = File.OpenRead(path);
        pins.Add(pin);
        CheckPath(pin, path);
        if (pin.Length != target.Bytes || !SafeFiles.HashStream(pin, token).Equals(target.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("input-changed");
        CheckPath(source, target.SourcePath);
    }

    internal CoEmuRequestSpec StageSamples(CoEmuPlan plan, CoEmuSampleFile target, CoEmuRequestSpec request, CancellationToken token)
    {
        var sources = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
        FileStream Source(CoEmuSampleFile item)
        {
            token.ThrowIfCancellationRequested();
            if (!sources.TryGetValue(item.RelativePath, out var source))
            {
                try
                {
                    var proof = plan.InitialProofs?.GetValueOrDefault(item.RelativePath);
                    source = CoEmuPlanBuilder.OpenVerified(plan, item, proof, item.Kind != "sample", token);
                }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
                { throw new InvalidDataException("input-changed"); }
                sources.Add(item.RelativePath, source);
            }
            return source;
        }

        try
        {
            var targetSource = Source(target);
            if (CoEmuPlanBuilder.Architecture(targetSource) != "pe-x86") throw new InvalidDataException("unsupported-arch");
            StageTarget(target, targetSource, token);
            var inputs = request.Inputs?.ToArray();
            if (inputs != null)
            {
                var sliceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < inputs.Length; i++)
                {
                    var input = inputs[i];
                    if (input.Kind != "file-slice") continue;
                    var item = plan.Files.Single(x => x.RelativePath.Equals(input.RelPath!.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
                    long offset = input.Offset!.Value;
                    int length = input.Length!.Value;
                    var source = Source(item);
                    if (offset < 0 || length < 1 || length > 65536 || offset > source.Length - length)
                        throw new InvalidDataException("input-changed");
                    byte[] bytes = new byte[length];
                    try
                    {
                        source.Position = offset;
                        source.ReadExactly(bytes);
                        CheckPath(source, item.SourcePath);
                        var proof = plan.InitialProofs?.GetValueOrDefault(item.RelativePath);
                        source.Position = 0;
                        if (source.Length != item.Bytes || !(proof?.Verify(source, item.Sha256, token)
                            ?? SafeFiles.HashStream(source, token).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase)))
                            throw new InvalidDataException("input-changed");
                        // A full digest recheck may have read the restored contents after
                        // a change. Verify the exact bytes that will be passed to the worker.
                        source.Position = offset;
                        byte[] checkedBytes = new byte[length];
                        source.ReadExactly(checkedBytes);
                        if (source.Length != item.Bytes || !bytes.AsSpan().SequenceEqual(checkedBytes))
                            throw new InvalidDataException("input-changed");
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    { throw new InvalidDataException("input-changed", e); }
                    string rel = $".slices/in_{input.Id}.bin";
                    if (!sliceNames.Add(rel)) throw new InvalidDataException("invalid-request");
                    string path = CoWorkerImage.LocalPath(SafeFiles.Child(SampleRoot, rel));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var pin = CoWorkerStep.PinCopy(path, bytes);
                    pins.Add(pin);
                    CheckPath(pin, path);
                    inputs[i] = input with { RelPath = rel, Offset = 0 };
                }
            }
            return request with { TargetPe = target.RelativePath, Inputs = inputs };
        }
        finally
        {
            foreach (var source in sources.Values) source.Dispose();
        }
    }

    private static bool Attempt(Action action)
    {
        try { action(); return true; }
        catch (Exception) { return false; }
    }

    private static void RemoveTree(string path)
    {
        CoWorkerImage.LocalPath(path);
        for (int attempt = 0; ; attempt++)
        {
            try { Directory.Delete(path, recursive: true); return; }
            catch (DirectoryNotFoundException) { return; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 3)
            {
                Thread.Sleep(25 << attempt);
            }
        }
    }

    private static bool OwnsDirectory(string path, SecurityIdentifier sid)
    {
        CoWorkerImage.LocalPath(path);
        if (!Directory.Exists(path)) return true;
        var acl = new DirectoryInfo(path).GetAccessControl();
        return acl.AreAccessRulesProtected && acl.GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Any(rule => rule.IdentityReference.Equals(sid) && rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & FileSystemRights.ReadAndExecute) == FileSystemRights.ReadAndExecute);
    }

    internal static void Recover(string stagingRoot)
    {
        string root = CoWorkerImage.LocalPath(stagingRoot);
        if (!Directory.Exists(root)) return;
        foreach (string file in Directory.EnumerateFiles(root, ".emu-*.lease"))
        {
            string name = Path.GetFileName(file);
            if (name.Length != 43 || !Guid.TryParseExact(name[5..^6], "N", out var guid)) continue;
            string id = guid.ToString("N");
            if (name != ".emu-" + id + ".lease") continue;
            Attempt(() =>
            {
                using (var claim = new FileStream(CoWorkerImage.LocalPath(file), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    CheckPath(claim, file);
                    byte[] marker = Encoding.ASCII.GetBytes(Prefix + id);
                    if (claim.Length != marker.Length) return;
                    byte[] actual = new byte[marker.Length];
                    claim.ReadExactly(actual);
                    if (!actual.AsSpan().SequenceEqual(marker)) return;
                    var sid = CoWorkerSandbox.DeriveSid(Prefix + id);
                    if (!OwnsDirectory(Sample(root, id), sid) || !OwnsDirectory(Bin(root, id), sid)) return;
                    bool ok = Attempt(() => CoWorkerSandbox.Unregister(Prefix + id));
                    ok &= Attempt(() => RemoveTree(Sample(root, id)));
                    ok &= Attempt(() => RemoveTree(Bin(root, id)));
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
        foreach (var pin in pins) ok &= Attempt(pin.Dispose);
        if (sampleCreated) ok &= Attempt(() => RemoveTree(SampleRoot));
        if (binCreated) ok &= Attempt(() => RemoveTree(BinDir));
        ok &= Attempt(lease.Dispose);
        // Leave the marker for recovery if deleting the profile or a directory fails.
        if (ok) ok = Attempt(() => File.Delete(leasePath));
        CleanupFailed = !ok;
    }
}
