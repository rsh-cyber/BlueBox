using System.IO;
using System.IO.Compression;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicBDiagnosticTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string dir = Directory.CreateDirectory(Path.Combine(root, "topic-b-gaps")).FullName;
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(dir, name)).FullName;
        test("Topic B PCK recognized without support gives the same precise reason via process and MCP", () =>
        {
            var game = Folder("pck");
            var bytes = new byte[192];
            "GDPC"u8.CopyTo(bytes);
            bytes[4]=19;
            File.WriteAllBytes(Path.Combine(game,"invalid.pck"), bytes);
            string target = Path.Combine(dir,"pck-output");
            var run = Invoke("extract", game, "--output", target, "--quiet");
            Expect(run,1,"extract");
            Require(run.Data.GetProperty("reasonCode").GetString()=="unsupported-version" &&
                run.Json.GetProperty("error").GetProperty("message").GetString()!.Contains("版本") &&
                !Directory.Exists(target), "The recognized PCK was reported as an unknown engine.");
            using var client = new Task031McpClient(dir);
            client.Initialize();
            var mcp = client.Call("bluebox_extract",new {sourceRoot=game,output=target},1);
            Require(mcp.GetProperty("data").GetProperty("reasonCode").GetString()=="unsupported-version" &&
                !Directory.Exists(target), "MCP discarded the rejected reader's reason.");
        });
        test("Topic B no recognized entry reports no project, no registration and no invented packages", () =>
        {
            var empty = Folder("empty");
            string target = Path.Combine(dir, "not-created");
            var run = Invoke("extract", empty, "--output", target, "--quiet");
            Expect(run, 1, "extract");
            Require(!Directory.Exists(target) && run.Data.GetProperty("extractionGaps").GetArrayLength() == 0 &&
                !run.Data.GetProperty("completion").GetProperty("projectCreated").GetBoolean() &&
                !run.Data.GetProperty("registrationStatus").GetProperty("registered").GetBoolean(), "No-entry result claimed output.");
        });
        test("Topic B extract and MCP retain per-package gaps and role distinct from good ZIP", () =>
        {
            var game = Folder("zip");
            using (var zip = ZipFile.Open(Path.Combine(game, "base.zip"), ZipArchiveMode.Create))
            using (var s = zip.CreateEntry("intro.txt").Open()) s.Write("Hello"u8);
            File.WriteAllText(Path.Combine(game, "settings.dat"), "settings=example");
            var run = Invoke("extract", game, "--output", Path.Combine(dir,"zip-out"), "--no-semantic", "--quiet");
            Expect(run, 2, "extract");
            var gaps = run.Data.GetProperty("extractionGaps");
            Require(gaps.GetArrayLength() == 1 && gaps[0].GetProperty("role").GetString() == "unknown" &&
                gaps[0].GetProperty("source").GetString() == "settings.dat" &&
                gaps[0].GetProperty("total").ValueKind == JsonValueKind.Null, "Invented directory count or gap.");
            using var client = new Task031McpClient(dir);
            client.Initialize();
            var mcp = client.Call("bluebox_extract", new {sourceRoot=game,output=Path.Combine(dir,"zip-mcp")}, 2);
            Require(JsonElement.DeepEquals(gaps, mcp.GetProperty("data").GetProperty("extractionGaps")), "Inconsistent MCP gaps.");
        });
        test("Topic B diagnose explains overlapping and unattempted XP3 gaps beyond first eight", () =>
        {
            var project = new ProjectSession { Root=Folder("project"), Document = new() { Title="Gaps", Engine="Kirikiri / XP3" }};
            var rows = project.Document.PackageCoverage;
            for (int n=0; n<9; n++)
                rows.Add(new() { Source=$"bad{n}.xp3", Format="XP3", DirectoryReadable=true, DirectoryEntries=12,
                    Attempted=true, Xp3Protection = new(12, new Dictionary<string,int>(), "profile-unverified", null, 0,0,0,null,[]) });
            rows.Add(new() { Source="evimage.xp3", Format="XP3", DirectoryReadable=true, RejectedEntries=106,
                Warning="名称索引校验失败" });
            rows.Add(new() { Source="layers.xp3", Format="XP3", DirectoryReadable=true, DirectoryEntries=105, Exported=105,
                Attempted=true, RejectedEntries=105, Diagnostics=[new("psb-index","index-validation-failed",105,".pimg",105,0)] });
            DataJson.Save(project.ProjectFile, project.Document);
            ProjectRepository.WriteAssetIndex(project);
            var result = Invoke("diagnose", project.Root, "--quiet");
            Expect(result, 2, "diagnose");
            var gaps = result.Data.GetProperty("extractionGaps");
            JsonElement ByName(string name) => gaps.EnumerateArray().Single(g=>g.GetProperty("source").GetString()==name);
            var reasons=ByName("bad0.xp3").GetProperty("reasons").EnumerateArray().Select(r=>r.GetString()).ToArray();
            Require(gaps.GetArrayLength()==11 && reasons.Contains("zero-export") && reasons.Contains("profile-unverified"), "Lost parallel causes.");
            var index=ByName("evimage.xp3");
            Require(index.GetProperty("stage").GetString()=="name-index" && index.GetProperty("unexported").ValueKind==JsonValueKind.Null &&
                index.GetProperty("rejected").GetInt32()==106, "Index rejection became 106 lost files.");
            var nested=ByName("layers.xp3");
            Require(nested.GetProperty("unexported").GetInt32()==0 && nested.GetProperty("details")[0].GetProperty("retainedOriginals").GetInt32()==105,
                "A nested failure was reported as missing originals.");
            var compact=Invoke("diagnose",project.Root,"--summary","--quiet").Data;
            Require(compact.GetProperty("extractionGapCount").GetInt32()==11 && compact.GetProperty("extractionGapsTruncated").GetBoolean(), "Silent truncation.");
        });
    }
}
