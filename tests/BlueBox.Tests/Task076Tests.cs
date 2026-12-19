using System.IO;
using System.IO.Compression;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task076Tests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task076")).FullName;
        ExtractionSourceTests.Run(work, test);
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(work, name)).FullName;
        foreach (var (name, reason) in new[] { ("empty", "empty-source"), ("plain", "no-recognized-entry"), ("trial", "no-usable-output") })
        {
            test($"TASK-076 CLI {name} retains evidence without registering", () =>
            {
                string dir = Folder(name), target = Path.Combine(work, name + "-out");
                if (name == "plain") File.WriteAllText(Path.Combine(dir, "readme.txt"), "Read me");
                if (name == "trial") File.WriteAllBytes(Path.Combine(dir, "unknown.pak"), new byte[2 << 20]);
                string settings = Path.Combine(work, name + ".settings.json"), report = Path.Combine(work, name + ".json");
                var run = Invoke("extract", dir, "--output", target, "--register", "--settings-path", settings,
                    "--no-semantic", "--quiet", "--output-json", report);
                Expect(run, 1, "extract");
                Require(run.Data.GetProperty("reasonCode").GetString() == reason && run.Data.GetProperty("diagnosticOnly").GetBoolean() == (name == "trial")
                    && !File.Exists(settings) && Directory.Exists(target) == (name == "trial") && File.Exists(report), "Incorrect failure effects.");
                if (name == "trial")
                    Require(run.Data.GetProperty("extractionSource").GetProperty("operation").GetString() == "diagnostic-attempt",
                        "A zero-output diagnostic was attributed as a successful native extraction.");
            });
        }
        test("TASK-076 MCP no entrance preserves machine diagnostic", () =>
        {
            using var client = new Task031McpClient(work);
            client.Initialize();
            var reply = client.Call("bluebox_extract", new {sourceRoot=Folder("empty"),output=Path.Combine(work,"mcp-empty")}, 1);
            Require(reply.GetProperty("data").GetProperty("reasonCode").GetString()=="empty-source","Lost machine reason.");
        });
        test("TASK-076 EVB silent zero export and omitted members", () =>
        {
            var game = new GameCandidate { Root=work, Packages=[Path.Combine(work,"evb.exe")],
                PackageCoverage=[new() {Source="evb.exe", Format="EVB", IsPe=true, DirectoryReadable=true, DirectoryEntries=6, ContentEntries=6}] };
            var project = new ProjectSession { Root=Folder("evb") };
            PackageCoverage.Complete(game, project);
            var row = project.Document.PackageCoverage.Single();
            Require(row.DiagnosticCode=="zero-export" && row.SourceRole=="primary" && row.Exported==0 && row.Unexported==6 &&
                row.RejectedEntries==0 && row.Warning.Contains("未报告") && row.RejectedSample==null, "EVB missing diagnosis.");
            row.OmittedDiscMembers=6;
            Require(row.DiagnosticCode==null && !row.Incomplete, "Legal omissions counted as lost content.");
        });
        test("TASK-076 distinguish bounded scans from exclusion and empty source", () =>
        {
            Require(CoverageSummary.NoEntryReason(new() { ProbeLimited=true },false)=="scan-incomplete" &&
                CoverageSummary.NoEntryReason(new() { AccessFailures=1 },false)=="scan-incomplete" &&
                CoverageSummary.NoEntryReason(new() { SkippedDirectories=1 },false)=="scan-incomplete" &&
                CoverageSummary.NoEntryReason(new() { FilesVisited=3 },true)=="excluded-by-scope", "Uncertain scan classified as empty.");
        });
        test("TASK-076 XP3 unverified sample is independent of rejection count", () =>
        {
            var row = new PackageCoverage { Format="XP3", Source="data.xp3", Attempted=true, DirectoryReadable=true,
                DirectoryEntries=7, ContentEntries=6, Exported=1, RejectedEntries=2, Xp3Protection=new(6,
                new Dictionary<string,int>{{".txt",6}}, "profile-unverified", null, 2,0,0,
                new Dictionary<string,int>{{".txt",6}}, []) { UnverifiedSample=["a.txt"] } };
            Require(row.Unexported==6 && row.DiagnosticCode=="protected-members-unverified" &&
                CoverageSummary.Detail(row).Contains("a.txt") && CoverageSummary.Detail(row).Contains(".txt 6"), "XP3 counts or evidence lost.");
        });
        foreach (string mode in new[] {"plain-zip", "aux", "unknown"})
        {
            test("TASK-076 CLI ZIP and role " + mode, () =>
            {
                string dir = Folder("source-" + mode);
                using (var zip = ZipFile.Open(Path.Combine(dir,"data.zip"), ZipArchiveMode.Create))
                using (var stream = zip.CreateEntry("scene.txt").Open()) stream.Write("Hello"u8);
                if (mode=="aux") File.WriteAllText(Path.Combine(dir,"Uninstall.dat"),"dl data.zip\nrd sub");
                if (mode=="unknown") File.WriteAllText(Path.Combine(dir,"settings.dat"),"diagnostics=test");
                var run = Invoke("extract", dir, "--output", Path.Combine(work,mode+"-out"), "--no-semantic","--quiet");
                Expect(run, mode=="unknown" ? 2 : 0, "extract");
                var summary = run.Data.GetProperty("coverageSummary");
                Require(summary.GetProperty("primary").GetInt32()==1 &&
                    summary.GetProperty("auxiliary").GetInt32()==(mode=="aux"?1:0) &&
                    summary.GetProperty("unknown").GetInt32()==(mode=="unknown"?1:0), "Source role mismatch.");
                if (mode=="unknown") Require(run.Data.GetProperty("reasonCode").GetString()=="unclassified-source","Incorrect primary missing warning.");
            });
        }
    }
}
