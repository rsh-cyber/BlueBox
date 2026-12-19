using System.IO;
using System.Text.Json;
using static Task029CliTests;

internal static partial class Task062InspectAndProbeTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task062-inspect-probe")).FullName;
        RunInspect(work, test);
        RunProbe(work, test);
        RunProbeTransport(work, test);
    }

    private static void RunProbeTransport(string work, Action<string, Action> test)
    {
        test("TASK-062 CLI inspect 与 probe 从异目录返回 JSON 且保留源文件", () =>
        {
            string fixture = Directory.CreateDirectory(Path.Combine(work, "cli-transport")).FullName;
            string path = Path.Combine(fixture, "带空格的 源.bin");
            byte[] bytes = Enumerable.Range(32, 100).Select(value => (byte)value).ToArray();
            File.WriteAllBytes(path, bytes);
            string cli = Locate();
            var inspection = InvokeFromDirectory(cli, fixture, "inspect", path, "--quiet");
            Expect(inspection, 0, "inspect");
            Require(inspection.Data.GetProperty("headHex").GetString() == Convert.ToHexString(bytes.AsSpan(0, 64)) &&
                inspection.Data.GetProperty("tailHex").GetString() == Convert.ToHexString(bytes.AsSpan(36, 64)),
                "单文件 inspect 未通过 CLI 返回 64 字节头尾。");
            var probe = InvokeFromDirectory(cli, fixture, "probe", path, "--mode", "slice", "--anchor", "tail",
                "--offset", "4", "--length", "8", "--struct-hint", "--quiet");
            Expect(probe, 0, "probe");
            Require(probe.Data.GetProperty("absoluteOffset").GetInt64() == 88 &&
                probe.Data.GetProperty("hex").GetString() == Convert.ToHexString(bytes.AsSpan(88, 8)) &&
                probe.Data.GetProperty("structHint").GetProperty("u64Le").GetArrayLength() == 1 &&
                probe.Stderr.Length == 0 && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes),
                "CLI 切片的绝对偏移、字节、结构提示或只读契约有误。");
            string report = Path.Combine(fixture, "report.json");
            Expect(Invoke("probe", path, "--mode", "slice", "--output-json", report, "--quiet"), 1, "probe");
            Require(!File.Exists(report), "probe 创建了报告文件。");
        });

        foreach (bool headerFrame in new[] { false, true })
        {
            test($"TASK-062 {(headerFrame ? "Content-Length" : "逐行")} MCP 列出工具并调用探测与体检", () =>
            {
                string fixture = Directory.CreateDirectory(Path.Combine(work, $"mcp-transport-{headerFrame}")).FullName;
                string path = Path.Combine(fixture, "source.bin");
                byte[] bytes = Enumerable.Range(0, 96).Select(value => (byte)value).ToArray();
                File.WriteAllBytes(path, bytes);
                var summary = Invoke("capabilities", "--summary", "--quiet");
                Expect(summary, 0, "capabilities");
                using var client = new Task031McpClient(fixture);
                client.Initialize(contentLength: headerFrame);
                var tools = client.Request("tools/list", contentLength: headerFrame).GetProperty("result").GetProperty("tools");
                var names = tools.EnumerateArray().Select(tool => tool.GetProperty("name").GetString()).ToArray();
                Require(names.Length == Task031McpClient.ToolNames.Length && summary.Data.GetProperty("counts").GetProperty("mcpTools").GetInt32() == names.Length &&
                    names.SequenceEqual(summary.Data.GetProperty("mcp").GetProperty("tools").EnumerateArray().Select(item => item.GetString())),
                    "MCP 工具清单与 CLI 能力摘要不一致。");
                var input = tools.EnumerateArray().Single(tool => tool.GetProperty("name").GetString() == "bluebox_probe").GetProperty("inputSchema");
                var fields = input.GetProperty("properties");
                Require(input.GetProperty("required").EnumerateArray().Select(item => item.GetString()).ToHashSet().SetEquals(["path", "mode"]) &&
                    !input.GetProperty("additionalProperties").GetBoolean() &&
                    fields.GetProperty("mode").GetProperty("enum").EnumerateArray().Select(item => item.GetString()).SequenceEqual(["slice", "signatures", "xor-scan", "range", "pixels", "manifest", "audio", "ranges", "script", "script-map"]) &&
                    fields.GetProperty("totalBytes").GetProperty("maximum").GetInt32() == 134_217_728 &&
                    fields.GetProperty("types").GetProperty("type").GetString() == "string" &&
                    fields.GetProperty("reference").GetProperty("type").GetString() == "string" &&
                    fields.GetProperty("anchor").GetProperty("description").GetString()!.Contains("fileBytes - offset", StringComparison.Ordinal) &&
                    fields.GetProperty("length").GetProperty("maximum").GetInt32() == 4096 &&
                    fields.GetProperty("scanBytes").GetProperty("maximum").GetInt32() == 67_108_864 &&
                    fields.GetProperty("maxHits").GetProperty("maximum").GetInt32() == 256 &&
                    fields.GetProperty("sampleBytes").GetProperty("minimum").GetInt32() == 16 &&
                    fields.GetProperty("sampleBytes").GetProperty("maximum").GetInt32() == 65_536,
                    "探测 schema 未给出必填字段、锚点语义和读取预算。");

                var inspect = client.Call("bluebox_inspect", new { path }, contentLength: headerFrame).GetProperty("data");
                Require(inspect.GetProperty("headHex").GetString() == Convert.ToHexString(bytes.AsSpan(0, 64)) &&
                    inspect.GetProperty("tailHex").GetString() == Convert.ToHexString(bytes.AsSpan(32, 64)),
                    "MCP 体检未返回新版头尾视图。");
                var probe = client.Call("bluebox_probe", new { path, mode = "slice", offset = 5, length = 8, structHint = false },
                    contentLength: headerFrame).GetProperty("data");
                Require(probe.GetProperty("requestedOffset").GetInt64() == 5 &&
                    probe.GetProperty("hex").GetString() == Convert.ToHexString(bytes.AsSpan(5, 8)) &&
                    probe.GetProperty("structHint").ValueKind == JsonValueKind.Null, "MCP 切片参数未正确绑定。");
                client.Call("bluebox_probe", new { path, mode = "slice", offset = 2_147_483_648L }, exitCode: 1, contentLength: headerFrame);
                var invalid = client.Request("tools/call", new { name = "bluebox_probe", arguments = new { path, mode = "slice", length = 4097 } },
                    contentLength: headerFrame);
                Require(invalid.GetProperty("error").GetProperty("code").GetInt32() == -32602,
                    "MCP 未在派发前拒绝超过 schema 的读取预算。");
                client.End();
            });
        }

        test("TASK-062 CLI 与 MCP 拒绝目录、父目录跳转和实际目录连接点", () =>
        {
            string fixture = Directory.CreateDirectory(Path.Combine(work, "probe-paths")).FullName;
            string source = Directory.CreateDirectory(Path.Combine(fixture, "source")).FullName;
            string file = Path.Combine(source, "archive.bin");
            File.WriteAllBytes(file, "BlueBox Task062"u8.ToArray());
            string sibling = Directory.CreateDirectory(Path.Combine(source, "child")).FullName;
            string traversal = Path.Combine(sibling, "..", "archive.bin");
            string link = Path.Combine(fixture, "junction");
            try
            {
                if (OperatingSystem.IsWindows()) Task045EngineUpdateHardeningTests.CreateJunction(link, source);
                else Directory.CreateSymbolicLink(link, source);
                Require(File.Exists(Path.Combine(link, "archive.bin")) &&
                    (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0, "缺少实际重解析点。");
                using var client = new Task031McpClient(fixture);
                client.Initialize();
                foreach (var denied in new[] { (source, "类型错误"), (traversal, "上级目录跳转"), (Path.Combine(link, "archive.bin"), "重解析点") })
                {
                    var cli = Invoke("probe", denied.Item1, "--mode", "slice", "--quiet");
                    Expect(cli, 1, "probe");
                    var mcp = client.Call("bluebox_probe", new { path = denied.Item1, mode = "slice" }, exitCode: 1);
                    Require(cli.Json.GetProperty("error").GetProperty("message").GetString()!.Contains(denied.Item2, StringComparison.Ordinal) &&
                        mcp.GetProperty("error").GetProperty("message").GetString()!.Contains(denied.Item2, StringComparison.Ordinal),
                        "输入被拒绝的原因未通过两种传输正确报告。");
                }
                client.End();
                Require(File.ReadAllBytes(file).AsSpan().SequenceEqual("BlueBox Task062"u8), "路径拒绝改变了源文件。");
            }
            finally
            {
                if (Directory.Exists(link)) Directory.Delete(link);
            }
        });
    }
}
