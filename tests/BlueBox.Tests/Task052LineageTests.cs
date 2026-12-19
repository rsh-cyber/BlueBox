using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using BlueBox.Core;

internal static class Task052LineageTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task052-lineage");
        test("TASK-052 并发提案分配互不重复的谱系编号", () =>
        {
            string portable = Path.Combine(work, "parallel-portable");
            var first = new Fixture(work, "parallel-source-a", portable);
            var second = new Fixture(work, "parallel-source-b", portable);
            Parallel.Invoke(() => ProposeRepeatedly(first), () => ProposeRepeatedly(second));
            string[] ids = first.Store.List().Pending.Select(Lineage).ToArray();
            Check(ids.Length == 12 && ids.Distinct(StringComparer.Ordinal).Count() == 12 &&
                ids.All(id => Regex.IsMatch(id, @"^LE-[0-9]{8}-[0-9A-F]{6}$")),
                "并发提案必须获得互不重复的正式格式谱系编号。");

            static void ProposeRepeatedly(Fixture fixture)
            {
                for (int i = 0; i < 6; i++) fixture.Propose();
            }
        });

        test("TASK-052 同谱系仅在验真成功后替换待确认草稿", () =>
        {
            var fixture = new Fixture(work, "drafts");
            byte[] original = File.ReadAllBytes(Path.Combine(fixture.Project, "bluebox.project.json"));
            var first = fixture.Propose();
            string lineage = Lineage(first);
            Throws<InvalidDataException>(() => fixture.Propose("LE-invalid"));
            Throws<InvalidDataException>(() => fixture.Propose(lineage, magicHex: "BADBAD"));
            AssertPending(first.Id);
            Throws<OperationCanceledException>(() => fixture.Propose(lineage, token: new CancellationToken(canceled: true)));
            AssertPending(first.Id);

            var revised = fixture.Propose(lineage);
            Check(revised.Id != first.Id && revised.SupersedesId == first.Id &&
                revised.ConfirmedUtc == null && revised.ConfirmSeal == null,
                "草稿必须生成新 ID，注明替代关系且保持未确认。");
            AssertPending(revised.Id);
            Throws<ArgumentException>(() => fixture.Store.ConfirmProposal(first.Id));
            Check(original.SequenceEqual(File.ReadAllBytes(Path.Combine(fixture.Project, "bluebox.project.json"))),
                "提案改写了只读项目清单。");
            Check(fixture.Store.WithdrawProposal(revised.Id) && !fixture.Store.WithdrawProposal(revised.Id) &&
                fixture.Store.List().Pending.Count == 0,
                "撤回仅应移除尚未确认的目标提案。");

            void AssertPending(string expectedId) =>
                Check(fixture.Store.List().Pending.Single().Id == expectedId && !File.Exists(fixture.ActivePath) &&
                    !File.Exists(Path.Combine(fixture.Library, ".seal.key")), "草稿状态或签章文件不符合预期。");
        });

        test("TASK-052 用户确认期间的同谱系修订不能替换已审阅的提案", () =>
        {
            var fixture = new Fixture(work, "review-race");
            var reviewed = fixture.Propose();
            LocalEngineRecord? revised = null;
            var error = ConfirmWhileProjectLocked(fixture, reviewed, () => revised = fixture.Propose(Lineage(reviewed)));
            Check(error is InvalidDataException && fixture.Store.List().Pending.Single().Id == revised?.Id &&
                fixture.Store.List().Confirmed.Count == 0, "确认期间修订必须使旧 ID 和证据审阅失效。");
        });

        test("TASK-052 确认重试核对同 ID 的正式内容与审阅草稿", () =>
        {
            var fixture = new Fixture(work, "review-committed-race");
            var reviewed = fixture.Propose();
            LocalEngineRecord? changed = null;
            var error = ConfirmWhileProjectLocked(fixture, reviewed, () =>
            {
                RewriteRow(fixture.PendingPath, reviewed.Id, row => row["algorithmNotes"] = "Updated synthetic fixture.");
                Throws<InvalidDataException>(() => fixture.Store.ConfirmProposal(reviewed));
                changed = fixture.Store.List().Pending.Single();
                _ = fixture.Store.ConfirmProposal(changed.Id);
            });
            Check(error is InvalidDataException && fixture.Store.List().Confirmed.Single().AlgorithmNotes == changed?.AlgorithmNotes,
                "正在确认的审阅版不能把同 ID 的不同内容视为已确认。");
            Throws<InvalidDataException>(() => fixture.Store.ConfirmProposal(reviewed));
            Check(changed != null && fixture.Store.ConfirmProposal(changed).Id == reviewed.Id,
                "相同内容已经确认时应返回已写入的记录。");
        });

        test("TASK-052 待确认池清理失败以告警返回已生效记录", () =>
        {
            var fixture = new Fixture(work, "committed-cleanup");
            var reviewed = fixture.Propose();
            var warnings = new List<string>();
            using (new FileStream(fixture.PendingPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var committed = fixture.Store.ConfirmProposal(reviewed, CancellationToken.None, warnings.Add);
                Check(committed.Id == reviewed.Id && warnings.Count == 1 && fixture.Store.List().Pending.Count == 0 &&
                    File.ReadAllText(fixture.PendingPath).Contains(reviewed.Id, StringComparison.Ordinal),
                    "正式记录应生效，界面应收到收尾告警，待确认影子应隐藏。");
                var repeated = fixture.Store.ConfirmProposal(reviewed, CancellationToken.None, warnings.Add);
                Check(repeated.Id == committed.Id && warnings.Count == 2, "同一版本已生效时重试应保留确认结果。");
            }
            _ = fixture.Store.ConfirmProposal(reviewed, CancellationToken.None, warnings.Add);
            Check(warnings.Count == 2 && string.IsNullOrEmpty(File.ReadAllText(fixture.PendingPath)),
                "文件释放后确认重试应清除待确认影子。");
        });

        test("TASK-052 正式谱系升级积累去重样本并可单步回退", () =>
        {
            var fixture = new Fixture(work, "upgrade");
            var first = fixture.Confirm();
            string lineage = Lineage(first);
            var second = fixture.Confirm(lineage, sample: 1);
            Check(first.Revision == 1 && second.Revision == 2 && second.SupersedesId == first.Id &&
                fixture.Store.List().Confirmed.Single().Id == second.Id &&
                fixture.Store.ReadHistory(lineage).Single().Id == first.Id &&
                SampleDigests(second).SequenceEqual(new[] { first.SourcePackageSha256, second.SourcePackageSha256 }),
                "确认升级必须覆盖活跃版本、留存前序版本并保留两份样本证明。");
            Throws<InvalidDataException>(() => fixture.Store.RollbackLineage(lineage, first.Id, first.Id));
            var restored = fixture.Store.RollbackLineage(lineage, second.Id, first.Id);
            Check(restored.Revision == 1 && restored.Id == first.Id &&
                fixture.Store.List().Confirmed.Single().Id == first.Id && fixture.Store.ReadHistory(lineage).Count == 0,
                "回退后应只启用第一版，历史中不应继续出现当前版本。");

            var digests = new List<string> { first.SourcePackageSha256 };
            LocalEngineRecord last = restored;
            for (int i = 1; i <= 16; i++)
            {
                last = fixture.Confirm(lineage, sample: i);
                digests.Add(last.SourcePackageSha256);
            }
            last = fixture.Confirm(lineage, sample: 1);
            Check(last.Revision == 18 && SampleDigests(last).SequenceEqual(digests.Skip(2).Append(digests[1])),
                "样本证据应按 SHA-256 去重并保持最近 16 份。");
        });

        test("TASK-052 正式文件写入失败可以重试而不会损坏前一版本或重复归档", () =>
        {
            var fixture = new Fixture(work, "interrupted-upgrade");
            var other = fixture.Confirm(sample: 2);
            string otherLineage = Lineage(other);
            fixture.Confirm(otherLineage, sample: 3);
            File.AppendAllLines(fixture.HistoryPath, Enumerable.Repeat("{}", 4095));

            var first = fixture.Confirm();
            string lineage = Lineage(first);
            var draft = fixture.Propose(lineage, sample: 1);
            using (new FileStream(fixture.ActivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Throws<UnauthorizedAccessException>(() => fixture.Store.ConfirmProposal(draft.Id));
                var inventory = fixture.Store.List();
                Check(inventory.Confirmed.Single(record => record.LineageId == lineage).Id == first.Id &&
                    inventory.Pending.Single().Id == draft.Id && fixture.Store.ReadHistory(lineage).Count == 0,
                    "正式写入失败后原版本应继续有效。");
                Check(fixture.Store.ReadHistory(otherLineage).SingleOrDefault()?.Id == other.Id,
                    "正式写入失败不得淘汰另一谱系尚可回退的历史。");
            }
            var confirmed = fixture.Store.ConfirmProposal(draft.Id);
            Check(confirmed.Revision == 2 && fixture.Store.ReadHistory(lineage).Single().Id == first.Id &&
                fixture.Store.ReadHistory(otherLineage).Count == 0 && File.ReadAllLines(fixture.HistoryPath).Length == 4096,
                "重试成功后应仅归档一次先前版本，并按容量淘汰最早的记录。");
        });

        test("TASK-052 被改写与无签章记录逐条失效，撤回保护正式库", () =>
        {
            var fixture = new Fixture(work, "tampering");
            var clean = fixture.Confirm();
            var edited = fixture.Confirm(sample: 1);
            var legacy = fixture.Confirm(sample: 2);
            Check(fixture.Store.List().Confirmed.Count == 3 &&
                clean.ConfirmSeal is { } seal &&
                Regex.IsMatch(seal, @"^dpapi-hmac-sha256:[0-9a-fA-F]{64}$") &&
                File.Exists(Path.Combine(fixture.Library, ".seal.key")),
                "通过人工确认的正式记录必须有有效签章与密钥文件。");
            Throws<ArgumentException>(() => fixture.Store.WithdrawProposal(edited.Id));
            RewriteRow(fixture.ActivePath, clean.Id, row =>
            {
                var node = row["summary"];
                row.Remove("summary");
                row["summary"] = node;
            });
            RewriteRow(fixture.ActivePath, edited.Id, row => row["summary"] = "fixture mutation");
            RewriteRow(fixture.ActivePath, legacy.Id, row => row.Remove("confirmSeal"));
            var inventory = fixture.Store.List();
            Check(inventory.Confirmed.Single().Id == clean.Id &&
                inventory.Warnings.Count == 2 &&
                fixture.Store.List().Pending.Count == 0, "一条失效记录不得影响旁边的有效记录或静默生效。");
            var messages = new List<string>();
            var confirmed = fixture.Store.ReadConfirmed(CancellationToken.None, messages.Add);
            Check(confirmed.Single().Id == clean.Id && messages.Count == 2, "扫描读接口必须报告失效正式记录。");
            byte[] active = File.ReadAllBytes(fixture.ActivePath);
            Throws<ArgumentException>(() => fixture.Store.WithdrawProposal(edited.Id));
            Throws<ArgumentException>(() => fixture.Store.WithdrawProposal(legacy.Id));
            Check(active.SequenceEqual(File.ReadAllBytes(fixture.ActivePath)), "撤回改写了正式库。");
        });

        test("TASK-052 归档签章与正式签章分开校验", () =>
        {
            var fixture = new Fixture(work, "history-seals");
            var first = fixture.Confirm();
            string lineage = Lineage(first);
            var second = fixture.Confirm(lineage, sample: 1);
            string archived = File.ReadAllText(fixture.HistoryPath);
            RewriteRow(fixture.HistoryPath, first.Id, row => row.Remove("magicOffset"));
            Throws<ArgumentException>(() => fixture.Store.RollbackLineage(lineage));
            Check(fixture.Store.List().Confirmed.Single().Id == second.Id, "有改动的历史记录不得覆盖正式版本。");

            // Copy an unchanged archived row into the isolated active file to verify its separate seal domain.
            File.AppendAllText(fixture.ActivePath, archived);
            var inventory = fixture.Store.List();
            Check(inventory.Confirmed.Single().Id == second.Id && inventory.Warnings.Count == 1,
                "历史库的签章不得直接激活历史记录。");
        });

        test("TASK-052 正式库缺少原签章密钥时不会生成替代密钥", () =>
        {
            var fixture = new Fixture(work, "missing-key");
            var first = fixture.Confirm();
            string lineage = Lineage(first);
            string path = Path.Combine(fixture.Library, ".seal.key");
            string held = Path.Combine(fixture.Library, "key-fixture-backup");
            File.Move(path, held);
            try
            {
                var draft = fixture.Propose(lineage, sample: 1);
                Throws<InvalidDataException>(() => fixture.Store.ConfirmProposal(draft.Id));
                var inventory = fixture.Store.List();
                Check(!File.Exists(path) && inventory.Pending.Single().Id == draft.Id &&
                    inventory.Confirmed.Count == 0 && inventory.Warnings.Count == 1,
                    "缺钥不能清除旧签章或激活新版本。");
            }
            finally { File.Move(held, path, overwrite: true); }
            Check(fixture.Store.List().Confirmed.Single().Id == first.Id, "恢复原密钥后原版应继续可校验。");
        });

        test("TASK-052 项目回退使已归档的补丁谱系版本无法恢复", () =>
        {
            var fixture = new Fixture(work, "revocation");
            string snapshot = fixture.Patch();
            var first = fixture.Confirm(snapshot: snapshot);
            string lineage = Lineage(first);
            var current = fixture.Confirm(lineage, sample: 1);
            Check(fixture.Store.ReadHistory(lineage).Single().Id == first.Id, "测试前提失败，补丁版本未归档。");
            string archive = File.ReadAllText(fixture.HistoryPath);
            fixture.Commands.Rollback(fixture.Project, snapshot);
            Check(fixture.Store.ReadHistory(lineage).Count == 0 && fixture.Store.List().Confirmed.Single().Id == current.Id,
                "项目回退必须撤销已归档的补丁证据，保留绑定有效证据的版本。");
            Throws<ArgumentException>(() => fixture.Store.RollbackLineage(lineage));
            File.WriteAllText(fixture.HistoryPath, archive);
            Throws<InvalidDataException>(() => fixture.Store.RollbackLineage(lineage));
            Check(fixture.Store.List().Confirmed.Single().Id == current.Id, "已撤销补丁的归档副本不能通过历史回退激活。");
        });

        test("TASK-052 旧待确认记录经重新验真后可获取谱系和签章", () =>
        {
            var fixture = new Fixture(work, "legacy-pending");
            var draft = fixture.Propose();
            RewriteRow(Path.Combine(fixture.Library, "pending.jsonl"), draft.Id, row =>
            {
                foreach (string key in new[] { "lineageId", "magicAnchor", "revision", "supersedesId", "verifiedSamples", "confirmSeal" })
                    row.Remove(key);
            });
            var confirmed = fixture.Store.ConfirmProposal(draft.Id);
            Check(Regex.IsMatch(Lineage(confirmed), @"^LE-[0-9]{8}-[0-9A-F]{6}$") && confirmed.Revision == 1 &&
                fixture.Store.List().Confirmed.Single().Id == draft.Id, "旧草稿应在人工确认时获得首版记录。");
        });
    }

    private sealed class Fixture
    {
        private readonly string work;
        private readonly string game;
        private static readonly byte[] Picture = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [16, 81, 34, 255] });
        internal AgentCommands Commands { get; }
        internal LocalEngineStore Store { get; }
        internal string Library { get; }
        internal string ActivePath => Path.Combine(Library, "local-engines.jsonl");
        internal string PendingPath => Path.Combine(Library, "pending.jsonl");
        internal string HistoryPath => Path.Combine(Library, "history.jsonl");
        internal string Project { get; }

        internal Fixture(string root, string name, string? portable = null)
        {
            work = Path.Combine(root, name);
            portable ??= Path.Combine(work, "portable");
            Library = Path.Combine(portable, "Data", "engine-library");
            Store = new LocalEngineStore(portable);
            Commands = new AgentCommands(portable);
            game = Directory.CreateDirectory(Path.Combine(work, "game")).FullName;
            string stage = Directory.CreateDirectory(Path.Combine(work, "stage")).FullName;
            File.WriteAllBytes(Path.Combine(stage, "base.png"), Picture);
            Project = Path.Combine(work, "project");
            Commands.Ingest(stage, Project, sourceRoot: game);
        }

        internal LocalEngineRecord Propose(string? lineage = null, int sample = 0, string? snapshot = null,
            string magicHex = "42583532", CancellationToken token = default)
        {
            string source = Path.Combine(game, $"sample-{sample}.bx52");
            if (!File.Exists(source)) File.WriteAllText(source, $"BX52 synthetic sample {sample}");
            return Store.Propose(new()
            {
                Name = "Task052 lineage fixture", EngineId = "task052-lineage", Extensions = [".bx52"],
                ExecutionKind = "ai-recipe", AlgorithmNotes = "Synthetic witness sample.", MagicHex = magicHex,
                BoundSnapshotId = snapshot, LineageId = lineage
            }, source, Project, token);
        }

        internal LocalEngineRecord Confirm(string? lineage = null, int sample = 0, string? snapshot = null) =>
            Store.ConfirmProposal(Propose(lineage, sample, snapshot).Id);

        internal string Patch()
        {
            string stage = Directory.CreateDirectory(Path.Combine(work, "patch-stage")).FullName;
            File.WriteAllBytes(Path.Combine(stage, "patch.png"), PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [5, 55, 115, 255] }));
            DataJson.Save(Path.Combine(stage, "patch-manifest.json"), new { schemaVersion = 1, addAssets = new[] { new { path = "patch.png" } } });
            return JsonSerializer.SerializeToElement(Commands.Patch(Project, stage).Data, DataJson.LineOptions)
                .GetProperty("snapshotId").GetString()!;
        }
    }

    private static string Lineage(LocalEngineRecord record) =>
        record.LineageId ?? throw new InvalidDataException("记录没有谱系编号。");

    private static IEnumerable<string> SampleDigests(LocalEngineRecord record) =>
        (record.VerifiedSamples ?? []).Select(sample => sample.SourcePackageSha256);

    private static Exception? ConfirmWhileProjectLocked(Fixture fixture, LocalEngineRecord reviewed, Action meanwhile)
    {
        Exception? error = null;
        var confirmation = new Thread(() =>
        {
            try { fixture.Store.ConfirmProposal(reviewed); }
            catch (Exception caught) { error = caught; }
        }) { IsBackground = true };
        bool started = false;
        try
        {
            using var guard = ProjectMutationGate.Enter(fixture.Project, CancellationToken.None);
            confirmation.Start();
            started = true;
            Check(SpinWait.SpinUntil(() => (confirmation.ThreadState & ThreadState.WaitSleepJoin) != 0,
                TimeSpan.FromSeconds(5)), "确认未在项目锁处暂停。");
            meanwhile();
        }
        finally
        {
            if (started) Check(confirmation.Join(TimeSpan.FromSeconds(10)), "确认线程未正常结束。");
        }
        return error;
    }

    private static void RewriteRow(string path, string id, Action<JsonObject> change)
    {
        string[] lines = File.ReadAllLines(path);
        for (int i = 0; i < lines.Length; i++)
        {
            var row = JsonNode.Parse(lines[i])!.AsObject();
            if ((string?)row["id"] != id) continue;
            change(row);
            lines[i] = row.ToJsonString(DataJson.LineOptions);
        }
        File.WriteAllLines(path, lines);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private static void Throws<T>(Action run) where T : Exception
    {
        try { run(); }
        catch (T) { return; }
        throw new InvalidDataException("Expected " + typeof(T).Name);
    }
}
