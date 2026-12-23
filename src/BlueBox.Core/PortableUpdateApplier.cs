using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

public sealed class PreparedAppUpdate
{
    internal PreparedAppUpdate(string targetRoot, string version, string payloadDirectory, string kind, StagedUpdateFile[] files,
        string[] deletions, string[] allowedToolUpdates)
    {
        TargetRoot = targetRoot;
        Version = version;
        PayloadDirectory = payloadDirectory;
        Kind = kind;
        Files = files;
        Deletions = Array.AsReadOnly(deletions);
        AllowedToolUpdates = Array.AsReadOnly(allowedToolUpdates);
    }

    public string TargetRoot { get; }
    public string Version { get; }
    public string PayloadDirectory { get; }
    public int FileCount => Files.Length;
    public IReadOnlyList<string> Deletions { get; }
    public IReadOnlyList<string> AllowedToolUpdates { get; }
    internal string Kind { get; }
    internal StagedUpdateFile[] Files { get; }
}

public sealed record AppUpdateInstallResult(
    bool Success, bool RolledBack, string Message, string FromVersion, string ToVersion, int AppliedFileCount);

internal sealed record StagedUpdateFile(string Path, long Size, string Sha256);

public static class PortableUpdateApplier
{
    private const int MaxArchiveEntries = 32_768;
    private const int MaxPlanBytes = 24 * 1024 * 1024;
    private const long MaxExpandedBytes = 8L * 1024 * 1024 * 1024;
    private const string PendingFile = "pending-update.json";
    private const string TransactionFile = "transaction.json";
    private const string ResultFile = "last-update-result.json";
    private const string RunnerFile = "apply-update.ps1";
    private const string LockFile = "update.lock";
    private static readonly string[] RequiredFiles = ["BlueBox.exe", "BlueBox.dll", "BlueBox.Core.dll"];
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly UTF8Encoding RunnerEncoding = new(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true);

    // The caller supplies the manifest authenticated by AppUpdateService. Package bytes are
    // verified here on the same read-only handle used to extract them.
    public static async Task<PreparedAppUpdate> PrepareUpdateAsync(
        string targetRoot, string packagePath, AppUpdateManifest manifest, AppUpdatePackage package,
        IProgress<AppUpdateProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(package);
        manifest.Validate();
        string[] allowedTools = UpdateInstallPathPolicy.NormalizeTools(manifest.AllowedToolUpdates);
        bool full = package.Equals(manifest.FullPackage);
        if (!full && !package.Equals(manifest.PatchPackage))
            throw new InvalidDataException("安装包与更新清单不一致。");

        cancellationToken.ThrowIfCancellationRequested();
        string root = EnsurePlainPath(targetRoot, directory: true, mustExist: true);
        string updates = UpdateDirectory(root);
        Directory.CreateDirectory(EnsurePlainPath(updates, directory: true));
        using var transactionLock = AcquireUpdateLock(updates);
        RejectConflictingUpdate(updates, Environment.ProcessId);

        string zip = EnsurePlainPath(packagePath, directory: false, mustExist: true);
        await using var input = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        progress?.Report(new("正在校验更新包…", 0, package.Size));
        if (input.Length != package.Size ||
            !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false),
                Convert.FromHexString(package.Sha256)))
            throw new InvalidDataException("安装包的字节长度或 SHA-256 与清单不一致。");
        input.Position = 0;

        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        var entries = ReadArchiveInventory(archive, full, allowedTools, cancellationToken);
        var payloadPaths = entries.Select(entry => entry.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deletions = DetermineDeletions(root, payloadPaths, manifest.RemovedFiles, cancellationToken);
        ValidateInstallTargets(root, payloadPaths, deletions, allowedTools, cancellationToken);
        long total = entries.Sum(entry => entry.Entry.Length);
        long done = 0;
        const string extractingStage = "正在解压更新包…";
        progress?.Report(new(extractingStage, done, total));
        var progressTimer = Stopwatch.StartNew();

        string stage = Path.Combine(updates, "staging");
        string versionDirectory = SafeFiles.Child(stage, manifest.Version);
        string payload = Path.Combine(versionDirectory, "payload");
        string extracting = Path.Combine(stage, $".extract-{Guid.NewGuid():N}");
        Directory.CreateDirectory(EnsurePlainPath(extracting, directory: true));
        try
        {
            var files = new List<StagedUpdateFile>(entries.Count);
            byte[] buffer = new byte[128 * 1024];
            foreach (var entry in entries)
            {
                string destination = EnsurePlainPath(SafeFiles.Child(extracting, entry.Path), directory: false);
                Directory.CreateDirectory(EnsurePlainPath(Path.GetDirectoryName(destination)!, directory: true));
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                using var original = entry.Entry.Open();
                await using var extracted = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    buffer.Length, FileOptions.Asynchronous | FileOptions.SequentialScan);
                long remaining = entry.Entry.Length;
                int read;
                while ((read = await original.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
                {
                    if (read > remaining)
                        throw new InvalidDataException("ZIP 文件解压后超过声明的字节长度。");
                    await extracted.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, read);
                    remaining -= read;
                    done += read;
                    if (progress is not null && done < total && progressTimer.ElapsedMilliseconds >= 150)
                    {
                        progress.Report(new(extractingStage, done, total));
                        progressTimer.Restart();
                    }
                }
                if (remaining != 0)
                    throw new InvalidDataException("ZIP 文件解压后的字节长度与声明不符。");
                extracted.Flush(flushToDisk: true);
                files.Add(new(entry.Path, entry.Entry.Length, Convert.ToHexString(hash.GetHashAndReset())));
            }

            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(EnsurePlainPath(versionDirectory, directory: true));
            if (Directory.Exists(EnsurePlainPath(payload, directory: true)))
            {
                AgentPaths.CheckProjectTree(payload, cancellationToken);
                Directory.Delete(payload, recursive: true);
            }
            Directory.Move(extracting, payload);
            progress?.Report(new(extractingStage, total, total));
            return new(root, manifest.Version, payload, full ? "full" : "patch", files.ToArray(), deletions, allowedTools);
        }
        finally
        {
            // The unique extraction directory is owned by this operation; leave any unexpected
            // reparse point untouched so cleanup cannot mask the original error.
            if (Directory.Exists(extracting))
            {
                try
                {
                    EnsurePlainPath(extracting, directory: true);
                    AgentPaths.CheckProjectTree(extracting, CancellationToken.None);
                    Directory.Delete(extracting, recursive: true);
                }
                catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException) { }
            }
        }
    }

    public static ProcessStartInfo StageInstallAndCreateRunner(
        PreparedAppUpdate update, int parentPid, string fromVersion, bool waitForApproval = false)
    {
        ArgumentNullException.ThrowIfNull(update);
        ValidateVersion(fromVersion);
        long parentStart = GetParentStartTicks(parentPid);
        string updates = UpdateDirectory(update.TargetRoot);
        using var transactionLock = AcquireUpdateLock(updates);
        RejectConflictingUpdate(updates, parentPid);

        ValidateInstallTargets(update.TargetRoot, update.Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase),
            update.Deletions, update.AllowedToolUpdates, CancellationToken.None);
        foreach (var file in update.Files)
        {
            string path = EnsurePlainPath(SafeFiles.Child(update.PayloadDirectory, file.Path), directory: false, mustExist: true);
            if (new FileInfo(path).Length != file.Size)
                throw new InvalidDataException("暂存文件校验失败：" + file.Path);
        }

        string updateId = Guid.NewGuid().ToString("N");
        byte[] plan = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            updateId,
            parentPid,
            parentStartUtcTicks = parentStart,
            fromVersion,
            toVersion = update.Version,
            packageKind = update.Kind,
            files = update.Files,
            allowedToolUpdates = update.AllowedToolUpdates,
            deletions = update.Deletions
        }, JsonOptions);
        if (plan.Length > MaxPlanBytes)
            throw new InvalidDataException("更新计划超过大小上限。");
        WriteRunner(updates);
        WriteAtomic(Path.Combine(updates, PendingFile), plan);
        var runner = CreateRunner(updates, "-PlanSha256", Convert.ToHexString(SHA256.HashData(plan)));
        if (waitForApproval)
        {
            runner.ArgumentList.Add("-WaitForApproval");
            runner.RedirectStandardInput = true;
            runner.RedirectStandardOutput = true;
        }
        return runner;
    }

    /// <summary>Returns a trusted runner when an interrupted update needs the app to exit for recovery.</summary>
    public static ProcessStartInfo? TryCreateRecoveryRunner(string targetRoot, int parentPid, out bool updateInProgress)
    {
        updateInProgress = false;
        string updates = UpdateDirectory(EnsurePlainPath(targetRoot, directory: true, mustExist: true));
        if (!Directory.Exists(EnsurePlainPath(updates, directory: true)))
            return null;

        // A normal startup need not create a lock until an updater has staged work.
        string journal = EnsurePlainPath(Path.Combine(updates, TransactionFile), directory: false);
        string pending = EnsurePlainPath(Path.Combine(updates, PendingFile), directory: false);
        if (!File.Exists(pending) && !File.Exists(journal))
            return null;
        using var transactionLock = TryAcquireUpdateLock(updates);
        if (transactionLock is null)
        {
            updateInProgress = true;
            return null;
        }
        if (!File.Exists(journal))
        {
            updateInProgress = PendingParentIsRunning(pending, parentPid);
            return null;
        }
        if (HasUnconsumedRecoveryFailure(journal, Path.Combine(updates, ResultFile)))
            return null;

        long parentStart = GetParentStartTicks(parentPid);
        WriteRunner(updates);
        return CreateRunner(updates, "-RecoverOnly", "-RecoveryParentPid",
            parentPid.ToString(System.Globalization.CultureInfo.InvariantCulture), "-RecoveryParentStartUtcTicks",
            parentStart.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public static AppUpdateInstallResult? ConsumeLastUpdateResult(string targetRoot)
    {
        string updates = UpdateDirectory(EnsurePlainPath(targetRoot, directory: true, mustExist: true));
        string path = EnsurePlainPath(Path.Combine(updates, ResultFile), directory: false);
        if (!File.Exists(path))
            return null;
        using var transactionLock = TryAcquireUpdateLock(updates);
        if (transactionLock is null || !File.Exists(path))
            return null;
        using var json = ReadJson(path, 64 * 1024);
        var result = json.RootElement.Deserialize<AppUpdateInstallResult>(JsonOptions);
        if (result is null)
            throw new InvalidDataException("更新结果为空。");
        File.Delete(path);
        return result;
    }

    private static List<ArchiveFile> ReadArchiveInventory(
        ZipArchive archive, bool full, IReadOnlyList<string> allowedTools, CancellationToken cancellationToken)
    {
        if (archive.Entries.Count > MaxArchiveEntries)
            throw new InvalidDataException("ZIP 包的条目数量超过更新上限。");
        var inventory = new Dictionary<string, ArchiveNode>(StringComparer.OrdinalIgnoreCase);
        var files = new List<ArchiveFile>();
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = entry.FullName.Replace('\\', '/');
            bool directory = path.EndsWith('/');
            if (directory)
                path = path[..^1];
            string[] parts = UpdateInstallPathPolicy.ValidateRelative(path);

            int unixType = entry.ExternalAttributes >> 16 & 0xf000;
            bool directoryAttribute = (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0 || unixType == 0x4000;
            if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                unixType is not (0 or 0x4000 or 0x8000) || (!directory && directoryAttribute) ||
                (directory && (entry.Length != 0 || unixType == 0x8000)))
                throw new InvalidDataException("ZIP 包含链接、特殊文件或无效的目录条目：" + entry.FullName);

            RegisterNodes(inventory, parts, directory);
            if (entry.Length < 0 || entry.Length > MaxExpandedBytes - expanded)
                throw new InvalidDataException("ZIP 包的解压大小超过更新上限。");
            expanded += entry.Length;
            if (!directory)
                files.Add(new(path, entry));
        }

        string[] top = inventory.Values.Where(node => !node.Path.Contains('/')).Select(node => node.Path).ToArray();
        string? wrapper = top.Length == 1 && inventory[top[0]].Directory && !UpdateInstallPathPolicy.IsKnownRoot(top[0]) ? top[0] : null;
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in inventory.Values)
        {
            string path = RemoveWrapper(node.Path, wrapper);
            if (!UpdateInstallPathPolicy.IsToolExcluded(path, node.Directory, allowedTools))
                continue;
            if (!full && node.Explicit)
                throw new InvalidDataException("精简更新包不得包含未获放行的工具路径：" + path);
            if (!node.Directory)
                excluded.Add(path);
        }

        var installFiles = files.Select(file => file with { Path = RemoveWrapper(file.Path, wrapper) })
            .Where(file => !excluded.Contains(file.Path))
            .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (string required in RequiredFiles)
        {
            if (!installFiles.Any(file => file.Path.Equals(required, StringComparison.OrdinalIgnoreCase) && file.Entry.Length > 0))
                throw new InvalidDataException("安装包缺少非空的程序文件：" + required);
        }
        return installFiles;
    }

    private static string[] DetermineDeletions(string root, IReadOnlySet<string> payloadPaths, IReadOnlyList<string>? explicitRemovals,
        CancellationToken cancellationToken)
    {
        var deletions = new HashSet<string>(explicitRemovals ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (string managed in UpdateInstallPathPolicy.ManagedDirectories)
        {
            if (payloadPaths.Any(path => UpdateInstallPathPolicy.IsWithin(path, managed)))
                AddStaleFiles(root, managed, payloadPaths, deletions, cancellationToken);
        }
        return deletions.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void AddStaleFiles(string root, string managed, IReadOnlySet<string> payloadPaths, HashSet<string> deletions,
        CancellationToken cancellationToken)
    {
        string managedRoot = EnsurePlainPath(SafeFiles.Child(root, managed), directory: true);
        if (!Directory.Exists(managedRoot))
            return;

        var pending = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Push(managedRoot);
        while (pending.TryPop(out string? directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = new DirectoryInfo(EnsurePlainPath(directory, directory: true, mustExist: true));
            foreach (var entry in source.EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relative = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                FileAttributes attributes = entry.Attributes;
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("托管目录包含重解析点：" + relative);
                UpdateInstallPathPolicy.ValidateRelative(relative);
                if (!visited.Add(relative))
                    throw new InvalidDataException("托管目录包含大小写冲突的路径：" + relative);
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push(entry.FullName);
                else if (!payloadPaths.Contains(relative) && deletions.Add(relative) && deletions.Count > UpdateInstallPathPolicy.MaxDeletions)
                    throw new InvalidDataException("更新计划中的待删除文件超过数量上限。");
            }
        }
    }

    private static void ValidateInstallTargets(string root, IReadOnlySet<string> payloadPaths, IReadOnlyList<string> deletions,
        IReadOnlyList<string> allowedTools, CancellationToken cancellationToken)
    {
        UpdateInstallPathPolicy.ValidateWorkerPair(payloadPaths);
        UpdateInstallPathPolicy.ValidateWorkerPair(deletions.ToHashSet(StringComparer.OrdinalIgnoreCase));
        UpdateInstallPathPolicy.ValidateTraceTriplet(payloadPaths);
        UpdateInstallPathPolicy.ValidateTraceTriplet(deletions.ToHashSet(StringComparer.OrdinalIgnoreCase));
        UpdateInstallPathPolicy.ValidateEmuSet(payloadPaths);
        UpdateInstallPathPolicy.ValidateEmuSet(deletions.ToHashSet(StringComparer.OrdinalIgnoreCase));
        var targets = new HashSet<string>(payloadPaths, StringComparer.OrdinalIgnoreCase);
        foreach (string deletion in deletions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UpdateInstallPathPolicy.ValidateDeletion(deletion, allowedTools);
            if (!targets.Add(deletion))
                throw new InvalidDataException("更新包不能同时安装和删除同一个文件：" + deletion);
        }
        foreach (string target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            UpdateInstallPathPolicy.RejectFileAncestor(target, targets);
            EnsurePlainPath(SafeFiles.Child(root, target), directory: false);
        }
    }

    private static void RegisterNodes(Dictionary<string, ArchiveNode> inventory, string[] parts, bool directory)
    {
        string path = "";
        for (int i = 0; i < parts.Length; i++)
        {
            bool explicitEntry = i == parts.Length - 1;
            bool isDirectory = !explicitEntry || directory;
            path = i == 0 ? parts[i] : path + "/" + parts[i];
            if (inventory.TryGetValue(path, out var node))
            {
                if (node.Path != path || node.Directory != isDirectory || node.Explicit && explicitEntry)
                    throw new InvalidDataException("ZIP 包含重复、大小写冲突或重叠的路径：" + path);
                if (explicitEntry)
                    inventory[path] = node with { Explicit = true };
            }
            else
            {
                inventory.Add(path, new(path, isDirectory, explicitEntry));
            }
        }
    }

    private static string RemoveWrapper(string path, string? wrapper) =>
        wrapper is null ? path : path.Length == wrapper.Length ? "" : path[(wrapper.Length + 1)..];

    internal static string EnsurePlainPath(string path, bool directory, bool mustExist = false)
    {
        try
        {
            return mustExist ? AgentPaths.Input(path, directory) : AgentPaths.Output(path, directory);
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException("更新路径不存在、类型有误或包含重解析点：" + path, error);
        }
    }

    private static string UpdateDirectory(string root) => Path.Combine(root, "Data", "updates");

    internal static void RejectConflictingUpdate(string updates, int parentPid)
    {
        if (File.Exists(EnsurePlainPath(Path.Combine(updates, TransactionFile), directory: false)))
            throw new InvalidDataException("上一次更新仍需恢复，请先完成恢复。");
        if (PendingParentIsRunning(EnsurePlainPath(Path.Combine(updates, PendingFile), directory: false), parentPid))
            throw new IOException("另一个蓝匣进程已准备重启更新。");
    }

    private static bool PendingParentIsRunning(string path, int ignorePid)
    {
        if (!File.Exists(path))
            return false;
        try
        {
            using var json = ReadJson(path, MaxPlanBytes);
            if (!json.RootElement.TryGetProperty("parentPid", out var parent) || !parent.TryGetInt32(out int pid) ||
                pid <= 0 || pid == ignorePid ||
                !json.RootElement.TryGetProperty("parentStartUtcTicks", out var start) || !start.TryGetInt64(out long ticks) || ticks <= 0)
                return false;
            return GetParentStartTicks(pid) == ticks;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException or
            ArgumentException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static FileStream AcquireUpdateLock(string updates) =>
        TryAcquireUpdateLock(updates) ?? throw new IOException("另一个蓝匣进程正在下载、准备或应用更新。");

    private static FileStream? TryAcquireUpdateLock(string updates)
    {
        string path = EnsurePlainPath(Path.Combine(updates, LockFile), directory: false);
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            return null;
        }
    }

    private static long GetParentStartTicks(int pid)
    {
        if (pid < 0)
            throw new ArgumentOutOfRangeException(nameof(pid));
        if (pid == 0)
            return 0;
        using var process = Process.GetProcessById(pid);
        return process.StartTime.ToUniversalTime().Ticks;
    }

    private static void ValidateVersion(string version)
    {
        if (string.IsNullOrEmpty(version) || version.Length > 200 || !AppSemanticVersion.TryParse(version, out _))
            throw new InvalidDataException("无法识别已安装的蓝匣版本。");
    }

    private static bool HasUnconsumedRecoveryFailure(string journal, string resultPath)
    {
        if (!File.Exists(EnsurePlainPath(resultPath, directory: false)))
            return false;
        try
        {
            using var result = ReadJson(resultPath, 64 * 1024);
            if (!result.RootElement.TryGetProperty("recoveryFailed", out var failed) || failed.ValueKind != JsonValueKind.True ||
                !result.RootElement.TryGetProperty("updateId", out var resultId))
                return false;
            if (resultId.ValueKind == JsonValueKind.Null)
                return true;
            using var transaction = ReadJson(journal, 64 * 1024);
            return transaction.RootElement.TryGetProperty("updateId", out var transactionId) &&
                resultId.GetString()?.Equals(transactionId.GetString(), StringComparison.Ordinal) == true;
        }
        catch (JsonException) { return false; }
        catch (InvalidDataException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static JsonDocument ReadJson(string path, int limit)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > limit)
            throw new InvalidDataException("更新状态文件超过大小上限。");
        return JsonDocument.Parse(input);
    }

    private static void WriteRunner(string updates)
    {
        using var resource = typeof(PortableUpdateApplier).Assembly.GetManifestResourceStream("BlueBox.PortableUpdateRunner")
            ?? throw new InvalidOperationException("安装包中缺少更新运行脚本。");
        using var script = new StreamReader(resource, new UTF8Encoding(false, true));
        byte[] bytes = [.. RunnerEncoding.GetPreamble(), .. RunnerEncoding.GetBytes(script.ReadToEnd())];
        WriteAtomic(Path.Combine(updates, RunnerFile), bytes);
    }

    private static void WriteAtomic(string path, ReadOnlySpan<byte> bytes)
    {
        EnsurePlainPath(path, directory: false);
        string temp = Path.Combine(Path.GetDirectoryName(path)!, $".write-{Guid.NewGuid():N}.tmp");
        bool owned = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                owned = true;
                output.Write(bytes);
                output.Flush(flushToDisk: true);
            }
            EnsurePlainPath(path, directory: false);
            File.Move(temp, path, overwrite: true);
            owned = false;
        }
        finally
        {
            if (owned)
                File.Delete(temp);
        }
    }

    private static ProcessStartInfo CreateRunner(string updates, params string[] arguments)
    {
        string powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new ProcessStartInfo(powershell)
        {
            WorkingDirectory = updates,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(updates, RunnerFile) })
            start.ArgumentList.Add(argument);
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        return start;
    }

    private sealed record ArchiveNode(string Path, bool Directory, bool Explicit);
    private sealed record ArchiveFile(string Path, ZipArchiveEntry Entry);
}
