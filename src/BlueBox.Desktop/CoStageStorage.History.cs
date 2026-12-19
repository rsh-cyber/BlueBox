using System.IO;
using BlueBox.Core;

namespace BlueBox.Desktop;

internal static partial class CoStageStorage
{
    internal sealed record HistoryRow(string Identity, Preview? Snapshot, string? ProjectId, string Reason)
    {
        public string Title => Identity + " · " + Reason;
        internal bool CanClear => ProjectId != null && Snapshot?.Info is { Published: true, Registered: true, Protected: false };
    }

    private static IDisposable ReadGate(string path, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(2));
        try { return ProjectMutationGate.EnterReadOnly(path, wait.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new IOException("缓存或项目正在更新。"); }
    }

    private static string ManagedParent(string stateRoot)
    {
        if (BlindRoundPaths.Current != null) throw new InvalidOperationException("盲测模式不可清理历史缓存。");
        return CoWorkerImage.LocalPath(Path.Combine(stateRoot, "Data", "co-tasks"));
    }

    private static void CheckRegistrationPaths(string stage, IReadOnlyList<RecentProject> registered)
    {
        foreach (var record in registered)
            foreach (string? path in new[] { record.Root, record.IndexRoot, record.SourceRoot })
                if (!string.IsNullOrWhiteSpace(path)) AgentPaths.KeepDisjoint(stage, CoWorkerImage.LocalPath(path));
    }

    private static string RegisteredId(string path, IReadOnlyList<RecentProject> registered)
    {
        var match = registered.Single(r => RecentProject.SameRoot(path, r.Root));
        var current = ProjectMutationGate.ReadCurrent(path);
        if (current == null || string.IsNullOrEmpty(match.ProjectId) || match.Availability(true, current) != "ready")
            throw new InvalidDataException("原登记或正式项目已变化。");
        return match.ProjectId;
    }

    internal static HistoryRow[] History(string stateRoot, IReadOnlyList<RecentProject> registered, CancellationToken token)
    {
        string parent = ManagedParent(stateRoot);
        if (!Directory.Exists(parent)) return [];
        using var home = Pin(stateRoot);
        using var data = Pin(Path.Combine(stateRoot, "Data"));
        using var tasks = Pin(parent);
        var list = new List<HistoryRow>();
        foreach (string stage in Directory.EnumerateDirectories(parent).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            string identity = Path.GetFileName(stage);
            if (!Guid.TryParseExact(identity, "N", out _)) continue;
            Preview? measured = null;
            try
            {
                CheckRegistrationPaths(stage, registered);
                using var pin = Pin(stage);
                using var lease = ReadGate(stage, token);
                var inventory = Scan(stage, identity, true, token);
                measured = inventory.Preview;
                var info = CoStageRecovery.Inspect(stateRoot, stage);
                measured = measured with { Info = info };
                if (info is not { Published: true, Registered: true, Protected: false })
                {
                    list.Add(new(identity, measured, null, info.Protected ? "成果受保护，请先恢复" :
                        info.Published ? "尚未登记，请先恢复登记" : "缺少已发布凭证"));
                    continue;
                }
                AgentPaths.KeepDisjoint(stage, info.ProjectPath);
                using var project = ReadGate(info.ProjectPath, token);
                string id = RegisteredId(info.ProjectPath, registered);
                ReviewPublished(stateRoot, inventory.Tree, info.ProjectPath, false, token);
                list.Add(new(identity, measured, id, "已登记，清理前将复核原件"));
            }
            catch (Exception ex) when (Expected(ex))
            {
                list.Add(new(identity, measured, null, "占用、链接、登记异常或存在未入库文件，禁止清理"));
            }
        }
        return list.ToArray();
    }

    internal static long ClearHistory(string stateRoot, HistoryRow row, IReadOnlyList<RecentProject> registered, CancellationToken token)
    {
        if (!row.CanClear || row.Snapshot is not { Info: { } proof } snapshot ||
            !Guid.TryParseExact(row.Identity, "N", out _)) throw new InvalidOperationException("尚未确认历史任务。");
        string parent = ManagedParent(stateRoot);
        string stage = Path.Combine(parent, row.Identity);
        if (stage != snapshot.Stage || row.Identity != snapshot.TaskId) throw new InvalidDataException("任务身份不符。");
        using var home = Pin(stateRoot);
        using var data = Pin(Path.Combine(stateRoot, "Data"));
        using var tasks = Pin(parent);
        CheckRegistrationPaths(stage, registered);
        using var lease = ReadGate(AgentPaths.Input(stage, true), token);
        if (CoStageRecovery.Inspect(stateRoot, stage) != proof) throw new InvalidDataException("项目发布凭证已变化。");
        AgentPaths.KeepDisjoint(stage, proof.ProjectPath);
        using var projectPin = Pin(proof.ProjectPath);
        using var projectGate = ReadGate(proof.ProjectPath, token);
        if (RegisteredId(proof.ProjectPath, registered) != row.ProjectId)
            throw new InvalidDataException("原项目登记已变化。");
        var current = Scan(stage, row.Identity, true, token);
        if ((current.Preview with { Info = CoStageRecovery.Inspect(stateRoot, stage) }) != snapshot)
            throw new IOException("缓存已变化，请重新检查。");
        token.ThrowIfCancellationRequested();
        ReviewPublished(stateRoot, current.Tree, proof.ProjectPath, true, token);
        if (Scan(stage, row.Identity, true, token).Preview != current.Preview)
            throw new IOException("缓存已变化，请重新检查。");
        token.ThrowIfCancellationRequested();
        // No cancellation during unlink. An interrupted partial delete would invalidate the inventory.
        return RemoveTree(current.Tree);
    }
}
