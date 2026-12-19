using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed class LocalEngineStore
{
    private const string PendingFile = "pending.jsonl";
    private const string ConfirmedFile = "local-engines.jsonl";
    private const string HistoryFile = "history.jsonl";
    private const string KeyFile = ".seal.key";
    private const int MaxRecords = 4096;
    private const int MaxLineChars = 256 * 1024;
    private const long MaxFileBytes = 64L * 1024 * 1024;
    private const int MaxVerifiedSamples = 16;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonDocumentOptions DocumentJson = new() { MaxDepth = 32, AllowDuplicateProperties = false };
    private static readonly JsonSerializerOptions RecordJson = new(DataJson.LineOptions)
    {
        PropertyNameCaseInsensitive = false,
        MaxDepth = DocumentJson.MaxDepth,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    private sealed record StoredLine(string Text, string? Id = null, string? LineageId = null, string? ProjectId = null,
        string? SnapshotId = null, bool HasSeal = false, LocalEngineRecord? Record = null, string? Warning = null);

    private sealed record ReviewedActiveRecord(string? Id);

    private readonly string directory;

    public LocalEngineStore(string portableRoot) =>
        directory = Path.Combine(AgentPaths.Output(portableRoot, directory: true), "Data", "engine-library");

    public LocalEngineInventory List(CancellationToken token = default)
    {
        using var guard = Enter(token);
        using var seal = ReadSeal(tolerateUnavailable: true);
        var rows = ReadSealed(ConfirmedFile, seal, token);
        var activeIds = rows.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        return new(ReadPending(token).Where(record => !activeIds.Contains(record.Id)).ToArray(), Verified(rows).ToArray())
        {
            Warnings = Warnings(rows).ToArray()
        };
    }

    public IReadOnlyList<LocalEngineRecord> ReadConfirmed(CancellationToken token, Action<string>? warning = null)
    {
        List<StoredLine> rows;
        using (Enter(token))
        using (var seal = ReadSeal(tolerateUnavailable: true))
            rows = ReadSealed(ConfirmedFile, seal, token);
        if (warning != null)
            foreach (string message in Warnings(rows)) warning(message);
        return Verified(rows).ToArray();
    }

    // Structural validation shared by the read-only CLI/MCP preview and the actual review queue.
    public static void ValidateDraft(LocalEngineProposal proposal)
    {
        _ = LocalEngineVerifier.Normalize(proposal);
        if (!string.IsNullOrEmpty(proposal.LineageId)) _ = RequireLineageId(proposal.LineageId);
    }

    public LocalEngineRecord Propose(LocalEngineProposal proposal, string source, string project, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        string? requestedLineage = string.IsNullOrEmpty(proposal.LineageId) ? null : RequireLineageId(proposal.LineageId);
        string root = AgentPaths.Input(project, directory: true);
        string path = AgentPaths.Input(source, directory: false);
        AgentPaths.KeepDisjoint(root, directory);
        AgentPaths.KeepDisjoint(path, directory);
        using var projectGuard = ProjectMutationGate.Enter(root, token);
        using var sourceFile = File.OpenRead(path);
        var verified = LocalEngineVerifier.Verify(proposal, path, sourceFile, root, token);

        using var storeGuard = Enter(token);
        var pending = ReadPending(token);
        var confirmed = ReadStored(ConfirmedFile, token).ToList();
        string lineage = requestedLineage ?? AllocateLineage(pending, confirmed, ReadStored(HistoryFile, token));
        var activeIds = confirmed.Select(row => row.Id).ToHashSet(StringComparer.Ordinal);
        var previous = pending.Find(record => record.LineageId == lineage && !activeIds.Contains(record.Id));
        var draft = verified with
        {
            Id = Guid.NewGuid().ToString("N"),
            CreatedUtc = DateTimeOffset.UtcNow,
            LineageId = lineage,
            SupersedesId = previous?.Id
        };
        pending.RemoveAll(record => record.LineageId == lineage);
        pending.Add(draft);
        Write(PendingFile, pending.Select(Encode).ToList(), token);
        return draft;
    }

    public LocalEngineRecord ConfirmProposal(string id, CancellationToken token = default) =>
        ConfirmProposal(id, null, token, out _);

    public LocalEngineRecord ConfirmProposal(LocalEngineRecord reviewed, CancellationToken token = default, Action<string>? warning = null) =>
        ConfirmReviewedProposal(reviewed, token, warning, null);

    /// <summary>Confirms the reviewed draft against the active record shown during review. A null ID requires no active record in the lineage.</summary>
    public LocalEngineRecord ConfirmProposal(LocalEngineRecord reviewed, string? reviewedActiveId, CancellationToken token, Action<string>? warning = null) =>
        ConfirmReviewedProposal(reviewed, token, warning, new ReviewedActiveRecord(reviewedActiveId));

    private LocalEngineRecord ConfirmReviewedProposal(LocalEngineRecord reviewed, CancellationToken token, Action<string>? warning,
        ReviewedActiveRecord? reviewedActive)
    {
        ArgumentNullException.ThrowIfNull(reviewed);
        var confirmed = ConfirmProposal(reviewed.Id, reviewed, token, out string? cleanupWarning, reviewedActive);
        if (cleanupWarning != null) warning?.Invoke(cleanupWarning);
        return confirmed;
    }

    private LocalEngineRecord ConfirmProposal(string id, LocalEngineRecord? reviewed, CancellationToken token, out string? cleanupWarning,
        ReviewedActiveRecord? reviewedActive = null)
    {
        _ = CoExtractionPatchSnapshots.RequireId(id);
        cleanupWarning = null;
        string? reviewedJson = reviewed == null ? null : Encode(reviewed);
        LocalEngineRecord selected;
        string selectedJson;
        using (Enter(token))
        using (var seal = ReadSeal())
        {
            var confirmed = ReadSealed(ConfirmedFile, seal, token);
            if (FindConfirmedId(confirmed, id) is { } active)
            {
                CheckAlreadyActive(active);
                cleanupWarning = CompletePendingCleanup(
                    () => RemovePending(record => record.Id == id, reviewed == null ? token : CancellationToken.None), reviewed != null);
                return active;
            }
            selected = ReadPending(token).Find(record => record.Id == id)
                ?? throw (reviewed == null ? new ArgumentException("未找到待确认的本机引擎提案。", nameof(id)) : ProposalChanged());
            selectedJson = Encode(selected);
            if (reviewedJson != null && selectedJson != reviewedJson) throw ProposalChanged();
        }

        string root = AgentPaths.Input(selected.BoundProjectPath, directory: true);
        string path = AgentPaths.Input(selected.SourcePackagePath, directory: false);
        AgentPaths.KeepDisjoint(root, directory);
        AgentPaths.KeepDisjoint(path, directory);
        using var projectGuard = ProjectMutationGate.Enter(root, token);
        using var sourceFile = File.OpenRead(path);
        var verified = LocalEngineVerifier.Verify(selected, path, sourceFile, root, token, selected);
        if (verified.Verification.Quality is { Conflicts: > 0 })
            throw new InvalidDataException("提案证据存在冲突，请先修订规则或用 evidenceAssetIds 缩小范围，再重新提交审核。");
        using var storeGuard = Enter(token);
        using var storedSeal = ReadSeal();
        var activeRows = ReadSealed(ConfirmedFile, storedSeal, token);
        if (FindConfirmedId(activeRows, id) is { } alreadyActive)
        {
            CheckAlreadyActive(alreadyActive);
            if (reviewed != null)
                cleanupWarning = CompletePendingCleanup(() => RemovePending(record => record.Id == id, CancellationToken.None),
                    reportWarning: true);
            return alreadyActive;
        }
        var pending = ReadPending(token);
        int index = pending.FindIndex(record => record.Id == id);
        if (index < 0 || Encode(pending[index]) != selectedJson) throw ProposalChanged();
        var existing = selected.LineageId == null ? null : Verified(activeRows).SingleOrDefault(record => record.LineageId == selected.LineageId);
        if (reviewedActive != null && reviewedActive.Id != existing?.Id) throw ActiveRecordChanged();
        var history = ReadSealed(HistoryFile, storedSeal, token);
        string lineage = selected.LineageId ?? AllocateLineage(pending, activeRows, history);
        var activated = verified with
        {
            Id = id,
            LineageId = lineage,
            CreatedUtc = selected.CreatedUtc,
            ConfirmedUtc = DateTimeOffset.UtcNow,
            Revision = existing == null ? 1 : checked(existing.Revision + 1),
            SupersedesId = existing?.Id ?? selected.SupersedesId
        };
        var sample = Proof(activated);
        var samples = (existing?.VerifiedSamples ?? [])
            .Where(item => !item.SourcePackageSha256.Equals(sample.SourcePackageSha256, StringComparison.OrdinalIgnoreCase))
            .TakeLast(MaxVerifiedSamples - 1).Append(sample).ToList();

        if (storedSeal == null && (activeRows.Any(row => row.HasSeal) || history.Any(row => row.HasSeal)))
            throw new InvalidDataException("已签章的本机引擎库缺少确认密钥，请恢复原密钥后重试。");
        using var newSeal = storedSeal == null ? LocalEngineSeal.Create(directory, FilePath(KeyFile), token) : null;
        var signingKey = storedSeal ?? newSeal!;
        activated = Sign(activated with { VerifiedSamples = samples }, signingKey, history: false);
        var retainedHistory = RetainLineageHistory(history, lineage, existing);
        bool historyChanged = existing != null || retainedHistory.Count != history.Count;
        if (existing != null) Archive(retainedHistory, existing, signingKey, token);
        else if (historyChanged) Write(HistoryFile, retainedHistory.Select(row => row.Text).ToList(), token);

        // Activating the new row is the commit point. Restore the prior history if activation fails,
        // because the bounded archive may have evicted still-reachable versions from other lineages.
        try { WriteActive(activeRows, activated, token); }
        catch (Exception activationError) when (historyChanged)
        {
            try { Write(HistoryFile, history.Select(row => row.Text).ToList(), CancellationToken.None); }
            catch (Exception restorationError)
            {
                throw new IOException("本机引擎正式记录未写入，历史库恢复失败。",
                    new AggregateException(activationError, restorationError));
            }
            throw;
        }

        // A pending cleanup failure after the commit leaves a hidden shadow.
        pending.RemoveAt(index);
        cleanupWarning = CompletePendingCleanup(() => Write(PendingFile, pending.Select(Encode).ToList(), CancellationToken.None),
            reviewed != null);
        return activated;

        void CheckAlreadyActive(LocalEngineRecord active)
        {
            if (reviewed == null) return;
            var draft = active with
            {
                LineageId = reviewed.LineageId == null && active.Revision == 1 ? null : active.LineageId,
                ConfirmedUtc = null,
                Revision = 1,
                SupersedesId = active.Revision == 1 ? active.SupersedesId : reviewed.SupersedesId,
                RetainedPredecessor = null,
                VerifiedSamples = null,
                ConfirmSeal = null
            };
            if (Encode(draft) != reviewedJson) throw ProposalChanged();
            if (reviewedActive != null && (reviewedActive.Id == null ? active.Revision != 1
                    : active.Revision == 1 || active.SupersedesId != reviewedActive.Id))
                throw ActiveRecordChanged();
        }
    }

    private static InvalidDataException ProposalChanged() =>
        new("待确认的本机引擎提案已删除或改变，请重新检查提案。");

    private static InvalidDataException ActiveRecordChanged() =>
        new("本机引擎的当前版本已改变，请刷新清单后重新审阅。");

    private static string? CompletePendingCleanup(Action cleanup, bool reportWarning)
    {
        try
        {
            cleanup();
            return null;
        }
        catch (Exception error) when (reportWarning &&
            (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException))
        {
            return "本机引擎记录已生效，待确认池清理暂未完成。 " + error.Message;
        }
    }

    public bool WithdrawProposal(string id, CancellationToken token = default)
    {
        _ = CoExtractionPatchSnapshots.RequireId(id);
        using var guard = Enter(token);
        if (ReadStored(ConfirmedFile, token).Any(row => row.Id == id))
            throw new ArgumentException("该记录属于正式本机引擎库，不能通过撤回草稿删除。", nameof(id));
        return RemovePending(record => record.Id == id, token);
    }

    public bool RejectProposal(string id, CancellationToken token = default)
    {
        _ = CoExtractionPatchSnapshots.RequireId(id);
        using var guard = Enter(token);
        if (ReadStored(ConfirmedFile, token).Any(row => row.Id == id)) return false;
        return RemovePending(record => record.Id == id, token);
    }

    public bool DeleteRecord(string id, CancellationToken token = default)
    {
        _ = CoExtractionPatchSnapshots.RequireId(id);
        using var guard = Enter(token);
        var rows = ReadStored(ConfirmedFile, token).ToList();
        if (rows.RemoveAll(row => row.Id == id) == 0) return false;
        // Remove any interrupted promotion's shadow before deleting its confirmed row.
        RemovePending(record => record.Id == id, token);
        Write(ConfirmedFile, rows.Select(row => row.Text).ToList(), token);
        return true;
    }

    public IReadOnlyList<LocalEngineRecord> ReadHistory(string? lineageId = null, CancellationToken token = default) =>
        ReadHistory(lineageId, token, warning: null);

    public IReadOnlyList<LocalEngineRecord> ReadHistory(string? lineageId, CancellationToken token, Action<string>? warning)
    {
        if (lineageId != null) _ = RequireLineageId(lineageId);
        List<StoredLine> history;
        var entries = new List<LocalEngineRecord>();
        using (Enter(token))
        using (var seal = ReadSeal(tolerateUnavailable: true))
        {
            var current = Verified(ReadSealed(ConfirmedFile, seal, token));
            history = ReadSealed(HistoryFile, seal, token);
            var archived = IndexHistory(history);
            foreach (var active in current.Where(record => lineageId == null || record.LineageId == lineageId))
                for (var record = Previous(active, archived); record != null; record = Previous(record, archived))
                    entries.Add(record);
        }
        if (warning != null)
            foreach (string message in Warnings(history)) warning(message);
        return entries;
    }

    public LocalEngineRecord RollbackLineage(string lineageId, CancellationToken token = default) =>
        Rollback(lineageId, null, null, token);

    public LocalEngineRecord RollbackLineage(string lineageId, string expectedActiveId, string expectedRestoredId,
        CancellationToken token = default) =>
        Rollback(lineageId, CoExtractionPatchSnapshots.RequireId(expectedActiveId),
            CoExtractionPatchSnapshots.RequireId(expectedRestoredId), token);

    private LocalEngineRecord Rollback(string lineageId, string? expectedActiveId, string? expectedRestoredId, CancellationToken token)
    {
        _ = RequireLineageId(lineageId);
        LocalEngineRecord current;
        LocalEngineRecord archived;
        using (Enter(token))
        using (var seal = ReadSeal())
        {
            var rows = ReadSealed(ConfirmedFile, seal, token);
            (current, archived) = SelectRollback(lineageId, rows, seal, token, out _);
            if (expectedActiveId != null && (current.Id != expectedActiveId || archived.Id != expectedRestoredId))
                throw new InvalidDataException("本机引擎的当前版本或历史版本已改变，请重新审阅。");
        }

        // A patch rollback holds the project lock while revoking its library rows. Keep that lock
        // order here and verify the owning project before accepting the archived snapshot again.
        string? project = archived.BoundSnapshotId == "ingest" ? null : AgentPaths.Input(archived.BoundProjectPath, directory: true);
        using var projectGuard = project == null ? null : ProjectMutationGate.Enter(project, token);
        if (project != null)
        {
            ProjectMutationGate.VerifyNoPendingTransaction(project);
            var document = CoExtractionPatchService.ReadNativeDocument(project);
            if (document.ProjectId != archived.BoundProjectId ||
                document.CoExtraction?.Patches.Any(patch => patch.SnapshotId == archived.BoundSnapshotId &&
                    patch.SnapshotSha256 == archived.BoundSnapshotSha256) != true)
                throw new InvalidDataException("历史版本绑定的项目补丁快照已撤销或改变。");
            _ = new CoExtractionPatchSnapshots(project).ReadSnapshot(
                new(archived.BoundSnapshotId!, archived.BoundSnapshotSha256!), archived.BoundProjectId, token);
        }

        using var storeGuard = Enter(token);
        using var signingKey = ReadSeal() ?? throw new InvalidDataException("本机引擎库缺少确认密钥。");
        var activeRows = ReadSealed(ConfirmedFile, signingKey, token);
        var selection = SelectRollback(lineageId, activeRows, signingKey, token, out var history);
        if (current.Id != selection.Current.Id || archived.Id != selection.Archived.Id)
            throw new InvalidDataException("本机引擎的当前版本或历史版本已改变，请重新审阅。");
        var restored = Sign(selection.Archived, signingKey, history: false);
        // A failed earlier pending cleanup for the discarded revision must not re-expose it as a draft.
        RemovePending(record => record.Id == current.Id, token);
        WriteActive(activeRows, restored, token);
        // The restored row is already active. A failed archive cleanup leaves a hidden shadow that
        // a subsequent confirmation or cascade can remove without changing the rollback result.
        try
        {
            var retainedHistory = RetainLineageHistory(history, lineageId, restored);
            Write(HistoryFile, retainedHistory.Select(row => row.Text).ToList(), CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException) { }
        return restored;
    }

    private (LocalEngineRecord Current, LocalEngineRecord Archived) SelectRollback(string lineageId, List<StoredLine> rows,
        LocalEngineSeal? seal, CancellationToken token, out List<StoredLine> history)
    {
        var current = Verified(rows).SingleOrDefault(record => record.LineageId == lineageId)
            ?? throw new ArgumentException("未找到该谱系的有效正式版本。", nameof(lineageId));
        history = ReadSealed(HistoryFile, seal, token);
        var archived = Previous(current, IndexHistory(history))
            ?? throw new ArgumentException("该谱系没有可回退的有效历史版本。", nameof(lineageId));
        return (current, archived);
    }

    private static LocalEngineRecord? Previous(LocalEngineRecord current, Dictionary<string, LocalEngineRecord> history)
    {
        string? id = current.RetainedPredecessor?.Id ?? current.SupersedesId;
        int expectedRevision = current.RetainedPredecessor?.Revision ?? current.Revision - 1;
        return id != null && history.TryGetValue(id, out var previous) && current.LineageId == previous.LineageId &&
            previous.Revision == expectedRevision ? previous : null;
    }

    private static Dictionary<string, LocalEngineRecord> IndexHistory(IEnumerable<StoredLine> history) =>
        Verified(history).ToDictionary(record => record.Id, StringComparer.Ordinal);

    private static void AddHistoryAncestors(LocalEngineRecord current, Dictionary<string, LocalEngineRecord> history,
        HashSet<string> reachable)
    {
        for (var previous = Previous(current, history); previous != null && reachable.Add(previous.Id);
            previous = Previous(previous, history)) { }
    }

    private static List<StoredLine> RetainLineageHistory(List<StoredLine> history, string lineage, LocalEngineRecord? current)
    {
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        if (current != null) AddHistoryAncestors(current, IndexHistory(history), reachable);
        return history.Where(row => row.Record == null || row.Record.LineageId != lineage || reachable.Contains(row.Record.Id)).ToList();
    }

    internal void RevokeSnapshots(CoExtractionPatchSnapshots project, ProjectDocument retainedProject,
        IReadOnlyList<PatchSnapshotReference> revokedSnapshots, CancellationToken token)
    {
        var revoked = revokedSnapshots.Select(snapshot => snapshot.Id).ToHashSet(StringComparer.Ordinal);
        using var guard = Enter(token);
        bool IsRevoked(string? boundProject, string? snapshot) =>
            boundProject == retainedProject.ProjectId && snapshot != null && revoked.Contains(snapshot);
        using var seal = ReadSeal(tolerateUnavailable: true);
        var history = ReadSealed(HistoryFile, seal, token);
        var active = ReadSealed(ConfirmedFile, seal, token);
        var originalHistory = IndexHistory(history);
        var remainingActive = new List<StoredLine>(active.Count);
        bool activeChanged = false;
        foreach (var row in active)
        {
            token.ThrowIfCancellationRequested();
            if (!IsRevoked(row.ProjectId, row.SnapshotId))
            {
                var retained = UpdatePredecessor(row, archived: false);
                activeChanged |= !ReferenceEquals(row, retained);
                remainingActive.Add(retained);
                continue;
            }
            activeChanged = true;
            if (seal == null || row.Record is not { } current) continue;
            for (var previous = Previous(current, originalHistory); previous != null; previous = Previous(previous, originalHistory))
            {
                token.ThrowIfCancellationRequested();
                if (IsRevoked(previous.BoundProjectId, previous.BoundSnapshotId) ||
                    !CanRestoreSnapshot(previous, project, retainedProject, token)) continue;
                var restored = Sign(RetainPredecessor(previous), seal, history: false);
                remainingActive.Add(new(Encode(restored), Record: restored));
                break;
            }
        }

        var unrevokedHistory = history.Where(row => !IsRevoked(row.ProjectId, row.SnapshotId))
            .Select(row => UpdatePredecessor(row, archived: true)).ToList();
        var unrevokedById = IndexHistory(unrevokedHistory);
        var reachable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in Verified(remainingActive)) AddHistoryAncestors(record, unrevokedById, reachable);
        var unverifiedLineages = remainingActive.Where(row => row.Record == null)
            .Select(row => row.LineageId).ToHashSet(StringComparer.Ordinal);
        var remainingHistory = unrevokedHistory.Where(row => row.Record == null || reachable.Contains(row.Record.Id) ||
            unverifiedLineages.Contains(row.Record.LineageId)).ToList();

        // Keep the original chain until the active replacement is committed. A retry after that
        // point keeps the restored active row and removes the same revoked and unreachable history.
        RemovePending(record => IsRevoked(record.BoundProjectId, record.BoundSnapshotId), token);
        if (activeChanged) Write(ConfirmedFile, remainingActive.Select(row => row.Text).ToList(), token);
        if (!remainingHistory.SequenceEqual(history)) Write(HistoryFile, remainingHistory.Select(row => row.Text).ToList(), token);

        StoredLine UpdatePredecessor(StoredLine row, bool archived)
        {
            if (seal == null || row.Record is not { } record) return row;
            var retained = RetainPredecessor(record);
            if (ReferenceEquals(retained, record)) return row;
            var signed = Sign(retained, seal, history: archived);
            return row with { Record = signed, Text = Encode(signed) };
        }

        LocalEngineRecord RetainPredecessor(LocalEngineRecord record)
        {
            var previous = Previous(record, originalHistory);
            if (previous == null || !IsRevoked(previous.BoundProjectId, previous.BoundSnapshotId)) return record;
            // Walk the authenticated original links before removing revoked rows. Keep the
            // confirmed relationship intact and sign the nearest surviving predecessor separately.
            while (previous != null && IsRevoked(previous.BoundProjectId, previous.BoundSnapshotId))
            {
                token.ThrowIfCancellationRequested();
                previous = Previous(previous, originalHistory);
            }
            return previous == null ? record : record with { RetainedPredecessor = new(previous.Id, previous.Revision) };
        }
    }

    private bool CanRestoreSnapshot(LocalEngineRecord record, CoExtractionPatchSnapshots project, ProjectDocument retainedProject,
        CancellationToken token)
    {
        if (record.BoundSnapshotId == "ingest") return true;
        try
        {
            string root = AgentPaths.Input(record.BoundProjectPath, directory: true);
            AgentPaths.KeepDisjoint(root, directory);
            bool sameRoot = string.Equals(root, project.ProjectRoot, OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            var snapshots = sameRoot ? project : new CoExtractionPatchSnapshots(root);
            var document = sameRoot ? retainedProject : CoExtractionPatchService.ReadNativeDocument(root);
            if (document.ProjectId != record.BoundProjectId) return false;
            var matches = document.CoExtraction?.Patches?.Where(patch => patch?.SnapshotId == record.BoundSnapshotId).Take(2).ToArray();
            if (matches is not [{ } patch] || patch.Id != record.BoundSnapshotId || patch.SnapshotSha256 != record.BoundSnapshotSha256)
                return false;
            _ = snapshots.ReadSnapshot(new(record.BoundSnapshotId!, record.BoundSnapshotSha256!), record.BoundProjectId, token);
            if (sameRoot) return true;

            // We hold the library mutex, so a foreign project can start a rollback but cannot
            // finish revoking its rows. Read its journal without entering its project mutex.
            // A rollback that starts after this check will see the replacement active row.
            var foreignJournal = snapshots.ReadJournal(token);
            return foreignJournal == null || foreignJournal.ProjectId == record.BoundProjectId &&
                !foreignJournal.Snapshots.Any(snapshot => snapshot.Id == record.BoundSnapshotId);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException or JsonException)
        {
            return false;
        }
    }

    private IDisposable Enter(CancellationToken token) =>
        ProjectMutationGate.Enter(AgentPaths.Output(directory, directory: true), token);

    private string FilePath(string name) => CoExtractionPatchSnapshots.Checked(directory, name, directory: false);

    private LocalEngineSeal? ReadSeal(bool tolerateUnavailable = false)
    {
        try { return LocalEngineSeal.Open(FilePath(KeyFile)); }
        catch (Exception error) when (error is ArgumentException or CryptographicException or IOException or InvalidDataException
            or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            if (tolerateUnavailable) return null;
            throw new InvalidDataException("无法读取本机引擎确认密钥。", error);
        }
    }

    private List<LocalEngineRecord> ReadPending(CancellationToken token)
    {
        var records = new List<LocalEngineRecord>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var lineages = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in ReadLines(PendingFile, token))
        {
            LocalEngineRecord record;
            try { record = JsonSerializer.Deserialize<LocalEngineRecord>(line, RecordJson) ?? throw new JsonException("空记录。"); }
            catch (JsonException error) { throw new InvalidDataException("待确认文件包含无效的本机引擎记录。", error); }
            ValidateRecord(record, pending: true);
            if (!ids.Add(record.Id) || record.LineageId is { } lineage && !lineages.Add(lineage))
                throw new InvalidDataException("待确认文件中存在重复的本机引擎记录 ID 或谱系编号。");
            records.Add(record);
        }
        return records;
    }

    private static void ValidateRecord(LocalEngineRecord record, bool pending)
    {
        _ = CoExtractionPatchSnapshots.RequireId(record.Id);
        if (record.SupersedesId != null) _ = CoExtractionPatchSnapshots.RequireId(record.SupersedesId);
        if (record.LineageId != null) _ = RequireLineageId(record.LineageId);
        if (record.SchemaVersion != 1 || (record.ConfirmedUtc == null) != pending || record.CreatedUtc == default ||
            !CoExtractionPatchSnapshots.IsDigest(record.SourcePackageSha256) ||
            !CoExtractionPatchSnapshots.IsDigest(record.EvidenceSha256) ||
            record.SourceSampleSize <= 0 || string.IsNullOrWhiteSpace(record.BoundProjectId) ||
            record.BoundSnapshotId == null || string.IsNullOrWhiteSpace(record.SourcePackagePath) ||
            string.IsNullOrWhiteSpace(record.BoundProjectPath) || string.IsNullOrWhiteSpace(record.BoundSourceRoot) ||
            record.Verification is not { SourceVerified: true })
            throw new InvalidDataException("本机引擎记录无效。");
        if (pending)
        {
            if (record.Revision != 1 || record.ConfirmSeal != null || record.VerifiedSamples != null || record.RetainedPredecessor != null)
                throw new InvalidDataException("待确认本机引擎提案包含无效的确认字段。");
        }
        else
        {
            if (record.LineageId == null || record.Revision < 1 || record.Revision > 1 && record.SupersedesId == null ||
                record.VerifiedSamples is not { Count: > 0 and <= MaxVerifiedSamples } samples ||
                samples.Any(sample => sample == null || !CoExtractionPatchSnapshots.IsDigest(sample.SourcePackageSha256) ||
                    sample.SourceSampleSize <= 0 || sample.Revision < 1 || sample.Revision > record.Revision ||
                    sample.ConfirmedUtc == default || string.IsNullOrWhiteSpace(sample.BoundProjectId) ||
                    string.IsNullOrWhiteSpace(sample.SourcePackageExtension)) ||
                samples.Select(sample => sample.SourcePackageSha256).Distinct(StringComparer.OrdinalIgnoreCase).Count() != samples.Count ||
                samples[^1] != Proof(record))
                throw new InvalidDataException("本机引擎正式记录的谱系或样本证明无效。");
            if (record.RetainedPredecessor is { } retained)
            {
                _ = CoExtractionPatchSnapshots.RequireId(retained.Id);
                if (retained.Revision < 1 || retained.Revision >= record.Revision - 1 || retained.Id == record.Id ||
                    retained.Id == record.SupersedesId)
                    throw new InvalidDataException("本机引擎正式记录的保留前置版本无效。");
            }
        }
        LocalEngineVerifier.ValidateStoredProposal(record);
    }

    private static LocalEngineSampleProof Proof(LocalEngineRecord record) =>
        new(record.SourcePackageSha256, record.SourcePackageExtension, record.SourceSampleSize, record.BoundProjectId,
            record.Revision, record.ConfirmedUtc!.Value);

    private IEnumerable<StoredLine> ReadStored(string name, CancellationToken token, LocalEngineSeal? seal = null, bool checkSeal = false)
    {
        int index = 0;
        foreach (string text in ReadLines(name, token))
        {
            index++;
            yield return ParseRow(text, name, index, seal, checkSeal);
        }
    }

    private static StoredLine ParseRow(string text, string name, int index, LocalEngineSeal? seal, bool checkSeal)
    {
        var row = new StoredLine(text);
        try
        {
            using var document = JsonDocument.Parse(text, DocumentJson);
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object) throw new JsonException("记录必须为 JSON 对象。");
            string? id = StringValue("id");
            string? lineage = StringValue("lineageId");
            string? signature = StringValue("confirmSeal");
            row = new(text, id, lineage, StringValue("boundProjectId"), StringValue("boundSnapshotId"),
                !string.IsNullOrEmpty(signature));
            if (!checkSeal) return row;
            if (!row.HasSeal) return WithWarning("缺少有效的确认签章，旧记录需要重新提案并由用户确认。");
            if (seal == null) return WithWarning("确认密钥缺失或不可用，记录未生效。");
            if (!seal.Verify(json, signature!, history: name == HistoryFile))
                return WithWarning("确认签章校验失败，记录未生效。");
            var record = json.Deserialize<LocalEngineRecord>(RecordJson) ?? throw new JsonException("空记录。");
            ValidateRecord(record, pending: false);
            return row with { Record = record };

            string? StringValue(string property) =>
                json.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException)
        {
            return WithWarning("记录格式无效，记录未生效。");
        }

        StoredLine WithWarning(string message) => row with { Warning = $"{name}（第 {index} 条）{message}" };
    }

    private List<StoredLine> ReadSealed(string name, LocalEngineSeal? seal, CancellationToken token)
    {
        var rows = ReadStored(name, token, seal, checkSeal: true).ToList();
        var valid = Verified(rows).ToList();
        var duplicateIds = valid.GroupBy(record => record.Id, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var duplicateLineages = name != ConfirmedFile ? [] : valid.GroupBy(record => record.LineageId, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        for (int index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (row.Record != null && (duplicateIds.Contains(row.Record.Id) || duplicateLineages.Contains(row.Record.LineageId)))
                rows[index] = row with { Record = null, Warning = $"{name}（第 {index + 1} 条）记录 ID 或谱系重复，记录未生效。" };
        }
        return rows;
    }

    private IEnumerable<string> ReadLines(string name, CancellationToken token)
    {
        string path = FilePath(name);
        if (!File.Exists(path)) yield break;
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxFileBytes) throw new InvalidDataException("本机引擎库文件超出大小限制：" + name);
        using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false);
        int count = 0;
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (line.Length > MaxLineChars) throw new InvalidDataException("本机引擎记录超出大小限制：" + name);
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (++count > MaxRecords) throw new InvalidDataException("本机引擎库超出记录限制：" + name);
            yield return line;
        }
    }

    private static LocalEngineRecord? FindConfirmedId(List<StoredLine> rows, string id)
    {
        var record = Verified(rows).SingleOrDefault(record => record.Id == id);
        if (record == null && rows.Any(row => row.Id == id))
            throw new InvalidDataException("该 ID 对应的正式记录未通过签章校验，请重新提案。");
        return record;
    }

    private static IEnumerable<LocalEngineRecord> Verified(IEnumerable<StoredLine> rows) =>
        rows.Select(row => row.Record).OfType<LocalEngineRecord>();

    private static IEnumerable<string> Warnings(IEnumerable<StoredLine> rows) => rows.Select(row => row.Warning).OfType<string>();

    private static string AllocateLineage(IEnumerable<LocalEngineRecord> pending, IEnumerable<StoredLine> confirmed,
        IEnumerable<StoredLine> history)
    {
        var occupied = pending.Select(record => record.LineageId).Concat(confirmed.Select(row => row.LineageId))
            .Concat(history.Select(row => row.LineageId)).ToHashSet(StringComparer.Ordinal);
        string prefix = "LE-" + DateTimeOffset.UtcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-";
        string lineage;
        do { lineage = prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)); }
        while (occupied.Contains(lineage));
        return lineage;
    }

    private static string RequireLineageId(string lineage) =>
        lineage is { Length: 18 } && lineage.StartsWith("LE-", StringComparison.Ordinal) && lineage[11] == '-' &&
        lineage.AsSpan(3, 8).IndexOfAnyExcept("0123456789") < 0 && lineage.AsSpan(12).IndexOfAnyExcept("0123456789ABCDEF") < 0
            ? lineage : throw new InvalidDataException("本机引擎谱系编号必须为 LE-YYYYMMDD-XXXXXX。");

    private bool RemovePending(Predicate<LocalEngineRecord> choose, CancellationToken token)
    {
        var records = ReadPending(token);
        if (records.RemoveAll(choose) == 0) return false;
        Write(PendingFile, records.Select(Encode).ToList(), token);
        return true;
    }

    private void Archive(List<StoredLine> history, LocalEngineRecord existing, LocalEngineSeal seal, CancellationToken token)
    {
        string newer = Encode(Sign(existing, seal, history: true));
        var rows = history.Where(row => row.Id != existing.Id).Select(row => row.Text).Append(newer).ToList();
        long bytes = rows.Sum(row => (long)Utf8.GetByteCount(row) + 1);
        int start = 0;
        while (rows.Count - start > MaxRecords || bytes > MaxFileBytes)
        {
            bytes -= Utf8.GetByteCount(rows[start]) + 1;
            start++;
        }
        rows.RemoveRange(0, start);
        Write(HistoryFile, rows, token);
    }

    private void WriteActive(List<StoredLine> active, LocalEngineRecord record, CancellationToken token)
    {
        string line = Encode(record);
        var rows = active.Select(row => row.Text).ToList();
        int index = active.FindIndex(row => row.LineageId == record.LineageId);
        if (index < 0) rows.Add(line);
        else
        {
            rows[index] = line;
            for (int i = active.Count - 1; i > index; i--)
                if (active[i].LineageId == record.LineageId) rows.RemoveAt(i);
        }
        Write(ConfirmedFile, rows, token);
    }

    private void Write(string name, List<string> rows, CancellationToken token)
    {
        if (rows.Count > MaxRecords) throw new InvalidDataException("本机引擎库超出记录限制：" + name);
        string path = FilePath(name);
        using var writes = SafeFiles.ProtectProjectWrites(directory);
        SafeFiles.WriteReplacement(path, output =>
        {
            using var writer = new StreamWriter(output, Utf8, leaveOpen: true) { NewLine = "\n" };
            foreach (string row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (row.Length > MaxLineChars) throw new InvalidDataException("本机引擎记录超出大小限制。");
                writer.WriteLine(row);
            }
            writer.Flush();
            if (output.Length > MaxFileBytes) throw new InvalidDataException("本机引擎库文件超出大小限制：" + name);
            token.ThrowIfCancellationRequested();
            ((FileStream)output).Flush(flushToDisk: true);
        });
    }

    private static LocalEngineRecord Sign(LocalEngineRecord record, LocalEngineSeal key, bool history) =>
        record with { ConfirmSeal = key.Sign(JsonSerializer.SerializeToElement(record, RecordJson), history) };

    private static string Encode(LocalEngineRecord record) => JsonSerializer.Serialize(record, RecordJson);
}
