using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static class ProjectMutationGate
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    [ThreadStatic] private static HashSet<string>? activeTransactions;

    internal static IDisposable Enter(string root, CancellationToken token) => Enter(root, token, transaction: false);

    internal static IDisposable EnterTransaction(string root, CancellationToken token) => Enter(root, token, transaction: true);

    // Inspection must never recover a journal as a side effect of checking whether a stage can be removed.
    internal static IDisposable EnterReadOnly(string root, CancellationToken token) =>
        Enter(root, token, transaction: false, readOnly: true);

    private static IDisposable Enter(string root, CancellationToken token, bool transaction, bool readOnly = false)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        bool isWindows = OperatingSystem.IsWindows();
        string key = isWindows ? root.ToUpperInvariant() : root;
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        string name = (isWindows ? @"Global\" : "") + "BlueBox.ProjectMutation." + hash;
        var mutex = new Mutex(initiallyOwned: false, name);
        bool locked = false;
        try
        {
            try
            {
                while (!locked)
                {
                    token.ThrowIfCancellationRequested();
                    locked = mutex.WaitOne(100);
                }
            }
            catch (AbandonedMutexException) { locked = true; }
            token.ThrowIfCancellationRequested();
            if (readOnly)
            {
                if (activeTransactions?.Contains(root) == true) throw new IOException("项目正在更新。");
                VerifyNoPendingTransaction(root);
            }
            else ProjectCgJournal.Recover(root);
            bool transactionOwner = transaction && (activeTransactions ??= new(Paths)).Add(root);
            return new Lease(mutex, root, transactionOwner);
        }
        catch
        {
            if (locked) mutex.ReleaseMutex();
            mutex.Dispose();
            throw;
        }
    }

    internal static void VerifyCurrent(ProjectSession project)
    {
        VerifyNoPendingTransaction(project.Root);
        var current = ReadCurrent(project.Root);
        if (current == null) return; // Legacy workflows may start from a new in-memory project.
        if (current.ProjectId != project.Document.ProjectId || !SamePatchHistory(current, project.Document) ||
            current.CoExtraction?.HostEvidence?.CgCoverage?.ResumeCatalogSha256 !=
                project.Document.CoExtraction?.HostEvidence?.CgCoverage?.ResumeCatalogSha256)
            throw new InvalidDataException("项目清单或补丁历史已经改变，请重新打开项目后重试。");
    }

    internal static void VerifyNoPendingTransaction(string root)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (ProjectCgJournal.Pending(root))
            throw new InvalidDataException("项目有未完成的 CG 续合事务，请重新打开项目后重试。");
        if (activeTransactions?.Contains(root) != true && new CoExtractionPatchSnapshots(root).HasPending())
            throw new InvalidDataException("项目有尚未完成的补丁事务。请运行 patch 或 rollback 恢复后重试。");
    }

    internal static bool SamePatchHistory(ProjectDocument first, ProjectDocument second)
    {
        var firstHistory = first.CoExtraction?.Patches ?? [];
        var secondHistory = second.CoExtraction?.Patches ?? [];
        if (firstHistory.Count != secondHistory.Count) return false;
        for (int i = 0; i < firstHistory.Count; i++)
        {
            var a = firstHistory[i];
            var b = secondHistory[i];
            if (a == null || b == null || a.Id != b.Id || a.SnapshotId != b.SnapshotId || a.SnapshotSha256 != b.SnapshotSha256)
                return false;
        }
        return true;
    }

    internal static ProjectDocument? ReadCurrent(string root)
    {
        string? json = ReadCurrentJson(root);
        return json == null ? null : JsonSerializer.Deserialize<ProjectDocument>(json, DataJson.Options)
            ?? throw new InvalidDataException("项目清单为空。");
    }

    internal static string? ReadCurrentJson(string root)
    {
        string path = Path.Combine(root, CoExtractionPatchSnapshots.ProjectIndex);
        ProjectOrganizer.CheckPath(root, path);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal static List<AssetRecord>? ReadAssetIndex(string root, CancellationToken token)
    {
        string path = Path.Combine(root, "assets.jsonl");
        ProjectOrganizer.CheckPath(root, path);
        FileStream input;
        try { input = File.OpenRead(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        using (input)
        using (var reader = new StreamReader(input))
        {
            var assets = new List<AssetRecord>();
            while (reader.ReadLine() is { } line)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    assets.Add(JsonSerializer.Deserialize<AssetRecord>(line, DataJson.Options) ?? throw new JsonException());
                }
                catch (JsonException error)
                {
                    throw new InvalidDataException("项目资源索引无法读取，请修复索引并重新打开项目后重试。", error);
                }
            }
            return assets;
        }
    }

    // The lease is synchronous and is released on the thread that acquired the mutex.
    private sealed class Lease(Mutex mutex, string root, bool transactionOwner) : IDisposable
    {
        private bool disposed;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (transactionOwner) activeTransactions!.Remove(root);
            try { mutex.ReleaseMutex(); }
            finally { mutex.Dispose(); }
        }
    }
}
