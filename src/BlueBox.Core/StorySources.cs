namespace BlueBox.Core;

// Archive membership is independent of patch/external layering and is never a translation key.
internal enum StorySelection { All, Common, Adult, AllAge, Unconfirmed, WithAdult, WithAllAge }

internal sealed record StorySourceReport(int Common, int Adult, int AllAge, int Unconfirmed,
    int AllAgeTextMatches, int AllAgeMatchingVoices, int AllAgeMatchingEightLineWindows,
    int AdultScripts, int AllAgeScripts, int AdultChoices, int AllAgeChoices)
{
    public string Counting => "source-rows-not-unique-story";
}

internal sealed class StorySources
{
    private readonly Dictionary<DialogueLine, StorySelection> groups = new();
    internal int Common { get; private set; }
    internal int Adult { get; private set; }
    internal int AllAge { get; private set; }
    internal int Unconfirmed { get; private set; }

    internal static string? ArchiveName(string? value) => value?.ToLowerInvariant() switch
    {
        "adult.xp3" => "adult.xp3",
        "allage.xp3" => "allage.xp3",
        "scn.xp3" => "scn.xp3",
        _ => null
    };

    internal static StorySources? Read(ProjectSession project, CancellationToken token = default)
    {
        var sources = new StorySources();
        Dictionary<string, string?>? bindings = null;
        foreach (var row in project.Lines)
        {
            token.ThrowIfCancellationRequested();
            if (!row.IsMainStoryText) continue;
            string? archive = row.StorySourceArchive;
            // Old host projects retain the exact extracted member in their witness. No filename
            // guessing from a script path, no basename match and no resolution of ambiguous names.
            if (archive == null && row.SourceLayer == "main" &&
                row.ExternalSource?.Evidence is { } evidence && evidence.StartsWith("extract/", StringComparison.Ordinal))
            {
                string suffix = $" #{row.SourceLine} @{row.ScriptOffset}";
                if (evidence.EndsWith(suffix, StringComparison.Ordinal))
                {
                    if (bindings == null)
                    {
                        bindings = new(StringComparer.OrdinalIgnoreCase);
                        foreach (var asset in project.Assets)
                        {
                            token.ThrowIfCancellationRequested();
                            if (asset.Name.StartsWith("extract/", StringComparison.Ordinal) &&
                                !bindings.TryAdd(asset.Name, ArchiveName(asset.SourceBinding?.Source)))
                                bindings[asset.Name] = null;
                        }
                    }
                    archive = bindings.GetValueOrDefault(evidence[..^suffix.Length]);
                }
            }
            switch (archive)
            {
                case "adult.xp3": sources.groups[row] = StorySelection.Adult; sources.Adult++; break;
                case "allage.xp3": sources.groups[row] = StorySelection.AllAge; sources.AllAge++; break;
                case "scn.xp3": sources.groups[row] = StorySelection.Common; sources.Common++; break;
                default: sources.Unconfirmed++; break;
            }
        }
        return sources.Adult > 0 && sources.AllAge > 0 ? sources : null;
    }

    internal StorySelection Group(DialogueLine row) => groups.GetValueOrDefault(row, StorySelection.Unconfirmed);

    internal bool Includes(DialogueLine row, StorySelection selection) => selection switch
    {
        StorySelection.All => true,
        StorySelection.WithAdult => Group(row) is StorySelection.Common or StorySelection.Adult,
        StorySelection.WithAllAge => Group(row) is StorySelection.Common or StorySelection.AllAge,
        _ => Group(row) == selection
    };

    // Evidence only. Identical text in a different position, choice or script never changes
    // a row ID, speaker, voice, translation or order. Never compare across a script boundary.
    internal StorySourceReport Compare(ProjectSession project, CancellationToken token)
    {
        var keys = new Dictionary<(string Kind, string Speaker, string Text, string? Language), int>();
        var voiced = new HashSet<(int Key, string Tracks)>();
        var windows = new HashSet<(int, int, int, int, int, int, int, int)>();
        int same = 0, voices = 0, consecutive = 0, adultChoices = 0, allAgeChoices = 0;
        int adultScripts = Count(StorySelection.Adult);
        int allAgeScripts = Count(StorySelection.AllAge);
        return new(Common, Adult, AllAge, Unconfirmed, same, voices, consecutive,
            adultScripts, allAgeScripts, adultChoices, allAgeChoices);

        int Count(StorySelection group)
        {
            bool reference = group == StorySelection.Adult;
            var scripts = new HashSet<string>(StringComparer.Ordinal);
            var history = new int[8];
            int length = 0;
            string? last = null;
            foreach (var row in project.Lines)
            {
                token.ThrowIfCancellationRequested();
                if (Group(row) != group) { length = 0; continue; }
                if (last != row.SourceScript || row.SourceScript.Length == 0) length = 0;
                last = row.SourceScript;
                if (last.Length != 0) scripts.Add(last);
                if (row.Kind == "choice")
                {
                    if (reference) adultChoices++;
                    else allAgeChoices++;
                }
                var key = (row.Kind, row.Speaker, row.Original, row.OriginalLanguage);
                if (!keys.TryGetValue(key, out int id))
                {
                    if (!reference) { length = 0; continue; }
                    keys.Add(key, id = keys.Count + 1);
                }
                if (!reference) same++;
                if (row.VoicePaths.Count != 0)
                {
                    var tracks = (id, string.Join("\0", row.VoicePaths));
                    if (reference) voiced.Add(tracks);
                    else if (voiced.Contains(tracks)) voices++;
                }
                Array.Copy(history, 1, history, 0, 7);
                history[7] = id;
                if (++length < 8) continue;
                var span = (history[0], history[1], history[2], history[3], history[4], history[5], history[6], history[7]);
                if (reference) windows.Add(span);
                else if (windows.Contains(span)) consecutive++;
            }
            return scripts.Count;
        }
    }
}
