using System.IO;
using System.Text.Json;
using static Task029CliTests;

internal static class Task032SkillTests
{
    internal static void Run(Action<string, Action> test)
    {
        test("TASK-114 shipped instructions match the desktop controls, scope decisions and private submission flow", () =>
        {
            foreach (var guide in new[] { Read("SKILL.md"), Read("examples/workflows.md") })
            {
                foreach (var term in new[] { "复制给 AI（常规共解）", "复制发给 AI（含启动引导）", "仅复制配对码",
                    "授权并开始共解", "bytesLeft", "trustedRoute", "approvablePackages", "deferredPackages",
                    "sharedMapPairs", "pendingCgSelection", "选择 CG 来源", "queueComplete", "bindingWarning",
                    "storySources", "undeterminedSpeakerLines", "恢复并保存本次成果", "从历史临时缓存恢复项目",
                    "预览投稿", "确认加入发件箱", "发送选中投稿", "删除选中", "离线导出" })
                    Require(guide.Contains(term, StringComparison.Ordinal), "Missing updated workflow instruction " + term);
                Require(!guide.Contains("默认 16 GiB") && !guide.Contains("授权并开始本次共解") && !guide.Contains("「复制配对码」"),
                    "Outdated budget or button name.");
            }
        });
        test("TASK-098 package maps, project root and cross-window polling match the fixed MCP catalog", () =>
        {
            Require(BlueBox.Core.AgentMcpCatalog.Commands.Count == 37 && BlueBox.Core.AgentMcpCatalog.Resources.Count == 7,
                "Unexpected MCP contract drift.");
            foreach (string guide in new[] { Read("SKILL.md"), Read("examples/workflows.md") })
                foreach (string term in new[] { "Object.entries(data.task.hxPackages ?? {})", "data.projects[i].root",
                    "跨观察窗口", "2 → 5 → 10 → 20", "实际进度", "心跳时间戳",
                    "voiceScope", "targeted", "full", "effectiveScope", "unselectedMemberCount", "packageLedger",
                    "media-probe", "stageCompletedItems", "stageTotalItems", "lastEffectiveProgressAtUtc" })
                    Require(guide.Contains(term, StringComparison.Ordinal), "Missing workflow instruction " + term);
        });
        test("TASK-032 shipped skill starts from workspace, requires an explicit target and closes diagnosed gaps", () =>
        {
            string skill = Read("SKILL.md");
            string workflows = Read("examples/workflows.md");
            foreach (var term in new[] { "必须先询问用户", "禁止遍历磁盘", "data.outputBase", "--register",
                "register: true", "recommendedActions", "classification.clusters", "provenance", "organize-rules.json",
                "直接读取 stdout JSON", "bluebox://workspace", $"{BlueBox.Core.AgentMcpCatalog.Commands.Count} 个工具", "bluebox_local_engine_preflight",
                $"{BlueBox.Core.AgentMcpCatalog.Resources.Count} 个只读资源" })
                Require(skill.Contains(term, StringComparison.Ordinal), "Shipped skill is missing: " + term);
            foreach (string guide in new[] { skill, workflows })
                Require(guide.Contains("FLAC", StringComparison.Ordinal) && guide.Contains("复制配对码", StringComparison.Ordinal) &&
                    guide.Contains("32 位十六进制", StringComparison.Ordinal), "Shipped guide omits audio or pairing instructions.");
            foreach (string guide in new[] { skill, workflows })
            foreach (string term in new[] { "effectiveMode", "canCommit", "allowedPackageCount", "missingRequirements",
                "disk-space-low", "failedStage", "retryClass", "ambiguous-catalog", "catalogPreview", "conflictReason",
                "unknown-format", "adler-mismatch", "quotaBlocked=true", "canResume=false", "estimatedRemainingBytes",
                "16 GiB", "32 GiB", "64 GiB", "lastProgressAtUtc", "finalizingProgress", "completedItems", "totalItems",
                "boundTracks", "boundLines", "mixedCandidateLines", "decodeStage", "failureReason", "退避", "管道秘密" })
                Require(guide.Contains(term, StringComparison.Ordinal), "TASK-095 missing co-task guidance " + term);
            string firstContext = "$context = & $BlueBox workspace --quiet | ConvertFrom-Json";
            int contextAt = workflows.IndexOf(firstContext, StringComparison.Ordinal);
            int scanAt = workflows.IndexOf("& $BlueBox scan", StringComparison.Ordinal);
            Require(contextAt >= 0 && scanAt > contextAt && workflows.Contains("$context.data.outputBase", StringComparison.Ordinal) &&
                workflows.Contains("必须先询问用户", StringComparison.Ordinal), "Runnable example must consult workspace before a confirmed target.");
            var lines = workflows.Split('\n', StringSplitOptions.TrimEntries);
            foreach (string operation in new[] { "extract", "ingest", "patch", "organize", "rollback" })
            {
                var calls = lines.Where(line => line.Contains($"& $BlueBox {operation} ", StringComparison.Ordinal)).ToArray();
                if (operation == "patch")
                {
                    var checks = calls.Where(line => line.Contains("--preflight", StringComparison.Ordinal)).ToArray();
                    Require(checks.Length > 0 && checks.All(line => !line.Contains("--register", StringComparison.Ordinal)),
                        "Patch preview is read-only and must precede the registered example.");
                    calls = calls.Except(checks).ToArray();
                }
                Require(calls.Length > 0 && calls.All(line => line.Contains("--register", StringComparison.Ordinal)),
                    "User-facing writes must register: " + operation);
                if (operation == "ingest")
                    Require(calls.All(line => line.Contains("--strict") && line.Contains("--review-id")),
                        "The CLI example must bind the manifest review to strict ingestion.");
            }
            var rpcLines = lines.Where(line => line.StartsWith("{\"jsonrpc\":", StringComparison.Ordinal)).ToArray();
            var tools = new List<string>();
            bool patchPreview = false, patchApplied = false;
            foreach (string line in rpcLines)
            {
                using var rpc = JsonDocument.Parse(line);
                var root = rpc.RootElement;
                if (root.GetProperty("method").GetString() != "tools/call") continue;
                var parameters = root.GetProperty("params");
                string name = parameters.GetProperty("name").GetString()!;
                tools.Add(name);
                if (name is "bluebox_ingest" or "bluebox_patch")
                {
                    var args = parameters.GetProperty("arguments");
                    if (name == "bluebox_patch" && args.TryGetProperty("preflight", out var check) && check.GetBoolean())
                    {
                        Require(!args.TryGetProperty("register", out _), "Patch preflight cannot register.");
                        patchPreview = true;
                        continue;
                    }
                    Require(args.GetProperty("register").GetBoolean(), "MCP writes must register.");
                    if (name == "bluebox_patch")
                    {
                        Require(patchPreview, "Preview the patch before writing.");
                        patchApplied = true;
                    }
                    else Require(args.GetProperty("strict").GetBoolean() && args.TryGetProperty("reviewId", out _),
                        "Strict ingest must use the reviewed manifest in the example.");
                }
            }
            Require(tools.Count >= 3 && tools[0] == "bluebox_workspace" && tools.Contains("bluebox_ingest") && patchApplied,
                "MCP examples must query workspace before registered writes.");
            Require(lines.Any(line => line.Contains("& $BlueBox diagnose ", StringComparison.Ordinal) && line.Contains("| ConvertFrom-Json", StringComparison.Ordinal)) &&
                !lines.Any(line => line.Contains("& $BlueBox diagnose ", StringComparison.Ordinal) && line.Contains("--output-json", StringComparison.Ordinal)),
                "Use the direct diagnosis envelope in examples.");
        });
    }

    private static string Read(string relative) =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(Locate())!, "skill", relative));
}
