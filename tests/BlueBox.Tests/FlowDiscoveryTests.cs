using BlueBox.Core;
using System.IO;
using System.Text.Json;
using static Task029CliTests;

internal static class FlowDiscoveryTests
{
    internal static void Run(string root, Action<string,Action> test)
    {
        var portable = Path.Combine(root, "reviewer's kit");
        var blind = new BlindRoundPaths(portable);
        var scan = new ScanResult { SelectedFolder = Path.Combine(root, "unknown") };
        test("Discovery / blind unknown has terminal fallback before intake and no historical sources", () =>
        {
            var text = AgentWorkspaceBrief.FromScan(root, scan, null, null, blind).Text;
            Require(text.Contains("tool-library search --source official") && text.Contains("bluebox_tool_search") &&
                text.Contains("tool-library get") && text.Contains("reviewer''s kit") &&
                !text.Contains("bluebox_compatibility_search") && !text.Contains("bluebox_tool_manage") &&
                !text.Contains("先查「本机引擎」") && text.Contains("本轮新方案") &&
                text.IndexOf("tool-library search", StringComparison.Ordinal) < text.IndexOf("bluebox_ingest", StringComparison.Ordinal),
                "Discovery missing from blind scan or leaked historical tools.");
        });
        test("Discovery / normal unknown retains both terminals and authorized local tools", () =>
        {
            var text = AgentWorkspaceBrief.FromScan(root, scan, null, null,null).Text;
            Require(text.Contains("tool-library search") && text.Contains("bluebox_tool_search") &&
                text.Contains("bluebox_tool_manage") && text.Contains("bluebox_compatibility_search"), "Missing ordinary discovery");
        });
        test("Discovery / diagnose suggests patch on gaps only, wrong builds stop before the guide", () =>
        {
            var runtime = ExtractionSource.CurrentRuntime with { BlindTest = true, CoreSha256 = new string('a',64) };
            string Brief(ExtractionRuntime? current, bool missing) => AgentWorkspaceBrief.FromDiagnosis(root, root,
                new AgentResult(new {
                    extractionSource = new ExtractionSource("ingest", [runtime]), packages = new { totalPackages = 0 },
                    classification = new { pendingAssets = 0 }, dialogue = new { lines = 0, namedLines = 0, distinctSpeakers = 0, voiceLinks = 0 },
                    recommendedActions = new[] { new { id = "verify", count = 1, description = "verify" } }.Take(missing ? 1 : 0)
                }), current).Text;
            Require(Brief(null, true).Contains("tool-library get patch") && Brief(runtime,true).Contains("--source official") &&
                !Brief(null, false).Contains("tool-library search") && !Brief(runtime,false).Contains("tool-library search"),
                "Wrong diagnostic routing");
            string stop = Brief(runtime with { CoreSha256 = new string('b',64) }, true);
            Require(stop.Contains("重新扫描") && !stop.Contains("tool-library") &&
                !AgentWorkspaceBrief.ToolGuide(portable,true).Contains("bluebox_tool_manage"),"Wrong build or guide scope");
        });
        test("Discovery / capabilities and terminal search run without MCP configuration", () =>
        {
            var result = Invoke("capabilities", "--summary", "--quiet");
            Expect(result,0);
            Require(result.Data.TryGetProperty("toolLibrary",out var library) && library.GetProperty("cli").GetString()!.Contains("tool-library search"),
                "No CLI discovery in short capabilities");
            var query = Invoke("tool-library","search","--query","查找文件签名","--source","official","--no-semantic","--quiet");
            Expect(query,0);
            var candidate = query.Data.GetProperty("items")[0].GetProperty("id").GetString()!;
            Require(candidate == "probe" && Invoke("tool-library","get",candidate,"--quiet").Data.GetProperty("tool")
                .GetProperty("usage").GetString()!.Contains("probe"), "CLI lookup failed");
        });
        test("Discovery / blind mode cannot retrieve or mutate seeded tools, including by ID or MCP", () =>
        {
            var cli = Task032WorkspaceTests.CopyCli(portable);
            var state = Directory.CreateDirectory(blind.State).FullName;
            var tool = new LibraryTool("stale-tool","History tool","test","unrelated","python","usage",[],[],[],[],[]);
            var db = new ToolLibrary(state);
            db.Save(tool,"# private-record",0);
            File.WriteAllText(Path.Combine(portable,BlindTestMode.MarkerFileName),BlindTestMode.MarkerValue);
            var list = InvokeFrom(cli,"tool-library","list","--quiet");
            Expect(list,0);
            Require(list.Data.GetProperty("items").EnumerateArray().All(x=>x.GetProperty("source").GetString()=="official"),"Local list leaked");
            var change = Path.Combine(root,"change.json");
            DataJson.Save(change,new{action="delete",id=tool.Id,expectedRevision=1});
            foreach (var args in new[]{ new[]{"tool-library","get",tool.Id}, new[]{"tool-library","manage",change},
                new[]{"compatibility","search","--query","BISHOP"}, new[]{"tool-library","get","local~verify-range"},
                new[]{"local-engine","list"}, new[]{"local-engine","list","--portable-root",root} })
            {
                var reply = InvokeFrom(cli,[..args,"--quiet"]);
                Require(reply.ExitCode!=0 && !reply.Json.ToString().Contains("private-record"),"Blind bypass "+args[1]);
            }
            using var client = new Task031McpClient(root, executable:cli);
            client.Initialize();
            var blocked = client.Request("tools/call", new { name="bluebox_tool_get", arguments=new {id=tool.Id}});
            Require(!blocked.ToString().Contains("private-record") && (blocked.TryGetProperty("error",out _) ||
                blocked.GetProperty("result").GetProperty("isError").GetBoolean()), "MCP leaked a local tool.");
            Require(client.Call("bluebox_tool_get",new{id="probe"}).GetProperty("data").GetProperty("source").GetString()=="official"
                && db.Get(tool.Id).Revision==1,"official lookup or local revision changed");
        });
    }
}
