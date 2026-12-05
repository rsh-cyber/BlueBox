using System.IO;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task032ExtractionTests
{
    private sealed class ProgressLog : List<WorkProgress>, IProgress<WorkProgress>
    {
        public void Report(WorkProgress value) => Add(value);
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task032-extraction");

        test("TASK-032 extraction budgets distinct loose videos before reporting progress", () =>
        {
            string input = Directory.CreateDirectory(Path.Combine(work, "loose-input")).FullName;
            string[] videos = Enumerable.Range(0, 3).Select(index => Path.Combine(input, $"movie-{index}.mp4")).ToArray();
            foreach (string video in videos) File.WriteAllBytes(video, [1, 2, 3]);
            var candidate = new GameCandidate { Root = input, Title = "Loose videos", EngineId = "video-only",
                LooseVideos = [.. videos, videos[0]] };
            var progress = new ProgressLog();
            var project = new ExtractionService().Extract(candidate, Path.Combine(work, "loose-project"), progress);

            var entries = progress.Where(update => update.Stage == "提取与整理").ToArray();
            Require(project.Assets.Count == 3 && entries.Length > 0 && entries[0].Total == 3,
                $"The first report did not budget three distinct loose sources. Entries: {Describe(progress)}");
            AssertProgress(progress, 3);
        });

        test("TASK-032 expansion and loose media stay within the progress denominator", () =>
        {
            string input = Directory.CreateDirectory(Path.Combine(work, "expanded-input")).FullName;
            File.WriteAllBytes(Path.Combine(input, "models.xp3"),
                Xp3Tests.Make("portraits/pose.psb", Task027PipelineTests.AffineFixture()));
            File.WriteAllText(Path.Combine(input, "story.ks"), "*start\n本文。[p]\n");
            File.WriteAllBytes(Path.Combine(input, "intro.mp4"), [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(input, "loose.png"),
                PgdPng.Encode(new PgdRaster { Width = 1, Height = 1, Bgra = [0, 255, 0, 255] }));
            var candidate = new GameScanner().Scan(input).Candidates.Single(game => game.EngineId == "kirikiri");
            var progress = new ProgressLog();
            var project = new ExtractionService().Extract(candidate, Path.Combine(work, "expanded-project"), progress);

            Require(project.Assets.Any(asset => asset.State == PsbResources.ModelMetadataTag) &&
                project.Assets.Any(asset => asset.IsLooseScenario) &&
                project.Assets.Any(asset => asset.Name == "intro.mp4") &&
                project.Assets.Any(asset => asset.Name == "loose.png"), "The fixture must exercise expansion and every loose source.");
            Require(progress.Any(update => update.Stage == "提取与整理" && update.Current > candidate.EstimatedEntries),
                $"The fixture did not exceed the scanned estimate of {candidate.EstimatedEntries}. Entries: {Describe(progress)}");
            AssertProgress(progress, project.Assets.Count);
        });

        test("TASK-032 mixed-engine entries share progress on extraction and resume", () =>
        {
            string input = Directory.CreateDirectory(Path.Combine(work, "mixed-input")).FullName;
            var members = Enumerable.Range(0, 26)
                .Select(index => ($"notes/{index:D2}.txt", "example"u8.ToArray(), false)).ToArray();
            File.WriteAllBytes(Path.Combine(input, "main.xp3"), Xp3Tests.MakeOrdinary(members));
            File.WriteAllBytes(Path.Combine(input, "extra.rgssad"), Convert.FromHexString(
                "5247535341440001f5caaddeb4c39987ea89ecf077ff73cb3efd8aa548edb283b4b7ecccc2ccca54594ecda008a8b0272e39ef9127e4b4a89b25c5f99f75db669125"));
            var candidate = new GameScanner().Scan(input).Candidates.Single(game => game.EngineId == "kirikiri");
            Require(candidate.AdditionalEntrances.Single().EngineId == "rgss", "The fixture must exercise a supplementary engine entry.");

            string output = Path.Combine(work, "mixed-project");
            var progress = new ProgressLog();
            var service = new ExtractionService();
            for (int attempt = 0; attempt < 2; attempt++)
            {
                progress.Clear();
                var project = service.Extract(candidate, output, progress, enableSemantic: false);
                Require(project.Assets.Count == 28 && project.Assets.Count(asset => asset.EntranceEngine == "rgss") == 2,
                    "The fixture must index 26 main archive members and two supplementary ones.");
                Require(progress.Any(update => update.Stage == "提取与整理" && update.Current == 25) &&
                    progress.Any(update => update.Stage == "提取与整理" && update.Current == 28),
                    $"The extraction should report main and supplementary work, including verified existing entries. Entries: {Describe(progress)}");
                AssertProgress(progress, 28);
            }
        });

        test("TASK-032 diagnose refuses a project-local report and gives a stdout recovery path", () =>
        {
            string project = Directory.CreateDirectory(Path.Combine(work, "diagnose-project")).FullName;
            string manifest = Path.Combine(project, "bluebox.project.json");
            DataJson.Save(manifest, new ProjectDocument { Title = "Report fixture", Engine = "未知引擎" });
            string hash = SafeFiles.HashFile(manifest);
            string report = Path.Combine(project, "reports", "diagnose.json");

            foreach (string destination in new[] { report, project })
                AssertReportHint(Invoke("diagnose", project, "--output-json", destination, "--quiet"), "diagnose");
            Require(!Directory.Exists(Path.GetDirectoryName(report)) && SafeFiles.HashFile(manifest) == hash,
                "Report refusal wrote into the read-only project.");

            var stdout = Invoke("diagnose", project, "--quiet");
            Expect(stdout, 0, "diagnose");
            Require(stdout.Data.ValueKind == System.Text.Json.JsonValueKind.Object, "Omitting --output-json lost the diagnosis.");
            string outside = Path.Combine(work, "diagnose.json");
            var accepted = Invoke("diagnose", project, "--output-json", outside, "--quiet");
            Expect(accepted, 0, "diagnose");
            Require(accepted.Stdout.SequenceEqual(File.ReadAllBytes(outside)), "The external report differs from stdout.");
        });

        test("TASK-032 extraction refuses a report under its output before writing either", () =>
        {
            string input = Directory.CreateDirectory(Path.Combine(work, "collision-input")).FullName;
            File.WriteAllBytes(Path.Combine(input, "main.xp3"), Xp3Tests.Make("story.txt", "example"u8.ToArray()));
            string output = Path.Combine(work, "collision-project");
            var refused = Invoke("extract", input, "--output", output, "--output-json", Path.Combine(output, "report.json"), "--quiet");
            AssertReportHint(refused, "extract");
            Require(!Directory.Exists(output), "Overlap preflight created the output project or report.");
        });

        test("TASK-032 organize gives a stdout recovery path for the manifest's protected source", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(work, "registered-source")).FullName;
            string project = Directory.CreateDirectory(Path.Combine(work, "registered-project")).FullName;
            string manifest = Path.Combine(project, "bluebox.project.json");
            DataJson.Save(manifest, new ProjectDocument { Title = "Source overlap", SourceRoot = source });
            string hash = SafeFiles.HashFile(manifest);
            string report = Path.Combine(source, "diagnose.json");
            var result = Invoke("organize", project, "--output-json", report, "--quiet");
            AssertReportHint(result, "organize");
            Require(!File.Exists(report) && SafeFiles.HashFile(manifest) == hash,
                "The overlapping report ran organization or wrote to the source.");
        });
    }

    private static void AssertProgress(ProgressLog progress, int expectedFinal)
    {
        Require(progress.All(update => update.Total >= 0 && update.Current >= 0 &&
            (update.Total == 0 || update.Current <= update.Total)), $"Progress exceeded its total. Entries: {Describe(progress)}");
        var extraction = progress.Where(update => update.Stage is "提取与整理" or "核对来源" or "资源提取完成").ToArray();
        Require(extraction.Zip(extraction.Skip(1)).All(pair => pair.First.Current <= pair.Second.Current &&
            pair.First.Total <= pair.Second.Total && pair.First.Percent <= pair.Second.Percent),
            $"Extraction progress went backwards. Entries: {Describe(progress)}");
        var completion = extraction.Single(update => update.Stage == "资源提取完成");
        Require(completion == extraction[^1] && completion.Current == expectedFinal && completion.Total == expectedFinal,
            $"Expected one final {expectedFinal}/{expectedFinal} completion. Entries: {Describe(progress)}");
    }

    private static string Describe(ProgressLog progress) =>
        string.Join(", ", progress.Select(update => $"{update.Stage} {update.Current}/{update.Total}"));

    private static void AssertReportHint(Invocation result, string command)
    {
        Expect(result, 1, command);
        string message = result.Json.GetProperty("error").GetProperty("message").GetString()!;
        Require(result.Stderr.Length == 0 && message.Contains("--output-json", StringComparison.Ordinal) &&
            message.Contains("目录之外", StringComparison.Ordinal) && message.Contains("标准输出 JSON", StringComparison.Ordinal),
            $"The JSON refusal did not explain both recovery options. Actual: {message}");
    }
}
