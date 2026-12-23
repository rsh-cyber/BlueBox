using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task050LocalEngineProtocolTests
{
    private const string ProposeTool = "bluebox_local_engine_propose";
    private const string ListTool = "bluebox_local_engine_list";
    private static readonly object Proposal = new
    {
        name = "Task050 protocol fixture", engineId = "task050-protocol", executionKind = "ai-recipe",
        extensions = new[] { ".bbtf" }, magicOffset = 0, magicHex = "42425446",
        summary = "A synthetic archive used for a transport fixture.", algorithmNotes = "Verified on the supplied local fixture."
    };

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-050 MCP lists and creates pending proposals without formal engine management", () =>
        {
            string work = Path.Combine(root, "task050-mcp");
            string portable = Path.Combine(work, "portable");
            string executable = Task032WorkspaceTests.CopyCli(portable);
            using var client = new Task031McpClient(work, executable: executable);
            client.Initialize();
            var tools = client.Request("tools/list").GetProperty("result").GetProperty("tools");
            var names = tools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString())
                .Where(name => name!.StartsWith("bluebox_local_engine_", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
            Require(names.SetEquals([ListTool, "bluebox_local_engine_preflight", "bluebox_local_engine_dry_run", "bluebox_local_engine_verify_oracle", ProposeTool, "bluebox_local_engine_withdraw"]),
                "MCP must advertise local engine inspection and proposal tools without formal engine management.");
            var schema = tools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == ProposeTool)
                .GetProperty("inputSchema");
            var properties = schema.GetProperty("properties");
            var proposalSchema = properties.GetProperty("proposal");
            Require(schema.GetProperty("type").GetString() == "object" && !schema.GetProperty("additionalProperties").GetBoolean() &&
                schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()).ToHashSet()
                    .SetEquals(["sourcePackage", "project", "proposal"]) &&
                proposalSchema.GetProperty("type").GetString() == "object" &&
                !proposalSchema.GetProperty("additionalProperties").GetBoolean() &&
                proposalSchema.GetProperty("properties").TryGetProperty("declarativeSpec", out _),
                "MCP proposal must describe a closed, structured proposal object.");

            var (sourcePackage, project) = CreateIngestedFixture(work, executable);
            var empty = client.Call(ListTool).GetProperty("data");
            Require(empty.GetProperty("pending").GetArrayLength() == 0 && empty.GetProperty("confirmed").GetArrayLength() == 0,
                "Isolated MCP library was not initially empty.");
            var fresh = client.Call(ProposeTool, new { sourcePackage, project, proposal = Proposal }).GetProperty("data");
            string id = fresh.GetProperty("proposal").GetProperty("id").GetString()!;
            Require(fresh.GetProperty("confirmationRequired").GetBoolean(), "MCP proposal did not require user confirmation.");

            foreach (string operation in new[] { "confirm", "delete", "reject", "rollback" })
                ExpectInvalidParams(client, "bluebox_local_engine_" + operation, new { id });
            ExpectInvalidParams(client, ProposeTool, new { sourcePackage, project, proposal = "proposal.json" });
            string proposalProperties = JsonSerializer.Serialize(Proposal, DataJson.LineOptions)[1..];
            using var duplicate = JsonDocument.Parse("{\"name\":\"first\"," + proposalProperties);
            ExpectInvalidParams(client, ProposeTool, new { sourcePackage, project, proposal = duplicate.RootElement });
            using var forged = JsonDocument.Parse("{\"confirmedUtc\":\"2026-01-01\"," + proposalProperties);
            ExpectInvalidParams(client, ProposeTool, new { sourcePackage, project, proposal = forged.RootElement });

            string engineDirectory = Path.Combine(portable, "Data", "engine-library");
            string active = Path.Combine(engineDirectory, "local-engines.jsonl");
            string stagedDir = Path.Combine(work, "staged");
            client.Call("bluebox_decode", new { path = Path.Combine(stagedDir, "verified.png"), output = active }, exitCode: 1);
            client.Call("bluebox_ingest", new { stagedDir, output = engineDirectory }, exitCode: 1);
            client.Call("bluebox_ingest", new { stagedDir, output = Path.Combine(work, "blocked"), register = true, settingsPath = active }, exitCode: 1);

            var after = client.Call(ListTool).GetProperty("data");
            Require(after.GetProperty("confirmed").GetArrayLength() == 0 &&
                after.GetProperty("pending").EnumerateArray().Single().GetProperty("id").GetString() == id &&
                !File.Exists(active) && !Directory.Exists(Path.Combine(work, "blocked")) &&
                client.Call("bluebox_db_query", new { ext = ".bbtf" }).GetProperty("data").GetProperty("localEngines").GetArrayLength() == 0,
                "A proposed local engine became active or disappeared through MCP.");
            client.End();
        });

        test("TASK-050 CLI isolates its library, protects engine files, and requires interactive management", () =>
        {
            string work = Path.Combine(root, "task050-local-engine-cli");
            string executable = Locate();
            string portable = Path.Combine(work, "portable");
            var (sourcePackage, project) = CreateIngestedFixture(work, executable);
            string file = Path.Combine(work, "proposal.json");
            File.WriteAllText(file, JsonSerializer.Serialize(Proposal, DataJson.LineOptions));
            var proposed = InvokeFrom(executable, "local-engine", "propose", sourcePackage, "--project", project,
                "--proposal", file, "--portable-root", portable, "--quiet");
            Expect(proposed, 0, "local-engine propose");
            string id = proposed.Data.GetProperty("proposal").GetProperty("id").GetString()!;

            string settings = Path.Combine(portable, "Data", "settings.json");
            var listed = InvokeFrom(executable, "local-engine", "list", "--settings-path", settings, "--quiet");
            Expect(listed, 0, "local-engine list");
            Require(listed.Data.GetProperty("pending").EnumerateArray().Single().GetProperty("id").GetString() == id &&
                listed.Data.GetProperty("confirmed").GetArrayLength() == 0 && !File.Exists(settings),
                "Explicit settings-path must select the same isolated engine library without writing settings.");

            string active = Path.Combine(portable, "Data", "engine-library", "local-engines.jsonl");
            var report = InvokeFrom(executable, "local-engine", "list", "--portable-root", portable, "--output-json", active, "--quiet");
            Expect(report, 1, "local-engine list");
            Require(!File.Exists(active), "CLI JSON report reached the local engine storage file.");

            foreach (string operation in new[] { "confirm", "delete", "reject" })
                Expect(InvokeWithInput(executable, id, "local-engine", operation, id, "--portable-root", portable, "--quiet"),
                    1, "local-engine " + operation);
            var inventory = new LocalEngineStore(portable).List(CancellationToken.None);
            Require(inventory.Pending.Single().Id == id && inventory.Confirmed.Count == 0,
                "Redirected input changed the local engine library.");

            new LocalEngineStore(portable).ConfirmProposal(id, CancellationToken.None);
            var query = InvokeFrom(executable, "db", "query", "--ext", "bbtf", "--portable-root", portable, "--quiet");
            Expect(query, 0, "db query");
            var confirmed = query.Data.GetProperty("localEngines").EnumerateArray().Single();
            var caps = confirmed.GetProperty("capabilities");
            Require(query.Data.GetProperty("formats").GetArrayLength() == 0 &&
                confirmed.GetProperty("id").GetString() == id &&
                caps.GetProperty("readOnly").GetBoolean() && !caps.GetProperty("repack").GetBoolean() &&
                caps.GetProperty("kind").GetString() == "unspecified" &&
                !caps.GetProperty("extract").GetBoolean() && caps.GetProperty("aiRecipeOnly").GetBoolean() &&
                caps.GetProperty("recognition").GetString() == "signature" &&
                caps.GetProperty("verification").GetString() == "local-ai-recipe",
                "The confirmed ai-recipe local record must expose accurate read-only capability matrix.");

            var kindImage = InvokeFrom(executable, "db", "query", "--kind", "image", "--portable-root", portable, "--quiet");
            Expect(kindImage, 0, "db query");
            Require(!kindImage.Data.GetProperty("filters").GetProperty("localEngineKindFilterApplied").GetBoolean() &&
                kindImage.Data.GetProperty("localEngines").EnumerateArray().Any(e => e.GetProperty("id").GetString() == id),
                "Filtering official formats by kind must not silently drop confirmed local ai-recipes.");

            var capInspect = InvokeFrom(executable, "db", "query", "--capability", "inspect-only", "--portable-root", portable, "--quiet");
            Expect(capInspect, 0, "db query");
            Require(capInspect.Data.GetProperty("localEngines").EnumerateArray().Select(e => e.GetProperty("id").GetString()).SequenceEqual([id]),
                "capability=inspect-only must retain ai-recipe local engines.");

            var capExtract = InvokeFrom(executable, "db", "query", "--capability", "extract", "--portable-root", portable, "--quiet");
            Expect(capExtract, 0, "db query");
            Require(capExtract.Data.GetProperty("localEngines").GetArrayLength() == 0,
                "capability=extract must not include ai-recipe-only local engines.");

            var capDecode = InvokeFrom(executable, "db", "query", "--capability", "decode", "--portable-root", portable, "--quiet");
            Expect(capDecode, 0, "db query");
            Require(capDecode.Data.GetProperty("localEngines").GetArrayLength() == 0,
                "Media-specific capability filter must not misreport archive/recipe local engines.");
        });

        test("TASK-050 CLI uses one isolated library from patch and confirmation through extraction and rollback", () =>
        {
            string work = Path.Combine(root, "task050-local-engine-workflow");
            string executable = Task032WorkspaceTests.CopyCli(Path.Combine(work, "runtime"));
            string portable = Path.Combine(work, "portable");
            var (sourcePackage, project) = CreateIngestedFixture(work, executable);
            string game = Path.GetDirectoryName(sourcePackage)!;
            byte[] picture = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [21, 62, 163, 255] });
            WriteArchive(sourcePackage, picture);
            string patch = Directory.CreateDirectory(Path.Combine(work, "patch")).FullName;
            File.WriteAllBytes(Path.Combine(patch, "extra.png"), picture);
            DataJson.Save(Path.Combine(patch, "patch-manifest.json"), new { schemaVersion = 1, addAssets = new[] { new { path = "extra.png" } } });
            string snapshotId = Isolated("patch", project, "--patch", patch).GetProperty("snapshotId").GetString()!;

            string file = Path.Combine(work, "proposal.json");
            DataJson.Save(file, new LocalEngineProposal
            {
                Name = "Isolated CLI archive", EngineId = "task050-portable", ExecutionKind = "declarative-archive",
                MagicHex = "42425446", Extensions = [".bbtf"], BoundSnapshotId = snapshotId,
                DeclarativeSpec = new DeclarativeArchiveSpec
                {
                    Count = new DeclarativeArchiveField { Offset = 4, Width = 4 }, DirectoryOffset = 8,
                    Entries = new DeclarativeArchiveEntrySpec
                    {
                        NameLength = 16, RecordSize = 24, Offset = new DeclarativeArchiveField { Offset = 16, Width = 4 },
                        StoredLength = new DeclarativeArchiveField { Offset = 20, Width = 4 }
                    }
                }
            });
            string id = Isolated("local-engine", "propose", sourcePackage, "--project", project, "--proposal", file)
                .GetProperty("proposal").GetProperty("id").GetString()!;
            var store = new LocalEngineStore(portable);
            store.ConfirmProposal(id);

            var mechQuery = Isolated("db", "query", "--capability", "extract");
            var mechRow = mechQuery.GetProperty("localEngines").EnumerateArray().Single(e => e.GetProperty("id").GetString() == id);
            var mechCaps = mechRow.GetProperty("capabilities");
            Require(mechCaps.GetProperty("readOnly").GetBoolean() && !mechCaps.GetProperty("repack").GetBoolean() &&
                mechCaps.GetProperty("extract").GetBoolean() && !mechCaps.GetProperty("aiRecipeOnly").GetBoolean() &&
                mechCaps.GetProperty("verification").GetString() == "local-confirmed",
                "Confirmed declarative-archive local engine matrix mismatch.");

            var defaultScan = InvokeFrom(executable, "scan", game, "--quiet");
            Require(defaultScan.Json.GetProperty("ok").GetBoolean() &&
                defaultScan.Data.GetProperty("localEngineMatches").GetArrayLength() == 0,
                "The confirmed rule leaked into the executable's default library.");
            CheckMatch(Isolated("scan", game));
            CheckMatch(Isolated("diagnose", project));

            string output = Path.Combine(work, "extracted");
            CheckMatch(Isolated("extract", game, "--output", output, "--no-compose", "--no-semantic"));
            var extracted = ProjectRepository.Open(output).Assets.Single(asset => asset.Name == "extra.png");
            Require(File.ReadAllBytes(extracted.RawPath).SequenceEqual(picture), "CLI extraction did not preserve the verified archive payload.");

            var rollback = Isolated("rollback", project, "--snapshot", snapshotId);
            Require(rollback.GetProperty("rolledBackSnapshots").EnumerateArray().Any(snapshot => snapshot.GetString() == snapshotId),
                "CLI rollback did not restore the selected snapshot.");
            Require(store.List().Confirmed.Count == 0 && Isolated("scan", game).GetProperty("localEngineMatches").GetArrayLength() == 0,
                "CLI rollback left the isolated snapshot's rule active.");

            JsonElement Isolated(params string[] args)
            {
                var result = InvokeFrom(executable, [.. args, "--portable-root", portable, "--quiet"]);
                Require(result.Json.GetProperty("ok").GetBoolean(), $"Isolated CLI operation failed: {result.Json}");
                return result.Data;
            }

            void CheckMatch(JsonElement data)
            {
                Require(data.GetProperty("resolutionTier").GetString() == "local-mechanical" &&
                    data.GetProperty("localEngineMatches").EnumerateArray().Single().GetProperty("id").GetString() == id,
                    $"CLI did not use the confirmed isolated rule: {data}");
            }
        });
    }

    private static void WriteArchive(string path, byte[] picture)
    {
        byte[] archive = new byte[32 + picture.Length];
        "BBTF"u8.CopyTo(archive);
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(4), 1);
        "extra.png"u8.CopyTo(archive.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(24), 32);
        BinaryPrimitives.WriteInt32LittleEndian(archive.AsSpan(28), picture.Length);
        picture.CopyTo(archive.AsSpan(32));
        File.WriteAllBytes(path, archive);
    }

    private static (string SourcePackage, string Project) CreateIngestedFixture(string work, string executable)
    {
        string source = Path.Combine(work, "game");
        string staged = Path.Combine(work, "staged");
        string project = Path.Combine(work, "project");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(staged);
        string package = Path.Combine(source, "sample.bbtf");
        File.WriteAllBytes(package, "BBTF synthetic witness"u8.ToArray());
        File.WriteAllBytes(Path.Combine(staged, "verified.png"), Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
        Expect(InvokeFrom(executable, "ingest", staged, "--output", project, "--source-root", source, "--quiet"), 0, "ingest");
        return (package, project);
    }

    private static void ExpectInvalidParams(Task031McpClient client, string name, object arguments)
    {
        var reply = client.Request("tools/call", new { name, arguments });
        Require(reply.TryGetProperty("error", out var error) && error.GetProperty("code").GetInt32() == -32602,
            $"MCP accepted an unsupported action or argument for {name}: {reply}");
    }
}
