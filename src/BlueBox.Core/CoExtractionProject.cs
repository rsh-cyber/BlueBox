using System.Text.Json;

namespace BlueBox.Core;

public static class CoExtractionProject
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    internal const string DialogueRelative = "文本/台词与原语音.jsonl";

    public static bool HasInstalledCoExtraction(ProjectDocument document) =>
        document.CoExtraction is { } origin && (origin.Origin == "ingest" || origin.Patches.Count > 0);

    internal static bool PreservesExternalText(ProjectDocument document) =>
        document.CoExtraction is { } origin &&
        (origin.Origin == "ingest" || origin.Patches.Any(patch => patch.UpdatedDialogue > 0 || patch.AddedDialogue > 0));

    internal static void Save(ProjectSession project, CancellationToken token, bool refreshStages = true)
    {
        string dialogue = SafeFiles.Child(project.Root, DialogueRelative);
        if (project.Lines.Count > 0 || File.Exists(dialogue))
        {
            ProjectOrganizer.CheckPath(project.Root, dialogue);
            SafeFiles.WriteReplacement(dialogue, output =>
            {
                using var writer = new StreamWriter(output, leaveOpen: true);
                foreach (var line in project.Lines)
                {
                    token.ThrowIfCancellationRequested();
                    writer.WriteLine(JsonSerializer.Serialize(line, DataJson.LineOptions));
                }
            });
            project.Document.DialogueHash = SafeFiles.HashFile(dialogue);
        }
        if (refreshStages) ProjectTextService.RefreshStages(project);
        ProjectRepository.WriteAssetIndex(project);
        DataJson.Save(project.ProjectFile, project.Document);
    }

    internal static DialogueLine? MakeDialogue(ProjectSession project, ExternalDialogueInput input, string id,
        IReadOnlyDictionary<string, AssetRecord> sources, List<string> warnings, CancellationToken token,
        IDictionary<string, string[]?>? verifiedScripts = null)
    {
        string help = $"文案 {input.SourceScript}:{input.SourceLine}";
        string path;
        try
        {
            path = ExternalIntake.Relative(project.Root, SafeFiles.Child(project.Root, input.SourceScript));
        }
        catch (Exception error) when (ExternalIntake.IsInputFailure(error))
        {
            warnings.Add(help + "：脚本路径无效。");
            return null;
        }

        string kind = input.Kind ?? (string.IsNullOrWhiteSpace(input.Speaker) ? "narration" : "dialogue");
        if (input.SourceLine <= 0 || string.IsNullOrWhiteSpace(input.Original) ||
            kind is not ("narration" or "dialogue" or "script-text" or "system-text" or "test-text" or "credits-text" or "technical-text") ||
            !sources.TryGetValue(path, out var source) || source.Kind != "script" || source.Sha256.Length != 64 ||
            source.Error.Length > 0 || !VerifySource(project.Root, source, input.SourceLine, input.Original, verifiedScripts, token))
        {
            warnings.Add(help + "：源脚本、行号、文案内容或类型未通过核验。");
            return null;
        }

        var row = new DialogueLine
        {
            Id = id, SourceScript = source.Id, SourceLine = input.SourceLine, SourceScope = source.Package,
            Kind = kind, Original = input.Original, RawText = input.Original,
            ExternalSource = new(source.Id, source.Sha256, input.Evidence)
        };
        string evidence = Evidence(input.Evidence);
        ApplySpeaker(row, input.Speaker ?? "", evidence);
        if (input.Translation is { Length: > 0 } translation) ApplyTranslation(row, translation, evidence);
        if (!string.IsNullOrEmpty(input.VoiceRelativePath))
        {
            string? relative = null;
            try { relative = ExternalIntake.Relative(project.Root, SafeFiles.Child(project.Root, input.VoiceRelativePath)); }
            catch (InvalidDataException) { }
            if (relative == null || !sources.TryGetValue(relative, out var voice) || !BindVoice(project, row, voice, token))
            {
                row.VoiceStatus = "missing-reference";
                row.VoiceEvidence = evidence + " · 外部语音路径未通过核验：" + input.VoiceRelativePath;
                warnings.Add(help + "：语音路径不存在、越界或音轨未通过核验。");
            }
        }
        return row;
    }

    private static bool VerifySource(string root, AssetRecord source, int line, string original,
        IDictionary<string, string[]?>? cache, CancellationToken token)
    {
        if (cache == null || !cache.TryGetValue(source.Id, out var verified))
        {
            verified = null;
            try
            {
                ProjectOrganizer.CheckPath(root, source.RawPath);
                using var file = File.OpenRead(source.RawPath);
                if ((source.DecodedSize <= 0 || source.DecodedSize == file.Length) &&
                    Names.Equals(source.Sha256, ScriptAudioProof.Hash(file, token)))
                    verified = source.ExternalMediaFormat == "script-binary" ? null :
                        ExternalMediaProbe.ReadText(file, token)?.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            }
            catch (Exception error) when (ExternalIntake.IsInputFailure(error)) { }
            if (cache != null) cache[source.Id] = verified;
        }
        return verified != null && line <= verified.Length && verified[line - 1].Contains(original, StringComparison.Ordinal);
    }

    internal static void ApplySpeaker(DialogueLine line, string speaker, string evidence)
    {
        line.ExternalSpeaker = new(speaker, Evidence(evidence));
        UseSpeakerClaim(line);
    }

    private static void UseSpeakerClaim(DialogueLine line)
    {
        if (line.ExternalSpeaker is not {} claim) return;
        line.Speaker = claim.Speaker;
        line.SpeakerBindingStatus = claim.Speaker.Length == 0 ? "narrator" : "named";
        line.SpeakerEvidence = claim.Evidence;
        line.DefaultSpeaker = "";
    }

    internal static void ApplyTranslation(DialogueLine line, string translation, string evidence)
    {
        line.Translation = translation;
        var readings = line.PatchReadings ??= [];
        if (readings.Any(reading => reading.Text == translation && reading.Speaker == line.Speaker && reading.Evidence == Evidence(evidence))) return;
        readings.Insert(0, new(translation, line.Speaker, line.SourceScript, "外部共解", line.SourceLine, Evidence(evidence)));
    }

    internal static bool BindVoice(ProjectSession project, DialogueLine line, AssetRecord asset, CancellationToken token)
    {
        string? path = ExternalIntake.AudioFor(project, asset, token);
        if (path == null) return false;
        line.ExternalVoiceAssetId = asset.Id;
        line.ExternalVoiceSha256 = AudioFingerprint(asset);
        line.VoicePaths = [path];
        line.VoiceCandidatePath = "";
        line.ScriptVoiceCandidateId = null;
        line.CandidateAssetId = null;
        line.VoiceName = asset.Name;
        line.VoiceStatus = "external-reference";
        line.VoiceEvidence = "外部共解 · 已核验项目音轨 · " + asset.Id;
        return true;
    }

    internal static void RecheckExternalClaims(ProjectSession project, bool browse, CancellationToken token)
    {
        var voices = project.Lines.Where(row => row.ExternalVoiceAssetId != null).ToArray();
        foreach (var line in project.Lines.Where(row => row.ExternalSpeaker != null)) UseSpeakerClaim(line);
        if (voices.Length == 0) return;
        var lookup = project.Assets.Where(asset => asset.Kind == "audio").ToLookup(asset => asset.Id, Names);
        var verified = new Dictionary<AssetRecord, string?>();
        foreach (var line in voices)
        {
            token.ThrowIfCancellationRequested();
            var matches = lookup[line.ExternalVoiceAssetId!].Take(2).ToArray();
            var asset = matches.Length == 1 ? matches[0] : null;
            string? path = null;
            if (asset != null && MatchesAudioClaim(line, asset))
            {
                if (!verified.TryGetValue(asset, out path))
                    verified[asset] = path = browse ? Available(project.Root, asset) : ExternalIntake.AudioFor(project, asset, token);
            }
            line.VoiceCandidatePath = "";
            line.VoicePaths = path == null ? [] : [path];
            line.VoiceStatus = path == null ? "missing-reference" : "external-reference";
            line.VoiceProofPending = path != null && browse;
        }
        project.Document.VoiceLinks = project.Lines.Count(line => line.VoicePaths.Count > 0);
    }

    private static string? Available(string root, AssetRecord asset)
    {
        string selected = BrowseProjectIndex.HasConversion(asset) ? asset.PreviewPath : asset.RawPath;
        try
        {
            ProjectOrganizer.CheckPath(root, asset.RawPath);
            ProjectOrganizer.CheckPath(root, selected);
            return File.Exists(asset.RawPath) && File.Exists(selected) ? selected : null;
        }
        catch (Exception error) when (ExternalIntake.IsInputFailure(error)) { return null; }
    }

    internal static bool MatchesAudioClaim(DialogueLine line, AssetRecord asset) =>
        asset.Kind == "audio" && asset.Error.Length == 0 && asset.Sha256.Length == 64 &&
        Names.Equals(line.ExternalVoiceAssetId, asset.Id) && line.ExternalVoiceSha256?.Length == 64 &&
        Names.Equals(line.ExternalVoiceSha256, AudioFingerprint(asset));

    private static string AudioFingerprint(AssetRecord asset) =>
        BrowseProjectIndex.HasConversion(asset) ? asset.PreviewSha256 : asset.Sha256;

    private static string Evidence(string? note) =>
        string.IsNullOrWhiteSpace(note) ? "外部共解" :
        note.StartsWith("外部共解", StringComparison.Ordinal) ? note : "外部共解 · " + note;
}
