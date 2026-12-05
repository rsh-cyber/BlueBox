using System.IO;
using BlueBox.Core;

internal static class RpgArtemisUpgradeTests
{
    private sealed record Fixture(string Engine, string Archive, string Loose, int Lines, int Voices, Action<string> Create);
    private static readonly Fixture[] Cases =
    [
        new("rgss", "Game.rgssad", "Data/CommonEvents.rxdata", 2, 0, RpgMakerScenarioTests.CreateGame),
        new("catalog-archives", "game.pfs", "script/scene_001.ast", 3, 1, ArtemisScenarioTests.CreateGame),
    ];

    internal static void Run(string root, Action<string, Action> test)
    {
        foreach (var fixture in Cases)
        {
            test($"{fixture.Archive} 旧项目补收同作外置脚本，重复重整保留原件和证据", () =>
            {
                var (game, output) = LegacyProject(root, fixture, "升级");
                var project = ProjectRepository.Open(output);
                Require(ProjectTextService.NeedsVoiceUpgrade(project) && project.Lines.Count == 0,
                    "重开旧项目未触发原生脚本升级。");
                var originals = OriginalHashes(project);
                string sourceHash = SafeFiles.HashFile(Path.Combine(game, fixture.Archive));
                var report = ProjectTextService.Run(project);
                Require(report.Errors.Count == 0 && project.Lines.Count == fixture.Lines &&
                    report.VoiceBindings == fixture.Voices && !ProjectTextService.NeedsVoiceUpgrade(project),
                    string.Join(" / ", report.Errors.Concat(report.Pending)));
                var loose = project.Assets.Single(asset => asset.Id == fixture.Loose);
                Require(loose.IsLooseScenario && SafeFiles.HashFile(loose.RawPath) ==
                    SafeFiles.HashFile(Path.Combine(game, fixture.Loose)), "旧项目未按字节补收外置脚本。");
                Require(ProjectOrganizer.Run(project).Issues.Count == 0, "升级后的整理失败。");

                var expected = OriginalHashes(project);
                string dialogue = project.Document.DialogueHash;
                string organization = SafeFiles.HashFile(Path.Combine(output, ProjectOrganizer.Folder, "资源清单.jsonl"));
                var reopened = ProjectRepository.Open(output);
                var repeated = ProjectTextService.Run(reopened);
                Require(repeated.Errors.Count == 0 && ProjectOrganizer.Run(reopened).Issues.Count == 0 &&
                    reopened.Document.DialogueHash == dialogue && expected.SequenceEqual(OriginalHashes(reopened)) &&
                    originals.All(row => expected.Contains(row)) &&
                    organization == SafeFiles.HashFile(Path.Combine(output, ProjectOrganizer.Folder, "资源清单.jsonl")) &&
                    sourceHash == SafeFiles.HashFile(Path.Combine(game, fixture.Archive)),
                    "重开后整理结果、已提取原件或游戏封包发生变化。");
            });

            test($"{fixture.Archive} 旧项目在原封包漂移后拒绝补收外置脚本", () =>
            {
                var (game, output) = LegacyProject(root, fixture, "来源漂移");
                string archive = Path.Combine(game, fixture.Archive);
                var raw = File.ReadAllBytes(archive);
                raw[^1] ^= 1;
                File.WriteAllBytes(archive, raw);
                var project = ProjectRepository.Open(output);
                var originals = OriginalHashes(project);
                var report = ProjectTextService.Run(project);
                Require(report.Errors.Any(reason => reason.Contains("输入文件已变化", StringComparison.Ordinal)) &&
                    !project.Assets.Any(asset => asset.Id == fixture.Loose) &&
                    !File.Exists(Path.Combine(output, "散装剧本", fixture.Loose)) &&
                    ProjectTextService.NeedsVoiceUpgrade(project) && originals.SequenceEqual(OriginalHashes(project)),
                    "源封包已改，但迁移导入了新脚本、清除了待升级状态或更改了导出原件。");
            });
        }

        test("Artemis 旧有台词遇到新的同路径脚本冲突时保留台词索引", () =>
        {
            string home = Path.Combine(root, "Artemis 升级脚本冲突");
            string game = Path.Combine(home, "游戏");
            string output = Path.Combine(home, "导出");
            ArtemisScenarioTests.CreateGame(game);
            var candidate = new GameScanner().Scan(game).Candidates.First(row => row.CanExtract);
            var project = new ExtractionService().Extract(candidate, output);
            Require(ProjectTextService.Run(project).DisplayFragments == 3, "初始 Artemis 文案未完整建立。");
            string canonical = Path.Combine(output, "文本", "台词与原语音.jsonl");
            string hash = SafeFiles.HashFile(canonical);

            string conflict = Path.Combine(game, "script", "scene_000.ast");
            File.WriteAllText(conflict, """ast={block_00000={{"text"},text={ja={{"未確認。"}}}}}""");
            project.Assets.Add(StaticScenarioFiles.CopyLooseScript(project, StaticScenarioFiles.Artemis, conflict, default));
            ProjectRepository.WriteAssetIndex(project);
            project.Document.NativeScenarioRevision = 0;
            DataJson.Save(project.ProjectFile, project.Document);

            var reopened = ProjectRepository.Open(output);
            var report = ProjectTextService.Run(reopened);
            Require(report.Errors.Any(error => error.Contains("已保留先前", StringComparison.Ordinal)) &&
                ProjectTextService.NeedsVoiceUpgrade(reopened) && reopened.Lines.Count == 3 &&
                SafeFiles.HashFile(canonical) == hash, "重名脚本清除了旧台词或被当成成功升级。");
        });

        test("RPG Maker 旧项目原目录临时离线时保留可重试的脚本升级状态", () =>
        {
            var fixture = Cases[0];
            var (game, output) = LegacyProject(root, fixture, "原目录离线");
            string previousSource = game + "（暂离线）";
            ProjectOrganizer.CheckPath(root, game);
            ProjectOrganizer.CheckPath(root, previousSource);
            Directory.Move(game, previousSource);
            try
            {
                var project = ProjectRepository.Open(output);
                var report = ProjectTextService.Run(project);
                Require(report.Errors.Count == 0 && report.Pending.Any(note => note.Contains("原目录当前不可读", StringComparison.Ordinal)) &&
                    ProjectTextService.NeedsVoiceUpgrade(project) && !project.Document.StaticScenarioLooseCollected,
                    "源目录离线时提前标记迁移完成。");
            }
            finally
            {
                Directory.Move(previousSource, game);
            }

            var reopened = ProjectRepository.Open(output);
            var retry = ProjectTextService.Run(reopened);
            Require(retry.Errors.Count == 0 && reopened.Lines.Count == fixture.Lines &&
                reopened.Document.StaticScenarioLooseCollected && !ProjectTextService.NeedsVoiceUpgrade(reopened),
                "源目录恢复后未补收外置脚本。");
        });
    }

    internal static int CreateFixtures(string root)
    {
        RpgMakerScenarioTests.CreateGame(Path.Combine(root, "rgss"));
        RpgMakerScenarioTests.CreateJsonGame(Path.Combine(root, "rgss-json"));
        ArtemisScenarioTests.CreateGame(Path.Combine(root, "artemis"));
        return 0;
    }

    private static (string Game, string Output) LegacyProject(string root, Fixture fixture, string mode)
    {
        string home = Path.Combine(root, fixture.Archive + " 旧项目 " + mode);
        string game = Path.Combine(home, "游戏");
        string output = Path.Combine(home, "提取结果");
        fixture.Create(game);
        var candidate = new GameScanner().Scan(game).Candidates.Single(row => row.EngineId == fixture.Engine &&
            ScanInventory.Same(row.Root, game) && row.CanExtract);
        candidate.LooseScenarios.Clear();
        var project = new ExtractionService().Extract(candidate, output);
        project.Document.StaticScenarioLooseCollected = false;
        DataJson.Save(project.ProjectFile, project.Document);
        Require(ProjectOrganizer.Run(project).Issues.Count == 0, "旧项目初始整理失败。");
        return (game, output);
    }

    private static KeyValuePair<string, string>[] OriginalHashes(ProjectSession project) =>
        project.Assets.OrderBy(asset => asset.Id, StringComparer.Ordinal)
            .Select(asset => KeyValuePair.Create(asset.Id, SafeFiles.HashFile(asset.RawPath))).ToArray();

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
