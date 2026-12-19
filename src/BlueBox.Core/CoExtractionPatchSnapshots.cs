using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

internal sealed record PatchFileDigest(string Path, string Sha256);
internal sealed record PatchIndexBackup(string Path, string? Sha256);
internal sealed record PatchSnapshotReference(string Id, string Sha256);
internal sealed record PatchChangeCount(int AddedAssets, int UpdatedAssets, int UpdatedDialogue, int AddedDialogue);
internal sealed record PatchSnapshot(int SchemaVersion, string ProjectId, string SnapshotId, string PatchId,
    DateTimeOffset CreatedUtc, CoExtractionProvenance? Provenance, PatchChangeCount Summary,
    PatchIndexBackup[] BackupFiles, PatchFileDigest[] AddedFiles);
internal sealed record PatchRollbackArchive(int SchemaVersion, string ProjectId, string OperationId,
    PatchIndexBackup[] BackupFiles);
internal sealed record PatchJournal(int SchemaVersion, string ProjectId, string OperationId, string Operation,
    PatchSnapshotReference[] Snapshots, string? BeforeRollbackSha256 = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RestoredProjectSha256 = null);

internal sealed class CoExtractionPatchSnapshots(string projectRoot)
{
    internal const string ProjectIndex = "bluebox.project.json";
    internal const string RulesIndex = OrganizeRules.FileName;
    private const string SnapshotJson = "snapshot.json";
    private const string Active = "进行中.json";
    private const long ControlFileLimit = 128L * 1024 * 1024;
    private static readonly string[] NativeIndexes = [ProjectIndex, "assets.jsonl", CoExtractionProject.DialogueRelative, "分类索引.json", RulesIndex];
    private static readonly string[] AdditionFolders = ["资源", "PNG"];
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonDocumentOptions JsonLimits = new() { MaxDepth = 32, AllowDuplicateProperties = false };

    internal string ProjectRoot => projectRoot;
    private string SnapshotRoot => Checked(projectRoot, "诊断/回滚快照", directory: true);

    internal bool HasPending()
    {
        string path = Path.Combine(projectRoot, "诊断", "回滚快照", Active);
        ProjectOrganizer.CheckPath(projectRoot, path);
        return File.Exists(path) || Directory.Exists(path);
    }

    internal string WorkPath(string id) => Checked(SnapshotRoot, ".work-" + RequireId(id), directory: true);
    internal string ArchivePath(string id) => Checked(SnapshotRoot, "回滚前状态/" + RequireId(id), directory: true);
    private string SnapshotPath(string id) => Checked(SnapshotRoot, RequireId(id), directory: true);
    internal string IntakePath(string id) => Checked(WorkPath(id), "intake", directory: true);

    internal string CreateWork(string id)
    {
        string path = WorkPath(id);
        if (Directory.Exists(path)) throw new IOException("补丁临时目录已存在。");
        Directory.CreateDirectory(path);
        return path;
    }

    internal void RemoveWork(string id, List<string> warnings)
    {
        try
        {
            string work = WorkPath(id);
            if (Directory.Exists(work))
            {
                AgentPaths.CheckProjectTree(work, CancellationToken.None);
                Directory.Delete(work, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        { warnings.Add("补丁临时目录已保留：" + error.Message); }
    }

    internal PatchIndexBackup[] BackUpIndexes(string directory, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var indexes = new PatchIndexBackup[NativeIndexes.Length];
        for (int i = 0; i < NativeIndexes.Length; i++)
        {
            string relative = NativeIndexes[i];
            string source = Checked(projectRoot, relative, directory: false);
            string? sha = File.Exists(source) ? CopyNew(source, Checked(directory, relative, directory: false), token) : null;
            indexes[i] = new(relative, sha);
        }
        if (indexes[0].Sha256 == null) throw new IOException("原生项目清单在创建快照时消失。");
        return indexes;
    }

    internal void VerifyCurrent(PatchIndexBackup[] backups, CancellationToken token)
    {
        foreach (var backup in backups)
        {
            string path = Checked(projectRoot, backup.Path, directory: false);
            if ((File.Exists(path) ? Hash(path, token) : null) != backup.Sha256)
                throw new IOException("快照准备后项目文件发生变化，已保留：" + backup.Path);
        }
    }

    internal PatchSnapshotReference PublishSnapshot(string preparedDirectory, PatchSnapshot snapshot, CancellationToken token)
    {
        string manifest = Checked(preparedDirectory, SnapshotJson, directory: false);
        SaveControl(manifest, snapshot);
        string sha = Hash(manifest, token);
        Directory.Move(preparedDirectory, SnapshotPath(snapshot.SnapshotId));
        return new(snapshot.SnapshotId, sha);
    }

    internal string PublishRollbackArchive(string preparedDirectory, PatchRollbackArchive archive, CancellationToken token)
    {
        string manifest = Checked(preparedDirectory, SnapshotJson, directory: false);
        SaveControl(manifest, archive);
        string sha = Hash(manifest, token);
        string destination = ArchivePath(archive.OperationId);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        Directory.Move(preparedDirectory, destination);
        return sha;
    }

    internal PatchSnapshot ReadSnapshot(PatchSnapshotReference reference, string projectId, CancellationToken token,
        bool verifyBackups = true)
    {
        string directory = SnapshotPath(reference.Id);
        var snapshot = ReadControl<PatchSnapshot>(Checked(directory, SnapshotJson, directory: false), reference.Sha256, token);
        if (snapshot.SchemaVersion != 1 || snapshot.ProjectId != projectId || snapshot.SnapshotId != reference.Id ||
            snapshot.PatchId != reference.Id || snapshot.Summary == null || snapshot.AddedFiles == null)
            throw new InvalidDataException("回滚快照与当前项目或补丁不匹配。");
        if (verifyBackups) VerifyBackups(directory, snapshot.BackupFiles, projectId, token);
        var paths = new HashSet<string>(Paths);
        foreach (var added in snapshot.AddedFiles)
        {
            token.ThrowIfCancellationRequested();
            if (added == null || !IsDigest(added.Sha256) || !IsAddition(added.Path, snapshot.PatchId) || !paths.Add(added.Path))
                throw new InvalidDataException("回滚快照包含无效或重复的新增文件。");
            _ = Checked(projectRoot, added.Path);
        }
        return snapshot;
    }

    internal FileStream? OpenBackupIndex(PatchSnapshot snapshot, string relative, CancellationToken token)
    {
        var backup = snapshot.BackupFiles.Single(index => index.Path == relative);
        if (backup.Sha256 == null) return null;
        var input = File.OpenRead(Checked(SnapshotPath(snapshot.SnapshotId), relative, directory: false));
        try
        {
            if (SafeFiles.HashStream(input, token) != backup.Sha256)
                throw new InvalidDataException("读取时回滚快照的备份 SHA-256 不符：" + relative);
            input.Position = 0;
            return input;
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    internal (ProjectDocument Document, PatchIndexBackup[] Backups) ReadRollbackArchive(string id, string digest,
        string projectId, CancellationToken token)
    {
        string directory = ArchivePath(id);
        var archive = ReadControl<PatchRollbackArchive>(Checked(directory, SnapshotJson, directory: false), digest, token);
        if (archive.SchemaVersion != 1 || archive.ProjectId != projectId || archive.OperationId != id)
            throw new InvalidDataException("回滚前归档与当前事务不匹配。");
        return (VerifyBackups(directory, archive.BackupFiles, projectId, token), archive.BackupFiles);
    }

    internal string? PreserveLateEdits(PatchJournal journal, PatchIndexBackup[] before, PatchIndexBackup[] restored, CancellationToken token)
    {
        string? retained = null;
        for (int i = 0; i < NativeIndexes.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            string relative = NativeIndexes[i];
            string path = Checked(projectRoot, relative, directory: false);
            if (!File.Exists(path)) continue;
            using var input = File.OpenRead(path);
            string digest = CopyWithDigest(input, Stream.Null, token);
            if (digest == before[i].Sha256 || digest == restored[i].Sha256 ||
                relative == ProjectIndex && digest == journal.RestoredProjectSha256) continue;

            retained ??= Checked(ArchivePath(journal.OperationId), "中断后编辑/" + Guid.NewGuid().ToString("N"), directory: true);
            string destination = Checked(retained, relative, directory: false);
            input.Position = 0;
            SafeFiles.WriteReplacement(destination, output =>
            {
                if (CopyWithDigest(input, output, token) != digest)
                    throw new IOException("保留编辑时文件内容发生变化：" + relative);
                ((FileStream)output).Flush(flushToDisk: true);
            });
        }
        return retained;
    }

    private static ProjectDocument VerifyBackups(string directory, PatchIndexBackup[]? backups, string projectId, CancellationToken token)
    {
        if (backups?.Length != NativeIndexes.Length || backups[0]?.Sha256 == null)
            throw new InvalidDataException("回滚快照缺少原生索引清单。");
        for (int i = 0; i < NativeIndexes.Length; i++)
        {
            var backup = backups[i];
            if (backup == null || backup.Path != NativeIndexes[i] || backup.Sha256 != null && !IsDigest(backup.Sha256))
                throw new InvalidDataException("回滚快照含有无效的索引路径或 SHA-256。");
            string path = Checked(directory, backup.Path, directory: false);
            if (backup.Sha256 == null ? File.Exists(path) : !File.Exists(path) || Hash(path, token) != backup.Sha256)
                throw new InvalidDataException("回滚快照的备份 SHA-256 不符：" + backup.Path);
        }
        var document = DataJson.Load<ProjectDocument>(Checked(directory, ProjectIndex, directory: false));
        if (document.SchemaVersion != 1 || document.Imported || document.ProjectId != projectId)
            throw new InvalidDataException("回滚快照的项目清单与当前项目不匹配。");
        return document;
    }

    internal void RestoreIndexes(PatchSnapshot snapshot, CancellationToken token)
    {
        string directory = SnapshotPath(snapshot.SnapshotId);
        // Publish the document last so the live history describes the new indexes together.
        for (int index = 1; index <= snapshot.BackupFiles.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var backup = snapshot.BackupFiles[index % snapshot.BackupFiles.Length];
            string destination = Checked(projectRoot, backup.Path, directory: false);
            if (backup.Sha256 == null)
            {
                if (File.Exists(destination)) File.Delete(destination);
                continue;
            }
            if (File.Exists(destination) && Hash(destination, token) == backup.Sha256) continue;
            string source = Checked(directory, backup.Path, directory: false);
            SafeFiles.WriteReplacement(destination, output =>
            {
                using var input = File.OpenRead(source);
                string sha = CopyWithDigest(input, output, token);
                if (sha != backup.Sha256) throw new InvalidDataException("还原时快照备份发生变化：" + backup.Path);
                ((FileStream)output).Flush(flushToDisk: true);
            });
        }
    }

    internal PatchFileDigest[] ReadStagedAdditions(string id, CancellationToken token)
    {
        string intake = IntakePath(id);
        if (!Directory.Exists(intake)) return [];
        AgentPaths.CheckProjectTree(intake, token);
        var files = new List<PatchFileDigest>();
        foreach (string folder in AdditionFolders)
        {
            string section = Checked(intake, AdditionPrefix(folder, id), directory: true);
            if (!Directory.Exists(section)) continue;
            foreach (string path in Directory.EnumerateFiles(section, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(intake, path).Replace('\\', '/');
                _ = Checked(projectRoot, relative, directory: false);
                files.Add(new(relative, Hash(path, token)));
            }
        }
        if (Directory.EnumerateFiles(intake, "*", SearchOption.AllDirectories).Count() != files.Count)
            throw new InvalidDataException("补丁暂存包含专用子目录之外的文件。");
        return files.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
    }

    internal void PublishAdditions(PatchSnapshot snapshot, CancellationToken token)
    {
        if (!ReadStagedAdditions(snapshot.SnapshotId, token).SequenceEqual(snapshot.AddedFiles))
            throw new IOException("补丁暂存文件在生成快照后发生变化。");
        string intake = IntakePath(snapshot.SnapshotId);
        foreach (string folder in AdditionFolders)
        {
            string prefix = AdditionPrefix(folder, snapshot.PatchId);
            token.ThrowIfCancellationRequested();
            if (!snapshot.AddedFiles.Any(file => file.Path.StartsWith(prefix + '/', StringComparison.Ordinal))) continue;
            string destination = Checked(projectRoot, prefix, directory: true);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            Directory.Move(Checked(intake, prefix, directory: true), destination);
        }
    }

    internal int RemoveAdditions(PatchJournal journal, IEnumerable<PatchSnapshot> snapshots, List<string> warnings, CancellationToken token)
    {
        int removed = 0;
        foreach (var snapshot in snapshots)
        foreach (var item in snapshot.AddedFiles)
        {
            token.ThrowIfCancellationRequested();
            string prefix = AdditionPrefix(item.Path[..item.Path.IndexOf('/')], snapshot.PatchId);
            if (journal.Operation == "apply" && Directory.Exists(Checked(IntakePath(journal.OperationId), prefix, directory: true)))
                continue; // The atomic directory move did not publish this section.
            string original = Checked(projectRoot, item.Path);
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(item.Path)));
            string holding = Checked(WorkPath(journal.OperationId), "待清理/" + key, directory: false);
            if (Directory.Exists(original)) warnings.Add("新增文件路径现在是目录，已保留：" + item.Path);
            if (!File.Exists(holding) && File.Exists(original))
            {
                if (Hash(original, token) != item.Sha256)
                {
                    warnings.Add("新增文件已修改，已保留：" + item.Path);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(holding)!);
                File.Move(original, holding);
            }
            if (!File.Exists(holding)) continue;
            if (Hash(holding, token) == item.Sha256)
            {
                File.Delete(holding);
                removed++;
                continue;
            }
            string retained = File.Exists(original) || Directory.Exists(original)
                ? Checked(SnapshotRoot, "保留的编辑/" + journal.OperationId + "/" + item.Path, directory: false) : original;
            Directory.CreateDirectory(Path.GetDirectoryName(retained)!);
            File.Move(holding, retained);
            warnings.Add("新增文件在清理时被修改，已保留：" + retained);
        }
        return removed;
    }

    internal PatchJournal? ReadJournal(CancellationToken token)
    {
        string path = Checked(SnapshotRoot, Active, directory: false);
        PatchJournal journal;
        // The library may inspect this journal from a different project's rollback. Its read
        // handle must allow the owning project to finish and delete the journal concurrently.
        try { journal = ReadControl<PatchJournal>(path, null, token, FileShare.Read | FileShare.Delete); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        _ = RequireId(journal.OperationId);
        if (journal.SchemaVersion != 1 || string.IsNullOrWhiteSpace(journal.ProjectId) || journal.Snapshots is not { Length: > 0 } ||
            journal.Operation is not ("apply" or "rollback") ||
            journal.Operation == "apply" && (journal.Snapshots.Length != 1 || journal.Snapshots[0]?.Id != journal.OperationId || journal.BeforeRollbackSha256 != null) ||
            journal.Operation == "rollback" && !IsDigest(journal.BeforeRollbackSha256) ||
            journal.RestoredProjectSha256 != null && (journal.Operation != "rollback" || !IsDigest(journal.RestoredProjectSha256)))
            throw new InvalidDataException("无法核验未完成的补丁事务记录。");
        var ids = new HashSet<string>(Paths);
        foreach (var reference in journal.Snapshots)
            if (reference == null || !IsDigest(reference.Sha256) || !ids.Add(RequireId(reference.Id)))
                throw new InvalidDataException("补丁事务包含无效的快照引用。");
        return journal;
    }

    internal void Start(PatchJournal journal) => SaveControl(Checked(SnapshotRoot, Active, directory: false), journal);
    internal void Finish() => File.Delete(Checked(SnapshotRoot, Active, directory: false));

    internal void PublishRestoredProject(PatchJournal journal, byte[] index, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string digest = Convert.ToHexString(SHA256.HashData(index));
        // Record the exact generated bytes before publishing them, for interrupted rollback recovery.
        if (digest != journal.RestoredProjectSha256) Start(journal with { RestoredProjectSha256 = digest });
        SafeFiles.WriteReplacement(Checked(projectRoot, ProjectIndex, directory: false), output =>
        {
            output.Write(index);
            ((FileStream)output).Flush(flushToDisk: true);
        });
    }

    internal static string Checked(string root, string relative, bool? directory = null) =>
        AgentPaths.Output(SafeFiles.Child(root, relative.Replace('/', Path.DirectorySeparatorChar)), directory);

    internal static string RequireId(string? id) =>
        Guid.TryParseExact(id, "N", out var parsed) && parsed != Guid.Empty && id == parsed.ToString("N")
            ? id : throw new InvalidDataException("快照 ID 的格式无效。");

    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static string AdditionPrefix(string folder, string id) => folder + "/ai_patch/" + id;

    private static bool IsAddition(string? path, string id) => path != null && !path.Contains('\\') &&
        AdditionFolders.Any(folder => path.StartsWith(AdditionPrefix(folder, id) + '/', StringComparison.Ordinal));

    private static string CopyNew(string source, string destination, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var input = File.OpenRead(source);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        string hash = CopyWithDigest(input, output, token);
        output.Flush(flushToDisk: true);
        return hash;
    }

    private static string Hash(string path, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        return CopyWithDigest(input, Stream.Null, token);
    }

    private static string CopyWithDigest(Stream input, Stream output, CancellationToken token)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            for (int read; (read = input.Read(buffer)) > 0;)
            {
                token.ThrowIfCancellationRequested();
                output.Write(buffer, 0, read);
                digest.AppendData(buffer, 0, read);
            }
            token.ThrowIfCancellationRequested();
            return Convert.ToHexString(digest.GetHashAndReset());
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static T ReadControl<T>(string path, string? expected, CancellationToken token, FileShare sharing = FileShare.Read)
        where T : class
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, sharing);
        if (input.Length is 0 or > ControlFileLimit) throw new InvalidDataException("补丁事务控制文件大小无效。");
        if (expected != null && (!IsDigest(expected) || CopyWithDigest(input, Stream.Null, token) != expected))
            throw new InvalidDataException("补丁事务控制文件的 SHA-256 不符：" + path);
        input.Position = 0;
        using var json = JsonDocument.Parse(input, JsonLimits);
        return json.RootElement.Deserialize<T>(DataJson.Options) ?? throw new InvalidDataException("补丁事务控制文件为空。");
    }

    private static void SaveControl<T>(string path, T value) => SafeFiles.WriteReplacement(path, stream =>
    {
        JsonSerializer.Serialize(stream, value, DataJson.Options);
        ((FileStream)stream).Flush(flushToDisk: true);
    });
}
