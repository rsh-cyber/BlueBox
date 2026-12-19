using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class SourceCoverageTests
{
    internal static void Run(string work, Action<string, Action> test)
    {
        test("逐包覆盖区分原生基线、未列入覆盖表的输入、外部成员、派生与未声明的资产", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(work, "source-coverage")).FullName;
            string game = Directory.CreateDirectory(Path.Combine(home, "game")).FullName;
            File.WriteAllText(Path.Combine(game, "sample.dat"), "test source");
            var native = new ProjectSession { Root = Directory.CreateDirectory(Path.Combine(home, "baseline")).FullName,
                Document = new() { SourceRoot = game, ExtractionSource = ExtractionSource.Native(null, false),
                    PackageCoverage = [new() { Source = "sample.dat", Format = "待识别封包" },
                        new() { Source = "image.jpg", PeripheralKind = "外围图像", DirectoryReadable = true,
                            Attempted = true, DirectoryEntries = 1, Exported = 1 }] } };
            foreach (string name in new[] { "image.jpg", "loose.jpg" })
            {
                string raw = Path.Combine(native.Root, name);
                File.WriteAllText(raw, name);
                native.Assets.Add(new() { Id = name, Name = name, Package = name, RawPath = raw, Sha256 = SafeFiles.HashFile(raw) });
            }
            DataJson.Save(native.ProjectFile, native.Document);
            ProjectRepository.WriteAssetIndex(native);
            string staged = Directory.CreateDirectory(Path.Combine(home, "stage")).FullName;
            File.WriteAllText(Path.Combine(staged, "a.txt"), "A source witness line");
            File.WriteAllText(Path.Combine(staged, "b.txt"), "A derived witness line");
            File.WriteAllText(Path.Combine(staged, "c.txt"), "An unmapped witness line");
            DataJson.Save(Path.Combine(staged, "ingest-manifest.json"), new {schemaVersion = 1, nativeBaselineProject = native.Root,
                provenance = new {tool = "fixture"}, assetHints = new Dictionary<string,object> {
                    ["a.txt"] = new { sourcePackage = "sample.dat", sourceKind = "member" },
                    ["b.txt"] = new { sourcePackage = "sample.dat", sourceKind = "derived" },
                    ["c.txt"] = new { package = "sample.dat" } } });
            var commands = new AgentCommands(home);
            string output = Path.Combine(home, "result");
            var result = commands.Ingest(staged, output, sourceRoot:game);
            JsonElement coverage = JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions).GetProperty("sourceCoverage");
            Require(coverage.GetProperty("projectAssets").GetInt32() == 3 &&
                coverage.GetProperty("native").GetProperty("coveredExports").GetInt64() == 1 &&
                coverage.GetProperty("native").GetProperty("outsideCoverageAssets").GetInt32() == 1 &&
                coverage.GetProperty("unmappedExternalAssets").GetInt32() == 1, "覆盖分母或未映射的外部资产错误。");
            var reopened = ProjectSourceCoverage.From(ProjectRepository.Open(output));
            var row = reopened.ExternalPackages.Single();
            Require(row.Members == 1 && row.Derivatives == 1 && row.Source == "sample.dat" &&
                row.SourceSha256 == SafeFiles.HashFile(Path.Combine(game, "sample.dat")), "显式来源和实包指纹重开后丢失。");
            Require(ProjectSourceCoverage.From(new ProjectSession { Document = new() { CoExtraction = new() { Origin = "ingest" } } })
                .Description.Contains("未记录", StringComparison.Ordinal), "旧项目将缺少的记录解释成了零。");
            string patch = Directory.CreateDirectory(Path.Combine(home, "patch")).FullName;
            File.WriteAllText(Path.Combine(patch, "extra.txt"), "Additional derived script");
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new {schemaVersion = 1,
                addAssets = new[] {new {path = "extra.txt", sourceKind = "derived", sourcePackage = "sample.dat"}}});
            commands.Patch(output, patch);
            Require(ProjectSourceCoverage.From(ProjectRepository.Open(output)).ExternalPackages.Single().Derivatives == 2, "补丁派生计数错误。");
            commands.Rollback(output);
            var badStage = Directory.CreateDirectory(Path.Combine(home, "bad-source")).FullName;
            File.WriteAllText(Path.Combine(badStage, "witness.txt"), "candidate");
            foreach (var hint in new[] {
                new { sourcePackage = "missing.dat", sourceKind = "member" },
                new { sourcePackage = "../sample.dat", sourceKind = "derived" },
                new { sourcePackage = "sample.dat", sourceKind = "invalid" } })
            {
                DataJson.Save(Path.Combine(badStage, "ingest-manifest.json"), new {schemaVersion = 1,
                    assetHints = new Dictionary<string, object> { ["witness.txt"] = hint } });
                bool rejected = false;
                try { commands.Ingest(badStage, Path.Combine(home, "rejected"), sourceRoot:game); }
                catch (Exception ex) when (ex is ArgumentException or InvalidDataException) { rejected = true; }
                Require(rejected && !Directory.Exists(Path.Combine(home, "rejected")), "错误的来源声明仍被发布。");
            }
            var diagnosed = commands.Diagnose(output);
            foreach (bool explicitNull in new[] { true, false })
            {
                var data = JsonSerializer.SerializeToNode(diagnosed.Data, DataJson.LineOptions)!.AsObject();
                data.Remove("sourceCoverage");
                if (explicitNull) data["coverageSummary"] = null;
                else data.Remove("coverageSummary");
                data["packages"] = JsonSerializer.SerializeToNode(new { totalPackages = 0, unreadablePackages = 0, unexportedEntries = 0 });
                var brief = AgentWorkspaceBrief.FromDiagnosis(home, output, new AgentResult(data));
                Require(brief.Text.Contains("原生逐包覆盖未记录") && !brief.Text.Contains("未导出条目 0"),
                    "旧项目的空/缺失覆盖在简报中没有标明未记录。");
            }
            Require(ProjectSourceCoverage.From(ProjectRepository.Open(output)).ExternalPackages.Single().Derivatives == 1, "回滚后仍有补丁派生记录。");
        });
    }
}
