using System.Text.RegularExpressions;

namespace BlueBox.Core;

public sealed record ScriptWitness(string SourceScript, ScriptWitnessRule[] Rules);
public sealed record ScriptWitnessRule(string Kind, string LinePattern, string? EntriesPattern = null, bool EscapedNewlines = false, string? VoiceRoot = null);
public sealed record ScriptAuditLocation(string SourceScript, int SourceLine, string Reason);
public sealed record ScriptAcceptance(string State, int DeclaredScripts, int ReadableScripts, int UncheckedDialogueScripts, int UncheckedScriptAssets,
    int? Messages, int? Choices, int? ExplicitVoiceReferences, int? VerifiedVoiceBindings, int? StandaloneVoiceCalls,
    int MissingEntries, int ExtraEntries, int TextMismatches, int KindMismatches, int SpeakerMismatches,
    int VoiceMismatches, int UnreadableRulesOrScripts, IReadOnlyList<ScriptAuditLocation> Examples)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ScriptMappingReview? BinaryMappings { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public HostScriptReview? HostScripts { get; init; }
    public int MappedWitnessScripts { get; init; }
    public string OrdinaryState => DeclaredScripts == 0 ? "unrecorded" :
        ReadableScripts == DeclaredScripts && UncheckedDialogueScripts == 0 &&
        MissingEntries + ExtraEntries + TextMismatches + KindMismatches + SpeakerMismatches +
        VoiceMismatches + UnreadableRulesOrScripts == 0 ? "matched-declared-rules" : "needs-review";
    public const string UnrecordedDescription = "源剧本验收未记录；可在共解清单提供 scriptWitnesses 后重新核对。";
    public string Description
    {
        get
        {
            if (State == "unrecorded") return UnrecordedDescription;
            string host = HostScripts is { } h
                ? $"宿主见证复验 {h.Verified:N0}/{h.Recorded:N0} 份 · 文案 {h.Lines:N0} 行 · 未核对脚本资产 {UncheckedScriptAssets:N0} 份"
                : "";
            if (host.Length != 0 && DeclaredScripts == 0 && BinaryMappings == null)
                return host + $" · 有台词未核对 {UncheckedDialogueScripts:N0} 份";
            string counts = $"{(BinaryMappings == null ? "源剧本" : "普通剧本")}{(OrdinaryState == "matched-declared-rules" ? "已按声明核对" : "待核")} · 脚本 {ReadableScripts}/{DeclaredScripts} · 消息 {Messages:N0} · 选项 {Choices:N0} · 显式语音已绑定 {VerifiedVoiceBindings:N0}/{ExplicitVoiceReferences:N0} · 独立语音调用 {StandaloneVoiceCalls:N0}";
            if (BinaryMappings != null && DeclaredScripts == 0)
                counts = UncheckedDialogueScripts == 0 ? "未声明普通剧本" : "普通剧本未提供核对规则";
            var gaps = new[] { ("漏项", MissingEntries), ("多出", ExtraEntries), ("原文或顺序", TextMismatches),
                ("类型", KindMismatches), ("说话人", SpeakerMismatches), ("语音", VoiceMismatches),
                ("脚本或规则异常", UnreadableRulesOrScripts), ("有台词而未核对的脚本", UncheckedDialogueScripts) }
                .Where(pair => pair.Item2 > 0).Select(pair => $"{pair.Item1} {pair.Item2:N0}");
            string status = string.Join(" · ", gaps.Prepend(counts));
            if (BinaryMappings is { } mapping)
                status += mapping.State == "conflict" ? " · 编译脚本映射冲突，请复核原件及见证" :
                    $" · 编译脚本映射 {mapping.Records} 项，字节读回 {mapping.ByteDecoded} 项，外部自报 {mapping.ExternalOnly} 项。语义和完整性未独立验证。";
            return host.Length == 0 ? status : host + " · " + status;
        }
    }
}

internal static class ScriptWitnessAudit
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private sealed record Rule(ScriptWitnessRule Declaration, Regex Line, Regex Entries, bool HasSpeaker, bool HasVoice);

    internal static string Raw(DialogueLine row) => row.RawText.Length == 0 ? row.Original : row.RawText;
    internal static bool ValidReading(DialogueLine row) => SameReading(Raw(row), row.Original);
    private static string Display(string raw) => raw.Replace(@"\n", "\n", StringComparison.Ordinal);
    internal static bool SameReading(string raw, string display) => raw == display || Display(raw) == display;

    internal static void Validate(ScriptWitness[]? witnesses)
    {
        if (witnesses == null) return;
        if (witnesses.Length is 0 or > 512)
            throw new InvalidDataException("scriptWitnesses 需要 1 到 512 份源脚本声明。");
        var ids = new HashSet<string>(Names);
        foreach (var witness in witnesses)
        {
            if (witness == null || string.IsNullOrWhiteSpace(witness.SourceScript) || witness.SourceScript.Length > 2048 ||
                !ids.Add(witness.SourceScript.Replace('\\', '/')) || witness.Rules is not { Length: > 0 and <= 16 })
                throw new InvalidDataException("scriptWitnesses 的 sourceScript 必须唯一，每份脚本需要 1 到 16 条规则。");
            foreach (var rule in witness.Rules) _ = Compile(rule);
        }
    }

    private static Rule Compile(ScriptWitnessRule spec)
    {
        if (spec == null || spec.Kind is not ("message" or "choice" or "voice-call") ||
            string.IsNullOrWhiteSpace(spec.LinePattern) || spec.LinePattern.Length > 1024 ||
            spec.EntriesPattern is { Length: 0 or > 1024 } ||
            spec.VoiceRoot is { } root && (root.Length > 512 || root.Length == 0 ||
                root.Replace('\\', '/').Split('/').Any(part => part.Length == 0 || part is "." or ".." || part.Contains(':'))))
            throw new InvalidDataException("scriptWitnesses.rules 需要有效的 kind、linePattern 和可选的 entriesPattern。");
        try
        {
            const RegexOptions options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;
            var line = new Regex(spec.LinePattern, options, TimeSpan.FromMilliseconds(500));
            var entries = spec.EntriesPattern == null ? line :
                new Regex(spec.EntriesPattern, options, TimeSpan.FromMilliseconds(500));
            var groups = entries.GetGroupNames();
            if (spec.Kind != "voice-call" && !groups.Contains("text", StringComparer.Ordinal))
                throw new InvalidDataException("scriptWitnesses 消息与选项规则必须捕获 text 字段。");
            return new(spec, line, entries, groups.Contains("speaker"), groups.Contains("voice"));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("scriptWitnesses 正则规则不受支持：" + error.Message, error);
        }
    }

    internal static ScriptAcceptance Evaluate(ProjectSession project, CancellationToken token)
    {
        var host = HostScriptAudit.Review(project, token);
        var maps = project.Document.CoExtraction?.ScriptMaps;
        // Review checks every linked row, including order, offsets, hashes and unexpected additions.
        // A path, a kind or a cached previous result alone cannot exempt a row from the ordinary audit.
        var mapping = maps is { Length: > 0 } ? ScriptMapAudit.Review(project, maps, token) : null;
        var mapped = mapping?.State == "mapped" ? maps!.Select(m => m.WitnessScript).ToHashSet(Names) : new HashSet<string>(Names);
        int mappedCount = mapped.Count;
        if (host != null) mapped.UnionWith(host.Witnesses);
        var report = EvaluateRules(project, token, mapped, host?.Sources);
        string state = mapping != null || host is { Conflicts: > 0 } ? "needs-review" :
            host != null && report.State == "unrecorded"
                ? report.UncheckedDialogueScripts == 0 ? "host-witnessed" : "needs-review"
                : report.State;
        return report with { State = state, HostScripts = host, BinaryMappings = mapping, MappedWitnessScripts = mappedCount };
    }

    private static ScriptAcceptance EvaluateRules(ProjectSession project, CancellationToken token, HashSet<string> mapped,
        HashSet<string>? sources)
    {
        var declarations = project.Document.CoExtraction?.ScriptWitnesses ?? [];
        var sourceRows = project.Lines.Where(row => row.ExternalSource != null && mapped?.Contains(row.SourceScript) != true)
            .ToLookup(row => row.SourceScript, Names);
        var assets = project.Assets.Where(asset => asset.Kind == "script" && asset.ExternalReview?.IsMetadata != true &&
            !mapped.Contains(asset.Id) && sources?.Contains(asset.Id) != true).ToLookup(asset => asset.Id, Names);
        if (declarations.Length == 0)
            return new("unrecorded", 0, 0, sourceRows.Count, assets.Count, null, null, null, null, null, 0, 0, 0, 0, 0, 0, 0, []);
        Validate(declarations);
        var checkedIds = new HashSet<string>(Names);
        int read = 0, messages = 0, choices = 0, explicitVoices = 0, bound = 0, calls = 0;
        int missing = 0, extra = 0, texts = 0, kinds = 0, speakers = 0, voices = 0, invalid = 0;
        var examples = new List<ScriptAuditLocation>();
        var compiled = new Dictionary<ScriptWitnessRule, Rule>();
        foreach (var witness in declarations)
        {
            token.ThrowIfCancellationRequested();
            string id = witness.SourceScript.Replace('\\', '/');
            var asset = assets[id].Take(2).ToArray();
            var lines = asset.Length == 1 ? CoExtractionProject.ReadVerifiedScript(project.Root, asset[0], token) : null;
            if (lines == null) { invalid++; Note(id, 0, "source-unverified"); continue; }
            checkedIds.Add(id);
            read++;
            var byLine = sourceRows[id].ToLookup(row => row.SourceLine);
            var rules = witness.Rules.Select(spec =>
            {
                if (!compiled.TryGetValue(spec, out var rule)) compiled.Add(spec, rule = Compile(spec));
                return rule;
            }).ToArray();
            int supported = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                int position = i + 1;
                int seen = 0;
                var rows = byLine[position].ToArray();
                try
                {
                    foreach (var rule in rules)
                    {
                        var marker = rule.Line.Match(lines[i]);
                        if (!marker.Success) continue;
                        if (rule.Declaration.Kind == "voice-call") { calls++; supported++; continue; }
                        var entry = rule.Declaration.EntriesPattern == null ? marker : rule.Entries.Match(lines[i]);
                        if (!entry.Success) { invalid++; Note(id, position, "no-entry"); }
                        for (; entry.Success; entry = entry.NextMatch())
                        {
                            if (!entry.Groups["text"].Success || entry.Groups["text"].Length == 0)
                            { invalid++; Note(id, position, "empty-text-capture"); break; }
                            supported++;
                            bool choice = rule.Declaration.Kind == "choice";
                            if (choice) choices++; else messages++;
                            string voice = entry.Groups["voice"].Value;
                            if (voice.Length > 0) explicitVoices++;
                            if (seen >= rows.Length) { missing++; Note(id, position, "missing-entry"); }
                            else
                            {
                                var row = rows[seen];
                                string raw = entry.Groups["text"].Value;
                                if (Raw(row) != raw || row.Original != (rule.Declaration.EscapedNewlines ? Display(raw) : raw))
                                { texts++; Note(id, position, "text-or-order"); }
                                string speaker = entry.Groups["speaker"].Value;
                                if (choice ? row.Kind != "choice" : rule.HasSpeaker
                                        ? row.Kind != (speaker.Length > 0 ? "dialogue" : "narration")
                                        : row.Kind is not ("dialogue" or "narration"))
                                { kinds++; Note(id, position, "kind"); }
                                if (rule.HasSpeaker && row.Speaker != speaker)
                                { speakers++; Note(id, position, "speaker"); }
                                if (rule.HasVoice && voice.Length > 0)
                                {
                                    string relative = voice.Replace('\\', '/');
                                    if (rule.Declaration.VoiceRoot is { } prefix) relative = prefix.Replace('\\', '/') + "/" + relative;
                                    if (row.VoicePaths.Count > 0 && row.ExternalVoiceSha256?.Length == 64 &&
                                        (Names.Equals(relative, row.ExternalVoiceAssetId) ||
                                         Names.Equals(relative, row.VoiceName.Replace('\\', '/')))) bound++;
                                    else { voices++; Note(id, position, "voice-binding"); }
                                }
                            }
                            seen++;
                            if (rule.Declaration.EntriesPattern == null) break;
                        }
                    }
                }
                catch (RegexMatchTimeoutException) { invalid++; Note(id, position, "rule-timeout"); }
                if (seen < rows.Length) { extra += rows.Length - seen; Note(id, position, "extra-entry"); }
            }
            foreach (var beyond in byLine.Where(group => group.Key <= 0 || group.Key > lines.Length))
            { extra += beyond.Count(); Note(id, beyond.Key, "line-out-of-range"); }
            if (supported == 0) { invalid++; Note(id, 0, "no-matched-instructions"); }
        }
        int uncheckedScripts = sourceRows.Count(group => !checkedIds.Contains(group.Key));
        string state = read < declarations.Length || missing + extra + texts + kinds + speakers + voices + invalid + uncheckedScripts > 0
            ? "needs-review" : "matched-declared-rules";
        return new(state, declarations.Length, read, uncheckedScripts, assets.Count - checkedIds.Count, messages, choices, explicitVoices, bound, calls,
            missing, extra, texts, kinds, speakers, voices, invalid, examples);

        void Note(string source, int line, string reason)
        {
            if (examples.Count < 32) examples.Add(new(source, line, reason));
        }
    }

    internal static void Refresh(ProjectSession project, List<string> warnings, CancellationToken token)
    {
        if (project.Document.CoExtraction is not { } origin) return;
        var report = Evaluate(project, token);
        origin.ScriptAcceptance = report;
        origin.ScriptAcceptanceRecordedUtc = DateTimeOffset.UtcNow;
        if (report.State == "needs-review") warnings.Add("源剧本与已登记文案存在待核项，详见 scriptAcceptance。");
    }
}
