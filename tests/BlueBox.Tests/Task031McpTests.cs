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

        RunClient("TASK-031 co-extraction scopes six MCP tools, five Hxv4 actions and denies forged fields", client =>
        {
            client.Initialize();
            var list = client.Request("tools/list").GetProperty("result").GetProperty("tools");
            var tools = list.EnumerateArray().Where(t =>
                t.GetProperty("name").GetString()!.StartsWith("bluebox_co_", StringComparison.Ordinal)).ToArray();
            Require(tools.Length == 6, "Missing or unexpected co-extraction tools.");
            foreach (var tool in tools)
            {
                string name = tool.GetProperty("name").GetString()!;
                bool query = name is "bluebox_co_status" or "bluebox_co_result";
                var hints = tool.GetProperty("annotations");
                Require(hints.GetProperty("readOnlyHint").GetBoolean() == query &&
                    !hints.GetProperty("openWorldHint").GetBoolean() && hints.GetProperty("idempotentHint").GetBoolean() &&
                    hints.GetProperty("destructiveHint").GetBoolean() == (name is "bluebox_co_cancel" or "bluebox_co_finish"),
                    "Wrong co-extraction hints for " + name);
                var output = tool.GetProperty("outputSchema").GetProperty("properties").GetProperty("data").GetProperty("properties");
                Require(output.TryGetProperty("code", out _) && output.TryGetProperty("task", out _) &&
                    output.TryGetProperty("step", out _), "Missing task receipt schema for " + name);
                var fields = tool.GetProperty("inputSchema").GetProperty("properties");
                Require(fields.TryGetProperty("pairingCode", out _) == (name == "bluebox_co_request"),
                    "Pairing is restricted to initial association.");
                if (name == "bluebox_co_invoke")
                {
                    var choices = fields.GetProperty("toolId").GetProperty("enum").EnumerateArray()
                        .Select(item => item.GetString()).ToHashSet();
                    var forbidden = tool.GetProperty("inputSchema").GetProperty("not");
                    Require(choices.SetEquals(["mock-inspect", "mock-verify", "echo", CoHxPlan.Action, CoHxPlan.Extract, CoHxPlan.Compose,
                            CoHxPlan.Audit, CoHxPlan.Pipeline, CoTraceContract.Action, CoEmuContract.Action]) &&
                        forbidden.GetProperty("properties").GetProperty("toolId").GetProperty("enum").EnumerateArray()
                            .Select(p => p.GetString()).ToHashSet().SetEquals([CoHxPlan.Action, CoHxPlan.Extract, CoHxPlan.Compose,
                                CoHxPlan.Audit, CoHxPlan.Pipeline, CoTraceContract.Action, CoEmuContract.Action]) &&
                        fields.GetProperty("candidateNames").GetProperty("maxItems").GetInt32() == 16 &&
                        fields.GetProperty("scope").GetProperty("enum").EnumerateArray().Select(s => s.GetString())
                            .ToHashSet().SetEquals(["member", "package", "edition", "single", "staged", "catalog"]) &&
                        fields.GetProperty("containerPath").GetProperty("maxLength").GetInt32() == 255 &&
                        fields.GetProperty("maxImages").GetProperty("maximum").GetInt32() == 10_000 &&
                        fields.GetProperty("maxScripts").GetProperty("maximum").GetInt32() == 200_000 &&
                        fields.GetProperty("maxVoices").GetProperty("maximum").GetInt32() == 10_000 &&
                        fields.GetProperty("voiceScope").GetProperty("enum").EnumerateArray().Select(s => s.GetString())
                            .ToHashSet().SetEquals(["targeted", "full"]) &&
                        fields.GetProperty("voicePackageId").GetProperty("pattern").GetString() ==
                            fields.GetProperty("packageId").GetProperty("pattern").GetString() &&
                        forbidden.GetProperty("required").EnumerateArray().Any(p => p.GetString() == "limit"),
                        "MCP must constrain Hxv4 and read-only analysis requests to the approved task.");
                }
                var evidence = output.GetProperty("step").GetProperty("properties").GetProperty("hxEvidence").GetProperty("properties");
                var extracted = output.GetProperty("step").GetProperty("properties").GetProperty("hxExtract").GetProperty("properties");
                var composed = output.GetProperty("step").GetProperty("properties").GetProperty("hxCompose").GetProperty("properties");
                var audit = output.GetProperty("step").GetProperty("properties").GetProperty("hxScriptVoice").GetProperty("properties");
                var pipeline = output.GetProperty("step").GetProperty("properties").GetProperty("hxPipeline").GetProperty("properties");
                var taskSchema = output.GetProperty("task").GetProperty("properties");
                var commit = taskSchema.GetProperty("hxCommit").GetProperty("properties");
                foreach (string field in new[] { "effectiveMode", "canCommit", "allowedPackageCount", "missingRequirements" })
                    Require(output.TryGetProperty(field, out _) && taskSchema.TryGetProperty(field, out _),
                        "Missing authorization metadata " + field);
                foreach (string field in new[] { "paired", "authorized", "retryable", "nextAction" })
                    Require(output.TryGetProperty(field, out _), "Missing pairing metadata " + field);
                var progress = output.GetProperty("step").GetProperty("properties").GetProperty("progress").GetProperty("properties");
                foreach (string field in new[] { "stage", "currentPackageId", "packageCount", "packageIndex", "processedMembers", "queuePosition" })
                    Require(progress.TryGetProperty(field, out _), "Missing progress metadata " + field);
                var final = taskSchema.GetProperty("finalizingProgress").GetProperty("properties");
                foreach (string field in new[] { "stage", "completedItems", "totalItems", "newlyProduced", "reusedItems", "writtenBytes", "lastProgressAtUtc" })
                    Require(progress.TryGetProperty(field, out _) && final.TryGetProperty(field, out _), "Progress contract drift: " + field);
                foreach (string field in new[] { "verifiedMembers", "verifiedImages", "verifiedScripts", "failedStage", "retryClass",
                    "volumes", "preflightState", "errorCategory", "cleanupState", "shortfallBytes", "writtenAssets", "writtenDialogues" })
                    Require(commit.TryGetProperty(field, out _), "Commit contract drift: " + field);
                foreach (string field in new[] { "completedPlans", "estimatedRemainingBytes", "quotaBlocked", "canResume" })
                    Require(composed.TryGetProperty(field, out _), "CG contract drift: " + field);
                foreach (string field in new[] { "boundTracks", "boundLines", "mixedCandidateLines", "audioFailureReasons", "metrics" })
                    Require(audit.TryGetProperty(field, out _), "Voice contract drift: " + field);
                var catalogs = composed.GetProperty("catalogPreview").GetProperty("properties");
                var metrics = audit.GetProperty("metrics").GetProperty("properties");
                foreach (string field in new[] { "scriptMilliseconds", "audioMilliseconds", "bindingMilliseconds", "audioChecks", "cacheHits" })
                    Require(metrics.TryGetProperty(field, out _), "Missing audit metrics " + field);
                Require(pipeline.TryGetProperty("catalogPreview", out _) && composed.TryGetProperty("resolvedAliasCount", out _) &&
                    catalogs.TryGetProperty("conflictReason", out _) && pipeline.TryGetProperty("remainingStages", out _) &&
                    extracted.TryGetProperty("unknownFormatRetainedCount", out _) && extracted.TryGetProperty("rejectedChecksumCount", out _),
                    "Missing catalog or extraction failure classification.");
                Require(catalogs.TryGetProperty("recommendedPairs", out _) && catalogs.TryGetProperty("truncated", out _) &&
                    catalogs.GetProperty("candidates").GetProperty("items").GetProperty("properties")
                        .TryGetProperty("versionConflict", out _), "Missing catalog preview metadata.");
                foreach (var field in new[] { "reusedCount", "extractedCount", "totalVoiceStems", "remainingVoiceStems",
                             "unmatchedVoiceStems", "hasMoreVoices", "minimumVoiceBatch" })
                    Require(audit.TryGetProperty(field, out _) && extracted.TryGetProperty(field, out _) &&
                        pipeline.GetProperty("voiceExtraction").GetProperty("properties").TryGetProperty(field, out _),
                        "Missing voice progress field " + field);
                Require(audit.TryGetProperty("reusedAudioFiles", out _) && audit.TryGetProperty("failedAudioFiles", out _),
                    "Missing audio verification counters.");
                foreach (var field in new[] { "requestedScope", "effectiveScope", "packageTargetCount", "referencedStemCount",
                             "unselectedMemberCount", "guidance", "remainingMembers", "hasMoreMembers", "fastReturn" })
                    Require(extracted.TryGetProperty(field, out _), "Missing voice scope field " + field);
                var ledger = commit.GetProperty("packageLedger").GetProperty("items").GetProperty("properties");
                foreach (var field in new[] { "targetCount", "verifiedCount", "excludedExecutableCount", "unselectedCount",
                             "rejectedCount", "reasons", "details" })
                    Require(ledger.TryGetProperty(field, out _), "Missing package ledger field " + field);
                foreach (var field in new[] { "uncomposableCount", "nonPimgContainerCount", "decodeFailed", "remainingPlans", "hasMore" })
                    Require(composed.TryGetProperty(field, out _), "Missing composition progress field " + field);
                Require(taskSchema.TryGetProperty("hostSecondsLeft", out _) && taskSchema.TryGetProperty("publicationState", out _) &&
                    commit.TryGetProperty("skippedExecutableAssets", out _) && commit.TryGetProperty("exclusionReason", out _) &&
                    commit.TryGetProperty("externalDialogueCount", out _), "Missing host finish and safety evidence.");
                Require(audit.TryGetProperty("mainDialogueCount", out _) && audit.TryGetProperty("verifiedPlayable", out _) &&
                    audit.TryGetProperty("patchDialogueCount", out _) && audit.TryGetProperty("externalDialogueCount", out _) &&
                    audit.GetProperty("externalComparison").GetProperty("properties").TryGetProperty("externalKanaRows", out _) &&
                    audit.GetProperty("scriptArchives").GetProperty("items").GetProperty("properties").TryGetProperty("sourceLayer", out _) &&
                    audit.TryGetProperty("audioDecodeFailed", out _) && pipeline.TryGetProperty("stage", out _) &&
                    pipeline.TryGetProperty("failedCount", out _) && pipeline.TryGetProperty("partialPackages", out _) &&
                    pipeline.TryGetProperty("failedMembers", out _) && pipeline.TryGetProperty("failedMembersTruncated", out _) &&
                    pipeline.TryGetProperty("completedStages", out _) &&
                    pipeline.TryGetProperty("status", out _) && commit.TryGetProperty("written", out _) &&
                    commit.TryGetProperty("snapshotId", out _) && commit.TryGetProperty("registered", out _),
                    "Missing script, audio, pipeline or commit receipt schema.");
                Require(composed.TryGetProperty("composedCount", out _) && composed.TryGetProperty("unresolvedReasons", out _) &&
                    composed.GetProperty("catalogAudit").GetProperty("properties").TryGetProperty("mappedMatched", out _),
                    "Missing host composition summary.");
                Require(extracted.TryGetProperty("packages", out _) && extracted.TryGetProperty("manifest", out _) &&
                    extracted.TryGetProperty("statusCounts", out _), "Missing host extraction summary.");
                Require(evidence.TryGetProperty("stage", out _) && evidence.TryGetProperty("code", out _) &&
                    evidence.TryGetProperty("index", out _) && evidence.TryGetProperty("memberMap", out _) &&
                    evidence.TryGetProperty("payload", out _) && evidence.TryGetProperty("verify", out _),
                    "Hxv4 step evidence missing from receipt schema.");
                Reject(name, new { approved = true });
                if (name != "bluebox_co_request") Reject(name, new { });
            }
            var summary = client.Call("bluebox_capabilities", new { summary = true }).GetProperty("data");
            var co = summary.GetProperty("coTask");
            var hx = co.GetProperty("hxv4");
            Require(!co.GetProperty("simulationOnly").GetBoolean() && co.GetProperty("mcpOnly").GetBoolean() &&
                co.GetProperty("userInitiated").GetBoolean() && co.GetProperty("requiresDesktop").GetBoolean() &&
                hx.GetProperty("toolId").GetString() == CoHxPlan.Action && hx.GetProperty("componentId").GetString() == CoHxPlan.Component &&
                hx.GetProperty("policy").GetString() == "stage-only" && hx.GetProperty("requiresProfileConsent").GetBoolean() &&
                !hx.GetProperty("acceptsLimit").GetBoolean() && hx.GetProperty("maxMembers").GetInt32() == 1 &&
                hx.GetProperty("evidence").GetString() == "step.hxEvidence" &&
                hx.GetProperty("extraction").GetProperty("toolId").GetString() == CoHxPlan.Extract &&
                hx.GetProperty("extraction").GetProperty("evidence").GetString() == "step.hxExtract" &&
                hx.GetProperty("composition").GetProperty("toolId").GetString() == CoHxPlan.Compose &&
                hx.GetProperty("composition").GetProperty("evidence").GetString() == "step.hxCompose" &&
                !hx.GetProperty("composition").GetProperty("startsWorker").GetBoolean() &&
                hx.GetProperty("scriptVoice").GetProperty("toolId").GetString() == CoHxPlan.Audit &&
                hx.GetProperty("scriptVoice").GetProperty("evidence").GetString() == "step.hxScriptVoice" &&
                hx.GetProperty("pipeline").GetProperty("toolId").GetString() == CoHxPlan.Pipeline &&
                hx.GetProperty("pipeline").GetProperty("evidence").GetString() == "step.hxPipeline" &&
                co.GetProperty("defaultPolicy").GetString() == "stage-only" &&
                co.GetProperty("finish").GetProperty("evidence").GetString() == "task.hxCommit",
                "Capability metadata widened the Hxv4 task scope.");
            var valid = new { taskId = "task_1", callId = "check-1", packageId = "pkg1", toolId = "mock-inspect", limit = 1 };
            Reject("bluebox_co_request", new { pairingCode = "user-approved" });
            Reject("bluebox_co_invoke", valid with { packageId = "../another" });
            Reject("bluebox_co_invoke", valid with { callId = "call\n" });
            Reject("bluebox_co_invoke", valid with { taskId = new string('a', 65) });
            Reject("bluebox_co_invoke", valid with { toolId = "unregistered" });
            Reject("bluebox_co_invoke", valid with { limit = 1025 });
            Reject("bluebox_co_invoke", valid with { toolId = CoHxPlan.Action });
            var hxCall = new { valid.taskId, valid.callId, valid.packageId, toolId = CoHxPlan.Extract, scope = "member", memberIndex = 1 };
            Reject("bluebox_co_invoke", hxCall with { toolId = CoHxPlan.Action });
            Reject("bluebox_co_invoke", hxCall with { memberIndex = -1 });
            Reject("bluebox_co_invoke", hxCall with { scope = "package" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, valid.packageId, hxCall.toolId, scope = "edition" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, valid.packageId, hxCall.toolId, scope = "package", limit = 5 });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, hxCall.toolId, scope = "edition", candidateNames = new[] { "../x" } });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, hxCall.toolId, scope = "edition", output = "dst" });
            var extraction = client.Call("bluebox_co_invoke",
                new { valid.taskId, valid.callId, hxCall.toolId, scope = "edition", maxMembers = 2, useHxNames = true,
                    candidateNames = new[] { "startup.tjs", "config.tjs" } }, exitCode: 3);
            Require(!extraction.GetProperty("ok").GetBoolean(), "An unpaired extraction was accepted.");
            var voices = new { valid.taskId, valid.callId, valid.packageId, hxCall.toolId, scope = "package",
                voiceScope = "targeted", maxVoices = 5 };
            Reject("bluebox_co_invoke", voices with { scope = "member" });
            Reject("bluebox_co_invoke", voices with { voiceScope = "full" });
            Reject("bluebox_co_invoke", voices with { voiceScope = "everything" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, valid.packageId, hxCall.toolId,
                voices.scope, voices.voiceScope, voices.maxVoices, maxMembers = 1 });
            Require(!client.Call("bluebox_co_invoke", voices, exitCode: 3).GetProperty("ok").GetBoolean() &&
                !client.Call("bluebox_co_invoke", new { valid.taskId, valid.callId, valid.packageId, hxCall.toolId,
                    voices.scope, voiceScope = "full", maxMembers = 4 }, exitCode: 3).GetProperty("ok").GetBoolean(),
                "Unpaired voice scope was accepted.");
            var single = new { valid.taskId, valid.callId, toolId = CoHxPlan.Compose, scope = "single", containerPath = "ev/item.psb" };
            Reject("bluebox_co_invoke", single with { scope = "staged" });
            Reject("bluebox_co_invoke", single with { scope = "catalog" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, single.toolId, scope = "catalog", exportLayers = false });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, single.toolId, scope = "catalog", cgListPath = "cglist.csv" });
            var catalog = client.Call("bluebox_co_invoke", new { valid.taskId, valid.callId, single.toolId, scope = "catalog" },
                exitCode: 3);
            Require(!catalog.GetProperty("ok").GetBoolean(), "Unpaired catalog access.");
            Reject("bluebox_co_invoke", single with { containerPath = "../item.psb" });
            Reject("bluebox_co_invoke", single with { containerPath = "X:/host/item.psb" });
            Reject("bluebox_co_invoke", single with { containerPath = "ev/item.dll" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, valid.packageId, single.toolId, scope = "staged" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, single.toolId, scope = "staged", maxImages = 10_001 });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, single.toolId, scope = "staged", cgListPath = "../x.csv" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, single.toolId, scope = "staged", diffMapPath = "C:/a.csv" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, single.toolId, scope = "staged", limit = 10 });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, single.toolId, single.scope, single.containerPath,
                layerId = 4, diffName = "a" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, hxCall.toolId, scope = "edition", exportLayers = false });
            var composition = client.Call("bluebox_co_invoke",
                new { valid.taskId, valid.callId, single.toolId, single.scope, single.containerPath, layerId = 1, exportLayers = false },
                exitCode: 3);
            var staged = client.Call("bluebox_co_invoke",
                new { valid.taskId, valid.callId, single.toolId, scope = "staged", maxImages = 4, exportLayers = true,
                    cgListPath = "data/cglist.csv", diffMapPath = "patch/imagediffmap.csv" }, exitCode: 3);
            Require(!composition.GetProperty("ok").GetBoolean() && !staged.GetProperty("ok").GetBoolean(),
                "An unpaired composition action was accepted.");
            var auditCall = new { valid.taskId, valid.callId, toolId = CoHxPlan.Audit, voicePackageId = "VOICE_2",
                maxScripts = 200_000, maxVoices = 10_000 };
            Reject("bluebox_co_invoke", auditCall with { voicePackageId = "../voice.xp3" });
            Reject("bluebox_co_invoke", auditCall with { maxScripts = 200_001 });
            Reject("bluebox_co_invoke", auditCall with { maxVoices = 0 });
            Reject("bluebox_co_invoke", auditCall with { toolId = CoHxPlan.Compose });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, valid.packageId, auditCall.toolId });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, auditCall.toolId, maxMembers = 2 });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, auditCall.toolId, stagedDir = "other" });
            var flowCall = new { valid.taskId, valid.callId, toolId = CoHxPlan.Pipeline, valid.packageId, voicePackageId = "pkg2",
                maxScripts = 2, maxVoices = 1, maxMembers = 3, maxImages = 4, exportLayers = false,
                cgListPath = "main/cglist.csv", diffMapPath = "imagediffmap.csv" };
            Reject("bluebox_co_invoke", flowCall with { voicePackageId = valid.packageId });
            Reject("bluebox_co_invoke", flowCall with { maxVoices = 10_001 });
            Reject("bluebox_co_invoke", flowCall with { maxScripts = 0 });
            Reject("bluebox_co_invoke", flowCall with { diffMapPath = "../outside.csv" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, flowCall.toolId, scope = "edition" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, flowCall.toolId, candidateNames = new[] { "a" } });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, flowCall.toolId, project = "other" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, flowCall.toolId, limit = 2 });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, flowCall.toolId, registerOnSuccess = true });
            foreach (object command in new object[] { auditCall, flowCall, new { valid.taskId, valid.callId, flowCall.toolId },
                         new { valid.taskId, valid.callId, auditCall.toolId } })
                Require(!client.Call("bluebox_co_invoke", command, exitCode: 3).GetProperty("ok").GetBoolean(),
                    "An unpaired audit or pipeline was accepted.");
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, valid.packageId, toolId = CoHxPlan.Action, dll = "other.dll" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, valid.packageId, toolId = CoHxPlan.Action, seed = "1111" });
            Reject("bluebox_co_invoke", new { valid.taskId, valid.callId, valid.packageId, toolId = CoHxPlan.Action, profileConsent = true });
            Reject("bluebox_co_finish", new { valid.taskId, policy = "patch-project", registerOnSuccess = true });
            Reject("bluebox_co_status", new { valid.taskId, token = "takeover" });
            Reject("bluebox_co_result", new { valid.taskId, output = "elsewhere" });
            Ping(client);

            void Reject(string name, object arguments) =>
                ExpectError(client.Request("tools/call", new { name, arguments }), -32602);
        });

        RunClient($"TASK-031 MCP capability metadata, {Task031McpClient.ToolNames.Length} tool schemas and {Task031McpClient.ResourceUris.Length} resources agree", client =>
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
                var outputSchema = tool.GetProperty("outputSchema");
                Require(outputSchema.GetProperty("properties").GetProperty("guide").GetProperty("type").GetString() == "string" &&
                    !outputSchema.GetProperty("required").EnumerateArray().Any(value => value.GetString() == "guide"),
                    "Guide must be optional in every envelope.");
                Require(!string.IsNullOrWhiteSpace(tool.GetProperty("description").GetString()) &&
                    schema.GetProperty("type").GetString() == "object" && !schema.GetProperty("additionalProperties").GetBoolean() &&
                    schema.GetProperty("properties").ValueKind == JsonValueKind.Object, $"Unbounded or incomplete tool schema: {tool}");
                if (!schema.TryGetProperty("required", out var required)) continue;
                foreach (var name in required.EnumerateArray())
                    Require(schema.GetProperty("properties").TryGetProperty(name.GetString()!, out _), "Unspecified required argument.");
            }
            var envelope = client.Call("bluebox_capabilities");
            Require(!envelope.TryGetProperty("guide", out _), "Clean MCP success has a guide.");
            var capabilities = envelope.GetProperty("data").GetProperty("mcp");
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
                    string relative = uri["bluebox://".Length..];
                    byte[] bytes = File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(Locate())!, relative));
                    Require(bytes.SequenceEqual(System.Text.Encoding.UTF8.GetBytes(text)), "MCP resource differs from shipped UTF-8 bytes: " + uri);
                    if (uri is "bluebox://skill/SKILL.md" or "bluebox://skill/examples/workflows.md")
                        Require(text.Contains("--mcp", StringComparison.Ordinal) && text.Contains("bluebox_ingest", StringComparison.Ordinal) &&
                            text.Contains(CoHxPlan.Action, StringComparison.Ordinal) && text.Contains("step.hxEvidence", StringComparison.Ordinal) &&
                            text.Contains(CoHxPlan.Extract, StringComparison.Ordinal) && text.Contains("step.hxExtract", StringComparison.Ordinal) &&
                            text.Contains(CoHxPlan.Compose, StringComparison.Ordinal) && text.Contains("step.hxCompose", StringComparison.Ordinal) &&
                            text.Contains(CoHxPlan.Audit, StringComparison.Ordinal) && text.Contains("step.hxScriptVoice", StringComparison.Ordinal) &&
                            text.Contains(CoHxPlan.Pipeline, StringComparison.Ordinal) && text.Contains("step.hxPipeline", StringComparison.Ordinal) &&
                            text.Contains("task.hxCommit", StringComparison.Ordinal) && text.Contains("registration-pending", StringComparison.Ordinal),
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
            ExpectError(client.Request("resources/read", new { uri = AgentGuideCatalog.FailureAttributionUri + "#unknown" }), -32002);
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
            ExpectError(client.Request("tools/call", new { name = "bluebox_db_query", arguments = new { kind = "bogus" } }), -32602);
            ExpectError(client.Request("tools/call", new { name = "bluebox_db_query", arguments = new { kind = "SCRIPT" } }), -32602);
            ExpectError(client.Request("tools/call", new { name = "bluebox_db_query", arguments = new { capability = "repack" } }), -32602);
            var dbTool = client.Request("tools/list").GetProperty("result").GetProperty("tools").EnumerateArray()
                .Single(t => t.GetProperty("name").GetString() == "bluebox_db_query");
            var dbOutputProps = dbTool.GetProperty("outputSchema").GetProperty("properties").GetProperty("data").GetProperty("properties");
            Require(dbOutputProps.TryGetProperty("filters", out _) && dbOutputProps.TryGetProperty("formats", out _) &&
                dbOutputProps.TryGetProperty("localEngines", out _) && dbOutputProps.TryGetProperty("stats", out _),
                "bluebox_db_query outputSchema missing core matrix properties.");
            var filtered = client.Call("bluebox_db_query", new { kind = "script", capability = "parse-text", stats = true }).GetProperty("data");
            Require(filtered.GetProperty("formats").GetArrayLength() > 0 &&
                filtered.GetProperty("formats").EnumerateArray().All(row =>
                    row.GetProperty("kind").GetString() == "script" &&
                    row.GetProperty("capabilities").GetProperty("parseText").GetBoolean() &&
                    !row.GetProperty("capabilities").GetProperty("repack").GetBoolean()) &&
                filtered.GetProperty("stats").GetProperty("formatMatrix").GetProperty("repackSupported").GetBoolean() == false &&
                filtered.GetProperty("stats").GetProperty("matchedMatrix").GetProperty("totalFormats").GetInt32() ==
                    filtered.GetProperty("formats").GetArrayLength(),
                "MCP bluebox_db_query kind/capability matrix filtering failed.");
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
            var hardFailure = client.Call("bluebox_ingest", new { stagedDir = staged, output }, exitCode: 1);
            Require(hardFailure.GetProperty("guide").GetString() == AgentGuideCatalog.FailureAttributionUri &&
                !Directory.Exists(output), "Hard failure route or Core's disjoint path validation was lost.");
            var partial = client.Call("bluebox_ingest", new { stagedDir = staged, output = Path.Combine(work, "partial-project") }, exitCode: 2);
            Require(partial.GetProperty("guide").GetString() == AgentGuideCatalog.IssueAndIntakeUri &&
                partial.GetProperty("warnings").GetArrayLength() > 0 &&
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

    private sealed class CoExecutor : ICoTaskExecutor
    {
        internal readonly TaskCompletionSource Running = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CoTaskOutput> ExecuteAsync(CoTaskCommand command, CancellationToken token)
        {
            if (command.CallId == "cancel-me")
            {
                Running.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(15), token);
            }
            return new CoTaskOutput(true);
        }
    }

    // Registered by TopicCConsentTests, so this runs both in --check-c1-consent and the full suite.
    internal static void CheckCoTask(string root)
    {
        string work = Path.Combine(root, "task080-mcp");
        string portable = Path.Combine(work, "portable");
        string executable = Task032WorkspaceTests.CopyCli(portable);
        string receipts = Path.Combine(work, "receipts");
        string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        string input = Path.Combine(source, "fixture.bin");
        string output = Path.Combine(work, "output");
        File.WriteAllText(input, "simulated package");
        using var client = new Task031McpClient(work, executable: executable, prefix: ["--receipts", receipts]);
        client.Initialize();
        const string marker = "private-test-input";
        foreach (object? invalid in new object?[] { marker, marker.PadRight(32, '0'), new string('A', 32) + "\n",
                     new string('B', 31), " ", null, 918273645, new { marker } })
        {
            var reply = client.Request("tools/call", new { name = "bluebox_co_request", arguments = new { pairingCode = JsonSerializer.SerializeToElement(invalid) } });
            Require(reply.TryGetProperty("error", out var error) && error.GetProperty("code").GetInt32() == -32602 &&
                error.GetProperty("message").GetString() is { } hint && hint.Contains("桌面端共解任务卡", StringComparison.Ordinal) &&
                hint.Contains("32 位十六进制一次性配对码", StringComparison.Ordinal) &&
                !reply.GetRawText().Contains(marker, StringComparison.Ordinal) &&
                !reply.GetRawText().Contains("918273645", StringComparison.Ordinal) &&
                !reply.GetRawText().Contains(new string('A', 32), StringComparison.Ordinal) &&
                !reply.GetRawText().Contains(new string('B', 31), StringComparison.Ordinal),
                "Invalid pairing codes require a fixed, non-disclosing format hint.");
        }
        var offline = client.Call("bluebox_co_request", new { pairingCode = new string('b', 32) }, exitCode: 3);
        Require(offline.GetProperty("guide").GetString() == AgentGuideCatalog.FailureAttributionUri &&
            offline.GetProperty("data").GetProperty("code").GetString() == "desktop-offline",
            "An isolated CLI accepted a task without a desktop.");

        var offlineHx = client.Call("bluebox_co_invoke",
            new { taskId = "absent", callId = "hx-01", packageId = "pkg1", toolId = CoHxPlan.Action }, exitCode: 3);
        Require(offlineHx.GetProperty("data").GetProperty("code").GetString() == "desktop-offline",
            "Hxv4 accepted a step outside a desktop task.");

        var executor = new CoExecutor();
        string[] tools = ["mock-inspect", "mock-verify"];
        using var policy = new CoTaskPolicy(new CoTaskBinding("scan", "planned", "", output, source, 0, "test", "",
            Path.Combine(work, "stage"), new() { ["pkg1"] = input }, tools,
            new(TimeSpan.FromMinutes(2), 10, 100, 10, 2)), executor);
        using var broker = new BlueBox.Desktop.CoTaskBroker(portable, policy);
        string pairingCode = broker.PairingCode;
        var request = client.Call("bluebox_co_request", new { pairingCode }, contentLength: true);
        var pending = request.GetProperty("data");
        Require(pending.GetProperty("code").GetString() == "pending-decision" && pending.GetProperty("paired").GetBoolean() &&
            !pending.GetProperty("authorized").GetBoolean() && pending.GetProperty("retryable").GetBoolean() &&
            pending.GetProperty("effectiveMode").GetString() == "pending" && !pending.GetProperty("canCommit").GetBoolean() &&
            pending.GetProperty("allowedPackageCount").GetInt32() == 0 && pending.GetProperty("missingRequirements").GetArrayLength() > 0 &&
            pending.GetProperty("nextAction").GetString()!.Contains("授权并开始共解") &&
            pending.GetProperty("nextAction").GetString()!.Contains("不要重复索取配对码"), "Pairing was confused with approval.");
        string taskId = request.GetProperty("data").GetProperty("task").GetProperty("taskId").GetString()!;
        Require(taskId == policy.TaskId && broker.IsPaired && pairingCode.Length == 32 &&
            !request.GetRawText().Contains(pairingCode, StringComparison.OrdinalIgnoreCase), "Session association failed or leaked its code.");
        Require(!client.Call("bluebox_co_status", new { taskId }).GetProperty("data").GetProperty("authorized").GetBoolean(),
            "Polling gave the client permission.");
        Require(!policy.Decide(true, ["pkg1"], tools, CoWritePolicy.CreateProject, true) &&
            policy.Decide(true, ["pkg1"], tools, CoWritePolicy.StageOnly, false), "Mock grant was not limited to rehearsal.");
        var repeated = client.Call("bluebox_co_request", new { taskId }).GetProperty("data");
        Require(repeated.GetProperty("paired").GetBoolean() && repeated.GetProperty("authorized").GetBoolean() &&
            !repeated.GetProperty("retryable").GetBoolean(), "Bound session missed the desktop grant.");
        foreach (var reply in new[] { repeated, client.Call("bluebox_co_status", new { taskId }).GetProperty("data") })
        foreach (var view in new[] { reply, reply.GetProperty("task") })
            Require(view.GetProperty("effectiveMode").GetString() == "simulation-only" &&
                !view.GetProperty("canCommit").GetBoolean() && view.GetProperty("allowedPackageCount").GetInt32() == 0 &&
                view.GetProperty("missingRequirements").GetArrayLength() > 0,
                "MCP reported a mock approval as a real project write grant.");
        Require(repeated.GetProperty("task").GetProperty("taskId").GetString() == taskId,
            "The bound MCP session could not resume its task without a second pairing code.");
        using (var other = new Task031McpClient(work, executable: executable))
        {
            other.Initialize();
            var denied = other.Call("bluebox_co_status", new { taskId }, exitCode: 3);
            Require(denied.GetProperty("data").GetProperty("code").GetString() == "session-denied",
                "A second MCP process took over by task ID.");
            other.End();
        }
        var step = new { taskId, callId = "first", toolId = "mock-inspect", packageId = "pkg1", limit = 2 };
        var outside = client.Call("bluebox_co_invoke", step with { callId = "outside", packageId = "pkg2" }, exitCode: 3);
        Require(outside.GetProperty("data").GetProperty("code").GetString() == "out-of-scope", "Out-of-scope package accepted.");
        var deniedHx = client.Call("bluebox_co_invoke",
            new { taskId, callId = "hx-02", step.packageId, toolId = CoHxPlan.Action }, exitCode: 3).GetProperty("data");
        Require(deniedHx.GetProperty("code").GetString() == "out-of-scope" &&
            !deniedHx.GetProperty("step").TryGetProperty("hxEvidence", out _),
            "An approved mock task was used to derive an Hxv4 profile.");
        client.Call("bluebox_co_invoke", step);
        client.Call("bluebox_co_invoke", step, contentLength: true);
        var receipt = client.Call("bluebox_co_result", new { taskId, step.callId }).GetProperty("data");
        Require(receipt.GetProperty("step").GetProperty("state").GetString() == "completed" &&
            !receipt.GetProperty("step").TryGetProperty("hxEvidence", out _), "Mock receipt changed or returned Hxv4 evidence.");

        // A pending invoke must neither serialize client access nor block cancellation in the MCP server.
        int invoke = client.SendRequest("tools/call", new
        {
            name = "bluebox_co_invoke", arguments = step with { callId = "cancel-me", toolId = "mock-verify" }
        });
        Require(executor.Running.Task.Wait(TimeSpan.FromSeconds(15)), "Second tool did not reach the mock executor.");
        var live = client.Call("bluebox_co_status", new { taskId }).GetProperty("data").GetProperty("task")
            .GetProperty("steps").EnumerateArray().Single(s => s.GetProperty("callId").GetString() == "cancel-me");
        Require(live.GetProperty("state").GetString() == "running" &&
            live.GetProperty("progress").GetProperty("currentPackageId").GetString() == "pkg1",
            "Cannot observe the active step from a concurrent MCP call.");
        int cancel = client.SendRequest("tools/call", new
        {
            name = "bluebox_co_cancel", arguments = new { taskId, callId = "cancel-me" }
        });
        var responses = new[] { client.Receive(), client.Receive() }
            .ToDictionary(r => r.GetProperty("id").GetInt32(), r => r.GetProperty("result"));
        Require(responses[invoke].GetProperty("isError").GetBoolean() && !responses[cancel].GetProperty("isError").GetBoolean() &&
            responses[invoke].GetProperty("structuredContent").GetProperty("data").GetProperty("code").GetString() == "step-cancelled",
            "Cancellation failed to reach the in-flight step.");
        var status = client.Call("bluebox_co_status", new { taskId }).GetProperty("data").GetProperty("task");
        Require(status.GetProperty("state").GetString() == "active" && status.GetProperty("attemptsLeft").GetInt32() == 8,
            "Step cancellation ended the grant or replay consumed an extra attempt.");
        client.Call("bluebox_co_finish", new { taskId });
        client.Call("bluebox_co_finish", new { taskId });
        client.End();
        var final = policy.Snapshot();
        Require(final.State == CoTaskState.Completed && final.Counters == new CoTaskCounters(1, 1, 0, 2, 2, 0, 0) &&
            !Directory.Exists(output), "MCP replay duplicated an effect or modified the simulated project.");
        var files = Directory.GetFiles(receipts, "*.json");
        Require(files.Length > 0 && files.All(file => !File.ReadAllText(file).Contains(pairingCode, StringComparison.OrdinalIgnoreCase)),
            "MCP receipts persisted the pairing code.");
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
