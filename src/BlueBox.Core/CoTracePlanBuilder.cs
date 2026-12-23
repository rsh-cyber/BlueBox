using System.Reflection.PortableExecutable;
using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Core;

public static class CoTracePlanBuilder
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> CompanionDirs = new(["plugin", "plugins", "bin", "dll", "system"], Names);
    private static readonly HashSet<string> DataDirs = new(["gamedata", "data", "arc", "pack", "archive", "archives", "resource", "resources"], Names);
    private static readonly HashSet<string> Config = new([".ini", ".cfg", ".cf", ".xml", ".json", ".txt", ".dat", ".inf", ".fkey", ".key", ".sig"], Names);
    private static readonly HashSet<string> GenericPackages = new([".dat", ".bin"], Names);
    private static readonly HashSet<string> PrimaryPackages = new([".pak", ".pack", ".pck", ".arc", ".xp3",
        ".paz", ".pfs", ".vfs", ".int", ".rpa", ".wolf", ".gpk", ".cpk", ".nsa", ".iga", ".pbd", ".unity3d"], Names);

    internal static string Root(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path.AsSpan(2).Contains(':') || path.Any(char.IsControl) ||
            path.Split('\\', '/').Any(p => p is "." or "..")) throw new InvalidDataException("invalid-local-path");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (new DriveInfo(root).DriveType is not (DriveType.Fixed or DriveType.Removable) || !Directory.Exists(root))
            throw new InvalidDataException("invalid-local-path");
        RejectLinks(root);
        return root;
    }

    private static void RejectLinks(string path)
    {
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("reparse-point");
    }

    internal static string Relative(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains("..", StringComparison.Ordinal) ||
            value.Contains(':') || value.Any(char.IsControl) || Path.IsPathRooted(value))
            throw new InvalidDataException("unsafe-sample-path");
        string clean = value.Replace('\\', '/');
        if (clean.Split('/').Any(p => p is "" or "." || p.EndsWith(' ') || p.EndsWith('.')))
            throw new InvalidDataException("unsafe-sample-path");
        return clean;
    }

    internal static string Source(string root, string relative)
    {
        string file = SafeFiles.Child(root, Relative(relative));
        RejectLinks(file);
        if (!File.Exists(file)) throw new InvalidDataException("missing-sample");
        return file;
    }

    // A canonical path cannot expose additional NTFS names for the same file.
    // Query the handle used for reading and fail closed if the count is unavailable.
    internal static void RequireSingleLink(FileStream file, string failure)
    {
        try
        {
            if (OperatingSystem.IsWindows() && ProbeSource.WindowsLinkCount(file.SafeFileHandle) == 1) return;
        }
        catch (IOException e) { throw new InvalidDataException(failure, e); }
        throw new InvalidDataException(failure);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    internal static FileStream OpenPinned(string root, string relative, string failure = "input-changed")
    {
        string expected = Source(root, relative);
        var file = File.OpenRead(expected);
        try
        {
            RequireSingleLink(file, failure);
            if ((File.GetAttributes(file.SafeFileHandle) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException(failure);
            var path = new StringBuilder(32768);
            uint length = GetFinalPathNameByHandleW(file.SafeFileHandle, path, (uint)path.Capacity, 0);
            if (length == 0 || length >= path.Capacity ||
                !path.ToString().Equals(@"\\?\" + expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(failure);
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal static FileStream OpenVerified(CoTracePlan plan, CoTraceSampleFile item, CoPackageProof? proof,
        bool forceStrongHash, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string root = Root(plan.SourceRoot);
        string expected = SafeFiles.Child(root, Relative(item.RelativePath));
        if (!expected.Equals(item.SourcePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("input-changed");
        var pinned = OpenPinned(root, item.RelativePath);
        try
        {
            if (pinned.Length != item.Bytes || !(proof?.Verify(pinned, item.Sha256, token, forceStrongHash)
                ?? SafeFiles.HashStream(pinned, token).Equals(item.Sha256, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("input-changed");
            pinned.Position = 0;
            return pinned;
        }
        catch { pinned.Dispose(); throw; }
    }

    internal static CoTraceArch Architecture(Stream file)
    {
        try
        {
            using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
            var headers = pe.PEHeaders;
            if (headers.IsDll || !headers.IsExe || headers.PEHeader is not { SizeOfImage: > 0 } optional ||
                headers.SectionHeaders.Length == 0 || headers.SectionHeaders.Any(s => s.SizeOfRawData < 0 ||
                    s.PointerToRawData < 0 || s.SizeOfRawData > 0 && s.PointerToRawData > file.Length - s.SizeOfRawData))
                throw new InvalidDataException("invalid-executable");
            return (headers.CoffHeader.Machine, optional.Magic) switch
            {
                (Machine.I386, PEMagic.PE32) => CoTraceArch.X86,
                (Machine.Amd64, PEMagic.PE32Plus) => CoTraceArch.X64,
                _ => throw new InvalidDataException("unsupported-architecture")
            };
        }
        catch (BadImageFormatException e) { throw new InvalidDataException("invalid-executable", e); }
    }

    private static bool IsProgram(FileInfo file)
    {
        if (!Names.Equals(file.Extension, ".exe")) return false;
        string name = Path.GetFileNameWithoutExtension(file.Name);
        return !new[] { "unins", "setup", "install", "uninstall", "remove", "アンインストール" }
            .Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static int ArchivePriority(FileInfo f)
    {
        if (!PrimaryPackages.Contains(f.Extension) && !GenericPackages.Contains(f.Extension)) return 3;
        string stem = Path.GetFileNameWithoutExtension(f.Name).ToLowerInvariant();
        return stem switch
        {
            "data" => 0,
            "patch" => 1,
            "system" or "sys" or "script" or "scr" or "scenario" or "scn" or "boot" or "core" or "main" or "base" or "update" => 2,
            _ when (stem.Length == 5 && stem.StartsWith("data", StringComparison.Ordinal) ||
                stem.Length == 6 && stem.StartsWith("patch", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[^1]) => 2,
            _ => 3
        };
    }

    public static CoTracePlan Build(string sourceRoot, string? executableRelativePath = null,
        IEnumerable<string>? archiveRelativePaths = null, CoTraceLimits? limits = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        limits ??= new();
        limits.Validate();
        string root = Root(sourceRoot);
        var warnings = new List<string>();
        var files = new List<CoTraceSampleFile>();
        var proofs = new Dictionary<string, CoPackageProof>(Names);
        var selected = new HashSet<string>(Names);
        long remaining = limits.MaxSampleBytes;
        CoTraceArch arch = default;
        void Warn(string text) { if (warnings.Count < 16 && !warnings.Contains(text)) warnings.Add(text); }
        void Add(string relative, string kind, long? maxBytes = null)
        {
            token.ThrowIfCancellationRequested();
            relative = Relative(relative);
            if (!selected.Add(relative)) throw new InvalidDataException("duplicate-sample");
            if (selected.Count > 1024) throw new InvalidDataException("too-many-samples");
            var path = Source(root, relative);
            using var stream = OpenPinned(root, relative, "unsafe-sample-path");
            long size = stream.Length;
            if (size > remaining || size > maxBytes) throw new InvalidDataException("sample-budget-exceeded");
            if (kind == "executable")
            {
                arch = Architecture(stream);
                stream.Position = 0;
            }
            if (kind == "archive" && size == 0) throw new InvalidDataException("empty-archive");
            if (kind == "companion" && !Names.Equals(Path.GetExtension(relative), ".dll") && size > (4L << 20))
                throw new InvalidDataException("input-changed");
            var capture = CoPackageProof.HashAndCapture(stream, token);
            if (capture.Length != size) throw new InvalidDataException("input-changed");
            files.Add(new(relative, path, size, capture.Hash.ToLowerInvariant(), kind));
            if (capture.Proof is { } proof) proofs.Add(relative, proof);
            remaining -= size;
        }

        int visited = 0;
        IEnumerable<FileSystemInfo> Entries(DirectoryInfo directory)
        {
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (++visited > 65536) throw new InvalidDataException("inventory-limit");
                if ((entry.Attributes & FileAttributes.ReparsePoint) == 0) yield return entry;
            }
        }
        var entries = Entries(new DirectoryInfo(root)).ToArray();
        var top = entries.OfType<FileInfo>().ToArray();
        if (executableRelativePath == null)
        {
            var choices = new List<string>();
            foreach (var f in top.Where(IsProgram))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var file = File.OpenRead(Source(root, f.Name));
                    RequireSingleLink(file, "unsafe-sample-path");
                    Architecture(file);
                    choices.Add(f.Name);
                }
                catch (InvalidDataException) { }
            }
            string preferred = new DirectoryInfo(root).Name + ".exe";
            executableRelativePath = choices.Count == 1 ? choices[0] : choices.FirstOrDefault(x => Names.Equals(x, preferred))
                ?? throw new InvalidDataException(choices.Count == 0 ? "executable-not-found" : "ambiguous-executable");
        }
        if (!Names.Equals(Path.GetExtension(executableRelativePath), ".exe")) throw new InvalidDataException("invalid-executable");
        Add(executableRelativePath, "executable");

        // Explicit choices take precedence over optional companions (notably dual-use .dat files).
        if (archiveRelativePaths != null)
            foreach (var path in archiveRelativePaths) Add(path, "archive");
        string Rel(FileInfo f) => Path.GetRelativePath(root, f.FullName).Replace('\\', '/');
        int dataScannedTotal = 0;
        IEnumerable<FileInfo> DataFiles(DirectoryInfo directory)
        {
            int scanned = 0, seen = 0;
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (++scanned > 16384 || ++dataScannedTotal > 32768)
                {
                    Warn("部分数据目录的条目超过扫描上限，已跳过剩余文件。");
                    yield break;
                }
                if (entry is not FileInfo file || (file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    !(PrimaryPackages.Contains(file.Extension) || GenericPackages.Contains(file.Extension))) continue;
                if (++seen > 4096)
                {
                    Warn("部分数据目录的封包候选超过扫描上限，已跳过剩余文件。");
                    yield break;
                }
                yield return file;
            }
        }
        FileInfo[] candidates = archiveRelativePaths == null
            ? top.Concat(entries.OfType<DirectoryInfo>().Where(d => DataDirs.Contains(d.Name))
                .SelectMany(DataFiles))
                .Where(f => (PrimaryPackages.Contains(f.Extension) || GenericPackages.Contains(f.Extension)) && f.Length > 0)
                .ToArray()
            : [];
        var companions = top.Concat(entries.OfType<DirectoryInfo>().Where(x => CompanionDirs.Contains(x.Name))
            .SelectMany(Entries).OfType<FileInfo>())
            .Where(f => Names.Equals(f.Extension, ".dll") || Config.Contains(f.Extension) && f.Length <= (4L << 20))
            .OrderByDescending(x => Names.Equals(x.Extension, ".dll")).ThenBy(x => x.FullName, Names).ToArray();

        if (archiveRelativePaths == null)
        {
            // Reserve ordinary companion space before selecting archives. Dual-use .dat
            // files are classified by the actual selection, never a predicted archive set.
            long reservedCompanionBytes = 0;
            long companionCap = Math.Min(128L << 20, remaining);
            int reservedCount = 0;
            foreach (var f in companions)
            {
                token.ThrowIfCancellationRequested();
                if (Names.Equals(f.Extension, ".dat") || selected.Contains(Rel(f))) continue;
                if (reservedCount >= 128 || f.Length > companionCap - reservedCompanionBytes) continue;
                reservedCompanionBytes += f.Length;
                reservedCount++;
            }

            long archiveBudget = Math.Max(0, remaining - reservedCompanionBytes);
            int SelectArchives(IEnumerable<FileInfo> group, int maxCount)
            {
                int archives = 0;
                foreach (var f in group.OrderBy(ArchivePriority).ThenBy(f => f.Length).ThenBy(Rel, Names))
                {
                    token.ThrowIfCancellationRequested();
                    if (selected.Contains(Rel(f))) continue;
                    if (f.Length > archiveBudget)
                    {
                        Warn("存在超出剩余样本预算的封包，已跳过。");
                        continue;
                    }
                    if (archives >= maxCount) continue;
                    Add(Rel(f), "archive", archiveBudget);
                    archiveBudget -= files[^1].Bytes;
                    archives++;
                }
                return archives;
            }

            var primaryCandidates = candidates.Where(f => PrimaryPackages.Contains(f.Extension));
            var genericCandidates = candidates.Where(f => GenericPackages.Contains(f.Extension));
            if (SelectArchives(primaryCandidates, 4) == 0) SelectArchives(genericCandidates, 2);
        }

        int count = 0;
        long companionBytes = 0;
        // In automatic mode, realize the non-.dat reservation first. Keep the
        // original order for explicitly selected archives.
        IEnumerable<FileInfo> companionOrder = archiveRelativePaths == null
            ? companions.OrderBy(f => Names.Equals(f.Extension, ".dat")) : companions;
        foreach (var f in companionOrder)
        {
            token.ThrowIfCancellationRequested();
            string rel = Rel(f);
            if (selected.Contains(rel)) continue;
            if (count >= 128 || f.Length > (128L << 20) - companionBytes || f.Length > remaining)
            {
                Warn("部分伴随文件超过数量或体积预算，已跳过。");
                continue;
            }
            Add(rel, "companion", (128L << 20) - companionBytes);
            companionBytes += files[^1].Bytes;
            if (companionBytes > (128L << 20)) throw new InvalidDataException("input-changed");
            count++;
        }
        return new(root, files[0].RelativePath, files[0].Sha256, arch, files.ToArray(),
            limits.MaxSampleBytes - remaining, warnings.ToArray())
            { InitialProofs = new ReadOnlyDictionary<string, CoPackageProof>(proofs) };
    }
}
