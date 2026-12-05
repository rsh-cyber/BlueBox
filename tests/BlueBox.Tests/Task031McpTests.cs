using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task031McpTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task031-mcp");
        RunClient("TASK-031 real MCP NDJSON negotiates, answers ping and exits cleanly at EOF", client =>
        {
            Require(client.Initialize().GetProperty("protocolVersion").GetString() == "2025-11-25", "Requested protocol not negotiated.");
            Ping(client);
            client.Notify("notifications/unknown", new { value = "data" });
            Ping(client);
        });
        RunClient("TASK-031 real MCP Content-Length preserves framing per request and accepts older protocol", client =>
        {
            var initial = client.Initialize("2024-11-05", contentLength: true);
            Require(initial.GetProperty("protocolVersion").GetString() == "2024-11-05", "Older supported version not negotiated.");
            Ping(client, contentLength: true);
            Ping(client);
            var read = client.Request("resources/read", new { uri = "bluebox://skill/SKILL.md" }, contentLength: true);
            Require(read.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!
                .Contains("蓝匣", StringComparison.Ordinal), "UTF-8 resource text or byte-count framing failed.");
        }, quiet: true);

        RunClient("TASK-031 MCP capability metadata, 12 tool schemas and six bundled resources agree", client =>
        {
            var initial = client.Initialize("2025-03-26");
            Require(initial.GetProperty("protocolVersion").GetString() == "2025-11-25",
                "The unsupported batch-mandatory revision was accepted.");
            var tools = client.Request("tools/list").GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
            Require(tools.Length == Task031McpClient.ToolNames.Length &&
                Task031McpClient.ToolNames.ToHashSet().SetEquals(tools.Select(tool => tool.GetProperty("name").GetString()!)),
                "Tool list differs from the public contract.");
            foreach (var tool in tools)
            {
                var schema = tool.GetProperty("inputSchema");
                Require(!string.IsNullOrWhiteSpace(tool.GetProperty("description").GetString()) &&
                    schema.GetProperty("type").GetString() == "object" && !schema.GetProperty("additionalProperties").GetBoolean() &&
                    schema.GetProperty("properties").ValueKind == JsonValueKind.Object, $"Unbounded or incomplete tool schema: {tool}");
                if (!schema.TryGetProperty("required", out var required)) continue;
                foreach (var name in required.EnumerateArray())
                    Require(schema.GetProperty("properties").TryGetProperty(name.GetString()!, out _), "Unspecified required argument.");
            }
            var capabilities = client.Call("bluebox_capabilities").GetProperty("data").GetProperty("mcp");
            Require(capabilities.GetProperty("transport").GetString() == "stdio" &&
                capabilities.GetProperty("command").GetString()!.EndsWith("bluebox-cli.exe", StringComparison.OrdinalIgnoreCase) &&
                capabilities.GetProperty("args").EnumerateArray().Single().GetString() == "--mcp" &&
                Task031McpClient.ToolNames.ToHashSet().SetEquals(capabilities.GetProperty("tools").EnumerateArray().Select(t => t.GetString()!)) &&
                Task031McpClient.ResourceUris.ToHashSet().SetEquals(capabilities.GetProperty("resources").EnumerateArray().Select(t => t.GetString()!)),
                "MCP advertisement differs from actual contract.");
            var resources = client.Request("resources/list").GetProperty("result").GetProperty("resources").EnumerateArray().ToArray();
            Require(resources.Length == Task031McpClient.ResourceUris.Length &&
                Task031McpClient.ResourceUris.ToHashSet().SetEquals(resources.Select(row => row.GetProperty("uri").GetString()!)),
                "Public resources differ from the allowlist.");
            foreach (var resource in resources)
            {
                string uri = resource.GetProperty("uri").GetString()!;
                var data = client.Request("resources/read", new { uri }).GetProperty("result");
                var contents = data.GetProperty("contents").EnumerateArray().Single();
                string text = contents.GetProperty("text").GetString()!;
                Require(contents.GetProperty("uri").GetString() == uri && text.Length > 60, "Resource payload is incomplete.");
                string mime = resource.GetProperty("mimeType").GetString()!;
                Require(contents.GetProperty("mimeType").GetString() == mime, "Resource MIME changed on read.");
                if (uri.StartsWith("bluebox://skill/", StringComparison.Ordinal))
                {
                    Require(mime.StartsWith("text/markdown", StringComparison.Ordinal), "Skill resource is not Markdown.");
                    if (uri is "bluebox://skill/SKILL.md" or "bluebox://skill/examples/workflows.md")
                        Require(text.Contains("--mcp", StringComparison.Ordinal) && text.Contains("bluebox_ingest", StringComparison.Ordinal),
                            "Bundled instructions do not cover the installed MCP interface.");
                    continue;
                }
                using var json = JsonDocument.Parse(text);
                var keys = json.RootElement;
                string field = uri switch
                {
                    "bluebox://rules/effective" => "organizeRules",
                    "bluebox://workspace" => "settingsPath",
                    _ => "mcp"
                };
                if (keys.TryGetProperty("data", out var result)) keys = result;
                Require(mime.StartsWith("application/json", StringComparison.Ordinal) && keys.TryGetProperty(field, out _),
                    "JSON resource does not describe the effective Core facts.");
            }
            ExpectError(client.Request("resources/read", new { uri = "bluebox://skill/../../Data/settings.json" }), -32002);
            Ping(client);
        });

        RunClient("TASK-031 MCP rejects malformed JSON, invalid requests and badly typed arguments without disconnecting", client =>
        {
            client.Initialize();
            client.SendRaw("{\n"u8.ToArray());
            ExpectError(client.Receive(), -32700, expectNullId: true);
            client.SendRaw("Content-Length: 1\r\n\r\n{"u8.ToArray());
            ExpectError(client.Receive(contentLength: true), -32700, expectNullId: true);
            client.SendRaw("[]\n"u8.ToArray());
            ExpectError(client.Receive(), -32600, expectNullId: true);
            client.SendRaw("{\"method\":\"ping\"}\n"u8.ToArray());
            ExpectError(client.Receive(), -32600, expectNullId: true);
            ExpectError(client.Request("bluebox/unknown"), -32601);
            ExpectError(client.Request("tools/call", new { name = "bluebox_inspect", arguments = new { path = "test", hash = "true" } }), -32602);
            ExpectError(client.Request("tools/call", new { name = "bluebox_inspect", arguments = new { path = "test", maxFiles = 2147483648L } }), -32602);
            ExpectError(client.Request("tools/call", new { name = "bluebox_inspect", arguments = new { path = "test", surprise = true } }), -32602);
            ExpectError(client.Request("tools/call", new { name = "bluebox_inspect", arguments = new { } }), -32602);
            Ping(client);
        });

        RunClient("TASK-031 MCP discards over-limit frames in either format and reads the next request", client =>
        {
            client.Initialize();
            var oversized = new byte[16 * 1024 * 1024 + 2];
            Array.Fill(oversized, (byte)'x');
            oversized[^1] = (byte)'\n';
            client.SendRaw(oversized);
            int code = client.Receive().GetProperty("error").GetProperty("code").GetInt32();
            Require(code is -32700 or -32600, "Oversized message was not rejected at the protocol boundary.");
            client.SendRaw(System.Text.Encoding.ASCII.GetBytes($"Content-Length: {oversized.Length - 1}\r\n\r\n"));
            client.SendRaw(oversized[..^1]);
            code = client.Receive(contentLength: true).GetProperty("error").GetProperty("code").GetInt32();
            Require(code is -32700 or -32600, "Oversized length-prefixed message was not rejected.");
            Ping(client, contentLength: true);
        });

        RunClient("TASK-031 MCP retains Core path errors and partial success without mislabeling warnings", client =>
        {
            client.Initialize();
            string staged = Path.Combine(work, "boundaries-staged");
            string output = Path.Combine(staged, "blocked");
            Directory.CreateDirectory(staged);
            File.WriteAllBytes(Path.Combine(staged, "broken.ogg"), "OggS-truncated"u8.ToArray());
            client.Call("bluebox_ingest", new { stagedDir = staged, output }, exitCode: 1);
            Require(!Directory.Exists(output), "MCP bypassed Core's disjoint path validation.");
            var partial = client.Call("bluebox_ingest", new { stagedDir = staged, output = Path.Combine(work, "partial-project") }, exitCode: 2);
            Require(partial.GetProperty("warnings").GetArrayLength() > 0 &&
                Path.Exists(Path.Combine(work, "partial-project", "资源", "broken.ogg")), "Core partial success warning or preserved original lost.");
            Ping(client);
        });

        test("TASK-031 MCP cancellation interrupts a Core mutation waiting on its project lock", () =>
        {
            using var client = new Task031McpClient(work);
            client.Initialize();
            string staged = Path.Combine(work, "cancellation-staged");
            string project = Path.Combine(work, "cancellation-project");
            Directory.CreateDirectory(staged);
            File.WriteAllText(Path.Combine(staged, "fixture.txt"), "isolated cancellation witness");
            client.Call("bluebox_ingest", new { stagedDir = staged, output = project });
            string organized = Directory.GetFiles(Path.Combine(project, "整理结果"), "fixture.txt", SearchOption.AllDirectories).Single();
            File.Delete(organized);
            using (ProjectMutationGate.EnterTransaction(project, CancellationToken.None))
            {
                int request = client.SendRequest("tools/call", new { name = "bluebox_organize", arguments = new { project } });
                Ping(client);
                client.Notify("notifications/cancelled", new { requestId = "unknown" });
                client.Notify("notifications/cancelled", new { requestId = request, reason = "test" });
                Ping(client, contentLength: true);
                // A real Core call must complete while the project is still locked and stdin is open.
                client.Call("bluebox_capabilities");
            }
            client.End();
            Require(!File.Exists(organized), "Canceled tool escaped Core's project mutation gate.");
            using var retry = new Task031McpClient(work);
            retry.Initialize();
            retry.Call("bluebox_organize", new { project });
            retry.End();
            Require(File.Exists(organized), "Uncanceled control did not generate the expected file.");
        });
        test("TASK-031 closing MCP stdin cancels an outstanding mutation and exits at EOF", () =>
        {
            using var client = new Task031McpClient(work);
            client.Initialize();
            string staged = Path.Combine(work, "eof-staged");
            string project = Path.Combine(work, "eof-project");
            Directory.CreateDirectory(staged);
            File.WriteAllText(Path.Combine(staged, "witness.txt"), "isolated EOF witness");
            client.Call("bluebox_ingest", new { stagedDir = staged, output = project });
            using var mutation = ProjectMutationGate.EnterTransaction(project, CancellationToken.None);
            client.SendRequest("tools/call", new { name = "bluebox_organize", arguments = new { project } });
            Ping(client);
            client.End();
        });

        void RunClient(string name, Action<Task031McpClient> action, bool quiet = false) => test(name, () =>
        {
            using var client = new Task031McpClient(work, quiet);
            action(client);
            client.End();
        });
    }

    private static void Ping(Task031McpClient client, bool contentLength = false)
    {
        var result = client.Request("ping", contentLength: contentLength).GetProperty("result");
        Require(result.ValueKind == JsonValueKind.Object && !result.EnumerateObject().Any(), "Expected an empty MCP ping result.");
    }

    private static void ExpectError(JsonElement response, int code, bool expectNullId = false)
    {
        Require(response.GetProperty("error").GetProperty("code").GetInt32() == code &&
            (!expectNullId || response.GetProperty("id").ValueKind == JsonValueKind.Null), $"Expected RPC error {code}: {response}");
    }
}
