using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class ExtractionSourceTests
{
    internal static void Run(string work, Action<string, Action> test)
    {
        test("TASK-076 盲测简报从同一包生成隔离状态与项目目录", () =>
        {
            var blind = new BlindRoundPaths(Path.Combine(work, "round", "kit"));
            var scan = new ScanResult { SelectedFolder = Path.Combine(work, "game") };
            string elsewhere = Path.Combine(work, "unrelated-output");
            var isolated = AgentWorkspaceBrief.FromScan(work, scan, null, elsewhere, blind).Text;
            foreach (string expected in new[] { blind.State, blind.Settings, blind.Staging, blind.Work, blind.Evidence,
                         blind.Projects, Path.Combine(blind.Package, "skill", "SKILL.md"), Path.Combine(blind.Package, "bluebox-cli.exe") })
                Require(isolated.Contains(expected, StringComparison.Ordinal), "缺少本轮路径 " + expected);
            Require(!isolated.Contains(elsewhere, StringComparison.Ordinal) && !Directory.Exists(blind.Root),
                "生成简报时使用了外部输出，或意外创建了本轮状态。");
            Require(blind.AllowsProjectFolder(blind.Projects) && blind.AllowsProjectFolder(Path.Combine(blind.Projects, "child")) &&
                !blind.AllowsProjectFolder(blind.Projects + "-old"), "项目目录边界不正确。");
            var normal = AgentWorkspaceBrief.FromScan(work, scan, null, elsewhere, null).Text;
            Require(normal.Contains(elsewhere, StringComparison.Ordinal) && !normal.Contains(blind.State, StringComparison.Ordinal) &&
                !normal.Contains("本轮状态", StringComparison.Ordinal), "常规包错误采用了盲测目录。");
        });

        test("TASK-076 extraction identifies the actual CLI and Core when data and settings are redirected", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(work, "runtime-game")).FullName;
            string alternate = Directory.CreateDirectory(Path.Combine(work, "runtime-alternate")).FullName;
            string target = Path.Combine(work, "runtime-project");
            string settings = Path.Combine(work, "runtime-settings.json");
            using (var zip = ZipFile.Open(Path.Combine(source, "test.zip"), ZipArchiveMode.Create))
            using (var file = zip.CreateEntry("story.txt").Open()) file.Write("Hello"u8);

            var scan = Invoke("scan", source, "--portable-root", alternate, "--quiet");
            var scanned = scan.Data.GetProperty("runtime");
            var extract = Invoke("extract", source, "--output", target, "--no-semantic", "--portable-root", alternate,
                "--register", "--settings-path", settings, "--quiet");
            Expect(extract, 0, "extract");
            var origin = extract.Data.GetProperty("extractionSource");
            var run = origin.GetProperty("runs").EnumerateArray().Single();
            string entry = run.GetProperty("entryPath").GetString()!;
            string core = run.GetProperty("corePath").GetString()!;
            Require(origin.GetProperty("operation").GetString() == "extract" &&
                Path.GetFileName(entry).Equals("bluebox-cli.dll", StringComparison.OrdinalIgnoreCase) &&
                !entry.StartsWith(alternate, StringComparison.OrdinalIgnoreCase) &&
                FileHash(entry) == run.GetProperty("entrySha256").GetString() &&
                FileHash(core) == run.GetProperty("coreSha256").GetString() &&
                JsonElement.DeepEquals(run, scanned), "CLI, project data and the executing Core were confused.");

            var workspace = Invoke("workspace", "--settings-path", settings, "--quiet");
            var record = workspace.Data.GetProperty("projects").EnumerateArray().Single();
            var diagnosis = Invoke("diagnose", target, "--sample-limit", "0", "--quiet");
            Require(JsonElement.DeepEquals(record.GetProperty("extractionSource"), origin) &&
                JsonElement.DeepEquals(diagnosis.Data.GetProperty("extractionSource"), origin) &&
                record.GetProperty("extractionSourceDescription").GetString()!.Contains(entry, StringComparison.OrdinalIgnoreCase),
                "Project registration or diagnosis changed the recorded extractor.");

            // The CLI wrote the original bytes. Re-run through this test executable to exercise another real entry assembly.
            var direct = new ExtractionService();
            var scanner = new GameScanner();
            var candidate = scanner.Scan(source).Candidates.First(c => c.CanExtract);
            var reopened = direct.Extract(candidate, target, enableSemantic: false);
            Require(reopened.Document.ExtractionSource?.Runs is [var producer] && producer.EntryPath == entry,
                "A build that only verified existing output was added as an extractor.");
            string originalAsset = reopened.Assets.Single().RawPath;
            byte[] bytes = File.ReadAllBytes(originalAsset);
            File.AppendAllText(originalAsset, "altered fixture");
            try { _ = direct.Extract(candidate, target, enableSemantic: false); }
            catch (IOException) { }
            finally { File.WriteAllBytes(originalAsset, bytes); }
            var afterFailure = DataJson.Load<ProjectDocument>(Path.Combine(target, "bluebox.project.json"));
            Require(afterFailure.ExtractionSource?.Runs.Length == 1 && afterFailure.ExtractionSource.Runs[0].EntryPath == entry,
                "A failed validation added a build as a contributor.");

            using (var extra = ZipFile.Open(Path.Combine(source, "extra.zip"), ZipArchiveMode.Create))
            using (var stream = extra.CreateEntry("extra.txt").Open()) stream.Write("Second output"u8);
            var expanded = direct.Extract(scanner.Scan(source).Candidates.First(c => c.CanExtract), target, enableSemantic: false);
            Require(expanded.Assets.Count > reopened.Assets.Count && expanded.Document.ExtractionSource?.Runs is [var first, var second] &&
                first.EntryPath == entry && second.EntryPath == ExtractionSource.CurrentRuntime.EntryPath && first.EntryPath != second.EntryPath,
                "A different build which wrote new assets was not recorded.");

            var document = DataJson.Load<ProjectDocument>(Path.Combine(target, "bluebox.project.json"));
            document.ExtractionSource = null;
            DataJson.Save(Path.Combine(target, "bluebox.project.json"), document);
            var legacy = Invoke("diagnose", target, "--sample-limit", "0", "--quiet");
            Require(legacy.Data.GetProperty("extractionSource").ValueKind == JsonValueKind.Null &&
                legacy.Data.GetProperty("extractionSourceDescription").GetString()!.Contains("未记录"),
                "A historical project was attributed to the tool reading it.");

            string patchFolder = Directory.CreateDirectory(Path.Combine(work, "runtime-legacy-patch")).FullName;
            File.WriteAllBytes(Path.Combine(patchFolder, "pose.psb"), Task027PipelineTests.AffineFixture());
            DataJson.Save(Path.Combine(patchFolder, "patch-manifest.json"), new
            {
                schemaVersion = 1, addAssets = new[] { new { path = "pose.psb" } }
            });
            var patchRun = Invoke("patch", target, "--patch", patchFolder, "--quiet");
            Require(patchRun.Data.TryGetProperty("snapshotId", out var snapshot), "Legacy project patch failed.");
            string indexPath = Path.Combine(target, "bluebox.project.json");
            document = DataJson.Load<ProjectDocument>(indexPath);
            var confirmed = origin.Deserialize<ExtractionSource>(DataJson.Options)! with { EvidenceNote = "测试运行记录" };
            document.ExtractionSource = confirmed;
            DataJson.Save(indexPath, document);
            var rollback = Invoke("rollback", target, "--snapshot", snapshot.GetString()!, "--quiet");
            Require(rollback.Data.GetProperty("extractionSource").GetProperty("evidenceNote").GetString() == confirmed.EvidenceNote &&
                DataJson.Load<ProjectDocument>(indexPath).ExtractionSource?.EvidenceNote == confirmed.EvidenceNote,
                "Rolling back an older asset patch lost the later confirmed project attribution.");
        });

        test("TASK-076 ingest records the importer and a later patch preserves that origin", () =>
        {
            string stage = Directory.CreateDirectory(Path.Combine(work, "runtime-staged")).FullName;
            string target = Path.Combine(work, "runtime-ingested");
            string patch = Directory.CreateDirectory(Path.Combine(work, "runtime-patch")).FullName;
            File.WriteAllBytes(Path.Combine(stage, "pose.psb"), Task027PipelineTests.AffineFixture());
            var ingest = Invoke("ingest", stage, "--output", target, "--quiet");
            Expect(ingest, 0, "ingest");
            var origin = ingest.Data.GetProperty("extractionSource");
            Require(origin.GetProperty("operation").GetString() == "ingest" &&
                ingest.Data.GetProperty("extractionSourceDescription").GetString()!.Contains("外部素材入库程序"),
                "Ingest was presented as native extraction.");
            File.WriteAllBytes(Path.Combine(patch, "pose2.psb"), Task027PipelineTests.AffineFixture());
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new
            {
                schemaVersion = 1, addAssets = new[] { new { path = "pose2.psb" } }
            });
            var applied = Invoke("patch", target, "--patch", patch, "--quiet");
            Expect(applied, 0, "patch");
            Require(JsonElement.DeepEquals(applied.Data.GetProperty("extractionSource"), origin),
                "The patch replaced the importer identity.");
        });
    }

    private static string FileHash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }
}
