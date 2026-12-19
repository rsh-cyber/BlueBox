using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task052ProtocolTests
{
    private const string CapabilitiesTool = "bluebox_capabilities";
    private const string ProposeTool = "bluebox_local_engine_propose";
    private const string WithdrawTool = "bluebox_local_engine_withdraw";
    private const string ListTool = "bluebox_local_engine_list";

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-052 capabilities summary reports counts and all MCP tools", () =>
        {
            var full = Invoke("capabilities", "--quiet");
            var summary = Invoke("capabilities", "--summary", "--quiet");
            Expect(full, 0, "capabilities");
            Expect(summary, 0, "capabilities");
            Require(summary.Stdout.Length * 4 < full.Stdout.Length &&
                !summary.Data.TryGetProperty("readerPlanIds", out _) && !summary.Data.TryGetProperty("formats", out _) &&
                summary.Data.GetProperty("version").GetString() == AppUpdateService.CurrentVersion &&
                summary.Data.GetProperty("inferenceMode").GetString() == "rules" &&
                JsonElement.DeepEquals(summary.Data.GetProperty("strategyModel"), full.Data.GetProperty("strategyModel")) &&
                JsonElement.DeepEquals(summary.Data.GetProperty("embedding"), full.Data.GetProperty("embedding")),
                "The CLI summary omitted runtime model status or returned the full catalog.");
            var counts = summary.Data.GetProperty("counts");
            foreach (string category in new[] { "engines", "formats", "archives", "decoders", "scriptParsers", "operations" })
                Require(counts.GetProperty(category).GetInt32() == full.Data.GetProperty(category).GetArrayLength(),
                    $"Summary count for {category} differs from the full capability registry.");

            using var client = new Task031McpClient(Path.Combine(root, "task052-summary"));
            client.Initialize(contentLength: true);
            var tools = client.Request("tools/list", contentLength: true).GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
            var names = tools.Select(tool => tool.GetProperty("name").GetString()).ToHashSet();
            Require(tools.Length == Task031McpClient.ToolNames.Length && names.Contains(WithdrawTool) && names.Contains("bluebox_rollback") && names.Contains("bluebox_probe") &&
                !names.Overlaps(["bluebox_local_engine_confirm", "bluebox_local_engine_delete", "bluebox_local_engine_rollback"]),
                "MCP must advertise pending withdrawal and project rollback without formal engine management.");
            var mcp = client.Call(CapabilitiesTool, new { summary = true }, contentLength: true).GetProperty("data");
            var toolSchema = tools.Single(tool => tool.GetProperty("name").GetString() == CapabilitiesTool).GetProperty("inputSchema");
            Require(mcp.GetProperty("mcp").GetProperty("tools").EnumerateArray().Select(item => item.GetString()).ToHashSet().SetEquals(names) &&
                counts.GetProperty("mcpTools").GetInt32() == tools.Length &&
                !mcp.TryGetProperty("readerPlanIds", out _) &&
                client.Call(CapabilitiesTool, new { summary = false }, contentLength: true).GetProperty("data").TryGetProperty("readerPlanIds", out _) &&
                toolSchema.GetProperty("properties").GetProperty("summary").GetProperty("type").GetString() == "boolean" &&
                toolSchema.GetProperty("required").GetArrayLength() == 0,
                "The MCP summary does not agree with its advertised count, flag type or default.");
            ExpectInvalidParams(client, CapabilitiesTool, new { summary = "true" }, contentLength: true);
            client.End();
        });

        test("TASK-052 CLI and MCP withdraw pending drafts while preserving confirmed versions", () =>
        {
            string work = Path.Combine(root, "task052-withdraw");
            string portable = Path.Combine(work, "portable");
            string executable = Task032WorkspaceTests.CopyCli(portable);
            string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
            string stage = Directory.CreateDirectory(Path.Combine(work, "staged")).FullName;
            string project = Path.Combine(work, "project");
            string sourcePackage = Path.Combine(source, "sample.bbtf");
            File.WriteAllBytes(sourcePackage, "BBTF synthetic witness"u8.ToArray());
            File.WriteAllBytes(Path.Combine(stage, "verified.png"),
                PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [13, 31, 63, 255] }));
            Expect(InvokeFrom(executable, "ingest", stage, "--output", project, "--source-root", source, "--quiet"), 0, "ingest");

            var proposal = new LocalEngineProposal
            {
                Name = "TASK-052 protocol sample", EngineId = "task052-protocol", ExecutionKind = "ai-recipe", Extensions = [".bbtf"],
                MagicHex = "42425446", AlgorithmNotes = "Verified on an isolated sample."
            };
            using var client = new Task031McpClient(work, executable: executable);
            client.Initialize();
            var initial = client.Call(ProposeTool, new { sourcePackage, project, proposal });
            Require(initial.GetProperty("warnings").EnumerateArray().Any(warning =>
                warning.GetString() == "提案已进入待确认池。请在桌面端「AI 共解 → 本机引擎」或「设置 → 使用说明 → 本机引擎」审阅并点击确认写入，或在本机交互式终端运行 local-engine confirm <id>。"),
                "Propose does not direct users to both desktop review entries and the interactive terminal.");
            var pending = initial.GetProperty("data").GetProperty("proposal");
            string id = pending.GetProperty("id").GetString()!;
            string lineageId = pending.GetProperty("lineageId").GetString()!;
            var store = new LocalEngineStore(portable);
            store.ConfirmProposal(id);

            ExpectInvalidParams(client, WithdrawTool, new { });
            ExpectInvalidParams(client, WithdrawTool, new { id = " " });
            ExpectInvalidParams(client, WithdrawTool, new { id, lineageId });
            client.Call(WithdrawTool, new { id }, exitCode: 1);
            Expect(InvokeFrom(executable, "local-engine", "withdraw", id, "--quiet"), 1, "local-engine withdraw");

            var update = proposal with { LineageId = lineageId, MagicAnchor = "head", Summary = "A revised draft." };
            string proposalPath = Path.Combine(work, "update.json");
            DataJson.Save(proposalPath, update);
            var cliProposal = InvokeFrom(executable, "local-engine", "propose", sourcePackage,
                "--project", project, "--proposal", proposalPath, "--quiet");
            Expect(cliProposal, 0, "local-engine propose");
            string revisedId = cliProposal.Data.GetProperty("proposal").GetProperty("id").GetString()!;
            Require(revisedId != id && cliProposal.Data.GetProperty("proposal").GetProperty("lineageId").GetString() == lineageId,
                "CLI proposal did not retain the targeted lineage in its new draft.");
            client.Call(WithdrawTool, new { id = revisedId });

            var mcpProposal = client.Call(ProposeTool, new { sourcePackage, project, proposal = update }).GetProperty("data");
            string freshId = mcpProposal.GetProperty("proposal").GetProperty("id").GetString()!;
            Expect(InvokeWithInput(executable, "", "local-engine", "withdraw", freshId, "--quiet"), 0, "local-engine withdraw");
            client.Call(WithdrawTool, new { id = freshId }, exitCode: 1);

            var rollback = InvokeWithInput(executable, lineageId, "local-engine", "rollback", lineageId, "--quiet");
            Expect(rollback, 1, "local-engine rollback");
            Require(rollback.Json.GetProperty("error").GetProperty("message").GetString()!.Contains("交互式终端", StringComparison.Ordinal),
                "A formal local-engine rollback must require a real interactive terminal.");

            var inventory = client.Call(ListTool).GetProperty("data");
            var confirmed = inventory.GetProperty("confirmed").EnumerateArray().Single();
            Require(inventory.GetProperty("pending").GetArrayLength() == 0 && confirmed.GetProperty("id").GetString() == id &&
                confirmed.GetProperty("lineageId").GetString() == lineageId && confirmed.GetProperty("revision").GetInt32() == 1 &&
                (!confirmed.TryGetProperty("confirmSeal", out var seal) || seal.ValueKind == JsonValueKind.Null),
                "Withdrawal removed a confirmed record or the MCP list exposed hidden seal data.");

            var tail = store.Propose(proposal with { MagicAnchor = "tail", MagicHex = "7769746E657373", MagicOffset = 7 }, sourcePackage, project);
            store.ConfirmProposal(tail.Id);
            var query = client.Call("bluebox_db_query", new { ext = ".bbtf", magic = "42 42 54 46" }).GetProperty("data");
            var local = query.GetProperty("localEngines").EnumerateArray().Single();
            Require(local.GetProperty("id").GetString() == id && local.GetProperty("lineageId").GetString() == lineageId &&
                local.GetProperty("revision").GetInt32() == 1 && local.GetProperty("magicAnchor").GetString() == "head" &&
                local.GetProperty("magicOffset").GetInt32() == 0 && local.GetProperty("magicHex").GetString() == "42425446",
                "A head signature query lost the confirmed engine's lineage or signature metadata.");
            var byExtension = client.Call("bluebox_db_query", new { ext = ".bbtf" }).GetProperty("data").GetProperty("localEngines");
            Require(byExtension.GetArrayLength() == 2 && byExtension.EnumerateArray().Any(row =>
                row.GetProperty("id").GetString() == tail.Id && row.GetProperty("magicAnchor").GetString() == "tail" &&
                row.GetProperty("magicOffset").GetInt32() == 7 && row.GetProperty("magicHex").GetString() == "7769746E657373"),
                "Extension queries must include confirmed tail signatures with their anchor and offset.");
            client.End();
        });

        test("TASK-052 CLI and MCP ingest treat empty sourceRoot as omitted", () =>
        {
            string work = Path.Combine(root, "task052-source-root");
            string stagedDir = Directory.CreateDirectory(Path.Combine(work, "staged")).FullName;
            File.WriteAllBytes(Path.Combine(stagedDir, "verified.png"),
                PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [23, 37, 79, 255] }));
            var cli = Invoke("ingest", stagedDir, "--output", Path.Combine(work, "cli-project"), "--source-root", " ", "--quiet");
            Expect(cli, 0, "ingest");
            using var client = new Task031McpClient(work);
            client.Initialize();
            var mcp = client.Call("bluebox_ingest", new { stagedDir, output = Path.Combine(work, "mcp-project"), sourceRoot = "" });
            var mcpNull = client.Call("bluebox_ingest", new { stagedDir, output = Path.Combine(work, "mcp-null-project"), sourceRoot = (string?)null });
            foreach (var envelope in new[] { cli.Json, mcp, mcpNull })
            {
                Require(envelope.GetProperty("warnings").EnumerateArray().Any(warning =>
                    warning.GetString()!.Contains("未提供 --source-root", StringComparison.Ordinal)),
                    "A blank ingest source root must still emit the warning about missing proposal evidence.");
            }
            ExpectInvalidParams(client, "bluebox_scan", new { sourceRoot = "" });
            ExpectInvalidParams(client, "bluebox_scan", new { sourceRoot = (string?)null });
            var tools = client.Request("tools/list").GetProperty("result").GetProperty("tools");
            var ingest = tools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "bluebox_ingest");
            var sourceTypes = ingest.GetProperty("inputSchema").GetProperty("properties").GetProperty("sourceRoot").GetProperty("type");
            Require(sourceTypes.EnumerateArray().Select(type => type.GetString()).ToHashSet().SetEquals(["string", "null"]),
                "The MCP ingest sourceRoot schema must advertise that null is accepted.");
            client.End();
        });
    }

    private static void ExpectInvalidParams(Task031McpClient client, string name, object arguments, bool contentLength = false)
    {
        var reply = client.Request("tools/call", new { name, arguments }, contentLength);
        Require(reply.TryGetProperty("error", out var error) && error.GetProperty("code").GetInt32() == -32602,
            $"MCP accepted invalid {name} arguments: {reply}");
    }
}
