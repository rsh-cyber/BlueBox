using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Task029CliTests;

internal static class R4ProbeTests
{
    internal static void Run(string root, Action<string,Action> test)
    {
        test("TASK-092 script probe filters a >32 MiB project before CLI and MCP pagination",
            () => LargeProject(Path.Combine(root, "large-script-index")));
        test("TASK-092 script probe rejects unsafe selected originals and oversized records during streaming",
            () => ProjectLimits(Path.Combine(root, "script-index-guards")));
        test("TASK-092 probe option conflicts name the allowed fields and applicable modes in both transports",
            () => OptionConflicts(root));
        test("Unknown script / inspect a bounded group without claiming dialogue", () =>
        {
            string stage = Directory.CreateDirectory(Path.Combine(root,"script-probe")).FullName;
            File.WriteAllBytes(Path.Combine(stage,"control.bin"), [7,0,0,0,1,0,2]);
            File.WriteAllBytes(Path.Combine(stage,"rich.dat"), [7,0,0,0,.. "Show33"u8,5,0,0,0,.. "Hello"u8,0]);
            var result = Invoke(["probe",stage,"--mode","script","--quiet"]);
            Expect(result,0);
            Require(result.Data.GetProperty("sampledFiles").GetInt32()==2 &&
                result.Data.GetProperty("verifiedDialogue").GetBoolean()==false,"No inferred dialogue from binary evidence.");
        });
        test("Unknown script / group samples expose positional evidence and contrast, MCP matches CLI", () =>
        {
            string group=Directory.CreateDirectory(Path.Combine(root,"script-group")).FullName;
            File.WriteAllBytes(Path.Combine(group,"control.bin"),[3,0,0,0,0,1,.. "CHANNEL2"u8,0,.. "Sound33 Sound33 Sound33"u8]);
            File.WriteAllBytes(Path.Combine(group,"empty.scr"),[3,0,0,0,.. "Page26"u8,0]);
            File.WriteAllBytes(Path.Combine(group,"complex.bin"),[3,0,0,0,.. "Page26"u8,0,5,0,0,0,.. "Hello"u8,0]);
            var result = Invoke(["probe",group,"--mode","script","--quiet"]);
            Expect(result,0);
            var g=result.Data.GetProperty("groups")[0];
            Require(g.GetProperty("representatives").GetArrayLength()==3 &&
                g.GetProperty("representatives")[0].GetProperty("file").GetString()=="complex.bin" &&
                g.GetProperty("representatives")[0].GetProperty("markers")[0].GetProperty("offset").GetInt64()==4 &&
                g.GetProperty("representatives")[1].GetProperty("file").GetString()=="empty.scr" &&
                g.GetProperty("representatives")[2].GetProperty("file").GetString()=="control.bin" &&
                g.GetProperty("markerFiles").GetInt32()==3 &&
                g.GetProperty("commonMarker").GetString()=="Page26" && g.GetProperty("commonMarkerFiles").GetInt32()==2 &&
                g.GetProperty("representatives")[0].GetProperty("frames").EnumerateArray()
                    .Any(f=>f.GetProperty("offset").GetInt64()==15 && f.GetProperty("length").GetInt32()==5),
                "Representative selection or record offsets were lost.");
            using var client=new Task031McpClient(root);
            client.Initialize();
            var d=client.Call("bluebox_probe",new{path=group,mode="script"}).GetProperty("data");
            Require(d.GetProperty("sourceId").GetString()==result.Data.GetProperty("sourceId").GetString() &&
                d.GetProperty("groups").GetRawText()==result.Data.GetProperty("groups").GetRawText(),"MCP and CLI evidence differs.");
            var filtered = Invoke(["probe",group,"--mode","script","--select","*.BIN"]);
            Expect(filtered,0);
            Require(filtered.Data.GetProperty("sampledFiles").GetInt32()==2,"A simple suffix selector must ignore other extensions.");
            Expect(Invoke(["probe",group,"--mode","script","--select","*.bin/*"]),1);
        });
        test("Unknown script / partial UTF-16 samples and cursor replay reject changed sources", () =>
        {
            string stage=Directory.CreateDirectory(Path.Combine(root,"script-budget")).FullName;
            string file=Path.Combine(stage,"01.txtdata");
            File.WriteAllBytes(file,[0xff,0xfe,.. Encoding.Unicode.GetBytes("ABC示例"),0,0,.. new byte[90]]);
            File.WriteAllBytes(Path.Combine(stage,"02.bin"),new byte[37]);
            string[] args=["probe",stage,"--mode","script","--quiet","--total-bytes","16","--sample-bytes","16"];
            var first=Invoke(args);
            Expect(first,0);
            var source=first.Data.GetProperty("sourceId").GetString()!;
            Require(first.Data.GetProperty("truncated").GetBoolean() &&
                first.Data.GetProperty("nextDetailSkip").GetInt32()==1 && first.Data.GetProperty("readBytes").GetInt32()==16 &&
                first.Data.GetRawText().Contains("utf-16le"),"Window, encoding or continuation evidence missing.");
            string[] again=[.. args,"--detail-skip","1","--source-id",source];
            var second=Invoke(again);
            Expect(second,0);
            Require(second.Data.GetProperty("items")[0].GetProperty("file").GetString()=="02.bin","Wrong continuation file.");
            File.AppendAllText(file,"changed");
            Expect(Invoke(again),1);
            Expect(Invoke([..args,"--offset","1"]),1);
            Expect(Invoke([..args,"--select","../"]),1);
            Expect(Invoke(["probe",file,"--mode","script","--total-bytes","1048577"]),1);
            Expect(Invoke(["probe",file,"--mode","script","--scan-bytes","10"]),1);
        });
        test("Unknown script / project input only inspects registered originals and respects hashes", () =>
        {
            string folder=Directory.CreateDirectory(Path.Combine(root,"script-bound")).FullName;
            File.WriteAllText(Path.Combine(folder,"bluebox.project.json"),"""{"schemaVersion":1}""");
            string path=Path.Combine(folder,"source.bin");
            File.WriteAllText(path,"Control37");
            File.WriteAllText(Path.Combine(folder,"noise.bin"),"DO_NOT_READ");
            var index = new {id="member/source.bin",rawPath=path,kind="other",sha256=Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))};
            File.WriteAllText(Path.Combine(folder,"assets.jsonl"),System.Text.Json.JsonSerializer.Serialize(index));
            string[] args=["probe",folder,"--mode","script"];
            var r=Invoke(args);
            Expect(r,0);
            Require(r.Data.GetProperty("sampledFiles").GetInt32()==1 && !r.Data.GetRawText().Contains("noise.bin"),"Project inventory leaked unrelated files.");
            File.AppendAllText(path,"x");
            Expect(Invoke(args),3);
        });
        test("Unknown script / bounded CP932 and UTF-8 spans are hints only and contain no recovered lines", () =>
        {
            string path = Path.Combine(root,"two-encodings.bin");
            File.WriteAllBytes(path,[0x82,0xa0,0x82,0xa2,0x82,0xa4,0, .. "対照文字"u8,0]);
            var r=Invoke(["probe",path,"--mode","script"]);
            Expect(r,0);
            var json=r.Data.GetRawText();
            Require(r.Data.GetProperty("sampleBytes").GetInt32()==4096 &&
                json.Contains("cp932") && json.Contains("utf-8") && !json.Contains("対照文字") &&
                !r.Data.GetProperty("verifiedDialogue").GetBoolean(),"Character evidence was omitted or promoted to dialogue.");
        });
    }

    private static string CreateProject(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "bluebox.project.json"), """{"schemaVersion":1}""");
        return Path.Combine(folder, "assets.jsonl");
    }

    private static void LargeProject(string folder)
    {
        string index = CreateProject(folder);
        string Script(string name)
        {
            var data = Encoding.UTF8.GetBytes("Page26-012345678");
            File.WriteAllBytes(Path.Combine(folder, name), data);
            return JsonSerializer.Serialize(new { id = "main/" + name, name, rawPath = name,
                kind = "script", sha256 = Convert.ToHexString(SHA256.HashData(data)) });
        }

        const int images = 22_000;
        using (var writer = new StreamWriter(index, false, new UTF8Encoding(true)))
        {
            string padding = new('x', 1536);
            writer.WriteLine(Script("c.scn"));
            for (int i = 0; i < images; i++)
                writer.WriteLine(JsonSerializer.Serialize(new { id = $"img-{i}.png", kind = "image", padding }));
            writer.WriteLine();
            writer.WriteLine("""{"id":"other.bin","kind":"other","rawPath":"absent.bin"}""");
            writer.WriteLine("""{"id":"copy.scn","kind":"script","sourceBinding":{"kind":"derived"},"rawPath":"ignored.scn"}""");
            writer.WriteLine(Script("b.SCN"));
            writer.Write(Script("a.scn"));
        }
        long bytes = new FileInfo(index).Length;
        Require(bytes > 32 * 1024 * 1024, "Fixture did not cross the former manifest limit.");
        string[] args = ["probe", folder, "--mode", "script", "--select", "*.scn", "--sample-bytes", "16",
            "--total-bytes", "32", "--quiet"];
        var first = Invoke(args);
        Expect(first, 0);
        var page = first.Data;
        Require(page.GetProperty("scannedAssets").GetInt32() == images + 5 &&
            page.GetProperty("matchedAssets").GetInt32() == 3 && page.GetProperty("selectedFiles").GetInt32() == 3 &&
            page.GetProperty("truncated").GetBoolean() && page.GetProperty("nextDetailSkip").GetInt32() == 2 &&
            page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("file").GetString())
                .SequenceEqual(["main/a.scn", "main/b.SCN"]), "Filtered inventory or first page is incorrect.");
        string sourceId = page.GetProperty("sourceId").GetString()!;
        using var client = new Task031McpClient(folder);
        client.Initialize();
        var last = client.Call("bluebox_probe", new { path = folder, mode = "script", select = "*.scn",
            sourceId, detailSkip = 2, sampleBytes = 16, totalBytes = 32 }).GetProperty("data");
        Require(last.GetProperty("scannedAssets").GetInt32() == images + 5 &&
            last.GetProperty("matchedAssets").GetInt32() == 3 && !last.GetProperty("truncated").GetBoolean() &&
            last.GetProperty("nextDetailSkip").ValueKind == JsonValueKind.Null &&
            last.GetProperty("items").EnumerateArray().Single().GetProperty("file").GetString() == "main/c.scn" &&
            new FileInfo(index).Length == bytes, "MCP page used raw row numbers or changed the source.");
        Console.WriteLine($"TASK-092 ScriptProbe bytes={bytes} scanned={images + 5} matched=3 pages=2+1");
        File.AppendAllText(index, "\n" + Script("d.scn"));
        Expect(Invoke([..args, "--detail-skip", "2", "--source-id", sourceId]), 1);
    }

    private static void ProjectLimits(string folder)
    {
        string index = CreateProject(folder);
        string[] args = ["probe", folder, "--mode", "script", "--select", "*.scn"];
        File.WriteAllText(index, JsonSerializer.Serialize(new { id = "escape.scn", rawPath = "../escape.scn",
            kind = "script", sha256 = new string('0', 64) }));
        var unsafePath = Invoke(args);
        Expect(unsafePath, 1);
        Require(unsafePath.Json.GetProperty("error").GetProperty("message").GetString()!.Contains("路径"),
            "A project path traversal must fail before opening a sample.");
        File.WriteAllText(index, JsonSerializer.Serialize(new { kind = "image", padding = new string('x', 1024 * 1024) }));
        var oversized = Invoke(args);
        Expect(oversized, 3);
        Require(oversized.Json.GetProperty("error").GetProperty("message").GetString()!.Contains("单条资产"),
            "Oversized nonmatching record escaped the streaming limit.");
    }

    private static void OptionConflicts(string root)
    {
        const string secret = "unused-argument-value";
        var cli = Invoke(["probe", root, "--mode", "manifest", "--source-root", secret]);
        Expect(cli, 1);
        string message = cli.Json.GetProperty("error").GetProperty("message").GetString()!;
        Require(message.Contains("manifest") && message.Contains("--source-root") && message.Contains("ranges") &&
            message.Contains("--mode") && message.Contains("path") && !message.Contains(secret), message);
        using var client = new Task031McpClient(root);
        client.Initialize();
        string Error(object arguments)
        {
            var error = client.Request("tools/call", new { name = "bluebox_probe", arguments }).GetProperty("error");
            Require(error.GetProperty("code").GetInt32() == -32602, "Conflicts must fail before Core dispatch.");
            return error.GetProperty("message").GetString()!;
        }
        string manifest = Error(new { path = root, mode = "manifest", sourceRoot = secret });
        Require(manifest.Contains("manifest") && manifest.Contains("sourceRoot") && manifest.Contains("ranges") &&
            manifest.Contains("path") && manifest.Contains("mode") && !manifest.Contains(secret), manifest);
        string script = Error(new { path = root, mode = "script", scanBytes = 1024 });
        Require(script.Contains("script") && script.Contains("scanBytes") && script.Contains("signatures") &&
            script.Contains("detailSkip") && script.Contains("select") && script.Contains("sourceId"), script);
        string flag = Error(new { path = root, mode = "manifest", structHint = false });
        Require(flag.Contains("structHint") && flag.Contains("slice"), flag);
    }
}
