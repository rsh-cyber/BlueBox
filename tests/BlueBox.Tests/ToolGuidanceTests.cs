using System.IO;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class ToolGuidanceTests
{
    private static void GuideContracts(Action<string, Action> test)
    {
        const string failure = AgentGuideCatalog.FailureAttributionUri;
        const string intake = AgentGuideCatalog.IssueAndIntakeUri;
        const string trace = AgentGuideCatalog.SandboxTraceUri;
        const string hx = AgentGuideCatalog.SandboxHxv4Uri;
        static JsonElement Json(string value)
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.Clone();
        }
        static void CheckUri(string? actual, string? expected)
        {
            Require(actual == expected && (actual == null ||
                (!actual.Contains('#') && AgentMcpCatalog.Resources.Any(r => r.Uri == actual))), "Incorrect or unregistered guide.");
        }
        test("TASK-122 hint routing covers every known reason and a safe fallback", () =>
        {
            foreach (string reason in new[] { "check-scan-scope", "no-usable-output", "review-local-engine", "unknown" })
                CheckUri(AgentGuideCatalog.ForHint(reason, "probe"), failure);
            foreach (string reason in new[] { "issue-feedback", "only-if-staged", "unmapped-external-assets", "project-correction",
                "script-evidence", "voice-evidence", "image-evidence", "audio-range" })
                CheckUri(AgentGuideCatalog.ForHint(reason, "ingest"), intake);
            foreach (string reason in new[] { "unconfirmed-overlay", "confirm-source-before-local-engine" })
                CheckUri(AgentGuideCatalog.ForHint(reason, "probe"), trace);
            foreach (var id in new[] { "ingest", "verify-manifest", "probe-script", "verify-script-map", "patch", "diagnose" })
                Require(AgentToolGuidance.ExecutionGuide(id)!.EndsWith(intake + "。", StringComparison.Ordinal), "Missing tool-card guide.");
            Require(AgentToolGuidance.ExecutionGuide("unknown") == null, "Unrelated tool got an execution guide.");
        });
        test("TASK-122 outcome routing preserves clean success and gives hard failures priority", () =>
        {
            foreach (string command in AgentMcpCatalog.Commands.Append("future-unknown"))
            {
                CheckUri(AgentGuideCatalog.ForOutcome(command, 0, null, new { unrelated = true }), null);
                CheckUri(AgentGuideCatalog.ForOutcome(command, 1, null, null), failure);
                CheckUri(AgentGuideCatalog.ForOutcome(command, 3, null, null), failure);
                CheckUri(AgentGuideCatalog.ForOutcome(command, 2, "hard-failure", null), failure);
                CheckUri(AgentGuideCatalog.ForOutcome(command, 0, "hard-failure", null), failure);
                bool review = command is "ingest" or "patch" or "voice-align" or "issue-proposal prepare" or
                    "issue-proposal submit" or "issue-proposal revise";
                CheckUri(AgentGuideCatalog.ForOutcome(command, 2, null, null), review ? intake : failure);
            }
            CheckUri(AgentGuideCatalog.ForOutcome("scan", 0, null, Json("""{"step":{"traceReport":{"stopReason":"error"}}}""")), null);
        });
        test("TASK-122 nested co diagnostics including normal native exit and no-failure sentinel", () =>
        {
            foreach ((string json, string? expected) in new (string, string?)[]
            {
                ("""{"step":{"traceReport":{"stopReason":"exited"},"state":"completed"},"task":{"hxCommit":{"failedStage":"none"}}}""", null),
                ("""{"step":{"traceReport":{"stopReason":"completed"}}}""", null),
                ("""{"step":{"traceReport":{"stopReason":"process-exited"}}}""", null),
                ("""{"step":{"traceReport":{"stopReason":"timeout"}}}""", null),
                ("""{"step":{"traceReport":{"stopReason":"max-events"}}}""", null),
                ("""{"step":{"traceReport":{"stopReason":"launch-failed-623"}}}""", trace),
                ("""{"step":{"traceReport":{"stopReason":"temp-budget-exceeded"}}}""", trace),
                ("""{"step":{"traceReport":{"stopReason":"initial-breakpoint-missing"}}}""", trace),
                ("""{"step":{"traceReport":{"stopReason":"exited"},"state":"failed"}}""", trace),
                ("""{"step":{"emuReport":{"ok":true,"stopReason":"returned"},"state":"completed"}}""", null),
                ("""{"step":{"emuReport":{"ok":false,"stopReason":"import-hit"},"state":"failed"}}""", trace),
                ("""{"step":{"toolId":"sandbox-cpu-emu","state":"failed","reason":"unsupported-arch"}}""", trace),
                ("""{"task":{"hxCommit":{"preflightState":"disk-space-low"}}}""", failure),
                ("""{"task":{"hxCommit":{"preflightState":"failed","errorCategory":"disk-space-low","failedStage":"disk-check"}}}""", failure),
                ("""{"task":{"hxCommit":{"failedStage":"reopen-verify"}}}""", failure),
                ("""{"task":{"publicationState":"published-pending-registration"}}""", failure),
                ("""{"step":{"hxCompose":{"status":"ambiguous-catalog"}}}""", hx),
                ("""{"step":{"hxCompose":{"status":"partial"}}}""", hx),
                ("""{"step":{"hxCompose":{"selectionRequired":true}}}""", hx),
                ("""{"step":{"hxCompose":{"quotaBlocked":true}}}""", hx),
                ("""{"step":{"hxExtract":{"status":"partial"}}}""", hx),
                ("""{"step":{"hxPipeline":{"status":"partial"}}}""", hx),
                ("""{"step":{"reason":"partial"}}""", hx),
                ("""{"step":{"hxCompose":{"status":"completed","quotaBlocked":false}},"task":{"hxCommit":{"failedStage":"none","preflightState":"passed"}}}""", null),
                ("""{"step":{"hxCompose":{"status":"partial"}},"task":{"hxCommit":{"failedStage":"disk-check"}}}""", failure),
                ("""{"step":{"state":"failed","reason":"worker-missing"}}""", failure),
                ("""{"step":{"state":"failed","reason":"target-exit-c0000142"}}""", trace),
                ("""{"task":{"state":"expired"}}""", failure),
                ("""{"task":{"state":"active","reason":"disk-space-low"}}""", failure),
                ("""{"task":{"state":"active","reason":"active"}}""", null),
                ("""{"step":null,"task":[]}""", null)
            })
                CheckUri(AgentGuideCatalog.ForOutcome("co status", 0, null, Json(json)), expected);
            foreach (string code in new[] { "trace-target-failed", "launch-failed-623", "host-launch-failed-5",
                "target-exit-c0000142", "target-unhandled-exception", "pin-failed", "invalid-sid", "access-denied",
                "temp-budget-exceeded", "initial-breakpoint-missing", "arch-mismatch", "executable-missing", "emu-failed", "emu-watchdog-timeout" })
                CheckUri(AgentGuideCatalog.ForOutcome("co invoke", 3, code, null), trace);
            foreach (string json in new[] { """{"code":"trace-invalid"}""", """{"step":{"reason":"arch-mismatch"}}""",
                """{"step":{"traceReport":{"stopReason":"launch-failed-623"}}}""",
                """{"step":{"emuReport":{"ok":false,"stopReason":"wx-violation"}}}""",
                """{"step":{"toolId":"sandbox-cpu-emu","reason":"component-unavailable"}}""" })
                CheckUri(AgentGuideCatalog.ForOutcome("co result", 3, null, Json(json)), trace);
        });
        test("TASK-122 nested proposal preflight supports typed and JSON data and evidence remains identical", () =>
        {
            foreach (string rule in new[] { "signature-content", "size-limit", "private-value", "single-token", "text-safety" })
            {
                var data = new { submissionPreflight = new { stage = "validation", rule, field = "magicHex" } };
                CheckUri(AgentGuideCatalog.ForOutcome("local-engine propose", 0, null, data), failure);
                CheckUri(AgentGuideCatalog.ForOutcome("local-engine propose", 0, null, JsonSerializer.SerializeToElement(data)), failure);
                var report = new { schemaVersion = 1, command = "local-engine propose", appVersion = "1.2.2",
                    exitCode = 0, ok = true, data, warnings = new[] { "preflight" } };
                var original = IssueProposalEvidence.Project(JsonSerializer.SerializeToElement(report), observed: false);
                var guided = IssueProposalEvidence.Project(JsonSerializer.SerializeToElement(new
                {
                    report.schemaVersion, report.command, report.appVersion, report.exitCode, report.ok, report.data, report.warnings, guide = failure
                }), observed: false);
                Require(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(original), JsonSerializer.SerializeToElement(guided)) &&
                    original.Facts.Any(f => f.Name == "submissionPreflight.rule" && f.Value == rule), "Guide changed issue evidence.");
            }
            CheckUri(AgentGuideCatalog.ForOutcome("local-engine propose", 0, null, new { submissionPreflight = (object?)null }), null);
            CheckUri(AgentGuideCatalog.ForOutcome("local-engine propose", 0, null, new { submissionPreflight = false }), null);
            CheckUri(AgentGuideCatalog.ForOutcome("local-engine propose", 0, null, Json("""{"submissionPreflight":{}}""")), null);
            CheckUri(AgentGuideCatalog.ForOutcome("local-engine propose", 0, null, Json("""{"submissionPreflight":false}""")), null);
            CheckUri(AgentGuideCatalog.ForOutcome("local-engine propose", 0, null, Json("""{"submissionPreflight":0}""")), null);
            CheckUri(AgentGuideCatalog.ForOutcome("local-engine propose", 0, null, Json("""{"submissionPreflight":null}""")), null);
        });
        test("TASK-122 real CLI envelope builder omits clean guide and carries nested outcomes", () =>
        {
            // Tests intentionally do not link the CLI assembly; inspect the same built entry
            // that the subprocess tests use, without starting any game or broker.
            var assembly = System.Reflection.Assembly.LoadFrom(Path.ChangeExtension(Locate(), ".dll"));
            var program = assembly.GetType("BlueBox.Cli.Program", throwOnError: true)!;
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var resultEnvelope = program.GetMethod("ResultEnvelope", flags)!;
            var failureEnvelope = program.GetMethod("Failure", flags)!;
            JsonElement Build(string command, AgentResult result) => JsonSerializer.SerializeToElement(
                resultEnvelope.Invoke(null, [command, result, false]), DataJson.LineOptions);
            void Verify(JsonElement envelope, int code, bool ok, string? expected)
            {
                Require(envelope.GetProperty("exitCode").GetInt32() == code && envelope.GetProperty("ok").GetBoolean() == ok &&
                    (envelope.GetProperty("error").ValueKind == JsonValueKind.Null) == ok, "Envelope semantics changed.");
                if (expected == null) Require(!envelope.TryGetProperty("guide", out _), "Clean success serialized null guide.");
                else CheckUri(envelope.GetProperty("guide").GetString(), expected);
            }
            Verify(Build("scan", new AgentResult(new { clean = true })), 0, true, null);
            Verify(Build("ingest", new AgentResult(new { published = false }, 2)), 2, true, intake);
            Verify(Build("co invoke", new AgentResult(Json("""{"step":{"traceReport":{"stopReason":"initial-breakpoint-missing"}}}"""))),
                0, true, trace);
            Verify(Build("co status", new AgentResult(Json("""{"step":{"hxCompose":{"selectionRequired":true}}}"""))), 0, true, hx);
            Verify(Build("co finish", new AgentResult(Json("""{"task":{"hxCommit":{"failedStage":"disk-check"}}}"""))), 0, true, failure);
            Verify(Build("local-engine propose", new AgentResult(new { submissionPreflight = new { rule = "signature-content" } })), 0, true, failure);
            Verify(Build("co invoke", new AgentResult(Json("""{"code":"trace-target-failed"}"""), 3)
                { FailureReason = "trace-target-failed" }), 3, false, trace);
            Verify(JsonSerializer.SerializeToElement(failureEnvelope.Invoke(null, ["inspect", new ArgumentException("fixture")]), DataJson.LineOptions),
                1, false, failure);
        });
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        GuideContracts(test);
        var work = Directory.CreateDirectory(Path.Combine(root, "guidance")).FullName;
        var agent = new AgentCommands(Path.Combine(work,"portable"));
        string Make(string folder, string filename, int overlay)
        {
            string game = Directory.CreateDirectory(Path.Combine(work, folder)).FullName;
            byte[] pe = Task062InspectAndProbeTests.MakeInspectPeImage();
            Array.Resize(ref pe, 0xA00 + overlay);
            File.WriteAllBytes(Path.Combine(game, filename), pe);
            return game;
        }
        static JsonElement Data(AgentResult result) => JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions);
        test("Flow2 scan identifies an unconfirmed large overlay with a bounded probe and both search transports", () =>
        {
            string game = Make("large","game.exe", 262144);
            var data = Data(agent.Scan(game));
            Require(data.TryGetProperty("toolHints", out var list), "Scan returned no toolHints.");
            var hint = list.EnumerateArray().Single(h=>h.GetProperty("anchor").GetString()=="pe-overlay");
            Require(hint.GetProperty("guide").GetString() == AgentGuideCatalog.SandboxTraceUri &&
                hint.GetProperty("source").GetString()=="game.exe" &&
                hint.GetProperty("offset").GetInt64()==0xA00 && hint.GetProperty("bytes").GetInt64()==262144 &&
                hint.GetProperty("tool").GetString()=="probe" && hint.GetProperty("cli").GetString()!.Contains("tool-library search") &&
                hint.GetProperty("mcp").GetProperty("name").GetString()=="bluebox_tool_search", "Incomplete overlay evidence.");
            Require(!data.GetProperty("sourceRoutes").EnumerateArray().Any(t=>t.GetProperty("role").GetString()=="primary"),
                "A PE overlay alone is not proof of a game archive.");
            var probe = Data(agent.Probe(Path.Combine(game,"game.exe"),"signatures","pe-overlay",scanBytes:65536));
            Require(probe.GetProperty("truncated").GetBoolean(), "Window truncation must remain visible.");
        });
        test("R3 executable action has real argv and matching MCP, independent from catalog search", () =>
        {
            string dir=Make("队员's [a]","小 游戏.exe",262144);
            var hint=Data(agent.Scan(dir)).GetProperty("toolHints").EnumerateArray().Single(x=>x.GetProperty("tool").GetString()=="probe");
            var action=hint.GetProperty("action");
            var argv=action.GetProperty("argv").EnumerateArray().Select(v=>v.GetString()!).ToArray();
            var mcp=action.GetProperty("mcp");
            Require(argv[0]=="probe" && argv[1]==Path.Combine(dir,"小 游戏.exe") &&
                action.GetProperty("cli").GetString()!.Contains("队员''s [a]") &&
                mcp.GetProperty("name").GetString()=="bluebox_probe" &&
                mcp.GetProperty("arguments").GetProperty("path").GetString()==argv[1] &&
                !action.GetProperty("writesFiles").GetBoolean() && action.GetProperty("state").GetString()=="ready","Unsafe or inconsistent action.");
            var result=Invoke([..argv,"--quiet"]);
            Expect(result,0);
            Require(result.Data.GetProperty("scanStart").GetInt64()==0xA00 && result.Data.GetProperty("scannedBytes").GetInt32()==65536,"Wrong anchor.");
            var check=AgentToolGuidance.ForProject(false, [], [], true,true);
            Require(check.All(h=>h.Tool!="diagnose"),"Diagnosis loop");
        });
        test("Flow2 installer and ordinary executable do not trigger overlay suggestions", () =>
        {
            foreach (var game in new[]{Make("helper","unins000.exe",262144),Make("plain","game.exe",0)})
            {
                var data=Data(agent.Scan(game));
                Require(data.TryGetProperty("toolHints", out var list) && !list.EnumerateArray().Any(x=>x.GetProperty("anchor").GetString()=="pe-overlay"),
                    "Check overlay role, not just the extension.");
            }
        });
        test("Flow2 mixed and repeated sources retain individual routes, clean primary is silent", () =>
        {
            var game = new GameCandidate { Root = work, PackageCoverage = [
                new() { Source = "main.dat", Format = "data", DirectoryReadable = true },
                new() { Source = "logo.png", PeripheralKind = "外围图像", DirectoryReadable = true }] };
            var scan = new ScanResult();
            AgentToolGuidance.Hint[] Hints(bool blind) => AgentToolGuidance.ForScan(scan, [game],
                AgentSourceRouting.FromScan(scan, [game]), officialOnly: blind);
            Require(Hints(false).Length == 0, "Successful primary generated work.");
            game.PackageCoverage.Add(new() { Source = "missing.bin", Format = "待识别封包" });
            game.PackageCoverage.Add(new() { Source = "MISSING.bin", Format = "待识别封包" });
            var hint = Hints(false).Single();
            Require(hint is { Source: "missing.bin", Tool: "probe", Entrance: 0 } &&
                hint.Cli.Contains("--extension .bin") && !hint.Cli.Contains("--source"), "Wrong source or ordinary restriction.");
            var blind = Hints(true).Single();
            var args = JsonSerializer.SerializeToElement(blind.Mcp).GetProperty("arguments");
            Require(blind.Cli.Contains("--source official") && args.GetProperty("source").GetString()=="official" &&
                args.GetProperty("extension").GetString()==".bin", "Transport mismatch or blind leak.");
            game.PackageCoverage.Add(new() { Source = "error.dat", Format = "data" });
            Require(Hints(false).Single(h=>h.Source=="error.dat").Reason=="issue-feedback", "Lost official failure route.");
            scan.AccessFailures = 1;
            Require(Hints(false).Single().Reason=="check-scan-scope", "Limited scope must win.");
            scan.AccessFailures = 0;
            scan.ProbeLimited = true;
            Require(Hints(true).Single().Reason=="check-scan-scope", "Probe budget must win.");
        });
        test("Flow2 two overlay candidates survive zero-output extraction with conditional ingest", () =>
        {
            var game = Make("multi","first.exe",262144);
            Make("multi","second.exe",131072);
            var data = Data(Task.Run(() => agent.ExtractAsync(game, Path.Combine(work, "zero"), enableSemantic: false)).GetAwaiter().GetResult());
            var items = data.GetProperty("toolHints").EnumerateArray().ToArray();
            Require(items.Count(h=>h.TryGetProperty("anchor",out var a)&&a.GetString()=="pe-overlay")==2, "Expected both EXEs.");
            var ingest = items.Single(h=>h.GetProperty("tool").GetString()=="ingest");
            Require(ingest.GetProperty("guide").GetString() == AgentGuideCatalog.IssueAndIntakeUri &&
                ingest.GetProperty("reason").GetString()=="only-if-staged" &&
                ingest.GetProperty("next").GetString()!.Contains("nativeBaselineProject") &&
                ingest.GetProperty("manifestExample").GetProperty("schemaVersion").GetInt32()==1 &&
                !data.GetProperty("completion").GetProperty("usableOutput").GetBoolean(), "Zero output must stay conditional.");
        });
        test("R3 project actions bind absolute asset files only inside their project", () =>
        {
            var a=new AssetRecord {Kind="image",RawPath=Path.Combine(work,"图.png")};
            var project=new ProjectSession {Root=work,Assets=[a]};
            var first=AgentToolGuidance.ForProject(false,[],[],reviewPixels:true,project:project).Single().Action;
            Require(first?.Argv is ["probe",_, "--mode","pixels"] && first.Argv[1]==a.RawPath,"Lost the absolute project PNG.");
            a.RawPath=Path.Combine(root,"outside.png");
            var second=AgentToolGuidance.ForProject(false,[],[],reviewPixels:true,project:project).Single().Action;
            Require(second is {State:"needs-input",Argv:null},"Project path escaped.");
        });
        test("Flow2 reopening an unmapped project suggests a reversible patch without inventing dialogue", () =>
        {
            string stage = Directory.CreateDirectory(Path.Combine(work,"staged")).FullName;
            string output = Path.Combine(work,"external");
            File.WriteAllText(Path.Combine(stage,"item.txt"),"fixture");
            agent.Ingest(stage,output);
            for (int i=0;i<2;i++)
            {
                var hints = Data(agent.Diagnose(output)).GetProperty("toolHints").EnumerateArray().ToArray();
                Require(hints.Any(h=>h.GetProperty("tool").GetString()=="patch" &&
                    h.GetProperty("next").GetString()!.Contains("snapshotId")) &&
                    !hints.Any(h=>h.GetProperty("tool").GetString() is "voice-align" or "ingest"), "Incorrect project stage.");
            }
            var script = AgentToolGuidance.ForProject(false, ["parse-unhandled-scripts"], []);
            Require(script.Single().Reason=="script-evidence", "Missing dialogue evidence should trigger source review.");
            var partial = AgentToolGuidance.ForProject(true, ["link-dialogue-voices"], [], missingDialogue: true, reviewPixels: true);
            Require(partial.Select(h => h.Reason).SequenceEqual(["unmapped-external-assets", "script-evidence", "image-evidence"]),
                "No dialogue or pixel reference should keep source verification first.");
            var voice = AgentToolGuidance.ForProject(false, ["link-dialogue-voices"], []).Single();
            Require(voice.Tool=="voice-align" && voice.Cli.Contains("--has-dialogue true") && voice.Next.Contains("--mode inspect"),
                "Require call-site inspection before matching voices.");
        });
        test("Flow2 generated searches select their advertised tools without a semantic model", () =>
        {
            var entries = OfficialTools.Cards.Select(card => new ToolLibrary.Entry(card, "official", 1, false, null)).ToList();
            var game = new GameCandidate { Root = work };
            var scan = new ScanResult();
            var hints = AgentToolGuidance.ForScan(new ScanResult { Truncated = true }, [game], [])
                .Concat(AgentToolGuidance.ForScan(scan, [game], [], noOutput: true))
                .Concat(AgentToolGuidance.ForProject(true, ["parse-unhandled-scripts", "link-dialogue-voices"], []));
            game.PackageCoverage = [
                new() { Source = "failed.xp3", Format = "XP3" },
                new() { Source = "unknown.bin", Format = "待识别封包" }];
            foreach (var hint in hints.Concat(AgentToolGuidance.ForScan(scan, [game], AgentSourceRouting.FromScan(scan, [game]))))
            {
                Require(hint.Guide == AgentGuideCatalog.ForHint(hint.Reason, hint.Tool) &&
                    AgentMcpCatalog.Resources.Any(r => r.Uri == hint.Guide), "Generated hint guide is missing or unregistered.");
                var mcp = JsonSerializer.SerializeToElement(hint.Mcp, DataJson.LineOptions);
                var query = mcp.GetProperty("arguments").Deserialize<ToolQuery>(DataJson.LineOptions)!;
                var result = ToolSearch.Rank(query with { Semantic = false }, entries, CancellationToken.None);
                Require(result.Items.FirstOrDefault()?.Id == hint.Tool, $"Query {query.Query} failed to select {hint.Tool}.");
            }
        });
    }
}
