using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeAuditTests
{
    private static void RegisterLayerTests(string root, Action<string, Action> test)
    {
        test("TASK-098 verified PBD stacks regenerate after reopen and reject anonymous, incomplete or foreign layers",
            () => HostPbdRecipes(root));
        test("TASK-113 host-only preview allowance survives zero native budget",
            () => HostPbdRecipes(root, true));
        test("TASK-090 host commit, reopen and desktop filters keep three script sources and ordered voice claims",
            () => CheckLayers(Path.Combine(root, "source-layers")));
    }

    private static void CheckLayers(string work)
    {
        string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(work, "stage")).FullName;
        string portable = Directory.CreateDirectory(Path.Combine(work, "portable")).FullName;
        string output = Path.Combine(work, "project");
        var packages = new Dictionary<string, string>();
        var set = new Inputs(stage);
        void Script(string archive, string voice, string text)
        {
            string script = $"*scene\n[speaker name=案内][voice storage=\"{voice}\"]{text}[p]";
            set.Add(archive + "/scene.ks", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(script)], archive + ".xp3");
        }
        const string ordered = "second、first、second";
        Script("scn", ordered, "元の台詞");
        Script("patch", "missing_voice", "更新の台詞");
        Script("unencrypted", "first", "外置台词");
        set.Add("first.wav", Task030PatchTests.Wave(), "voice.xp3");
        byte[] second = Task030PatchTests.Wave();
        second[^1] ^= 1;
        set.Add("second.wav", second, "voice.xp3");
        for (int i = 0; i < set.Rows.Count; i++)
        {
            var row = set.Rows[i];
            string name = row.Identity.Archive;
            string file = Path.Combine(source, name);
            if (packages.TryAdd(name, file)) File.WriteAllText(file, "synthetic " + name);
            set.Rows[i] = row with { Identity = row.Identity with { ArchiveSha256 = SafeFiles.HashFile(file) } };
        }
        var audit = set.Audit();
        Require(audit.Summary is { Status: "verified", MainDialogueCount: 1, PatchDialogueCount: 1,
            ExternalDialogueCount: 1, NamedLineCount: 3, SpeakerCount: 1, VerifiedPlayable: 4, MissingReference: 1 } &&
            audit.Lines.Single(l => l.SourceLayer == "main").VoicePaths.SequenceEqual(["second.wav", "first.wav", "second.wav"]),
            "Layer or reference audit failed: " + JsonSerializer.Serialize(audit.Summary));
        var binding = new CoTaskBinding("scan", Guid.NewGuid().ToString("N"), "", output, source, 0, "check-c07", "",
            stage, packages, [CoHxPlan.Extract], new(TimeSpan.FromMinutes(5), 20, 1024 * 1024, 128, 1));
        var result = new CoTaskCommitBridge(portable).Finish(binding, CoWritePolicy.CreateProject, false,
            new(set.Rows.ToArray(), [], audit), default);
        Require(result is { Written: true, Diagnosed: true, Status: "completed", Dialogue: 3, VoiceLinks: 2,
            PatchOnlyLines: 1, ExternalDialogueCount: 1, BoundTracks: 4, DistinctBoundTracks: 2, PlaybackVerification: "not-measured" },
            "Layered intake failed: " + result);

        var project = ProjectRepository.Open(output);
        var view = new ProjectBrowseView(project, default);
        var facts = AgentProjectDiagnostics.Analyze(project, null, null, default).Dialogue;
        Require(view is { BoundLines: 2, BoundTracks: 4, DistinctTracks: 2 } &&
            facts is { VoiceLinks: 2, BoundVoiceTracks: 4, LinkedVoiceTracks: 2, DistinctVoiceTracks: 2,
                PlaybackVerification: "not-measured" } && result.VerifiedScripts == 3 &&
            ScriptWitnessAudit.Evaluate(project, default).HostScripts is { Verified: 3, Conflicts: 0 },
            "Track uses, distinct tracks, lines or host scripts conflated.");
        foreach (var input in audit.Lines)
        {
            string mode = input.SourceLayer switch
            {
                "external" => "group:" + ProjectBrowseView.ExternalText,
                "patch" => "group:" + ProjectBrowseView.UpdateText,
                _ => "story"
            };
            var line = view.Find(new(mode, "", null, null, false), default).Lines!.Single();
            Require(line.Original == input.Original && line.ScriptOffset == input.ScriptOffset && line.SourceScope == input.SourceScope &&
                line.ScriptSequence == 1 && line.TextId == input.TextId &&
                line.SourceLayer == input.SourceLayer && line.PatchOnly == (input.SourceLayer == "patch") &&
                line.VoiceName == input.VoiceName && line.VoicePaths.Count == input.VoicePaths.Count &&
                MainWindow.DialogueExportRows(project, false, null, null, null, null, ProjectBrowseView.SelectedLayer(mode))
                    .Single().Contains(input.Original, StringComparison.Ordinal), "Layer, location, export or raw reference lost.");
        }
        Require(view.StoryLines == 1 && view.VoicedStoryLines == 1 && view.Categories.Contains(ProjectBrowseView.ExternalText) &&
            view.Categories.Contains(ProjectBrowseView.UpdateText) &&
            project.Lines.Single(l => l.SourceLayer == "patch") is { VoiceName: "missing_voice", VoiceStatus: "missing-reference" },
            "Desktop grouped sources or unbound name changed.");
        var multi = project.Lines.Single(l => l.SourceLayer == "main");
        var tracks = multi.VoicePaths.Select(p => project.Assets.Single(a => a.RawPath == p).Name);
        Require(tracks.SequenceEqual(["extract/second.wav", "extract/first.wav", "extract/second.wav"]) &&
            multi.AdditionalVoiceTracks?.Count == 2 && multi.VoiceName == ordered, "Ordered repeats dropped.");
        using (var preview = ProjectRepository.OpenAudioForPreview(project, multi, multi.VoicePaths[1]))
            Require(preview.Length > 0, "Second proven track not playable.");
        var browse = ProjectRepository.OpenForBrowse(output);
        Require(browse.Lines.Single(l => l.SourceLayer == "main").VoicePaths.SequenceEqual(multi.VoicePaths),
            "Browse reopen lost a track.");

        // Append with one reused and one new asset. Validate both relocation and exact rollback.
        string dialogueIndex = SafeFiles.Child(output, CoExtractionProject.DialogueRelative);
        string baseline = SafeFiles.HashFile(dialogueIndex);
        set.Add("patch/bonus.ks", "[speaker name=案内][voice storage=\"first、third\"]追加の台詞[p]"u8.ToArray(), "patch.xp3");
        byte[] third = Task030PatchTests.Wave();
        third[^1] ^= 2;
        set.Add("third.wav", third, "voice.xp3");
        for (int i = set.Rows.Count - 2; i < set.Rows.Count; i++)
        {
            var row = set.Rows[i];
            set.Rows[i] = row with { Identity = row.Identity with { ArchiveSha256 = SafeFiles.HashFile(packages[row.Identity.Archive]) } };
        }
        var update = new CoTaskCommitBridge(portable);
        var patch = binding with { ProjectId = result.ProjectId, ProjectRoot = output };
        Require(update.BindProject(patch), "Project binding failed.");
        var applied = update.Finish(patch, CoWritePolicy.PatchProject, false, new(set.Rows.ToArray(), [], set.Audit()), default);
        Require(applied is { Written: true, Status: "completed", SnapshotId.Length: 32, AddedDialogue: 1, VoiceLinks: 3 },
            "Multi-track patch failed: " + applied);
        var appended = ProjectRepository.Open(output);
        var bonus = appended.Lines.Single(l => l.VoiceName == "first、third");
        Require(bonus is { SourceLayer: "patch", PatchOnly: true, AdditionalVoiceTracks.Count: 1, VoicePaths.Count: 2 } &&
            bonus.VoicePaths[0] == multi.VoicePaths[1] &&
            bonus.VoicePaths[1] == appended.Assets.Single(a => a.Name == "extract/third.wav").RawPath,
            "A patch lost the reused voice, current track or update layer.");
        CoExtractionPatchService.Rollback(output, applied.SnapshotId!, portable);
        Require(SafeFiles.HashFile(dialogueIndex) == baseline && ProjectRepository.Open(output).Lines.Single(l =>
            l.SourceLayer == "main").VoicePaths.SequenceEqual(multi.VoicePaths), "Rollback changed original tracks.");

        File.WriteAllBytes(multi.VoicePaths[1], second);
        var changed = ProjectRepository.Open(output);
        Require(changed.Lines.Single(l => l.SourceLayer == "main") is { VoiceName: ordered, VoicePaths.Count: 0 },
            "A modified second track left a partial voice association.");
    }
}
