using System.IO;
using BlueBox.Core;

internal static class StaticScenarioUpgradeTests
{
    private static readonly (string Engine, Action<string> Create)[] Cases =
    [
        ("renpy", RenpyScenarioTests.CreateGame),
        ("nscripter", NscripterScenarioTests.CreateGame),
        ("yuris", YurisScenarioTests.CreateGame),
    ];

    internal static void Run(string root, Action<string, Action> test)
    {
        foreach (var (engine, create) in Cases)
        {
            test($"静态整理 {engine} 旧索引补收脚本并在重复重开时保持原件与分类", () =>
            {
                string source = Path.Combine(root, "TASK-012 游戏目录", engine);
                create(source);
                GameCandidate candidate = Candidate(source, engine);
                var missing = candidate.LooseScenarios.Select(path =>
                    Path.GetRelativePath(candidate.Root, path).Replace('\\', '/')).ToArray();
                candidate.LooseScenarios.Clear();
                var old = new ExtractionService().Extract(candidate, Path.Combine(root, "TASK-012 旧项目", engine));
                old.Document.StaticScenarioLooseCollected = false;
                ProjectOrganizer.Run(old);
                var original = old.Assets.ToDictionary(asset => asset.Id, asset => asset.Sha256);

                var reopened = ProjectRepository.Open(old.Root);
                Require(ProjectTextService.NeedsVoiceUpgrade(reopened), "旧项目没有进入静态文本升级。");
                var report = ProjectTextService.Run(reopened);
                Require(report.Errors.Count == 0 && reopened.Lines.Count > 0 &&
                    !ProjectTextService.NeedsVoiceUpgrade(reopened), "升级未读取静态文案或修订未落盘。");
                Require(missing.All(id => reopened.Assets.Any(asset => asset.Id == id && asset.IsLooseScenario)) &&
                    reopened.Assets.Where(asset => original.ContainsKey(asset.Id)).All(asset =>
                        SafeFiles.HashFile(asset.RawPath) == original[asset.Id]), "旧载荷或补收脚本发生变化。");
                Require(ProjectOrganizer.Run(reopened).Issues.Count == 0, "升级后的整理报告出现错误。");
                string manifest = Path.Combine(reopened.Root, ProjectOrganizer.Folder, "资源清单.jsonl");
                string hash = SafeFiles.HashFile(manifest);
                string dialogue = reopened.Document.DialogueHash;
                int linked = reopened.Lines.Count(line => line.VoicePaths.Count > 0);
                var second = ProjectRepository.Open(reopened.Root);
                ProjectTextService.Run(second);
                Require(ProjectOrganizer.Run(second).Issues.Count == 0 && SafeFiles.HashFile(manifest) == hash &&
                    second.Document.DialogueHash == dialogue && second.Lines.Count(line => line.VoicePaths.Count > 0) == linked,
                    "重开后，静态证据、台词或音轨发生漂移。");
            });
        }

        test("静态整理重开时撤销原脚本指纹漂移的音轨与分类证据", () =>
        {
            string folder = Path.Combine(root, "TASK-012 来源漂移");
            RenpyScenarioTests.CreateGame(folder);
            var project = new ExtractionService().Extract(Candidate(folder, "renpy"), Path.Combine(root, "TASK-012 漂移结果"));
            var parsed = ProjectTextService.Run(project);
            Require(parsed.Errors.Count == 0, "用于漂移核对的基线解析失败。");
            ResourceGroups.Apply(project);
            var line = project.Lines.Single(row => row.VoicePaths.Count > 0);
            var track = project.Assets.Single(asset => asset.RawPath == line.VoicePaths[0]);
            var source = project.Assets.Single(asset => asset.Id == line.SourceScript);
            Require(track.BrowseCategory == "语音" && track.CategoryEvidence.Length > 0, "基线缺少可验证音轨。");
            string original = project.Document.DialogueHash;
            File.AppendAllText(source.RawPath, "# archived program edited after extraction\n");
            var reopened = ProjectRepository.Open(project.Root);
            Require(reopened.Lines.All(row => row.VoicePaths.Count == 0), "重开时仍允许播放失去原脚本指纹的音轨。");
            ResourceGroups.Apply(reopened);
            Require(reopened.Assets.Single(asset => asset.Id == track.Id).CategoryEvidence.Length == 0 &&
                ProjectTextService.Run(reopened).Errors.Count > 0 && reopened.Document.DialogueHash == original,
                "原件漂移仍信任旧用途，或重算覆盖了既有台词。");
        });

        test("静态图像分类要求 PNG 实际包含可解码的像素行", () =>
        {
            string source = Path.Combine(root, "TASK-012 空像素图片");
            RenpyScenarioTests.CreateGame(source);
            string game = Path.Combine(source, "game");
            File.WriteAllBytes(Path.Combine(game, "empty-pixels.png"), Convert.FromHexString(
                "89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c4890000000849444154789c030000000001480689d20000000049454e44ae426082"));
            File.WriteAllText(Path.Combine(game, "empty-pixels.rpy"),
                "image empty_pixels = \"empty-pixels.png\"\nlabel empty_demo:\n    scene empty_pixels\n    return\n");
            var project = new ExtractionService().Extract(Candidate(source, "renpy"), Path.Combine(root, "TASK-012 空像素结果"));
            ProjectTextService.Run(project);
            ResourceGroups.Apply(project);
            var picture = project.Assets.Single(asset => Path.GetFileName(asset.Name) == "empty-pixels.png");
            Require(project.Document.ScriptResourceUses?.Any(use => use.AssetId == picture.Id) != true &&
                picture.BrowseCategory != "背景", "有正确 PNG 块 CRC 的空像素文件取得了背景证据。");
        });
    }

    private static GameCandidate Candidate(string source, string engine) => new GameScanner().Scan(source).Candidates
        .Single(candidate => candidate.EngineId == engine && candidate.CanExtract);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
