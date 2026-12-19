namespace BlueBox.Core;

// Counts actual path bindings, including repeated calls on a single line. No decoding or playback claim.
internal sealed class VoiceBindingTally
{
    private readonly HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
    internal int Lines { get; private set; }
    internal int Tracks { get; private set; }
    internal int Distinct => paths.Count;
    internal void Add(DialogueLine row)
    {
        int before = Tracks;
        foreach (string path in row.VoicePaths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            paths.Add(path.Replace('\\', '/'));
            Tracks++;
        }
        if (Tracks > before) Lines++;
    }
}
