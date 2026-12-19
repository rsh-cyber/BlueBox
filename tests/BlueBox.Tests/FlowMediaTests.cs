using BlueBox.Core;
using System.IO;
using static Task029CliTests;

internal static class FlowMediaTests
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint="CreateHardLinkW", CharSet=System.Runtime.InteropServices.CharSet.Unicode)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr securityAttributes);

    internal static void Run(string root, Action<string,Action> test)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root,"probe-checks")).FullName;
        string Png(string name, byte[] bgra, int width = 3)
        {
            string path = Path.Combine(folder,name + ".png");
            File.WriteAllBytes(path,PgdPng.Encode(new() { Width=width,Height=bgra.Length/(width*4),Bgra=bgra }));
            return path;
        }
        test("Verification / batch ranges distinguish changed, missing, converted, selected and out-of-bounds declarations", () =>
        {
            var stage = Directory.CreateDirectory(Path.Combine(folder,"batch")).FullName;
            var sourceRoot = Directory.CreateDirectory(Path.Combine(folder,"original")).FullName;
            var destination = Directory.CreateDirectory(Path.Combine(stage,"audio")).FullName;
            string package = Path.Combine(sourceRoot,"test.bin");
            byte[] bytes = new byte[98_021];
            new Random(33).NextBytes(bytes);
            File.WriteAllBytes(package,bytes);
            string entry = Path.Combine(destination,"track.ogg");
            File.WriteAllBytes(entry,bytes[44..]);
            string manifest = Path.Combine(stage,"ingest-manifest.json");
            object Hint(bool? exact = null, long offset = 44, string source = "test.bin") => new
            {
                sourceKind = "derived", sourcePackage = source, sourceOffset = offset, sourceLength = bytes.Length - 44, byteExact = exact
            };
            void Write(Dictionary<string, object> assetHints) => File.WriteAllText(manifest,
                System.Text.Json.JsonSerializer.Serialize(new { schemaVersion = 1, sourceRoot, assetHints }));
            Write(new() { ["audio/track.ogg"] = Hint(), ["image.png"] = Hint(false), ["missing.wav"] = Hint(true) });
            string[] args = ["probe",stage,"--mode","ranges","--source-root",sourceRoot,"--quiet"];
            var old = Invoke(args);
            Expect(old,0);
            Require(old.Data.GetProperty("notApplicable").GetInt32()==1 && old.Data.GetProperty("unknown").GetInt32()==2 &&
                !old.Data.GetProperty("matches").GetBoolean(), "Unselected old entries or conversions should not be assumed byte exact.");
            var selected = Invoke([..args,"--select","audio/"]);
            Expect(selected,0);
            Require(selected.Data.GetProperty("matched").GetInt32()==1 && selected.Data.GetProperty("matches").GetBoolean(),
                "Explicit selection in a legacy manifest did not bind.");
            using var client = new Task031McpClient(root);
            client.Initialize();
            var m = client.Call("bluebox_probe",new{path=stage,mode="ranges",sourceRoot,select="audio/track.ogg"}).GetProperty("data");
            Require(m.GetProperty("matched").GetInt32()==1, "MCP batch did not verify the same exact file.");
            Write(new() { ["audio/track.ogg"] = Hint(true) });
            byte[] changed = bytes[44..];
            changed[65_537] ^= 1;
            File.WriteAllBytes(entry,changed);
            var mismatch = Invoke(args);
            Expect(mismatch,0);
            Require(mismatch.Data.GetProperty("items")[0].GetProperty("firstMismatch").GetInt64()==65537 &&
                mismatch.Data.GetProperty("different").GetInt32()==1,"First changed byte was not identified.");
            File.WriteAllBytes(entry,changed[..^1]);
            var shortFile = Invoke(args);
            Expect(shortFile,0);
            Require(shortFile.Data.GetProperty("items")[0].GetProperty("status").GetString()=="length-mismatch","Truncated file passed.");
            File.WriteAllBytes(entry,bytes[44..]);
            Write(new() { ["audio/track.ogg"] = Hint(true,45) });
            var invalid = Invoke(args);
            Expect(invalid,0);
            Require(!invalid.Data.GetProperty("matches").GetBoolean() && invalid.Data.GetProperty("unknown").GetInt32()==1,
                "An out-of-bounds interval was accepted.");
            Write(new() { ["audio/track.ogg"] = Hint(true,44,"../test.bin") });
            Require(Invoke(args).ExitCode!=0,"Escaping source reference was allowed.");
            Write(new() { ["audio/track.ogg"] = Hint(true) });
            Require(Invoke("probe",stage,"--mode","ranges","--source-root",stage).ExitCode!=0 &&
                Invoke("probe",stage,"--mode","ranges","--source-root",destination).ExitCode!=0 &&
                Invoke("probe",stage,"--mode","ranges","--source-root",Directory.CreateDirectory(Path.Combine(folder,"wrong")).FullName).ExitCode!=0 &&
                Invoke([..args,"--select","../test.bin"]).ExitCode!=0,
                "Self reference, wrong root or invalid selection was accepted.");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try
            {
                new AgentCommands(folder).Probe(stage,"ranges",token:cancelled.Token);
                throw new InvalidOperationException("Cancelled batch must never report a match.");
            }
            catch(OperationCanceledException) { }
        });
        test("Verification / ranges reject staging links and self evidence", () =>
        {
            var stage = Directory.CreateDirectory(Path.Combine(folder,"link-stage")).FullName;
            var sourceRoot = Directory.CreateDirectory(Path.Combine(folder,"link-game")).FullName;
            string file = Path.Combine(sourceRoot,"asset.bin");
            File.WriteAllBytes(file,[4,5,6,7]);
            string link = Path.Combine(stage,"outside");
            string alias = Path.Combine(stage,"alias.bin");
            void Write(string path)
            {
                var hint = new {sourceKind="derived", sourcePackage="asset.bin", byteExact=true, sourceOffset=0, sourceLength=4};
                var assetHints = new Dictionary<string,object> { [path] = hint };
                File.WriteAllText(Path.Combine(stage,"ingest-manifest.json"),
                    System.Text.Json.JsonSerializer.Serialize(new { schemaVersion=1, sourceRoot, assetHints }));
            }
            string[] args = ["probe",stage,"--mode","ranges","--source-root",sourceRoot,"--quiet"];
            try
            {
                if (OperatingSystem.IsWindows()) Task045EngineUpdateHardeningTests.CreateJunction(link, sourceRoot);
                else Directory.CreateSymbolicLink(link, sourceRoot);
                Write("outside/asset.bin");
                Require(Invoke(args).ExitCode!=0,"A directory link escaped staging.");
                if (OperatingSystem.IsWindows())
                {
                    Require(CreateHardLink(alias,file,IntPtr.Zero),"Could not create controlled self-reference.");
                    Write("alias.bin");
                    Require(Invoke(args).ExitCode!=0, "The source file cannot serve as its own witness.");
                }
            }
            finally
            {
                if (Directory.Exists(link)) Directory.Delete(link);
                if (File.Exists(alias)) File.Delete(alias);
            }
        });
        test("Verification / standalone and embedded WAV boundaries, false Ogg headers and trailing junk", () =>
        {
            byte[] wav = GameAudioPorts.MakeWave(new byte[264], 1, 8_000, 16);
            string file = Path.Combine(folder,"in-package.bin");
            File.WriteAllBytes(file,[1,2,3,..wav,4,5]);
            var sample = Invoke("probe",file,"--mode","audio","--offset","3","--quiet");
            Expect(sample,0);
            Require(sample.Data.GetProperty("verified").GetBoolean() && sample.Data.GetProperty("length").GetInt64()==wav.Length &&
                sample.Data.GetProperty("boundaryConfirmed").GetBoolean(), "Verified WAV boundary was not preserved.");
            File.WriteAllBytes(file,[..wav,4,5]);
            var trailing = Invoke("probe",file,"--mode","audio","--quiet");
            Expect(trailing,0);
            Require(!trailing.Data.GetProperty("verified").GetBoolean(),"Unaccounted trailing data in standalone WAV.");
            File.WriteAllBytes(file,wav);
            using var client = new Task031McpClient(root);
            client.Initialize();
            var m=client.Call("bluebox_probe",new{path=file,mode="audio"}).GetProperty("data");
            Require(m.GetProperty("verified").GetBoolean() && m.GetProperty("sha256").GetString()!.Length==64,
                "MCP standalone WAV was not verified.");
            foreach (var bytes in new[]{wav[..^2], "OggS\0\x02"u8.ToArray(), new byte[52]})
            {
                File.WriteAllBytes(file,bytes);
                var invalid=Invoke("probe",file,"--mode","audio","--quiet");
                Expect(invalid,0);
                Require(!invalid.Data.GetProperty("verified").GetBoolean() &&
                    !invalid.Data.GetProperty("boundaryConfirmed").GetBoolean(),"Malformed streams were trusted.");
            }
        });
        test("Verification / odd-width PNG detects swapped red and blue, lost alpha and dimension mismatch", () =>
        {
            byte[] pixels = [16,64,192,128, 32,48,32,255, 3,4,5,255, 1,2,20,64, 100,50,25,128, 7,8,9,255];
            string trusted = Png("reference",pixels);
            string candidate = Png("candidate",[192,64,16,255, 32,48,32,255, 3,4,5,255, 1,2,20,255, 100,50,25,128, 7,8,9,255]);
            var result = Invoke("probe",candidate,"--mode","pixels","--reference",trusted,"--quiet");
            Expect(result,0);
            Require(result.Data.GetProperty("redBlueSwappedPixels").GetInt32()==1 &&
                result.Data.GetProperty("alphaMismatchPixels").GetInt32()==2 &&
                result.Data.GetProperty("differentPixels").GetInt32()==2 &&
                !result.Data.GetProperty("matches").GetBoolean(),"Wrong pixel evidence");
            using var client = new Task031McpClient(root);
            client.Initialize();
            var exact = client.Call("bluebox_probe",new{path=Png("same",pixels),mode="pixels",reference=trusted}).GetProperty("data");
            Require(exact.GetProperty("matches").GetBoolean(),"MCP reference mismatch");
            var sizes = Invoke("probe",Png("wrong-size",pixels,2),"--mode","pixels","--reference",trusted,"--quiet");
            Expect(sizes,0);
            Require(sizes.Data.GetProperty("status").GetString()=="dimension-mismatch","Different shapes called identical");
            var unknown = Invoke("probe",candidate,"--mode","pixels","--quiet");
            Expect(unknown,0);
            Require(unknown.Data.GetProperty("status").GetString()=="unverified","No reference cannot confirm colors");
        });
        test("Verification / byte comparison crosses buffers, checks boundaries and rejects mixed options", () =>
        {
            byte[] bytes = new byte[131091];
            new Random(13).NextBytes(bytes);
            string source = Path.Combine(folder,"source.bin"), audio = Path.Combine(folder,"part.ogg");
            File.WriteAllBytes(source,bytes);
            File.WriteAllBytes(audio,bytes[17..]);
            var exact = Invoke("probe",audio,"--mode","range","--reference",source,"--offset","17","--quiet");
            Expect(exact,0);
            Require(exact.Data.GetProperty("matches").GetBoolean(),"Missing exact range match");
            using var client = new Task031McpClient(root);
            client.Initialize();
            var invalid = client.Request("tools/call", new { name="bluebox_probe", arguments=new { mode="range", path=audio, reference=source } });
            Require(invalid.TryGetProperty("error",out _),"MCP ignored missing offset");
            bytes[^1] ^= 1;
            File.WriteAllBytes(source,bytes);
            var diff = Invoke("probe",audio,"--mode","range","--reference",source,"--offset","17","--quiet");
            Expect(diff,0);
            Require(!diff.Data.GetProperty("matches").GetBoolean() && diff.Data.GetProperty("firstMismatch").GetInt64()==bytes.Length-18,
                "Last block mismatch not attributed");
            foreach (var args in new[] {new[]{"range","--reference",source,"--offset","18"},new[]{"range","--reference",source},
                new[]{"slice","--reference",source},new[]{"pixels","--offset","0"},new[]{"manifest","--anchor","head"}})
                Require(Invoke(["probe",audio,"--mode",..args,"--quiet"]).ExitCode!=0,"Invalid combination "+args[0]);
        });
        test("Verification / new official IDs do not orphan legacy local cards or backups", () =>
        {
            var state = Path.Combine(folder,"legacy");
            var library = new ToolLibrary(state);
            var card = new LibraryTool("ordinary","Old","legacy","local","python","usage",[],[],[],[],[]);
            library.Save(card,"# keep",0);
            var collision = card with { Id = "verify-range", Name = OfficialTools.Cards.Single(x=>x.Id=="verify-range").Name };
            using (var db = new ToolDatabase(Path.Combine(state,"Data","tool-library","local-tools.sqlite3"), false))
            {
                var json = System.Text.Json.JsonSerializer.Serialize(collision, DataJson.LineOptions);
                db.Execute("INSERT INTO tools(id,revision,metadata,script,previousMetadata,previousScript,pending) VALUES (?,?,?,?,?,?,1)",
                    collision.Id,2,json,"# current",json,"# backup");
            }
            var scan = library.Search(new ToolQuery("识别游戏入口", Extension:".xp3", InputKind:"file", Semantic:false));
            Require(scan.Items.All(x => x.Id != "scan" || x.Applicability != "direct"), "Single archive cannot be scanned like a directory");
            var found = library.Search(new ToolQuery(Source:"local",Semantic:false));
            var legacy = found.Items.Single(x=>x.Id!="ordinary");
            Require(found.Total==2 && legacy.Source=="local" && library.Get(legacy.Id) is {Script:"# current", HasBackup:true}
                && library.Get(collision.Id).Source=="official" && library.Get("ordinary").Script=="# keep"
                && File.ReadAllText(Path.Combine(state,"Data","tool-library","backups","verify-range.txt"))=="# backup",
                "Legacy collision prevented lookup or lost user data");
        });
        test("Verification / manifest preflight from both transports, no files changed", () =>
        {
            var staged = Directory.CreateDirectory(Path.Combine(folder,"staged")).FullName;
            File.Copy(Png("asset",[20,30,40,127],1),Path.Combine(staged,"test.png"));
            var check=Invoke("probe",staged,"--mode","manifest","--quiet");
            Expect(check,0);
            using var client = new Task031McpClient(root);
            client.Initialize();
            var m=client.Call("bluebox_probe",new{path=staged,mode="manifest"}).GetProperty("data");
            Require(check.Data.GetProperty("unmappedCandidates").GetInt32()==1 && m.GetProperty("candidateAssets").GetInt32()==1 &&
                Directory.EnumerateFileSystemEntries(staged).Count()==1,"Missing source evidence or wrote to staging");
        });
    }
}
