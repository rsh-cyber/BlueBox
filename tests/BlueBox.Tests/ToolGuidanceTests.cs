using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class ToolGuidanceTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        var work = Directory.CreateDirectory(Path.Combine(root, "guidance")).FullName;
        var agent = new AgentCommands(Path.Combine(work,"portable"));
        string Make(string folder, string filename, int overlay)
        {
            string game = Directory.CreateDirectory(Path.Combine(work, folder)).FullName;
            byte[] pe = Task062InspectAndProbeTests.MakeInspectPeImage();
            Array.Resize(ref pe, 0xA00 + overlay);
            File.WriteAllBytes(Path.Combine(game, filename), pe);
            return game;
        }
        static JsonElement Data(AgentResult result) => JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions);
        test("Flow2 scan identifies an unconfirmed large overlay with a bounded probe and both search transports", () =>
        {
            string game = Make("large","game.exe", 262144);
            var data = Data(agent.Scan(game));
            Require(data.TryGetProperty("toolHints", out var list), "Scan returned no toolHints.");
            var hint = list.EnumerateArray().Single(h=>h.GetProperty("anchor").GetString()=="pe-overlay");
            Require(hint.GetProperty("source").GetString()=="game.exe" &&
                hint.GetProperty("offset").GetInt64()==0xA00 && hint.GetProperty("bytes").GetInt64()==262144 &&
                hint.GetProperty("tool").GetString()=="probe" && hint.GetProperty("cli").GetString()!.Contains("tool-library search") &&
                hint.GetProperty("mcp").GetProperty("name").GetString()=="bluebox_tool_search", "Incomplete overlay evidence.");
            Require(!data.GetProperty("sourceRoutes").EnumerateArray().Any(t=>t.GetProperty("role").GetString()=="primary"),
                "A PE overlay alone is not proof of a game archive.");
            var probe = Data(agent.Probe(Path.Combine(game,"game.exe"),"signatures","pe-overlay",scanBytes:65536));
            Require(probe.GetProperty("truncated").GetBoolean(), "Window truncation must remain visible.");
        });
        test("R3 executable action has real argv and matching MCP, independent from catalog search", () =>
        {
            string dir=Make("队员's [a]","小 游戏.exe",262144);
            var hint=Data(agent.Scan(dir)).GetProperty("toolHints").EnumerateArray().Single(x=>x.GetProperty("tool").GetString()=="probe");
            var action=hint.GetProperty("action");
            var argv=action.GetProperty("argv").EnumerateArray().Select(v=>v.GetString()!).ToArray();
            var mcp=action.GetProperty("mcp");
            Require(argv[0]=="probe" && argv[1]==Path.Combine(dir,"小 游戏.exe") &&
                action.GetProperty("cli").GetString()!.Contains("队员''s [a]") &&
                mcp.GetProperty("name").GetString()=="bluebox_probe" &&
                mcp.GetProperty("arguments").GetProperty("path").GetString()==argv[1] &&
                !action.GetProperty("writesFiles").GetBoolean() && action.GetProperty("state").GetString()=="ready","Unsafe or inconsistent action.");
            var result=Invoke([..argv,"--quiet"]);
            Expect(result,0);
            Require(result.Data.GetProperty("scanStart").GetInt64()==0xA00 && result.Data.GetProperty("scannedBytes").GetInt32()==65536,"Wrong anchor.");
            var check=AgentToolGuidance.ForProject(false, [], [], true,true);
            Require(check.All(h=>h.Tool!="diagnose"),"Diagnosis loop");
        });
        test("Flow2 installer and ordinary executable do not trigger overlay suggestions", () =>
        {
            foreach (var game in new[]{Make("helper","unins000.exe",262144),Make("plain","game.exe",0)})
            {
                var data=Data(agent.Scan(game));
                Require(data.TryGetProperty("toolHints", out var list) && !list.EnumerateArray().Any(x=>x.GetProperty("anchor").GetString()=="pe-overlay"),
                    "Check overlay role, not just the extension.");
            }
        });
        test("Flow2 mixed and repeated sources retain individual routes, clean primary is silent", () =>
        {
            var game = new GameCandidate { Root = work, PackageCoverage = [
                new() { Source = "main.dat", Format = "data", DirectoryReadable = true },
                new() { Source = "logo.png", PeripheralKind = "外围图像", DirectoryReadable = true }] };
            var scan = new ScanResult();
            AgentToolGuidance.Hint[] Hints(bool blind) => AgentToolGuidance.ForScan(scan, [game],
                AgentSourceRouting.FromScan(scan, [game]), officialOnly: blind);
            Require(Hints(false).Length == 0, "Successful primary generated work.");
            game.PackageCoverage.Add(new() { Source = "missing.bin", Format = "待识别封包" });
            game.PackageCoverage.Add(new() { Source = "MISSING.bin", Format = "待识别封包" });
            var hint = Hints(false).Single();
            Require(hint is { Source: "missing.bin", Tool: "probe", Entrance: 0 } &&
                hint.Cli.Contains("--extension .bin") && !hint.Cli.Contains("--source"), "Wrong source or ordinary restriction.");
            var blind = Hints(true).Single();
            var args = JsonSerializer.SerializeToElement(blind.Mcp).GetProperty("arguments");
            Require(blind.Cli.Contains("--source official") && args.GetProperty("source").GetString()=="official" &&
                args.GetProperty("extension").GetString()==".bin", "Transport mismatch or blind leak.");
            game.PackageCoverage.Add(new() { Source = "error.dat", Format = "data" });
            Require(Hints(false).Single(h=>h.Source=="error.dat").Reason=="issue-feedback", "Lost official failure route.");
            scan.AccessFailures = 1;
            Require(Hints(false).Single().Reason=="check-scan-scope", "Limited scope must win.");
            scan.AccessFailures = 0;
            scan.ProbeLimited = true;
            Require(Hints(true).Single().Reason=="check-scan-scope", "Probe budget must win.");
        });
        test("Flow2 two overlay candidates survive zero-output extraction with conditional ingest", () =>
        {
            var game = Make("multi","first.exe",262144);
            Make("multi","second.exe",131072);
            var data = Data(Task.Run(() => agent.ExtractAsync(game, Path.Combine(work, "zero"), enableSemantic: false)).GetAwaiter().GetResult());
            var items = data.GetProperty("toolHints").EnumerateArray().ToArray();
            Require(items.Count(h=>h.TryGetProperty("anchor",out var a)&&a.GetString()=="pe-overlay")==2, "Expected both EXEs.");
            var ingest = items.Single(h=>h.GetProperty("tool").GetString()=="ingest");
            Require(ingest.GetProperty("reason").GetString()=="only-if-staged" &&
                ingest.GetProperty("next").GetString()!.Contains("nativeBaselineProject") &&
                ingest.GetProperty("manifestExample").GetProperty("schemaVersion").GetInt32()==1 &&
                !data.GetProperty("completion").GetProperty("usableOutput").GetBoolean(), "Zero output must stay conditional.");
        });
        test("R3 project actions bind absolute asset files only inside their project", () =>
        {
            var a=new AssetRecord {Kind="image",RawPath=Path.Combine(work,"图.png")};
            var project=new ProjectSession {Root=work,Assets=[a]};
            var first=AgentToolGuidance.ForProject(false,[],[],reviewPixels:true,project:project).Single().Action;
            Require(first?.Argv is ["probe",_, "--mode","pixels"] && first.Argv[1]==a.RawPath,"Lost the absolute project PNG.");
            a.RawPath=Path.Combine(root,"outside.png");
            var second=AgentToolGuidance.ForProject(false,[],[],reviewPixels:true,project:project).Single().Action;
            Require(second is {State:"needs-input",Argv:null},"Project path escaped.");
        });
        test("Flow2 reopening an unmapped project suggests a reversible patch without inventing dialogue", () =>
        {
            string stage = Directory.CreateDirectory(Path.Combine(work,"staged")).FullName;
            string output = Path.Combine(work,"external");
            File.WriteAllText(Path.Combine(stage,"item.txt"),"fixture");
            agent.Ingest(stage,output);
            for (int i=0;i<2;i++)
            {
                var hints = Data(agent.Diagnose(output)).GetProperty("toolHints").EnumerateArray().ToArray();
                Require(hints.Any(h=>h.GetProperty("tool").GetString()=="patch" &&
                    h.GetProperty("next").GetString()!.Contains("snapshotId")) &&
                    !hints.Any(h=>h.GetProperty("tool").GetString() is "voice-align" or "ingest"), "Incorrect project stage.");
            }
            var script = AgentToolGuidance.ForProject(false, ["parse-unhandled-scripts"], []);
            Require(script.Single().Reason=="script-evidence", "Missing dialogue evidence should trigger source review.");
            var partial = AgentToolGuidance.ForProject(true, ["link-dialogue-voices"], [], missingDialogue: true, reviewPixels: true);
            Require(partial.Select(h => h.Reason).SequenceEqual(["unmapped-external-assets", "script-evidence", "image-evidence"]),
                "No dialogue or pixel reference should keep source verification first.");
            var voice = AgentToolGuidance.ForProject(false, ["link-dialogue-voices"], []).Single();
            Require(voice.Tool=="voice-align" && voice.Cli.Contains("--has-dialogue true") && voice.Next.Contains("--mode inspect"),
                "Require call-site inspection before matching voices.");
        });
        test("Flow2 generated searches select their advertised tools without a semantic model", () =>
        {
            var entries = OfficialTools.Cards.Select(card => new ToolLibrary.Entry(card, "official", 1, false, null)).ToList();
            var game = new GameCandidate { Root = work };
            var scan = new ScanResult();
            var hints = AgentToolGuidance.ForScan(new ScanResult { Truncated = true }, [game], [])
                .Concat(AgentToolGuidance.ForScan(scan, [game], [], noOutput: true))
                .Concat(AgentToolGuidance.ForProject(true, ["parse-unhandled-scripts", "link-dialogue-voices"], []));
            game.PackageCoverage = [
                new() { Source = "failed.xp3", Format = "XP3" },
                new() { Source = "unknown.bin", Format = "待识别封包" }];
            foreach (var hint in hints.Concat(AgentToolGuidance.ForScan(scan, [game], AgentSourceRouting.FromScan(scan, [game]))))
            {
                var mcp = JsonSerializer.SerializeToElement(hint.Mcp, DataJson.LineOptions);
                var query = mcp.GetProperty("arguments").Deserialize<ToolQuery>(DataJson.LineOptions)!;
                var result = ToolSearch.Rank(query with { Semantic = false }, entries, CancellationToken.None);
                Require(result.Items.FirstOrDefault()?.Id == hint.Tool, $"Query {query.Query} failed to select {hint.Tool}.");
            }
        });
    }
}
