using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class R4CandidateTests
{
    internal static void Run(string root, Action<string,Action> test)
    {
        test("R4 retained unknown scripts stay actionable after categorization, without audio or inline text", () =>
        {
            var home=Directory.CreateDirectory(Path.Combine(root,"script-groups")).FullName;
            string stage=Directory.CreateDirectory(Path.Combine(home,"stage","scenario")).FullName;
            File.WriteAllBytes(Path.Combine(stage,"ctrl.xb"),[23,0,0,0,1,0,0,0,3,0,0,0,0,0,0,0,1,0]);
            File.WriteAllBytes(Path.Combine(stage,"rich.xb"),[23,0,0,0,1,0,0,0,.. "Page23"u8,9,0,0,0,.. "Good day!"u8,0,..new byte[96]]);
            File.WriteAllText(Path.Combine(stage,"refs.txt"),"abc.png\nxyz.png\n");
            var agent=new AgentCommands(home);
            var output=Path.Combine(home,"out");
            agent.Ingest(Path.GetDirectoryName(stage)!,output);
            var project=ProjectRepository.Open(output);
            foreach(var a in project.Assets) a.BrowseCategory="已分类";
            JsonElement Inspect()=>JsonSerializer.SerializeToElement(AgentProjectDiagnostics.Diagnose(project,3,default,home).Data,DataJson.LineOptions);
            var d=Inspect();
            Require(d.TryGetProperty("scriptRecovery",out var summary) && summary.GetProperty("candidates").GetInt32()==2 &&
                summary.GetProperty("unresolved").GetInt32()==2,"Two unknown originals should remain visible.");
            var action=d.GetProperty("recommendedActions").EnumerateArray().Single(x=>x.GetProperty("id").GetString()=="inspect-script-candidates");
            Require(action.GetProperty("count").GetInt32()==2 && summary.GetProperty("groups")[0].GetProperty("samples")[0].GetProperty("assetId").GetString()!.EndsWith("rich.xb") &&
                action.GetProperty("action").GetProperty("argv")[3].GetString()=="script" &&
                action.GetProperty("action").GetProperty("argv")[5].GetString()=="*.xb","Choose rich sample.");
            Require(d.GetProperty("dialogue").GetProperty("storyLines").GetInt32()==0,"Candidate counted as text.");
            var shortResult=Invoke(["diagnose",output,"--summary","--quiet"]);
            Expect(shortResult,2);
            var shortData=shortResult.Data;
            Require(shortData.GetProperty("scriptRecovery").GetProperty("candidates").GetInt32()==2 &&
                !shortData.GetProperty("classification").TryGetProperty("clusters",out _) &&
                shortData.GetProperty("recommendedActions")[0].GetProperty("id").GetString()=="inspect-script-candidates" &&
                shortData.GetProperty("toolHints").GetArrayLength()>0 && shortData.TryGetProperty("completion",out _),
                "Summary lost actionable findings");
            using var client = new Task031McpClient(root);
            client.Initialize();
            var mcp=client.Call("bluebox_diagnose",new {project=output,summary=true},exitCode:2).GetProperty("data");
            Require(mcp.GetProperty("recommendedActions").GetRawText()==shortData.GetProperty("recommendedActions").GetRawText(),
                "MCP summary lost script instructions");
            var media=Invoke(["diagnose",output,"--media-only","--summary","--quiet"]).Data;
            Require(media.GetProperty("scriptRecovery").GetProperty("candidates").GetInt32()==2 &&
                !media.GetProperty("recommendedActions").EnumerateArray().Any(a=>a.GetProperty("id").GetString()!.Contains("script")) &&
                !media.GetProperty("toolHints").EnumerateArray().Any(a=>a.GetProperty("reason").GetString()=="script-evidence"),
                "Media-only goal forced script work or deleted evidence");
            var path=project.Assets.Single(a=>a.Name.EndsWith("rich.xb")).RawPath;
            File.AppendAllText(path,"changed");
            var after=Inspect().GetProperty("scriptRecovery");
            Require(after.GetProperty("conflicts").GetInt32()>0,"Changed original accepted.");
        });
        test("R4 audio alone and reference lists do not imply missing scenario", () =>
        {
            var home=Directory.CreateDirectory(Path.Combine(root,"audio-no-script")).FullName;
            string stage=Directory.CreateDirectory(Path.Combine(home,"stage")).FullName;
            File.WriteAllBytes(Path.Combine(stage,"fx.wav"),GameAudioPorts.MakeWave(new byte[180],1,8000,16));
            File.WriteAllText(Path.Combine(stage,"refs.txt"),"xx.png\nyy.png\n");
            File.WriteAllBytes(Path.Combine(stage,"fake.scr"),new byte[64]);
            var agent=new AgentCommands(home);
            var output=Path.Combine(home,"out");
            agent.Ingest(stage,output);
            var d=JsonSerializer.SerializeToElement(agent.Diagnose(output).Data,DataJson.LineOptions);
            Require(!d.GetProperty("toolHints").EnumerateArray().Any(x=>x.GetProperty("reason").GetString()=="script-evidence"),
                "Missing dialogue inferred solely from audio.");
            Require(d.GetProperty("scriptRecovery").GetProperty("candidates").GetInt32()==0,"Suffix alone raised false positive.");
        });
    }
}
