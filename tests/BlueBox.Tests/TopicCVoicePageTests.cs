using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeTests
{
    private static void VoicePageTests(string root, Action<string, Action> test)
    {
        test("TASK-100 targeted, no-op, full and published package ledger preserve distinct exclusions",
            () => VoiceScope(Path.Combine(root, "voice-scope")));
        test("TASK-100 voice budget stops before splitting a group or overspending full-package quota",
            () => VoiceBudget(Path.Combine(root, "voice-budget")));
        test("TASK-091 targeted voices advance by 5/5/2, audit all tracks and preserve all links on finish",
            () => VoicePages(Path.Combine(root, "voice-pages")));
        test("TASK-091 voice cache requires current length and digest and never certifies changed bytes",
            () => VoiceCache(Path.Combine(root, "voice-cache")));
        test("TASK-091 voice selection scans beyond 10000 stems and never splits a same-stem conflict",
            () => VoiceConflict(Path.Combine(root, "voice-conflict")));
        test("TASK-091 late voice lookup binds a previously anonymous member without adopting a forged journal name",
            () => LateVoiceLookup(Path.Combine(root, "late-voice")));
        foreach (bool tracksFirst in new[] { true, false })
            test($"TASK-113 full voice restores authenticated aliases without targeted lookup, tracks first {tracksFirst}",
                () => LateVoiceLookup(Path.Combine(root, "direct-full-" + tracksFirst), tracksFirst));
        foreach (bool? tracksFirst in new bool?[] { true, false, null })
            test($"TASK-113 authenticated mounted voice folders survive full and targeted lookup, tracks first {tracksFirst}",
                () => LateVoiceLookup(Path.Combine(root, "mount-" + tracksFirst), tracksFirst, mounted: true));
        test("TASK-113 full archive finds even a damaged anonymous audio header and keeps the rejection on re-audit",
            () => LateVoiceLookup(Path.Combine(root, "damaged-full"), true, true));
        test("TASK-091 a partial voice group stays ambiguous and unsupported targeted tracks cannot bind",
            () => PartialVoiceGroup(Path.Combine(root, "partial-voices")));
    }

    private static void LateVoiceLookup(string root, bool? fullTracksFirst = null, bool badHeader = false, bool mounted = false)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
        string portable = Directory.CreateDirectory(Path.Combine(root, "portable")).FullName;
        string component = Path.Combine(source, "inert.exe");
        File.WriteAllText(component, "offline placeholder");
        File.WriteAllBytes(Path.Combine(stage, "drip_program.json"), TopicCDripTests.CreateJson());
        var paths = new Dictionary<string, string>
        {
            ["story"] = Path.Combine(source, "scn.xp3"), ["tracks"] = Path.Combine(source, "voice.xp3")
        };
        Task067Xp3ModernTests.WriteCoPackedPlain(paths["story"],
            ("story.ks", "[speaker name=案内][voice storage=track]台詞[p]\n[voice storage=forged]続き[p]"u8.ToArray()),
            ("notice.txt", mounted ? Task039bStandPresetTests.EncodeTextStream(
                "\"voice/../unsafe\",\n\"voice/２－案内\",\n\"voice/３－別人\",", 1) : "synthetic"u8.ToArray()));
        Task067Xp3ModernTests.WriteCoHx(paths["tracks"], badHeader ? new byte[160] : Task030PatchTests.Wave(), 0, "valid-0",
            Xp3HxNameResolver.DomainHash(mounted ? "２－案内/" : "voice/", "xp3hnp"), Xp3HxNameResolver.FileHash("track.wav", "xp3hnp"));
        var binding = new CoTaskBinding("scan", Guid.NewGuid().ToString("N"), "", Path.Combine(root, "project"),
            source, 0, "task091", "", stage, paths, Tools, new(TimeSpan.FromMinutes(2), 16, 32 << 20, 16, 1))
        {
            Components = new() { [CoHxPlan.Component] = component },
            HxPlan = new(new string('A', 32), new string('B', 64), SafeFiles.HashFile(component), [.. paths.Keys]),
            CommitBridge = new(portable)
        };
        using var worker = new CoWorkerHost(Worker, stage);
        using var task = new CoTaskPolicy(binding, worker);
        Require(task.Decide(true, [.. paths.Keys], Tools, CoWritePolicy.CreateProject, false, [CoHxPlan.Component]),
            "Late voice card denied.");
        worker.SetProfileConsent(true);
        if (fullTracksFirst is bool tracksFirst)
        {
            void Story() => Require(Send(task, new("invoke", task.TaskId, "story", "story", CoHxPlan.Extract,
                Scope: "package")).Ok, "Script not staged.");
            if (!tracksFirst) Story();
            var all = Send(task, new("invoke", task.TaskId, "full", "tracks", CoHxPlan.Extract,
                Scope: "package", VoiceScope: "full"));
            Require(all.Ok && all.Step?.HxExtract is { PackageTargetCount: 2, ExtractedCount: 2, HasMoreMembers: false },
                "Full scope did not retain the package.");
            if (tracksFirst) Story();
            var check = Send(task, new("invoke", task.TaskId, "audit", ToolId: CoHxPlan.Audit));
            if (badHeader)
            {
                var repeat = Send(task, new("invoke", task.TaskId, "audit-again", ToolId: CoHxPlan.Audit));
                foreach (var verified in new[] { check, repeat })
                    Require(verified.Step?.HxScriptVoice is { BoundLines: 0, FailedAudioFiles: 1, AudioDecodeFailed: 1 },
                        "Anonymous damaged track lost its file or reference rejection.");
                return;
            }
            Require(check.Ok && check.Step?.HxScriptVoice is { BoundLines: 1, VerifiedPlayable: 1,
                MissingReference: 1, VoiceStemCount: 2, UnmatchedVoiceStems: 1 },
                "Anonymous full scope lost the track or inferred a forged script reference.");
            var done = Send(task, new("finish", task.TaskId));
            Require(done.Ok && done.Task?.HxCommit is { Written: true, VoiceLinks: 1 } &&
                worker.ActualProcessStartCount == 0, "Full scope commit failed.");
            var reopened = ProjectRepository.Open(binding.PlannedOutputRoot);
            Require(reopened.Lines.Single(x => x.VoiceName == "track").VoicePaths.Count == 1 &&
                reopened.Lines.Single(x => x.VoiceName == "forged").VoicePaths.Count == 0,
                "Links did not survive publication.");
            return;
        }
        var first = Send(task, new("invoke", task.TaskId, "early", "tracks", CoHxPlan.Extract,
            Scope: "member", MemberIndex: 1));
        Require(first.Ok && first.Step?.HxExtract is { ExtractedCount: 1 }, "Early voice extraction failed: " + first.Code);
        string journal = Path.Combine(stage, "co-extract-manifest.jsonl");
        var row = JsonSerializer.Deserialize<CoHxReceipt>(File.ReadLines(journal).Single(), CoTaskWire.Json)!;
        Require(row.NameSource == "anonymous", "Fixture already had a real name.");
        File.WriteAllText(journal, JsonSerializer.Serialize(row with { Collision = true,
            OriginalResolvedPath = "voice/forged.wav" }, CoTaskWire.Json) + "\n");
        var before = Send(task, new("invoke", task.TaskId, "scripts", "story", CoHxPlan.Pipeline));
        Require(before.Ok && before.Step?.HxScriptVoice is { MissingReference: 2, VerifiedPlayable: 0 },
            "A staged string overrode the live receipt.");
        var page = Send(task, new("invoke", task.TaskId, "lookup", ToolId: CoHxPlan.Audit,
            VoicePackageId: "tracks", MaxVoices: 1));
        Require(page.Ok && page.Step?.HxScriptVoice is { ReusedCount: 1, ExtractedCount: 0, RemainingVoiceStems: 0,
            MissingReference: 1, UnmatchedVoiceStems: 1, VerifiedPlayable: 1, ReusedAudioFiles: 1 } &&
            File.Exists(SafeFiles.Child(stage, "extract/" + row.RelativePath)), "Anonymous lookup failed: " +
            JsonSerializer.Serialize(page.Step, CoTaskWire.Json));
        var direct = Send(task, new("invoke", task.TaskId, "again", "tracks", CoHxPlan.Extract,
            Scope: "package", MaxMembers: 1));
        Require(direct.Ok && direct.Step?.HxExtract is { ReusedCount: 1, BytesWritten: 0 }, "Direct lookup failed.");
        var finish = Send(task, new("finish", task.TaskId));
        Require(finish.Ok && finish.Task?.HxCommit is { Written: true, VoiceLinks: 1 } &&
            worker.ActualProcessStartCount == 0, "Late voice finish failed: " + finish.Code);
        var project = ProjectRepository.Open(binding.PlannedOutputRoot);
        var actual = project.Assets.Single(a => a.Name.Replace('\\', '/') == "extract/" + row.RelativePath);
        Require(project.Lines.Single(l => l.VoiceName == "track").ExternalVoiceAssetId == actual.Id &&
            project.Lines.Single(l => l.VoiceName == "forged").VoicePaths.Count == 0 &&
            actual.Sha256 == row.Sha256, "Logical name or physical voice path changed through intake.");
    }

    private static void PartialVoiceGroup(string root)
    {
        string stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
        string archive = Path.Combine(root, "voice.xp3");
        byte[] wav = Task030PatchTests.Wave();
        Task067Xp3ModernTests.WriteCoPackedPlain(archive, ("dup.wav", wav), ("voice/dup.wav", wav), ("tail.wav", wav),
            ("bad.mp3", "ID3"u8.ToArray()), ("broken.m4a", "ftyp"u8.ToArray()));
        var target = new CoHxTarget("tracks", archive, SafeFiles.HashFile(archive), "voice.xp3");
        var host = new CoPimgStage();
        CoHxExtractSummary Run(string call, string[]? stems, int? max) =>
            new Xp3Hxv4Extractor(stage, "fixture", new("invoke", "task", call, "tracks", CoHxPlan.Extract,
                Scope: stems == null ? "member" : "package", StoredName: stems == null ? "dup.wav" : null, MaxMembers: max),
                8 << 20, 8, () => throw new InvalidOperationException(), default, stage: host, voiceStems: stems).Run([target]);
        string[] names = ["tail", "dup", "bad", "broken"];
        string text = string.Join("\n", new[] { "tail", "dup", "voice/dup", "bad.mp3", "broken.m4a" }
            .Select(id => $"[speaker name=案内][voice storage=\"{id}\"]台詞[p]"));
        byte[] script = [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text)];
        string sha = SafeFiles.WriteNew(Path.Combine(stage, "extract", "story.ks"), script);
        var story = new CoHxMemberIdentity("fixture", "scn.xp3", new string('A', 64), 1, "story.ks", -1, 0,
            "", "", MappedPayload.Adler(script).ToString("X8"));
        CoHxReceipt row = new(story, "verified", script.Length, sha, story.ExpectedAdler32, "UTF-8", "story.ks", "outer-plain");
        CoHxScriptVoiceSummary Check() => host.Audit(stage, [row, .. host.Members("task", "fixture", [target])],
            null, default).Summary;
        Require(Run("early", null, null).ExtractedCount == 1 && Run("page1", names, 1).RemainingVoiceStems == 3 &&
            Check() is { VerifiedPlayable: 1, AmbiguousReference: 1, MissingReference: 3 },
            "A staged bare leaf appeared unique before its duplicate was paged.");
        Require(!Run("page2", names, 3).HasMoreVoices && Check() is { VerifiedPlayable: 2, AmbiguousReference: 1,
            MissingReference: 0, AudioDecodeFailed: 2, FailedAudioFiles: 2 },
            "Qualified path lost, bare leaf guessed or unsupported track counted as playable.");
    }

    private static void VoiceConflict(string root)
    {
        Directory.CreateDirectory(root);
        string archive = Path.Combine(root, "voice.xp3");
        var wav = Task030PatchTests.Wave();
        Task067Xp3ModernTests.WriteCoPackedPlain(archive, ("dup.wav", wav), ("voice/dup.wav", wav), ("tail.wav", wav));
        var target = new CoHxTarget("tracks", archive, SafeFiles.HashFile(archive), "voice.xp3");
        string[] stems = [.. Enumerable.Range(1, 10000).Select(i => "absent" + i), "dup", "tail"];
        CoHxExtractSummary Page(string callId, int count) =>
            new Xp3Hxv4Extractor(Path.Combine(root, "stage"), "fixture",
                new("invoke", "task", callId, "tracks", CoHxPlan.Extract, Scope: "package", MaxMembers: count),
                8 << 20, 3, () => throw new InvalidOperationException("No native component expected."), default,
                voiceStems: stems).Run([target]);
        var first = Page("first", 1);
        Require(first is { Status: "verified", TotalVoiceStems: 10002, UnmatchedVoiceStems: 10000,
            ExtractedCount: 1, RemainingVoiceStems: 1, HasMoreVoices: true, MinimumVoiceBatch: 2 } &&
            first.Packages.Single().VoiceMatches.Single().Name == "tail.wav", "Clipped stem list or split ambiguity.");
        var second = Page("second", 2);
        Require(second is { Status: "verified", ExtractedCount: 2, ReusedCount: 1, HasMoreVoices: false,
            RemainingVoiceStems: 0, MinimumVoiceBatch: 0, UnmatchedVoiceStems: 10000 },
            "Unmatched names or prior files consumed the second page.");
        string damaged = Path.Combine(root, "stage", "extract", "tail.wav");
        wav[^1] ^= 1;
        File.WriteAllBytes(damaged, wav);
        var repair = Page("repair", 1);
        Require(repair is { Status: "verified", ExtractedCount: 1, ReusedCount: 2, HasMoreVoices: false } &&
            File.ReadAllBytes(damaged).SequenceEqual(Task030PatchTests.Wave()), "Corrupt voice reused without verification.");
    }

    private static void VoicePages(string root)
    {
        string source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
        string portable = Directory.CreateDirectory(Path.Combine(root, "portable")).FullName;
        string component = Path.Combine(source, "inert.exe");
        File.WriteAllText(component, "not executable");
        var paths = new Dictionary<string, string>
        {
            ["story"] = Path.Combine(source, "scn.xp3"), ["tracks"] = Path.Combine(source, "voice.xp3")
        };
        var names = Enumerable.Range(1, 12).Select(i => $"track_{i:D2}").ToArray();
        var script = string.Join("\n", names.Select(name => $"[speaker name=案内][voice storage={name}]台詞{name}[p]"));
        Task067Xp3ModernTests.WriteCoPackedPlain(paths["story"],
            ("story.ks", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(script)]),
            ("readme.txt", "synthetic"u8.ToArray()));
        Task067Xp3ModernTests.WriteCoPackedPlain(paths["tracks"], names.Reverse().Select((name, index) =>
        {
            byte[] wave = Task030PatchTests.Wave();
            wave[^1] ^= (byte)index;
            return ("voice/" + name + ".wav", wave);
        }).ToArray());
        var binding = new CoTaskBinding("scan", Guid.NewGuid().ToString("N"), "", Path.Combine(root, "project"),
            source, 0, "task091", "", stage, paths, Tools, new(TimeSpan.FromMinutes(2), 16, 32 << 20, 14, 1))
        {
            Components = new() { [CoHxPlan.Component] = component },
            HxPlan = new(new string('A', 32), new string('B', 64), SafeFiles.HashFile(component), [.. paths.Keys]),
            CommitBridge = new(portable)
        };
        using var worker = new CoWorkerHost(Worker, stage);
        using var task = new CoTaskPolicy(binding, worker);
        Require(task.Decide(true, [.. paths.Keys], Tools, CoWritePolicy.CreateProject, false, [CoHxPlan.Component]),
            "Voice paging consent denied.");
        worker.SetProfileConsent(true);
        var pages = new List<object>();
        foreach (var (page, added, reused, remaining) in new[] { (1, 5, 0, 7), (2, 5, 5, 2), (3, 2, 10, 0) })
        {
            var cmd = page == 1
                ? new CoTaskCommand("invoke", task.TaskId, "page1", "story", CoHxPlan.Pipeline,
                    MaxVoices: 5, VoicePackageId: "tracks")
                : new CoTaskCommand("invoke", task.TaskId, "page" + page, ToolId: CoHxPlan.Audit,
                    MaxVoices: 5, VoicePackageId: "tracks");
            var reply = Send(task, cmd);
            var extract = page == 1 ? reply.Step?.HxPipeline?.VoiceExtraction : reply.Step?.HxExtract;
            var audit = reply.Step?.HxScriptVoice;
            Require(reply.Ok && extract is { TotalVoiceStems: 12, UnmatchedVoiceStems: 0 } &&
                extract.ExtractedCount == added && extract.ReusedCount == reused &&
                extract.RemainingVoiceStems == remaining && extract.HasMoreVoices == (remaining != 0) &&
                audit is { TotalVoiceStems: 12, MainDialogueCount: 12, NamedLineCount: 12, SpeakerCount: 1,
                    SampleLimited: false, FailedAudioFiles: 0, UnmatchedVoiceStems: 0 } &&
                audit.ExtractedCount == added && audit.ReusedCount == reused && audit.ReusedAudioFiles == reused &&
                audit.RemainingVoiceStems == remaining && audit.HasMoreVoices == (remaining != 0) &&
                audit.VerifiedPlayable == added + reused && audit.VerifiedAudioFiles == added + reused &&
                audit.MissingReference == remaining && reply.Task?.FilesLeft == remaining,
                $"Voice page {page}: {reply.Code} {JsonSerializer.Serialize(extract)} {JsonSerializer.Serialize(audit)}");
            var replay = Send(task, cmd);
            Require(replay.Ok && replay.Task?.FilesLeft == remaining, "Replaying a call charged the page twice.");
            var wire = JsonSerializer.SerializeToUtf8Bytes(reply, CoTaskWire.Json);
            Require(JsonSerializer.SerializeToUtf8Bytes(JsonSerializer.Deserialize<CoTaskReply>(wire, CoTaskWire.Json),
                CoTaskWire.Json).SequenceEqual(wire), "Voice progress changed during signed round-trip.");
            pages.Add(new { page, extract, audit });
        }
        var noNew = Send(task, new("invoke", task.TaskId, "direct", "tracks", CoHxPlan.Extract,
            Scope: "package", MaxMembers: 1));
        Require(noNew.Ok && noNew.Step?.HxExtract is { ReusedCount: 12, ExtractedCount: 0, BytesWritten: 0,
            RemainingVoiceStems: 0, HasMoreVoices: false }, "Direct package did not reuse prior verified voices.");
        var staged = Send(task, new("invoke", task.TaskId, "staged", ToolId: CoHxPlan.Audit, MaxVoices: 1));
        Require(staged.Ok && staged.Step?.HxScriptVoice is { ReusedAudioFiles: 12, VerifiedPlayable: 12, FailedAudioFiles: 0,
            MissingReference: 0, SampleLimited: false }, "Staged audit was clipped by the extraction quota.");
        var finish = Send(task, new("finish", task.TaskId));
        Require(finish.Ok && finish.Task?.HxCommit is { Written: true, VoiceLinks: 12, BodyLines: 12, NamedLines: 12,
            Speakers: 1 } && worker.ActualProcessStartCount == 0, "Final voice audit drifted: " + finish.Code);
        DataJson.Save(Path.Combine(root, "voice-progress.json"), new { pages, staged.Step, finish.Task!.HxCommit });
    }

    private static void VoiceCache(string root)
    {
        var stage = new CoPimgStage();
        const string name = "one.wav";
        string path = SafeFiles.Child(root, "extract/" + name);
        byte[] bytes = Task030PatchTests.Wave();
        string sha = SafeFiles.WriteNew(path, bytes);
        var id = new CoHxMemberIdentity("edition", "voice.xp3", new string('A', 64), 1, name, -1, 0,
            "", "", MappedPayload.Adler(bytes).ToString("X8"));
        var row = new CoHxReceipt(id, "verified", bytes.Length, sha, id.ExpectedAdler32, "WAV", name, "outer-plain");
        CoHxScriptVoiceSummary Check() => stage.Audit(root, [row], null, default).Summary;
        Require(Check().VerifiedAudioFiles == 1 && Check().ReusedAudioFiles == 1, "No cache hit.");
        foreach (bool truncate in new[] { false, true })
        {
            if (truncate) bytes = bytes[..^1];
            else bytes[^1] ^= 1;
            File.WriteAllBytes(path, bytes);
            try { Check(); throw new InvalidOperationException("Tampered bytes used cached proof."); }
            catch (InvalidDataException error) when (error.Message == "input-changed") { }
            string adler = MappedPayload.Adler(bytes).ToString("X8");
            row = row with { Identity = id with { ExpectedAdler32 = adler }, Bytes = bytes.Length,
                Sha256 = SafeFiles.HashFile(path), ActualAdler32 = adler };
            var changed = Check();
            Require(changed.ReusedAudioFiles == 0 && changed.FailedAudioFiles == (truncate ? 1 : 0),
                "Replacement inherited the previous audio proof.");
        }
    }
}
