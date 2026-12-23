using System.IO;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task032SkillTests
{
    internal static void Run(Action<string, Action> test)
    {
        AtomicContract(test);
        test("TASK-114 shipped instructions match the desktop controls, scope decisions and private submission flow", () =>
        {
            foreach (var guide in new[] { Combined(), Read("examples/workflows.md") })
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
            Require(AgentMcpCatalog.Commands.Count == 39 && AgentMcpCatalog.Resources.Count == Task031McpClient.ResourceUris.Length &&
                Task031McpClient.ResourceUris.Length == 11,
                "Unexpected MCP contract drift.");
            foreach (string guide in new[] { Combined(), Read("examples/workflows.md") })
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
            foreach (string guide in new[] { Combined(), workflows })
            foreach (string term in new[] { "effectiveMode", "canCommit", "allowedPackageCount", "missingRequirements",
                "disk-space-low", "failedStage", "retryClass", "ambiguous-catalog", "catalogPreview", "conflictReason",
                "unknown-format", "adler-mismatch", "quotaBlocked=true", "canResume=false", "estimatedRemainingBytes",
                "16 GiB", "32 GiB", "64 GiB", "lastProgressAtUtc", "finalizingProgress", "completedItems", "totalItems",
                "boundTracks", "boundLines", "mixedCandidateLines", "decodeStage", "failureReason", "退避", "管道秘密" })
                Require(guide.Contains(term, StringComparison.Ordinal), "TASK-095 missing co-task guidance " + term);
            foreach (string term in new[] { "## 开工与交付", "## 共解流程", "## 本机引擎提案",
                "effectiveMode", "canCommit", "allowedPackageCount", "missingRequirements", "bytesLeft", "trace-only",
                "scriptWitnesses", "scriptMaps", "kinds", "voiceRelativePath", "voiceAssetId", "--strict", "--review-id",
                "data.published", "canProceed", "snapshotId", "capabilities --summary", "管道秘密", "DRM", "反调试", "ok=true" })
                Require(skill.Contains(term, StringComparison.Ordinal), "The entry must retain the first-call guardrail: " + term);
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

    private static string Combined() => string.Join("\n", new[] { Read("SKILL.md") }.Concat(
        AgentGuideCatalog.NewReferenceUris.Select(uri => Read(uri["bluebox://skill/".Length..]))));

    private static string SourceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "BlueBox.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Could not locate repository for guide contract.");
    }

    private static string Read(string relative) =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(Locate())!, "skill", relative), new UTF8Encoding(false, true));

    private static void AtomicContract(Action<string, Action> test)
    {
        test("TASK-122 atomic document size, exact resource routes and source/output parity", () =>
        {
            string source = SourceRoot();
            string installed = Path.GetDirectoryName(Locate())!;
            string skill = Read("SKILL.md");
            const string prefix = "bluebox://skill/";
            string[] expected = [
                "bluebox://skill/references/sandbox_hxv4_guide.md",
                "bluebox://skill/references/sandbox_trace_guide.md",
                "bluebox://skill/references/failure_attribution.md",
                "bluebox://skill/references/issue_and_intake_guide.md"
            ];
            Require(AgentGuideCatalog.NewReferenceUris.SequenceEqual(expected) && AgentGuideCatalog.AllReferenceUris.Count == 6 &&
                AgentMcpCatalog.Resources.Select(x => x.Uri).ToHashSet().SetEquals(Task031McpClient.ResourceUris),
                "Unexpected guide allowlist.");
            var routes = skill.Split('\n').Where(line => line.StartsWith("| [references/", StringComparison.Ordinal) ||
                line.StartsWith("| [examples/workflows.md]", StringComparison.Ordinal)).ToArray();
            var references = AgentGuideCatalog.AllReferenceUris.Append(prefix + "examples/workflows.md").ToArray();
            Require(routes.Length == 7 && references.All(uri => routes.Count(line => line.Contains("(" + uri[prefix.Length..] + ")") &&
                line.Contains("`" + uri + "`")) == 1), "Missing or duplicated on-demand routes.");
            Require(Encoding.UTF8.GetByteCount(skill) <= 52_000, "Skill entry exceeds 52000 bytes.");
            Require(skill.Contains("sandbox-cpu-emu", StringComparison.Ordinal) &&
                skill.Contains("data.task.tools", StringComparison.Ordinal) && skill.Contains("step.emuReport", StringComparison.Ordinal),
                "Skill entry is missing the unified read-only grant or emu receipt guidance.");
            string traceGuide = Read("references/sandbox_trace_guide.md");
            foreach (string term in new[] { "sandbox-cpu-emu", "emuRequest", "file-slice", "initFromInput", "4096 B", "1024 B",
                "32768 B", "thisArg", "emuReport", "-32602", "component-unavailable", "unsupported-arch", "emu-watchdog-timeout" })
                Require(traceGuide.Contains(term, StringComparison.Ordinal), "Missing CPU emulation guide contract: " + term);
            foreach (var uri in Task031McpClient.ResourceUris.Where(x => x.StartsWith(prefix, StringComparison.Ordinal)))
            {
                string relative = uri["bluebox://".Length..];
                byte[] original = File.ReadAllBytes(Path.Combine(source, relative));
                byte[] copy = File.ReadAllBytes(Path.Combine(installed, relative));
                Require(original.SequenceEqual(copy), "Source and build output differ: " + uri);
                if (expected.Contains(uri)) Require(copy.Length <= 24_576, "Atomic guide exceeds 24576 bytes: " + uri);
            }
            var lines = skill.Split('\n').Where(line => line.StartsWith("| `bluebox_", StringComparison.Ordinal)).ToArray();
            Require(lines.Length == 39 && Task031McpClient.ToolNames.All(name =>
                lines.Count(line => line.StartsWith("| `" + name + "` |", StringComparison.Ordinal)) == 1),
                "Skill tool table must retain all 39 rows exactly once.");
            string skillRoot = Path.Combine(installed, "skill");
            foreach (string docFile in Directory.GetFiles(skillRoot, "*.md", SearchOption.AllDirectories))
            {
                string docDir = Path.GetDirectoryName(docFile)!;
                string docText = File.ReadAllText(docFile, new UTF8Encoding(false, true));
                foreach (Match link in Regex.Matches(docText, @"\[[^\]]+\]\(([^)]+)\)"))
                {
                    string target = link.Groups[1].Value.Trim();
                    if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                        target.StartsWith("bluebox://", StringComparison.OrdinalIgnoreCase) ||
                        target.StartsWith("#", StringComparison.Ordinal))
                        continue;
                    int hash = target.IndexOf('#');
                    string fileTarget = hash >= 0 ? target[..hash] : target;
                    if (string.IsNullOrWhiteSpace(fileTarget)) continue;
                    string resolved = Path.GetFullPath(Path.Combine(docDir, fileTarget));
                    Require(resolved.StartsWith(skillRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
                        File.Exists(resolved), $"Broken relative Markdown link '{target}' in {Path.GetRelativePath(skillRoot, docFile)}");
                }
            }
        });
        test("TASK-122 memory-only release stripping and blind trimming document contract", () =>
        {
            string source = SourceRoot();
            string publish = File.ReadAllText(Path.Combine(source, "scripts", "PublishRelease.ps1"));
            string trimPath = Path.Combine(source, "scripts", "blind", "trim_catalog.py");
            string yi3Path = Path.Combine(source, "scripts", "blind", "Test-Yi3Package.ps1");
            bool hasBlindScripts = File.Exists(trimPath) && File.Exists(yi3Path);
            string trim = hasBlindScripts ? File.ReadAllText(trimPath) : "";
            string yi3 = hasBlindScripts ? File.ReadAllText(yi3Path) : "";
            const string blind = @"盲测|yi3|--round|blindWorkspace|--new-round|BLUEBOX_ROUND|blind-test";
            const string forbidden = @"livemaker|corruptgarden|異穴陵辱3|Gale105|live\.lpb|ましろ色|纯白交响曲|Mashiro[ -]iro Symphony|TpWord|legacy:GAL\b|--ext\s+gal\b|\[\s*""--mcp""\s*\]";
            Require(publish.Contains(blind) && (!hasBlindScripts || yi3.Contains(forbidden)), "Packaging patterns changed.");
            var fragments = new Dictionary<string, string[]>
            {
                ["SKILL.md"] = [
                    "盲测仅查随包官方通用工具，禁止历史资料和本机工具读写。",
                    "，盲测仍保留 `--round <本轮ID>`",
                    "盲测下跳过兼容库查询，`compatibilitySkipped` 为真。",
                    "，盲测须使用本轮证据目录",
                    "盲测遵守指定资料边界。",
                    "盲测包内启动的 MCP 使用该轮独立状态目录，以 `bluebox_workspace` 返回的 `data.blindWorkspace` 和 `data.settingsPath` 为准。"
                ],
                ["examples/workflows.md"] = [
                    "盲测仅查官方通用工具，禁止查看本机工具和兼容性历史。",
                    "，盲测保留本轮启动前缀",
                    "盲测时把这两处 `--receipts $receipts` 换成同一轮的 `--round <轮次> --receipts auto`，脚本在 work 内，清单在 staging 内。",
                    "盲测用 `--round <本轮ID> --receipts auto`，`$statementPath` 指向本轮 work 下的 JSON 文件。",
                    "，盲测时跳过"
                ],
                ["references/project_schema.md"] = [
                    "盲测基线须位于本轮 work 或 project 子目录内，且实际执行入口及核心指纹均匹配当前包。",
                    "，盲测未命中仅代表本轮可见范围"
                ]
            };
            foreach (var uri in Task031McpClient.ResourceUris.Where(x => x.StartsWith("bluebox://skill/", StringComparison.Ordinal)))
            {
                string relative = uri["bluebox://skill/".Length..];
                string original = Read(relative), body = original;
                if (relative == "SKILL.md")
                {
                    const string phrase = "普通版与盲测版都省略";
                    Require(Regex.Matches(body, Regex.Escape(phrase)).Count == 1 && publish.Contains("'" + phrase + "'"), "Missing exact release phrase.");
                    body = body.Replace(phrase, "省略", StringComparison.Ordinal);
                }
                foreach (string fragment in fragments.GetValueOrDefault(relative) ?? [])
                {
                    Require(publish.Contains("'" + fragment + "'") && Regex.Matches(body, Regex.Escape(fragment)).Count == 1,
                        "Release strip fragment drift: " + relative);
                    body = body.Replace(fragment, "", StringComparison.Ordinal);
                }
                Require(!Regex.IsMatch(body, blind, RegexOptions.IgnoreCase), "Unreviewed round-specific guidance: " + relative);
                if (!AgentGuideCatalog.NewReferenceUris.Contains(uri)) continue;
                Require(body == original && !Regex.IsMatch(original, forbidden, RegexOptions.IgnoreCase),
                    "New guide contains excluded text: " + relative);
                if (hasBlindScripts)
                {
                    Require(trim.Contains("\"skill/" + relative + "\"") && trim.Contains("[*FILES, *SCRIPTS") &&
                        trim.Contains("for name in SCRIPTS:"), "New guide is outside the safe trimming stage: " + relative);
                }
            }
        });
    }
}
