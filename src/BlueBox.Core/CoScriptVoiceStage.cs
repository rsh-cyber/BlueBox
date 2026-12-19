using System.Diagnostics;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed class CoHxScriptVoiceSummary
{
    [JsonInclude] public string Status { get; internal set; } = "verified";
    public string Manifest { get; init; } = "co-script-voice-manifest.jsonl";
    public string Summary { get; init; } = "co-script-voice-summary.json";
    [JsonInclude] public bool SampleLimited { get; internal set; }
    [JsonInclude] public int PsbScenarios { get; internal set; }
    [JsonInclude] public int ScenarioCatalogs { get; internal set; }
    [JsonInclude] public int MotionContainers { get; internal set; }
    [JsonInclude] public int KagScripts { get; internal set; }
    [JsonInclude] public int TjsCandidates { get; internal set; }
    [JsonInclude] public int UnknownScriptCandidates { get; internal set; }
    [JsonInclude] public int SkippedRows { get; internal set; }
    [JsonInclude] public int MainDialogueCount { get; internal set; }
    [JsonInclude] public int PatchDialogueCount { get; internal set; }
    [JsonInclude] public int ExternalDialogueCount { get; internal set; }
    [JsonInclude] public int ChoiceCount { get; internal set; }
    [JsonInclude] public int SystemOrTestCount { get; internal set; }
    [JsonInclude] public int MultilingualRows { get; internal set; }
    [JsonInclude] public int VariantCount { get; internal set; }
    [JsonInclude] public int LocatedLines { get; internal set; }
    [JsonInclude] public int NamedLineCount { get; internal set; }
    [JsonInclude] public int SpeakerCount { get; internal set; }
    [JsonInclude] public Dictionary<string, int> Speakers { get; internal set; } = [];
    [JsonInclude] public int VoiceReferences { get; internal set; }
    [JsonInclude] public int VoiceStemCount { get; internal set; }
    public int TotalVoiceStems => VoiceStemCount;
    [JsonInclude] public int ExtractedCount { get; internal set; }
    [JsonInclude] public int ReusedCount { get; internal set; }
    [JsonInclude] public int RemainingVoiceStems { get; internal set; }
    [JsonInclude] public int MinimumVoiceBatch { get; internal set; }
    [JsonInclude] public int UnmatchedVoiceStems { get; internal set; }
    public bool HasMoreVoices => RemainingVoiceStems > 0;
    [JsonInclude] public int ReusedAudioFiles { get; internal set; }
    [JsonInclude] public int VerifiedPlayable { get; internal set; }
    [JsonInclude] public int BoundTracks { get; internal set; }
    [JsonInclude] public int DistinctBoundTracks { get; internal set; }
    public string PlaybackVerification => "not-measured";
    public int TotalBodyLines => MainDialogueCount + PatchDialogueCount + ExternalDialogueCount;
    public string ScriptScope => SampleLimited ? "sample" : "verified-inputs-only";
    public string NarrativeEvidence => TotalBodyLines == 0
        ? UnknownScriptCandidates + TjsCandidates + PsbScenarios + KagScripts + ChoiceCount > 0
            ? "no-body-confirmed" : "not-applicable"
        : SpeakerCount == 0 || NamedLineCount == 0 ? "speaker-unresolved" : "body-and-speakers";
    public string? BindingWarning => VoiceReferences > 0 && VerifiedAudioFiles > 0 && BoundLines == 0
        ? "已验音频尚未与任何台词关联。请核对来源、语音包范围及未匹配引用，不能按已完成配音处理。" : null;
    [JsonInclude] public int BoundLines { get; internal set; }
    [JsonInclude] public int MixedCandidateLines { get; internal set; }
    [JsonInclude] public int VerifiedAudioFiles { get; internal set; }
    [JsonInclude] public int MissingReference { get; internal set; }
    [JsonInclude] public int DynamicCall { get; internal set; }
    [JsonInclude] public int EffectCandidate { get; internal set; }
    [JsonInclude] public int AmbiguousReference { get; internal set; }
    [JsonInclude] public int AudioDecodeFailed { get; internal set; }
    [JsonInclude] public int FailedAudioFiles { get; internal set; }
    [JsonInclude] public Dictionary<string, int> AudioFailureReasons { get; internal set; } = [];
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CoAuditMetrics? Metrics { get; internal set; }
    [JsonInclude] public Dictionary<string, int> AudioFormats { get; internal set; } = [];
    [JsonInclude] public CoScriptArchiveSummary[] ScriptArchives { get; internal set; } = [];
    [JsonInclude] public CoScriptComparison? Comparison { get; internal set; }
    [JsonInclude] public CoExternalScriptComparison? ExternalComparison { get; internal set; }
}

public sealed record CoAuditMetrics(long ScriptMilliseconds, long AudioMilliseconds, long BindingMilliseconds,
    int AudioChecks, int CacheHits)
{
    public int OpusBatches { get; init; }
    public int OpusConfirmedTracks { get; init; }
    public int OverlapBatches { get; init; }
    public int BatchConfirmedTracks { get; init; }
    public int IndividualRechecks { get; init; }
}

public sealed record CoScriptComparison(int MainKanaRows, int PatchKanaRows, int MainHanRows, int PatchHanRows,
    int UniqueVoicePairs, int ChangedTextPairs, int ChangedSpeakerPairs, int MatchingScopePairs);

public sealed record CoExternalScriptComparison(int MainKanaRows, int ExternalKanaRows, int MainHanRows, int ExternalHanRows,
    int UniqueVoicePairs, int ChangedTextPairs, int ChangedSpeakerPairs, int MatchingScopePairs);

public sealed record CoScriptArchiveSummary(string Archive, int Scripts, int Body, int Choices, int Named,
    int Variants, int SkippedRows, int VoiceReferences)
{
    public string SourceLayer => CoScriptVoiceStage.LayerFor(Archive);
}

internal sealed record CoScriptVoiceResult(CoHxScriptVoiceSummary Summary, DialogueLine[] Lines,
    string[] VoiceStems, string[] ScriptPaths, string[] PlayablePaths)
{
    internal CoVoiceAudioProof[] Audio { get; init; } = [];
    internal CoScriptProof[] Scripts { get; init; } = [];
    internal string[] VoiceMounts { get; init; } = [];
}

internal sealed record CoScriptProof(string RelativePath, string Archive, string Sha256, string Format,
    int Body = 0, int Choices = 0, int Named = 0, int Variants = 0, int SkippedRows = 0, bool Patch = false,
    int VoiceReferences = 0)
{
    public string SourceLayer => CoScriptVoiceStage.LayerFor(Archive);
}

/// <summary>Runs only over the host's task-scoped receipt list. No journal or directory participates in discovery.</summary>
internal static partial class CoScriptVoiceStage
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    internal static string LayerFor(string archive)
    {
        string stem = Path.GetFileNameWithoutExtension(archive).ToLowerInvariant();
        // Provenance only. A package name does not establish the language of its contents.
        if (stem is "unencrypted" or "language" or "localization" or "translation" or "lang" ||
            stem.StartsWith("lang_", StringComparison.Ordinal) || stem.StartsWith("language_", StringComparison.Ordinal))
            return "external";
        return stem.StartsWith("patch", StringComparison.Ordinal) && stem.AsSpan(5).IndexOfAnyExceptInRange('0', '9') < 0
            ? "patch" : "main";
    }

    private static FileStream Open(string root, CoHxReceipt row, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (row.Status != "verified" || !Xp3HxNameResolver.IsSafePath(row.RelativePath))
            throw new InvalidDataException("no-verified-input");
        var file = File.OpenRead(SafeFiles.CheckProjectPath(root, SafeFiles.Child(root, "extract/" + row.RelativePath)));
        try
        {
            if (file.Length != row.Bytes || SafeFiles.HashStream(file, token) != row.Sha256)
                throw new InvalidDataException("input-changed");
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal static bool IsPimg(string root, CoHxReceipt row, CancellationToken token)
    {
        using var file = Open(root, row, token);
        return IsPimg(file, token);
    }

    private static bool IsPimg(Stream file, CancellationToken token)
    {
        try { PsbPimgComposition.Read(file, token); return true; }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException or EndOfStreamException)
        { return false; }
    }

    internal sealed class AudioCache
    {
        private readonly Dictionary<string, (long Length, CoVoiceAudioProof Proof)> proofs = new(Names);

        // Caller has just hashed the same open handle. File name, timestamps or size alone
        // cannot authenticate a previous decode. Never cache a transient decoder failure.
        internal CoVoiceAudioProof Verify(Stream file, CoHxReceipt row, CoHxScriptVoiceSummary summary,
            CancellationToken token, bool deferOverlap = false)
        {
            if (proofs.TryGetValue(row.RelativePath, out var old) && old.Length == row.Bytes &&
                old.Proof.Sha256 == row.Sha256)
            {
                summary.ReusedAudioFiles++;
                return old.Proof;
            }
            var proof = Audio(file, row, token, deferOverlap);
            Remember(row, proof);
            return proof;
        }

        internal void Remember(CoHxReceipt row, CoVoiceAudioProof proof)
        {
            if (proof.Status == "verified-playable") proofs[row.RelativePath] = (row.Bytes, proof);
            else proofs.Remove(row.RelativePath);
        }
    }

    internal static CoScriptVoiceResult Audit(string root, IReadOnlyList<CoHxReceipt> inputs, int? maxScripts,
        int? maxVoices, CancellationToken token, bool publish = true, AudioCache? cache = null,
        CoHxExtractSummary? lookup = null, VoiceNames? voiceNames = null, Action<CoStepProgress>? progress = null)
    {
        try { return Run(root, inputs, maxScripts, maxVoices, token, publish, cache, lookup, voiceNames, progress); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        { throw new InvalidDataException("input-changed"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new InvalidDataException("io-error"); }
    }

    private static CoScriptVoiceResult Run(string root, IReadOnlyList<CoHxReceipt> inputs, int? maxScripts,
        int? maxVoices, CancellationToken token, bool publish, AudioCache? cache, CoHxExtractSummary? lookup,
        VoiceNames? voiceNames, Action<CoStepProgress>? progress)
    {
        token.ThrowIfCancellationRequested();
        if (maxScripts < 0 || maxVoices < 0 || inputs.Count > 200000) throw new InvalidDataException("audit-limit");
        var timer = Stopwatch.StartNew();
        bool referencesOnly = maxVoices == 0 && !publish;
        var summary = new CoHxScriptVoiceSummary();
        var scripts = new List<CoScriptProof>();
        var voiceMounts = new HashSet<string>(Names);
        var pendingAudio = new List<(CoHxReceipt Row, string Logical)>();
        var audio = new List<CoVoiceAudioProof>();
        var voiceIndex = new Dictionary<string, HashSet<CoVoiceAudioProof>>(Names);
        var lines = new List<DialogueLine>();
        var staged = new HashSet<string>(Names);
        var kag = new List<(AssetRecord Asset, string Text, string Encoding)>();
        long charsLeft = 128L << 20, kagLeft = 48L << 20;
        int read = 0;

        void Record(AssetRecord asset, string format, List<DialogueLine> entries, int skipped)
        {
            if (entries.Count > 250000 - lines.Count) throw new InvalidDataException("dialogue-limit");
            string layer = LayerFor(asset.Package);
            bool patch = layer == "patch";
            string role = KirikiriAssets.TextRole(asset.Name, entries);
            int body = 0, choices = 0, named = 0, variants = 0, references = 0;
            foreach (var line in entries)
            {
                token.ThrowIfCancellationRequested();
                if (line.SourceScript != asset.Id || line.SourceLine <= 0 || line.SourceScope.Length == 0 ||
                    line.ScriptOffset < 0 || string.IsNullOrWhiteSpace(line.Original) || !ScriptWitnessAudit.ValidReading(line))
                    throw new InvalidDataException("script-witness-mismatch");
                if (role != "script-text") line.Kind = role;
                line.SourceLayer = layer;
                if (!string.IsNullOrWhiteSpace(line.VoiceName)) references += 1 + line.VoiceName.Count(c => c == '、');
                charsLeft -= line.Original.Length + line.Speaker.Length + line.VoiceName.Length;
                if (line.ScriptVariants is { Count: > 0 } slots)
                {
                    summary.MultilingualRows++;
                    foreach (var slot in slots)
                    {
                        charsLeft -= slot.Text.Length + slot.Speaker.Length;
                        if (!string.IsNullOrWhiteSpace(slot.Text)) variants++;
                    }
                }
                if (charsLeft < 0) throw new InvalidDataException("dialogue-limit");
                if (line.Kind == "choice") choices++;
                else if (!line.IsStoryText) summary.SystemOrTestCount++;
                else if (DialogueLineCounts.IsBody(line))
                {
                    body++;
                    if (!string.IsNullOrWhiteSpace(line.Speaker)) named++;
                    line.PatchOnly = patch;
                }
                else throw new InvalidDataException("script-witness-mismatch");
            }
            summary.LocatedLines += entries.Count;
            summary.VariantCount += variants;
            summary.ChoiceCount += choices;
            summary.NamedLineCount += named;
            summary.SkippedRows += skipped;
            if (patch) summary.PatchDialogueCount += body;
            else if (layer == "external") summary.ExternalDialogueCount += body;
            else summary.MainDialogueCount += body;
            lines.AddRange(entries);
            scripts.Add(new(asset.Id, asset.Package, asset.Sha256, format, body, choices, named, variants, skipped, patch, references));
        }

        void ReportScripts(int count) => progress?.Invoke(new(referencesOnly ? "script-lookup" : CoHxPlan.Audit)
        {
            CompletedItems = count, TotalItems = inputs.Count, LastProgressAtUtc = DateTimeOffset.UtcNow
        });
        Span<byte> prefix = stackalloc byte[64];
        foreach (var row in inputs)
        {
            token.ThrowIfCancellationRequested();
            if ((staged.Count & 63) == 0) ReportScripts(staged.Count);
            if (!staged.Add(row.RelativePath.Replace('\\', '/'))) throw new InvalidDataException("ambiguous-input");
            string? matched = voiceNames?.Get(row.Identity);
            string path = row.RelativePath, logical = matched ??
                (row.Collision && row.OriginalResolvedPath.Length > 0 ? row.OriginalResolvedPath : path);
            string ext = Path.GetExtension(logical).ToLowerInvariant();
            // Queue by candidate, not by eventual decode success. The exact denominator includes
            // extensionless audio discovered below. Every queued track is opened and hashed before use.
            bool namedAudio = matched != null || ext is ".wav" or ".ogg" or ".opus" or ".flac";
            if (namedAudio && !referencesOnly)
            {
                pendingAudio.Add((row, logical));
                continue;
            }
            using var file = Open(root, row, token);
            var header = prefix[..file.ReadAtLeast(prefix, prefix.Length, false)];
            file.Position = 0;
            if (namedAudio || header.StartsWith("OggS"u8) || header.StartsWith("fLaC"u8) ||
                header.StartsWith("RIFF"u8) && header.Length >= 12 && header[8..].StartsWith("WAVE"u8))
            {
                if (!referencesOnly) pendingAudio.Add((row, logical));
                continue;
            }
            bool psb = header.StartsWith("PSB\0"u8) || header.StartsWith("mdf\0"u8) || Lz4Frame.HasMarker(header);
            bool tjs = ext == ".tjs" || header.StartsWith("TJS2"u8);
            if (ext == ".mtn")
            {
                summary.MotionContainers++;
                scripts.Add(new(path, row.Identity.Archive, row.Sha256, "motion-container"));
                continue;
            }
            if (!psb && !tjs && ext is not (".ks" or ".scn" or ".psb" or ".txt" or ".bin" or ".tjs2") &&
                row.Magic is not ("UTF-8" or "UTF-16LE" or "UTF-16BE" or "KirikiriText" or "unknown")) continue;
            if (ext == ".csv" || !psb && !tjs && KirikiriSoundLoop.Candidate(header) &&
                KirikiriSoundLoop.Matches(file, ext == ".sli", token)) continue;
            if (psb && ext == ".pimg" && IsPimg(file, token)) continue;

            var asset = new AssetRecord { Id = path, Name = logical, Package = row.Identity.Archive,
                Kind = "script", Sha256 = row.Sha256, RawPath = file.Name };
            if (tjs || ext == ".tjs2")
            {
                scripts.Add(new(path, asset.Package, row.Sha256, header.StartsWith("TJS2"u8) ? "tjs-bytecode" : "tjs-source"));
                summary.TjsCandidates++;
                continue;
            }
            if (read >= maxScripts) { summary.SampleLimited = true; continue; }
            if (psb ? file.Length <= PsbScenario.MaxBytes :
                file.Length <= KagScript.AnonymousLimit && (ext is ".ks" or ".txt" ||
                    row.Magic is "KirikiriText" or "UTF-8" or "UTF-16LE" or "UTF-16BE"))
            {
                byte[] data = new byte[(int)file.Length];
                file.ReadExactly(data);
                try
                {
                    if (psb)
                    {
                        var parsed = PsbScenario.ReadStage(asset, data, token);
                        if (parsed.Catalog)
                        {
                            summary.ScenarioCatalogs++;
                            scripts.Add(new(path, asset.Package, row.Sha256, "psb-catalog"));
                            continue;
                        }
                        Record(asset, "psb-scenario", parsed.Lines, parsed.Skipped);
                        summary.PsbScenarios++;
                        read++;
                        continue;
                    }
                    string decoded = KagScript.Decode(data, out string encoding);
                    CollectVoiceMounts(decoded, voiceMounts, token);
                    if (ext == ".ks" || KagScript.TryAnonymous(decoded, token, out decoded))
                    {
                        if ((kagLeft -= decoded.Length) < 0) throw new InvalidDataException("dialogue-limit");
                        kag.Add((asset, decoded, encoding));
                        read++;
                        continue;
                    }
                }
                catch (Exception e) when (e is ArgumentException or OverflowException ||
                    e is InvalidDataException && e.Message is not ("dialogue-limit" or "script-witness-mismatch"))
                { /* Preserve unparsed originals and account for them below. */ }
            }
            file.Position = 0;
            if (psb && IsPimg(file, token)) continue;
            scripts.Add(new(path, asset.Package, row.Sha256, "unknown-script"));
            summary.UnknownScriptCandidates++;
        }

        foreach (var (asset, rows) in KagScript.ReadStage(kag, root, token))
        {
            Record(asset, "kag", rows, 0);
            summary.KagScripts++;
        }
        ReportScripts(staged.Count);
        if (!referencesOnly && voiceNames != null && lines.Count > 0)
        {
            voiceNames.ResolveFull(inputs, lines, voiceMounts, token);
            // Hash-confirmed audio with a damaged or unknown header must receive the same
            // rejection on first audit and after a restart. Never take over a parsed script.
            var queued = pendingAudio.Select(p => p.Row.RelativePath).ToHashSet(Names);
            var parsed = scripts.Where(p => p.Format != "unknown-script").Select(p => p.RelativePath).ToHashSet(Names);
            foreach (var row in inputs)
                if (!parsed.Contains(row.RelativePath) && voiceNames.Get(row.Identity) is { } alias &&
                    queued.Add(row.RelativePath)) pendingAudio.Add((row, alias));
            summary.UnknownScriptCandidates -= scripts.RemoveAll(s => s.Format == "unknown-script" && queued.Contains(s.RelativePath));
        }
        long scriptMs = timer.ElapsedMilliseconds;
        timer.Restart();
        void ReportAudio() => progress?.Invoke(new("audio-verify")
        {
            CompletedItems = audio.Count, TotalItems = pendingAudio.Count,
            ReusedItems = summary.ReusedAudioFiles, LastProgressAtUtc = DateTimeOffset.UtcNow
        });
        if (pendingAudio.Count != 0) ReportAudio();
        var batches = new OverlapMetrics();
        foreach (var (row, logical, proof) in VerifiedPageAudio(root, pendingAudio, summary, cache, batches, token))
        {
            audio.Add(proof);
            if (proof.Status == "verified-playable")
            {
                summary.VerifiedAudioFiles++;
                summary.AudioFormats[proof.Format] = summary.AudioFormats.GetValueOrDefault(proof.Format) + 1;
            }
            else
            {
                summary.FailedAudioFiles++;
                var reason = proof.FailureReason ?? "decode-failed";
                summary.AudioFailureReasons[reason] = summary.AudioFailureReasons.GetValueOrDefault(reason) + 1;
            }
            AddTrack(voiceIndex, voiceNames?.Get(row.Identity) ?? logical, proof);
            ReportAudio();
        }
        long audioMs = timer.ElapsedMilliseconds;
        timer.Restart();
        var speakers = lines.Where(l => l.IsStoryText && l.Kind != "choice" && !string.IsNullOrWhiteSpace(l.Speaker))
            .GroupBy(l => l.Speaker).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).ToArray();
        summary.SpeakerCount = speakers.Length;
        summary.ScriptArchives = scripts.Where(s => s.Format is "kag" or "psb-scenario")
            .GroupBy(s => Path.GetFileName(s.Archive.Replace('\\', '/')), Names)
            .Where(g => g.Key.Length <= 255 && Xp3HxNameResolver.IsSafePath(g.Key)).Take(64)
            .Select(g => new CoScriptArchiveSummary(g.Key, g.Count(), g.Sum(s => s.Body), g.Sum(s => s.Choices),
                g.Sum(s => s.Named), g.Sum(s => s.Variants), g.Sum(s => s.SkippedRows), g.Sum(s => s.VoiceReferences)))
            .ToArray();
        summary.Speakers = speakers.Where(g => g.Key.Length <= 64 && !g.Key.Any(char.IsControl) &&
            g.Key.IndexOfAny(['/', '\\', ':']) < 0).Take(12).ToDictionary(g => g.Key, g => g.Count());
        var stems = Bind(lines, voiceIndex, summary, token, voiceNames);
        summary.ExtractedCount = lookup?.ExtractedCount ?? 0;
        summary.ReusedCount = lookup?.ReusedCount ?? 0;
        summary.RemainingVoiceStems = lookup?.RemainingVoiceStems ?? 0;
        summary.MinimumVoiceBatch = lookup?.MinimumVoiceBatch ?? 0;
        // A pending targeted page already located later tracks. Once complete, count
        // the merged verified index (including tracks from other packages).
        summary.UnmatchedVoiceStems = lookup is { HasMoreVoices: true } ? lookup.UnmatchedVoiceStems :
            stems.Count(stem => !voiceIndex.ContainsKey(stem));
        summary.Comparison = CompareSources(lines, "patch", token);
        if (summary.ExternalDialogueCount > 0)
        {
            var comparison = CompareSources(lines, "external", token);
            summary.ExternalComparison = new(comparison.MainKanaRows, comparison.PatchKanaRows,
                comparison.MainHanRows, comparison.PatchHanRows, comparison.UniqueVoicePairs,
                comparison.ChangedTextPairs, comparison.ChangedSpeakerPairs, comparison.MatchingScopePairs);
        }
        var counts = DialogueLineCounts.From(lines, token);
        if (counts.BodyLines != summary.MainDialogueCount + summary.ExternalDialogueCount ||
            counts.PatchOnlyLines != summary.PatchDialogueCount ||
            counts.ChoiceLines != summary.ChoiceCount || counts.UnclassifiedLines != 0 ||
            counts.BodyLines + counts.PatchOnlyLines == 0 && (counts.ChoiceLines > 0 || summary.SkippedRows > 0))
            summary.Status = "script-body-missing";
        var result = new CoScriptVoiceResult(summary, lines.ToArray(), stems,
            scripts.Where(s => s.Format is "kag" or "psb-scenario").Select(s => s.RelativePath).ToArray(),
            audio.Where(a => a.Status == "verified-playable").Select(a => a.RelativePath).ToArray())
            { Audio = audio.ToArray(), Scripts = scripts.ToArray(), VoiceMounts = voiceMounts.ToArray() };
        var metrics = new CoAuditMetrics(scriptMs, audioMs, timer.ElapsedMilliseconds, audio.Count, summary.ReusedAudioFiles)
        {
            OpusBatches = batches.OpusBatches, OpusConfirmedTracks = batches.OpusTracks,
            OverlapBatches = batches.Launched, BatchConfirmedTracks = batches.Confirmed, IndividualRechecks = batches.Fallback
        };
        if (publish) Publish(root, result, metrics, token);
        else summary.Metrics = metrics;
        return result;
    }
}
