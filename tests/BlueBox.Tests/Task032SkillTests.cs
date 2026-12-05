using System.IO;
using System.Text.Json;
using static Task029CliTests;

internal static class Task032SkillTests
{
    internal static void Run(Action<string, Action> test)
    {
        test("TASK-032 shipped skill starts from workspace, requires an explicit target and closes diagnosed gaps", () =>
        {
            string skill = Read("SKILL.md");
            string workflows = Read("examples/workflows.md");
            foreach (var term in new[] { "必须先询问用户", "禁止遍历磁盘", "data.outputBase", "--register",
                "register: true", "recommendedActions", "classification.clusters", "provenance", "organize-rules.json",
                "直接读取 stdout JSON", "bluebox://workspace", "13 个工具", "7 个只读资源" })
                Require(skill.Contains(term, StringComparison.Ordinal), "Shipped skill is missing: " + term);
            string firstContext = "$context = & $BlueBox workspace --quiet | ConvertFrom-Json";
            int contextAt = workflows.IndexOf(firstContext, StringComparison.Ordinal);
            int scanAt = workflows.IndexOf("& $BlueBox scan", StringComparison.Ordinal);
            Require(contextAt >= 0 && scanAt > contextAt && workflows.Contains("$context.data.outputBase", StringComparison.Ordinal) &&
                workflows.Contains("必须先询问用户", StringComparison.Ordinal), "Runnable example must consult workspace before a confirmed target.");
            var lines = workflows.Split('\n', StringSplitOptions.TrimEntries);
            foreach (string operation in new[] { "extract", "ingest", "patch", "organize", "rollback" })
            {
                var calls = lines.Where(line => line.Contains($"& $BlueBox {operation} ", StringComparison.Ordinal)).ToArray();
                Require(calls.Length > 0 && calls.All(line => line.Contains("--register", StringComparison.Ordinal)),
                    "User-facing commands must register: " + operation);
            }
            var rpcLines = lines.Where(line => line.StartsWith("{\"jsonrpc\":", StringComparison.Ordinal)).ToArray();
            var tools = new List<string>();
            foreach (string line in rpcLines)
            {
                using var rpc = JsonDocument.Parse(line);
                var root = rpc.RootElement;
                if (root.GetProperty("method").GetString() != "tools/call") continue;
                var parameters = root.GetProperty("params");
                string name = parameters.GetProperty("name").GetString()!;
                tools.Add(name);
                if (name is "bluebox_ingest" or "bluebox_patch")
                    Require(parameters.GetProperty("arguments").GetProperty("register").GetBoolean(), "MCP writes must register.");
            }
            Require(tools.Count >= 3 && tools[0] == "bluebox_workspace" && tools.Contains("bluebox_ingest") && tools.Contains("bluebox_patch"),
                "MCP examples must query workspace before registered writes.");
            Require(lines.Any(line => line.Contains("& $BlueBox diagnose ", StringComparison.Ordinal) && line.Contains("| ConvertFrom-Json", StringComparison.Ordinal)) &&
                !lines.Any(line => line.Contains("& $BlueBox diagnose ", StringComparison.Ordinal) && line.Contains("--output-json", StringComparison.Ordinal)),
                "Use the direct diagnosis envelope in examples.");
        });
    }

    private static string Read(string relative) =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(Locate())!, "skill", relative));
}
