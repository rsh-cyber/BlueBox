using System.IO;
using BlueBox.Core;
using static Task029CliTests;

internal static class R4MediaTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string home = Directory.CreateDirectory(Path.Combine(root, "r4-media")).FullName;
        test("Media4 / external evidence rejects inline JSON without echoing script contents", () =>
        {
            var result = Invoke("--receipts", Path.Combine(home,"logs"), "workspace", "--record-external",
                """{"body":"PRIVATE_INLINE_SENTINEL"}""", "--quiet");
            Require(result.ExitCode != 0 && !result.Json.ToString().Contains("PRIVATE_INLINE_SENTINEL") &&
                !result.Stderr.Contains("PRIVATE_INLINE_SENTINEL") && result.Json.ToString().Contains("文件路径"),
                "Inline JSON echoed or missing file path instruction.");
            var summary=File.ReadAllText(Path.Combine(home,"logs","00000001.summary.json"));
            Require(summary.Contains("failed") && !summary.Contains("PRIVATE_INLINE_SENTINEL"),
                "A malformed statement should leave a failed, redacted receipt.");
        });
        test("Media4 / record external hashes and intended task without confusing reports with proof", () =>
        {
            var json=Path.Combine(home,"statement.json");
            var receipts=Path.Combine(home,"reports");
            string a=new('A',64),b=new('b',64),c=new('C',64);
            DataJson.Save(json,new { scriptSha256=a,status="completed",elapsedMs=3000,hostExitCode=0,
                executionKind="file",purpose="decode",dependencySha256=new[]{b,c},inputSha256=new[]{a},outputsSha256=new[]{c} });
            var run=Invoke("--receipts",receipts,"workspace","--record-external",json,"--quiet");
            Expect(run,0);
            Require(!run.Data.GetProperty("independentlyVerified").GetBoolean() &&
                run.Data.GetProperty("statement").GetProperty("dependencySha256").GetArrayLength()==2 &&
                run.Data.GetProperty("statement").GetProperty("purpose").GetString()=="decode","Statement missing hashes or authority.");
            var summary=File.ReadAllText(Path.Combine(receipts,"00000001.summary.json"));
            Require(summary.Contains("self-reported") && summary.Contains("external-script") && summary.Contains(a),
                "Receipt did not retain a self-reported script fingerprint.");
            DataJson.Save(json,new { scriptSha256=a,status="unknown",elapsedMs=100,executionKind="interactive",
                stopReason="timeout",purpose="verify" });
            var next=Invoke("--receipts",receipts,"workspace","--record-external",json,"--quiet");
            Expect(next,0);
            Require(next.Data.GetProperty("status").GetString()=="unknown", "Incomplete observation treated as complete.");
            foreach(var deps in new[] {new[]{"PRIVATE_TOKEN"}, new[]{b,b.ToUpperInvariant()}, Enumerable.Repeat(c,17).ToArray()})
            {
                DataJson.Save(json,new {scriptSha256=a,status="completed",elapsedMs=3,hostExitCode=0,dependencySha256=deps});
                var rejected=Invoke("--receipts",receipts,"workspace","--record-external",json,"--quiet");
                Require(rejected.ExitCode!=0 && !rejected.Json.ToString().Contains("PRIVATE_TOKEN"),"Unsafe or repeated dependencies accepted.");
            }
        });
        test("Media4 / alpha-only, color-only, mixed and size differences retain independent status",() =>
        {
            var game=Directory.CreateDirectory(Path.Combine(home,"game")).FullName;
            var stage=Directory.CreateDirectory(Path.Combine(home,"stage")).FullName;
            File.WriteAllBytes(Path.Combine(game,"sample.bin"),new byte[128]);
            static byte[] Image(byte b,byte a,int width=1) => PgdPng.Encode(new(){Width=width,Height=1,
                Bgra=Enumerable.Repeat(new byte[]{b,20,30,a},width).SelectMany(x=>x).ToArray()});
            var reference=Path.Combine(game,"capture.png");
            File.WriteAllBytes(reference,Image(10,255));
            var hints=new Dictionary<string,object>();
            foreach(var (i,diff,bytes) in new[] {
                (1,"none",Image(10,255)), (2,"alpha-only",Image(10,0)), (3,"color-only",Image(14,255)),
                (4,"color-and-alpha",Image(14,15)),(5,"dimensions",Image(10,255,2)),(6,"unverified",Image(10,255))})
            {
                string name=$"{i}.png";
                string path=Path.Combine(stage,name);
                File.WriteAllBytes(path,bytes);
                var sample=AgentMediaVerification.Probe(path,"pixels",i==6?null:reference,0,default);
                var proof=System.Text.Json.JsonSerializer.SerializeToElement(sample.Data,DataJson.LineOptions);
                Require(proof.GetProperty("difference").GetString()==diff,"Wrong difference " + i);
                if (i==2)
                {
                    var point=proof.GetProperty("firstAlphaMismatch");
                    Require(point.GetProperty("x").GetInt32()==0 && point.GetProperty("y").GetInt32()==0 &&
                        point.GetProperty("alpha").GetByte()==0 && point.GetProperty("referenceAlpha").GetByte()==255,
                        "Missing first alpha discrepancy.");
                }
                hints[name]=new{sourcePackage="sample.bin",sourceKind="derived",
                    imageEvidence=new {frameGroup="asset-1",frameIndex=i,frameCount=7,dimensionsSource="header",
                        alphaSource=i==2?"header-color-key":"separate-alpha-plane",colorKey=i==2?"#1E140A":null,
                        referencePath=i==6?null:"capture.png",referenceSource=i==6?null:"Independent controlled comparison"}};
            }
            DataJson.Save(Path.Combine(stage,"ingest-manifest.json"),new {schemaVersion=1,sourceRoot=game,assetHints=hints});
            var output=Path.Combine(home,"project");
            _=new AgentCommands(home).Ingest(stage,output);
            var project=ProjectRepository.Open(output);
            var review=ProjectSourceCoverage.From(project).Quality!.Review!;
            var summary=System.Text.Json.JsonSerializer.SerializeToElement(review,DataJson.LineOptions).GetProperty("mediaEvidence");
            foreach(var (field,count) in new Dictionary<string,int>{
                ["alphaOnly"]=1,["colorOnly"]=1,["colorAndAlpha"]=1,["sizeMismatch"]=1,
                ["colorKeyImages"]=1,["separateAlphaImages"]=5,["frameGroups"]=1,["declaredFrames"]=7,
                ["exportedFrames"]=6,["comparedFrames"]=5,["missingFrames"]=1 })
                Require(summary.GetProperty(field).GetInt64()==count, "Wrong count " + field);
            Require(review.PixelsMatched==1 && review.PixelsConflicted==4 && review.PixelsUnchecked==1,"Existing pixel status was changed.");
        });
        test("Media4 / invalid frame identity and color key stop manifest preflight",() =>
        {
            string stage=Directory.CreateDirectory(Path.Combine(home,"invalid")).FullName;
            File.WriteAllBytes(Path.Combine(stage,"image.png"),PgdPng.Encode(new(){Width=1,Height=1,Bgra=[2,4,6,8]}));
            foreach (var image in new object[]{
                new { frameIndex=1 },new { frameGroup="frame",frameIndex=5,frameCount=4 },
                new {frameGroup="frame",frameIndex=0,frameCount=4},new {colorKey="#GG3300",alphaSource="header-color-key"},
                new {colorKey="#003300",alphaSource="opaque"}})
            {
                DataJson.Save(Path.Combine(stage,"ingest-manifest.json"),new { schemaVersion=1,assetHints=new Dictionary<string,object>{
                    ["image.png"]=new {imageEvidence=image}}});
                try { _=IngestPreflight.Inspect(stage); throw new Exception("Invalid evidence accepted."); }
                catch (InvalidDataException) { }
            }
        });

        test("Media4 / duplicate frames and conflicting declarations block approval without double counting",() =>
        {
            static AssetRecord Frame(int index,int count,string? status=null) => new()
            {
                Kind="image", ExternalMediaFormat="png",
                ExternalReview=new(null,null,null,new(){FrameGroup="frm",FrameIndex=index,FrameCount=count},"declared",status,null)
            };
            var quality=ExternalReviewCounts.Measure([Frame(1,2),Frame(1,2,"mismatch"),Frame(2,3)]);
            Require(quality.Conflicts==3 && quality.MediaEvidence is
                {ConflictingGroups:1,DuplicateFrames:1,ExportedFrames:2,DeclaredFrames:0,MissingFrames:0},
                "Ambiguous frame group was counted as valid or its conflicts were counted twice.");
        });
        test("Media4 / indexed palette and alpha decode consistently, copies of the source are not independent",() =>
        {
            // 2x1 indexed PNG, palette RGB (11,22,33) and (44,55,66), tRNS 0 and 128.
            var bytes=Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAMAAADD/I+4AAAABlBMVEULFiEsN0IBDNx5AAAAAnRSTlMAgJsrThgAAAALSURBVHicY2BgBAAABAACv3o/SgAAAABJRU5ErkJggg==");
            var game=Directory.CreateDirectory(Path.Combine(home,"palette")).FullName;
            File.WriteAllBytes(Path.Combine(game,"copy.png"),bytes);
            File.WriteAllBytes(Path.Combine(game,"source.png"),bytes);
            var path=Path.Combine(home,"rendered.png");
            File.WriteAllBytes(path,PgdPng.Encode(new(){Width=2,Height=1,Bgra=[33,22,11,0,66,55,44,128]}));
            var proof=AgentMediaVerification.Probe(path,"pixels",Path.Combine(game,"copy.png"),0,default);
            Require(System.Text.Json.JsonSerializer.SerializeToElement(proof.Data,DataJson.LineOptions).GetProperty("matches").GetBoolean(),
                "Palette entries or transparency values changed.");
            var image=new ExternalImageEvidence(ReferencePath:"copy.png",ReferenceSource:"unverified claim");
            var asset=new AssetRecord {Kind="image",RawPath=path,ExternalMediaFormat="png",
                SourceBinding=new("source.png",Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)),"derived",null)};
            try { _=ExternalAssetEvidence.Measure(asset,game,null,image,null,default); throw new Exception("Source copy counted as independent."); }
            catch (InvalidDataException) { }
        });
        test("Media4 / old alpha declarations remain verifiable but altered quality fails",() =>
        {
            var game=Directory.CreateDirectory(Path.Combine(home,"legacy-game")).FullName;
            var stage=Directory.CreateDirectory(Path.Combine(home,"legacy-stage")).FullName;
            var output=Path.Combine(home,"legacy-output");
            var source=Path.Combine(game,"cover.dat");
            File.WriteAllBytes(source,new byte[190]);
            File.WriteAllBytes(Path.Combine(stage,"portrait.png"),PgdPng.Encode(new(){Width=1,Height=1,Bgra=[12,100,221,240]}));
            DataJson.Save(Path.Combine(stage,"ingest-manifest.json"),new {schemaVersion=1,sourceRoot=game,
                assetHints=new Dictionary<string,object>{["portrait.png"]=new {sourcePackage="cover.dat",sourceKind="derived",
                imageEvidence=new{alphaSource="separate-alpha-plane",dimensionsSource="header"}}}});
            _=new AgentCommands(home).Ingest(stage,output);
            var rule=new LocalEngineProposal {Name="history",EngineId="history",Extensions=[".dat"],ExecutionKind="ai-recipe",
                AlgorithmNotes="Read the declared image from the supplied data file and check its separate transparency plane."};
            using var stream=File.OpenRead(source);
            var current=LocalEngineVerifier.Verify(rule,source,stream,output,default);
            var q=current.Verification.Quality!;
            Require(q.MediaEvidence?.SeparateAlphaImages==1,"Alpha declaration was lost.");
            var old=current with {Verification=current.Verification with {Quality=q with {MediaEvidence=null}}};
            stream.Position=0;
            _=LocalEngineVerifier.Verify(old,source,stream,output,default,old);
            var tampered=old with {Verification=old.Verification with {Quality=old.Verification.Quality! with {PixelsMatched=77}}};
            stream.Position=0;
            try { _=LocalEngineVerifier.Verify(tampered,source,stream,output,default,tampered); throw new Exception("Altered evidence accepted."); }
            catch (InvalidDataException) { }
        });
    }
}
