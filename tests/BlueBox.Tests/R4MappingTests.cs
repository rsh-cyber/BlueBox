using System.IO;
using System.Security.Cryptography;
using System.Text;
using BlueBox.Core;
using static Task029CliTests;

internal static class R4MappingTests
{
    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static readonly byte[] Sample = [0, 1, .. "He"u8, 0, .. "llo"u8, 0, .. "Hello"u8, 0, .. "End"u8];

    private static ScriptSpan Part(int offset, int length) => new(offset, length, Hash(Sample.AsSpan(offset, length)));

    private static ScriptMap CreateMap(string path, string witness = "lines.txt")
    {
        File.WriteAllText(Path.Combine(path, witness), "Hello\nHello\n");
        return new("scene.bin", Hash(Sample), witness, SafeFiles.HashFile(Path.Combine(path, witness)),
            new string('a', 64), "expanded", "utf-8", [
                new(1, "message", "Hello", [Part(2,2), Part(5,3)]),
                new(2, "choice", "Hello", [Part(9,5)])
            ]);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or IOException) { return; }
        throw new InvalidOperationException("Invalid mapping accepted");
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        test("R4 script maps register readable fragments and retain separate evidence", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "r4-map-first")).FullName;
            string stage = Directory.CreateDirectory(Path.Combine(home, "stage")).FullName;
            string output = Path.Combine(home, "project");
            File.WriteAllBytes(Path.Combine(stage, "scene.bin"), Sample);
            var map = CreateMap(stage);
            DataJson.Save(Path.Combine(stage,"ingest-manifest.json"),new { schemaVersion = 1, scriptMaps = new[] {map} });
            var result = Invoke(["probe",stage,"--mode","script-map","--quiet"]);
            Expect(result,0);
            using var client = new Task031McpClient(root);
            client.Initialize();
            var mcp = client.Call("bluebox_probe",new {path=stage,mode="script-map"}).GetProperty("data");
            Require(result.Data.GetProperty("review").GetProperty("byteDecoded").GetInt32() == 2 &&
                mcp.GetProperty("review").GetRawText() == result.Data.GetProperty("review").GetRawText(),
                "CLI and MCP script-map check results differ");
            new AgentCommands(home).Ingest(stage,output);
            var project = ProjectRepository.Open(output);
            Require(project.Lines.Count == 2 && project.Lines[0].Original == "Hello" && project.Lines[1].Kind == "choice" &&
                    project.Lines[0].ScriptOffset == 2 && project.Lines[1].ScriptOffset == 9 &&
                    project.Document.CoExtraction?.ScriptMaps?.Single().Entries[0].Spans.Length == 2, "Mapped text was not registered");
            Require(ScriptWitnessAudit.Evaluate(project, default) is { State: "needs-review",
                BinaryMappings: { State:"mapped", ByteDecoded:2, IndependentlyReproduced:false, Messages:1, Choices:1 } },
                "Reopening a mapped project claimed independent verification or lost data");
            var recovery = Invoke(["diagnose",output,"--quiet"]).Data.GetProperty("scriptRecovery");
            Require(recovery.GetProperty("state").GetString()=="partial" && recovery.GetProperty("mappedFiles").GetInt32()==1 &&
                recovery.GetProperty("staticFragments").GetInt32()==2 && recovery.GetProperty("unresolved").GetInt32()==1 &&
                recovery.GetProperty("unmappedFiles").GetInt32()==0,"Partial byte mapping disappeared or completed a whole file");
            project.Lines[0].SourceScope = "other.bin";
            Require(ScriptWitnessAudit.Evaluate(project, default).BinaryMappings?.State == "conflict", "Wrong source identity accepted");
            project.Lines[0].SourceScope = map.SourceScript;
            string file = project.Assets.Single(a => a.Name == map.SourceScript).RawPath;
            File.WriteAllBytes(file, [0, 1, 2]);
            Require(ScriptWitnessAudit.Evaluate(project, default).BinaryMappings?.State == "conflict", "Changed source accepted");
        });

        test("R4 script map probe rejects fake text, hash, location, order, recursion and traversal", () =>
        {
            string stage = Directory.CreateDirectory(Path.Combine(root, "r4-map-negative")).FullName;
            File.WriteAllBytes(Path.Combine(stage, "scene.bin"), Sample);
            string manifest = Path.Combine(stage,"ingest-manifest.json");
            var valid = CreateMap(stage);
            var first = valid.Entries[0];
            foreach (var bad in new[] {
                valid with { SourceSha256 = new string('0', 64) },
                valid with { WitnessSha256 = new string('1', 64) },
                valid with { ParserSha256 = "unknown" },
                valid with { OffsetBasis = "container" },
                valid with { WitnessScript = "scene.bin", WitnessSha256 = valid.SourceSha256 },
                valid with { SourceScript = "../scene.bin" },
                valid with { Entries = [first with { SourceLine = 2 }, valid.Entries[1]] },
                valid with { Entries = [first with { Text = "Altered" }, valid.Entries[1]] },
                valid with { Entries = [first with { Spans = [new(int.MaxValue, 1, first.Spans[0].Sha256)] }, valid.Entries[1]] },
                valid with { Entries = [first with { Spans = [Part(5,3), Part(2,2)] }, valid.Entries[1]] },
                valid with { Entries = [first with { Spans = [Part(2,5)] }, valid.Entries[1]] },
                valid with { Entries = [first, first with { SourceLine = 2 }] },
                valid with { Entries = [first] },
                valid with { Entries = [first with { Spans = [Part(2,2) with { Sha256 = new string('0',64) }] }, valid.Entries[1]] }
            })
            {
                DataJson.Save(manifest, new {schemaVersion = 1, scriptMaps = new[]{bad}});
                Reject(() => ScriptMapAudit.Probe(stage, default));
            }
            DataJson.Save(manifest,new {schemaVersion=1, scriptMaps=new[]{valid}, ignore=new[]{"scene.bin"}});
            Reject(() => ScriptMapAudit.Probe(stage,default));
            DataJson.Save(manifest,new {schemaVersion=1,scriptMaps=new[]{valid},
                assetHints=new Dictionary<string,object>{{valid.WitnessScript,new {textRole="reference-list"}}}});
            Reject(() => ScriptMapAudit.Probe(stage,default));
            var report = "{\"schemaVersion\":1,\"files\":[\"Hello\"]}"u8.ToArray();
            File.WriteAllBytes(Path.Combine(stage,valid.SourceScript),report);
            File.WriteAllText(Path.Combine(stage,valid.WitnessScript),"Hello");
            int offset = report.AsSpan().IndexOf("Hello"u8);
            var forged = valid with { SourceSha256=Hash(report), WitnessSha256=Hash("Hello"u8),
                Entries=[new(1,"message","Hello",[new(offset,5,Hash("Hello"u8))])] };
            DataJson.Save(manifest,new {schemaVersion=1,scriptMaps=new[]{forged}});
            Reject(() => ScriptMapAudit.Probe(stage,default));
            Reject(() => new AgentCommands(root).Ingest(stage, Path.Combine(root,"r4-fake-report")));
            Require(Directory.GetFiles(stage).Length == 3, "Probe wrote files");
        });

        test("R4 script maps only swap complete words on explicitly tagged spans after hashing raw bytes", () =>
        {
            string stage=Directory.CreateDirectory(Path.Combine(root,"r4-words")).FullName;
            string manifest=Path.Combine(stage,"ingest-manifest.json");
            byte[] raw = [0,1,2,0,.. Encoding.BigEndianUnicode.GetBytes("文字"),0,0];
            File.WriteAllBytes(Path.Combine(stage,"words.bin"),raw);
            File.WriteAllText(Path.Combine(stage,"lines.txt"),"文字\n");
            void Prepare(bool swap16,int length=4) => DataJson.Save(manifest,new { schemaVersion=1,
                scriptMaps=new[]{new { sourceScript="words.bin", sourceSha256=Hash(raw), witnessScript="lines.txt",
                    witnessSha256=SafeFiles.HashFile(Path.Combine(stage,"lines.txt")), parserSha256=new string('b',64),
                    offsetBasis="expanded", encoding="utf-16le", entries=new[]{new {sourceLine=1,kind="message",text="文字",
                    spans=new[]{new {offset=4,length,sha256=Hash(raw.AsSpan(4,length)),swap16}}}} }} });
            Prepare(false);
            Reject(()=>ScriptMapAudit.Probe(stage,default));
            Prepare(true,3);
            Reject(()=>ScriptMapAudit.Probe(stage,default));
            Prepare(true);
            ScriptMapAudit.Probe(stage,default);
        });

        test("R4 map-only external statements cannot certify dialogue or use metadata", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "r4-map-claims")).FullName;
            string stage = Directory.CreateDirectory(Path.Combine(home, "stage")).FullName;
            string output = Path.Combine(home,"out");
            File.WriteAllBytes(Path.Combine(stage, "scene.bin"), Sample);
            var map = CreateMap(stage) with { Encoding = "external" };
            string manifest = Path.Combine(stage, "ingest-manifest.json");
            DataJson.Save(manifest,new {schemaVersion = 1, scriptMaps = new[]{map}});
            new AgentCommands(home).Ingest(stage, output);
            var saved = ProjectRepository.Open(output);
            Require(saved.Lines.Count == 2 && saved.Lines.All(l => !l.IsStoryText) &&
                ScriptWitnessAudit.Evaluate(saved, default).BinaryMappings is { ExternalOnly: 2, ByteDecoded:0, IndependentlyReproduced:false },
                "Unverified glyph reading counted as confirmed story");
            string witness = Path.Combine(stage, map.WitnessScript);
            File.WriteAllText(witness,"bg.png\noptions.png\n");
            map = map with { WitnessSha256 = SafeFiles.HashFile(witness), Entries = [
                map.Entries[0] with { Text = "bg.png" }, map.Entries[1] with { Text = "options.png" }] };
            DataJson.Save(manifest, new {schemaVersion = 1, scriptMaps = new[]{map}});
            Reject(() => ScriptMapAudit.Probe(stage,default));
            Reject(() => new AgentCommands(home).Ingest(stage, Path.Combine(home, "fake")));
        });

        test("R4 script maps read multibyte records, preserve control rows and do not reorder translations", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "r4-map-unicode")).FullName;
            string stage = Directory.CreateDirectory(Path.Combine(home, "stage")).FullName;
            string output = Path.Combine(home,"out");
            byte[] cp = DataJson.Japanese.GetBytes("文字");
            byte[] wide = Encoding.Unicode.GetBytes("可读");
            ScriptMap Make(string file, string encoding, byte[] payload, string text)
            {
                string src = file + ".bin", dst = file + ".txt";
                byte[] all = [0, 0, ..payload, 0xFF];
                File.WriteAllBytes(Path.Combine(stage,src),all);
                File.WriteAllText(Path.Combine(stage,dst),"[page]\n"+text);
                return new(src,Hash(all),dst,SafeFiles.HashFile(Path.Combine(stage,dst)),new string('c',64),
                    "expanded",encoding,[new(1,"page","[page]",[new(0,2,Hash([0,0]))]),
                    new(2,"message",text,[new(2,payload.Length,Hash(payload))])]);
            }
            ScriptMap[] maps = [Make("first","cp932",cp,"文字"),Make("second","utf-16le",wide,"可读")];
            DataJson.Save(Path.Combine(stage,"ingest-manifest.json"),new {schemaVersion = 1, scriptMaps = maps});
            new AgentCommands(home).Ingest(stage, output);
            var saved = ProjectRepository.Open(output);
            Require(saved.Lines.Count == 2 && saved.Lines[1].Original == "可读" && saved.Lines[0].SourceLine == 2 &&
                ScriptWitnessAudit.Evaluate(saved, default).BinaryMappings is {Sources:2, ByteDecoded:2, OtherRecords:2},
                "Control records or multibyte decoding lost");
        });

        test("R4 script map patch appends, preserves witnesses, rejects overlap and rolls back cleanly", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(root, "r4-map-patch")).FullName;
            string stage = Directory.CreateDirectory(Path.Combine(home, "stage")).FullName;
            string patch = Directory.CreateDirectory(Path.Combine(home, "patch")).FullName;
            string output = Path.Combine(home,"out");
            var agent = new AgentCommands(home);
            File.WriteAllBytes(Path.Combine(stage, "scene.bin"), Sample);
            foreach (string path in new[]{"prior.txt","second.txt"}) File.WriteAllText(Path.Combine(stage,path),"Existing\n");
            ScriptWitness Rule(string id) => new(id,[new("message", "^(?<text>.+)$")]);
            DataJson.Save(Path.Combine(stage,"ingest-manifest.json"),new {schemaVersion = 1,
                scriptWitnesses = new[]{Rule("prior.txt")}, dialogue = new[]{new{sourceScript="prior.txt", sourceLine=1, original="Existing"}} });
            agent.Ingest(stage, output);
            string manifest = Path.Combine(patch, "patch-manifest.json");
            var map = CreateMap(patch);
            DataJson.Save(manifest, new {schemaVersion=1, scriptMaps=new[]{map}, addAssets = new[]{new{path=map.WitnessScript}},
                scriptWitnesses = new[]{Rule("second.txt")}});
            var result = CoExtractionPatchService.Patch(output, patch, home);
            Require(result.AddedDialogue == 2 && result.AddedAssets == 1, "Patch did not append records");
            var saved = ProjectRepository.Open(output);
            Require(saved.Lines.Count == 3 && saved.Document.CoExtraction?.ScriptWitnesses?.Length == 2 &&
                ScriptWitnessAudit.Evaluate(saved, default).BinaryMappings?.State == "mapped", "Lost mapped or existing evidence");
            Reject(() => CoExtractionPatchService.Patch(output,patch,home));
            Require(ProjectRepository.Open(output).Lines.Count == 3, "Replay duplicated records");
            string reapply = File.ReadAllText(manifest);
            DataJson.Save(manifest,new {schemaVersion=1, addDialogue = new[]{new{sourceScript=map.WitnessScript,
                sourceLine=1, original="Hello", kind="dialogue"}}});
            var duplicate = CoExtractionPatchService.Patch(output,patch,home);
            Require(duplicate.AddedDialogue == 0 && duplicate.SnapshotId.Length == 0 &&
                ProjectRepository.Open(output).Lines.Count == 3, "Replayed mapped witness via ordinary patch");
            File.WriteAllText(manifest, reapply);
            CoExtractionPatchService.Rollback(output,result.SnapshotId,home);
            var restored = ProjectRepository.Open(output);
            Require(restored.Lines.Count == 1 && restored.Lines.Single().Original == "Existing" &&
                restored.Document.CoExtraction is {ScriptWitnesses.Length:1, ScriptMaps:null} && restored.Assets.Count == 3,
                "Rollback lost the original project state");
            Require(CoExtractionPatchService.Patch(output,patch,home).AddedDialogue == 2, "Replay after rollback failed");
        });
    }
}

