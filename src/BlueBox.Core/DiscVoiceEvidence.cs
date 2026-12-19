namespace BlueBox.Core;

internal sealed class DiscVoiceEvidence(DiscProjectSource source, StaticScenarioEvidence proof, ILookup<string, AssetRecord> assets)
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static DiscVoiceEvidence? Open(ProjectSession parent, string entrance, CancellationToken token)
    {
        string[] segments = entrance.Split('/');
        if (segments.Length > 3 || !segments[^1].StartsWith("disc-", StringComparison.Ordinal)) return null;
        try
        {
            token.ThrowIfCancellationRequested();
            string folder = parent.Root;
            var document = parent.Document;
            foreach (string segment in segments)
            {
                token.ThrowIfCancellationRequested();
                if (!document.AdditionalEntrances.Contains(segment, Names)) return null;
                folder = GameEntrances.ChildFolder(folder, segment);
                string projectFile = SafeFiles.CheckProjectPath(parent.Root, Path.Combine(folder, "bluebox.project.json"));
                document = DataJson.Load<ProjectDocument>(projectFile);
            }
            if (document.Imported || document.DiscSource is not { Prefix.Length: > 0 } disc ||
                !Names.Equals(document.SourceRoot, disc.Image) || parent.Document.OpticalDiscs?.Any(image => Names.Equals(image.Source, disc.Image)) != true)
                return null;
            var index = ProjectMutationGate.ReadAssetIndex(folder, token);
            if (index == null) return null;
            var child = new ProjectSession { Root = folder, Document = document, Assets = index };
            return new(disc, new StaticScenarioEvidence(child, token), index.ToLookup(asset => asset.Id, Names));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.Text.Json.JsonException)
        { return null; }
    }

    internal bool Verify(DialogueLine line, AssetRecord asset)
    {
        if (line.VoiceCall is not { } call || Unprefix(asset.Id) is not { } id || Unprefix(line.SourceScript) is not { } script ||
            Unprefix(call.Script) is not { } caller || assets[id].Take(2).ToArray() is not [var original] ||
            !Names.Equals(original.RawPath, asset.RawPath) || !Names.Equals(original.Sha256, asset.Sha256)) return false;

        var childLine = line.CopyForVoiceBinding();
        childLine.SourceScript = script;
        childLine.VoiceCall = call with { Script = caller };
        return proof.VerifyNativeVoice(childLine, original);
    }

    private string? Unprefix(string id) => id.StartsWith(source.Prefix, StringComparison.OrdinalIgnoreCase) ? id[source.Prefix.Length..] : null;
}
