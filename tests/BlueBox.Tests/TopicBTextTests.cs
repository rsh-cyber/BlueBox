using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicBTextTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        ProjectSession Create(string name) => new()
        {
            Root = Directory.CreateDirectory(Path.Combine(root, "topic-b-text", name)).FullName,
            Document = new() { Title = "Text checks", Engine = "Synthetic native project" }
        };

        test("B desktop legacy extract refuses continuation policies before writing", () =>
        {
            string home = Create("legacy-flags").Root;
            string source = Directory.CreateDirectory(Path.Combine(home, "game")).FullName;
            TopicBPathsTests.WriteBsa(Path.Combine(source, "image.bsa"), "image.webp");
            foreach (string option in new[] { "--skip-existing", "--resume", "--retry-failed" })
            {
                string output = Path.Combine(home, "result-" + option);
                var run = Desktop(home, "--extract", source, "--output", output, "--no-compose", option);
                Require(run.Code == 1 && !Directory.Exists(output) && run.Error.Contains("bluebox-cli.exe") &&
                    run.Error.Contains(option), "Legacy extraction silently accepted " + option);
            }
        });

        test("B desktop scan and empty extraction preserve originals and existing reports", () =>
        {
            string home = Create("legacy-reports").Root;
            string source = Directory.CreateDirectory(Path.Combine(home, "empty")).FullName;
            string output = Path.Combine(home, "project");
            string existing = Path.Combine(home, "existing.json");
            string original = Path.Combine(source, "preferences.ini");
            File.WriteAllText(existing, "existing");
            Require(Desktop(home, "--extract", source, "--output", output, "--report", existing).Code == 1 &&
                File.ReadAllText(existing) == "existing", "Empty extraction replaced an existing report.");
            Require(Desktop(home, "--scan", source, "--report", existing).Code == 1 &&
                File.ReadAllText(existing) == "existing", "Scan replaced an existing report.");
            Require(Desktop(home, "--extract", source, "--output", output, "--report", original).Code == 1 &&
                !File.Exists(original), "Empty extraction wrote a report into the source directory.");
            Require(Desktop(home, "--scan", source, "--report", original).Code == 1 &&
                !File.Exists(original), "Scan wrote a report into the source directory.");
            string missing = Path.Combine(home, "missing.json");
            Require(Desktop(home, "--extract", source, "--output", output, "--report", missing).Code == 1 &&
                DataJson.Load<JsonElement>(missing).GetProperty("data").GetProperty("reasonCode").GetString() == "empty-source" &&
                !Directory.Exists(output), "A safe no-entry report was blocked or an empty project was created.");
            File.WriteAllText(original, "user");
            Require(Desktop(home, "--scan", source, "--report", original).Code == 1 &&
                File.ReadAllText(original) == "user", "Scan replaced an original file.");
            string fresh = Path.Combine(home, "scan.json");
            Require(Desktop(home, "--scan", source, "--report", fresh).Code == 0 &&
                DataJson.Load<JsonElement>(fresh).GetProperty("filesVisited").GetInt32() > 0,
                "Scan rejected a fresh report outside the source.");
        });

        test("B text choices alone do not confirm a story body", () =>
        {
            var p = Create("choices");
            for (int i = 1; i <= 9; i++) p.Lines.Add(new() { Kind = "choice", Original = $"选项 {i}", Speaker = "选择" });
            var d = AgentProjectDiagnostics.Analyze(p, null, null, default).Dialogue;
            Require(Json(AgentSourceRouting.Completion(true, true, d)).GetProperty("script").GetString() == "not-verified",
                "Nine named choices incorrectly passed as observed story messages.");
            Require(d.Lines == 9 && d.StoryLines == 9 && N(Json(d), "bodyLines") == 0 && N(Json(d), "choiceLines") == 9,
                "Choices changed legacy counts or entered the message total.");
        });

        test("B text partitions system, patch-only, narrator, unknown and unnamed messages", () =>
        {
            var p = Create("partition");
            p.Lines.AddRange([new() { Kind = "system-text", Original = "确定" }, new() { Kind = "choice", Original = "继续" },
                new() { Kind = "narration", Original = "旁白" }, new() { Kind = "script-text", Original = "无名" },
                new() { Kind = "unknown", Original = "?" }, new() { Original = "译文", PatchOnly = true }]);
            var d = AgentProjectDiagnostics.Analyze(p, null, null, default).Dialogue;
            var summary = Json(d);
            Require(N(summary, "bodyLines") == 2 && N(summary, "choiceLines") == 1 && N(summary, "otherTextLines") == 1 &&
                N(summary, "patchOnlyLines") == 1 && N(summary, "unclassifiedLines") == 1 && d.Lines == 6,
                "Unclassified, patch-only or interface text was counted as a story message.");
            Require(Json(AgentSourceRouting.Completion(true, true, d)).GetProperty("script").GetString() == "lines-observed",
                "Unnamed messages and narrator were omitted.");
        });

        test("B text 57544 messages, 9 choices and 24696 links are not playback evidence", () =>
        {
            var p = Create("large");
            for (int i = 0; i < 57553; i++)
                p.Lines.Add(new() { Kind = i < 57544 ? "script-text" : "choice", Original = "合成计数", VoicePaths = i < 24696 ? ["example.ogg"] : [] });
            var d = AgentProjectDiagnostics.Analyze(p, null, null, default).Dialogue;
            Require(N(Json(d), "bodyLines") == 57544 && N(Json(d), "choiceLines") == 9 && d.VoiceLinks == 24696 &&
                Json(AgentSourceRouting.Completion(true, true, d)).GetProperty("voicePlayback").GetString() == "not-verified",
                "Link counts were inflated into verified playback.");
        });

        test("TASK-092 diagnostics separate submitted compositions, project compositions, linked tracks and playback", () =>
        {
            var p = Create("composition-and-voice-evidence");
            byte[] image = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [1, 2, 3, 255] }, default);
            foreach (string path in new[] { "composed/scene.png", "rescue/composed/other.png", "layers/raw.png",
                         "composed/texture.png", "composed/ordinary.png" })
            {
                Add(p, path, "image", path.Contains("texture") ? "动画纹理" : "其他图像", image);
                p.Assets[^1].SourceBinding = new("evimage.xp3", new string('A', 64),
                    path.Contains("ordinary") ? "member" : "derived", null);
            }
            p.Lines.AddRange([
                new() { Original = "台詞", Speaker = "案内", VoicePaths = ["one/a.ogg", "two/b.ogg"] },
                new() { Original = "台詞", Speaker = "案内", VoicePaths = ["ONE\\A.ogg"] },
                new() { Original = "台詞", Speaker = "案内", VoicePaths = ["two/b.ogg"] }]);
            foreach (bool summary in new[] { false, true })
            {
                var diagnostic = Json(AgentProjectDiagnostics.Diagnose(p, 5, default, root, summary).Data);
                var c = diagnostic.GetProperty("completion");
                Require(N(c, "externalComposedImages") == 2 && N(c, "projectComposedImages") == 0 &&
                    c.GetProperty("composition").GetString() == "external-observed" &&
                    c.GetProperty("projectComposition").GetString() == "not-run" &&
                    c.GetProperty("compositionSummary").GetString() == "外部/宿主合成 2 张（项目内合成未运行）" &&
                    N(diagnostic.GetProperty("dialogue"), "voiceLinks") == 3 && N(c, "linkedVoiceTracks") == 2 &&
                    c.GetProperty("voiceSummary").GetString() == "已关联 2 轨（未实播验证）" &&
                    c.GetProperty("voicePlayback").GetString() == "not-verified" &&
                    c.GetProperty("completeCg").GetString() == "not-verified", c.GetRawText());
            }
            p.Document.CompositionOutputs.Add(new() { RecipeId = "local" });
            var both = Json(AgentProjectDiagnostics.Diagnose(p, 5, default, root, true).Data).GetProperty("completion");
            Require(N(both, "externalComposedImages") == 2 && N(both, "projectComposedImages") == 1 &&
                both.GetProperty("projectComposition").GetString() == "generated", both.GetRawText());
        });

        test("B text no-body reason reflects parser evidence", () =>
        {
            var p = Create("reason");
            p.Lines.Add(new() { Kind = "system-text", Original = "菜单" });
            string? Reason(TextParsingReport report) => Json(AgentProjectDiagnostics.Analyze(p, report, null, default).Dialogue)
                .GetProperty("dialogueUnavailableReason").GetString();
            Require(Reason(new() { ScriptFiles = 1, FailedScripts = 1 }) == "parse-failed" &&
                Reason(new() { ScriptFiles = 1, ParsedScripts = 1, State = "available" }) == "no-dialogue" &&
                Reason(new() { ScriptFiles = 1 }) == "incomplete-check" &&
                Reason(new() { State = "disabled" }) == "disabled", "Missing or conflicting zero-body cause.");
        });

        test("B voice distinguishes absent audio, excluded BGM and an unscanned script", () =>
        {
            var p = Create("no-track");
            Add(p, "scenario/main.ks", "script", "脚本", "对白"u8.ToArray());
            var first = AgentVoiceAlignment.Inspect(p, 5, default);
            Require(first.Warnings?.Count > 0 && HasReason(Json(first.Data), "no-audio"), "No audio yielded a silent success.");
            Add(p, "voice/opaque.ogg", "other", "其他", "opaque"u8.ToArray());
            Require(HasReason(Json(AgentVoiceAlignment.Inspect(p, 5, default).Data), "no-audio") &&
                !AgentVoiceAlignment.HasVoiceCandidates(p), "An opaque file name became voice evidence.");
            Add(p, "bgm/title.wav", "audio", "音乐", Task030PatchTests.Wave());
            var second = Json(AgentVoiceAlignment.Inspect(p, 5, default).Data);
            Require(HasReason(second, "no-eligible-voice") && N(second, "scannedScripts") == 0 &&
                second.GetProperty("voiceDiagnostics").GetProperty("scanState").GetString() == "not-scanned",
                "BGM became voice evidence, or no search was reported as a completed search.");
        });

        test("B voice detects dynamic playse separately from static, conditional and effect calls", () =>
        {
            var p = Create("dynamic");
            Add(p, "scenario/main.ks", "script", "脚本", Encoding.UTF8.GetBytes(
                "[playse storage=\"&sf.tit_voice[f.vnum]\"]\n第一句\n[playse storage=\"voice/a01\"]\n第二句\n" +
                "[playse storage=\"se/bell\"]\n[playse cond=\"x\" storage=\"&sf.v[y]\"]\n;[playse storage=\"&skip\"]"));
            Add(p, "voice/a01.wav", "audio", "角色语音", Task030PatchTests.Wave());
            var report = Json(AgentVoiceAlignment.Inspect(p, 5, default).Data);
            var evidence = report.GetProperty("voiceDiagnostics");
            Require(N(evidence, "dynamicAudioCalls") == 1 && N(evidence, "conditionalAudioCalls") == 1 &&
                N(evidence, "effectCalls") == 1 && N(evidence, "staticVoiceCalls") == 1 &&
                evidence.GetProperty("callSamples")[0].GetProperty("scriptLine").GetInt32() == 1 &&
                HasReason(report, "dynamic-audio-call"), "A dynamic expression was dropped or guessed as a proven voice.");
        });

        test("B voice native KAG parsing keeps dynamic call locations before voice filtering", () =>
        {
            var p = Create("native-kag");
            p.Document.Engine = "Kirikiri / XP3";
            Add(p, "scenario/main.ks", "script", "脚本", Encoding.UTF8.GetBytes(
                "*scene\n[playse storage=\"&sf.tit_voice[f.vnum]\"]\nこれは台詞です。[p]\n" +
                "[macro name=x]\n[playse storage=\"%name\"]\n[endmacro]\n[playse storage=\"se/bell\"]\n" +
                "[if exp=x]\n[playse storage=\"voice/a01\"]\n[endif]\n[playse storage=\"voice/a01\"]"));
            var report = ProjectTextService.Run(p, enableSemantic: false);
            var evidence = Json(report.Scripts.Single()).GetProperty("audioCalls");
            var inspect = Json(AgentVoiceAlignment.Inspect(p, 5, default).Data).GetProperty("voiceDiagnostics");
            Require(evidence.GetProperty("examples")[0].GetProperty("line").GetInt32() == 2 &&
                N(evidence.GetProperty("byKind"), "dynamic") == 1 && N(inspect, "dynamicAudioCalls") == 1 &&
                N(evidence.GetProperty("byKind"), "conditional") == 1 && N(evidence.GetProperty("byKind"), "static-voice") == 1 &&
                N(evidence.GetProperty("byKind"), "effect") == 1 && p.Lines.All(l => l.VoicePaths.Count == 0),
                "Native parsing lost dynamic audio evidence, executed a macro, or guessed a binding.");
        });

        test("B text package name, missing entries and compiled candidates retain different evidence", () =>
        {
            var p = Create("package");
            var package = new PackageCoverage { Format = "XP3", Source = "patch.xp3", DirectoryReadable = true,
                DirectoryEntries = 1, Attempted = true, Exported = 1 };
            p.Document.PackageCoverage.Add(package);
            string? Reason() => Json(AgentProjectDiagnostics.Analyze(p, new(), null, default).Dialogue)
                .GetProperty("dialogueUnavailableReason").GetString();
            Require(Reason() == "no-candidates", "Patch archive presence was taken as scenario evidence.");
            package.Exported = 0;
            package.UnexportedSample = new(["main.ks"], new Dictionary<string, int> { [".ks"] = 1 });
            Require(Reason() == "candidate-not-exported", "Unexported scenario disappeared from the zero-result cause.");
            package.Exported = 1;
            package.UnexportedSample = null;
            Add(p, "main.lsb", "script", "脚本", [0, 1, 2]);
            Require(Reason() == "compiled-pending", "Compiled candidate was presented as a confirmed empty script.");
        });

        test("B voice unreadable, over-budget and truncated samples are distinct", () =>
        {
            var p = Create("bounds");
            Add(p, "voice/a01.wav", "audio", "角色语音", Task030PatchTests.Wave());
            Add(p, "over.ks", "script", "脚本", new byte[4 * 1024 * 1024 + 1]);
            Add(p, "changed.ks", "script", "脚本", "abc"u8.ToArray());
            File.WriteAllText(p.Assets[^1].RawPath, "def");
            Add(p, "ok.ks", "script", "脚本", "a01\na01"u8.ToArray());
            var data = Json(AgentVoiceAlignment.Inspect(p, 1, default).Data);
            var info = data.GetProperty("voiceDiagnostics");
            var skipped = info.GetProperty("skippedByReason");
            Require(N(info, "readScripts") == 1 && N(info, "skippedScripts") == 2 &&
                N(skipped, "file-limit") == 1 && N(skipped, "hash-mismatch") == 1 &&
                N(data, "totalScriptHits") == 2 && data.GetProperty("scriptVoiceHits").GetArrayLength() == 1 &&
                info.GetProperty("scanState").GetString() == "partial",
                "Unreadable scripts, read limits, and sample truncation were conflated.");
        });

        test("B voice diagnostic carries ambiguity, missing links and already linked evidence", () =>
        {
            var p = Create("references");
            p.Lines.AddRange([new() { Original = "甲", VoiceStatus = "ambiguous-reference" },
                new() { Original = "乙", VoiceStatus = "missing-reference" },
                new() { Original = "丙", VoiceStatus = "dynamic-reference" }]);
            var data = Json(AgentVoiceAlignment.Inspect(p, 1, default).Data);
            Require(HasReason(data, "ambiguous-reference") && HasReason(data, "missing-reference") &&
                HasReason(data, "dynamic-audio-call"), "One reference failure hid other independent causes.");
            p.Lines.Clear();
            p.Lines.Add(new() { Original = "已有关联", VoicePaths = ["a01.wav"] });
            Require(HasReason(Json(AgentVoiceAlignment.Inspect(p, 1, default).Data), "already-linked"),
                "Existing bindings appeared as unexamined missing voices.");
        });

        test("B voice MCP and CLI report the same dynamic evidence without tracks or mutation", () =>
        {
            var p = Create("mcp");
            Add(p, "scenario/main.ks", "script", "脚本",
                "@playse storage=\"&sf.tit_voice[f.vnum]\"\n[iscript]\n[playse storage=\"&ignore\"]\n[endscript]"u8.ToArray());
            p.Document.AssetCount = p.Assets.Count;
            CoExtractionProject.Save(p, default);
            var before = Capture(p);
            var inspect = Invoke("voice-align", p.Root, "--mode", "inspect", "--quiet");
            Expect(inspect, 0, "voice-align");
            using var client = new Task031McpClient(Path.Combine(root, "b-voice-client"), quiet: true);
            client.Initialize();
            var mcp = client.Call("bluebox_voice_align", new { project = p.Root, mode = "inspect" }).GetProperty("data");
            Require(JsonElement.DeepEquals(mcp, inspect.Data) && HasReason(mcp, "dynamic-audio-call") &&
                HasReason(mcp, "no-audio") && N(mcp.GetProperty("voiceDiagnostics"), "dynamicAudioCalls") == 1 &&
                before.SequenceEqual(Capture(p)), "Missing tracks hid dynamic calls, exposed code blocks, or changed project contents.");
            DataJson.Save(Path.Combine(root, "topic-b-text", "mcp-result.json"), mcp);
            DataJson.Save(Path.Combine(root, "topic-b-text", "cli-result.json"), inspect.Json);
        });

        test("B text CLI summary, detailed and media-only diagnoses preserve the same body counts", () =>
        {
            var p = Create("media");
            p.Lines.Add(new() { Id = "option", Kind = "choice", Original = "选择" });
            p.Document.DialogueCount = p.Lines.Count;
            CoExtractionProject.Save(p, default);
            foreach (string[] args in new[] { Array.Empty<string>(), new[] { "--summary" }, new[] { "--media-only" } })
            {
                var result = Invoke(["diagnose", p.Root, "--quiet", .. args]);
                var data = result.Data;
                bool mediaOnly = args.Contains("--media-only");
                Require(N(data.GetProperty("dialogue"), "bodyLines") == 0 && N(data.GetProperty("dialogue"), "choiceLines") == 1 &&
                    data.GetProperty("completion").GetProperty("script").GetString() == "not-verified" &&
                    data.GetProperty("recommendedActions").EnumerateArray().Any(a => a.GetProperty("id").GetString() == "review-missing-body") != mediaOnly,
                    "A choice completed the script or media-only work was forced into a story review.");
            }
        });

        test("B text WPF message count excludes choices and exposes alignment help", () =>
        {
            var p = Create("desktop");
            p.Lines.Add(new() { Kind = "choice", Original = "选择" });
            var window = new BlueBox.Desktop.MainWindow(true, Path.Combine(root, "b-ui", "settings.json"))
                { ShowActivated = false, ShowInTaskbar = false };
            try
            {
                window.DisplaySession(p);
                var stat = (System.Windows.Controls.TextBlock)window.FindName("TextStat");
                Require(stat.Text.StartsWith("0  /  0", StringComparison.Ordinal) && stat.Text.Contains("1 选项") &&
                    stat.ToolTip is string help && help.Contains("--mode inspect") && help.Contains("--rule") && help.Contains("--apply"),
                    "WPF treated a choice as a message or missed voice guidance.");
                DataJson.Save(Path.Combine(root, "topic-b-text", "ui-result.json"), new { stat.Text, stat.ToolTip });
            }
            finally { window.Close(); }
        });

        test("B voice capabilities examples run as read-only previews, apply and roll back", () =>
        {
            var capability = Invoke("capabilities", "--summary", "--quiet").Data.GetProperty("voiceAlignment");
            var examples = capability.GetProperty("examples");
            foreach (var strategy in new[] { "mappings", "script-regex" })
            {
                var p = Create(strategy);
                Add(p, "scenario/main.ks", "script", "脚本", "snd(\"a01\")\n正文"u8.ToArray());
                Add(p, "voice/a01.wav", "audio", "角色语音", Task030PatchTests.Wave());
                p.Lines.Add(new() { Id = "line-1", SourceScript = "scenario/main.ks", SourceLine = 2, Original = "正文" });
                p.Document.AssetCount = p.Assets.Count;
                p.Document.DialogueCount = p.Lines.Count;
                CoExtractionProject.Save(p, default);
                string path = Path.Combine(root, strategy + ".json");
                File.WriteAllText(path, examples.GetProperty(strategy).GetRawText());
                string[] indexes = [p.ProjectFile, Path.Combine(p.Root, "assets.jsonl"), Path.Combine(p.Root, CoExtractionProject.DialogueRelative)];
                var before = indexes.Select(SafeFiles.HashFile).ToArray();
                string[] args = ["voice-align", p.Root, "--mode", "match", "--rule", path, "--quiet"];
                var initial = Capture(p);
                string bad = Path.Combine(root, "invalid-" + strategy + ".json");
                DataJson.Save(bad, new { strategy, unknownKey = 1 });
                Expect(Invoke("voice-align", p.Root, "--mode", "match", "--rule", bad, "--apply", "--quiet"), 1, "voice-align");
                DataJson.Save(bad, new { strategy = "script-regex", pattern = @"no-match-(?<id>[0-9]+)" });
                var none = Invoke("voice-align", p.Root, "--mode", "match", "--rule", bad, "--apply", "--quiet");
                Expect(none, 2, "voice-align");
                Require(none.Data.GetProperty("summary").GetProperty("noBindingReason").GetString() == "rule-no-hit" &&
                    !none.Data.GetProperty("applied").GetBoolean() && initial.SequenceEqual(Capture(p)),
                    "An unmatched or invalid rule changed the project, or omitted its reason.");
                Expect(Invoke(args), 0, "voice-align");
                Require(before.SequenceEqual(indexes.Select(SafeFiles.HashFile)), "Preview changed project files.");
                var apply = Invoke([.. args, "--apply"]);
                Expect(apply, 0, "voice-align");
                Require(apply.Data.GetProperty("updatedDialogue").GetInt32() == 1, "The documented example did not bind the line.");
                Expect(Invoke("rollback", p.Root, "--snapshot", apply.Data.GetProperty("snapshotId").GetString()!, "--quiet"), 0, "rollback");
                var after = indexes.Select(SafeFiles.HashFile).ToArray();
                Require(before.SequenceEqual(after), "Rollback changed original indexes.");
                DataJson.Save(Path.Combine(root, "topic-b-text", strategy + "-rollback.json"), new { strategy, before, after, apply.Data });
            }
        });
    }

    private static (int Code, string Error) Desktop(string home, params string[] arguments)
    {
        string runtime = Directory.CreateDirectory(Path.Combine(home, "runtime")).FullName;
        foreach (string name in new[] { "BlueBox.exe", "BlueBox.dll", "BlueBox.deps.json", "BlueBox.runtimeconfig.json", "BlueBox.Core.dll" })
            if (!File.Exists(Path.Combine(runtime, name))) File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(runtime, name));
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(runtime, "BlueBox.exe"))
        {
            WorkingDirectory = runtime, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        using var app = System.Diagnostics.Process.Start(start) ?? throw new IOException("Desktop test could not start.");
        var error = app.StandardError.ReadToEndAsync();
        if (!app.WaitForExit(30000)) { app.Kill(true); throw new TimeoutException("Desktop command timed out."); }
        return (app.ExitCode, error.GetAwaiter().GetResult());
    }

    private static void Add(ProjectSession p, string id, string kind, string category, byte[] data)
    {
        string path = Path.GetFullPath(Path.Combine(p.Root, "资源", id));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        p.Assets.Add(new() { Id = id, Name = id, RawPath = path, Kind = kind, Category = category,
            StoredSize = data.Length, DecodedSize = data.Length, Sha256 = SafeFiles.HashFile(path) });
    }

    private static string[] Capture(ProjectSession p) => Directory.EnumerateFiles(p.Root, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(path => Path.GetRelativePath(p.Root, path) + "=" + SafeFiles.HashFile(path)).ToArray();
    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value, DataJson.LineOptions);
    private static int N(JsonElement obj, string name) => obj.GetProperty(name).GetInt32();
    private static bool HasReason(JsonElement report, string reason) => report.GetProperty("voiceDiagnostics")
        .GetProperty("reasons").EnumerateArray().Any(item => item.GetString() == reason);
}
