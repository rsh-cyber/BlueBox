using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task032WorkspaceTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task032-workspace");
        test("TASK-032 workspace refreshes project headers and protects saved settings bytes", () =>
        {
            string fixture = Path.Combine(work, "library");
            string settingsPath = Path.Combine(fixture, "settings.json");
            string valid = Path.Combine(fixture, "live");
            string broken = Path.Combine(fixture, "broken");
            string incomplete = Path.Combine(fixture, "incomplete");
            string imported = Path.Combine(fixture, "imported");
            string removed = Path.Combine(fixture, "removed");
            string native = Path.Combine(fixture, "native");
            string sourceRoot = Path.Combine(fixture, "original source");
            const string privateWitness = "task032-keep-this-private";
            string configuredOutput = "  " + Path.Combine(fixture, "配置输出") + "  ";
            var lastOpened = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            var settings = new UserSettings
            {
                OutputBase = configuredOutput,
                AutoCompose = false,
                Recent = [Saved(valid, "cached title"), Saved(broken, "broken header"), Saved(incomplete, "incomplete header"),
                    new RecentProject { Root = imported, Title = "old imported folder" }, Saved(removed, "removed folder"),
                    Saved(native, "cached native")]
            };
            settings.ExtensionData = new() { ["privateWitness"] = JsonSerializer.SerializeToElement(privateWitness) };
            settings.Recent[0].ExtensionData = new() { ["unknownProjectProperty"] = JsonSerializer.SerializeToElement(privateWitness) };
            DataJson.Save(settingsPath, settings);
            byte[] before = File.ReadAllBytes(settingsPath);
            var document = new ProjectDocument
            {
                Title = "刷新后的标题", Engine = "刷新后的引擎", Status = "刷新后的状态", SourceRoot = sourceRoot,
                AssetCount = 23, DialogueCount = 19, TextStatus = "已读取文案",
                CoExtraction = new()
                {
                    Origin = "ingest",
                    Provenance = new("fixture", null, privateWitness, null),
                    Patches = [new("test-id", "test-snapshot", DateTimeOffset.UnixEpoch, null, 1, 0, 0, 0, "test-hash")]
                },
                Notes = [privateWitness]
            };
            string liveHeader = Path.Combine(valid, "bluebox.project.json");
            DataJson.Save(liveHeader, document);
            byte[] manifestBefore = File.ReadAllBytes(liveHeader);
            Directory.CreateDirectory(broken);
            File.WriteAllText(Path.Combine(broken, "bluebox.project.json"), "{ broken JSON");
            Directory.CreateDirectory(incomplete);
            File.WriteAllText(Path.Combine(incomplete, "bluebox.project.json"), """{"title":"partial metadata"}""");
            Directory.CreateDirectory(imported);
            DataJson.Save(Path.Combine(native, "bluebox.project.json"), new ProjectDocument
            {
                Title = "native current", Engine = "engine now", Status = "native current status", SourceRoot = sourceRoot
            });
            File.SetLastWriteTimeUtc(Path.Combine(native, "bluebox.project.json"), lastOpened.AddDays(-1));
            string report = Path.Combine(fixture, "workspace-report.json");

            var cli = Invoke("--quiet", "workspace", "--settings-path", settingsPath, "--pretty", "--output-json", report);
            Expect(cli, 0, "workspace");
            string serialized = Encoding.UTF8.GetString(cli.Stdout);
            Require(cli.Stderr.Length == 0 && serialized.Contains("\n  \"schemaVersion\"", StringComparison.Ordinal) &&
                File.ReadAllBytes(report).SequenceEqual(cli.Stdout), "Workspace did not honor global report, pretty or quiet options.");
            Require(!serialized.Contains(privateWitness, StringComparison.Ordinal), "Workspace exposed settings or manifest internals.");
            JsonElement data = cli.Data;
            Require(data.GetProperty("settingsPath").GetString() == settingsPath && data.GetProperty("settingsExists").GetBoolean() &&
                data.GetProperty("outputBaseConfigured").GetBoolean() && data.GetProperty("outputBase").GetString() == configuredOutput &&
                !data.GetProperty("autoCompose").GetBoolean() && data.GetProperty("projectCount").GetInt32() == 6,
                "Workspace dropped configured settings or changed the existing output path.");
            JsonElement[] projects = data.GetProperty("projects").EnumerateArray().ToArray();
            Require(projects.Select(project => project.GetProperty("root").GetString()).SequenceEqual(settings.Recent.Select(p => p.Root)),
                "Workspace changed the saved project order or omitted a historical record.");
            JsonElement live = projects[0];
            Require(live.GetProperty("existsOnDisk").GetBoolean() && live.GetProperty("title").GetString() == document.Title &&
                live.GetProperty("engine").GetString() == document.Engine && live.GetProperty("status").GetString() == document.Status &&
                live.GetProperty("coverage").GetString() == ProjectTextService.Summary(document) &&
                live.GetProperty("sourceRoot").GetString() == sourceRoot &&
                live.GetProperty("assetCount").GetInt32() == 23 && live.GetProperty("dialogueCount").GetInt32() == 19 &&
                live.GetProperty("lastOpenedUtc").GetDateTime() == lastOpened &&
                live.GetProperty("coExtractionOrigin").GetString() == "ingest" && live.GetProperty("patchCount").GetInt32() == 1 &&
                live.GetProperty("coExtractionBadge").GetString() == "AI 共解 · AI 补丁 ×1",
                "Workspace did not use the current native header and the saved recent timestamp.");
            for (int i = 1; i <= 4; i++)
            {
                JsonElement record = projects[i];
                Require(record.GetProperty("title").GetString() == settings.Recent[i].Title &&
                    record.GetProperty("existsOnDisk").GetBoolean() == (i != 4) &&
                    record.GetProperty("coExtractionOrigin").ValueKind == JsonValueKind.Null,
                    "An unavailable header erased the recent record or fabricated a manifest origin.");
            }
            Require(projects[1].GetProperty("coverage").GetString() == "cached coverage" &&
                projects[2].GetProperty("status").GetString() == "cached status" && projects[2].GetProperty("patchCount").GetInt32() == 2 &&
                projects[2].GetProperty("assetCount").GetInt32() == 7 && projects[2].GetProperty("dialogueCount").GetInt32() == 8 &&
                projects[3].GetProperty("status").GetString() == "已有项目",
                "Historical records lost their saved metadata or library status label.");
            Require(projects[5].GetProperty("title").GetString() == "native current" &&
                projects[5].GetProperty("status").GetString() == "native current status" &&
                projects[5].GetProperty("coExtractionOrigin").ValueKind == JsonValueKind.Null &&
                projects[5].GetProperty("patchCount").GetInt32() == 0 && projects[5].GetProperty("coExtractionBadge").GetString() == "",
                "A native manifest did not supersede saved metadata and stale patch labels.");
            using var client = new Task031McpClient(fixture);
            client.Initialize();
            var tool = client.Call("bluebox_workspace", new { settingsPath }).GetProperty("data");
            Require(JsonElement.DeepEquals(data, tool), "Explicit MCP workspace tool differs from CLI.");
            client.End();
            Require(File.ReadAllBytes(settingsPath).SequenceEqual(before) &&
                File.ReadAllBytes(liveHeader).SequenceEqual(manifestBefore), "Workspace changed settings or the project header.");

            RecentProject Saved(string path, string title) => new()
            {
                Root = path, Title = title, Engine = "cached engine", Status = "cached status", Coverage = "cached coverage",
                AssetCount = 7, DialogueCount = 8, SourceRoot = "cached source", LastOpenedUtc = lastOpened,
                CoExtractionBadge = "AI 补丁 ×2", PatchCount = 2
            };
        });

        test("TASK-032 workspace keeps missing settings paths read-only and refuses a report at a protected path", () =>
        {
            string fixture = Path.Combine(work, "protected");
            string missing = Path.Combine(fixture, "missing", "settings.json");
            var cli = Invoke("workspace", "--quiet", "--settings-path", missing);
            Expect(cli, 0, "workspace");
            VerifyDefaults(cli.Data, missing, Path.GetDirectoryName(Locate())!);
            Require(!Directory.Exists(Path.GetDirectoryName(missing)), "Workspace created the missing settings parent.");
            Expect(Invoke("workspace", "--quiet", "--settings-path", missing, "--output-json", missing), 1, "workspace");
            Require(!Directory.Exists(Path.GetDirectoryName(missing)), "Workspace created settings by writing a report to it.");
            string invalid = Path.Combine(fixture, "..", "settings.json");
            Expect(Invoke("workspace", "--quiet", "--settings-path", invalid), 1, "workspace");
            Expect(Invoke("workspace", "--quiet", "--register", "--settings-path", missing), 1, "workspace");
            string settingsPath = Path.Combine(fixture, "settings.json");
            string project = Path.Combine(fixture, "registered-project");
            string report = Path.Combine(project, "bluebox.project.json");
            DataJson.Save(settingsPath, new UserSettings { Recent = [new() { Root = project, Title = "record" }] });
            Expect(Invoke("workspace", "--quiet", "--settings-path", settingsPath, "--output-json", report), 1, "workspace");
            Require(!Directory.Exists(project), "Workspace created a report in a registered project directory.");
        });

        test("TASK-032 default CLI workspace and MCP resource share the isolated portable settings", () =>
        {
            string portable = Path.Combine(work, "portable");
            string executable = CopyCli(portable);
            string settingsPath = UserSettingsStore.GetDefaultPath(portable);
            var cli = InvokeFrom(executable, "workspace", "--quiet");
            Expect(cli, 0, "workspace");
            VerifyDefaults(cli.Data, settingsPath, portable);
            using var client = new Task031McpClient(work, executable: executable);
            client.Initialize();
            Require(JsonElement.DeepEquals(cli.Data, ReadWorkspaceResource(client)) &&
                JsonElement.DeepEquals(cli.Data, client.Call("bluebox_workspace").GetProperty("data")),
                "Default CLI, tool and resource reads differ for missing settings.");
            Require(!Directory.Exists(Path.GetDirectoryName(settingsPath)), "A default read created portable Data.");
            Expect(InvokeFrom(executable, "workspace", "--quiet", "--output-json", settingsPath), 1, "workspace");
            Require(!Directory.Exists(Path.GetDirectoryName(settingsPath)), "A default read wrote a report to missing portable settings.");
            DataJson.Save(settingsPath, new UserSettings { OutputBase = "  ", AutoCompose = false });
            string portableRules = Path.Combine(portable, "Data", OrganizeRules.FileName);
            File.WriteAllText(portableRules, "{rules-are-only-reported, not-loaded}");
            var workspace = ReadWorkspaceResource(client);
            Require(workspace.GetProperty("settingsPath").GetString() == settingsPath &&
                workspace.GetProperty("settingsExists").GetBoolean() && !workspace.GetProperty("autoCompose").GetBoolean() &&
                !workspace.GetProperty("outputBaseConfigured").GetBoolean() &&
                workspace.GetProperty("outputBase").GetString() == Path.Combine(portable, "06_测试软件输出") &&
                workspace.GetProperty("portableRulesPath").GetString() == portableRules &&
                workspace.GetProperty("portableRulesExists").GetBoolean() && workspace.GetProperty("projectCount").GetInt32() == 0,
                "Portable resource did not return a blank-output fallback and updated rules presence.");
            File.WriteAllText(settingsPath, """{"outputBase":null,"autoCompose":false,"recent":[]}""");
            byte[] nullSettings = File.ReadAllBytes(settingsPath);
            var fallback = InvokeFrom(executable, "workspace", "--quiet");
            Expect(fallback, 0, "workspace");
            Require(fallback.Data.GetProperty("settingsExists").GetBoolean() &&
                !fallback.Data.GetProperty("outputBaseConfigured").GetBoolean() &&
                fallback.Data.GetProperty("outputBase").GetString() == Path.Combine(portable, "06_测试软件输出") &&
                JsonElement.DeepEquals(fallback.Data, ReadWorkspaceResource(client)) &&
                File.ReadAllBytes(settingsPath).SequenceEqual(nullSettings), "Explicit null output should use the same read-only fallback.");
            client.End();
        });

        test("TASK-032 workspace tool and resource match capabilities and validate only settingsPath", () =>
        {
            using var client = new Task031McpClient(work);
            client.Initialize();
            var tools = client.Request("tools/list").GetProperty("result").GetProperty("tools");
            var resources = client.Request("resources/list").GetProperty("result").GetProperty("resources");
            Require(tools.GetArrayLength() == Task031McpClient.ToolNames.Length && resources.GetArrayLength() == Task031McpClient.ResourceUris.Length, "MCP workspace additions were not advertised.");
            var capabilities = client.Call("bluebox_capabilities").GetProperty("data");
            var operations = capabilities.GetProperty("operations");
            Require(operations.GetArrayLength() == 38 && operations.EnumerateArray().Any(value => value.GetString() == "workspace") &&
                operations.EnumerateArray().Any(value => value.GetString() == "kirikiri inspect"),
                "Capabilities did not advertise the CLI workspace and Kirikiri inventory operations.");
            var mcp = capabilities.GetProperty("mcp");
            Require(mcp.GetProperty("tools").EnumerateArray().Select(value => value.GetString())
                    .SequenceEqual(tools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString())) &&
                mcp.GetProperty("resources").EnumerateArray().Select(value => value.GetString())
                    .SequenceEqual(resources.EnumerateArray().Select(resource => resource.GetProperty("uri").GetString())),
                "Capabilities and effective MCP lists differ.");
            var schema = tools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "bluebox_workspace")
                .GetProperty("inputSchema");
            var setting = schema.GetProperty("properties").EnumerateObject().Single();
            Require(schema.GetProperty("required").GetArrayLength() == 0 && !schema.GetProperty("additionalProperties").GetBoolean() &&
                setting.Name == "settingsPath" && setting.Value.GetProperty("type").GetString() == "string",
                "Workspace tool did not advertise one optional string setting.");
            var response = client.Request("tools/call", new { name = "bluebox_workspace", arguments = new { settingsPath = 5 } });
            Require(response.GetProperty("error").GetProperty("code").GetInt32() == -32602, "MCP accepted a non-string settingsPath.");
            client.End();
        });
    }

    internal static string CopyCli(string portable)
    {
        string source = Locate();
        Directory.CreateDirectory(portable);
        foreach (string file in Directory.EnumerateFiles(Path.GetDirectoryName(source)!))
        {
            string name = Path.GetFileName(file);
            if (name == Path.GetFileName(source) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase))
                File.Copy(file, Path.Combine(portable, name), overwrite: true);
        }
        return Path.Combine(portable, Path.GetFileName(source));
    }

    private static JsonElement ReadWorkspaceResource(Task031McpClient client)
    {
        const string uri = "bluebox://workspace";
        var result = client.Request("resources/read", new { uri }).GetProperty("result");
        var content = result.GetProperty("contents").EnumerateArray().Single();
        Require(content.GetProperty("uri").GetString() == uri && content.GetProperty("mimeType").GetString() == "application/json",
            "MCP workspace resource URI or MIME type is wrong.");
        using var resource = JsonDocument.Parse(content.GetProperty("text").GetString()!);
        return resource.RootElement.Clone();
    }

    private static void VerifyDefaults(JsonElement data, string settingsPath, string portable)
    {
        const string defaultOutput = "06_测试软件输出";
        Require(data.GetProperty("settingsPath").GetString() == settingsPath && !data.GetProperty("settingsExists").GetBoolean() &&
            data.GetProperty("outputBase").GetString() == Path.Combine(portable, defaultOutput) &&
            !data.GetProperty("outputBaseConfigured").GetBoolean() && data.GetProperty("autoCompose").GetBoolean() &&
            data.GetProperty("portableRulesPath").GetString() == Path.Combine(portable, "Data", OrganizeRules.FileName) &&
            data.GetProperty("projectCount").GetInt32() == 0 && data.GetProperty("projects").GetArrayLength() == 0,
            "Missing workspace settings do not use the portable defaults.");
    }
}
