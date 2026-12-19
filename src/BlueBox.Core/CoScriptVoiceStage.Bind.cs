using System.Text.Json;

namespace BlueBox.Core;

internal static partial class CoScriptVoiceStage
{
    // Compare only references seen exactly once on each side. Script names may be anonymous and
    // localization may reorder records. Never use these statistical pairs as a translation mapping.
    private static CoScriptComparison CompareSources(List<DialogueLine> lines, string secondaryLayer, CancellationToken token)
    {
        var originals = new Dictionary<string, DialogueLine?>(Names);
        var patches = new Dictionary<string, DialogueLine?>(Names);
        int mainKana = 0, patchKana = 0, mainHan = 0, patchHan = 0;
        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            if (!line.IsStoryText || line.Kind == "choice" ||
                line.SourceLayer != "main" && line.SourceLayer != secondaryLayer) continue;
            bool kana = line.Original.AsSpan().IndexOfAnyInRange('\u3041', '\u30ff') >= 0;
            bool han = line.Original.AsSpan().IndexOfAnyInRange('\u4e00', '\u9fff') >= 0;
            if (line.SourceLayer == secondaryLayer) { if (kana) patchKana++; if (han) patchHan++; }
            else { if (kana) mainKana++; if (han) mainHan++; }
            if (line.VoiceName.Length == 0 || line.VoiceName.Contains('、') || line.VoiceStatus == "dynamic-call") continue;
            var table = line.SourceLayer == secondaryLayer ? patches : originals;
            if (!table.TryAdd(line.VoiceName, line)) table[line.VoiceName] = null;
        }
        int pairs = 0, texts = 0, speakers = 0, scopes = 0;
        foreach (var (voice, original) in originals)
        {
            token.ThrowIfCancellationRequested();
            if (original == null || !patches.TryGetValue(voice, out var patch) || patch == null) continue;
            pairs++;
            if (original.Original != patch.Original) texts++;
            if (original.Speaker != patch.Speaker) speakers++;
            if (original.SourceScope == patch.SourceScope) scopes++;
        }
        return new(mainKana, patchKana, mainHan, patchHan, pairs, texts, speakers, scopes);
    }

    // Read literal mount declarations from already verified text. A directory is a hash
    // candidate only. Never evaluate scripts, enumerate paths or infer names from a speaker.
    private static void CollectVoiceMounts(string text, HashSet<string> mounts, CancellationToken token)
    {
        if (mounts.Count >= 128 || !text.Contains("voice/", StringComparison.OrdinalIgnoreCase)) return;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            token.ThrowIfCancellationRequested();
            var entry = line.Trim();
            if (entry.EndsWith(",")) entry = entry[..^1].TrimEnd();
            if (entry.Length is < 9 or > 104 || entry[0] is not ('"' or '\'') || entry[^1] != entry[0] ||
                !entry[1..].StartsWith("voice/", StringComparison.OrdinalIgnoreCase)) continue;
            var folder = entry[7..^1].TrimEnd('/');
            if (folder.IsEmpty || folder.ContainsAny('/', '\\', '\'') || folder.Contains('"')) continue;
            string name = folder.ToString();
            if (!Xp3HxNameResolver.IsSafePath(name)) continue;
            mounts.Add(name);
            if (mounts.Count >= 128) break;
        }
    }

    // Per host only. No name or conflict decision comes from a staged manifest.
    internal sealed class VoiceNames
    {
        private readonly Dictionary<CoHxMemberIdentity, string> aliases = [];
        private readonly HashSet<string> ambiguous = new(Names);

        // File selection and name resolution are separate. Only complete, authenticated
        // directories can be reindexed this way. A lone member may hide another same-stem hit.
        private readonly Dictionary<(string Archive, string Digest), int> full = [];

        internal void ObserveFull(string archive, string sha256, int count) =>
            full[(archive, sha256)] = count;

        internal void ResolveFull(IReadOnlyList<CoHxReceipt> rows, List<DialogueLine> lines,
            IReadOnlyCollection<string> mounts, CancellationToken token)
        {
            if (full.Count == 0 || lines.Count == 0) return;
            var ids = rows.Where(r => r.Status == "verified" &&
                full.ContainsKey((r.Identity.Archive, r.Identity.ArchiveSha256))).Select(r => r.Identity)
                .GroupBy(id => (id.Archive, id.ArchiveSha256))
                .Where(g => g.Select(i => i.OuterIndex).Distinct().Count() == full[g.Key])
                .SelectMany(g => g).Where(id => id.ArchiveSlot == 0 && id.FileHash.Length == 64).ToArray();
            if (ids.Length == 0) return;
            var stems = Bind(lines, new(Names), new(), token, null, collectOnly: true);
            if (stems.Length == 0) return;
            // Match all eligible packages together. Use a dense temporary index so equal
            // outer indices from different archives cannot alias each other.
            var hits = new Xp3HxNameResolver(token: token).MatchVoiceIndex(
                ids.Select((id, i) => id with { OuterIndex = i }), stems, int.MaxValue, token, mounts);
            Remember(hits.GroupBy(h => Path.GetFileNameWithoutExtension(h.Name), Names).ToArray(),
                index => ids[index], token);
        }

        internal string? Get(CoHxMemberIdentity identity) => aliases.GetValueOrDefault(identity);
        internal bool IsAmbiguous(string reference) => ambiguous.Contains(reference);

        internal string[] Ambiguities() => ambiguous.Order(StringComparer.Ordinal).ToArray();

        internal static VoiceNames Rehydrate(IEnumerable<CoStageRecovery.Original> members, string[] conflicts)
        {
            var names = new VoiceNames();
            foreach (var member in members)
                if (member.Alias != null) names.aliases.Add(member.Receipt.Identity, member.Alias);
            names.ambiguous.UnionWith(conflicts);
            return names;
        }

        internal void Remember(IGrouping<string, CoVoiceMatch>[] groups, Func<int, CoHxMemberIdentity> identity,
            CancellationToken token)
        {
            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();
                // Two files may share a bare leaf while a qualified path remains unique.
                HashSet<string>? keys = group.Count() > 1 ? new(Names) : null;
                foreach (var hit in group)
                {
                    aliases[identity(hit.Index)] = hit.Name;
                    if (keys == null) continue;
                    foreach (string key in TrackKeys(hit.Name))
                        if (!keys.Add(key)) ambiguous.Add(key);
                }
            }
        }
    }

    private static IEnumerable<string> TrackKeys(string logical)
    {
        string path = logical.Replace('\\', '/');
        foreach (var (key, _) in AgentVoiceAlignment.ReferenceKeys(path)) yield return key;
        if (path.Contains('/'))
            foreach (var (key, _) in AgentVoiceAlignment.ReferenceKeys(Path.GetFileName(path))) yield return key;
    }

    private static void AddTrack(Dictionary<string, HashSet<CoVoiceAudioProof>> index, string logical, CoVoiceAudioProof proof)
    {
        foreach (string key in TrackKeys(logical))
        {
            if (!index.TryGetValue(key, out var matches)) index[key] = matches = [];
            matches.Add(proof);
        }
    }

    private static string[] Bind(List<DialogueLine> lines, Dictionary<string, HashSet<CoVoiceAudioProof>> index,
        CoHxScriptVoiceSummary summary, CancellationToken token, VoiceNames? voiceNames, bool collectOnly = false)
    {
        var names = new HashSet<string>(Names);
        var stems = new List<string>();
        var effects = new HashSet<string>(Names);
        var boundPaths = new HashSet<string>(Names);
        var effectStems = new List<string>();
        string Resolve(string reference, out string? verified)
        {
            verified = null;
            string[] parts = reference.Split('|');
            string value = parts[0].Trim().Replace('\\', '/');
            string stem = Path.GetFileNameWithoutExtension(value);
            bool modifier = parts.Length == 2 && parts[1].Length is > 0 and <= 96 &&
                parts[1].All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or 'ー');
            if (!Xp3HxNameResolver.IsSafePath(value) || parts.Length > 1 && !modifier ||
                value.IndexOfAny(['&', '%', '$', '{', '}', '(', ')', '[', ']', '+', '=']) >= 0)
            {
                summary.DynamicCall++;
                return "dynamic-call";
            }

            // Hash input is an allowlisted stem, never the script-supplied path or a path to open.
            if (stem.Length is > 0 and <= 120 &&
                stem.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') && Xp3HxNameResolver.IsSafePath(stem) &&
                Path.GetExtension(value).ToLowerInvariant() is "" or ".ogg" or ".opus" or ".wav" or ".flac" or ".mp3" or ".m4a")
            {
                if (!modifier && names.Add(stem)) stems.Add(stem);
                if (modifier && effects.Add(stem)) effectStems.Add(stem);
                if (names.Count > Xp3HxNameResolver.MaxVoiceStems || effects.Count > Xp3HxNameResolver.MaxVoiceStems)
                    throw new InvalidDataException("voice-limit");
            }
            if (collectOnly) return "";
            if (!index.TryGetValue(value, out var hits))
            {
                summary.MissingReference++;
                return "missing-reference";
            }
            if (hits.Count != 1 || voiceNames?.IsAmbiguous(value) == true)
            {
                summary.AmbiguousReference++;
                return "ambiguous-reference";
            }
            var track = hits.Single();
            if (track.Status != "verified-playable")
            {
                summary.AudioDecodeFailed++;
                return "audio-decode-failed";
            }
            if (modifier)
            {
                summary.EffectCandidate++;
                return "effect-candidate";
            }
            summary.VerifiedPlayable++;
            verified = track.RelativePath;
            return "verified-playable";
        }

        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line.VoiceName)) continue;
            var refs = line.VoiceName.Split('、', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (refs.Length > 256 || refs.Length > 1000000 - summary.VoiceReferences)
                throw new InvalidDataException("voice-limit");
            summary.VoiceReferences += refs.Length;
            if (collectOnly)
            {
                foreach (var reference in refs) Resolve(reference, out _);
                continue;
            }
            var paths = new List<string>(refs.Length);
            string? issue = null;
            var report = new List<string>(refs.Length);
            foreach (var reference in refs)
            {
                string state = Resolve(reference, out string? path);
                if (path == null) issue ??= state;
                else paths.Add(path);
                report.Add(state);
            }
            line.VoiceStatus = issue ?? "verified-playable";
            line.VoiceEvidence = string.Join(",", report);
            // Never publish a partial or guessed multi-voice association.
            line.VoicePaths = issue == null ? paths : [];
            if (line.VoicePaths.Count > 0)
            {
                summary.BoundLines++;
                summary.BoundTracks += line.VoicePaths.Count;
                boundPaths.UnionWith(line.VoicePaths);
            }
            else if (paths.Count > 0 && report.Contains("effect-candidate"))
                summary.MixedCandidateLines++;
        }
        // An unmodified call is better evidence. Retain first-seen order within each class.
        foreach (var stem in effectStems)
        {
            if (names.Add(stem)) stems.Add(stem);
            if (stems.Count > Xp3HxNameResolver.MaxVoiceStems) throw new InvalidDataException("voice-limit");
        }
        summary.VoiceStemCount = stems.Count;
        summary.DistinctBoundTracks = boundPaths.Count;
        return stems.ToArray();
    }

    private static void Publish(string root, CoScriptVoiceResult result, CoAuditMetrics metrics, CancellationToken token)
    {
        var summary = result.Summary;
        string Checked(string name) => SafeFiles.CheckProjectPath(root, SafeFiles.Child(root, name));
        void Atomic(string name, Action<Stream> write)
        {
            token.ThrowIfCancellationRequested();
            string path = Checked(name), part = Checked(Guid.NewGuid().ToString("N") + ".part");
            bool created = false;
            try
            {
                using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                {
                    created = true;
                    write(output);
                }
                token.ThrowIfCancellationRequested();
                File.Move(SafeFiles.CheckProjectPath(root, part), SafeFiles.CheckProjectPath(root, path), true);
                created = false;
            }
            finally { if (created) File.Delete(part); }
        }

        Atomic(summary.Manifest, output =>
        {
            void Row<T>(string kind, T data)
            {
                token.ThrowIfCancellationRequested();
                JsonSerializer.Serialize(output, new { kind, data }, CoTaskWire.Json);
                output.WriteByte(10);
                if (output.Position > 256L << 20) throw new InvalidDataException("journal-limit");
            }
            foreach (var script in result.Scripts) Row("script", script);
            foreach (var audio in result.Audio) Row("audio", audio);
            foreach (var line in result.Lines)
                Row("line", new { line.SourceScript, line.SourceScope, line.ScriptOffset, line.SourceLine, line.Kind,
                    line.SourceLayer, line.PatchOnly, line.Speaker, line.VoiceName, line.VoiceStatus, line.VoicePaths, line.VoiceEvidence,
                    variants = line.ScriptVariants?.Count ?? 0 });
            Row("summary", summary);
        });
        // Durations belong in the summary and wire reply, never in the deterministic evidence JSONL.
        summary.Metrics = metrics;
        Atomic(summary.Summary, output => JsonSerializer.Serialize(output, summary, CoTaskWire.Json));
    }
}
