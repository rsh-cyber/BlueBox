using System.Text.Json;

namespace BlueBox.Core;

public static class CoExtractionProject
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    internal const string DialogueRelative = "文本/台词与原语音.jsonl";
    private const string ExternalTextSuffix = " 条外部共解文案";

    public static bool HasInstalledCoExtraction(ProjectDocument document) =>
        document.CoExtraction is { } origin && (origin.Origin == "ingest" || origin.Patches.Count > 0);

    internal static bool PreservesExternalText(ProjectDocument document) =>
        document.CoExtraction is { } origin &&
        (origin.Origin == "ingest" || origin.Patches.Any(patch => patch.UpdatedDialogue > 0 || patch.AddedDialogue > 0));

    internal static bool RefreshExternalCoverage(ProjectSession project, bool dialogueChanged = false)
    {
        var document = project.Document;
        if (document.CoExtraction?.Origin != "ingest")
        {
            bool hasNativeSummary = document.TextStatus.Length > 0 && document.TextStatus != ProjectTextService.ParserUnavailableStatus &&
                !document.TextStatus.EndsWith(ExternalTextSuffix, StringComparison.Ordinal);
            if (!(dialogueChanged || PreservesExternalText(document)) ||
                document.KagTextRevision > 0 || document.NativeScenarioRevision > 0 || document.NnnTextRevision > 0 ||
                hasNativeSummary || project.Lines.Any(line => line.ExternalSource == null))
                return false;
        }

        string summary = project.Lines.Count.ToString("N0") + ExternalTextSuffix;
        string textSupport = project.Lines.Count > 0 ? "partial" : "unavailable";
        string voiceSupport = project.Lines.Any(line => line.VoicePaths.Count > 0) ? "partial" : "unavailable";
        bool changed = document.TextStatus != summary || document.TextSupport != textSupport || document.VoiceSupport != voiceSupport ||
            !document.CompletionStages.Any(stage => stage.Name == "文案" && stage.State == textSupport && stage.Description == summary) ||
            !document.CompletionStages.Any(stage => stage.Name == "语音对应" && stage.State == voiceSupport);
        document.TextStatus = summary;
        document.TextSupport = textSupport;
        document.VoiceSupport = voiceSupport;
        return changed;
    }

    internal static void Save(ProjectSession project, CancellationToken token, bool refreshStages = true,
        string? unchangedDialogueHash = null, CoCommitIo? io = null)
    {
        string dialogue = SafeFiles.Child(project.Root, DialogueRelative);
        if (project.Lines.Count > 0 || File.Exists(dialogue))
        {
            ProjectOrganizer.CheckPath(project.Root, dialogue);
            if (unchangedDialogueHash != null)
            {
                // Verify the actual snapshot bytes again at publication, even for same-length edits.
                using var current = File.OpenRead(dialogue);
                if (SafeFiles.HashStream(current, token) != unchangedDialogueHash)
                    throw new IOException("保存时台词索引已变化，无法复用原文件。");
                project.Document.DialogueHash = unchangedDialogueHash;
            }
            else
            {
                io?.Phase(refreshStages ? "dialogue-write" : "final-dialogue-write", project.Lines.Count);
                SafeFiles.WriteReplacement(dialogue, output =>
                {
                    using var writer = new StreamWriter(output, leaveOpen: true);
                    foreach (var line in project.Lines)
                    {
                        token.ThrowIfCancellationRequested();
                        writer.WriteLine(JsonSerializer.Serialize(line, DataJson.LineOptions));
                        io?.Advance();
                    }
                });
                project.Document.DialogueHash = SafeFiles.HashFile(dialogue);
            }
        }
        io?.Phase(refreshStages ? "index-save" : "final-index-save", project.Assets.Count + 1);
        if (refreshStages) ProjectTextService.RefreshStages(project);
        ProjectRepository.WriteAssetIndex(project, io);
        DataJson.Save(project.ProjectFile, project.Document);
        io?.Advance();
    }

    internal static DialogueLine? MakeDialogue(ProjectSession project, ExternalDialogueInput input, string id,
        IReadOnlyDictionary<string, AssetRecord> sources, List<string> warnings, CancellationToken token,
        IDictionary<string, string[]?>? verifiedScripts = null, VoiceProofCache? verifiedVoices = null)
    {
        string help = $"文案 {input.SourceScript}:{input.SourceLine}";
        if (DialogueChecks.Check(input) is { } problem)
            return Reject(problem.Code == "invalid-dialogue-kind"
                ? $"台词类型 '{input.Kind}' 不受支持。{problem.Message}" : problem.Message);
        string original = input.Original!;
        string kind = DialogueChecks.Kind(input);

        string path;
        try
        {
            path = ExternalIntake.Relative(project.Root, SafeFiles.Child(project.Root, input.SourceScript));
        }
        catch (Exception error) when (ExternalIntake.IsInputWarning(error))
        {
            return Reject("脚本路径无效。");
        }

        if (!sources.TryGetValue(path, out var source))
            return Reject($"未找到已登记的源脚本 '{path}'（请确认脚本文件已随本批或先期入库，且 sourceScript 使用登记后的脚本资产 ID 或暂存相对路径）。");
        if (project.Document.CoExtraction?.ScriptMaps?.Any(map => Names.Equals(map.WitnessScript, source.Id)) == true)
            return Reject("映射见证已有独立区段记录，请勿另行追加普通台词。");
        if (source.ExternalReview?.IsMetadata == true) return Reject("引用清单和帧描述不能作为剧情台词来源。");
        if (source.Kind != "script" || source.Error.Length > 0 || source.Sha256.Length != 64)
            return Reject($"目标资产 '{path}' 不是已通过校验的可读脚本资产。");
        string raw = input.RawOriginal ?? original;
        if (SourceIssue(project.Root, source, input.SourceLine, raw, verifiedScripts, token) is { } issue)
            return Reject(issue);

        var row = new DialogueLine
        {
            Id = id, SourceScript = source.Id, SourceLine = input.SourceLine, SourceScope = source.Package,
            Kind = kind, Original = original, RawText = raw,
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
            if (relative == null || !sources.TryGetValue(relative, out var voice) || !BindVoice(project, row, voice, token, verifiedVoices))
            {
                row.VoiceStatus = "missing-reference";
                row.VoiceEvidence = evidence + " · 外部语音路径未通过核验：" + input.VoiceRelativePath;
                warnings.Add(help + "：语音路径不存在、越界或音轨未通过核验。");
            }
        }
        return row;

        DialogueLine? Reject(string reason)
        {
            warnings.Add(help + "：" + reason);
            return null;
        }
    }

    internal static bool VerifySource(string root, AssetRecord source, int line, string original,
        IDictionary<string, string[]?>? cache, CancellationToken token) =>
        SourceIssue(root, source, line, original, cache, token) == null;

    private static string? SourceIssue(string root, AssetRecord source, int line, string original,
        IDictionary<string, string[]?>? cache, CancellationToken token)
    {
        if (line <= 0) return "行号必须大于 0。";
        if (cache == null || !cache.TryGetValue(source.Id, out var verified))
        {
            verified = ReadVerifiedScript(root, source, token);
            if (cache != null) cache[source.Id] = verified;
        }
        if (verified == null) return "源脚本不可读或未通过受支持文本与指纹核验（例如二进制脚本）。";
        if (line > verified.Length) return $"行号超出脚本总行数（1–{verified.Length} 行）。";
        if (!verified[line - 1].Contains(original, StringComparison.Ordinal))
            return $"该行文本不包含所提交的原文（可核验范围 1–{verified.Length} 行）。";
        return null;
    }

    internal static string[]? ReadVerifiedScript(string root, AssetRecord source, CancellationToken token)
    {
        try
        {
            ProjectOrganizer.CheckPath(root, source.RawPath);
            using var file = File.OpenRead(source.RawPath);
            if ((source.DecodedSize <= 0 || source.DecodedSize == file.Length) &&
                Names.Equals(source.Sha256, ScriptAudioProof.Hash(file, token)))
                return source.ExternalMediaFormat == "script-binary" ? null :
                    ExternalMediaProbe.ReadText(file, token)?.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        }
        catch (Exception error) when (ExternalIntake.IsInputWarning(error)) { }
        return null;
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

    // Transaction-local only. A converted preview and its original both form part of the claim.
    internal sealed class VoiceProofCache
    {
        private readonly Dictionary<(string Root, string Id, string Hash, string AudioHash, string Path), string?> paths = [];
        internal int VerificationCount { get; private set; }

        internal string? Resolve(ProjectSession project, AssetRecord asset, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (asset.Kind != "audio" || asset.Error.Length != 0 || asset.Sha256.Length != 64) return null;
            var key = (project.Root, asset.Id, asset.Sha256, AudioFingerprint(asset),
                BrowseProjectIndex.HasConversion(asset) ? asset.PreviewPath : asset.RawPath);
            if (paths.TryGetValue(key, out var result)) return result;
            VerificationCount++;
            return paths[key] = ExternalIntake.AudioFor(project, asset, token);
        }
    }

    internal static bool BindVoice(ProjectSession project, DialogueLine line, AssetRecord asset, CancellationToken token,
        VoiceProofCache? verified = null)
    {
        string? path = verified == null ? ExternalIntake.AudioFor(project, asset, token) : verified.Resolve(project, asset, token);
        if (path == null) return false;
        line.ExternalVoiceAssetId = asset.Id;
        line.ExternalVoiceSha256 = AudioFingerprint(asset);
        line.AdditionalVoiceTracks = null;
        line.VoicePaths = [path];
        line.VoiceCandidatePath = "";
        line.ScriptVoiceCandidateId = null;
        line.CandidateAssetId = null;
        line.VoiceName = asset.Name;
        line.VoiceStatus = "external-reference";
        line.VoiceEvidence = "外部共解 · 已核验项目音轨 · " + asset.Id;
        return true;
    }

    // The v1 intake has only one voice slot. Only the private verified host callback can
    // supply the remaining ordered assets, each checked with the regular preview verifier.
    internal static bool BindTracks(ProjectSession project, DialogueLine line, IReadOnlyList<AssetRecord> tracks,
        CancellationToken token, VoiceProofCache verified)
    {
        if (tracks.Count is < 2 or > 256 || !BindVoice(project, line, tracks[0], token, verified)) return false;
        var additional = new List<ExternalVoiceTrack>(tracks.Count - 1);
        for (int i = 1; i < tracks.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var asset = tracks[i];
            string? path = verified.Resolve(project, asset, token);
            if (path == null) return false;
            additional.Add(new(asset.Id, AudioFingerprint(asset)));
            line.VoicePaths.Add(path);
        }
        line.AdditionalVoiceTracks = additional;
        return true;
    }

    internal static void RecheckExternalClaims(ProjectSession project, bool browse, CancellationToken token,
        bool diagnosis = false, DiagnosticTimings? metrics = null)
    {
        var voices = project.Lines.Where(row => row.ExternalVoiceAssetId != null || row.AdditionalVoiceTracks != null).ToArray();
        foreach (var line in project.Lines.Where(row => row.ExternalSpeaker != null)) UseSpeakerClaim(line);
        if (voices.Length == 0) return;
        var lookup = project.Assets.Where(asset => asset.Kind == "audio").ToLookup(asset => asset.Id, Names);
        var verified = new Dictionary<AssetRecord, string?>();
        // Strict diagnosis can have tens of thousands of independent recordings. Workers only
        // read validated, distinct raw assets. Apply their verdicts in script order below.
        if (diagnosis && !browse && voices.Length >= 64 && Environment.ProcessorCount > 1)
        {
            var pending = new HashSet<AssetRecord>();
            foreach (var row in voices)
            {
                token.ThrowIfCancellationRequested();
                var matches = lookup[row.ExternalVoiceAssetId!];
                if (matches.Count() == 1 && matches.First() is { } item &&
                    item.ExternalMediaFormat is "ogg" or "wav" or "opus" &&
                    !BrowseProjectIndex.HasConversion(item) && MatchesAudioClaim(row, item))
                    pending.Add(item);
            }
            var assets = pending.ToArray();
            var paths = new string?[assets.Length];
            var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) };
            Parallel.For(0, assets.Length, options, i =>
                paths[i] = ExternalIntake.AudioFor(project, assets[i], token, metrics, diagnosis: true));
            for (int i = 0; i < assets.Length; i++) verified.Add(assets[i], paths[i]);
        }
        string? Resolve(string? id, string? digest)
        {
            if (string.IsNullOrEmpty(id)) return null;
            var matches = lookup[id];
            if (matches.Count() != 1 || matches.First() is not { } asset || !MatchesAudioClaim(id, digest, asset))
                return null;
            if (!verified.TryGetValue(asset, out string? path))
                verified[asset] = path = browse ? Available(project.Root, asset) :
                    ExternalIntake.AudioFor(project, asset, token, metrics, diagnosis);
            return path;
        }
        foreach (var line in voices)
        {
            token.ThrowIfCancellationRequested();
            string? first = Resolve(line.ExternalVoiceAssetId, line.ExternalVoiceSha256);
            line.VoicePaths = first == null ? [] : [first];
            if (line.AdditionalVoiceTracks is { } extra)
            {
                if (first == null || extra.Count is 0 or > 255) line.VoicePaths.Clear();
                else foreach (var claim in extra)
                {
                    if (claim == null || Resolve(claim.AssetId, claim.Sha256) is not { } path)
                    {
                        line.VoicePaths.Clear();
                        break;
                    }
                    line.VoicePaths.Add(path);
                }
            }
            line.VoiceCandidatePath = "";
            line.VoiceStatus = line.VoicePaths.Count == 0 ? "missing-reference" : "external-reference";
            line.VoiceProofPending = line.VoicePaths.Count != 0 && browse;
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
        catch (Exception error) when (ExternalIntake.IsInputWarning(error)) { return null; }
    }

    internal static bool MatchesAudioClaim(DialogueLine line, AssetRecord asset) =>
        MatchesAudioClaim(line.ExternalVoiceAssetId, line.ExternalVoiceSha256, asset) ||
        line.AdditionalVoiceTracks?.Any(t => t != null && MatchesAudioClaim(t.AssetId, t.Sha256, asset)) == true;

    private static bool MatchesAudioClaim(string? id, string? digest, AssetRecord asset) =>
        asset.Kind == "audio" && asset.Error.Length == 0 && asset.Sha256.Length == 64 &&
        Names.Equals(id, asset.Id) && digest?.Length == 64 && Names.Equals(digest, AudioFingerprint(asset));

    private static string AudioFingerprint(AssetRecord asset) =>
        BrowseProjectIndex.HasConversion(asset) ? asset.PreviewSha256 : asset.Sha256;

    private static string Evidence(string? note) =>
        string.IsNullOrWhiteSpace(note) ? "外部共解" :
        note.StartsWith("外部共解", StringComparison.Ordinal) ? note : "外部共解 · " + note;
}
