using System.Security.Cryptography;

namespace BlueBox.Core;

internal static class UnityScenario
{
    internal const int Revision = 2;
    internal const string ExactPairEvidence = "键控精确对齐";

    private sealed record Source(AssetRecord Asset, UnityDialogueContent Content, string Family, string? Locale,
        string Label, string Location, string? DeclaredSource);
    private sealed record LocalizedRow(Source Source, UnityDialogueRow Row, string? Locale)
    {
        internal (string Label, string? Key) Key => (Row.Label, Row.Key);
        internal bool Displayable => !string.IsNullOrWhiteSpace(Row.Text);
    }

    internal static void Run(ProjectSession project, TextParsingReport report, CancellationToken token)
    {
        report.Mode = "Unity TypeTree / 只读 Managed 元数据 / 结构化 TextAsset";
        var assets = project.Assets.OrderBy(asset => asset.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        var candidates = assets.Where(asset => asset.UnityClassId == 114 && asset.UnityScript != null ||
            asset.UnityClassId == 49 && UnityStructuredText.IsCandidate(asset)).ToArray();
        var manifests = assets.Where(asset => asset.UnityClassId == 114 && asset.UnityScript?.Locales is { Length: > 0 and <= 128 }).ToArray();
        var declared = new HashSet<string>(StringComparer.Ordinal);
        var defaults = new HashSet<string>(StringComparer.Ordinal);
        foreach (var manifest in manifests)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                ReadAsset(project.Root, manifest);
                var metadata = manifest.UnityScript!;
                foreach (string locale in metadata.Locales!)
                    if (locale is not null && UnityDialogueNames.LocaleToken(locale) is { } code) declared.Add(code);
                if (metadata.DefaultLocale is { } defaultLocale && declared.Contains(defaultLocale)) defaults.Add(defaultLocale);
            }
            catch (Exception error) when (ReadFailure(error))
            {
                report.Errors.Add(manifest.Id + "：" + error.Message);
            }
        }
        using var managed = new UnityManagedTypeTrees(project, token);
        var sources = new List<Source>();
        var speakerSources = new List<UnitySpeakerData>();
        var roles = new Dictionary<UnityTextLayout, (bool Dialogue, bool SpeakerData)>(ReferenceEqualityComparer.Instance);
        int inspected = 0;
        foreach (var asset in candidates)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                bool behaviour = asset.UnityClassId == 114;
                if (asset.DecodedSize > UnityDialogueNames.MaxBytes && asset.UnityScript?.Layout == null) continue;
                UnityTextLayout? layout = null;
                string? layoutEvidence = null;
                bool dialogue = true, speakerData = false;
                if (behaviour)
                {
                    layout = managed.Resolve(asset, out layoutEvidence);
                    if (layout == null) continue;
                    if (!roles.TryGetValue(layout, out var role))
                    {
                        role = LegacyArchives.UnityTextRoles(layout);
                        roles.Add(layout, role);
                    }
                    (dialogue, speakerData) = role;
                    if (!dialogue && !speakerData) continue;
                }
                report.ScriptFiles++;
                byte[] bytes = ReadAsset(project.Root, asset);
                if (speakerData)
                {
                    var metadata = asset.UnityScript!;
                    string layoutSource = layoutEvidence ?? "内嵌 TypeTree";
                    string sourceEvidence = $"{asset.Id} · {metadata.Name ?? asset.Name} · {metadata.Member} pathID={metadata.PathId} · {layoutSource}";
                    try
                    {
                        var data = LegacyArchives.ReadUnitySpeakerData(bytes, layout!, sourceEvidence, token);
                        speakerSources.Add(data);
                        report.Scripts.Add(new
                        {
                            source = asset.Id, name = metadata.Name ?? asset.Name, format = "Unity MonoBehaviour (114) 说话人证据",
                            member = metadata.Member, pathId = metadata.PathId, layout = layoutSource,
                            instructions = data.Instructions.Count, declarations = data.Declarations.Count
                        });
                        if (!dialogue) report.ParsedScripts++;
                    }
                    catch (Exception error) when (dialogue && ReadFailure(error))
                    {
                        report.Pending.Add($"{asset.Id} · 说话人证据待核 · {error.Message}");
                    }
                }
                if (!dialogue) continue;
                var content = behaviour
                    ? LegacyArchives.ReadUnityMonoBehaviour(bytes, layout!, token)
                    : UnityStructuredText.Read(bytes, asset.UnityVirtualPath ?? asset.OriginalName ?? asset.Name, token);
                if (content == null) continue;
                var source = Identify(asset, content, declared, managed.FindScript(asset));
                sources.Add(source);
                report.ParsedScripts++;
                report.Scripts.Add(new
                {
                    source = asset.Id, name = asset.UnityScript?.Name ?? asset.UnityVirtualPath ?? asset.Name,
                    format = content.Format, locale = source.Locale, member = asset.UnityScript?.Member,
                    pathId = asset.UnityScript?.PathId, script = source.Location, scriptTypeHash = asset.UnityScript?.ScriptTypeHash, layout = layoutEvidence,
                    labels = content.Rows.Select(row => row.Label).Where(label => label.Length > 0).Distinct(StringComparer.Ordinal).Count(),
                    rows = content.Rows.Count, blanks = content.Rows.Count(row => string.IsNullOrWhiteSpace(row.Text))
                });
            }
            catch (Exception error) when (ReadFailure(error))
            {
                report.FailedScripts++;
                report.Errors.Add(asset.Id + "：" + error.Message);
            }
            finally
            {
                report.Progress?.Report(new() { Stage = "核对 Unity 文案", Message = asset.Name,
                    Current = ++inspected, Total = candidates.Length });
            }
        }

        CollapseReplicatedTables(sources, report, token);
        var speakers = new UnitySpeakerBindings(speakerSources, sources.SelectMany(source => source.Content.Rows
            .Where(row => row.Key != null).Select(row => (source.Family, row.Label, row.Key!, row.Locale ?? source.Locale))));
        var lines = new List<DialogueLine>();
        string? defaultLocaleForProject = defaults.Count == 1 ? defaults.Single() : null;
        foreach (var family in sources.GroupBy(source => source.Family, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            PairFamily(family, defaultLocaleForProject, speakers, lines, token);
        }

        if (!assets.Any(asset => asset.UnityClassId is 114 or 115) &&
            assets.Any(asset => asset.UnityVirtualPath != null || asset.UnityClassId == 49))
            report.Pending.Add("此提取结果没有 MonoBehaviour 的 TypeTree 索引。重新提取 Unity 原封包后可解析其中的序列化台词。");
        report.LiteralStrings = sources.Sum(source => source.Content.Rows.Count);
        report.State = lines.Count == 0 ? "unavailable" : "partial";
        try { if (!ScenarioText.SaveNativeParsed(project, lines, report, token)) return; }
        catch (IOException error)
        {
            report.Errors.Add(error.Message);
            report.State = project.Document.TextSupport;
            return;
        }
        report.DisplayFragments = lines.Count;
        project.Document.StringCount = report.LiteralStrings;
        project.Document.TextSupport = report.State;
        project.Document.VoiceSupport = "unavailable";
        int baseline = lines.Count(line => !line.PatchOnly);
        int paired = lines.Count(line => !line.PatchOnly && line.PatchReadings is { Count: > 0 });
        int named = lines.Count(line => !line.PatchOnly && line.SpeakerBindingStatus == "named");
        int narrator = lines.Count(line => !line.PatchOnly && line.SpeakerBindingStatus == "narrator");
        int unresolved = lines.Count(line => !line.PatchOnly && line.SpeakerBindingStatus == "unresolved");
        int conflict = lines.Count(line => !line.PatchOnly && line.SpeakerBindingStatus == "conflict");
        int missing = baseline - named - narrator - unresolved - conflict;
        if (baseline > 0)
            report.Pending.Add($"Unity 原文说话人 · {named:N0} 条已绑定 · {narrator:N0} 条确认旁白 · " +
                $"{unresolved:N0} 条显示名未解析 · {conflict:N0} 条证据冲突 · {missing:N0} 条缺少匹配指令");
        project.Document.TextStatus = baseline == 0 ? "未检出经结构验证的 Unity 台词" :
            $"{baseline:N0} 条 Unity 文案" + (paired > 0 ? $"，{paired:N0} 条附精确对齐译文" : "");
    }

    private static bool ReadFailure(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or OverflowException;

    private static void CollapseReplicatedTables(List<Source> sources, TextParsingReport report, CancellationToken token)
    {
        var typed = sources.Where(source => source.Asset is { UnityClassId: 114, UnityScript: { ScriptTypeHash.Length: 32, Name.Length: > 0 } } &&
            source.Locale != null && source.Content.Rows.Count > 0).ToArray();
        var stripped = typed.Where(source => source.Asset.UnityScript is { ManagedFormat: not null, Layout: null }).ToArray();
        if (stripped.Length == 0) return;

        var embedded = typed.Where(source => source.Asset.UnityScript!.Layout != null).ToLookup(Identity);
        var families = sources.ToLookup(source => source.Family, StringComparer.OrdinalIgnoreCase);
        var replicated = new HashSet<Source>(ReferenceEqualityComparer.Instance);
        foreach (var source in stripped)
        {
            token.ThrowIfCancellationRequested();
            if (families[source.Family].Skip(1).Any()) continue;
            var matches = embedded[Identity(source)].Where(other => SameTable(source.Content, other.Content, token)).Take(2).ToArray();
            if (matches is not [var canonical] || !families[canonical.Family].Select(other => other.Locale).OfType<string>()
                .Distinct(StringComparer.Ordinal).Skip(1).Any()) continue;

            replicated.Add(source);
            report.Scripts.Add(new
            {
                format = "Unity MonoBehaviour (114) 台词表副本",
                deduplicatedSource = source.Asset.Id, canonicalSource = canonical.Asset.Id, locale = source.Locale,
                scriptTypeHash = source.Asset.UnityScript!.ScriptTypeHash, rows = source.Content.Rows.Count,
                equivalence = "同名对象、脚本类型及语种一致，原序台词记录逐字段一致，含空行"
            });
        }
        sources.RemoveAll(replicated.Contains);

        static (string TypeHash, string Name, string? Locale) Identity(Source source) =>
            (source.Asset.UnityScript!.ScriptTypeHash!.ToUpperInvariant(), source.Label, source.Locale);
    }

    private static bool SameTable(UnityDialogueContent left, UnityDialogueContent right, CancellationToken token)
    {
        if (left.Locale != right.Locale || left.SourceLocale != right.SourceLocale || left.Rows.Count != right.Rows.Count) return false;
        for (int i = 0; i < left.Rows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var a = left.Rows[i];
            var b = right.Rows[i];
            if (a.Label != b.Label || a.Key != b.Key || a.Speaker != b.Speaker || a.Text != b.Text || a.Locale != b.Locale) return false;
        }
        return true;
    }

    private static byte[] ReadAsset(string root, AssetRecord asset)
    {
        if (!SafeFiles.Within(asset.RawPath, root)) throw new InvalidDataException("台词来源路径越出项目目录。");
        ProjectOrganizer.CheckPath(root, asset.RawPath);
        using var file = File.OpenRead(asset.RawPath);
        if (file.Length > UnityDialogueNames.MaxBytes) throw new InvalidDataException("台词对象大小超出支持范围。");
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (!asset.Sha256.Equals(Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("原始台词对象的 SHA-256 与项目索引不符。");
        return bytes;
    }

    private static Source Identify(AssetRecord asset, UnityDialogueContent content, IReadOnlySet<string> declared, AssetRecord? script)
    {
        var metadata = asset.UnityScript;
        string virtualPath = asset.UnityVirtualPath ?? asset.OriginalName ?? asset.Name;
        var components = virtualPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var objectName = UnityDialogueNames.Unlocalize(metadata?.Name ?? components.LastOrDefault() ?? asset.Name, declared);
        var leaf = UnityDialogueNames.Unlocalize(components.LastOrDefault() ?? asset.Name, declared);
        var directories = components.SkipLast(1).Select(name => UnityDialogueNames.Unlocalize(name, declared)).ToArray();
        var package = asset.Package.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(name => UnityDialogueNames.Unlocalize(name, declared)).ToArray();
        string? namedLocale = objectName.Locale ?? leaf.Locale ??
            directories.Reverse().FirstOrDefault(part => part.Locale != null).Locale ??
            package.Reverse().FirstOrDefault(part => part.Locale != null).Locale;
        string? locale = content.Locale ?? namedLocale;
        string stem = objectName.Stem.Length > 0 ? objectName.Stem : leaf.Stem;
        string identity = content.Format.Split(' ')[1];
        string location = "";
        if (metadata != null)
        {
            location = $"{metadata.Member} · pathID={metadata.PathId}";
            if (metadata.Script is { } pointer)
            {
                location += $" · m_Script fileID={pointer.FileId}, pathID={pointer.PathId}";
                if (script?.UnityScript is { ClassName: { Length: > 0 } type } resolved)
                {
                    string name = string.IsNullOrEmpty(resolved.Namespace) ? type : resolved.Namespace + "." + type;
                    location += " · MonoScript (115) " + name;
                    if (!string.IsNullOrEmpty(resolved.AssemblyName)) location += ", " + resolved.AssemblyName;
                    if (metadata.ScriptTypeHash == null) identity += "|" + name + "|" + resolved.AssemblyName;
                }
            }
            if (metadata.ScriptTypeHash != null) identity += "|" + metadata.ScriptTypeHash;
        }
        string packageFamily = string.Join('/', package.Select(part => part.Stem).Where(part => part.Length > 0));
        var familyPath = directories.Select(part => part.Stem).Where(part => part.Length > 0).Append(stem);
        string family = locale == null && content.Rows.All(row => row.Locale == null) || stem.Length == 0
            ? asset.Id : identity + "|" + packageFamily + "|" + string.Join('/', familyPath);
        string label = stem.Length == 0 ? (metadata?.Name ?? asset.Name) : stem;
        return new(asset, content, family, locale, label, location, content.SourceLocale);
    }

    private static void PairFamily(IEnumerable<Source> family, string? defaultLocale, UnitySpeakerBindings speakers,
        List<DialogueLine> lines, CancellationToken token)
    {
        var sources = family.ToArray();
        var rows = sources.SelectMany(source => source.Content.Rows.Select(row => new LocalizedRow(source, row, row.Locale ?? source.Locale))).ToArray();
        var locales = rows.Select(row => row.Locale).OfType<string>().Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var explicitSources = sources.Select(source => source.DeclaredSource).OfType<string>().Distinct(StringComparer.Ordinal).Take(2).ToArray();
        string? primary = explicitSources.Length == 1 && locales.Contains(explicitSources[0]) ? explicitSources[0] :
            defaultLocale != null && locales.Contains(defaultLocale) ? defaultLocale :
            locales.OrderBy(SourcePriority).ThenBy(locale => locale, StringComparer.Ordinal).FirstOrDefault();
        var originals = rows.Where(row => row.Locale == primary || row.Locale == null).ToArray();
        var keyedOriginals = UniqueKeys(originals);
        var variants = rows.Where(row => row.Locale != null && row.Locale != primary)
            .GroupBy(row => row.Locale!)
            .OrderBy(group => TranslationPriority(group.Key)).ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => UniqueKeys(group)).ToArray();
        var paired = new HashSet<LocalizedRow>(ReferenceEqualityComparer.Instance);
        foreach (var original in originals)
        {
            token.ThrowIfCancellationRequested();
            if (!original.Displayable) continue;
            var speaker = speakers.Resolve(original.Row);
            var line = ToLine(original, speaker);
            if (original.Locale == primary && original.Locale != null && original.Row.Key != null && keyedOriginals.TryGetValue(original.Key, out var unique) &&
                ReferenceEquals(unique, original))
            {
                foreach (var locale in variants)
                {
                    if (!locale.TryGetValue(original.Key, out var reading) || !reading.Displayable) continue;
                    (line.PatchReadings ??= []).Add(ToReading(reading, original, speaker.Name));
                    if (line.Translation.Length == 0 && !UnityDialogueNames.IsChinese(original.Locale) && UnityDialogueNames.IsChinese(reading.Locale))
                        line.Translation = reading.Row.Text;
                    paired.Add(reading);
                }
            }
            lines.Add(line);
        }
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (row.Locale == null || row.Locale == primary || !row.Displayable || paired.Contains(row)) continue;
            var speaker = speakers.Resolve(row.Row);
            var line = ToLine(row, speaker);
            line.PatchOnly = true;
            line.PatchReadings = [ToReading(row, null, speaker.Name)];
            lines.Add(line);
        }
    }

    private static Dictionary<(string Label, string? Key), LocalizedRow> UniqueKeys(IEnumerable<LocalizedRow> rows)
    {
        var map = new Dictionary<(string Label, string? Key), LocalizedRow>();
        var duplicate = new HashSet<(string Label, string? Key)>();
        foreach (var row in rows)
            if (row.Row.Key != null && !duplicate.Contains(row.Key) && !map.TryAdd(row.Key, row))
            {
                map.Remove(row.Key);
                duplicate.Add(row.Key);
            }
        return map;
    }

    private static int SourcePriority(string locale) => locale switch
    {
        "en-us" => 0, "en" => 1, "ja" or "ja-jp" => 2, "zh-cn" or "zh-hans" => 3, _ => 4
    };

    private static int TranslationPriority(string locale) => locale switch
    {
        "zh-cn" or "zh-hans" => 0, "zh-tw" or "zh-hant" => 1, "zh" => 2, _ => 3
    };

    private static DialogueLine ToLine(LocalizedRow value, UnitySpeaker speaker)
    {
        var (source, row, locale) = value;
        return new()
        {
            Id = $"UNITY:{source.Asset.Id}#{row.Line}",
            ScriptOffset = row.Offset, TextId = row.Line, Original = row.Text, RawText = row.Text, Speaker = speaker.Name,
            Kind = speaker.Kind, SpeakerBindingStatus = speaker.Status, SpeakerToken = speaker.Token, SpeakerEvidence = speaker.Evidence,
            OriginalLanguage = locale,
            SourceScript = source.Asset.Id, SourceLine = row.Line, SourceScope = source.Content.Format,
            NativeSection = row.Label.Length == 0 ? source.Label : row.Label, NativeSectionEvidence = Evidence(value),
            VoiceStatus = "no-direct-reference"
        };
    }

    private static PatchReading ToReading(LocalizedRow value, LocalizedRow? original, string speaker)
    {
        var (source, row, locale) = value;
        string proof = original == null ? "未找到唯一非空原文键" : ExactPairEvidence;
        string location = row.Offset >= 0 ? $"记录 {row.Line} @0x{row.Offset:X}" : $"记录 {row.Line}";
        string evidence = $"{source.Content.Format} {proof} · {Evidence(value)}";
        if (original != null) evidence += $" · {original.Locale} ↔ {locale}";
        return new(row.Text, row.Speaker.Length == 0 ? speaker : row.Speaker, source.Asset.Id, location, row.Line, evidence) { Language = locale };
    }

    private static string Evidence(LocalizedRow value) =>
        $"label={value.Row.Label}" + (value.Row.Key != null ? " · key=" + value.Row.Key : "");
}
