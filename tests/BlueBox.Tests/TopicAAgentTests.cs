using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicAAgentTests
{
    public static void Run(Action<string, Action> test, string root)
    {
        RoundTests.Run(test, root);
        string work = Directory.CreateDirectory(Path.Combine(root, "topic-a5")).FullName;
        string portable = Path.Combine(work, "portable");
        string exe = Task032WorkspaceTests.CopyCli(portable);
        Task031McpClient Session()
        {
            var client = new Task031McpClient(work, executable: exe);
            client.Initialize();
            return client;
        }

        test("A3/A6 tool summaries, revisions, offline CLI/MCP and reference search", () =>
        {
            var card = new LibraryTool("test-a5", "Match voice IDs", "audio", "pair audio by exact labels", "python",
                "print usage", ["pair"], [".wav"], [], ["fixture"], []);
            const string script = "# private-content";
            using var client = Session();
            var saved = client.Call("bluebox_tool_manage", new { action = "save", id = card.Id, expectedRevision = 0, tool = card, script });
            Require(!saved.ToString().Contains(script) && saved.GetProperty("data").GetProperty("revision").GetInt32() == 1,
                "Tool save leaked source or lost the revision.");
            var query = client.Call("bluebox_tool_search", new { extension = ".wav", source = "local", noSemantic = true });
            Require(query.GetProperty("data").GetProperty("items").GetArrayLength() == 1 && !query.ToString().Contains(script), "Wrong candidate.");
            var path = Path.Combine(work, "change.json");
            DataJson.Save(path, new { action = "save", id = card.Id, expectedRevision = 1, tool = card, script = "# improved" });
            Expect(InvokeFrom(exe, "tool-library", "manage", path, "--quiet"), 0);
            Require(client.Call("bluebox_tool_get", new { id = card.Id }).GetProperty("data").GetProperty("script").GetString() == "# improved",
                "MCP did not observe CLI edit.");
            client.Call("bluebox_tool_manage", new { action = "restore-backup", id = card.Id, expectedRevision = 2 });
            Require(InvokeFrom(exe, "tool-library", "get", card.Id, "--quiet").Data.GetProperty("script").GetString() == script, "Source not restored.");
            client.Call("bluebox_tool_manage", new { action = "delete", id = card.Id, expectedRevision = 3 });
            Require(client.Call("bluebox_tool_list", new { source = "local" }).GetProperty("data").GetProperty("total").GetInt32() == 0, "Delete not visible.");
            Require(client.Request("tools/call", new { name = "bluebox_tool_manage", arguments = new { action = "delete", id = "a", expectedRevision = 1, script } })
                .GetProperty("error").GetProperty("code").GetInt32() == -32602, "Extra script accepted.");
            var reference = client.Call("bluebox_compatibility_search", new { query = "BISHOP" }).GetProperty("data");
            Require(JsonElement.DeepEquals(reference, InvokeFrom(exe, "compatibility", "search", "--query", "BISHOP", "--quiet").Data)
                && reference.GetProperty("items").GetArrayLength() > 0, "Reference search mismatch.");
        });

        test("TASK-114 tool search and management publish the same constraints they enforce", () =>
        {
            using var client = Session();
            var tools = client.Request("tools/list").GetProperty("result").GetProperty("tools");
            JsonElement Schema(string name) => tools.EnumerateArray().Single(x => x.GetProperty("name").GetString() == name)
                .GetProperty("inputSchema");
            var filters = Schema("bluebox_tool_search").GetProperty("anyOf").EnumerateArray()
                .Select(x => x.GetProperty("required")[0].GetString()).ToArray();
            Require(filters.Contains("query") && filters.Contains("hasPatch") && !filters.Contains("source"), "Search selector drift.");
            var schema = Schema("bluebox_tool_manage");
            var fields = schema.GetProperty("properties");
            Require(fields.GetProperty("id").GetProperty("pattern").GetString() == ToolLibrary.IdPattern &&
                JsonElement.DeepEquals(fields.GetProperty("id"), fields.GetProperty("tool").GetProperty("properties").GetProperty("id")) &&
                schema.GetProperty("else").GetProperty("properties").GetProperty("expectedRevision").GetProperty("minimum").GetInt32() == 1,
                "Manage constraints drifted.");
            void Invalid(string name, object arguments) => Require(client.Request("tools/call", new { name, arguments })
                .GetProperty("error").GetProperty("code").GetInt32() == -32602, "Malformed call accepted.");
            Invalid("bluebox_tool_search", new { source = "local", limit = 2 });
            foreach (var id in new[] { "-bad", "com1", new string('a',65), "id\n" })
                Invalid("bluebox_tool_manage", new { action = "delete", id, expectedRevision = 1 });
            foreach (string action in new[] { "delete", "restore-backup" })
                Invalid("bluebox_tool_manage", new { action, id = "valid-id", expectedRevision = 0 });
            client.Call("bluebox_tool_search", new { hasPatch = false, source = "local" });
        });

        test("A5 unrelated output and report paths cannot target either library or the submission queue", () =>
        {
            var service = new AgentCommands(portable);
            string input = Path.Combine(work, "route-test.png");
            File.WriteAllBytes(input, PgdPng.Encode(new PgdRaster { Width = 1, Height = 1, Bgra = [22, 18, 47, 255] }));
            foreach (string folder in new[] { "工具库", "Data/tool-library", "Data/community-tool-posts" })
            {
                string target = Path.Combine(portable, folder, "forbidden.png");
                bool decodeBlocked = false, reportBlocked = false;
                try { service.Decode(input, target, "png"); } catch (ArgumentException) { decodeBlocked = true; }
                try { service.CheckPortableReportTarget(target); } catch (ArgumentException) { reportBlocked = true; }
                Require(decodeBlocked && reportBlocked && !File.Exists(target), "Unprotected target " + folder);
            }
        });

        test("A5 progress token, structured schema and subsequent calls on both transports", () =>
        {
            using var client = Session();
            var tools = client.Request("tools/list").GetProperty("result").GetProperty("tools");
            Require(tools.GetArrayLength() == Task031McpClient.ToolNames.Length && tools.EnumerateArray().All(t => t.TryGetProperty("annotations", out _) &&
                t.GetProperty("outputSchema").GetProperty("type").GetString() == "object"), "Incomplete metadata.");
            foreach (bool header in new[] { false, true })
            {
                int id = client.SendRequest("tools/call", new { name = "bluebox_inspect", arguments = new { path = work },
                    _meta = new { progressToken = "a5" } }, header);
                long previous = 0;
                while (true)
                {
                    var frame = client.Receive(header, allowProgress: true);
                    if (frame.TryGetProperty("id", out var reply))
                    {
                        Require(reply.GetInt32() == id && previous > 0 && frame.TryGetProperty("result", out _), "Incorrect reply.");
                        break;
                    }
                    var p = frame.GetProperty("params");
                    Require(frame.GetProperty("method").GetString() == "notifications/progress" &&
                        p.GetProperty("progressToken").GetString() == "a5" && p.GetProperty("progress").GetInt64() > previous,
                        "Progress token or sequence mismatch.");
                    previous = p.GetProperty("progress").GetInt64();
                }
            }
            client.Call("bluebox_capabilities", new { summary = true });
        });

        test("A5 cross-session list/show/revise checks the proposal ID, revision, status and retries", () =>
        {
            string id;
            IssueDraft draft;
            using (var client = Session())
            {
                var evidence = client.Call("bluebox_issue_proposal_prepare", new
                    { report = new { command = "extract", exitCode = 2, data = new { outcome = "partial" } } }).GetProperty("data");
                draft = new IssueDraft { EvidenceId = evidence.GetProperty("evidenceId").GetString()!, Category = "bug",
                    Title = "Partial", Reproduction = "Run extraction", Actual = "Partial", Expected = "Review gaps",
                    Impact = "Uncertain", ProposedChange = "Check output", Acceptance = "Count outputs", EvidenceRefs = ["E1"] };
                id = client.Call("bluebox_issue_proposal_submit", new { draft }).GetProperty("data").GetProperty("proposalId").GetString()!;
            }
            using var next = Session();
            var row = next.Call("bluebox_issue_proposal_list").GetProperty("data").GetProperty("proposals").EnumerateArray().Single();
            Require(row.GetProperty("proposalId").GetString() == id, "Wrong draft returned.");
            var current = next.Call("bluebox_issue_proposal_show", new { id }).GetProperty("data");
            int revision = current.GetProperty("revision").GetInt32();
            draft = draft with { Title = "Updated" };
            next.Call("bluebox_issue_proposal_revise", new { id, revision, draft });
            next.Call("bluebox_issue_proposal_revise", new { id, revision, draft = draft with { Title = "Stale" } }, 3);
            next.Call("bluebox_issue_proposal_revise", new { id = "bad", revision = 2, draft }, 1);
            var repeated = next.Call("bluebox_issue_proposal_revise", new { id, revision = 2, draft }).GetProperty("data");
            Require(repeated.GetProperty("revision").GetInt32() == 2 && !repeated.GetProperty("sent").GetBoolean(), "Retry changed the draft.");
            new IssueProposalStore(portable).Review(id, 2, "deferred");
            next.Call("bluebox_issue_proposal_revise", new { id, revision = 2, draft }, 3);
        });

        test("A5 decode distinguishes incomplete, mismatched and rejected data, discards paths and raw errors", () =>
        {
            using var client = Session();
            var png = PgdPng.Encode(new PgdRaster { Width = 1, Height = 1, Bgra = [22, 18, 47, 255] });
            var broken = png.ToArray();
            broken[16] ^= 1;
            foreach (var (sample, reason) in new[] { (png[..10], "input-truncated"), ("arbitrary"u8.ToArray(), "format-mismatch"),
                (broken, "decoder-rejected"), (png, "success") })
            {
                string path = Path.Combine(work, "private-fixture-" + reason + ".png");
                File.WriteAllBytes(path, sample);
                var report = client.Call("bluebox_decode", new { path, output = path + ".out", format = "png" }, reason == "success" ? 0 : 3);
                var facts = client.Call("bluebox_issue_proposal_prepare", new { report }).GetProperty("data").GetProperty("evidence").ToString();
                Require(!facts.Contains("private-fixture") && facts.Contains(reason == "success" ? "decode.outputCount" : reason),
                    "Invalid decode projection " + facts);
            }
            var synthetic = client.Call("bluebox_issue_proposal_prepare", new { report = new { command = "decode", exitCode = 3,
                error = new { type = "private-data", message = work }, data = new { reasonCode = "private-data", format = "private-data", engine = "private-data" } } });
            Require(!synthetic.ToString().Contains("private-data") && !synthetic.ToString().Contains("topic-a5"), "Untrusted evidence escaped.");
        });

        test("A5 official PIMG failure survives reopen and routing treats mixed sources separately", () =>
        {
            string game = Directory.CreateDirectory(Path.Combine(work, "game")).FullName;
            var bytes = new byte[64];
            "PSB\0"u8.CopyTo(bytes);
            bytes[4] = 6;
            Xp3MappedTests.WriteMappedPackage(Path.Combine(game, "data.xp3"), [("ev.pimg", bytes, bytes)]);
            string output = Path.Combine(work, "project");
            using var client = Session();
            var extracted = client.Call("bluebox_extract", new { sourceRoot = game, output, noSemantic = true }, 2).GetProperty("data");
            Require(extracted.GetProperty("outcome").GetString() == "partial" &&
                extracted.GetProperty("completion").GetProperty("completeCg").GetString() == "not-verified", "Partial result misclassified.");
            var reopened = client.Call("bluebox_diagnose", new { project = output }, 2).GetProperty("data");
            foreach (var data in new[] { extracted, reopened })
            {
                var route = data.GetProperty("sourceRoutes").EnumerateArray().First(r => r.GetProperty("reader").GetString() == "XP3");
                Require(route.GetProperty("nextAction").GetString() == "issue-feedback" && route.GetProperty("stage").GetString() == "psb-index" &&
                    route.GetProperty("exported").GetInt64() == 1 && route.GetProperty("derivedState").GetString() == "incomplete",
                    "Official reader evidence missing on route " + route);
            }
            PackageCoverage[] rows = [new() { Source = "a", Format = "XP3" }, new() { Source = "b", Format = "本机引擎库" },
                new() { Source = "c", Format = "待识别封包" }];
            var mixed = AgentSourceRouting.Routes(rows, game, []);
            Require(mixed.Select(r => r.NextAction).SequenceEqual(["issue-feedback", "review-local-engine", "confirm-source-before-local-engine"]) &&
                AgentSourceRouting.Routes(rows, game, [], limited: true).All(r => r.NextAction == "check-scan-scope"), "Route lost scope.");
        });
    }
}
