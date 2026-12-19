using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record VoiceAlignmentRule(string Strategy, bool OverwriteExisting = false,
    VoiceAlignmentProvenance? Provenance = null, string? Pattern = null, int WindowLines = 5,
    bool StopAtPreviousDialogue = true, string? AssetTemplate = null, string? AssetPrefix = null,
    VoiceAlignmentMapping[]? Entries = null);

public sealed record VoiceAlignmentProvenance(string? Agent = null, string? Tool = null, string? Note = null);

public sealed record VoiceAlignmentMapping(string VoiceAssetId, string? LineId = null,
    string? SourceScript = null, int? SourceLine = null, string? Evidence = null);

internal static partial class AgentVoiceAlignment
{
    private const int RuleBudget = 16 * 1024 * 1024;
    private const int MaxMappings = 100_000;
    private const int MaxCandidateIds = 8;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions RuleJson = new(DataJson.LineOptions)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 16
    };

    internal sealed record Binding(DialogueLine Line, AssetRecord Asset, string Evidence, AssetRecord? Script);
    internal sealed record MatchSample(string LineId, string SourceScript, int SourceLine, string Speaker, string Original,
        string MatchedToken, int? ScriptMatchLine, string? ScriptMatchText, string VoiceAssetId);
    internal sealed record MatchIssue(string? LineId, string? SourceScript, int? SourceLine, string? MatchedToken,
        string Reason, IReadOnlyList<string> Candidates);
    internal sealed record MatchSummary(int TotalStoryLines, int ExistingVoiceLinks, int CandidateLines, int MatchedLines,
        int NewlyLinkedLines, int SkippedExisting, int AmbiguousCount, int MissingAssetCount, int InvalidTargetCount,
        int ProjectedVoiceLinks, double CoverageBefore, double CoverageAfter)
    {
        public string? NoBindingReason { get; init; }
    }
    internal sealed record MatchPlan(string Strategy, CoExtractionProvenance Provenance, MatchSummary Summary,
        IReadOnlyList<MatchSample> Samples, IReadOnlyList<MatchIssue> Issues, IReadOnlyList<Binding> Bindings,
        IReadOnlyList<string> Warnings);

    private sealed record Track(AssetRecord Asset, string Category, string Prefix, string Extension, string Stem);
    private sealed record AudioCluster(string Category, string Prefix, string Extension, Track[] Tracks);

    internal static VoiceAlignmentRule ReadRule(string file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = File.OpenRead(file);
        if (input.Length is <= 0 or > RuleBudget) throw new ArgumentException("语音对齐规则 JSON 大小无效或超过 16 MiB。");
        byte[] bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> json = bytes;
        if (json.StartsWith(Encoding.UTF8.Preamble)) json = json[Encoding.UTF8.Preamble.Length..];
        try
        {
            _ = StrictUtf8.GetCharCount(json);
            return JsonSerializer.Deserialize<VoiceAlignmentRule>(json, RuleJson)
                ?? throw new ArgumentException("语音对齐规则 JSON 须为对象。");
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException)
        { throw new ArgumentException("语音对齐规则 JSON 无效：" + error.Message, error); }
    }

    internal static VoiceAlignmentRule ReadRule(JsonElement json)
    {
        try
        {
            if (json.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("语音对齐规则 JSON 须为对象。");
            return json.Deserialize<VoiceAlignmentRule>(RuleJson)
                ?? throw new ArgumentException("语音对齐规则 JSON 须为对象。");
        }
        catch (JsonException error) { throw new ArgumentException("语音对齐规则 JSON 无效：" + error.Message, error); }
    }

    internal static bool IsAudio(AssetRecord asset) =>
        asset.IsAudio && asset.Error.Length == 0;

    internal static AgentResult Inspect(ProjectSession project, int sampleLimit, CancellationToken token)
    {
        var tracks = project.Assets.Where(IsAudio).Select(DescribeTrack).ToArray();
        var clusters = tracks.GroupBy(track => (track.Category, track.Prefix, track.Extension))
            .Select(group => new AudioCluster(group.Key.Category, group.Key.Prefix, group.Key.Extension, group.ToArray()))
            .OrderBy(cluster => AudioPriority(cluster.Category)).ThenByDescending(cluster => cluster.Tracks.Length)
            .ThenBy(cluster => cluster.Prefix, Names).ThenBy(cluster => cluster.Extension, Names).ToArray();
        var story = project.Lines.Where(IsStory).ToArray();
        var unvoiced = story.Where(line => line.VoicePaths.Count == 0).ToArray();
        var referenceIssues = story.Where(line => line.VoiceStatus is "missing-reference" or "ambiguous-reference").ToArray();
        var counts = DialogueLineCounts.From(project.Lines, token);
        var diagnostics = new VoiceInspection(sampleLimit);
        var reconnaissance = FindScriptVoiceHits(project, clusters, sampleLimit, diagnostics, token);
        diagnostics.Complete(tracks, story, counts, reconnaissance.TotalScriptHits);
        return new(new
        {
            mode = "inspect",
            voiceDiagnostics = diagnostics,
            audioSummary = new
            {
                totalAudioAssets = tracks.Length,
                categories = tracks.GroupBy(track => track.Category)
                    .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal),
                clusters = clusters.Take(20).Select(cluster => new
                {
                    cluster.Category, cluster.Prefix, cluster.Extension, count = cluster.Tracks.Length,
                    sampleAssetIds = cluster.Tracks.Take(5).Select(track => ResponseText(track.Asset.Id)),
                    sampleStems = cluster.Tracks.Select(track => track.Stem).Distinct(Names).Take(5).Select(stem => ResponseText(stem))
                })
            },
            scriptVoiceHits = reconnaissance.Hits, reconnaissance.ScannedScripts, reconnaissance.TotalScriptHits, reconnaissance.Truncated,
            dialogueSummary = new
            {
                totalLines = project.Lines.Count, storyLines = story.Length,
                counts.BodyLines, counts.ChoiceLines, counts.BodyVoiceLinks, counts.OtherTextLines, counts.PatchOnlyLines, counts.UnclassifiedLines,
                voiceLinks = project.Lines.Count(line => line.VoicePaths.Count > 0), unvoicedStoryLines = unvoiced.Length,
                missingOrAmbiguousReferences = referenceIssues.Length, coverage = Coverage(story.Length - unvoiced.Length, story.Length)
            },
            unvoicedSamples = unvoiced.Take(sampleLimit).Select(line => new
                { lineId = ResponseText(line.Id), sourceScript = ResponseText(line.SourceScript), line.SourceLine,
                    speaker = Excerpt(line.Speaker), original = Excerpt(line.Original) }),
            referenceIssueSamples = referenceIssues.Take(sampleLimit).Select(line => new
                { lineId = ResponseText(line.Id), sourceScript = ResponseText(line.SourceScript), line.SourceLine,
                    speaker = Excerpt(line.Speaker), original = Excerpt(line.Original),
                    line.VoiceStatus, voiceName = ResponseText(line.VoiceName), evidence = Excerpt(line.VoiceEvidence) })
        }, Warnings: diagnostics.NextActions.Take(diagnostics.Reasons.Count).ToArray());
    }

    internal static MatchPlan Match(ProjectSession project, VoiceAlignmentRule rule, int sampleLimit, CancellationToken token)
    {
        var state = new MatchState(project, rule, sampleLimit, token);
        switch (rule.Strategy)
        {
            case "mappings":
                if (rule.Entries is not { Length: >= 1 and <= MaxMappings } || rule.Entries.Any(entry => entry == null))
                    throw new ArgumentException("mappings 需要 1–100,000 项非空 entries。");
                MatchMappings(state, rule.Entries, token);
                break;
            case "script-regex":
                MatchScripts(state, rule, token);
                break;
            default:
                throw new ArgumentException("strategy 必须为 script-regex 或 mappings。");
        }
        return state.Finish();
    }

    private static void MatchMappings(MatchState state, VoiceAlignmentMapping[] entries, CancellationToken token)
    {
        var linesByPosition = state.Project.Lines.Where(line => line.SourceLine > 0 && line.SourceScript.Length > 0)
            .ToLookup(line => Coordinate(line.SourceScript, line.SourceLine), Names);
        var targets = new Dictionary<DialogueLine, List<VoiceAlignmentMapping>>();
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            bool hasPosition = entry.SourceScript != null || entry.SourceLine.HasValue;
            var byId = entry.LineId == null ? [] : state.LinesById[entry.LineId].Take(2).ToArray();
            var byPosition = entry.SourceScript is { Length: > 0 } script && entry.SourceLine is > 0
                ? linesByPosition[Coordinate(script, entry.SourceLine.Value)].Take(2).ToArray() : [];
            if (byId.Length > 1 || byPosition.Length > 1)
            {
                state.Issue(byId.FirstOrDefault() ?? byPosition.FirstOrDefault(), entry.VoiceAssetId, "ambiguous",
                    byId.Concat(byPosition).Select(line => line.Id), entry);
                continue;
            }
            var line = byId.FirstOrDefault() ?? byPosition.FirstOrDefault();
            if (line == null || !IsStory(line) || entry.LineId != null && byId.Length != 1 ||
                hasPosition && (byPosition.Length != 1 || byPosition[0] != line))
            {
                state.Issue(line, entry.VoiceAssetId, "invalid-target", mapping: entry);
                continue;
            }
            if (!targets.TryGetValue(line, out var rows)) targets.Add(line, rows = []);
            rows.Add(entry);
        }

        foreach (var (line, rows) in targets)
        {
            if (!state.AcceptTarget(line)) continue;
            var ids = rows.Select(row => row.VoiceAssetId).Distinct(Names).Take(MaxCandidateIds).ToArray();
            if (ids.Length != 1)
            {
                state.Issue(line, null, "ambiguous", ids);
                continue;
            }

            var entry = rows[0];
            string selector = entry.LineId != null ? $"台词 {entry.LineId}" : $"{line.SourceScript}:{line.SourceLine}";
            string evidence = $"显式映射 · {ResponseText(selector)} → {ResponseText(ids[0])}";
            if (!string.IsNullOrWhiteSpace(entry.Evidence)) evidence += " · " + Excerpt(entry.Evidence);
            state.Consider(line, ids[0], state.AssetsById[ids[0]], evidence);
        }

        static string Coordinate(string script, int line) => Normalize(script) + "\0" + line;
    }

    private sealed class MatchState(ProjectSession project, VoiceAlignmentRule rule, int sampleLimit, CancellationToken token)
    {
        private readonly List<Binding> bindings = [];
        private readonly List<MatchSample> samples = [];
        private readonly List<MatchIssue> issues = [];
        private readonly Dictionary<AssetRecord, string?> verified = [];
        private readonly HashSet<DialogueLine> candidates = [];
        private int skipped, ambiguous, missing, invalid, matched, newlyVoiced;

        internal ProjectSession Project => project;
        internal ILookup<string, DialogueLine> LinesById { get; } = project.Lines.ToLookup(line => line.Id, Names);
        internal ILookup<string, AssetRecord> AssetsById { get; } = project.Assets.ToLookup(asset => asset.Id, Names);

        internal bool AcceptTarget(DialogueLine line)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line.Id) || LinesById[line.Id].Skip(1).Any())
            {
                Issue(line, null, "invalid-target");
                return false;
            }
            if (!rule.OverwriteExisting && line.VoicePaths.Count > 0)
            {
                skipped++;
                return false;
            }
            candidates.Add(line);
            return true;
        }

        internal void Consider(DialogueLine line, string matchedToken, IEnumerable<AssetRecord> options,
            string evidence, int? scriptMatchLine = null, string? scriptMatchText = null, AssetRecord? script = null)
        {
            token.ThrowIfCancellationRequested();
            var assets = options.Distinct().Take(MaxCandidateIds).ToArray();
            if (assets.Length > 1)
            {
                Issue(line, matchedToken, "ambiguous", assets.Select(asset => asset.Id));
                return;
            }
            if (assets.Length == 0)
            {
                Issue(line, matchedToken, "missing-asset");
                return;
            }
            var asset = assets[0];
            if (string.IsNullOrWhiteSpace(asset.Id) || AssetsById[asset.Id].Skip(1).Any())
            {
                Issue(line, matchedToken, "ambiguous", [asset.Id]);
                return;
            }
            if (!verified.TryGetValue(asset, out string? path))
                verified[asset] = path = ExternalIntake.AudioFor(project, asset, token);
            if (path == null)
            {
                Issue(line, matchedToken, "unverified-audio", [asset.Id]);
                return;
            }

            matched++;
            if (samples.Count < sampleLimit)
                samples.Add(new(ResponseText(line.Id), ResponseText(line.SourceScript), line.SourceLine, Excerpt(line.Speaker),
                    Excerpt(line.Original), ResponseText(matchedToken), scriptMatchLine,
                    scriptMatchText == null ? null : Excerpt(scriptMatchText), ResponseText(asset.Id)));
            if (line.VoicePaths is [var existing] && Names.Equals(Path.GetFullPath(existing), path)) return;
            bindings.Add(new(line, asset, evidence, script));
            if (line.VoicePaths.Count == 0) newlyVoiced++;
        }

        internal void Issue(DialogueLine? line, string? matchedToken, string reason, IEnumerable<string>? alternatives = null,
            VoiceAlignmentMapping? mapping = null)
        {
            switch (reason)
            {
                case "ambiguous": ambiguous++; break;
                case "missing-asset" or "unverified-audio": missing++; break;
                default: invalid++; break;
            }
            if (issues.Count < sampleLimit)
                issues.Add(new(OptionalResponseText(line?.Id ?? mapping?.LineId),
                    OptionalResponseText(line?.SourceScript ?? mapping?.SourceScript), line?.SourceLine ?? mapping?.SourceLine,
                    OptionalResponseText(matchedToken), reason,
                    (alternatives ?? []).Distinct(Names).Take(MaxCandidateIds).Select(value => ResponseText(value)).ToArray()));
        }

        internal MatchPlan Finish()
        {
            var story = project.Lines.Where(IsStory).ToArray();
            int existing = story.Count(line => line.VoicePaths.Count > 0);
            int projected = existing + newlyVoiced;
            var summary = new MatchSummary(story.Length, existing, candidates.Count, matched, bindings.Count, skipped,
                ambiguous, missing, invalid, projected, Coverage(existing, story.Length), Coverage(projected, story.Length));
            var provenance = new CoExtractionProvenance(rule.Provenance?.Agent,
                string.IsNullOrWhiteSpace(rule.Provenance?.Tool) ? "voice-align" : rule.Provenance.Tool,
                rule.Provenance?.Note, null);
            var warnings = new List<string>();
            if (bindings.Count == 0)
            {
                var (reason, advice) = story.Length == 0 ? ("no-dialogue", "项目未见可对齐台词，先检查脚本和正文来源。") :
                    ambiguous > 0 ? ("ambiguous", "有多项候选，先核对台词坐标和音轨所属目录。") :
                    missing > 0 ? ("missing-asset", "请核对音轨路径和文件指纹。") :
                    invalid > 0 ? ("invalid-target", "请核对脚本证据、原件指纹和台词坐标。") :
                    matched > 0 || skipped > 0 && candidates.Count == 0 ? ("already-linked", "目标台词已有绑定，未覆盖。") :
                    candidates.Count == 0 ? ("no-target", "没有可核对的脚本与台词位置。请检查来源或使用精确映射。") :
                    ("rule-no-hit", "规则没有匹配到可用的语音调用。先用 --mode inspect 复核样例位置。");
                summary = summary with { NoBindingReason = reason };
                warnings.Add("没有可应用的新语音关联。" + advice);
            }
            if (ambiguous > 0) warnings.Add($"{ambiguous} 条定位或音轨存在歧义，已跳过。");
            if (missing > 0) warnings.Add($"{missing} 条音轨缺失或未通过格式及指纹核验。");
            if (invalid > 0) warnings.Add($"{invalid} 条台词坐标或脚本证据不可用。");
            return new(rule.Strategy, provenance, summary, samples, issues, bindings, warnings);
        }
    }

    private sealed class AudioIndex
    {
        private readonly record struct AudioAlias(AssetRecord Asset, bool Extensionless);
        private readonly ILookup<string, AudioAlias> paths;
        private readonly ILookup<string, AudioAlias> names;

        internal AudioIndex(IEnumerable<AssetRecord> assets, string? prefix)
        {
            var aliases = assets.Where(IsAudio).SelectMany(asset => Aliases(asset)
                    .Where(path => prefix == null || path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .Select(path => (Path: path, Asset: asset))).ToArray();
            paths = aliases.SelectMany(row => WithStem(row.Path, row.Asset)).ToLookup(row => row.Key, row => row.Alias, Names);
            names = aliases.SelectMany(row => WithStem(Path.GetFileName(row.Path), row.Asset)).ToLookup(row => row.Key, row => row.Alias, Names);
        }

        internal IEnumerable<AssetRecord> Find(string path, bool exactPath)
        {
            var options = exactPath || path.Contains('/') ? paths[path] : paths[path].Concat(names[path]);
            if (AssetKinds.IsAudioExtension(Path.GetExtension(path)))
                options = options.Where(option => !option.Extensionless);
            return options.Select(option => option.Asset);
        }

        private static IEnumerable<(string Key, AudioAlias Alias)> WithStem(string path, AssetRecord asset)
        {
            foreach (var (key, extensionless) in ReferenceKeys(path)) yield return (key, new(asset, extensionless));
        }
    }

    internal static IEnumerable<(string Key, bool Extensionless)> ReferenceKeys(string path)
    {
        path = Normalize(path);
        yield return (path, false);
        string extension = Path.GetExtension(path);
        if (extension.Length > 0) yield return (path[..^extension.Length], true);
    }

    private static Track DescribeTrack(AssetRecord asset)
    {
        string main = Normalize(asset.Name);
        string path = main.Contains('/') ? main : Normalize(asset.ArchiveMember ?? asset.OriginalName ?? main);
        int slash = path.LastIndexOf('/');
        string prefix = slash < 0 ? "" : path[..(slash + 1)].ToLowerInvariant();
        string category = asset.BrowseCategory.Length > 0 ? asset.BrowseCategory : asset.ExternalClassification?.Category ?? asset.Category;
        if (AudioPriority(category) == 1)
        {
            var parts = prefix.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Any(part => part is "music" or "bgm")) category = "音乐";
            else if (parts.Any(part => part is "se" or "sfx" or "effect")) category = "音效";
        }
        return new(asset, category.Length == 0 ? "其他音频" : ResponseText(category), ResponseText(prefix),
            ResponseText(Path.GetExtension(main).ToLowerInvariant()), Path.GetFileNameWithoutExtension(main));
    }

    internal static bool HasVoiceCandidates(ProjectSession project) =>
        project.Assets.Where(IsAudio).Any(asset => AudioPriority(DescribeTrack(asset).Category) < 2);

    private static int AudioPriority(string category) => category.ToLowerInvariant() switch
    {
        "角色语音" or "语音" => 0,
        "音乐" or "背景音乐" or "bgm" or "音效" or "系统音效" or "se" or "sfx" => 2,
        _ => 1
    };

    private static IEnumerable<string> Aliases(AssetRecord asset) =>
        new[] { asset.Id, asset.Name, asset.ArchiveMember, asset.OriginalName, asset.UnityVirtualPath }
            .OfType<string>().Where(name => name.Length > 0).Select(Normalize).Distinct(Names);

    private static string Normalize(string path) => path.Replace('\\', '/');
    private static bool IsStory(DialogueLine line) => line.IsStoryText && !line.PatchOnly;
    private static double Coverage(int voiced, int total) => total == 0 ? 0 : (double)voiced / total;

    // MCP serializes the summary twice. Keep diagnostic strings bounded so applied calls can always return a receipt.
    internal static string ResponseText(string value)
    {
        const int maxLength = 1024;
        if (value.Length <= maxLength) return value;
        int keep = char.IsHighSurrogate(value[maxLength - 2]) ? maxLength - 2 : maxLength - 1;
        return value[..keep] + "…";
    }

    private static string? OptionalResponseText(string? value) => value == null ? null : ResponseText(value);

    private static string Excerpt(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        int length = Math.Min(value.Length, 240);
        if (length < value.Length && char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length].Replace('\r', ' ').Replace('\n', ' ');
    }
}
