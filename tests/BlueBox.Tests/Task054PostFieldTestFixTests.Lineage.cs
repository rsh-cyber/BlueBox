using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueBox.Core;

internal static partial class Task054PostFieldTestFixTests
{
    private static void RunLineage(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task054-lineage");
        test("TASK-054 项目补丁回滚恢复 ingest v1，重升 v2 后可手工回退", () =>
        {
            var fixture = new LineageFixture(work, "ingest-fallback");
            var first = fixture.Confirm();
            string lineage = first.LineageId!;
            string snapshot = fixture.Patch();
            _ = fixture.Confirm(lineage, snapshot);
            _ = fixture.Propose(lineage, snapshot);

            fixture.Rollback(snapshot);

            var inventory = fixture.Store.List();
            CheckLineage(inventory.Confirmed.Count == 1 && inventory.Confirmed[0].Id == first.Id &&
                inventory.Confirmed[0].Revision == 1 && inventory.Pending.Count == 0 && inventory.Warnings.Count == 0,
                "补丁回滚应清除绑定到同一快照的草稿和正式版，并重新签章恢复 ingest v1。");
            CheckLineage(fixture.ArchivedIds().Length == 0, "恢复的 v1 不能同时出现在历史和正式库中。");
            var replacement = fixture.Confirm(lineage, fixture.Patch());
            CheckLineage(replacement.Revision == 2 && replacement.SupersedesId == first.Id &&
                fixture.Store.ReadHistory(lineage).Single().Id == first.Id,
                "继续升级应链接已恢复的 v1 并得到 v2。");
            CheckLineage(fixture.Store.RollbackLineage(lineage).Id == first.Id && fixture.ArchivedIds().Length == 0,
                "重新升级后仍能从 v2 手工回退到 v1，且恢复版只有一份。");
        });

        test("TASK-054 回退后验证仍保留的补丁快照，撤销全部绑定后清空谱系", () =>
        {
            var fixture = new LineageFixture(work, "patch-fallback");
            string patchA = fixture.Patch();
            var first = fixture.Confirm(snapshot: patchA);
            string patchB = fixture.Patch();
            _ = fixture.Confirm(first.LineageId, patchB);

            fixture.Rollback(patchB);

            CheckLineage(fixture.Store.List().Confirmed.SingleOrDefault()?.Id == first.Id &&
                fixture.ArchivedIds().Length == 0, "项目保留 patch A 时应恢复绑定该快照的 v1。");
            _ = fixture.Confirm(first.LineageId, fixture.Patch());
            fixture.Rollback(patchA);

            CheckLineage(fixture.Store.List().Confirmed.Count == 0 && fixture.ArchivedIds().Length == 0,
                "一次撤销两个绑定快照后，应彻底移除谱系及其历史。");
        });

        test("TASK-054 级联撤销跨过同批撤销的已验签中间版并在日志恢复后幂等", () =>
        {
            var fixture = new LineageFixture(work, "resume");
            var first = fixture.Confirm();
            string patchA = fixture.Patch();
            _ = fixture.Confirm(first.LineageId, patchA);
            _ = fixture.Confirm(first.LineageId, fixture.Patch());
            using (new FileStream(fixture.HistoryPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try
                {
                    fixture.Rollback(patchA);
                    throw new InvalidOperationException("共享锁应阻止历史文件替换并留下可恢复日志。");
                }
                catch (UnauthorizedAccessException) { }
                CheckLineage(fixture.Store.List().Confirmed.SingleOrDefault()?.Id == first.Id,
                    "历史清理受阻时，应已跨过已撤销的 v2 并先恢复可用的 v1。");
            }

            var recovered = fixture.Rollback(patchA);
            CheckLineage(recovered.RolledBackSnapshots.Count == 2 && fixture.Store.List().Confirmed.Single().Id == first.Id &&
                fixture.ArchivedIds().Length == 0, "同一项目日志恢复后应清除归档副本并保持同一个正式版本。");
        });

        test("TASK-054 不使用损坏的归档中间版本跨级恢复", () =>
        {
            var fixture = new LineageFixture(work, "tampered-ancestor");
            var first = fixture.Confirm();
            var second = fixture.Confirm(first.LineageId, fixture.Patch());
            string lastSnapshot = fixture.Patch();
            _ = fixture.Confirm(first.LineageId, lastSnapshot);
            File.WriteAllLines(fixture.HistoryPath, File.ReadAllLines(fixture.HistoryPath).Select(line =>
            {
                var row = JsonNode.Parse(line)!.AsObject();
                if ((string?)row["id"] != second.Id) return line;
                row["algorithmNotes"] = "Tampered historical row.";
                return row.ToJsonString(DataJson.LineOptions);
            }).ToArray());

            fixture.Rollback(lastSnapshot);

            CheckLineage(fixture.Store.List().Confirmed.Count == 0 && fixture.Store.ReadHistory(first.LineageId).Count == 0 &&
                !fixture.ArchivedIds().Contains(first.Id, StringComparer.Ordinal),
                "归档中间版验签失败时必须停止回溯，并清理不可达的已验签首版。");
        });

        test("TASK-054 活跃版本的无效签章不允许激活可验签的历史版本", () =>
        {
            var fixture = new LineageFixture(work, "tampered-active");
            var first = fixture.Confirm();
            string snapshot = fixture.Patch();
            _ = fixture.Confirm(first.LineageId, snapshot);
            var row = JsonNode.Parse(File.ReadAllText(fixture.ActivePath))!.AsObject();
            row["algorithmNotes"] = "Tampered active row.";
            File.WriteAllLines(fixture.ActivePath, [row.ToJsonString(DataJson.LineOptions)]);

            fixture.Rollback(snapshot);

            CheckLineage(fixture.Store.List().Confirmed.Count == 0 && fixture.ArchivedIds().Length == 0,
                "不能依据验签失败的活跃行恢复历史版本。");
        });

        test("TASK-054 项目回滚保留未撤销但当前活跃行无法验签的其他谱系历史", () =>
        {
            var fixture = new LineageFixture(work, "unrelated-history");
            var otherFirst = fixture.Confirm();
            _ = fixture.Confirm(otherFirst.LineageId);
            string otherActive = File.ReadAllLines(fixture.ActivePath).Single();
            string snapshot = fixture.Patch();
            _ = fixture.Confirm(snapshot: snapshot);
            var row = JsonNode.Parse(otherActive)!.AsObject();
            row["algorithmNotes"] = "Tampered unrelated active row.";
            File.WriteAllLines(fixture.ActivePath, File.ReadAllLines(fixture.ActivePath).Select(line =>
                line == otherActive ? row.ToJsonString(DataJson.LineOptions) : line).ToArray());

            fixture.Rollback(snapshot);

            CheckLineage(fixture.Store.List().Warnings.Count == 1 && fixture.ArchivedIds().SequenceEqual(new[] { otherFirst.Id }),
                "回滚只处理能确定已失效的历史，其他谱系的签章问题应保持可修复。");
            File.WriteAllLines(fixture.ActivePath, [otherActive]);
            CheckLineage(fixture.Store.ReadHistory(otherFirst.LineageId).Single().Id == otherFirst.Id,
                "恢复无关谱系的原正式记录后应该仍可使用其历史。");
        });

        test("TASK-054 删除活跃谱系后重新确认清理旧版本及孤儿分支", () =>
        {
            var fixture = new LineageFixture(work, "orphan-history");
            var first = fixture.Confirm();
            string lineage = first.LineageId!;
            _ = fixture.Confirm(lineage);
            _ = fixture.Confirm(lineage);
            _ = fixture.Store.RollbackLineage(lineage);
            _ = fixture.Store.RollbackLineage(lineage);
            var replacement = fixture.Confirm(lineage);
            CheckLineage(replacement.Revision == 2 && replacement.SupersedesId == first.Id &&
                fixture.ArchivedIds().SequenceEqual(new[] { first.Id }),
                "手工回退后重升 v2 时，历史库必须清除不可达的旧 v2。");

            CheckLineage(fixture.Store.DeleteRecord(replacement.Id), "测试前提失败，无法删除活跃谱系。");
            var restarted = fixture.Confirm(lineage);
            CheckLineage(restarted.Revision == 1 && restarted.SupersedesId == null && restarted.Id != first.Id &&
                fixture.Store.ReadHistory(lineage).Count == 0 && fixture.ArchivedIds().Length == 0,
                "新首版必须清除孤儿历史，旧版不能占用重复版本号。");
        });

        test("TASK-054 跨项目回落验真保留快照且不等待被另一个线程持有的项目锁", () =>
        {
            var firstProject = new LineageFixture(work, "lock-first");
            var secondProject = new LineageFixture(work, "lock-second", firstProject.Portable);
            var first = firstProject.Confirm(snapshot: firstProject.Patch());
            string secondSnapshot = secondProject.Patch();
            _ = secondProject.Confirm(first.LineageId, secondSnapshot);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var foreignGuard = ProjectMutationGate.Enter(firstProject.Project, timeout.Token);

            _ = Task.Run(() => secondProject.Rollback(secondSnapshot, timeout.Token)).GetAwaiter().GetResult();

            CheckLineage(firstProject.Store.List().Confirmed.SingleOrDefault()?.Id == first.Id,
                "跨项目回落应验真并恢复仍然有效的前置补丁，且保持项目锁到引擎库锁的顺序。");
        });

        test("TASK-054 分次回滚两个项目时保留活跃版可达的 v1", () =>
        {
            var firstProject = new LineageFixture(work, "gap-active-first");
            var secondProject = new LineageFixture(work, "gap-active-second", firstProject.Portable);
            var first = firstProject.Confirm();
            string firstSnapshot = firstProject.Patch();
            var second = firstProject.Confirm(first.LineageId, firstSnapshot);
            string secondSnapshot = secondProject.Patch();
            var draft = secondProject.Propose(first.LineageId, secondSnapshot);
            var third = secondProject.Store.ConfirmProposal(draft, second.Id, CancellationToken.None);

            using (new FileStream(firstProject.HistoryPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try
                {
                    firstProject.Rollback(firstSnapshot);
                    throw new InvalidOperationException("锁定历史文件应使项目留下可恢复的回滚日志。");
                }
                catch (UnauthorizedAccessException) { }
            }
            firstProject.Rollback(firstSnapshot);

            var active = firstProject.Store.List().Confirmed.Single();
            CheckLineage(active.Id == third.Id && active.Revision == 3 && active.SupersedesId == second.Id &&
                firstProject.Store.ReadHistory(first.LineageId).SingleOrDefault()?.Id == first.Id &&
                firstProject.ArchivedIds().SequenceEqual(new[] { first.Id }),
                "中间 v2 被先撤销时，恢复事务应保留 v3 的原编号、确认关系和可回退的 v1。");
            CheckLineage(secondProject.Store.ConfirmProposal(draft, second.Id, CancellationToken.None).Id == third.Id,
                "跨级回退信息不应使已确认审阅提案的同 ID 重试失效。");

            secondProject.Rollback(secondSnapshot);

            CheckLineage(firstProject.Store.List().Confirmed.SingleOrDefault()?.Id == first.Id && firstProject.ArchivedIds().Length == 0,
                "B 后续撤销 v3 时应仍可恢复 v1。");
        });

        test("TASK-054 先撤销归档中间版后仍可从存活归档跨级手工回退", () =>
        {
            var firstProject = new LineageFixture(work, "gap-archive-first");
            var secondProject = new LineageFixture(work, "gap-archive-second", firstProject.Portable);
            var first = firstProject.Confirm();
            string firstSnapshot = firstProject.Patch();
            var second = firstProject.Confirm(first.LineageId, firstSnapshot);
            var third = secondProject.Confirm(first.LineageId);
            var fourth = secondProject.Confirm(first.LineageId, secondProject.Patch());
            string lineage = first.LineageId!;

            firstProject.Rollback(firstSnapshot);

            CheckLineage(firstProject.Store.ReadHistory(lineage).Select(record => record.Id).SequenceEqual(new[] { third.Id, first.Id }) &&
                !firstProject.ArchivedIds().Contains(second.Id, StringComparer.Ordinal),
                "存活的归档 v3 应保留通往 v1 的跨级历史，并清除已撤销的 v2 行。");
            var restored = firstProject.Store.RollbackLineage(lineage, fourth.Id, third.Id);
            CheckLineage(restored.Id == third.Id && restored.Revision == 3 && restored.SupersedesId == second.Id &&
                firstProject.Store.RollbackLineage(lineage, third.Id, first.Id).Id == first.Id && firstProject.ArchivedIds().Length == 0,
                "归档转正式后应保留现存回退关系，且仍以原确认编号展示 v3。");
        });

        test("TASK-054 跨项目回落拒绝存在于清单但收据已损坏的前置补丁", () =>
        {
            var firstProject = new LineageFixture(work, "receipt-first");
            var secondProject = new LineageFixture(work, "receipt-second", firstProject.Portable);
            var first = firstProject.Confirm();
            string foreignSnapshot = firstProject.Patch();
            _ = firstProject.Confirm(first.LineageId, foreignSnapshot);
            string secondSnapshot = secondProject.Patch();
            _ = secondProject.Confirm(first.LineageId, secondSnapshot);
            File.AppendAllText(Path.Combine(firstProject.Project, "诊断", "回滚快照", foreignSnapshot, "snapshot.json"), " ");

            secondProject.Rollback(secondSnapshot);

            CheckLineage(firstProject.Store.List().Confirmed.SingleOrDefault()?.Id == first.Id &&
                firstProject.ArchivedIds().Length == 0, "前置收据校验失败后应继续恢复更早的有效版。");
        });

        test("TASK-054 跨项目回落避开另一项目日志已选中但尚未撤销的快照", () =>
        {
            var firstProject = new LineageFixture(work, "journal-first");
            var secondProject = new LineageFixture(work, "journal-second", firstProject.Portable);
            var first = firstProject.Confirm();
            string foreignSnapshot = firstProject.Patch();
            _ = firstProject.Confirm(first.LineageId, foreignSnapshot);
            string snapshot = secondProject.Patch();
            _ = secondProject.Confirm(first.LineageId, snapshot);
            _ = firstProject.Propose(null, foreignSnapshot);

            using (new FileStream(firstProject.PendingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try
                {
                    firstProject.Rollback(foreignSnapshot);
                    throw new InvalidOperationException("锁定的待确认文件应让外部项目的回滚留在日志中。");
                }
                catch (UnauthorizedAccessException) { }
                var store = new CoExtractionPatchSnapshots(firstProject.Project);
                CheckLineage(store.HasPending() && CoExtractionPatchService.ReadNativeDocument(firstProject.Project)
                    .CoExtraction?.Patches.SingleOrDefault()?.SnapshotId == foreignSnapshot,
                    "测试前提失败，回滚应已记录日志并尚未更新外部项目清单。");
            }

            secondProject.Rollback(snapshot);

            CheckLineage(firstProject.Store.List().Confirmed.SingleOrDefault()?.Id == first.Id,
                "项目清单仍引用该快照时，另一项目的回滚日志也应使该快照失去回落资格。");
            firstProject.Rollback(foreignSnapshot);
            CheckLineage(firstProject.Store.List().Confirmed.Single().Id == first.Id && firstProject.Store.List().Pending.Count == 0,
                "继续另一项目的回滚后，活跃首版应保持稳定并清除作废草稿。");
        });
    }

    private sealed class LineageFixture
    {
        private readonly string work;
        private readonly string source;
        private int patchNumber;
        private static readonly byte[] Picture = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [16, 81, 34, 255] });
        internal string Portable { get; }
        internal string Project { get; }
        internal LocalEngineStore Store { get; }
        private string Library => Path.Combine(Portable, "Data", "engine-library");
        internal string HistoryPath => Path.Combine(Library, "history.jsonl");
        internal string ActivePath => Path.Combine(Library, "local-engines.jsonl");
        internal string PendingPath => Path.Combine(Library, "pending.jsonl");

        internal LineageFixture(string root, string name, string? portable = null)
        {
            work = Path.Combine(root, name);
            Portable = portable ?? Path.Combine(work, "portable");
            Project = Path.Combine(work, "project");
            Store = new LocalEngineStore(Portable);
            string game = Directory.CreateDirectory(Path.Combine(work, "game")).FullName;
            source = Path.Combine(game, "sample.bx54");
            File.WriteAllText(source, "BX54 synthetic lineage proof");
            string input = Directory.CreateDirectory(Path.Combine(work, "ingest")).FullName;
            File.WriteAllBytes(Path.Combine(input, "base.png"), Picture);
            new AgentCommands(Portable).Ingest(input, Project, sourceRoot: game);
        }

        internal LocalEngineRecord Propose(string? lineage, string? snapshot) => Store.Propose(new()
        {
            Name = "Task054 lineage fixture", EngineId = "task054-lineage", Extensions = [".bx54"],
            ExecutionKind = "ai-recipe", AlgorithmNotes = "Synthetic witness sample.", MagicHex = "42583534",
            BoundSnapshotId = snapshot, LineageId = lineage
        }, source, Project);

        internal LocalEngineRecord Confirm(string? lineage = null, string? snapshot = null) =>
            Store.ConfirmProposal(Propose(lineage, snapshot).Id);

        internal string Patch()
        {
            int number = ++patchNumber;
            string stage = Directory.CreateDirectory(Path.Combine(work, $"patch-{number}")).FullName;
            string file = $"patch-{number}.png";
            File.WriteAllBytes(Path.Combine(stage, file), PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [(byte)number, 55, 115, 255] }));
            DataJson.Save(Path.Combine(stage, "patch-manifest.json"), new { schemaVersion = 1, addAssets = new[] { new { path = file } } });
            return CoExtractionPatchService.Patch(Project, stage, Portable).SnapshotId;
        }

        internal CoExtractionPatchResult Rollback(string snapshot, CancellationToken token = default) =>
            CoExtractionPatchService.Rollback(Project, snapshot, Portable, token);

        internal string[] ArchivedIds() => !File.Exists(HistoryPath) ? [] : File.ReadLines(HistoryPath).Select(line =>
        {
            using var row = JsonDocument.Parse(line);
            return row.RootElement.GetProperty("id").GetString()!;
        }).ToArray();
    }

    private static void CheckLineage(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
