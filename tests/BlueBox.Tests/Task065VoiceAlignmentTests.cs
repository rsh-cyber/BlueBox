using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class Task065VoiceAlignmentTests
{
    private const string Command = "voice-align";
    private const string Tool = "bluebox_voice_align";
    private const string MainScript = "scenario/main.ks";
    private const string JapaneseScript = "scenario/second.ks";
    private const string FirstTrack = "voice/ch01_0001.wav";
    private const string SecondTrack = "voice/ch01_0002.wav";
    private const string OldTrack = "voice/old_track.wav";
    private const string Pattern = "snd\\(\"(?<id>[^\"]+)\"\\)";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task065");

        test("TASK-065 inspect correlates UTF-8 and Shift-JIS calls with nearby dialogue without writing", () =>
        {
            string home = Path.Combine(work, "inspection");
            var project = Fixture(home, referenceIssue: true);
            var before = Capture(home);
            var result = Invoke(Command, project.Root, "--mode", "inspect", "--quiet");
            Expect(result, 0, Command);
            var data = result.Data;
            var audio = data.GetProperty("audioSummary");
            Require(audio.GetProperty("totalAudioAssets").GetInt32() == 7 &&
                audio.GetProperty("categories").GetProperty("音乐").GetInt32() == 1 &&
                audio.GetProperty("categories").GetProperty("音效").GetInt32() == 1, "Audio categories lost explicit BGM, SE or voice assets.");
            var cluster = audio.GetProperty("clusters").EnumerateArray().First();
            Require(cluster.GetProperty("prefix").GetString() == "voice/" &&
                cluster.GetProperty("extension").GetString() == ".wav" && cluster.GetProperty("count").GetInt32() == 3 &&
                cluster.GetProperty("sampleAssetIds").EnumerateArray().Any(id => id.GetString() == FirstTrack), "Audio directory clustering is incorrect.");
            var hits = data.GetProperty("scriptVoiceHits").EnumerateArray().ToArray();
            Require(Int(data, "scannedScripts") == 2 && Int(data, "totalScriptHits") == 3 && hits.Length == 3 &&
                !data.GetProperty("truncated").GetBoolean(), "Script hits included noise, a partial stem, or a false duplicate.");
            var first = hits.Single(row => row.GetProperty("matchedStem").GetString()!.Equals("ch01_0001", StringComparison.OrdinalIgnoreCase));
            Require(first.GetProperty("scriptPath").GetString() == MainScript && Int(first, "scriptLine") == 1 &&
                first.GetProperty("matchedAssetIds")[0].GetString() == FirstTrack &&
                first.GetProperty("nearbyDialogue")[0].GetProperty("lineId").GetString() == "first" &&
                !first.GetProperty("nearbyDialogue")[0].GetProperty("hasVoice").GetBoolean(), "The voice hit did not point to the immediately following dialogue.");
            Require(hits.Any(row => row.GetProperty("scriptPath").GetString() == JapaneseScript &&
                row.GetProperty("scriptText").GetString()!.StartsWith("台詞設定", StringComparison.Ordinal) &&
                row.GetProperty("nearbyDialogue")[0].GetProperty("original").GetString() == "歌の台詞"), "Shift-JIS context did not survive decoding.");
            Require(hits.Single(row => row.GetProperty("matchedStem").GetString() == "shared")
                .GetProperty("matchedAssetIds").GetArrayLength() == 2, "The two same-stem tracks were collapsed.");
            var dialogue = data.GetProperty("dialogueSummary");
            Require(Int(dialogue, "storyLines") == 7 && Int(dialogue, "voiceLinks") == 0 && Int(dialogue, "unvoicedStoryLines") == 7 &&
                Int(dialogue, "missingOrAmbiguousReferences") == 1 &&
                data.GetProperty("referenceIssueSamples")[0].GetProperty("lineId").GetString() == "missing" &&
                data.GetProperty("unvoicedSamples")[0].GetProperty("lineId").GetString() == "first", "Dialogue gaps were not reported.");
            Require(before.SequenceEqual(Capture(home)), "Inspect modified the project or working directory.");
        });

        test("TASK-065 inspect reports total hits independently of the returned sample cap", () =>
        {
            string home = Path.Combine(work, "inspect-cap");
            var project = Fixture(home);
            var result = Invoke(Command, project.Root, "--mode", "inspect", "--sample-limit", "1", "--quiet");
            Expect(result, 0, Command);
            Require(result.Data.GetProperty("scriptVoiceHits").GetArrayLength() == 1 &&
                Int(result.Data, "totalScriptHits") == 3 && result.Data.GetProperty("truncated").GetBoolean() &&
                result.Data.GetProperty("unvoicedSamples").GetArrayLength() == 1, "The response hid unreturned hits or exceeded its sample cap.");
        });

        test("TASK-065 inspect skips scripts above the single-file budget and bounds cumulative reads", () =>
        {
            string home = Path.Combine(work, "inspect-budget");
            var project = Native(home);
            Add(project, FirstTrack, "audio", "角色语音", Task030PatchTests.Wave());
            byte[] atLimit = new byte[4 * 1024 * 1024];
            Array.Fill(atLimit, (byte)' ');
            "snd(\"ch01_0001\")\n"u8.CopyTo(atLimit);
            Add(project, "scenario/00-over.ks", "script", "脚本", [.. atLimit, (byte)' ']);
            for (int i = 1; i <= 9; i++)
                Add(project, $"scenario/{i:D2}.ks", "script", "脚本", atLimit);
            Save(project);
            var result = Invoke(Command, project.Root, "--mode", "inspect", "--quiet");
            Expect(result, 0, Command);
            Require(Int(result.Data, "scannedScripts") == 8 && Int(result.Data, "totalScriptHits") == 8 &&
                result.Data.GetProperty("truncated").GetBoolean() &&
                result.Data.GetProperty("scriptVoiceHits").EnumerateArray().All(hit =>
                    hit.GetProperty("scriptPath").GetString() is not ("scenario/00-over.ks" or "scenario/09.ks")),
                "Script inspection exceeded the per-file limit or cumulative read budget.");
        });

        test("TASK-065 alignment preview verifies existing audio without replaying native script evidence outside its budget", () =>
        {
            string home = Path.Combine(work, "native-proof-budget");
            var project = Fixture(home);
            var audio = project.Assets.Single(asset => asset.Id == FirstTrack);
            var row = project.Lines[0];
            row.VoicePaths = [audio.RawPath];
            row.VoiceCall = new(MainScript, "native-sample", audio.Name, ByteOffset: 0, Field: StaticScenarioContext.VoiceField);
            project.Document.ScriptMessageSources = new() { [MainScript] = ["scenario/auxiliary.ks"] };
            Save(project);
            var preview = Invoke(Command, project.Root, "--mode", "inspect", "--quiet");
            Expect(preview, 0, Command);
            var context = preview.Data.GetProperty("scriptVoiceHits").EnumerateArray().Single(hit =>
                hit.GetProperty("scriptPath").GetString() == MainScript && Int(hit, "scriptLine") == 1)
                .GetProperty("nearbyDialogue")[0];
            Require(context.GetProperty("speaker").GetString() == "甲" && context.GetProperty("hasVoice").GetBoolean(),
                "Alignment preview replayed the unbounded native script evidence instead of the saved index.");

            byte[] corrupted = File.ReadAllBytes(audio.RawPath);
            corrupted[^1] ^= 1;
            File.WriteAllBytes(audio.RawPath, corrupted);
            preview = Invoke(Command, project.Root, "--mode", "inspect", "--quiet");
            Expect(preview, 0, Command);
            Require(Int(preview.Data.GetProperty("dialogueSummary"), "voiceLinks") == 0,
                "Bypassing native script replay also bypassed existing audio fingerprint verification.");
        });

        test("TASK-065 regex preview protects previous dialogue, existing links and ambiguous audio", () =>
        {
            string home = Path.Combine(work, "script-preview");
            var project = Fixture(home, prelinked: true);
            string rule = Rule(home, new { strategy = "script-regex", pattern = Pattern, assetPrefix = "voice/" });
            var before = Capture(home);
            var data = Match(project, rule, 2);
            var summary = data.GetProperty("summary");
            Require(data.GetProperty("dryRun").GetBoolean() && Int(summary, "totalStoryLines") == 7 &&
                Int(summary, "existingVoiceLinks") == 1 && Int(summary, "matchedLines") == 2 && Int(summary, "newlyLinkedLines") == 2 &&
                Int(summary, "skippedExisting") == 1 && Int(summary, "ambiguousCount") == 1 && Int(summary, "missingAssetCount") == 2 &&
                Int(summary, "projectedVoiceLinks") == 3, "Regex matching fell back to ambiguous or previous dialogue evidence.");
            var samples = data.GetProperty("samples").EnumerateArray().ToArray();
            Require(samples.Select(row => row.GetProperty("lineId").GetString()).ToHashSet().SetEquals(["first", "japanese"]) &&
                samples.All(row => Int(row, "scriptMatchLine") == 1) &&
                samples.Single(row => row.GetProperty("lineId").GetString() == "first").GetProperty("voiceAssetId").GetString() == FirstTrack,
                "The regex preview excluded a correct match or linked a silent line.");
            var ambiguity = data.GetProperty("issues").EnumerateArray().Single(row => row.GetProperty("lineId").GetString() == "ambiguous");
            Require(ambiguity.GetProperty("reason").GetString() == "ambiguous" && ambiguity.GetProperty("candidates").GetArrayLength() == 2,
                "The ambiguity did not surface both competing voice asset IDs.");
            Require(before.SequenceEqual(Capture(home)), "Regex preview changed the project tree or rule file.");
        });

        test("TASK-065 script-regex template supports exact and extensionless paths", () =>
        {
            string home = Path.Combine(work, "template");
            var project = Native(home);
            string script = Add(project, MainScript, "script", "脚本", "snd(\"VOICE_010\")\nfirst\nsnd(\"shared\")\nsecond\n"u8.ToArray()).Id;
            Add(project, "chan/VOICE_010.wav", "audio", "角色语音", Task030PatchTests.Wave());
            Add(project, "chan/VOICE_010.wav.ogg", "audio", "角色语音", Task030PatchTests.Wave());
            Add(project, "chan/shared.wav", "audio", "角色语音", Task030PatchTests.Wave());
            Add(project, "backup/shared.wav", "audio", "角色语音", Task030PatchTests.Wave());
            project.Lines.Add(Line("l1", script, 2, "first"));
            project.Lines.Add(Line("l2", script, 4, "second"));
            Save(project);
            foreach (string template in new[] { "chan/{id}", "chan/{id}.wav" })
            {
                var result = Match(project, Rule(home, new { strategy = "script-regex", pattern = "snd\\(\"([^\"]+)\"\\)", assetTemplate = template }), 0);
                Require(Int(result.GetProperty("summary"), "newlyLinkedLines") == 2 &&
                    result.GetProperty("samples")[1].GetProperty("voiceAssetId").GetString() == "chan/shared.wav",
                    "An exact template did not disambiguate a same-stem track in another directory.");
            }
        });

        test("TASK-065 a dotted extensionless voice token preserves ambiguity", () =>
        {
            string home = Path.Combine(work, "dotted-stem");
            var project = Native(home);
            Add(project, MainScript, "script", "脚本", "snd(\"call.010\")\nfirst\n"u8.ToArray());
            Add(project, "voice/call.010", "audio", "角色语音", Task030PatchTests.Wave());
            Add(project, "voice/call.010.wav", "audio", "角色语音", Task030PatchTests.Wave());
            project.Lines.Add(Line("first", MainScript, 2, "first"));
            Save(project);
            var data = Match(project, Rule(home, new { strategy = "script-regex", pattern = Pattern, assetTemplate = "voice/{id}" }), 2);
            Require(Int(data.GetProperty("summary"), "newlyLinkedLines") == 0 &&
                Int(data.GetProperty("summary"), "ambiguousCount") == 1, "An arbitrary dotted suffix was mistaken for a verified audio extension.");
        });

        test("TASK-065 a nearer capture with missing media does not fall back to an earlier voice call", () =>
        {
            string home = Path.Combine(work, "closest");
            var project = Native(home);
            Add(project, MainScript, "script", "脚本", "snd(\"ch01_0001\")\nsnd(\"missing_here\")\nfirst\n"u8.ToArray());
            Add(project, FirstTrack, "audio", "角色语音", Task030PatchTests.Wave());
            project.Lines.Add(Line("first", MainScript, 3, "first"));
            Save(project);
            var data = Match(project, Rule(home, new { strategy = "script-regex", pattern = Pattern }), 2);
            Require(Int(data.GetProperty("summary"), "missingAssetCount") == 1 &&
                Int(data.GetProperty("summary"), "newlyLinkedLines") == 0 &&
                data.GetProperty("issues")[0].GetProperty("matchedToken").GetString() == "missing_here",
                "A missing nearest call should never select a different earlier call.");
        });

        test("TASK-065 the previous dialogue boundary and zero-line window follow the supplied rule", () =>
        {
            string home = Path.Combine(work, "windows");
            var project = Native(home);
            Add(project, MainScript, "script", "脚本", "snd(\"ch01_0001\")\nfirst\nsnd(\"ch01_0002\") second\nthird\n"u8.ToArray());
            Add(project, FirstTrack, "audio", "角色语音", Task030PatchTests.Wave());
            Add(project, SecondTrack, "audio", "角色语音", Task030PatchTests.Wave());
            project.Lines.AddRange([Line("first", MainScript, 2, "first"), Line("second", MainScript, 3, "second"),
                Line("third", MainScript, 4, "third")]);
            Save(project);
            var exact = Match(project, Rule(home, new { strategy = "script-regex", pattern = Pattern, windowLines = 0 }), 0);
            Require(Int(exact.GetProperty("summary"), "newlyLinkedLines") == 1 &&
                exact.GetProperty("samples")[0].GetProperty("lineId").GetString() == "second",
                "A zero-line window reached a neighboring instruction or skipped an inline call.");
            var carry = Match(project, Rule(home, new { strategy = "script-regex", pattern = Pattern,
                windowLines = 1, stopAtPreviousDialogue = false }), 0);
            Require(Int(carry.GetProperty("summary"), "newlyLinkedLines") == 3,
                "An explicit window without the preceding dialogue barrier was ignored.");
        });

        test("TASK-065 script-regex never converts multiple different calls on one line into a binding", () =>
        {
            string home = Path.Combine(work, "same-line");
            var project = Native(home);
            Add(project, MainScript, "script", "脚本", "snd(\"ch01_0001\") snd(\"ch01_0002\")\nfirst\n"u8.ToArray());
            Add(project, FirstTrack, "audio", "角色语音", Task030PatchTests.Wave());
            Add(project, SecondTrack, "audio", "角色语音", Task030PatchTests.Wave());
            project.Lines.Add(Line("first", MainScript, 2, "first"));
            Save(project);
            var data = Match(project, Rule(home, new { strategy = "script-regex", pattern = Pattern }), 2, "--apply");
            Require(!data.GetProperty("applied").GetBoolean() && Int(data.GetProperty("summary"), "ambiguousCount") == 1 &&
                Int(data.GetProperty("summary"), "newlyLinkedLines") == 0, "Multiple calls on one line were collapsed to one voice.");
        });

        test("TASK-065 script-regex leaves a shared dialogue coordinate ambiguous even with an existing voiced row", () =>
        {
            string home = Path.Combine(work, "same-coordinate");
            var project = Native(home);
            Add(project, MainScript, "script", "脚本", "snd(\"ch01_0001\")\nfirst\n"u8.ToArray());
            var asset = Add(project, FirstTrack, "audio", "角色语音", Task030PatchTests.Wave());
            project.Lines.AddRange([Line("already", MainScript, 2, "first"), Line("different-event", MainScript, 2, "first")]);
            project.Document.CoExtraction = new() { Origin = "fixture" };
            Require(CoExtractionProject.BindVoice(project, project.Lines[0], asset, default), "Could not prelink a valid fixture track.");
            Save(project);
            var data = Match(project, Rule(home, new { strategy = "script-regex", pattern = Pattern }), 2);
            Require(Int(data.GetProperty("summary"), "newlyLinkedLines") == 0 &&
                Int(data.GetProperty("summary"), "ambiguousCount") == 1, "An already voiced row concealed the other event at its coordinate.");
        });

        test("TASK-065 apply registers and reopens verified dialogue voices then rollback restores native indexes", () =>
        {
            string home = Path.Combine(work, "roundtrip");
            var project = Fixture(home);
            var diagnosis = Invoke("diagnose", project.Root, "--quiet");
            Expect(diagnosis, 2, "diagnose");
            Require(Actions(diagnosis.Data).Contains("link-dialogue-voices"), "A project with unlinked role voices did not surface the voice-align action.");
            string rule = Rule(home, new { strategy = "script-regex", pattern = Pattern, assetTemplate = "voice/{id}.wav",
                provenance = new { agent = "fixture", note = "Compared with script calls" } });
            string settings = Path.Combine(home, "isolated-settings", "settings.json");
            string[] indexes = [project.ProjectFile, Path.Combine(project.Root, "assets.jsonl"), Path.Combine(project.Root, CoExtractionProject.DialogueRelative)];
            string[] before = indexes.Select(SafeFiles.HashFile).ToArray();
            var data = Match(project, rule, 2, "--apply", "--register", "--settings-path", settings);
            string snapshot = data.GetProperty("snapshotId").GetString()!;
            Require(data.GetProperty("applied").GetBoolean() && !data.GetProperty("dryRun").GetBoolean() &&
                Int(data, "updatedDialogue") == 2 && data.GetProperty("registration").GetProperty("registered").GetBoolean() &&
                File.Exists(Path.Combine(project.Root, "诊断", "回滚快照", snapshot, "snapshot.json")),
                "The call did not use the normal snapshot and registration pipe.");
            var reopened = ProjectRepository.OpenForOutput(project.Root);
            var line = reopened.Lines.Single(row => row.Id == "first");
            Require(line.ExternalVoiceAssetId == FirstTrack && line.VoicePaths.Count == 1 &&
                line.VoiceEvidence?.Contains("ch01_0001", StringComparison.OrdinalIgnoreCase) == true &&
                line.ExternalVoiceSha256 == reopened.Assets.Single(asset => asset.Id == FirstTrack).Sha256 &&
                reopened.Document.CoExtraction?.Patches.Single().Provenance is { Agent: "fixture", Tool: Command },
                "Reopened line has lost the verified voice, script evidence or provenance.");
            using (var opened = ProjectRepository.OpenAudioForPreview(reopened, line, line.VoicePaths[0]))
                Require(opened.ReadByte() == 'R', "The linked track is no longer playable after reopening.");
            var after = Invoke("diagnose", project.Root, "--quiet");
            Require(Int(after.Data.GetProperty("dialogue"), "voiceLinks") == 2 && !Actions(after.Data).Contains("link-dialogue-voices") &&
                DataJson.Load<UserSettings>(settings).Recent.Single().Root == project.Root, "Diagnostics or isolated registration did not reflect the patch.");
            Expect(Invoke("rollback", project.Root, "--snapshot", snapshot, "--register", "--settings-path", settings, "--quiet"), 0, "rollback");
            Require(indexes.Select(SafeFiles.HashFile).SequenceEqual(before) &&
                ProjectRepository.Open(project.Root).Lines.All(row => row.VoicePaths.Count == 0), "Rollback did not restore the pre-alignment indexes.");
        });

        test("TASK-065 mappings accept a precise line ID or normalized script coordinate", () =>
        {
            string home = Path.Combine(work, "explicit");
            var project = Fixture(home);
            string rule = Rule(home, new
            {
                strategy = "mappings",
                entries = new object[] {
                    new { lineId = "first", voiceAssetId = FirstTrack, evidence = "independent call table row 12" },
                    new { sourceScript = "SCENARIO\\SECOND.KS", sourceLine = 2, voiceAssetId = SecondTrack },
                },
            });
            var before = Capture(home);
            var preview = Match(project, rule, 0);
            Require(Int(preview.GetProperty("summary"), "newlyLinkedLines") == 2 &&
                preview.GetProperty("samples").EnumerateArray().Select(row => row.GetProperty("lineId").GetString()).ToHashSet().SetEquals(["first", "japanese"]),
                "Explicit selectors did not resolve the intended two lines.");
            Require(before.SequenceEqual(Capture(home)), "Mapping preview wrote a project file.");
            var applied = Match(project, rule, 0, "--apply");
            var reopened = ProjectRepository.Open(project.Root);
            Require(Int(applied, "updatedDialogue") == 2 && reopened.Lines.Single(row => row.Id == "first")
                .VoiceEvidence?.Contains("call table row 12", StringComparison.Ordinal) == true,
                "Explicit evidence was lost in the standard patch.");
        });

        test("TASK-065 concurrent applies of one rule create a single real snapshot", () =>
        {
            string home = Path.Combine(work, "concurrent");
            var project = Fixture(home);
            string rule = Rule(home, new { strategy = "mappings", entries = new[] { new { lineId = "first", voiceAssetId = FirstTrack } } });
            Task<Invocation> Apply() => Task.Run(() => Invoke(Command, project.Root, "--mode", "match", "--rule", rule, "--apply", "--quiet"));
            var first = Apply();
            var second = Apply();
            Task.WaitAll(first, second);
            var outcomes = new[] { first.Result, second.Result }.OrderBy(result => result.ExitCode).ToArray();
            Expect(outcomes[0], 0, Command);
            Expect(outcomes[1], 2, Command);
            var stored = ProjectRepository.Open(project.Root);
            Require(stored.Document.CoExtraction?.Patches.Count == 1 && Int(outcomes[0].Data, "updatedDialogue") == 1 &&
                Int(outcomes[1].Data, "updatedDialogue") == 0 && stored.Lines.Single(row => row.Id == "first").ExternalVoiceAssetId == FirstTrack,
                "Concurrent applies acted on the same stale project view.");
        });

        test("TASK-065 mappings reject duplicate coordinates and conflicting requests for one line", () =>
        {
            string home = Path.Combine(work, "conflicts");
            var project = Fixture(home);
            project.Lines.Add(Line("duplicate", JapaneseScript, 2, "歌の台詞"));
            Save(project);
            string rule = Rule(home, new
            {
                strategy = "mappings",
                entries = new object[] {
                    new { sourceScript = JapaneseScript, sourceLine = 2, voiceAssetId = FirstTrack },
                    new { lineId = "first", voiceAssetId = FirstTrack },
                    new { lineId = "first", voiceAssetId = SecondTrack },
                    new { lineId = "silent", sourceScript = MainScript, sourceLine = 2, voiceAssetId = FirstTrack }
                }
            });
            var result = Match(project, rule, 2);
            var summary = result.GetProperty("summary");
            Require(Int(summary, "ambiguousCount") >= 2 && Int(summary, "invalidTargetCount") >= 1 &&
                Int(summary, "newlyLinkedLines") == 0, "Mapping conflicts were resolved by order or silently ignored.");
        });

        test("TASK-065 overwrite can replace a verified link without inflating coverage or recreating the same patch", () =>
        {
            string home = Path.Combine(work, "overwrite");
            var project = Fixture(home, prelinked: true);
            string rule = Rule(home, new { strategy = "mappings", overwriteExisting = true, entries = new[] { new { lineId = "existing", voiceAssetId = FirstTrack } } });
            var before = Match(project, rule, 0).GetProperty("summary");
            Require(Int(before, "newlyLinkedLines") == 1 && Int(before, "existingVoiceLinks") == 1 && Int(before, "projectedVoiceLinks") == 1,
                "Replacement counted as an additional voiced line.");
            var applied = Match(project, rule, 0, "--apply");
            Require(Int(applied, "updatedDialogue") == 1 &&
                ProjectRepository.Open(project.Root).Lines.Single(row => row.Id == "existing").ExternalVoiceAssetId == FirstTrack,
                "Authorized replacement did not bind the new verified track.");
            var files = Capture(home);
            var again = Match(project, rule, 2, "--apply");
            Require(!again.GetProperty("applied").GetBoolean() && Int(again.GetProperty("summary"), "newlyLinkedLines") == 0 &&
                files.SequenceEqual(Capture(home)), "Repeating an identical applied link created a snapshot or changed the indexes.");
        });

        test("TASK-065 reopening a Bruns project preserves the explicitly aligned track and its evidence", () =>
        {
            string home = Path.Combine(work, "bruns-reopen");
            var project = Fixture(home);
            string report = Path.Combine(project.Root, "诊断", BrunsVoiceCandidates.ReportName);
            DataJson.Save(report, new[] { new VoiceCandidate("first", OldTrack, "preexisting Bruns candidate", 1, 1) });
            var initial = ProjectRepository.OpenForOutput(project.Root).Lines.Single(row => row.Id == "first");
            Require(initial.CandidateAssetId == OldTrack && initial.VoicePaths.Count == 0, "Bruns fixture did not use its original candidate.");
            string rule = Rule(home, new { strategy = "mappings", entries = new[] { new { lineId = "first", voiceAssetId = FirstTrack, evidence = "checked manually" } } });
            _ = Match(project, rule, 0, "--apply");
            var current = ProjectRepository.OpenForOutput(project.Root).Lines.Single(row => row.Id == "first");
            Require(current.ExternalVoiceAssetId == FirstTrack && current.VoiceName == FirstTrack &&
                current.CandidateAssetId == null && current.VoiceEvidence?.Contains("checked manually", StringComparison.Ordinal) == true,
                "A stale Bruns candidate overwrite masked the saved voice alignment evidence.");
        });

        test("TASK-065 same-length modified or malformed audio never gains a voice link or an empty snapshot", () =>
        {
            string home = Path.Combine(work, "tampered");
            var project = Fixture(home);
            var asset = project.Assets.Single(row => row.Id == FirstTrack);
            byte[] changed = File.ReadAllBytes(asset.RawPath);
            changed[^1] ^= 1;
            File.WriteAllBytes(asset.RawPath, changed);
            Add(project, "voice/forged.wav", "audio", "角色语音", "This is not a WAV file."u8.ToArray());
            Save(project);
            string rule = Rule(home, new { strategy = "mappings",
                entries = new[] { new { lineId = "first", voiceAssetId = FirstTrack }, new { lineId = "silent", voiceAssetId = "voice/forged.wav" } } });
            var before = Capture(home);
            string settings = Path.Combine(home, "unexpected", "settings.json");
            var data = Match(project, rule, 2, "--apply", "--register", "--settings-path", settings);
            Require(!data.GetProperty("applied").GetBoolean() && Int(data, "updatedDialogue") == 0 &&
                Int(data.GetProperty("summary"), "missingAssetCount") == 2 && before.SequenceEqual(Capture(home)),
                "Tampered or malformed audio caused a pending snapshot, settings write or dialogue change.");
        });

        test("TASK-065 changed script source cannot be used as a regex witness", () =>
        {
            string home = Path.Combine(work, "script-edited");
            var project = Fixture(home);
            var asset = project.Assets.Single(row => row.Id == MainScript);
            File.WriteAllText(asset.RawPath, File.ReadAllText(asset.RawPath).Replace("CH01_0001", "CH01_0002", StringComparison.Ordinal), Utf8);
            var data = Match(project, Rule(home, new { strategy = "script-regex", pattern = Pattern, assetPrefix = "voice/" }), 2);
            Require(data.GetProperty("samples").EnumerateArray().All(row => row.GetProperty("sourceScript").GetString() != MainScript) &&
                data.GetProperty("issues").EnumerateArray().Any(row => row.GetProperty("reason").GetString() == "unreadable-script"),
                "A script with changed bytes was used to link voice.");
        });

        test("TASK-065 a script index entry with traversal is not accepted as a voice witness", () =>
        {
            string home = Path.Combine(work, "script-path");
            var project = Fixture(home);
            var source = project.Assets.Single(row => row.Id == MainScript);
            string directory = Path.GetDirectoryName(source.RawPath)!;
            Directory.CreateDirectory(Path.Combine(directory, "sub"));
            source.RawPath = Path.Combine(directory, "sub", "..", Path.GetFileName(source.RawPath));
            Save(project);
            var inspect = Invoke(Command, project.Root, "--mode", "inspect", "--quiet");
            Expect(inspect, 0, Command);
            Require(Int(inspect.Data, "scannedScripts") == 1 &&
                inspect.Data.GetProperty("scriptVoiceHits").EnumerateArray().All(row => row.GetProperty("scriptPath").GetString() != MainScript),
                "A traversing script index path reached the static script reader.");
        });

        test("TASK-065 the patch rejects script evidence changed after matching and before snapshot creation", () =>
        {
            string home = Path.Combine(work, "script-changed-before-commit");
            var fixture = Fixture(home);
            var project = ProjectRepository.OpenForOutput(fixture.Root);
            var plan = AgentVoiceAlignment.Match(project, new("script-regex", Pattern: Pattern, AssetPrefix: "voice/"), 15, default);
            Require(plan.Bindings.Count == 2, "The fixture did not obtain two verified script bindings.");
            var script = project.Assets.Single(asset => asset.Id == MainScript);
            File.WriteAllText(script.RawPath, File.ReadAllText(script.RawPath).Replace("CH01_0001", "CH01_0002", StringComparison.Ordinal), Utf8);
            var before = Capture(home);
            try
            {
                _ = CoExtractionPatchService.Patch(project.Root, plan.Bindings, plan.Provenance, home, null, default);
                throw new IOException("A patch was produced from stale script proof.");
            }
            catch (InvalidDataException error)
            {
                Require(error.Message.Contains("脚本", StringComparison.Ordinal) && before.SequenceEqual(Capture(home)),
                    "Script witness revalidation happened after project or snapshot writes.");
            }
        });

        test("TASK-065 script-regex rejects stale external dialogue coordinates even when the new script is indexed", () =>
        {
            string home = Path.Combine(work, "stale-dialogue");
            var project = Native(home);
            var script = Add(project, MainScript, "script", "脚本", "snd(\"ch01_0001\")\nfirst\n"u8.ToArray());
            Add(project, FirstTrack, "audio", "角色语音", Task030PatchTests.Wave());
            Add(project, SecondTrack, "audio", "角色语音", Task030PatchTests.Wave());
            var line = Line("first", MainScript, 2, "first");
            line.ExternalSource = new(script.Id, script.Sha256, "Imported from a verified script");
            project.Lines.Add(line);
            string rule = Rule(home, new { strategy = "script-regex", pattern = Pattern });
            Save(project);
            Require(Int(Match(project, rule, 0).GetProperty("summary"), "newlyLinkedLines") == 1,
                "The original verified external dialogue could not be matched.");

            File.WriteAllText(script.RawPath, "snd(\"ch01_0002\")\nfirst\n", Utf8);
            script.Sha256 = SafeFiles.HashFile(script.RawPath);
            Save(project);
            var stale = Match(project, rule, 2, "--apply");
            Require(!stale.GetProperty("applied").GetBoolean() &&
                stale.GetProperty("issues")[0].GetProperty("reason").GetString() == "stale-dialogue-source",
                "The rewritten script reassigned an earlier revision's external dialogue.");

            line.ExternalSource = line.ExternalSource with { Sha256 = script.Sha256 };
            line.Original = "different dialogue on this line";
            Save(project);
            stale = Match(project, rule, 2, "--apply");
            Require(!stale.GetProperty("applied").GetBoolean() &&
                stale.GetProperty("issues")[0].GetProperty("reason").GetString() == "stale-dialogue-source",
                "Correct script fingerprint masked a mismatch between the claimed original text and its coordinate.");
        });

        test("TASK-065 regex length, capture group and execution time are bounded", () =>
        {
            string home = Path.Combine(work, "regex-bounds");
            var project = Native(home);
            Add(project, MainScript, "script", "脚本",
                Utf8.GetBytes(new string('a', 16000) + "!\nfirst\n"));
            Add(project, FirstTrack, "audio", "角色语音", Task030PatchTests.Wave());
            project.Lines.Add(Line("first", MainScript, 2, "first"));
            Save(project);
            foreach (var (pattern, message) in new[] { (new string('a', 513), "512"), ("a+", "捕获"), ("^(a+)+$", "超时") })
            {
                string rule = Rule(home, new { strategy = "script-regex", pattern });
                var before = Capture(home);
                var report = Invoke(Command, project.Root, "--mode", "match", "--rule", rule, "--apply", "--quiet");
                Expect(report, 1, Command);
                Require(report.Json.GetProperty("error").GetProperty("message").GetString()!.Contains(message, StringComparison.Ordinal) &&
                    before.SequenceEqual(Capture(home)), "Invalid or slow regular expression did not fail safely before writing.");
            }
        });

        test("TASK-065 CLI rejects flags that would write during inspect or dry-run", () =>
        {
            string home = Path.Combine(work, "readonly-flags");
            var project = Fixture(home);
            string rule = Rule(home, new { strategy = "mappings", entries = new[] { new { lineId = "first", voiceAssetId = FirstTrack } } });
            string report = Path.Combine(home, "unexpected.json");
            var before = Capture(home);
            foreach (string[] options in new string[][] { ["--register"], ["--rules", rule], ["--settings-path", report], ["--output-json", report] })
            {
                var dry = Invoke([Command, project.Root, "--mode", "match", "--rule", rule, "--quiet", .. options]);
                Expect(dry, 1, Command);
                Require(dry.Json.GetProperty("error").GetProperty("message").GetString()!.Contains("只读", StringComparison.Ordinal),
                    "The incompatible option did not identify the read-only mode.");
                Expect(Invoke([Command, project.Root, "--mode", "inspect", "--quiet", .. options]), 1, Command);
            }
            Expect(Invoke(Command, project.Root, "--mode", "inspect", "--apply", "--quiet"), 1, Command);
            Expect(Invoke(Command, project.Root, "--mode", "inspect", "--sample-limit", "51", "--quiet"), 1, Command);
            Require(before.SequenceEqual(Capture(home)), "Rejected dry-run flags changed the workspace.");
        });

        test("TASK-065 apply rejects imported projects and registration cannot overwrite its matching rule", () =>
        {
            string home = Path.Combine(work, "protected-projects");
            string imported = Directory.CreateDirectory(Path.Combine(home, "old-export")).FullName;
            File.WriteAllBytes(Path.Combine(imported, "voice.wav"), Task030PatchTests.Wave());
            var project = Fixture(home);
            string rule = Rule(home, new { strategy = "mappings", entries = new[] { new { lineId = "first", voiceAssetId = FirstTrack } } });
            var before = Capture(home);
            var legacy = Invoke(Command, imported, "--mode", "match", "--rule", rule, "--apply", "--quiet");
            Expect(legacy, 1, Command);
            Require(legacy.Json.GetProperty("error").GetProperty("message").GetString()!.Contains("只读", StringComparison.Ordinal),
                "Read-only import rejection did not explain the project restriction.");
            Expect(Invoke(Command, project.Root, "--mode", "match", "--rule", rule, "--apply", "--register", "--settings-path", rule, "--quiet"), 1, Command);
            Require(before.SequenceEqual(Capture(home)), "An imported project or an input rule was modified.");
        });

        test("TASK-065 unsafe paths and malformed rule JSON are rejected before any project write", () =>
        {
            string home = Path.Combine(work, "unsafe-paths");
            var project = Fixture(home);
            string rule = Rule(home, new { strategy = "mappings", entries = new[] { new { lineId = "first", voiceAssetId = FirstTrack } } });
            string link = Path.Combine(home, "junction");
            try
            {
                if (OperatingSystem.IsWindows()) Task045EngineUpdateHardeningTests.CreateJunction(link, project.Root);
                else Directory.CreateSymbolicLink(link, project.Root);
                var result = Invoke(Command, link, "--mode", "inspect", "--quiet");
                Expect(result, 1, Command);
                Require(result.Json.GetProperty("error").GetProperty("message").GetString()!.Contains("重解析点", StringComparison.Ordinal),
                    "A junction was not rejected by project path validation.");
            }
            finally { if (Directory.Exists(link)) Directory.Delete(link); }
            Expect(Invoke(Command, Path.Combine(project.Root, "..", "project"), "--mode", "inspect", "--quiet"), 1, Command);
            var before = Capture(project.Root);
            foreach (string invalid in new[] {
                """{"strategy":"mappings","unknown":true,"entries":[{"lineId":"first","voiceAssetId":"voice/ch01_0001.wav"}]}""",
                """{"strategy":"mappings","entries":[{"lineId":"first","voiceAssetId":"voice/ch01_0001.wav","extra":true}]}""",
                """{"strategy":"mappings","strategy":"script-regex","entries":[]}"""
            })
            {
                File.WriteAllText(rule, invalid, Utf8);
                var result = Invoke(Command, project.Root, "--mode", "match", "--rule", rule, "--apply", "--quiet");
                Expect(result, 1, Command);
                Require(result.Json.GetProperty("error").GetProperty("message").GetString()!.Contains("JSON", StringComparison.Ordinal),
                    "An undeclared or duplicate JSON member reached patch selection.");
            }
            Require(before.SequenceEqual(Capture(project.Root)), "Unsafe or malformed inputs modified the project.");
        });

        test("TASK-065 ingest warns about unmatched audio and pure text has no voice-align recommendation", () =>
        {
            foreach (bool audio in new[] { false, true })
            {
                string home = Path.Combine(work, audio ? "ingest-audio" : "ingest-text");
                string staged = Directory.CreateDirectory(Path.Combine(home, "staged")).FullName;
                string project = Path.Combine(home, "result");
                Write(staged, MainScript, "line original\n"u8.ToArray());
                if (audio) Write(staged, FirstTrack, Task030PatchTests.Wave());
                File.WriteAllText(Path.Combine(staged, "lines.jsonl"), JsonSerializer.Serialize(new
                { sourceScript = MainScript, sourceLine = 1, original = "line original", speaker = "A" }, DataJson.LineOptions) + "\n", Utf8);
                DataJson.Save(Path.Combine(staged, ExternalIngest.ManifestName), new { schemaVersion = 1, dialogue = "lines.jsonl" });
                var result = Invoke("ingest", staged, "--output", project, "--quiet");
                Expect(result, 0, "ingest");
                Require(Int(result.Data.GetProperty("dialogue"), "storyLines") == 1 &&
                    result.Json.GetProperty("warnings").EnumerateArray().Any(row =>
                        row.GetString()!.Contains("voice-align", StringComparison.Ordinal)) == audio,
                    "Ingest did not distinguish the unlinked audio project from pure text.");
                var diagnose = Invoke("diagnose", project, "--quiet");
                if (!audio) Require(!Actions(diagnose.Data).Contains("link-dialogue-voices"),
                    "A project without audio was told to align voices.");
            }
        });

        test("TASK-065 diagnose chooses voice alignment for a batch of unlinked tracks and keeps missing-reference advice distinct", () =>
        {
            string home = Path.Combine(work, "diagnose-batch");
            var project = Native(home);
            for (int i = 0; i < 10; i++)
                Add(project, $"audio/track_{i:D2}.wav", "audio", "其他音频", Task030PatchTests.Wave());
            project.Lines.Add(Line("line", MainScript, 2, "some dialogue"));
            Save(project);
            Require(Actions(Invoke("diagnose", project.Root, "--quiet").Data).Contains("link-dialogue-voices"),
                "A batch of unlinked non-voice-labeled audio did not offer voice alignment.");
            project.Lines[0].VoiceStatus = "missing-reference";
            Save(project);
            var actions = Actions(Invoke("diagnose", project.Root, "--quiet").Data);
            Require(actions.Contains("resolve-voice-references") && !actions.Contains("link-dialogue-voices"),
                "The existing known-reference diagnosis was replaced by generic alignment advice.");
        });

        foreach (bool framed in new[] { false, true })
            test($"TASK-065 {(framed ? "Content-Length" : "NDJSON")} MCP exposes and runs the checked voice-align contract", () =>
            {
                string home = Path.Combine(work, framed ? "mcp-framed" : "mcp-lines");
                var project = Fixture(home);
                using var client = new Task031McpClient(home, quiet: true);
                var hello = client.Initialize(contentLength: framed);
                var tools = client.Request("tools/list", contentLength: framed).GetProperty("result").GetProperty("tools");
                Require(tools.GetArrayLength() == Task031McpClient.ToolNames.Length && hello.GetProperty("serverInfo").GetProperty("version").GetString() == AppUpdateService.CurrentVersion,
                    "MCP tool count or negotiated release version is stale.");
                var schema = tools.EnumerateArray().Single(row => row.GetProperty("name").GetString() == Tool)
                    .GetProperty("inputSchema").GetProperty("properties");
                Require(schema.GetProperty("sampleLimit").GetProperty("maximum").GetInt32() == 50 &&
                    schema.GetProperty("dryRun").GetProperty("default").GetBoolean() &&
                    schema.GetProperty("rule").GetProperty("properties").GetProperty("strategy").GetProperty("enum").GetArrayLength() == 2,
                    "The MCP rule schema did not advertise limits, default dry-run or both strategies.");
                string folder = project.Root;
                var rule = new { strategy = "mappings", entries = new[] { new { lineId = "first", voiceAssetId = FirstTrack } } };
                var before = Capture(home);
                var inspect = client.Call(Tool, new { project = folder, mode = "inspect" }, contentLength: framed).GetProperty("data");
                Require(Int(inspect, "scannedScripts") == 2, "MCP inspect did not use script reconnaissance.");
                var preview = client.Call(Tool, new { project = folder, mode = "match", rule }, contentLength: framed).GetProperty("data");
                Require(preview.GetProperty("dryRun").GetBoolean() && Int(preview.GetProperty("summary"), "matchedLines") == 1 &&
                    before.SequenceEqual(Capture(home)), "MCP omitted dryRun default or wrote during inspection.");
                var forbidden = client.Request("tools/call", new { name = Tool, arguments = new { project = folder, mode = "match", rule, register = true } }, framed);
                Require(forbidden.GetProperty("error").GetProperty("code").GetInt32() == -32602, "MCP dry-run accepted registration.");
                var applied = client.Call(Tool, new { project = folder, mode = "match", rule, dryRun = false }, contentLength: framed).GetProperty("data");
                Require(applied.GetProperty("applied").GetBoolean() && Int(applied, "updatedDialogue") == 1 &&
                    ProjectRepository.Open(folder).Lines.Single(row => row.Id == "first").ExternalVoiceAssetId == FirstTrack,
                    "Explicit MCP apply did not persist a verified binding.");
                var caps = client.Call("bluebox_capabilities", new { summary = true }, contentLength: framed).GetProperty("data");
                Require(Int(caps.GetProperty("counts"), "mcpTools") == tools.GetArrayLength() && Int(caps.GetProperty("counts"), "operations") == 36 &&
                    caps.GetProperty("version").GetString() == AppUpdateService.CurrentVersion, "Public capabilities disagree with negotiated release.");
            });

        test("TASK-065 a large rejected mapping cannot hide the committed MCP snapshot receipt", () =>
        {
            string home = Path.Combine(work, "mcp-receipt");
            var project = Fixture(home);
            using var client = new Task031McpClient(home, quiet: true);
            client.Initialize(contentLength: true);
            var rule = new { strategy = "mappings", entries = new[] {
                new { lineId = "first", voiceAssetId = FirstTrack },
                new { lineId = "silent", voiceAssetId = new string('z', 9 * 1024 * 1024) },
            } };
            var result = client.Call(Tool, new { project = project.Root, mode = "match", dryRun = false, rule },
                exitCode: 2, contentLength: true).GetProperty("data");
            string snapshot = result.GetProperty("snapshotId").GetString()!;
            Require(Int(result, "updatedDialogue") == 1 && result.GetProperty("issues")[0].GetProperty("matchedToken").GetString()!.Length < 2048 &&
                File.Exists(Path.Combine(project.Root, "诊断", "回滚快照", snapshot, "snapshot.json")),
                "An oversized diagnostic displaced the rollback receipt after successful application.");
        });

        test("TASK-065 release documentation uses strict UTF-8 and is published with the matching skill", () =>
        {
            var repo = new DirectoryInfo(AppContext.BaseDirectory);
            while (repo != null && !File.Exists(Path.Combine(repo.FullName, "BlueBox.slnx"))) repo = repo.Parent;
            string source = repo?.FullName ?? throw new IOException("Could not locate the source workspace.");
            string changes = Utf8.GetString(File.ReadAllBytes(Path.Combine(source, "docs", "更新记录.md")));
            string notes = Utf8.GetString(File.ReadAllBytes(Path.Combine(source, "docs", "发布说明-1.1.1.md")));
            string? firstReleaseHeading = changes.Split('\n').FirstOrDefault(line => line.StartsWith("## ", StringComparison.Ordinal));
            Require(firstReleaseHeading?.TrimEnd('\r') == "## 1.1.3 候选版" &&
                File.Exists(Path.Combine(source, "docs", "发布说明-1.1.3.md")),
                "The 1.1.3 release notes or top changelog section are missing.");
            int previousRelease = changes.IndexOf("## 1.1.1 正式版", StringComparison.Ordinal);
            Require(previousRelease >= 0 &&
                changes.IndexOf("## 1.1.0 正式版", StringComparison.Ordinal) > previousRelease &&
                notes.Contains("蓝匣 1.1.1", StringComparison.Ordinal) && notes.Contains("语音", StringComparison.Ordinal),
                "The 1.1.1 notes or the retained 1.1.0 section are missing.");
            string runtime = Path.GetDirectoryName(Locate())!;
            foreach (string relative in new[] { "skill/SKILL.md", "skill/examples/workflows.md" })
            {
                byte[] body = File.ReadAllBytes(Path.Combine(source, relative));
                Require(Utf8.GetString(body).Contains(Tool, StringComparison.Ordinal) &&
                    body.SequenceEqual(File.ReadAllBytes(Path.Combine(runtime, relative))),
                    "The voice-align guide differs between source and build output.");
            }
        });
    }

    private static ProjectSession Native(string home)
    {
        string root = Directory.CreateDirectory(Path.Combine(home, "project")).FullName;
        return new() { Root = root, Document = new() { Title = "Voice alignment fixture", Engine = "Synthetic native project" } };
    }

    private static ProjectSession Fixture(string home, bool prelinked = false, bool referenceIssue = false)
    {
        var project = Native(home);
        Add(project, MainScript, "script", "脚本", Utf8.GetBytes(string.Join('\n', new[]
        {
            "snd(\"CH01_0001\")", "第一句", "没有音轨", "snd(\"shared\")", "同名待核", "snd(\"gone_track\")", "缺少音轨",
            "snd(\"ch01_0001_suffix\")", "另一个名字", "snd(\"bgm_title\")", "已有语音"
        })));
        Add(project, JapaneseScript, "script", "脚本", DataJson.Japanese.GetBytes("台詞設定 snd(\"ch01_0002\")\n歌の台詞"));
        var wave = Task030PatchTests.Wave();
        foreach (string path in new[] { FirstTrack, SecondTrack, OldTrack, "voice/a/shared.wav", "voice/b/shared.wav" })
            Add(project, path, "audio", "角色语音", wave);
        Add(project, "bgm/bgm_title.wav", "audio", "音乐", wave);
        Add(project, "se/effect_010.wav", "audio", "音效", wave);
        project.Lines.AddRange([
            Line("first", MainScript, 2, "第一句"),
            Line("silent", MainScript, 3, "没有音轨"),
            Line("ambiguous", MainScript, 5, "同名待核"),
            Line("missing", MainScript, 7, "缺少音轨"),
            Line("boundary", MainScript, 9, "另一个名字"),
            Line("existing", MainScript, 11, "已有语音"),
            Line("japanese", JapaneseScript, 2, "歌の台詞"),
        ]);
        if (referenceIssue) project.Lines[3].VoiceStatus = "missing-reference";
        if (prelinked)
        {
            project.Document.CoExtraction = new() { Origin = "fixture" };
            Require(CoExtractionProject.BindVoice(project, project.Lines[5], project.Assets.Single(row => row.Id == OldTrack), default),
                "Fixture prelinked track was invalid.");
        }
        Save(project);
        return project;
    }

    private static DialogueLine Line(string id, string source, int number, string original) => new()
    {
        Id = id, SourceScript = source, SourceLine = number, Original = original, Speaker = "甲"
    };

    private static AssetRecord Add(ProjectSession project, string name, string kind, string category, byte[] bytes)
    {
        string path = Write(project.Root, "资源/" + name, bytes);
        var asset = new AssetRecord
        {
            Id = name, Name = name, Kind = kind, Category = category, RawPath = path,
            StoredSize = bytes.Length, DecodedSize = bytes.Length, Sha256 = SafeFiles.HashFile(path)
        };
        project.Assets.Add(asset);
        return asset;
    }

    private static void Save(ProjectSession project)
    {
        project.Document.AssetCount = project.Assets.Count;
        project.Document.DialogueCount = project.Lines.Count;
        project.Document.VoiceLinks = project.Lines.Count(row => row.VoicePaths.Count > 0);
        CoExtractionProject.Save(project, default);
    }

    private static string Rule(string home, object value)
    {
        string path = Path.Combine(home, "rule.json");
        DataJson.Save(path, value);
        return path;
    }

    private static string Write(string root, string name, byte[] bytes)
    {
        string path = Path.GetFullPath(Path.Combine(root, name));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static JsonElement Match(ProjectSession project, string rule, int exit, params string[] options)
    {
        var report = Invoke([Command, project.Root, "--mode", "match", "--rule", rule, "--quiet", .. options]);
        Expect(report, exit, Command);
        return report.Data;
    }

    private static int Int(JsonElement data, string key) => data.GetProperty(key).GetInt32();

    private static string?[] Actions(JsonElement data) =>
        data.GetProperty("recommendedActions").EnumerateArray().Select(row => row.GetProperty("id").GetString()).ToArray();

    private static string[] Capture(string root) => Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(root, path) + (Directory.Exists(path) ? "/" : ":" + SafeFiles.HashFile(path)))
        .Order(StringComparer.Ordinal).ToArray();
}
