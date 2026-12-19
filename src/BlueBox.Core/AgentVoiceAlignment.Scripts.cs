using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class AgentVoiceAlignment
{
    private const int MaxProbeStems = 256;
    private const int MaxScriptBytes = 4 * 1024 * 1024;
    private const int MaxScriptReadBytes = 32 * 1024 * 1024;
    private const int MaxPatternChars = 512;
    private const int MaxWindowLines = 20;
    private const string IdPlaceholder = "{id}";

    private sealed record NearbyDialogue(string LineId, int SourceLine, string Speaker, string Original, bool HasVoice);
    private sealed record ScriptVoiceHit(string ScriptPath, int ScriptLine, string ScriptText, string MatchedStem,
        IReadOnlyList<string> MatchedAssetIds, IReadOnlyList<NearbyDialogue> NearbyDialogue);
    private sealed record ScriptReconnaissance(List<ScriptVoiceHit> Hits, int ScannedScripts, int TotalScriptHits, bool Truncated);
    private sealed record StemEvidence(string Stem, string[] AssetIds);

    private static ScriptReconnaissance FindScriptVoiceHits(ProjectSession project, AudioCluster[] clusters, int sampleLimit,
        VoiceInspection diagnostics, CancellationToken token)
    {
        var voiceClusters = clusters.Where(cluster => AudioPriority(cluster.Category) < 2).ToArray();
        var stems = RepresentativeStems(voiceClusters, token, out bool stemLimitReached);
        diagnostics.StemsSearched = stems.Count;
        diagnostics.StemLimitReached = stemLimitReached;

        var evidence = voiceClusters.SelectMany(cluster => cluster.Tracks).Where(track => stems.Contains(track.Stem))
            .GroupBy(track => track.Stem, Names).ToDictionary(group => group.Key,
                group => new StemEvidence(group.Key, group.Select(track => track.Asset.Id).Distinct(Names).Take(4).Select(id => ResponseText(id)).ToArray()), Names);
        var search = stems.Count == 0 ? null : SearchValues.Create(evidence.Keys.ToArray(), StringComparison.OrdinalIgnoreCase);
        var spans = evidence.GetAlternateLookup<ReadOnlySpan<char>>();
        int[] lengths = evidence.Keys.Select(stem => stem.Length).Distinct().OrderDescending().ToArray();
        var index = new ScriptIndex(project);
        var dialogue = index.DialogueByAsset(project).ToDictionary(group => group.Key!, group => group.ToLookup(line => line.SourceLine));
        var reader = new ScriptReadBudget(project.Root, token);
        var hits = new List<ScriptVoiceHit>(sampleLimit);
        int totalHits = 0;
        foreach (var script in project.Assets.Where(a => a.Kind == "script"))
        {
            diagnostics.ScriptCandidates++;
            if (script.Error.Length > 0) diagnostics.Skip("asset-error");
            else if (script.ExternalMediaFormat == "script-binary") diagnostics.Skip("compiled-script");
        }
        Action<string, int, string> observe = diagnostics.Observe;

        foreach (var script in index.Assets)
        {
            string? text = reader.Read(script);
            if (text == null) { diagnostics.Skip(reader.LastFailure); continue; }
            diagnostics.ReadScripts++;
            var calls = new KagScript.AudioCallReader();
            int number = 0;
            foreach (ReadOnlySpan<char> line in text.AsSpan().EnumerateLines())
            {
                token.ThrowIfCancellationRequested();
                number++;
                calls.Read(line, script.Id, number, observe);
                if (search == null) continue;
                HashSet<string>? found = null;
                for (int offset = 0; offset < line.Length;)
                {
                    int next = line[offset..].IndexOfAny(search);
                    if (next < 0) break;
                    int start = offset + next;
                    offset = start + 1;
                    if (start > 0 && IsStemChar(line[start - 1])) continue;
                    foreach (int length in lengths)
                    {
                        int end = start + length;
                        if (end > line.Length || !StemEndsAt(line, end) ||
                            !spans.TryGetValue(line.Slice(start, length), out var match)) continue;
                        if (!(found ??= new(Names)).Add(match.Stem)) continue;
                        totalHits++;
                        if (hits.Count == sampleLimit) continue;
                        var nearby = dialogue.TryGetValue(script, out var byLine)
                            ? Enumerable.Range(number, 9).SelectMany(position => byLine[position]).Take(3)
                                .Select(row => new NearbyDialogue(ResponseText(row.Id), row.SourceLine, Excerpt(row.Speaker), Excerpt(row.Original),
                                    row.VoicePaths.Count > 0)).ToArray()
                            : [];
                        hits.Add(new(ResponseText(script.Id), number, Excerpt(line[..Math.Min(line.Length, 241)].ToString()), match.Stem,
                            match.AssetIds, nearby));
                    }
                }
            }
            diagnostics.SkippedLongLines += calls.SkippedLongLines;
        }

        diagnostics.BytesRead = reader.BytesRead;
        return new(hits, diagnostics.ScannedScripts, totalHits, reader.Truncated || totalHits > hits.Count ||
            stemLimitReached || diagnostics.CallSamplesTruncated || diagnostics.SkippedLongLines > 0);
    }

    private static HashSet<string> RepresentativeStems(AudioCluster[] clusters, CancellationToken token, out bool reached)
    {
        var result = new HashSet<string>(Names);
        var queue = new Queue<(Track[] Tracks, int Index)>(clusters.Select(cluster => (cluster.Tracks, 0)));
        reached = false;
        while (queue.TryDequeue(out var bucket))
        {
            token.ThrowIfCancellationRequested();
            string stem = bucket.Tracks[bucket.Index].Stem;
            if (stem.Length is >= 3 and <= 240 && !stem.Any(char.IsControl))
            {
                if (result.Count == MaxProbeStems && !result.Contains(stem)) { reached = true; break; }
                result.Add(stem);
            }
            int next = bucket.Index + 1;
            if (next < bucket.Tracks.Length) queue.Enqueue((bucket.Tracks, next));
        }
        return result;
    }

    private static bool IsStemChar(char character) => char.IsLetterOrDigit(character) || character is '_' or '-' or '.';

    private static bool StemEndsAt(ReadOnlySpan<char> text, int end)
    {
        if (end == text.Length || !IsStemChar(text[end])) return true;
        if (text[end] != '.') return false;
        int after = end + 1;
        while (after < text.Length && after - end <= 5 && char.IsAsciiLetterOrDigit(text[after])) after++;
        return (after == text.Length || !IsStemChar(text[after])) &&
            AssetKinds.IsAudioExtension(text[end..after].ToString());
    }

    private static void MatchScripts(MatchState state, VoiceAlignmentRule rule, CancellationToken token)
    {
        if (rule.WindowLines is < 0 or > MaxWindowLines) throw new ArgumentException("windowLines 必须为 0–20。");
        var regex = new ScriptRegex(rule.Pattern, token);
        var project = state.Project;
        string? prefix = rule.AssetPrefix == null ? null : ValidRelative(project.Root, rule.AssetPrefix, "assetPrefix", prefix: true);
        if (rule.AssetTemplate != null)
        {
            if (!rule.AssetTemplate.Contains(IdPlaceholder, StringComparison.Ordinal))
                throw new ArgumentException("assetTemplate 须包含 {id}。");
            _ = ValidRelative(project.Root, rule.AssetTemplate.Replace(IdPlaceholder, "voice-id", StringComparison.Ordinal), "assetTemplate");
        }
        var scripts = new ScriptIndex(project);
        var audio = new AudioIndex(project.Assets, prefix);
        var reader = new ScriptReadBudget(project.Root, token);
        foreach (var group in scripts.DialogueByAsset(project, includeUnknown: true))
        {
            var targets = group.Where(IsStory).Where(state.AcceptTarget).ToHashSet();
            if (targets.Count == 0) continue;
            var script = group.Key;
            string? text = script is { Sha256.Length: 64 } ? reader.Read(script) : null;
            if (text == null)
            {
                foreach (var line in targets) state.Issue(line, null, "unreadable-script");
                continue;
            }
            string[] rows = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
            var captures = new Dictionary<int, ScriptCapture?>();
            int previous = 0;
            foreach (var at in group.OrderBy(line => line.SourceLine).GroupBy(line => line.SourceLine))
            {
                token.ThrowIfCancellationRequested();
                int number = at.Key;
                var storyAtPosition = at.Where(IsStory).ToArray();
                var eligible = at.Where(targets.Contains).ToArray();
                if (storyAtPosition.Length > 1)
                {
                    foreach (var line in eligible) state.Issue(line, null, "ambiguous", storyAtPosition.Select(row => row.Id));
                }
                else if (eligible is [var line])
                {
                    if (number > rows.Length) state.Issue(line, null, "script-line-out-of-range");
                    else if (line.ExternalSource is { } witness &&
                        (!Names.Equals(witness.AssetId, script!.Id) || !Names.Equals(witness.Sha256, script.Sha256) ||
                            string.IsNullOrWhiteSpace(line.Original) || !ScriptWitnessAudit.ValidReading(line) || !rows[number - 1].Contains(ScriptWitnessAudit.Raw(line), StringComparison.Ordinal)))
                        state.Issue(line, null, "stale-dialogue-source");
                    else
                    {
                        int start = Math.Max(1, number - rule.WindowLines);
                        if (rule.StopAtPreviousDialogue && previous > 0) start = Math.Max(start, previous + 1);
                        MatchNearest(line, number, start);
                    }
                }
                previous = number;
            }

            void MatchNearest(DialogueLine line, int number, int first)
            {
                for (int position = number; position >= first; position--)
                {
                    if (!captures.TryGetValue(position, out var captured))
                        captures[position] = captured = regex.Read(rows[position - 1]);
                    if (captured == null) continue;
                    if (captured.Other != null)
                    {
                        state.Issue(line, captured.Value, "ambiguous", [captured.Value!, captured.Other]);
                        return;
                    }
                    if (captured.Value is not { Length: > 0 and <= 1024 } value)
                    {
                        state.Issue(line, null, "invalid-token");
                        return;
                    }
                    string target;
                    try
                    {
                        string normalized = ValidRelative(project.Root, value, "语音捕获值");
                        target = rule.AssetTemplate == null ? normalized : ValidRelative(project.Root,
                            rule.AssetTemplate.Replace(IdPlaceholder, normalized, StringComparison.Ordinal), "assetTemplate");
                    }
                    catch (ArgumentException)
                    {
                        state.Issue(line, value, "invalid-token");
                        return;
                    }
                    string evidence = $"脚本 {line.SourceScript}:{position} · {value} · {Excerpt(rows[position - 1])}";
                    state.Consider(line, value, audio.Find(target, exactPath: rule.AssetTemplate != null),
                        evidence, position, rows[position - 1], script);
                    return;
                }
            }
        }
    }

    internal static void VerifyScriptWitnesses(string root, IEnumerable<Binding> bindings, CancellationToken token)
    {
        var reader = new ScriptReadBudget(root, token);
        foreach (var script in bindings.Select(binding => binding.Script).OfType<AssetRecord>().Distinct())
            if (reader.Read(script) == null)
                throw new InvalidDataException("语音对齐的脚本证据在应用前已改变或无法读取：" + script.Id);
    }

    private static string ValidRelative(string root, string text, string field, bool prefix = false)
    {
        string normalized = Normalize(text);
        if (normalized.Length is < 1 or > 1024 || normalized.Any(char.IsControl))
            throw new ArgumentException(field + " 需要有效的项目相对路径。");
        try { _ = SafeFiles.Child(root, prefix && normalized.EndsWith('/') ? normalized[..^1] : normalized); }
        catch (InvalidDataException error) { throw new ArgumentException(field + " 包含不安全的相对路径。", error); }
        return normalized;
    }

    private sealed class ScriptIndex
    {
        private readonly ILookup<string, AssetRecord> ids;
        private readonly ILookup<string, AssetRecord> aliases;

        internal ScriptIndex(ProjectSession project)
        {
            Assets = project.Assets.Where(asset => asset.Kind == "script" && asset.Error.Length == 0 &&
                    asset.ExternalMediaFormat != "script-binary")
                .OrderBy(asset => asset.Id, Names).ToArray();
            ids = Assets.ToLookup(asset => Normalize(asset.Id), Names);
            aliases = Assets.SelectMany(asset => Aliases(asset).Select(name => (Name: name, Asset: asset)))
                .ToLookup(row => row.Name, row => row.Asset, Names);
        }

        internal AssetRecord[] Assets { get; }

        internal IEnumerable<IGrouping<AssetRecord?, DialogueLine>> DialogueByAsset(ProjectSession project, bool includeUnknown = false)
        {
            var references = new Dictionary<string, AssetRecord?>(Names);
            return project.Lines.Where(line => line.SourceScript.Length > 0 && line.SourceLine > 0)
                .GroupBy(line =>
                {
                    string key = Normalize(line.SourceScript);
                    if (references.TryGetValue(key, out var found)) return found;
                    var choices = (ids.Contains(key) ? ids[key] : aliases[key]).Take(2).ToArray();
                    return references[key] = choices.Length == 1 ? choices[0] : null;
                }).Where(group => includeUnknown || group.Key != null);
        }
    }

    private sealed class ScriptReadBudget(string root, CancellationToken token)
    {
        private long remaining = MaxScriptReadBytes;
        internal bool Truncated { get; private set; }
        internal long BytesRead => MaxScriptReadBytes - remaining;
        internal string LastFailure { get; private set; } = "";

        internal string? Read(AssetRecord script)
        {
            token.ThrowIfCancellationRequested();
            LastFailure = "unreadable";
            try
            {
                string path = AgentPaths.SourceMember(root, script.RawPath, allowAbsolute: true);
                using var input = File.OpenRead(path);
                long size = input.Length;
                if (size > MaxScriptBytes || size > remaining)
                {
                    Truncated = true;
                    LastFailure = size > MaxScriptBytes ? "file-limit" : "total-limit";
                    return null;
                }
                if (size <= 0) { LastFailure = "empty"; return null; }
                if (script.DecodedSize > 0 && script.DecodedSize != size) { LastFailure = "size-mismatch"; return null; }
                remaining -= size;
                byte[] data = new byte[(int)size];
                for (int offset = 0; offset < data.Length;)
                {
                    token.ThrowIfCancellationRequested();
                    var chunk = data.AsSpan(offset, Math.Min(64 * 1024, data.Length - offset));
                    input.ReadExactly(chunk);
                    offset += chunk.Length;
                }
                if (script.Sha256.Length != 0 &&
                    !Names.Equals(script.Sha256, Convert.ToHexString(SHA256.HashData(data))))
                { LastFailure = "hash-mismatch"; return null; }
                LastFailure = "undecodable";
                return ExternalMediaProbe.DecodeText(data);
            }
            catch (Exception error) when (ExternalIntake.IsInputFailure(error)) { return null; }
        }
    }

    private sealed record ScriptCapture(string? Value, string? Other = null);

    private sealed class ScriptRegex
    {
        private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(5);
        private readonly Regex regex;
        private readonly int group;
        private readonly CancellationToken token;
        private TimeSpan elapsed;

        internal ScriptRegex(string? pattern, CancellationToken token)
        {
            if (pattern is not { Length: >= 1 and <= MaxPatternChars })
                throw new ArgumentException("pattern 须为 1–512 字符，并包含捕获组。");
            regex = new Regex(pattern, RegexOptions.CultureInvariant, MatchTimeout);
            group = regex.GroupNumberFromName("id");
            if (group < 0) group = regex.GroupNumberFromName("voice");
            if (group < 0) group = regex.GetGroupNumbers().FirstOrDefault(number => number > 0);
            if (group == 0) throw new ArgumentException("pattern 至少需要一个捕获组。");
            this.token = token;
        }

        internal ScriptCapture? Read(string text)
        {
            token.ThrowIfCancellationRequested();
            long start = Stopwatch.GetTimestamp();
            try
            {
                string? selected = null;
                bool hit = false;
                for (var match = regex.Match(text); match.Success; match = match.NextMatch())
                {
                    CheckTime(start);
                    hit = true;
                    foreach (Capture capture in match.Groups[group].Captures)
                    {
                        CheckTime(start);
                        if (string.IsNullOrWhiteSpace(capture.Value)) continue;
                        if (selected == null) selected = capture.Value;
                        else if (!Names.Equals(selected, capture.Value)) return new(Excerpt(selected), Excerpt(capture.Value));
                    }
                }
                CheckTime(start);
                return hit ? new(selected) : null;
            }
            catch (RegexMatchTimeoutException error)
            { throw new ArgumentException("script-regex 正则匹配超时（单次上限 250 ms）。请简化表达式。", error); }
            finally { elapsed += Stopwatch.GetElapsedTime(start); }
        }

        private void CheckTime(long start)
        {
            token.ThrowIfCancellationRequested();
            if (elapsed + Stopwatch.GetElapsedTime(start) > TotalTimeout)
                throw new ArgumentException("script-regex 累计正则求值超时。请缩小规则范围或使用 mappings。");
        }
    }
}
