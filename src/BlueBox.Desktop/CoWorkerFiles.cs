using System.ComponentModel;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Desktop;

internal sealed class CoWorkerImage
{
    internal const string Name = "BlueBox.CoWorker.x86.exe";
    private sealed record Receipt(string BinarySha256, long Bytes, string Machine, string[] Dependencies, bool? Fixture);
    private readonly string directory;
    private readonly bool fixture;
    internal string Sha256 { get; } = "";
    internal string? Error { get; }

    internal CoWorkerImage(string directory, bool fixture)
    {
        this.directory = directory;
        this.fixture = fixture;
        try { Sha256 = Convert.ToHexString(SHA256.HashData(ReadVerified())); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { Error = "worker-missing"; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or BadImageFormatException or ArgumentException or OverflowException or InvalidOperationException)
        { Error = "worker-invalid"; }
    }

    private byte[] ReadVerified()
    {
        string manifest = LocalPath(Path.Combine(directory, "source.json"));
        string image = LocalPath(Path.Combine(directory, Name));
        using var source = File.OpenRead(manifest);
        if (source.Length is 0 or > 8192) throw new InvalidDataException();
        var receipt = JsonSerializer.Deserialize<Receipt>(source, CoTaskWire.Json);
        using var file = File.OpenRead(image);
        if (receipt is not { Machine: "x86", Dependencies.Length: > 0, BinarySha256.Length: 64 }
            || receipt.Fixture != fixture || file.Length is < 1024 or > 1048576 || file.Length != receipt.Bytes)
            throw new InvalidDataException();
        byte[] bytes = new byte[file.Length];
        file.ReadExactly(bytes);
        string hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (!hash.Equals(receipt.BinarySha256, StringComparison.OrdinalIgnoreCase) ||
            Sha256.Length != 0 && Sha256 != hash) throw new InvalidDataException();

        using var pe = new PEReader(new MemoryStream(bytes));
        var headers = pe.PEHeaders;
        if (headers.CoffHeader.Machine != Machine.I386 || headers.IsDll || headers.CorHeader != null ||
            headers.PEHeader is not { Magic: PEMagic.PE32, DelayImportTableDirectory.Size: 0 } optional ||
            optional.ImportTableDirectory.Size < 20) throw new InvalidDataException();
        var imports = pe.GetSectionData(optional.ImportTableDirectory.RelativeVirtualAddress).GetReader();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; ; i++)
        {
            if (i > 8 || imports.RemainingBytes < 20) throw new InvalidDataException();
            imports.Offset += 12;
            int rva = imports.ReadInt32();
            imports.Offset += 4;
            if (rva == 0) break;
            var data = pe.GetSectionData(rva).GetReader();
            string name = "";
            for (byte c; (c = data.ReadByte()) != 0;)
            {
                if (c > 127 || name.Length >= 64) throw new InvalidDataException();
                name += (char)c;
            }
            if (!name.Equals("kernel32.dll", StringComparison.OrdinalIgnoreCase) &&
                !(fixture && name.Equals("ws2_32.dll", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException();
            names.Add(name);
        }
        if (names.Count != receipt.Dependencies.Length || !names.SetEquals(receipt.Dependencies))
            throw new InvalidDataException();
        return bytes;
    }

    internal byte[] OpenPinned()
    {
        try { return ReadVerified(); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException
            or BadImageFormatException or ArgumentException or OverflowException or InvalidOperationException)
        { throw new InvalidDataException("worker-invalid", e); }
    }

    internal static string LocalPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.AsSpan(2).Contains(':')) throw new InvalidDataException("invalid-local-path");
        string full = Path.GetFullPath(path);
        for (string? part = full; part != null; part = Path.GetDirectoryName(part))
        {
            try
            {
                if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("reparse-point");
            }
            catch (Exception e) when (e is DirectoryNotFoundException or FileNotFoundException) { }
        }
        return full;
    }
}

// The worker never receives the lease handle. Only the owner grants a per-step SID on fresh directories.
// A second host can reclaim an interrupted step only after the first host has lost its exclusive lease.
internal sealed class CoWorkerStep : IDisposable
{
    private sealed record Lease(string Root, string Id, string Nonce, long WorkCreated, long BinCreated, bool UsesProfile);
    private readonly FileStream lease;
    private const string Prefix = "BlueBox.CoWorker.";
    private readonly string binaryDir;
    private readonly string profileName;
    private bool registered;
    internal SecurityIdentifier Sid { get; }
    private bool ownsBinary, ownsWork;
    internal string Work { get; }
    internal string Image => Path.Combine(binaryDir, CoWorkerImage.Name);
    internal string Input => Path.Combine(binaryDir, "input.bin");
    internal string Bootstrap => Path.Combine(binaryDir, "bootstrap.dll");
    internal string Derived => Path.Combine(Work, "derived-drip.json");

    internal static FileStream PinCopy(string path, byte[] content)
    {
        using (var file = new FileStream(CoWorkerImage.LocalPath(path), FileMode.CreateNew, FileAccess.Write))
            file.Write(content);
        var pin = File.OpenRead(CoWorkerImage.LocalPath(path));
        try
        {
            if (pin.Length != content.Length || !SHA256.HashData(pin).AsSpan().SequenceEqual(SHA256.HashData(content)))
                throw new InvalidDataException("input-changed");
            return pin;
        }
        catch { pin.Dispose(); throw; }
    }

    internal CoWorkerStep(string root, string id)
    {
        root = CoWorkerImage.LocalPath(root);
        string steps = CoWorkerImage.LocalPath(Path.Combine(root, "steps"));
        Directory.CreateDirectory(steps);
        Work = CoWorkerImage.LocalPath(SafeFiles.Child(steps, id));
        string nonce = Guid.NewGuid().ToString("N");
        profileName = Prefix + nonce;
        Sid = CoWorkerSandbox.DeriveSid(profileName);
        binaryDir = Path.Combine(root, ".bin-" + nonce);
        lease = new FileStream(Path.Combine(root, ".worker-" + nonce + ".lease"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            CoWorkerSandbox.CreatePrivateDirectory(binaryDir, Sid, false);
            ownsBinary = true;
            CoWorkerSandbox.CreatePrivateDirectory(Work, Sid, true);
            ownsWork = true;
            if (!HasGrant(binaryDir, Sid) || !HasGrant(Work, Sid))
                throw new InvalidDataException("missing-step-acl");
            JsonSerializer.Serialize(lease, new Lease(root, id, nonce, Created(Work), Created(binaryDir), true));
            lease.Flush(true);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void RegisterProfile()
    {
        CoWorkerSandbox.Register(profileName, Sid);
        registered = true;
    }

    private static long Created(string path) => Directory.GetCreationTimeUtc(path).Ticks;

    internal static void RecoverTasks(string parent)
    {
        if (!Directory.Exists(parent)) return;
        foreach (string task in Directory.EnumerateDirectories(CoWorkerImage.LocalPath(parent)))
        {
            if (!Guid.TryParseExact(Path.GetFileName(task), "N", out _) ||
                File.GetAttributes(task).HasFlag(FileAttributes.ReparsePoint)) continue;
            Recover(task);
        }
    }

    internal static void Recover(string root)
    {
        root = CoWorkerImage.LocalPath(root);
        if (!Directory.Exists(root)) return;
        foreach (string path in Directory.EnumerateFiles(root, ".worker-*.lease"))
        {
            try
            {
                using (var file = new FileStream(CoWorkerImage.LocalPath(path), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    if (file.Length is 0 or > 4096) continue;
                    var item = JsonSerializer.Deserialize<Lease>(file);
                    if (item == null || item.Root != root || !Guid.TryParseExact(item.Nonce, "N", out _) ||
                        Path.GetFileName(path) != ".worker-" + item.Nonce + ".lease" || !ValidId(item.Id)) continue;
                    string work = CoWorkerImage.LocalPath(SafeFiles.Child(Path.Combine(root, "steps"), item.Id));
                    string bin = CoWorkerImage.LocalPath(Path.Combine(root, ".bin-" + item.Nonce));
                    if (Directory.Exists(work) && Created(work) != item.WorkCreated ||
                        Directory.Exists(bin) && Created(bin) != item.BinCreated) continue;
                    var sid = CoWorkerSandbox.DeriveSid(Prefix + item.Nonce);
                    if (!HasGrant(bin, sid) || !HasGrant(work, sid)) continue;
                    if (item.UsesProfile)
                    {
                        if (!Directory.Exists(bin)) continue;
                        CoWorkerSandbox.Unregister(Prefix + item.Nonce);
                    }
                    if (Directory.Exists(work)) Delete(work);
                    if (Directory.Exists(bin)) Delete(bin);
                }
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or Win32Exception)
            { /* Active, damaged or inaccessible lease. Do not guess ownership. */ }
        }
    }

    private static bool HasGrant(string path, SecurityIdentifier sid)
    {
        if (!Directory.Exists(path)) return true;
        var acl = new DirectoryInfo(path).GetAccessControl();
        return acl.AreAccessRulesProtected && acl.GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Any(rule => rule.IdentityReference.Equals(sid) && rule.AccessControlType == AccessControlType.Allow);
    }

    internal static bool ValidId(string? id) => id is { Length: > 0 and <= 64 } &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static void Delete(string path)
    {
        CoWorkerImage.LocalPath(path);
        // Never follow a directory junction when removing interrupted output.
        Directory.Delete(path, recursive: true);
    }

    public void Dispose()
    {
        try
        {
            if (registered) CoWorkerSandbox.Unregister(profileName);
            if (ownsWork) Delete(Work);
            if (ownsBinary) Delete(binaryDir);
        }
        finally { lease.Dispose(); }
        File.Delete(lease.Name);
    }
}
