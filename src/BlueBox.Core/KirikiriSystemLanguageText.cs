namespace BlueBox.Core;

internal static class KirikiriSystemLanguageText
{
    private const string Prefix = "syslangtext_";
    private const string Section = "!section";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    private sealed record Source(AssetRecord Asset, string Folder, string LanguageKey, string Language);
    private sealed record Entry(string Text, int Line);
    private sealed record Config(Source Source, Dictionary<(string Section, string Key), Entry> Entries);

    internal static bool IsScript(AssetRecord asset) => Identify(asset) != null;

    private static Source? Identify(AssetRecord asset)
    {
        if (asset.ParentResource != null ||
            StaticScenarioFiles.Member(asset.ArchiveMember ?? asset.OriginalName ?? asset.Name) is not { } member) return null;
        string file = Path.GetFileName(member);
        if (!file.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || !file.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
            return null;
        string key = file[Prefix.Length..^4];
        if (!EmbeddedMultilingualText.IsLanguageKey(key)) return null;
        int separator = member.LastIndexOf('/');
        return new(asset, separator < 0 ? "" : member[..separator], key, EmbeddedMultilingualText.CanonicalLanguageBucket(key)!);
    }

    internal static void Append(ProjectSession project, TextParsingReport report, List<DialogueLine> output, CancellationToken token)
    {
        var sources = project.Assets.Select(Identify).OfType<Source>().ToArray();
        if (sources.Length == 0) return;
        report.Mode += "与 KAGEX 系统界面多语配置";
        report.ScriptFiles += sources.Length;
        int remaining = 48 * 1024 * 1024;

        // The same member directory in a different package may belong to another edition.
        foreach (var package in sources.GroupBy(source => source.Asset.Package, Names))
        foreach (var folder in package.GroupBy(source => source.Folder, Names))
        {
            var configs = new List<Config>();
            foreach (var languageSources in folder.GroupBy(source => source.LanguageKey, Names))
            {
                token.ThrowIfCancellationRequested();
                Source[] candidates = languageSources.ToArray();
                if (candidates is not [var source])
                {
                    report.FailedScripts += candidates.Length;
                    report.Errors.Add($"{string.Join("、", candidates.Select(candidate => candidate.Asset.Id))}：同目录有多个同语种配置。");
                    continue;
                }
                try
                {
                    var asset = source.Asset;
                    if (asset.Error.Length != 0) throw new InvalidDataException("配置资产未通过提取核验。");
                    string body = KagScript.Decode(KagScript.ReadVerified(project.Root, asset), out string encoding);
                    if (body.Length > remaining) throw new InvalidDataException("本项目系统配置超出文本预算。");
                    remaining -= body.Length;
                    var entries = Parse(body, token, out int duplicates);
                    configs.Add(new(source, entries));
                    report.ParsedScripts++;
                    report.Scripts.Add(new { asset.Id, format = "KAGEX 系统界面文本", encoding, source.Language, keys = entries.Count, duplicates });
                    if (duplicates > 0) report.Errors.Add($"{asset.Id}：有 {duplicates} 个重复的节与键，无法确认对应值。");
                }
                catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
                {
                    report.FailedScripts++;
                    report.Errors.Add(source.Asset.Id + "：" + error.Message);
                }
            }
            if (configs.Count == 0) continue;

            Config primary = configs.OrderBy(config => PrimaryPriority(config.Source.Language))
                .ThenBy(config => config.Source.Asset.Id, Names).First();
            var alternatives = configs.Where(config => config != primary)
                .OrderBy(config => EmbeddedMultilingualText.LanguagePriority(config.Source.Language))
                .ThenBy(config => config.Source.Asset.Id, Names).ToArray();
            var keys = primary.Entries.Keys.Concat(alternatives.SelectMany(config => config.Entries.Keys)).Distinct();
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                primary.Entries.TryGetValue(key, out var original);
                string location = key.Section + "." + key.Key;
                string alignment = original == null ? "主语配置缺少此键" : "同键精确对齐";
                var readings = new List<PatchReading>();
                foreach (var alternative in alternatives)
                {
                    if (!alternative.Entries.TryGetValue(key, out var entry)) continue;
                    readings.Add(new(entry.Text, "", alternative.Source.Asset.Id, location, entry.Line,
                        $"{EmbeddedMultilingualText.SystemLanguageConfigEvidence} · {alignment} ({location}) · {alternative.Source.LanguageKey}")
                        { Language = alternative.Source.Language });
                }
                if (original == null && readings.Count == 0) continue;
                string script = original != null ? primary.Source.Asset.Id : readings[0].Script;
                int lineNumber = original?.Line ?? readings[0].Line;
                output.Add(new()
                {
                    Id = $"{script}#system-text:{lineNumber}", TextId = output.Count, SourceScript = script, SourceLine = lineNumber,
                    SourceScope = location, NativeSection = "界面文本 · " + key.Section, Kind = "system-text", VoiceStatus = "no-direct-reference",
                    Original = original?.Text ?? "", OriginalLanguage = original != null ? primary.Source.Language : null,
                    NativeSectionEvidence = $"{EmbeddedMultilingualText.SystemLanguageConfigEvidence} · {location}",
                    PatchOnly = original == null, PatchReadings = readings.Count > 0 ? readings : null,
                    Translation = EmbeddedMultilingualText.PreferredChinese(readings) ?? "",
                });
            }
        }
    }

    private static Dictionary<(string Section, string Key), Entry> Parse(string text, CancellationToken token, out int duplicates)
    {
        var entries = new Dictionary<(string Section, string Key), Entry>();
        var repeated = new HashSet<(string Section, string Key)>();
        string? section = null;
        bool sawSection = false;
        using var reader = new StringReader(text);
        int number = 0;
        while (reader.ReadLine() is { } row)
        {
            token.ThrowIfCancellationRequested();
            number++;
            var trimmed = row.AsSpan().Trim();
            if (trimmed.IsEmpty || trimmed[0] == '#') continue;
            if (trimmed.StartsWith(Section, StringComparison.Ordinal) &&
                (trimmed.Length == Section.Length || char.IsWhiteSpace(trimmed[Section.Length])))
            {
                var name = trimmed[Section.Length..].Trim();
                section = name.IsEmpty ? null : name.ToString();
                sawSection |= section != null;
                continue;
            }
            int delimiter = row.IndexOf('\t');
            if (section == null || delimiter <= 0 || trimmed[0] == '!') continue;
            var value = row.AsSpan(delimiter).TrimStart('\t');
            var key = row.AsSpan(0, delimiter);
            if (key.Trim().IsEmpty || value.Trim().IsEmpty) continue;
            var address = (section, key.ToString());
            if (!repeated.Contains(address) && !entries.TryAdd(address, new(value.ToString(), number)))
            {
                entries.Remove(address);
                repeated.Add(address);
            }
        }
        if (!sawSection) throw new InvalidDataException("缺少 !section 界面文本节。");
        duplicates = repeated.Count;
        return entries;
    }

    private static int PrimaryPriority(string language) => language switch
    {
        "ja" => 0,
        "en" => 1,
        "zh-Hans" => 2,
        "zh-Hant" => 3,
        _ => 4,
    };
}
