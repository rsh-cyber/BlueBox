using System.Reflection.PortableExecutable;
using System.Collections.ObjectModel;

namespace BlueBox.Core;

public static class CoEmuPlanBuilder
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private const int MaxFiles = 1024;
    private static readonly HashSet<string> NestedDirectories = new(
        ["plugin", "plugins", "bin", "dll", "system", "gamedata", "data", "arc", "pack", "archive", "archives", "resource", "resources"], Names);

    internal static string Relative(string path)
    {
        if (path == null || path.Length > 512) throw new InvalidDataException("unsafe-sample-path");
        string name = CoTracePlanBuilder.Relative(path);
        foreach (string part in name.Split('/'))
        {
            if (part.Length > 255 || part.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0)
                throw new InvalidDataException("unsafe-sample-path");
            string stem = part.Split('.')[0].TrimEnd(' ');
            if (new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }.Contains(stem, Names) ||
                stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                    stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && "123456789¹²³".Contains(stem[^1]))
                throw new InvalidDataException("unsafe-sample-path");
        }
        return name;
    }

    public static bool IsRelative(string? path)
    {
        if (path == null) return false;
        try { Relative(path); return true; }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or NotSupportedException) { return false; }
    }

    private static FileStream OpenPinned(string root, string relative) =>
        CoTracePlanBuilder.OpenPinned(root, Relative(relative));

    public static FileStream OpenVerified(CoEmuPlan plan, CoEmuSampleFile file, CancellationToken token = default) =>
        OpenVerified(plan, file, null, true, token);

    internal static FileStream OpenVerified(CoEmuPlan plan, CoEmuSampleFile file, CoPackageProof? proof,
        bool forceStrongHash, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string root = CoTracePlanBuilder.Root(plan.SourceRoot);
        string expected = CoTracePlanBuilder.Source(root, Relative(file.RelativePath));
        if (!expected.Equals(file.SourcePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("input-changed");
        var pinned = OpenPinned(root, file.RelativePath);
        try
        {
            if (pinned.Length != file.Bytes || !(proof?.Verify(pinned, file.Sha256, token, forceStrongHash)
                ?? SafeFiles.HashStream(pinned, token).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("input-changed");
            pinned.Position = 0;
            return pinned;
        }
        catch { pinned.Dispose(); throw; }
    }

    internal static string Architecture(Stream stream, long maxBytes = CoEmuContract.MaxTargetPeBytes)
    {
        try
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var h = pe.PEHeaders;
            if ((!h.IsExe && !h.IsDll) || h.CorHeader != null || h.PEHeader is not { SizeOfImage: > 0 } optional ||
                optional.CorHeaderTableDirectory.Size != 0 || optional.DelayImportTableDirectory.Size != 0 ||
                optional.DelayImportTableDirectory.RelativeVirtualAddress != 0 || h.SectionHeaders.Length is < 1 or > 96)
                throw new InvalidDataException("invalid-pe");
            var arch = (h.CoffHeader.Machine, optional.Magic) switch
            {
                (Machine.I386, PEMagic.PE32) => "pe-x86",
                (Machine.Amd64, PEMagic.PE32Plus) => "pe-x64",
                _ => throw new InvalidDataException("unsupported-arch")
            };
            if (arch == "pe-x64") return arch;
            if (stream.Length > maxBytes) throw new InvalidDataException("invalid-pe");
            long aligned = ((long)optional.SizeOfImage + 4095) & ~4095L;
            if (aligned > maxBytes || optional.ImageBase < 0x10000 || (optional.ImageBase & 4095) != 0 ||
                optional.ImageBase + (ulong)aligned > (1UL << 32) ||
                optional.SizeOfHeaders <= 0 || optional.SizeOfHeaders > stream.Length ||
                optional.SizeOfHeaders > optional.SizeOfImage) throw new InvalidDataException("invalid-pe");
            var pages = new byte[checked((int)(aligned / 4096))];
            var ranges = new List<(long Start, long End)> { (0, optional.SizeOfHeaders) };
            foreach (var s in h.SectionHeaders)
            {
                long start = s.VirtualAddress, end = start + s.VirtualSize;
                if (start < 0 || s.VirtualSize < 0 || end > optional.SizeOfImage || s.PointerToRawData < 0 ||
                    s.SizeOfRawData < 0 || (long)s.PointerToRawData + s.SizeOfRawData > stream.Length)
                    throw new InvalidDataException("invalid-pe");
                if (s.VirtualSize == 0) continue;
                if (ranges.Any(r => start < r.End && r.Start < end)) throw new InvalidDataException("invalid-pe");
                ranges.Add((start, end));
                byte flags = (byte)(((s.SectionCharacteristics & SectionCharacteristics.MemWrite) != 0 ? 1 : 0) |
                    ((s.SectionCharacteristics & SectionCharacteristics.MemExecute) != 0 ? 2 : 0));
                for (int p = (int)(start / 4096); p < (end + 4095) / 4096; p++)
                    if ((pages[p] |= flags) == 3) throw new InvalidDataException("rwx-section-unsupported");
            }
            return arch;
        }
        catch (Exception e) when (e is BadImageFormatException or OverflowException or ArgumentException)
        { throw new InvalidDataException("invalid-pe"); }
        finally { stream.Position = 0; }
    }

    public static CoEmuPlan Build(string sourceRoot, CoEmuLimits? limits = null, CancellationToken token = default)
    {
        limits ??= new();
        limits.Validate();
        string root = CoTracePlanBuilder.Root(sourceRoot);
        if (Path.GetPathRoot(root) == root)
            throw new InvalidDataException("invalid-local-path");
        int visited = 0;
        var warnings = new List<string>();
        IEnumerable<FileSystemInfo> Scan(DirectoryInfo directory)
        {
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (++visited > 65536) throw new InvalidDataException("inventory-limit");
                if ((item.Attributes & FileAttributes.ReparsePoint) == 0) yield return item;
                else if (warnings.Count == 0) warnings.Add("reparse-samples-skipped");
            }
        }
        var top = Scan(new DirectoryInfo(root)).ToArray();
        var candidates = top.OfType<FileInfo>().Concat(top.OfType<DirectoryInfo>()
            .Where(d => NestedDirectories.Contains(d.Name)).SelectMany(Scan).OfType<FileInfo>())
            .OrderByDescending(f => IsPe(f.Extension)).ThenBy(f => f.FullName, Names);
        static bool IsPe(string extension) => extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".dll", StringComparison.OrdinalIgnoreCase);
        var files = new List<CoEmuSampleFile>();
        var proofs = new Dictionary<string, CoPackageProof>(Names);
        var names = new HashSet<string>(Names);
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (files.Count >= MaxFiles) { warnings.Add("sample-inventory-limited"); break; }
            string relative = Path.GetRelativePath(root, candidate.FullName).Replace('\\', '/');
            if (!IsRelative(relative) || !names.Add(relative)) continue;
            try
            {
                using var stream = OpenPinned(root, relative);
                string kind = "sample";
                if (IsPe(candidate.Extension))
                {
                    try { kind = Architecture(stream, limits.MaxTargetPeBytes); }
                    catch (InvalidDataException) { }
                }
                var capture = CoPackageProof.HashAndCapture(stream, token);
                files.Add(new(relative, candidate.FullName, capture.Length, capture.Hash.ToLowerInvariant(), kind));
                if (capture.Proof is { } proof) proofs.Add(relative, proof);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                if (!warnings.Contains("unavailable-samples-skipped")) warnings.Add("unavailable-samples-skipped");
            }
        }
        if (!files.Any(f => f.Kind == "pe-x86"))
            throw new InvalidDataException(files.Any(f => f.Kind == "pe-x64") ? "unsupported-arch" : "executable-not-found");
        return new(root, files.ToArray(), warnings.ToArray())
            { InitialProofs = new ReadOnlyDictionary<string, CoPackageProof>(proofs) };
    }
}
