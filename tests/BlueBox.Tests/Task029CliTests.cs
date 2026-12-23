using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BlueBox.Core;

internal static class Task029CliTests
{
    internal sealed record Invocation(int ExitCode, JsonElement Json, byte[] Stdout, string Stderr)
    {
        internal JsonElement Data => Json.GetProperty("data");
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task029-cli");
        string Input(string name) => Path.Combine(work, name);
        test("TASK-029 CLI capabilities emits a UTF-8 success envelope", () =>
        {
            var run = Invoke("capabilities", "--quiet");
            Expect(run, 0, "capabilities");
            Require(!run.Json.TryGetProperty("guide", out _), "Clean success emitted guidance.");
            Require(run.Stderr.Length == 0 && run.Data.GetProperty("inferenceMode").GetString() == "rules", "Expected the rules-only runtime.");
            Require(run.Data.GetProperty("embedding").GetProperty("kind").GetString() == "embedding" &&
                run.Data.GetProperty("embedding").GetProperty("filesPresent").GetBoolean() &&
                run.Data.GetProperty("strategyModel").GetProperty("status").GetString() == "removed", "The two model roles are not distinguished.");
            Require(run.Data.GetProperty("engines").GetArrayLength() >= 20 &&
                run.Data.GetProperty("formats").GetArrayLength() >= 100, "Core engine/format catalog is incomplete.");
            Require(run.Data.GetProperty("profiles").GetProperty("loaded").GetInt32() > 0, "Profile counts are absent.");
        });
        test("TASK-029 CLI pretty JSON matches the separately written report", () =>
        {
            string path = Input("合同报告.json");
            var run = Invoke("--pretty", "--output-json", path, "rules", "export", "--quiet");
            Expect(run, 0, "rules export");
            Require(run.Stdout.SequenceEqual(File.ReadAllBytes(path)) &&
                Encoding.UTF8.GetString(run.Stdout).Contains("\n  \"schemaVersion\"", StringComparison.Ordinal),
                "Pretty output differs from the raw UTF-8 file.");
        });
        test("TASK-029 CLI unknown commands are JSON usage errors", () => Expect(Invoke("unknown"), 1, "unknown"));
        test("TASK-029 CLI accepts global switches around a nested command", () =>
            Expect(Invoke("--quiet", "db", "--pretty", "query", "--stats"), 0, "db query"));
        test("TASK-029 CLI rejects duplicate options and extra positionals", () =>
        {
            Expect(Invoke("capabilities", "--quiet", "--quiet"), 1);
            Expect(Invoke("organize", Input("missing"), "extra"), 1);
            Expect(Invoke("decode", Input("missing"), "--format"), 1);
        });
        test("TASK-029 CLI database filters by engine and extension", () =>
        {
            var run = Invoke("db", "query", "--engine", "KIRIKIRI", "--ext", ".XP3", "--stats", "--quiet");
            Expect(run, 0, "db query");
            var rows = run.Data.GetProperty("formats").EnumerateArray().ToArray();
            Require(rows.Length > 0 && rows.All(row => row.GetProperty("extensions").EnumerateArray().Any(ext => ext.GetString() == ".xp3") &&
                row.GetProperty("engineIds").EnumerateArray().Any(engine => engine.GetString() == "kirikiri")), "Database filters were not combined.");
        });
        test("TASK-029 CLI database normalizes magic with whole-byte spacing", () =>
        {
            var run = Invoke("db", "query", "--magic", "0x 46 53 42 35", "--quiet");
            Expect(run, 0, "db query");
            Require(run.Data.GetProperty("formats").EnumerateArray().Any(row => row.GetProperty("extensions").EnumerateArray()
                .Any(ext => ext.GetString() == ".fsb")), "FSB5 did not match its header.");
            Expect(Invoke("db", "query", "--magic", "abc"), 1);
            Expect(Invoke("db", "query", "--magic", new string('F', 34)), 1);
        });
        test("TASK-029 CLI database does not serialize raw profile material", () =>
        {
            var run = Invoke("db", "query", "--ext", "xp3", "--stats", "--quiet");
            Expect(run, 0, "db query");
            Require(!Regex.IsMatch(Encoding.UTF8.GetString(run.Stdout), "(?i)(?:controlTable|keyBytes|tableBytes|seedBytes|[a-z0-9+/]{2000,})") &&
                run.Data.GetProperty("stats").GetProperty("profiles").GetProperty("builtIn").GetInt32() > 0, "Private payload metadata was exposed or public totals are missing.");
        });
        test("TASK-122 CLI failure envelope links to a registered guide without changing the exit code", () =>
        {
            var run = Invoke("inspect", Input("missing-file"), "--quiet");
            Expect(run, 1, "inspect");
            Require(run.Json.GetProperty("guide").GetString() == AgentGuideCatalog.FailureAttributionUri &&
                !run.Json.GetProperty("ok").GetBoolean(), "Missing hard failure guidance.");
        });
        test("TASK-123 single-source format capability matrix agrees 1:1 across db query and capabilities", () =>
        {
            var all = Invoke("db", "query", "--stats", "--quiet");
            Expect(all, 0, "db query");
            var capsSummary = Invoke("capabilities", "--summary", "--quiet");
            Expect(capsSummary, 0, "capabilities");
            var formats = all.Data.GetProperty("formats").EnumerateArray().ToArray();
            var stats = all.Data.GetProperty("stats");
            var globalMatrix = stats.GetProperty("formatMatrix");
            var matchedMatrix = stats.GetProperty("matchedMatrix");
            var summaryMatrix = capsSummary.Data.GetProperty("formatMatrix");
            Require(JsonElement.DeepEquals(globalMatrix, summaryMatrix),
                "Unfiltered db query formatMatrix drifted from capabilities --summary.");
            Require(matchedMatrix.GetProperty("scope").GetString() == "matched" &&
                globalMatrix.GetProperty("scope").GetString() == "all",
                "formatMatrix and matchedMatrix scopes must be distinct.");
            foreach (string field in new[] { "readOnly", "repackSupported", "singleSourceOfTruth", "totalFormats",
                "byCapability", "byRecognition", "byEncryption", "byVerification", "extensionIsNotProof" })
                Require(JsonElement.DeepEquals(globalMatrix.GetProperty(field), matchedMatrix.GetProperty(field)),
                    "Unfiltered matchedMatrix drifted from formatMatrix on field: " + field);
            Require(globalMatrix.GetProperty("readOnly").GetBoolean() &&
                !globalMatrix.GetProperty("repackSupported").GetBoolean() &&
                globalMatrix.GetProperty("singleSourceOfTruth").GetBoolean() &&
                globalMatrix.GetProperty("totalFormats").GetInt32() == formats.Length,
                "Format capability matrix policy flags or totals are wrong.");

            int extract = 0, decode = 0, convert = 0, parseText = 0, restoreScript = 0, inspectOnly = 0;
            int sigCount = 0, extCount = 0;
            var encCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var verCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var row in formats)
            {
                var c = row.GetProperty("capabilities");
                var ops = row.GetProperty("operations").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
                bool hasDecodeFormat = row.GetProperty("decodeFormat").ValueKind == JsonValueKind.String;
                bool hasSig = row.GetProperty("signatures").GetArrayLength() > 0;
                bool ex = c.GetProperty("extract").GetBoolean();
                bool de = c.GetProperty("decode").GetBoolean();
                bool co = c.GetProperty("convert").GetBoolean();
                bool pt = c.GetProperty("parseText").GetBoolean();
                bool rs = c.GetProperty("restoreScript").GetBoolean();
                bool io = c.GetProperty("inspectOnly").GetBoolean();
                Require(c.GetProperty("readOnly").GetBoolean() && !c.GetProperty("repack").GetBoolean(),
                    "Every format must be strictly read-only with repack=false.");
                Require(ex == ops.Contains("extract") && de == (hasDecodeFormat || ops.Contains("decode")) &&
                    co == ops.Contains("convert") && pt == ops.Contains("parse-text") &&
                    rs == ops.Contains("restore-script") && io == !(ex || de || co || pt || rs),
                    "Capability booleans drifted from operations/decodeFormat: " + row.GetProperty("id").GetString());
                string rec = c.GetProperty("recognition").GetString()!;
                Require(rec == (hasSig ? "signature" : "extension-or-structure"), "Recognition classification mismatch.");
                Require(!row.TryGetProperty("isBuiltinPrimary", out _) && !row.TryGetProperty("catalogOwner", out _) &&
                    !row.TryGetProperty("catalogTag", out _), "Internal metadata leaked into public JSON.");
                if (ex) extract++; if (de) decode++; if (co) convert++; if (pt) parseText++; if (rs) restoreScript++; if (io) inspectOnly++;
                if (hasSig) sigCount++; else extCount++;
                string enc = c.GetProperty("encryption").GetString()!;
                string ver = c.GetProperty("verification").GetString()!;
                encCounts[enc] = encCounts.GetValueOrDefault(enc) + 1;
                verCounts[ver] = verCounts.GetValueOrDefault(ver) + 1;
            }
            var byCap = globalMatrix.GetProperty("byCapability");
            Require(byCap.GetProperty("extract").GetInt32() == extract && byCap.GetProperty("decode").GetInt32() == decode &&
                byCap.GetProperty("convert").GetInt32() == convert && byCap.GetProperty("parseText").GetInt32() == parseText &&
                byCap.GetProperty("restoreScript").GetInt32() == restoreScript && byCap.GetProperty("inspectOnly").GetInt32() == inspectOnly,
                "byCapability summary drifted from per-format capabilities.");
            var byRec = globalMatrix.GetProperty("byRecognition");
            Require(byRec.GetProperty("signature").GetInt32() == sigCount &&
                byRec.GetProperty("extensionOrStructure").GetInt32() == extCount && sigCount + extCount == formats.Length,
                "byRecognition partition mismatch.");
            var byEnc = globalMatrix.GetProperty("byEncryption");
            Require(byEnc.EnumerateObject().Count() == 5 &&
                encCounts.Values.Sum() == formats.Length &&
                byEnc.EnumerateObject().Sum(p => p.Value.GetInt32()) == formats.Length &&
                encCounts.All(kv => byEnc.GetProperty(kv.Key).GetInt32() == kv.Value),
                "byEncryption must be a 5-way mutually exclusive partition of all formats.");
            var byVer = globalMatrix.GetProperty("byVerification");
            Require(byVer.EnumerateObject().Count() == 4 &&
                verCounts.Values.Sum() == formats.Length &&
                byVer.EnumerateObject().Sum(p => p.Value.GetInt32()) == formats.Length &&
                verCounts.All(kv => byVer.GetProperty(kv.Key).GetInt32() == kv.Value) &&
                byVer.GetProperty("builtin-core").GetInt32() >= 90 &&
                byVer.GetProperty("registered-only").GetInt32() > 0,
                "byVerification partition mismatch.");
            var withCatalog = Invoke("db", "query", "--portable-root", AppContext.BaseDirectory, "--stats", "--quiet");
            Expect(withCatalog, 0, "db query");
            var withCatalogVer = withCatalog.Data.GetProperty("stats").GetProperty("formatMatrix").GetProperty("byVerification");
            Require(withCatalogVer.EnumerateObject().Sum(p => p.Value.GetInt32()) == formats.Length &&
                withCatalogVer.GetProperty("builtin-core").GetInt32() >= 90 &&
                withCatalogVer.GetProperty("verified-partial").GetInt32() > 1000 &&
                withCatalogVer.GetProperty("unverified-catalog").GetInt32() >= 0 &&
                withCatalogVer.GetProperty("registered-only").GetInt32() > 0,
                "Packaged catalog verification matrix did not classify builtin-core/verified-partial/registered-only.");
            var xp3 = formats.Single(r => r.GetProperty("id").GetString() == "xp3").GetProperty("capabilities");
            Require(xp3.GetProperty("encryption").GetString() == "profile-or-sandbox" &&
                xp3.GetProperty("verification").GetString() == "builtin-core", "XP3 capability classification mismatch.");
            var kif = formats.Single(r => r.GetProperty("id").GetString() == "kif").GetProperty("capabilities");
            Require(kif.GetProperty("encryption").GetString() == "native-keyed-scheme", "KIF keyed scheme mismatch.");
            var pswj = formats.Single(r => r.GetProperty("id").GetString() == "pswj").GetProperty("capabilities");
            Require(pswj.GetProperty("encryption").GetString() == "protected-no-native-read" &&
                pswj.GetProperty("inspectOnly").GetBoolean(), "Protected format classification mismatch.");
        });
        test("TASK-123 db query filters by kind and capability with case-insensitive CLI and matchedMatrix", () =>
        {
            var scripts = Invoke("db", "query", "--kind", "SCRIPT", "--capability", "PARSE-TEXT", "--stats", "--quiet");
            Expect(scripts, 0, "db query");
            var rows = scripts.Data.GetProperty("formats").EnumerateArray().ToArray();
            var stats = scripts.Data.GetProperty("stats");
            Require(rows.Length > 0 && rows.All(r => r.GetProperty("kind").GetString() == "script" &&
                r.GetProperty("capabilities").GetProperty("parseText").GetBoolean()) &&
                scripts.Data.GetProperty("filters").GetProperty("kind").GetString() == "script" &&
                scripts.Data.GetProperty("filters").GetProperty("capability").GetString() == "parse-text" &&
                stats.GetProperty("matchedMatrix").GetProperty("scope").GetString() == "matched" &&
                stats.GetProperty("matchedMatrix").GetProperty("totalFormats").GetInt32() == rows.Length &&
                stats.GetProperty("formatMatrix").GetProperty("totalFormats").GetInt32() > rows.Length,
                "Filtered db query kind/capability or matchedMatrix mismatch.");
            var quietFilter = Invoke("db", "query", "--kind", "protected", "--quiet");
            Expect(quietFilter, 0, "db query");
            Require(quietFilter.Data.GetProperty("stats").ValueKind == JsonValueKind.Null &&
                quietFilter.Data.GetProperty("formats").GetArrayLength() >= 5,
                "Filtered query without --stats must omit stats.");
            Expect(Invoke("db", "query", "--kind", "bogus", "--quiet"), 1, "db query");
            Expect(Invoke("db", "query", "--capability", "repack", "--quiet"), 1, "db query");
        });
        test("TASK-123 catalog root-array parser handles empty/duplicate tags, corrupt JSON, multi-root isolation and trim_livemaker guard", () =>
        {
            string synthetic = """
            [
              {"assembly":"ArcFormats.dll","fullName":"GameRes.Formats.Musica.PakOpener","tag":"","support":"partial"},
              {"assembly":"ArcFormats.dll","fullName":"GameRes.Formats.Alpha.TestOpener","tag":"DUP","support":"partial"},
              {"assembly":"ArcExtra.dll","fullName":"GameRes.Formats.Beta.TestOpener","tag":"dup","support":"unverified"},
              {"assembly":"ArcLegacy.dll","fullName":"GameRes.Formats.Kaguya.Pl00Opener","tag":"PL00","support":"partial"},
              {"assembly":"ArcFormats.dll","fullName":"GameRes.Formats.Solo.OnlyOpener","tag":"UNIQ","support":"unverified"}
            ]
            """;
            var parsed = AgentFormatDb.ParseVerificationCatalog(Encoding.UTF8.GetBytes(synthetic));
            Require(parsed.TryOwner("ArcFormats|GameRes.Formats.Musica.PakOpener", out var v1) && v1 == "verified-partial" &&
                parsed.TryOwnerAndTag("ArcFormats|GameRes.Formats.Alpha.TestOpener", "DUP", out var v2) && v2 == "verified-partial" &&
                parsed.TryOwnerAndTag("ArcExtra|GameRes.Formats.Beta.TestOpener", "DUP", out var v3) && v3 == "unverified-catalog" &&
                !parsed.TryUniqueTag("DUP", out _) &&
                parsed.TryOwner("arclegacy|gameres.formats.kaguya.pl00opener", out var v4) && v4 == "verified-partial" &&
                parsed.TryUniqueTag("uniq", out var v5) && v5 == "unverified-catalog",
                "Root-array catalog conflict/case handling failed.");
            var notArray = AgentFormatDb.ParseVerificationCatalog(Encoding.UTF8.GetBytes("""{"formats":[]}"""));
            var emptyBuf = AgentFormatDb.ParseVerificationCatalog(ReadOnlyMemory<byte>.Empty);
            var truncated = AgentFormatDb.ParseVerificationCatalog(Encoding.UTF8.GetBytes("[{\"tag\":"));
            Require(!notArray.TryUniqueTag("UNIQ", out _) && !emptyBuf.TryUniqueTag("UNIQ", out _) &&
                !truncated.TryUniqueTag("UNIQ", out _), "Malformed or non-array catalogs must degrade cleanly to empty index.");

            string goodRoot = Directory.CreateDirectory(Input("cat-good")).FullName;
            string badRoot = Directory.CreateDirectory(Input("cat-bad")).FullName;
            string missingRoot = Directory.CreateDirectory(Input("cat-missing")).FullName;
            string goodFile = Path.Combine(goodRoot, "格式兼容清单.json");
            const string entryUnverified = """[{"assembly":"ArcExtra.dll","fullName":"GameRes.Formats.CatSystem.IrisPckOpener","tag":"DAT/IRIS","support":"unverified"}]""";
            const string entryPartialSameLen = """[{"assembly":"ArcExtra.dll","fullName":"GameRes.Formats.CatSystem.IrisPckOpener","tag":"DAT/IRIS","support":"partial"   }]""";
            Require(entryUnverified.Length == entryPartialSameLen.Length, "Same-length fixture lengths must match.");
            File.WriteAllText(goodFile, entryUnverified, new UTF8Encoding(false));
            DateTime fixedTime = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(goodFile, fixedTime);
            File.WriteAllText(Path.Combine(badRoot, "格式兼容清单.json"), "{corrupt-json", new UTF8Encoding(false));
            string QueryIris(string pRoot) => JsonSerializer.SerializeToElement(
                new AgentCommands(pRoot).Query(null, ".dat", null, false, "archive", null).Data, DataJson.LineOptions)
                .GetProperty("formats").EnumerateArray().Single(r => r.GetProperty("id").GetString() == "dat/iris")
                .GetProperty("capabilities").GetProperty("verification").GetString()!;
            string goodIris = QueryIris(goodRoot);
            string badIris = QueryIris(badRoot);
            string fallbackIris = QueryIris(missingRoot);
            File.WriteAllText(goodFile, entryPartialSameLen, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(goodFile, fixedTime);
            string replacedSameStatIris = QueryIris(goodRoot);
            Require(goodIris == "unverified-catalog" && badIris == "registered-only" &&
                fallbackIris == "verified-partial" && replacedSameStatIris == "verified-partial",
                "Multi-root fallback, corrupt degradation, or same-length/same-mtime cache invalidation failed.");

            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (!File.Exists(Path.Combine(dir.FullName, "BlueBox.slnx"))) continue;
                string matrixSource = File.ReadAllText(Path.Combine(dir.FullName, "src", "BlueBox.Core", "AgentFormatDb.Matrix.cs"));
                string formatDbSource = File.ReadAllText(Path.Combine(dir.FullName, "src", "BlueBox.Core", "AgentFormatDb.cs"));
                Require(!Regex.IsMatch(matrixSource, @"livemaker|DAT/vf|\bVFF|GAL/X|GaleX(?:200|Frame)|""Gale10|\.gal""|\.lsb""|VffOpener", RegexOptions.IgnoreCase),
                    "AgentFormatDb.Matrix.cs introduced a trim_livemaker forbidden token.");
                Require(Regex.Matches(formatDbSource, Regex.Escape("\"DAT/vf\" => \"vff\"")).Count == 1 &&
                    Regex.Matches(formatDbSource, Regex.Escape("\"gal/x\" => \"GAL/X200\", ")).Count == 1,
                    "AgentFormatDb.cs broke trim_livemaker literal anchors.");
                break;
            }
        });
        test("TASK-029 CLI rules export agrees with the installed skill category contract", () =>
        {
            var run = Invoke("rules", "export", "--quiet");
            Expect(run, 0, "rules export");
            var exported = run.Data.GetProperty("categories").EnumerateArray().ToDictionary(
                row => row.GetProperty("category").GetString()!, row => row.GetProperty("path").GetString()!);
            string directory = Path.Combine(Path.GetDirectoryName(Locate())!, "skill");
            string markdown = File.ReadAllText(Path.Combine(directory, "references", "organize_rules.md"));
            var documented = Regex.Matches(markdown, @"(?m)^\| ([^|]+) \| `([^`]+)` \|\s*$")
                .ToDictionary(row => row.Groups[1].Value.Trim(), row => row.Groups[2].Value);
            Require(exported.Count >= 25 && exported.Count == documented.Count &&
                exported.All(row => documented.GetValueOrDefault(row.Key) == row.Value), "Rules documentation drifted from the machine contract.");
        });
        test("TASK-029 CLI ships the skill entry and all referenced Markdown", () =>
        {
            string directory = Path.Combine(Path.GetDirectoryName(Locate())!, "skill");
            string markdown = File.ReadAllText(Path.Combine(directory, "SKILL.md"));
            Require(Regex.IsMatch(markdown, @"\A---\r?\nname: bluebox\r?\ndescription: .+") &&
                Regex.IsMatch(markdown, @"(?m)^---\r?$"), "Missing skill frontmatter.");
            string[] paths = [.. AgentGuideCatalog.AllReferenceUris.Select(uri => uri["bluebox://skill/".Length..]), "examples/workflows.md"];
            foreach (string path in paths)
                Require(markdown.Contains("(" + path + ")", StringComparison.Ordinal) && File.Exists(SafeFiles.Child(directory, path)),
                    "Skill reference is invalid: " + path);
        });
        test("TASK-029 CLI inspect verifies file header entropy and SHA-256", () =>
        {
            byte[] bytes = PgdPng.Encode(new PgdRaster { Width = 1, Height = 1, Bgra = [9, 12, 33, 255] });
            string path = Write(Input("图像.unknown"), bytes);
            var run = Invoke("inspect", path, "--quiet");
            Expect(run, 0, "inspect");
            var data = run.Data;
            Require(data.GetProperty("kind").GetString() == "file" && data.GetProperty("bytes").GetInt64() == bytes.Length &&
                data.GetProperty("headHex").GetString()!.StartsWith("89504E47", StringComparison.Ordinal) &&
                data.GetProperty("sha256").GetString() == SafeFiles.HashFile(path) &&
                data.GetProperty("entropy").GetProperty("bitsPerByte").GetDouble() is > 0 and <= 8 &&
                data.GetProperty("matches").GetArrayLength() > 0, "Header proof, entropy, or fingerprint is wrong.");
        });
        test("TASK-029 CLI inspect caps recursion and reports a partial inventory", () =>
        {
            string dir = Input("limited");
            Write(Path.Combine(dir, "bin", "witness.dll"), [1, 2, 3]);
            Write(Path.Combine(dir, "witness.exe"), [0x4d, 0x5a]);
            var run = Invoke("inspect", dir, "--depth", "0", "--max-files", "12", "--quiet");
            Expect(run, 2, "inspect");
            Require(run.Data.GetProperty("filesVisited").GetInt32() == 1 &&
                run.Data.GetProperty("executables").GetArrayLength() == 1 &&
                run.Data.GetProperty("plugins").GetArrayLength() == 0 && run.Data.GetProperty("depthLimited").GetBoolean(),
                "The explicit depth did not constrain both inventory and recognition.");
        });
        test("TASK-029 CLI inspect distinguishes an exact file cap from an incomplete inventory", () =>
        {
            string folder = MakeZip(Input("exact-limit"));
            var exact = Invoke("inspect", folder, "--max-files", "1", "--quiet");
            Expect(exact, 0, "inspect");
            Require(exact.Data.GetProperty("filesVisited").GetInt32() == 1 &&
                !exact.Data.GetProperty("truncated").GetBoolean(), "A complete inventory was marked incomplete.");
            Write(Path.Combine(folder, "extra.txt"), [0x42]);
            var limited = Invoke("inspect", folder, "--max-files", "1", "--quiet");
            Expect(limited, 2, "inspect");
            Require(limited.Data.GetProperty("filesVisited").GetInt32() == 1 &&
                limited.Data.GetProperty("truncated").GetBoolean(), "An omitted file went unreported.");
        });
        test("TASK-029 CLI rejects nonexistent and traversal input paths", () =>
        {
            Expect(Invoke("inspect", Input("path-does-not-exist")), 1, "inspect");
            Expect(Invoke("inspect", Path.Combine(work, "..", Path.GetFileName(work))), 1, "inspect");
            if (OperatingSystem.IsWindows())
                Expect(Invoke("inspect", Path.Combine(work, "NUL.txt")), 1, "inspect");
        });
        test("TASK-029 CLI read-only inspection cannot write a report into its source", () =>
        {
            string dir = Input("source-report");
            Directory.CreateDirectory(dir);
            string report = Path.Combine(dir, "unsigned.json");
            Expect(Invoke("inspect", dir, "--output-json", report), 1, "inspect");
            Require(!File.Exists(report), "Source directory received a report.");
        });
        test("TASK-029 CLI rejects report conflicts and retains the user's bytes", () =>
        {
            string report = Write(Input("existing-report.json"), [1, 9, 2]);
            Expect(Invoke("capabilities", "--output-json", report), 3, "capabilities");
            Require(File.ReadAllBytes(report).SequenceEqual(new byte[] { 1, 9, 2 }), "Report overwrote an existing file.");
        });
        test("TASK-029 CLI scan yields stable entrance indexes and coverage", () =>
        {
            string game = MakeZip(Input("scan-source"));
            var run = Invoke("scan", game, "--quiet");
            Expect(run, 0, "scan");
            var candidate = run.Data.GetProperty("candidates")[0];
            Require(run.Data.GetProperty("entrances")[0].GetProperty("index").GetInt32() == 0 &&
                candidate.GetProperty("packageCoverage")[0].GetProperty("directoryReadable").GetBoolean() &&
                run.Data.GetProperty("readerTrials").GetArrayLength() > 0, "Scan response lacks entrance or coverage evidence.");
        });
        test("TASK-029 CLI scan rejects an escaping reader-plan member", () =>
        {
            string game = MakeZip(Input("plan-source"));
            string plan = Write(Input("invalid-plan.json"), Encoding.UTF8.GetBytes("{\"../data.zip\":\"ZIP\"}"));
            Expect(Invoke("scan", game, "--reader-plan", plan, "--quiet"), 1, "scan");
        });
        test("TASK-029 CLI scans UTF-8 BOM source lists produced by PowerShell", () =>
        {
            string game = MakeZip(Input("bom-plan-source"));
            string plan = Write(Input("bom-plan.json"), Encoding.UTF8.GetPreamble()
                .Concat(Encoding.UTF8.GetBytes("[]")).ToArray());
            Expect(Invoke("scan", game, "--exclude-source-list", plan, "--quiet"), 0, "scan");
        });
        test("TASK-029 CLI extract refuses an output inside the source", () =>
        {
            string game = MakeZip(Input("extract-immutable"));
            string target = Path.Combine(game, "export");
            Expect(Invoke("extract", game, "--output", target, "--no-compose"), 1, "extract");
            Require(!Directory.Exists(target), "Extract created a directory inside its source.");
        });
        test("TASK-029 CLI mutating commands preflight report collisions before extraction", () =>
        {
            string game = MakeZip(Input("report-collision-source"));
            string target = Input("report-collision-project");
            string prior = Write(Input("report-collision.json"), [0x42]);
            Expect(Invoke("extract", game, "--output", target, "--output-json", prior, "--quiet"), 3, "extract");
            Expect(Invoke("extract", game, "--output", target, "--output-json",
                Path.Combine(target, "bluebox.project.json"), "--quiet"), 1, "extract");
            Require(!Directory.Exists(target) && File.ReadAllBytes(prior).SequenceEqual(new byte[] { 0x42 }),
                "A report collision modified the project or the existing report.");
        });
        test("TASK-029 CLI generated text replaces hard-linked paths without modifying their source", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            string game = MakeZip(Input("hardlink-source"));
            string target = Input("hardlink-project");
            Expect(Invoke("extract", game, "--output", target, "--no-compose", "--no-semantic", "--quiet"), 0);
            string witness = Write(Path.Combine(game, "unrelated.txt"), [0xa1, 0xb2, 0xc3]);
            string proof = SafeFiles.HashFile(witness);
            string guide = Path.Combine(target, "开始这里.txt");
            File.Delete(guide);
            Require(CreateHardLink(guide, witness, IntPtr.Zero), "Could not create the controlled guide hard link.");
            string oldTemp = Path.Combine(target, "bluebox.project.json.tmp");
            Require(CreateHardLink(oldTemp, witness, IntPtr.Zero), "Could not create the controlled temp hard link.");
            Expect(Invoke("extract", game, "--output", target, "--no-compose", "--no-semantic", "--quiet"), 0);
            Require(SafeFiles.HashFile(witness) == proof && SafeFiles.HashFile(oldTemp) == proof &&
                SafeFiles.HashFile(guide) != proof, "Extraction modified a source through a hard link.");
        });
        test("TASK-029 CLI PGD checkpoint and asset index replace hard links without modifying the source", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            string game = Input("pgd-hardlink-source");
            Directory.CreateDirectory(game);
            Program.Pack(Path.Combine(game, "st.pac"), [("base.pgd", PgdTests.Ge32(1, 1, [7, 11, 17, 255]))]);
            string target = Input("pgd-hardlink-project");
            var first = Invoke("extract", game, "--output", target, "--no-compose", "--quiet");
            Expect(first, 0, "extract");
            string source = Write(Path.Combine(game, "witness.txt"), "{}\n"u8.ToArray());
            string proof = SafeFiles.HashFile(source);
            string checkpoint = Path.Combine(target, "诊断", "PGD转换记录.jsonl");
            File.Delete(checkpoint);
            Require(CreateHardLink(checkpoint, source, IntPtr.Zero), "Could not create a controlled checkpoint hard link.");
            string oldTemp = Path.Combine(target, "assets.jsonl.pgd.tmp");
            Require(CreateHardLink(oldTemp, source, IntPtr.Zero), "Could not create a controlled index temporary hard link.");
            Expect(Invoke("extract", game, "--output", target, "--no-compose", "--quiet"), 0, "extract");
            Require(SafeFiles.HashFile(source) == proof && SafeFiles.HashFile(oldTemp) == proof &&
                File.ReadLines(checkpoint).Any(line => line.Contains("base.pgd", StringComparison.Ordinal)),
                "PGD conversion did not preserve the linked source and record its progress.");
        });
        test("TASK-029 CLI extract and organize use the standard project workflow", () =>
        {
            string game = MakeZip(Input("workflow-source"));
            string target = Input("workflow-result");
            var extract = Invoke("extract", game, "--output", target, "--entrance", "0", "--no-compose", "--quiet");
            Expect(extract, 0, "extract");
            Require(extract.Data.GetProperty("assets").GetInt32() == 1 &&
                extract.Data.GetProperty("semanticMatching").GetProperty("enabled").GetBoolean() &&
                File.Exists(Path.Combine(target, ProjectOrganizer.Folder, "资源清单.jsonl")), "Missing extraction index or organized manifest.");
            var organized = Invoke("organize", target, "--parse-text", "--quiet");
            Expect(organized, 0, "organize");
            Require(organized.Data.GetProperty("organization").GetProperty("assets").GetInt32() == 1, "Reorganization lost a verified asset.");
        });
        test("TASK-029 CLI diagnose counts gaps and identifies directory clusters", () =>
        {
            string target = DiagnosticFixture(Input("diagnose-project"));
            var run = Invoke("diagnose", target, "--sample-limit", "1", "--quiet");
            Expect(run, 2, "diagnose");
            var data = run.Data;
            var packages = data.GetProperty("packages");
            var lines = data.GetProperty("dialogue");
            var groups = data.GetProperty("classification").GetProperty("clusters");
            Require(packages.GetProperty("unreadablePackages").GetInt32() == 1 &&
                packages.GetProperty("unexportedEntries").GetInt32() == 2 &&
                lines.GetProperty("namedLines").GetInt32() == 1 &&
                lines.GetProperty("unresolvedSpeakerLines").GetInt32() == 1 &&
                lines.GetProperty("unalignedTranslations").GetInt32() == 1 &&
                groups.EnumerateArray().Any(g => g.GetProperty("prefix").GetString() == "misc/shared" &&
                    g.GetProperty("count").GetInt32() == 2 && g.GetProperty("samples").GetArrayLength() == 1) &&
                data.GetProperty("recommendedActions").GetArrayLength() >= 3,
                "Diagnostics did not preserve evidence counts, sample limits, or recommendations.");
            var countsOnly = Invoke("diagnose", target, "--sample-limit", "0", "--quiet");
            Expect(countsOnly, 2, "diagnose");
            Require(countsOnly.Data.GetProperty("classification").GetProperty("clusters").EnumerateArray().Any(g =>
                g.GetProperty("prefix").GetString() == "misc/shared" && g.GetProperty("count").GetInt32() == 2 &&
                g.GetProperty("samples").GetArrayLength() == 0), "Suppressing samples dropped the cluster counts.");
        });
        test("TASK-029 CLI diagnose separates verified L2 previews and L1 fallback reasons", () =>
        {
            var project = Task027PipelineTests.MakePreviewProject(root, "task029-diagnose-models", secondModel: true);
            var metadata = project.Assets.Single(asset => asset.State == PsbResources.ModelMetadataTag &&
                asset.Name.Contains("second.psb", StringComparison.Ordinal));
            const string reason = "默认姿态没有有效部件。";
            var fallback = DataJson.Load<PsbModelMetadata>(metadata.RawPath) with { Preview = null, PreviewSkipReason = reason };
            DataJson.Save(metadata.RawPath, fallback);
            metadata.Sha256 = SafeFiles.HashFile(metadata.RawPath);
            metadata.DecodedSize = metadata.StoredSize = new FileInfo(metadata.RawPath).Length;
            var oldPreview = project.Assets.Single(asset => DynamicPortraitModels.IsGeneratedPreview(asset) &&
                asset.Name.Contains("second.psb", StringComparison.Ordinal));
            project.Assets.Remove(oldPreview);
            File.Delete(oldPreview.RawPath);
            project.Document.AssetCount = project.Assets.Count;
            DynamicPortraitModels.Discover(project, CancellationToken.None);
            ProjectRepository.WriteAssetIndex(project);
            DataJson.Save(project.ProjectFile, project.Document);
            var run = Invoke("diagnose", project.Root, "--quiet");
            Expect(run, 2, "diagnose");
            var models = run.Data.GetProperty("dynamicPortraits");
            Require(models.GetProperty("models").GetInt32() == 2 && models.GetProperty("l2Previews").GetInt32() == 1 &&
                models.GetProperty("l1Fallbacks").GetInt32() == 1 &&
                models.GetProperty("fallbackReasons").EnumerateArray().Any(row => row.GetProperty("name").GetString() == reason),
                "Diagnostics lost dynamic models, verified previews, or the L1 fallback reason.");
        });
        test("TASK-029 CLI diagnose reports indexed scripts even when no parser counted them", () =>
        {
            string target = Input("diagnose-unhandled-scripts");
            var project = new ProjectSession { Root = target, Document = new() { Engine = "未接入测试引擎" } };
            string script = Write(Path.Combine(target, "资源", "compiled.scn"), [0x53, 0x43, 0x4e]);
            project.Assets.Add(new() { Id = "compiled.scn", Name = "compiled.scn", Kind = "script", Category = "脚本与文案",
                RawPath = script, Sha256 = SafeFiles.HashFile(script) });
            ProjectRepository.WriteAssetIndex(project);
            ProjectTextService.Run(project);
            var run = Invoke("diagnose", target, "--quiet");
            Expect(run, 2, "diagnose");
            var dialogue = run.Data.GetProperty("dialogue");
            Require(dialogue.GetProperty("scriptFiles").GetInt32() == 1 && dialogue.GetProperty("unparsedScripts").GetInt32() == 1 &&
                run.Data.GetProperty("recommendedActions").EnumerateArray().Any(action =>
                    action.GetProperty("id").GetString() == "parse-unhandled-scripts"), "An unparsed script did not appear in the diagnosis.");
        });
        test("TASK-029 CLI denies an invalid entrance without creating output", () =>
        {
            string game = MakeZip(Input("bad-index-source"));
            string path = Input("bad-index-target");
            Expect(Invoke("extract", game, "--output", path, "--entrance", "99"), 1, "extract");
            Require(!Directory.Exists(path), "Invalid entrance created a project.");
        });
    }

    private static string MakeZip(string directory)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "data.zip");
        using var file = new FileStream(path, FileMode.Create);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        using var stream = zip.CreateEntry("bg/sample.png").Open();
        stream.Write(PgdPng.Encode(new PgdRaster { Width = 1, Height = 1, Bgra = [7, 11, 17, 255] }));
        return directory;
    }

    private static string DiagnosticFixture(string root)
    {
        var project = new ProjectSession { Root = root, Document = new() { Title = "缺口体检", Engine = "Kirikiri / XP3" } };
        byte[] png = PgdPng.Encode(new PgdRaster { Width = 1, Height = 1, Bgra = [10, 11, 12, 255] });
        for (int i = 0; i < 2; i++)
        {
            string name = $"misc/shared/panel-{i}.png";
            string path = Write(Path.Combine(root, "资源", name), png);
            project.Assets.Add(new() { Id = name, Name = name, Package = "data.xp3", Kind = "image", Category = "其他图像",
                RawPath = path, PreviewPath = path, Sha256 = SafeFiles.HashFile(path) });
        }
        project.Document.PackageCoverage =
        [
            new() { Source = "data.xp3", Format = "XP3", DirectoryReadable = true, DirectoryEntries = 4, Exported = 2,
                Xp3Protection = new(2, new Dictionary<string, int> { [".png"] = 2 }, "profile-unverified", null, 1, 0, 0,
                    new Dictionary<string, int> { [".png"] = 2 }, []) },
            new() { Source = "missing.arc", Format = "ARCHIVE", DirectoryReadable = false }
        ];
        project.Lines = [
            new() { Id = "1", Original = "日文", Speaker = "甲", SpeakerBindingStatus = "named" },
            new() { Id = "2", Original = "查不出名字", SpeakerBindingStatus = "unresolved", VoiceStatus = "missing-reference" },
            new() { Id = "3", Original = "译文", PatchOnly = true }
        ];
        DataJson.Save(project.ProjectFile, project.Document);
        ProjectRepository.WriteAssetIndex(project);
        Write(Path.Combine(root, "文本", "台词与原语音.jsonl"),
            Encoding.UTF8.GetBytes(string.Join("\n", project.Lines.Select(line => JsonSerializer.Serialize(line, DataJson.LineOptions)))));
        DataJson.Save(Path.Combine(root, "诊断", "文案解析报告.json"),
            new TextParsingReport { ScriptFiles = 3, ParsedScripts = 1, FailedScripts = 1 });
        return root;
    }

    internal static Invocation Invoke(params string[] args) => InvokeFrom(Locate(), args);

    internal static Invocation InvokeFrom(string path, params string[] args) =>
        InvokeFromDirectory(path, Path.GetDirectoryName(path)!, args);

    internal static Invocation InvokeFromDirectory(string path, string workingDirectory, params string[] args)
        => InvokeFromDirectory(path, workingDirectory, null, args);

    internal static Invocation InvokeWithInput(string path, string input, params string[] args) =>
        InvokeFromDirectory(path, Path.GetDirectoryName(path)!, input, args);

    private static Invocation InvokeFromDirectory(string path, string workingDirectory, string? input, string[] args)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = workingDirectory,
            RedirectStandardInput = input != null };
        if (Environment.ProcessPath is { } host &&
            Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(host);
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("CLI process did not start.");
        using var bytes = new MemoryStream();
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(bytes);
        var stderr = process.StandardError.ReadToEndAsync();
        if (input != null)
        {
            process.StandardInput.WriteLine(input);
            process.StandardInput.Close();
        }
        if (!process.WaitForExit(120_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("CLI process did not finish.");
        }
        stdout.GetAwaiter().GetResult();
        byte[] payload = bytes.ToArray();
        Require(!payload.AsSpan().StartsWith(Encoding.UTF8.GetPreamble()), "stdout contains a UTF-8 BOM.");
        _ = new UTF8Encoding(false, true).GetCharCount(payload);
        using var json = JsonDocument.Parse(payload);
        return new(process.ExitCode, json.RootElement.Clone(), payload, stderr.GetAwaiter().GetResult());
    }

    internal static void Expect(Invocation actual, int code, string? command = null)
    {
        Require(actual.ExitCode == code && actual.Json.GetProperty("exitCode").GetInt32() == code,
            $"Expected both exit codes {code}. Actual {actual.ExitCode}: {actual.Json}");
        Require(actual.Json.GetProperty("schemaVersion").GetInt32() == 1 &&
            (command == null || actual.Json.GetProperty("command").GetString() == command) &&
            actual.Json.GetProperty("ok").GetBoolean() == (code is 0 or 2) &&
            actual.Json.GetProperty("warnings").ValueKind == JsonValueKind.Array &&
            actual.Json.GetProperty("error").ValueKind == (code is 0 or 2 ? JsonValueKind.Null : JsonValueKind.Object),
            "Invalid CLI envelope.");
    }

    internal static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    private static string Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr securityAttributes);

    internal static string Locate()
    {
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_CLI") is { Length: > 0 } configured && File.Exists(configured))
            return Path.GetFullPath(configured);
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        string name = OperatingSystem.IsWindows() ? "bluebox-cli.exe" : "bluebox-cli";
        if (directory.Parent?.Parent is { } artifacts)
        {
            string candidate = Path.Combine(artifacts.FullName, "BlueBox.Cli", directory.Name, name);
            if (File.Exists(candidate)) return candidate;
        }
        string configuration = directory.Parent?.Name ?? "Release";
        for (var parent = directory; parent != null; parent = parent.Parent)
        {
            if (!File.Exists(Path.Combine(parent.FullName, "BlueBox.slnx"))) continue;
            string candidate = Path.Combine(parent.FullName, "src", "BlueBox.Cli", "bin", configuration, "net10.0", name);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("Build BlueBox.Cli or set BLUEBOX_TEST_CLI to the published executable.");
    }
}
