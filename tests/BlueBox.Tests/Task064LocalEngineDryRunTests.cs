using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task064LocalEngineDryRunTests
{
    private const string Command = "local-engine dry-run";
    private const string Tool = "bluebox_local_engine_dry_run";
    private const string Magic = "44523634";
    private const int Header = 8, Row = 36;

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task064");
        test("TASK-064 AI 配方只读预检同时指出错误字段和不可试跑，三种模板兼容 MCP", () =>
        {
            string home = Directory.CreateDirectory(Path.Combine(work, "preflight")).FullName;
            const string tool = "bluebox_local_engine_preflight";
            const string command = "local-engine preflight";
            using var client = new Task031McpClient(home, quiet: true);
            client.Initialize();
            foreach (string kind in new[] { "ai-recipe", "reader-route", "declarative-archive" })
            {
                string[] args = ["local-engine", "preflight", "--recipe-kind", kind, "--quiet"];
                var schema = InvokeFromDirectory(Locate(), home, args);
                Expect(schema, 0, command);
                var template = schema.Data.GetProperty("template");
                var data = client.Call(tool, new { executionKind = kind, proposal = template }).GetProperty("data");
                Require(data.GetProperty("valid").GetBoolean() && data.GetProperty("dryRunSupported").GetBoolean() ==
                    (kind != "ai-recipe") && !data.GetProperty("independentlyReproduced").GetBoolean(),
                    "预检模板不适配提案类型或误报已独立复现。");
                if (kind != "ai-recipe") continue;
                var json = JsonNode.Parse(template.GetRawText())!.AsObject();
                json["confidence"] = 0.5;
                json["readerRoute"] = new JsonObject();
                string file = Write(home, "draft.json", Encoding.UTF8.GetBytes(json.ToJsonString()));
                var before = Snapshot(home);
                var bad = InvokeFromDirectory(Locate(), home, [..args, "--proposal", file]);
                Expect(bad, 2, command);
                Require(!bad.Data.GetProperty("valid").GetBoolean() && !bad.Data.GetProperty("dryRunSupported").GetBoolean() &&
                    bad.Data.GetProperty("issues").ToString().Contains("$.confidence") &&
                    bad.Data.GetProperty("issues").ToString().Contains("$.readerRoute") &&
                    before.SequenceEqual(Snapshot(home)), "预检未一次返回分支错误，或改变了文件。");
                var inline = client.Call(tool, new { executionKind = kind, proposal = json }, exitCode: 2).GetProperty("data");
                Require(inline.GetRawText() == bad.Data.GetRawText(), "CLI 与 MCP 预检不一致。");
            }
            client.End();
        });


        foreach (string codec in new[] { "none", "xor", "zlib", "lzss", "crilayla" })
            test("TASK-064 declarative dry-run verifies " + codec + " coordinates and payload without writes", () =>
            {
                string home = Path.Combine(work, codec);
                byte[] body = codec == "crilayla" ? GameAudioPorts.MakeWave(new byte[264], 1, 8000, 16) : Png();
                string name = codec == "crilayla" ? "witness.wav" : "witness.png";
                byte[] packed = codec is "none" or "xor" ? body.ToArray() :
                    Task063DecodeAndDeclarativeCompressionTests.CompressFixture(codec, body);
                var rule = Rule(codec == "xor" ? "none" : codec);
                if (codec == "xor")
                {
                    for (int i = 0; i < packed.Length; i++) packed[i] ^= (byte)(i % 2 == 0 ? 0x29 : 0xb7);
                    rule = rule with { DeclarativeSpec = rule.DeclarativeSpec! with { PayloadXorHex = "29B7" } };
                }
                string source = Write(home, "data.dr64", Archive((name, packed, body.Length)));
                string proposal = SaveRule(home, rule, minimal: true);
                string dataFolder = Path.Combine(Path.GetDirectoryName(Locate())!, "Data");
                var before = Snapshot(home);
                var dataBefore = Snapshot(dataFolder);
                var reply = RunCli(home, source, proposal, 0);
                CheckReady(reply, sampled: 1, verified: 1, failed: 0, ready: true);
                CheckSample(reply.GetProperty("samples")[0], 0, name, Header + Row, packed.Length, body,
                    codec == "crilayla" ? "wav" : "png");
                Require(before.SequenceEqual(Snapshot(home)) && dataBefore.SequenceEqual(Snapshot(dataFolder)),
                    "Dry-run changed its input folder, the portable data tree or the engine library.");
            });

        test("TASK-064 dry-run leaves an existing local engine library byte-identical", () =>
        {
            string home = Path.Combine(work, "existing-library");
            string library = Path.Combine(home, "Data", "engine-library");
            Write(library, "pending.jsonl", "unrelated existing pending data"u8.ToArray());
            Write(library, "local-engines.jsonl", "unrelated existing confirmed data"u8.ToArray());
            byte[] picture = Png();
            string source = Write(home, "sample.dr64", Archive(("intact.png", picture, picture.Length)));
            var before = Snapshot(home);
            var service = new AgentCommands(home);
            var result = service.DryRunLocalEngine(source, Rule());
            Require(result.ExitCode == 0 && before.SequenceEqual(Snapshot(home)) && !File.Exists(Path.Combine(library, ".seal.key")),
                "The preview modified or sealed the existing library.");
            CheckReady(JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions), 1, 1, 0, true);
        });

        test("TASK-064 reader-route ZIP verifies the actual expanded PNG", () =>
        {
            string home = Path.Combine(work, "zip");
            byte[] picture = Png();
            Directory.CreateDirectory(home);
            string source = Path.Combine(home, "test.zip");
            using (var file = File.Create(source))
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
            using (var entry = zip.CreateEntry("image.png").Open())
                entry.Write(picture);
            var rule = new LocalEngineProposal
            {
                ExecutionKind = "reader-route", MagicHex = "504B0304", Extensions = [".zip"],
                ReaderRoute = new() { Family = "catalog-archives", Tag = "ZIP" }
            };
            var data = RunCli(home, source, SaveRule(home, rule), 0);
            CheckReady(data, 1, 1, 0, true);
            var sample = data.GetProperty("samples")[0];
            CheckSample(sample, 0, "image.png", null, null, picture, "png");
            Require(sample.GetProperty("storedSize").GetInt64() > 0, "ZIP compressed size was lost.");
        });

        test("TASK-064 raw reader-route reports absolute offset and verified script text", () =>
        {
            string home = Path.Combine(work, "raw-route");
            byte[] body = "This is an intact line of script.\n"u8.ToArray();
            byte[] archive = new byte[52 + body.Length];
            "yanepack"u8.CopyTo(archive);
            Put(archive, 8, 1);
            "scene.ks"u8.CopyTo(archive.AsSpan(12));
            Put(archive, 44, 52);
            Put(archive, 48, body.Length);
            body.CopyTo(archive.AsSpan(52));
            string source = Write(home, "test.dat", archive);
            var rule = new LocalEngineProposal
            {
                ExecutionKind = "reader-route", MagicHex = "79616E657061636B",
                ReaderRoute = new() { Family = "legacy-archives", Tag = "DAT/yanepack" }
            };
            var data = RunCli(home, source, SaveRule(home, rule, minimal: true), 0);
            CheckReady(data, 1, 1, 0, true);
            CheckSample(data.GetProperty("samples")[0], 0, "scene.ks", 52, body.Length, body, "text");
        });

        test("TASK-064 scattered native directory reads obey a cumulative budget", () =>
        {
            string home = Path.Combine(work, "native-directory-budget");
            const int count = 40_000, memberHeader = 10 + 4 * count;
            byte[] name = Encoding.ASCII.GetBytes(string.Join('/', Enumerable.Repeat(new string('a', 150), 6)) + "/asset.png");
            byte[] picture = Png();
            byte[] bytes = new byte[memberHeader + 34 + name.Length + picture.Length];
            "XARC"u8.CopyTo(bytes);
            Put(bytes, 4, count);
            for (int index = 0; index < count; index++) Put(bytes, 8 + 4 * index, memberHeader);
            "DATA"u8.CopyTo(bytes.AsSpan(memberHeader));
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(memberHeader + 24), (ushort)name.Length);
            Put(bytes, memberHeader + 28, picture.Length);
            for (int i = 0; i < name.Length; i++) bytes[memberHeader + 32 + i] = (byte)((name[i] << 4) | (name[i] >> 4));
            picture.CopyTo(bytes.AsSpan(memberHeader + 34 + name.Length));
            string source = Write(home, "repeating.xarc", bytes);
            string proposal = SaveRule(home, new()
            {
                ExecutionKind = "reader-route", MagicHex = "58415243",
                ReaderRoute = new() { Family = "legacy-archives", Tag = "XARC/XUSE" }
            });
            var data = RunCli(home, source, proposal, 2, "1");
            var directory = data.GetProperty("directoryCheck");
            Require(!directory.GetProperty("readable").GetBoolean() &&
                directory.GetProperty("message").GetString()!.Contains("目录读取预算", StringComparison.Ordinal),
                "Scattered native directory reads were not charged as a whole.");
            CheckReady(data, 0, 0, 0, false);
        });

        test("TASK-064 ZIP local headers are checked only for sampled members", () =>
        {
            string home = Path.Combine(work, "zip-local-headers");
            byte[] picture = Png();
            using var archive = new MemoryStream();
            using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
                foreach (string name in new[] { "first.png", "broken.png", "last.png" })
                    using (var entry = zip.CreateEntry(name).Open())
                        entry.Write(picture);
            byte[] bytes = archive.ToArray();
            int secondHeader = bytes.AsSpan(4).IndexOf("PK\x03\x04"u8);
            Require(secondHeader >= 0, "The second ZIP local header is missing from the fixture.");
            bytes[4 + secondHeader] = 0;
            string source = Write(home, "test.zip", bytes);
            string proposal = SaveRule(home, new()
            {
                ExecutionKind = "reader-route", MagicHex = "504B0304", Extensions = [".zip"],
                ReaderRoute = new() { Family = "catalog-archives", Tag = "ZIP" }
            });
            CheckReady(RunCli(home, source, proposal, 0, "1"), 1, 1, 0, true);
            var data = RunCli(home, source, proposal, 2, "3");
            var samples = data.GetProperty("samples");
            Require(data.GetProperty("directoryCheck").GetProperty("readable").GetBoolean() &&
                samples[1].GetProperty("name").GetString() == "broken.png" &&
                samples[1].GetProperty("error").GetString() is { Length: > 0 } &&
                samples[2].GetProperty("verified").GetBoolean(), "A damaged ZIP member wrongly invalidated its central directory.");
            CheckReady(data, 3, 2, 1, false);
        });

        test("TASK-064 an unreadable source returns the stage and skips all sample decoding", () =>
        {
            string home = Path.Combine(work, "locked-source");
            byte[] picture = Png();
            string source = Write(home, "data.dr64", Archive(("a.png", picture, picture.Length)));
            string proposal = SaveRule(home, Rule());
            using var locked = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None);
            var data = RunCli(home, source, proposal, 2);
            var magic = data.GetProperty("magicCheck");
            Require(data.GetProperty("schemaValid").GetBoolean() && !magic.GetProperty("matched").GetBoolean() &&
                magic.GetProperty("actualHex").ValueKind == JsonValueKind.Null &&
                magic.GetProperty("message").GetString()!.Contains("打开源封包", StringComparison.Ordinal) &&
                data.GetProperty("directoryCheck").ValueKind == JsonValueKind.Null, "A source share violation lost its structured stage.");
            CheckReady(data, 0, 0, 0, false);
        });

        foreach (string anchor in new[] { "head", "tail", "pe-overlay" })
            test("TASK-064 wrong " + anchor + " magic returns observed bytes without parsing the directory", () =>
            {
                string home = Path.Combine(work, "magic-" + anchor);
                byte[] bytes = anchor == "pe-overlay" ? Task062InspectAndProbeTests.MakeInspectPeImage() :
                    "DR64-actual-tail"u8.ToArray();
                int offset = anchor == "tail" ? 5 : 1;
                int absolute = anchor switch { "pe-overlay" => 0xa00 + offset, "tail" => bytes.Length - offset, _ => offset };
                string source = Write(home, anchor == "pe-overlay" ? "test.exe" : "test.dr64", bytes);
                var rule = Rule() with { MagicAnchor = anchor, MagicOffset = offset, MagicHex = "11111111", Extensions = [] };
                var data = RunCli(home, source, SaveRule(home, rule, minimal: true), 2);
                var magic = data.GetProperty("magicCheck");
                Require(!magic.GetProperty("matched").GetBoolean() && magic.GetProperty("anchor").GetString() == anchor &&
                    magic.GetProperty("offset").GetInt32() == offset && magic.GetProperty("expectedHex").GetString() == "11111111" &&
                    magic.GetProperty("actualHex").GetString() == Convert.ToHexString(bytes.AsSpan(absolute, 4)) &&
                    data.GetProperty("directoryCheck").ValueKind == JsonValueKind.Null,
                    "Magic mismatch was not measured at the declared anchor, or the directory was still parsed.");
                CheckReady(data, 0, 0, 0, false);
            });

        test("TASK-064 missing Overlay and out-of-file magic expose no invented bytes", () =>
        {
            string home = Path.Combine(work, "range");
            byte[] barePe = Task062InspectAndProbeTests.MakeInspectPeImage()[..0xa00];
            foreach (var (name, bytes, anchor, offset) in new[]
            {
                ("no-overlay.exe", barePe, "pe-overlay", 0),
                ("tiny.dr64", "DR64"u8.ToArray(), "head", 4)
            })
            {
                var rule = Rule() with { Extensions = [], MagicAnchor = anchor, MagicOffset = offset };
                var data = RunCli(home, Write(home, name, bytes), SaveRule(home, rule), 2);
                var magic = data.GetProperty("magicCheck");
                Require(!magic.GetProperty("matched").GetBoolean() && magic.GetProperty("actualHex").ValueKind == JsonValueKind.Null &&
                    magic.GetProperty("message").GetString() is { Length: > 0 }, "An out-of-range read reported evidence.");
            }
        });

        test("TASK-064 generic MZ is rejected before inspecting an executable's archive", () =>
        {
            string home = Path.Combine(work, "mz");
            var rule = Rule() with { MagicHex = "4D5A", Extensions = [".exe"] };
            var data = RunCli(home, Write(home, "pe.exe", Task062InspectAndProbeTests.MakeInspectPeImage()), SaveRule(home, rule), 2);
            Require(!data.GetProperty("magicCheck").GetProperty("matched").GetBoolean() &&
                data.GetProperty("directoryCheck").ValueKind == JsonValueKind.Null,
                "Generic MZ became a valid rule or triggered directory parsing.");
        });

        test("TASK-064 schema reports the exact field and independent directory failure", () =>
        {
            string home = Path.Combine(work, "schema");
            byte[] picture = Png();
            string source = Write(home, "data.dr64", Archive(("a.png", picture, picture.Length)));
            var rule = Rule();
            var spec = rule.DeclarativeSpec!;
            foreach (var (draft, field) in new[]
            {
                (rule with { DeclarativeSpec = null }, "declarativeSpec"),
                (rule with { DeclarativeSpec = spec with { Compression = "unknown" } }, "declarativeSpec.compression"),
                (rule with { DeclarativeSpec = spec with { Compression = "zlib", Entries = spec.Entries with { ExpandedLength = null } } },
                    "declarativeSpec.entries.expandedLength"),
                (rule with { DeclarativeSpec = spec with { Entries = spec.Entries with { Offset = Field(0) } } }, "declarativeSpec.entries"),
                (rule with { DeclarativeSpec = spec with { Count = new() } }, "declarativeSpec.count"),
                (rule with { Extensions = [".absent"] }, "extensions"),
                (rule with { MagicHex = "X?" }, "magicHex"),
                (rule with { MagicAnchor = "unknown" }, "magicAnchor"),
                (rule with { ExecutionKind = "reader-route", DeclarativeSpec = null, ReaderRoute = new() { Family = "shell", Tag = "ZIP" } },
                    "readerRoute")
            })
            {
                var result = RunCli(home, source, SaveRule(home, draft), 2);
                var error = result.GetProperty("schemaError");
                Require(!result.GetProperty("schemaValid").GetBoolean() && error.GetProperty("field").GetString() == field &&
                    error.GetProperty("message").GetString() is { Length: > 0 } &&
                    result.GetProperty("magicCheck").ValueKind == JsonValueKind.Null, "Imprecise schema failure for " + field);
                CheckReady(result, 0, 0, 0, false);
            }
            var unreadable = RunCli(home, source, SaveRule(home, rule with { DeclarativeSpec = spec with { DirectoryOffset = 999 } }), 2);
            Require(unreadable.GetProperty("schemaValid").GetBoolean() &&
                !unreadable.GetProperty("directoryCheck").GetProperty("readable").GetBoolean() &&
                unreadable.GetProperty("directoryCheck").GetProperty("message").GetString()!.Contains("越界", StringComparison.Ordinal),
                "A valid rule with an unreadable directory was misclassified.");
            CheckReady(unreadable, 0, 0, 0, false);
        });

        test("TASK-064 explicit null mechanical draft fields get CLI schema diagnostics", () =>
        {
            string home = Path.Combine(work, "null-draft-fields");
            byte[] picture = Png();
            string source = Write(home, "data.dr64", Archive(("a.png", picture, picture.Length)));
            foreach (string field in new[] { "count", "entries", "compression" })
            {
                var draft = JsonSerializer.SerializeToNode(Rule(), DataJson.LineOptions)!.AsObject();
                draft["declarativeSpec"]![field] = null;
                string proposal = Write(home, "rule.json", Encoding.UTF8.GetBytes(draft.ToJsonString(DataJson.LineOptions)));
                var data = RunCli(home, source, proposal, 2);
                Require(!data.GetProperty("schemaValid").GetBoolean() &&
                    data.GetProperty("schemaError").GetProperty("field").GetString() == "declarativeSpec." + field,
                    "A null rule field bypassed the structured schema checks.");
                CheckReady(data, 0, 0, 0, false);
            }
        });

        test("TASK-064 corrupt payload diagnostics do not hide other samples and never read past the requested limit", () =>
        {
            string home = Path.Combine(work, "separate-stages");
            byte[] png = Png();
            byte[] compressed = Task063DecodeAndDeclarativeCompressionTests.CompressFixture("zlib", png);
            string source = Write(home, "data.dr64", Archive(("first.png", compressed, png.Length),
                ("broken.png", compressed[..^3], png.Length), ("third.png", compressed, png.Length)));
            string proposal = SaveRule(home, Rule("zlib"));
            CheckReady(RunCli(home, source, proposal, 0, "1"), 1, 1, 0, true);
            var data = RunCli(home, source, proposal, 2, "3");
            var samples = data.GetProperty("samples");
            Require(data.GetProperty("directoryCheck").GetProperty("readable").GetBoolean() &&
                samples[1].GetProperty("name").GetString() == "broken.png" &&
                samples[1].GetProperty("error").GetString() is { Length: > 0 } &&
                samples[2].GetProperty("verified").GetBoolean(), "Payload corruption was treated as a failed directory or suppressed later results.");
            CheckReady(data, 3, 2, 1, false);
        });

        test("TASK-064 default and explicit sample limits cover exactly the first 10 or 32 rows", () =>
        {
            string home = Path.Combine(work, "row-limit");
            byte[] picture = Png();
            var rows = Enumerable.Range(0, 35).Select(i => ($"asset-{i}.png", picture, picture.Length)).ToArray();
            string source = Write(home, "data.dr64", Archive(rows));
            string proposal = SaveRule(home, Rule() with { MagicHex = null });
            var first = RunCli(home, source, proposal, 0);
            CheckReady(first, 10, 10, 0, true);
            Require(first.GetProperty("magicCheck").GetProperty("actualHex").ValueKind == JsonValueKind.Null,
                "An absent magic claim fabricated a byte comparison.");
            var last = RunCli(home, source, proposal, 0, "32");
            CheckReady(last, 32, 32, 0, true);
            Require(last.GetProperty("samples")[31].GetProperty("index").GetInt32() == 31, "The sample limit reordered or omitted early entries.");
        });

        test("TASK-064 oversized rows are reported before a payload read", () =>
        {
            string home = Path.Combine(work, "budget");
            const int large = 16 * 1024 * 1024 + 1;
            byte[] prefix = Archive(("huge.bin", [], large));
            Put(prefix, Header + 28, large);
            string source = Write(home, "data.dr64", prefix);
            using (var file = File.OpenWrite(source)) file.SetLength(Header + Row + large);
            var data = RunCli(home, source, SaveRule(home, Rule()), 2, "1");
            var item = data.GetProperty("samples")[0];
            Require(data.GetProperty("directoryCheck").GetProperty("readable").GetBoolean() &&
                item.GetProperty("storedSize").GetInt64() == large &&
                item.GetProperty("decodedSize").ValueKind == JsonValueKind.Null &&
                item.GetProperty("error").GetString()!.Contains("预算", StringComparison.Ordinal),
                "The sample budget was applied after reading the oversized row.");
            CheckReady(data, 1, 0, 1, false);
        });

        test("TASK-064 noise and a truncated public image header cannot supply verified evidence", () =>
        {
            string home = Path.Combine(work, "unverified");
            var noise = new byte[90];
            new Random(64).NextBytes(noise);
            string source = Write(home, "data.dr64", Archive(("noise.bin", noise, noise.Length)));
            string proposal = SaveRule(home, Rule());
            var data = RunCli(home, source, proposal, 2);
            var sample = data.GetProperty("samples")[0];
            Require(!sample.GetProperty("verified").GetBoolean() && sample.GetProperty("verifiedKind").ValueKind == JsonValueKind.Null &&
                sample.GetProperty("headHex").GetString() == Convert.ToHexString(noise.AsSpan(0, 16)),
                "The opaque payload was not surfaced as unverified bytes.");
            CheckReady(data, 1, 0, 0, false);

            byte[] pngHeader = Png()[..8];
            source = Write(home, "truncated.dr64", Archive(("fake.png", pngHeader, pngHeader.Length)));
            CheckReady(RunCli(home, source, proposal, 2), 1, 0, 1, false);
        });

        test("TASK-064 dry-run rejects nonmechanical rules and every writing or unsafe source argument", () =>
        {
            string home = Path.Combine(work, "arguments");
            string original = Path.Combine(home, "game");
            byte[] picture = Png();
            string source = Write(original, "data.dr64", Archive(("a.png", picture, picture.Length)));
            string proposal = SaveRule(home, Rule());
            string ai = SaveRule(home, new() { ExecutionKind = "ai-recipe" }, file: "ai.json");
            var reply = InvokeFromDirectory(Locate(), home, "local-engine", "dry-run", source, "--proposal", ai, "--quiet");
            Expect(reply, 1, Command);
            Require(reply.Json.GetProperty("error").GetProperty("message").GetString()!.Contains("机械", StringComparison.Ordinal),
                "Nonmechanical rejection was not explained.");
            foreach (string limit in new[] { "0", "33" }) RunCli(home, source, proposal, 1, limit);
            RunCli(home, original, proposal, 1);
            RunCli(home, Path.Combine(original, "..", "game", "data.dr64"), proposal, 1);
            string report = Path.Combine(home, "forbidden.json");
            Expect(Invoke("local-engine", "dry-run", source, "--proposal", proposal, "--output-json", report, "--quiet"), 1, Command);
            Expect(Invoke("local-engine", "dry-run", source, "--quiet"), 1, Command);
            Require(!File.Exists(report), "A write-producing option was accepted.");

            string link = Path.Combine(home, "junction");
            try
            {
                if (OperatingSystem.IsWindows()) Task045EngineUpdateHardeningTests.CreateJunction(link, original);
                else Directory.CreateSymbolicLink(link, original);
                RunCli(home, Path.Combine(link, "data.dr64"), proposal, 1);
            }
            finally { if (Directory.Exists(link)) Directory.Delete(link); }
        });

        foreach (bool framed in new[] { false, true })
            test($"TASK-064 {(framed ? "Content-Length" : "NDJSON")} MCP lists all tools and runs a minimal inline rule", () =>
            {
                string home = Path.Combine(work, framed ? "mcp-frames" : "mcp-lines");
                byte[] picture = Png();
                string source = Write(home, "data.dr64", Archive(("inline.png", picture, picture.Length)));
                using var client = new Task031McpClient(home, quiet: true);
                client.Initialize(contentLength: framed);
                var tools = client.Request("tools/list", contentLength: framed).GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
                Require(tools.Length == Task031McpClient.ToolNames.Length, "MCP catalog does not agree with the new tool count.");
                var schema = tools.Single(tool => tool.GetProperty("name").GetString() == Tool).GetProperty("inputSchema");
                var fields = schema.GetProperty("properties");
                Require(!fields.TryGetProperty("project", out _) && fields.GetProperty("sampleLimit").GetProperty("maximum").GetInt32() == 32 &&
                    fields.GetProperty("proposal").GetProperty("properties").GetProperty("executionKind").GetProperty("enum").GetArrayLength() == 2,
                    "The dry-run tool advertises the wrong proposal schema.");
                var rule = Rule();
                var dataBefore = Snapshot(home);
                var data = client.Call(Tool, new { sourcePackage = source, proposal = new
                    { rule.ExecutionKind, rule.MagicHex, rule.DeclarativeSpec }, sampleLimit = 1 }, contentLength: framed).GetProperty("data");
                CheckReady(data, 1, 1, 0, true);
                CheckSample(data.GetProperty("samples")[0], 0, "inline.png", Header + Row, picture.Length, picture, "png");
                var draft = JsonSerializer.SerializeToNode(rule, DataJson.LineOptions)!.AsObject();
                draft["declarativeSpec"]!["count"] = null;
                var malformed = client.Call(Tool, new { sourcePackage = source, proposal = draft },
                    exitCode: 2, contentLength: framed).GetProperty("data");
                Require(!malformed.GetProperty("schemaValid").GetBoolean() &&
                    malformed.GetProperty("schemaError").GetProperty("field").GetString() == "declarativeSpec.count",
                    "MCP bypassed the schema checks for a null rule field.");
                CheckReady(malformed, 0, 0, 0, false);
                var invalidEnvelope = client.Request("tools/call", new { name = Tool, arguments = new
                    { sourcePackage = source, proposal = (object?)null } }, contentLength: framed);
                Require(invalidEnvelope.TryGetProperty("error", out var invalid) &&
                    invalid.GetProperty("code").GetInt32() == -32602, "MCP accepted a null proposal object.");
                var caps = client.Call("bluebox_capabilities", new { summary = true }, contentLength: framed).GetProperty("data");
                Require(caps.GetProperty("counts").GetProperty("mcpTools").GetInt32() == tools.Length &&
                    caps.GetProperty("counts").GetProperty("operations").GetInt32() == 36 &&
                    dataBefore.SequenceEqual(Snapshot(home)), "Capabilities drifted or the MCP tool wrote into the fixture directory.");
            });
    }

    private static DeclarativeArchiveField Field(int offset) => new() { Offset = offset, Width = 4 };
    private static LocalEngineProposal Rule(string codec = "none") => new()
    {
        ExecutionKind = "declarative-archive", MagicHex = Magic, Extensions = [".dr64"],
        DeclarativeSpec = new()
        {
            Count = Field(4), DirectoryOffset = Header, Compression = codec,
            Entries = new() { NameLength = 24, RecordSize = Row, Offset = Field(24), StoredLength = Field(28), ExpandedLength = Field(32) }
        }
    };

    private static byte[] Archive(params (string Name, byte[] Stored, int Expanded)[] entries)
    {
        int at = Header + Row * entries.Length;
        byte[] result = new byte[at + entries.Sum(entry => entry.Stored.Length)];
        "DR64"u8.CopyTo(result);
        Put(result, 4, entries.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            int row = Header + Row * i;
            Encoding.ASCII.GetBytes(entry.Name, result.AsSpan(row, 24));
            Put(result, row + 24, at);
            Put(result, row + 28, entry.Stored.Length);
            Put(result, row + 32, entry.Expanded);
            entry.Stored.CopyTo(result.AsSpan(at));
            at += entry.Stored.Length;
        }
        return result;
    }

    private static void Put(byte[] bytes, int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), value);
    private static byte[] Png() => PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [9, 57, 101, 255] });

    private static string Write(string home, string name, byte[] bytes)
    {
        Directory.CreateDirectory(home);
        string path = Path.Combine(home, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string SaveRule(string home, LocalEngineProposal proposal, bool minimal = false, string file = "rule.json")
    {
        var json = JsonSerializer.SerializeToNode(proposal, DataJson.LineOptions)!.AsObject();
        if (minimal)
            foreach (string name in new[] { "name", "engineId", "summary" })
                json.Remove(name);
        if (proposal.Extensions.Length == 0) json.Remove("extensions");
        return Write(home, file, Encoding.UTF8.GetBytes(json.ToJsonString(DataJson.LineOptions)));
    }

    private static JsonElement RunCli(string work, string source, string proposal, int exit, string? limit = null)
    {
        string[] args = ["local-engine", "dry-run", source, "--proposal", proposal, "--quiet"];
        if (limit != null) args = [.. args, "--sample-limit", limit];
        var reply = InvokeFromDirectory(Locate(), work, args);
        Expect(reply, exit, Command);
        if (exit == 2) Require(reply.Json.GetProperty("warnings").GetArrayLength() != 0, "A partial result lacked a diagnostic.");
        return reply.Data;
    }

    private static void CheckReady(JsonElement data, int sampled, int verified, int failed, bool ready)
    {
        var summary = data.GetProperty("summary");
        Require(summary.GetProperty("sampledCount").GetInt32() == sampled &&
            summary.GetProperty("verifiedCount").GetInt32() == verified &&
            summary.GetProperty("failedCount").GetInt32() == failed &&
            summary.GetProperty("readyForProposal").GetBoolean() == ready &&
            summary.GetProperty("nextStep").GetString() is { Length: > 0 } &&
            data.GetProperty("samples").GetArrayLength() == sampled, "The dry-run summary does not match its actual samples.");
    }

    private static void CheckSample(JsonElement sample, int index, string name, long? offset, int? stored, byte[] expected, string kind)
    {
        Require(sample.GetProperty("index").GetInt32() == index && sample.GetProperty("name").GetString() == name &&
            (offset.HasValue ? sample.GetProperty("offset").GetInt64() == offset : sample.GetProperty("offset").ValueKind == JsonValueKind.Null) &&
            (!stored.HasValue || sample.GetProperty("storedSize").GetInt64() == stored) &&
            sample.GetProperty("decodedSize").GetInt64() == expected.Length &&
            sample.GetProperty("headHex").GetString() == Convert.ToHexString(expected.AsSpan(0, Math.Min(16, expected.Length))) &&
            sample.GetProperty("verified").GetBoolean() && sample.GetProperty("verifiedKind").GetString() == kind &&
            sample.GetProperty("error").ValueKind == JsonValueKind.Null, "The result did not prove the expected decoded bytes and entry coordinates.");
    }

    private static string[] Snapshot(string root)
    {
        if (!Directory.Exists(root)) return ["(absent)"];
        return Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(path => Directory.Exists(path) ? Path.GetRelativePath(root, path) + "/" :
                Path.GetRelativePath(root, path) + "|" + File.GetLastWriteTimeUtc(path).Ticks.ToString(CultureInfo.InvariantCulture) + "|" + SafeFiles.HashFile(path))
            .ToArray();
    }
}
