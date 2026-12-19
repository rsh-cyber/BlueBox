using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using BlueBox.Core;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Desktop;

internal static partial class CoStageStorage
{
    internal sealed record Preview(string TaskId, string Stage, bool Exists, long Files, long Bytes, string Fingerprint)
    {
        internal CoStageInfo? Info { get; init; }
        internal long? ExclusiveBytes { get; init; }
    }
    internal static bool Expected(Exception error) => error is IOException or UnauthorizedAccessException or
        ArgumentException or InvalidDataException or InvalidOperationException or NotSupportedException or
        System.Text.Json.JsonException or System.Security.SecurityException or OverflowException or TimeoutException or
        System.Security.Cryptography.CryptographicException or FormatException;

    private static string Validate(string stateRoot, CoTaskPolicy task, string[] protectedRoots)
    {
        var binding = task.TerminalStage ?? throw new InvalidOperationException("任务尚未完全停止。");
        string stage = CoWorkerImage.LocalPath(binding.StagingRoot);
        string parent = CoWorkerImage.LocalPath(Path.Combine(stateRoot, "Data", "co-tasks"));
        if (binding.BlindRoundId.Length != 0 || stage != binding.StagingRoot ||
            !parent.Equals(Path.GetDirectoryName(stage), StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileName(stage), "N", out _))
            throw new InvalidDataException("不是本机任务暂存区。");
        foreach (string path in protectedRoots.Append(binding.SourceRoot).Append(binding.ProjectRoot)
                     .Append(binding.PlannedOutputRoot))
        {
            if (path.Length == 0) continue;
            AgentPaths.KeepDisjoint(stage, CoWorkerImage.LocalPath(path));
        }
        for (string? folder = parent; folder != null; folder = Path.GetDirectoryName(folder))
            if (File.Exists(Path.Combine(folder, "bluebox.project.json"))) throw new InvalidDataException("项目目录内禁止清理。");
        if (File.Exists(stage)) throw new InvalidDataException("暂存标识已被占用。");
        return stage;
    }

    // Keep ancestors pinned against rename while inspecting children. Never follow
    // a junction or use recursive deletion on a name that might have changed.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        internal long Allocated, Length;
        internal uint Links;
        internal byte PendingDelete, Directory;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileStandardInfo info, uint size);

    // Only the final hard link can release its allocation. Query just before
    // unlinking so two names for the same file in this stage are counted once.
    private static long LastLinkBytes(string path)
    {
        const uint openReparsePoint = 0x00200000;
        using var file = CreateFileW(path, 0x80, FileShare.Read | FileShare.Write, IntPtr.Zero,
            FileMode.Open, openReparsePoint, IntPtr.Zero);
        if (file.IsInvalid || !GetFileInformationByHandleEx(file, 1, out var info,
                (uint)Marshal.SizeOf<FileStandardInfo>()) || info.Directory != 0 || info.PendingDelete != 0 ||
            (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("无法核对暂存文件。");
        return info.Links == 1 ? info.Allocated : 0;
    }

    private static SafeFileHandle Pin(string path)
    {
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var handle = CreateFileW(path, 0x80, FileShare.Read | FileShare.Write, IntPtr.Zero, FileMode.Open,
            openReparsePoint | backupSemantics, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                != FileAttributes.Directory) throw new IOException("无法锁定暂存目录。");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private sealed record Tree(string Path, string Identity, string[] Files, Tree[] Folders);

    private static (Preview Preview, Tree Tree) Scan(string stage, string taskId, bool measureAllocation = false, CancellationToken token = default)
    {
        long count = 0, size = 0, allocated = 0;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Tree Read(string folder, int depth)
        {
            if (depth > 128) throw new InvalidDataException("目录层级异常。");
            using var pin = Pin(folder);
            string identity = ProbeSource.WindowsIdentity(pin);
            digest.AppendData(Encoding.UTF8.GetBytes($"{folder}|{identity}\n"));
            List<string> files = [];
            List<Tree> folders = [];
            foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos().OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0 || !SafeFiles.Within(item.FullName, stage) ||
                    item.Name.Equals(".co-host-active", StringComparison.OrdinalIgnoreCase) ||
                    item.Name.Equals("bluebox.project.json", StringComparison.OrdinalIgnoreCase) ||
                    item.Name.StartsWith(".worker-", StringComparison.OrdinalIgnoreCase) && item.Name.EndsWith(".lease", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("暂存项不安全或仍在使用。");
                if (item is DirectoryInfo) folders.Add(Read(item.FullName, depth + 1));
                else
                {
                    long bytes = ((FileInfo)item).Length;
                    count++;
                    if (measureAllocation) allocated = checked(allocated + LastLinkBytes(item.FullName));
                    size = checked(size + bytes);
                    digest.AppendData(Encoding.UTF8.GetBytes($"{item.FullName}|{bytes}|{item.CreationTimeUtc.Ticks}|{item.LastWriteTimeUtc.Ticks}\n"));
                    files.Add(item.FullName);
                }
            }
            return new(folder, identity, [.. files], [.. folders]);
        }
        var tree = Read(stage, 0);
        return (new Preview(taskId, stage, true, count, size, Convert.ToHexString(digest.GetHashAndReset()))
            { ExclusiveBytes = measureAllocation ? allocated : null }, tree);
    }

    private static IEnumerable<string> PublishedFiles(Tree tree)
    {
        foreach (string file in tree.Files) yield return Path.GetFileName(file);
        foreach (var folder in tree.Folders)
        {
            if (Path.GetFileName(folder.Path) == "steps" && folder.Files.Length == 0 && folder.Folders.Length == 0)
                continue;
            if (Path.GetFileName(folder.Path) is not ("extract" or "composed" or "layers"))
                throw new InvalidDataException("暂存含未知目录。");
            foreach (string path in Descendants(folder))
                yield return Path.GetRelativePath(tree.Path, path).Replace('\\', '/');
        }

        static IEnumerable<string> Descendants(Tree folder)
        {
            foreach (string file in folder.Files) yield return file;
            foreach (var child in folder.Folders)
                foreach (string path in Descendants(child)) yield return path;
        }
    }

    private static void ReviewPublished(string stateRoot, Tree tree, string projectPath, bool verifyContents, CancellationToken token)
    {
        var project = verifyContents ? ProjectRepository.OpenLibraryProject(projectPath, token: token) :
            new ProjectSession
            {
                Root = projectPath,
                Document = ProjectRepository.ReadLibraryHeader(projectPath),
                Assets = ProjectMutationGate.ReadAssetIndex(projectPath, token) ?? throw new InvalidDataException("缺少正式项目索引。")
            };
        CoStageRecovery.VerifyCleanup(stateRoot, tree.Path, project, PublishedFiles(tree), verifyContents, token);
    }

    internal static Preview Measure(string stateRoot, CoTaskPolicy task, string[] protectedRoots)
    {
        string stage = Validate(stateRoot, task, protectedRoots);
        if (!Directory.Exists(stage)) return new(task.TaskId, stage, false, 0, 0, "");
        var measured = Scan(stage, task.TaskId);
        var info = CoStageRecovery.Inspect(stateRoot, stage);
        if (info.Published)
        {
            AgentPaths.KeepDisjoint(stage, info.ProjectPath);
            using var gate = ReadGate(info.ProjectPath, default);
            ReviewPublished(stateRoot, measured.Tree, info.ProjectPath, false, default);
        }
        return measured.Preview with { Info = info };
    }

    internal static long Clear(string stateRoot, CoTaskPolicy task, Preview preview, string[] protectedRoots)
    {
        string stage = Validate(stateRoot, task, protectedRoots);
        using var host = Pin(stateRoot);
        using var data = Pin(Path.Combine(stateRoot, "Data"));
        using var tasks = Pin(Path.GetDirectoryName(stage)!);
        using var guard = ProjectMutationGate.EnterReadOnly(stage, default);
        var current = Scan(stage, task.TaskId);
        var inspected = CoStageRecovery.Inspect(stateRoot, stage);
        if (inspected.Protected) throw new InvalidOperationException(inspected.Reason);
        if ((current.Preview with { Info = inspected }) != preview || task.TerminalStage == null)
            throw new IOException("暂存区已变化。");
        if (!inspected.Published) return RemoveTree(current.Tree);
        AgentPaths.KeepDisjoint(stage, inspected.ProjectPath);
        using var projectPin = Pin(inspected.ProjectPath);
        using var projectGate = ReadGate(inspected.ProjectPath, default);
        ReviewPublished(stateRoot, current.Tree, inspected.ProjectPath, true, default);
        if (Scan(stage, task.TaskId).Preview != current.Preview || task.TerminalStage == null)
            throw new IOException("暂存区已变化。");
        return RemoveTree(current.Tree);
    }

    private static long RemoveTree(Tree verified)
    {
        long released = 0;
        Delete(verified);
        return released;

        void Delete(Tree tree)
        {
            using (var pin = Pin(tree.Path))
            {
                if (ProbeSource.WindowsIdentity(pin) != tree.Identity ||
                    File.Exists(Path.Combine(tree.Path, "bluebox.project.json"))) throw new IOException("目录标识已变化。");
                foreach (var child in tree.Folders) Delete(child);
                foreach (string path in tree.Files)
                {
                    long bytes = LastLinkBytes(path);
                    File.Delete(path);
                    released = checked(released + bytes);
                }
            }
            Directory.Delete(tree.Path, recursive: false);
        }
    }
}
