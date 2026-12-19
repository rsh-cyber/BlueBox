using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueBox.Core;

internal static class Task052LocalEngineV2Tests
{
    private const string Original = "窓の外で雨が降っている。";
    private static readonly byte[] Picture = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [73, 47, 18, 255] });

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-052 external dialogue reports each verification failure and accepts a proven line", () =>
        {
            var fixture = new IntakeFixture(root, "dialogue-diagnostics");
            File.WriteAllText(Path.Combine(fixture.Stage, "story.txt"), "opening\r\n" + Original + "\r\nending");
            byte[] binaryScript = new byte[28];
            "YSTB"u8.CopyTo(binaryScript);
            File.WriteAllBytes(Path.Combine(fixture.Stage, "scenario.ybn"), binaryScript);
            DataJson.Save(Path.Combine(fixture.Stage, "ingest-manifest.json"), new
            {
                schemaVersion = 1,
                dialogue = new[]
                {
                    Claim("story.txt", 0, Original, "narration"),
                    Claim("story.txt", 1, " ", "narration"),
                    Claim("story.txt", 1, "opening", "custom"),
                    Claim("missing.txt", 1, Original, "narration"),
                    Claim("picture.png", 1, Original, "narration"),
                    Claim("scenario.ybn", 1, Original, "narration"),
                    Claim("story.txt", 4, Original, "narration"),
                    Claim("story.txt", 2, "捏造された台詞", "narration"),
                    Claim("story.txt", 2, Original, "narration")
                }
            });

            var result = fixture.Commands.Ingest(fixture.Stage, fixture.Output, sourceRoot: fixture.Game);
            var warnings = result.Warnings ?? [];
            foreach (string expected in new[]
            {
                "行号必须大于 0", "台词原文不能为空", "台词类型 'custom' 不受支持", "未找到已登记的源脚本 'missing.txt'",
                "目标资产 'picture.png' 不是已通过校验的可读脚本资产", "源脚本不可读或未通过受支持文本",
                "行号超出脚本总行数（1–3 行）", "该行文本不包含所提交的原文（可核验范围 1–3 行）"
            })
                Require(warnings.Any(warning => warning.Contains(expected, StringComparison.Ordinal)),
                    $"Expected diagnostic '{expected}'. Actual: {string.Join(" | ", warnings)}");
            var project = ProjectRepository.Open(fixture.Output);
            var line = project.Lines.Single();
            Require(result.ExitCode == 2 && line.Original == Original && line.SourceLine == 2 && line.Kind == "narration" &&
                line.ExternalSource is { } receipt &&
                project.Assets.Any(asset => asset.Kind == "script" && asset.Id == receipt.AssetId && asset.Sha256 == receipt.Sha256),
                "Evidence validation retained a rejected claim or lost the real source line.");
        });

        test("TASK-052 ingest warns only when the original game root is missing and keeps successful ingest usable", () =>
        {
            foreach (string mode in new[] { "omitted", "blank", "explicit", "manifest" })
            {
                var fixture = new IntakeFixture(root, "source-root-" + mode);
                if (mode == "manifest")
                    DataJson.Save(Path.Combine(fixture.Stage, "ingest-manifest.json"), new { schemaVersion = 1, sourceRoot = fixture.Game });
                string? supplied = mode == "blank" ? " " : mode == "explicit" ? fixture.Game : null;
                var result = fixture.Commands.Ingest(fixture.Stage, fixture.Output, sourceRoot: supplied);
                bool hasBinding = mode is "explicit" or "manifest";
                int notices = (result.Warnings ?? []).Count(warning => warning.Contains("未提供 --source-root 绑定原始游戏目录", StringComparison.Ordinal) &&
                    warning.Contains("无法基于此项目提交本机引擎提案", StringComparison.Ordinal));
                var project = ProjectRepository.Open(fixture.Output);
                Require(result.ExitCode == 0 && notices == (hasBinding ? 0 : 1) && project.Assets.Count == 1 &&
                    project.Document.SourceRoot == (hasBinding ? fixture.Game : fixture.Stage), $"Incorrect source binding behavior for {mode}.");
            }
        });

        test("TASK-052 patch verifies dialogue against a readable script added by the same batch", () =>
        {
            var fixture = new IntakeFixture(root, "same-batch-script");
            fixture.Commands.Ingest(fixture.Stage, fixture.Output, sourceRoot: fixture.Game);
            string patch = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(fixture.Stage)!, "patch")).FullName;
            const string relative = "scene/chapter.txt";
            string script = Path.Combine(Directory.CreateDirectory(Path.Combine(patch, "scene")).FullName, "chapter.txt");
            File.WriteAllText(script, "first line\n" + Original);
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new
            {
                schemaVersion = 1,
                addAssets = new[] { new { path = relative } },
                addDialogue = new[] { new { sourceScript = relative, sourceLine = 2, original = Original, speaker = "葵", kind = "dialogue" } }
            });

            var result = fixture.Commands.Patch(fixture.Output, patch);
            var counts = JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions);
            var project = ProjectRepository.Open(fixture.Output);
            var source = project.Assets.Single(asset => asset.Kind == "script");
            var line = project.Lines.Single();
            Require(result.ExitCode == 0 && counts.GetProperty("addedAssets").GetInt32() == 1 && counts.GetProperty("addedDialogue").GetInt32() == 1 &&
                line.Original == Original && line.Speaker == "葵" && line.SourceLine == 2 &&
                line.ExternalSource is { } receipt && receipt.AssetId == source.Id && receipt.Sha256 == SafeFiles.HashFile(script),
                "The same-batch proof did not bind the exact readable script, line, and speaker.");
        });

        test("TASK-052 diagnose exposes the active lineage and reports a rejected signature", () =>
        {
            var fixture = new IntakeFixture(root, "diagnose-seal");
            string archive = Path.Combine(fixture.Game, "archive.l52-check");
            File.WriteAllBytes(archive, "LE52SyntheticWitness"u8.ToArray());
            fixture.Commands.Ingest(fixture.Stage, fixture.Output, sourceRoot: fixture.Game);
            var store = new LocalEngineStore(fixture.Portable);
            var draft = store.Propose(new()
            {
                Name = "Diagnostic witness", EngineId = "task052-diagnostic", ExecutionKind = "ai-recipe",
                MagicHex = "4C453532", Extensions = [".l52-check"], AlgorithmNotes = "Compare the verified evidence for this test archive."
            }, archive, fixture.Output);
            var active = store.ConfirmProposal(draft.Id);
            var before = JsonSerializer.SerializeToElement(fixture.Commands.Diagnose(fixture.Output).Data, DataJson.LineOptions);
            var match = before.GetProperty("localEngineMatches").EnumerateArray().Single();
            Require(match.GetProperty("lineageId").GetString() == active.LineageId && match.GetProperty("revision").GetInt32() == 1,
                "The project diagnosis dropped the current record's lineage and revision.");

            string activeFile = Path.Combine(fixture.Portable, "Data", "engine-library", "local-engines.jsonl");
            var row = JsonNode.Parse(File.ReadAllText(activeFile))!.AsObject();
            row["name"] = "Changed after signing";
            File.WriteAllText(activeFile, row.ToJsonString(DataJson.LineOptions) + "\n");
            var result = fixture.Commands.Diagnose(fixture.Output);
            var after = JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions);
            Require(result.ExitCode == 2 && result.Warnings?.Any(warning => warning.Contains("签章校验失败", StringComparison.Ordinal)) == true &&
                after.GetProperty("localEngineMatches").GetArrayLength() == 0 &&
                after.GetProperty("resolutionTier").GetString() == LocalEngineResolution.Independent,
                "Diagnosis hid the signature failure or returned a rule that failed verification.");
        });
    }

    private static object Claim(string sourceScript, int sourceLine, string original, string kind) =>
        new { sourceScript, sourceLine, original, kind };

    private sealed class IntakeFixture
    {
        internal string Stage { get; }
        internal string Game { get; }
        internal string Output { get; }
        internal string Portable { get; }
        internal AgentCommands Commands { get; }

        internal IntakeFixture(string root, string name)
        {
            string work = Path.Combine(root, "task052-intake", name);
            Stage = Directory.CreateDirectory(Path.Combine(work, "staged")).FullName;
            Game = Directory.CreateDirectory(Path.Combine(work, "game")).FullName;
            Output = Path.Combine(work, "project");
            Portable = Path.Combine(work, "portable");
            Commands = new(Portable);
            File.WriteAllBytes(Path.Combine(Stage, "picture.png"), Picture);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
