using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class TopicCDesktopTests
{
    internal static void CheckStorySources(string root)
    {
        var project = new ProjectSession { Root = root };
        DialogueLine Row(string archive, int i, string kind = "dialogue") => new()
        {
            Id = archive + i, Original = "same line " + i, Speaker = "A", Kind = kind,
            SourceLayer = "main", StorySourceArchive = StorySources.ArchiveName(archive),
            SourceLine = i, SourceScript = archive + ".scn", OriginalLanguage = "ja",
            Translation = archive + " edit " + i
        };
        var common = Row("scn.xp3", 1);
        var adult = Enumerable.Range(1, 9).Select(i => Row("adult.xp3", i, i == 9 ? "choice" : "dialogue")).ToArray();
        var allAge = Enumerable.Range(1, 9).Select(i => Row("allage.xp3", i, i == 9 ? "choice" : "dialogue")).ToArray();
        adult[0].VoicePaths = ["voice/a.ogg"];
        allAge[0].VoicePaths = ["voice/a.ogg"];
        allAge[8].Original = "alternate choice";
        var side = Row("other/adult.xp3", 1);
        var patch = Row("patch.xp3", 1);
        patch.SourceLayer = "patch";
        var external = Row("language.xp3", 1);
        external.SourceLayer = "external";
        project.Lines = [common, .. adult, .. allAge, side, patch, external];
        var view = new ProjectBrowseView(project, default);
        var sources = view.Sources ?? throw new Exception("No version groups.");
        var report = sources.Compare(project, default);
        Check(report is { Common: 1, Adult: 9, AllAge: 9, Unconfirmed: 1, AllAgeTextMatches: 8,
            AllAgeMatchingVoices: 1, AllAgeMatchingEightLineWindows: 1, AdultChoices: 1, AllAgeChoices: 1 },
            "Version evidence merged an alternative choice, side route or patch.");
        var wanted = new[] { common }.Concat(allAge).ToArray();
        var filtered = view.Find(new("story", "", null, null, false, Version: StorySelection.WithAllAge), default).Lines!;
        Check(filtered.SequenceEqual(wanted) && view.StoryLines == 20 &&
            view.Find(new("story", "same", null, null, false, Version: StorySelection.Unconfirmed), default).Lines!.Single() == side,
            "View changed row identities or hid unresolved source.");
        var exports = MainWindow.DialogueExportRows(project, false, null, null, null, null, version: StorySelection.WithAllAge).ToArray();
        Check(exports.Length == wanted.Length && exports.Zip(wanted).All(p => p.First.Contains("[" + p.Second.Id + "]")) &&
            MainWindow.DialogueExportRows(project, false, null, null, null, null, "patch").Single().Contains(patch.Id),
            "Dialogue export ignored the selected branch or patch layer.");
        var edits = MainWindow.TranslationTemplateRows(project, null, version: StorySelection.Adult)
            .Select(row => JsonSerializer.Deserialize<JsonElement>(row)).ToArray();
        Check(edits.Length == adult.Length && edits.Zip(adult).All(pair =>
            pair.First.GetProperty("translation").GetString() == pair.Second.Translation &&
            pair.First.GetProperty("id").GetString() == pair.Second.Id) &&
            MainWindow.TranslationTemplateRows(project).Count() == 20,
            "Template mixed edits from overlapping releases.");
        (project.Lines[10], project.Lines[11]) = (project.Lines[11], project.Lines[10]);
        Check(sources.Compare(project, default).AllAgeMatchingEightLineWindows == 0, "Different order certified as a full run.");
        allAge[0].OriginalLanguage = "en";
        allAge[1].Speaker = "B";
        Check(sources.Compare(project, default).AllAgeTextMatches == 6, "Language or speaker ignored.");

        var legacy = Row("old", 1);
        legacy.ExternalSource = new("w", "hash", "extract/anonymous #1 @0");
        project.Lines = [adult[0], legacy];
        project.Assets = [new() { Name = "extract/anonymous", SourceBinding = new("allage.xp3", "sha", "member", null) }];
        Check(StorySources.Read(project)?.AllAge == 1 && legacy.StorySourceArchive == null, "Old witness was lost or modified.");
        project.Assets.Add(new() { Name = "extract/anonymous" });
        Check(StorySources.Read(project) == null, "Ambiguous source was guessed.");
    }
}
