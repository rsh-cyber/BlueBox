using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicBMediaTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("Topic B compatibility distinguishes editions, individual media and layered originals", () =>
        {
            var jp=CompatibilityLibrary.Search("天使☆騒々 1.11").Single();
            var kr=CompatibilityLibrary.Search("天使☆騒々 KRKR").Single();
            Require(!jp.Finding.Contains("4,194") && kr.Finding.Contains("4,194") && kr.Finding.Contains("4,521") &&
                kr.Limitation.Contains("待") && kr.Limitation.Contains("CG"), "Historical layer and media counts were conflated.");
        });
        test("Topic B rejected XP3 members record directory order, checksum, signature and decoding without publishing unverified content", () =>
        {
            var game=Directory.CreateDirectory(Path.Combine(root,"b-media-input")).FullName;
            string path=Path.Combine(game,"image.xp3");
            byte[] Png(byte x) => PgdPng.Encode(new PgdRaster {Width=1,Height=1,Bgra=[x,13,27,255]});
            byte[] good=Png(101), valid=Png(202), bad=valid.ToArray(), mismatch=valid.ToArray();
            bad[0]=7;
            mismatch[^1]^=5;
            byte[] expected=valid.ToArray();
            expected[9]^=3;
            Xp3MappedTests.WriteMappedPackage(path,
                ("valid.png",good,good), ("altered.png",expected,valid),
                ("wrong.tlg",Png(128),valid), ("damaged.png",Png(129),bad), ("invalid.wmv",Png(133),mismatch));
            var scan=new GameScanner().Scan(game).Candidates.Single(g=>g.EngineId=="kirikiri");
            var session=new ExtractionService().Extract(scan,Path.Combine(root,"b-media-project"));
            var package=session.Document.PackageCoverage.Single();
            Require(session.Assets.Any(a=>a.Name=="valid.png") && package.RejectedEntries>=3,
                $"Fixture not in rejection path. {package.RejectedEntries} rejected.");
            var record=JsonSerializer.SerializeToElement(package,DataJson.LineOptions).GetProperty("mediaReview");
            string report=Path.Combine(session.Root,record.GetProperty("report").GetString()!);
            var gap=ExtractionGap.Collect(session.Document.PackageCoverage).Single();
            Require(gap.Description.Contains(record.GetProperty("report").GetString()!), "Missing media evidence in the package details.");
            var json=JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(report));
            Require(record.GetProperty("packageSha256").GetString()!.Length==64 &&
                record.GetProperty("count").GetInt32()==package.RejectedEntries &&
                !record.GetProperty("truncated").GetBoolean(), "Missing package identity or partial evidence.");
            var rows=json.GetProperty("members").EnumerateArray().ToArray();
            JsonElement ByName(string name) => rows.Single(s=>s.GetProperty("name").GetString()==name);
            Require(rows.All(r=>r.GetProperty("exported").GetBoolean()==false &&
                !session.Assets.Any(a=>a.Name==r.GetProperty("name").GetString())), "A rejected member was published.");
            var altered=ByName("altered.png");
            Require(altered.GetProperty("memberNumber").GetInt32()==2 && altered.GetProperty("decoded").GetString()=="pixels" &&
                altered.GetProperty("declaredAdler32").GetString()!=altered.GetProperty("observedAdler32").GetString(),
                "Decode success must not override the archive checksum.");
            Require(ByName("wrong.tlg").GetProperty("signature").GetString()=="png" &&
                ByName("wrong.tlg").GetProperty("extensionMatches").ValueKind==JsonValueKind.False &&
                ByName("damaged.png").GetProperty("decoded").GetString()!="pixels" &&
                ByName("invalid.wmv").GetProperty("decoded").GetString()!="pixels", "Confused apparent suffix, signature and decoder.");
        });
    }
}
