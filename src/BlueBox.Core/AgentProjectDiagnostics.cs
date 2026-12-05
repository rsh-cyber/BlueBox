namespace BlueBox.Core;

internal static class AgentProjectDiagnostics
{
    private static readonly HashSet<string> PendingCategories = new(StringComparer.Ordinal)
        { "其他图像", "其他音频", "其他", "其他资源", "待支持", "待解码资源" };

    internal sealed record CountByName(string Name, long Count);
    internal sealed record PackageExtension(string Extension, int PackageCount, long UnexportedEntries, int UnreadablePackages);
    internal sealed record PackageFacts(int TotalPackages, int MainPackages, int UnreadablePackages, long UnexportedEntries,
        long RejectedEntries, int PartialDirectories, IReadOnlyList<PackageExtension> ByContainerExtension,
        IReadOnlyDictionary<string, long> ProtectedUnverifiedByExtension, IReadOnlyList<PackageCoverage> Coverage)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        internal bool HasGaps => UnreadablePackages > 0 || UnexportedEntries > 0 || RejectedEntries > 0 || PartialDirectories > 0;
    }
    internal sealed record AssetCluster(string Category, string Prefix, int Count, IReadOnlyList<string> Samples);
    internal sealed record ClassificationFacts(IReadOnlyDictionary<string, int> Categories, int PendingAssets,
        IReadOnlyDictionary<string, int> PendingByCategory, IReadOnlyList<AssetCluster> Clusters);
    internal sealed record DialogueFacts(int ScriptFiles, int? ParsedScripts, int? FailedScripts, int Lines, int StoryLines,
        int NamedLines, int DistinctSpeakers, int NarrationLines, int UnresolvedSpeakerLines, int DeclaredSpeakerLines,
        int VoiceLinks, int UnvoicedLines, int MissingVoiceReferences, int UnalignedTranslations, int MissingDependencies,
        int TranslatedLines, IReadOnlyDictionary<string, int> TranslationLanguages, int? UnparsedScripts, string ReportState);
    internal sealed record ModelFacts(int Models, int L2Previews, int L1Fallbacks, IReadOnlyList<CountByName> FallbackReasons);
    internal sealed record MetaFacts(int Assets, IReadOnlyDictionary<string, int> Categories, int ScriptDropAssets);
    internal sealed record Facts(PackageFacts Packages, ClassificationFacts Classification, DialogueFacts Dialogue,
        ModelFacts DynamicPortraits, MetaFacts Meta);
    private sealed record Recommendation(string Id, string Description, long Count);

    internal static AgentResult Diagnose(ProjectSession project, int sampleLimit, CancellationToken token)
    {
        string reportPath = SafeFiles.Child(project.Root, Path.Combine("诊断", "文案解析报告.json"));
        ProjectOrganizer.CheckPath(project.Root, reportPath);
        var report = File.Exists(reportPath) ? DataJson.Load<TextParsingReport>(reportPath) : null;
        var facts = Analyze(project, report, sampleLimit, token);
        var packages = facts.Packages;
        var classification = facts.Classification;
        var dialogue = facts.Dialogue;
        var recommendations = new List<Recommendation>();
        Add("external-archive-unpack", "核对未读封包和缺失条目，使用对该格式已有授权的可复核读取办法。",
            packages.UnreadablePackages + packages.UnexportedEntries + packages.RejectedEntries +
            (packages.UnreadablePackages == 0 && packages.UnexportedEntries == 0 ? packages.PartialDirectories : 0));
        Add("add-external-xp3-profile", "核对已合法取得且版本匹配的 XP3 配置，可放入 Data/profiles 后重新扫描。",
            packages.Coverage.Count(row => !row.Temporary && row.Xp3Protection?.Status == "profile-unverified"));
        Add("classify-uncategorized-images", "按目录前缀采样并查实际脚本引用，确认图像用途。",
            classification.PendingByCategory.GetValueOrDefault("其他图像"));
        Add("classify-uncategorized-audio", "按目录前缀采样并查实际音频调用，确认音轨用途。",
            classification.PendingByCategory.GetValueOrDefault("其他音频"));
        Add("classify-unhandled-resources", "查看未分类或待支持的资源与实际格式。",
            classification.PendingAssets - classification.PendingByCategory.GetValueOrDefault("其他图像") -
            classification.PendingByCategory.GetValueOrDefault("其他音频"));
        Add("parse-unhandled-scripts", "检查脚本解析报告、封包里的编译态剧本和可证文案入口。",
            (dialogue.FailedScripts ?? 0) + (dialogue.UnparsedScripts ?? (dialogue.Lines == 0 ? dialogue.ScriptFiles : 0)));
        Add("resolve-speakers", "检查未核对说话人的角色声明、独立名单及脚本指令。", dialogue.UnresolvedSpeakerLines);
        Add("resolve-voice-references", "核对缺失或歧义的语音引用与已导出音轨。", dialogue.MissingVoiceReferences);
        Add("resolve-resource-dependencies", "对照脚本和封包覆盖报告查缺失资源。", dialogue.MissingDependencies);
        Add("align-unpaired-translations", "为独立译文查找经结构或标识验证的原句。", dialogue.UnalignedTranslations);
        Add("review-dynamic-portrait-preview", "查看静态预览回退理由，保留可验证的模型与纹理。",
            facts.DynamicPortraits.FallbackReasons.Where(reason => reason.Name != "模型以成套归档呈现").Sum(reason => reason.Count));
        return new(new
        {
            project = project.Root, project.Document.Title, project.Document.Engine, project.Document.Status,
            inferenceMode = "rules", assets = project.Assets.Count, facts.Packages, facts.Classification, facts.Dialogue,
            facts.DynamicPortraits, facts.Meta, recommendedActions = recommendations,
        }, recommendations.Count > 0 ? 2 : 0, recommendations.Count > 0 ? ["项目含可分派的待核项，详见 recommendedActions。"] : []);

        void Add(string id, string description, long count)
        {
            if (count > 0) recommendations.Add(new(id, description, count));
        }
    }

    internal static Facts Analyze(ProjectSession project, TextParsingReport? text, int? sampleLimit, CancellationToken token)
    {
        if (project.Assets.Any(asset => asset.BrowseCategory.Length == 0))
            ResourceGroups.Apply(project, token);
        return new(Packages(project.Document.PackageCoverage), Classification(project.Assets, sampleLimit),
            Dialogue(project, text, token), Portraits(project, token), Meta(project.Assets));
    }

    private static PackageFacts Packages(IReadOnlyList<PackageCoverage> rows)
    {
        var main = rows.Where(row => !row.Temporary).ToArray();
        var byExtension = main.GroupBy(row => Extension(row.Source), StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new PackageExtension(group.Key, group.Count(), group.Sum(row => row.Unexported),
                group.Count(row => !row.DirectoryReadable))).ToArray();
        var unverified = main.SelectMany(row => row.Xp3Protection?.UnverifiedByExtension ?? EmptyExtensions)
            .GroupBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase).OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Sum(entry => (long)entry.Value), StringComparer.OrdinalIgnoreCase);
        return new(rows.Count, main.Length, main.Count(row => !row.DirectoryReadable), main.Sum(row => row.Unexported),
            main.Sum(row => (long)row.RejectedEntries), main.Count(row => row.DirectoryIsPartial), byExtension, unverified, rows);
    }

    private static readonly IReadOnlyDictionary<string, int> EmptyExtensions = new Dictionary<string, int>();

    private static string Extension(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return extension.Length > 0 ? extension : "(无扩展名)";
    }

    private static ClassificationFacts Classification(IReadOnlyList<AssetRecord> assets, int? sampleLimit)
    {
        var areas = assets.GroupBy(Category, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count());
        var pending = areas.Where(pair => PendingCategories.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
        var groups = sampleLimit is not int limit ? [] : assets.Where(asset => pending.ContainsKey(Category(asset)))
            .GroupBy(asset => (Category: Category(asset), Prefix: Prefix(asset.Name)))
            .Select(group => new AssetCluster(group.Key.Category, group.Key.Prefix, group.Count(),
                group.Select(asset => asset.Id).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(limit).ToArray()))
            .OrderByDescending(group => group.Count).ThenBy(group => group.Category, StringComparer.Ordinal)
            .ThenBy(group => group.Prefix, StringComparer.Ordinal).ToArray();
        return new(areas, pending.Values.Sum(), pending, groups);
    }

    private static string Prefix(string name)
    {
        var segments = name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length <= 1 ? "(根目录)" : string.Join('/', segments.Take(Math.Min(2, segments.Length - 1)));
    }

    private static string Category(AssetRecord asset) => asset.BrowseCategory.Length > 0 ? asset.BrowseCategory : asset.Category;

    private static DialogueFacts Dialogue(ProjectSession project, TextParsingReport? report, CancellationToken token)
    {
        var lines = project.Lines;
        var story = lines.Where(line => line.IsStoryText && !line.PatchOnly).ToArray();
        var namedScope = project.Document.Engine is "Kirikiri / XP3" or StaticScenarioFiles.Renpy or UnityGame.Engine
            ? (IEnumerable<DialogueLine>)story : lines;
        var named = namedScope.Where(line => line.Speaker.Length > 0).ToArray();
        int scripts = report is { ScriptFiles: > 0 } ? report.ScriptFiles : project.Assets.Count(asset => asset.Kind == "script");
        int voiceLinks = lines.Count(line => line.VoicePaths.Count > 0);
        var languages = new Dictionary<string, int>(StringComparer.Ordinal);
        var lineLanguages = new HashSet<string>(StringComparer.Ordinal);
        int translatedLines = 0;
        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            lineLanguages.Clear();
            bool translated = !string.IsNullOrWhiteSpace(line.Translation);
            foreach (var reading in line.PatchReadings ?? [])
            {
                if (string.IsNullOrWhiteSpace(reading.Text)) continue;
                translated = true;
                if (EmbeddedMultilingualText.CanonicalLanguageBucket(reading.Language) is { } language && lineLanguages.Add(language))
                    languages[language] = languages.GetValueOrDefault(language) + 1;
            }
            if (translated) translatedLines++;
        }
        return new(scripts, report?.ParsedScripts, report?.FailedScripts, lines.Count, story.Length,
            named.Length, named.Select(line => line.Speaker).Distinct(StringComparer.Ordinal).Count(),
            story.Count(line => line.SpeakerBindingStatus == "narrator"),
            story.Count(line => line.SpeakerBindingStatus is "conflict" or "unresolved" or "missing"),
            story.Count(line => line.SpeakerBindingStatus == "unresolved" && line.DeclaredSpeaker is { Length: > 0 }),
            voiceLinks, lines.Count - voiceLinks,
            story.Count(line => line.VoiceStatus is "missing-reference" or "ambiguous-reference"),
            lines.Count(line => line.PatchOnly), project.Document.MissingDependencies,
            translatedLines, languages.OrderBy(pair => EmbeddedMultilingualText.LanguagePriority(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            report == null ? null : Math.Max(0, scripts - report.ParsedScripts - report.FailedScripts),
            report?.State ?? "unrecorded");
    }

    private static ModelFacts Portraits(ProjectSession project, CancellationToken token)
    {
        var members = project.Assets.SelectMany(asset => (asset.DynamicPortraits ?? [])
            .Where(member => member.Summary != null).Select(member => (Asset: asset, Member: member)))
            .DistinctBy(row => row.Member.ModelId, StringComparer.OrdinalIgnoreCase).ToArray();
        var assets = project.Assets.ToLookup(asset => asset.Id, StringComparer.OrdinalIgnoreCase);
        var reasons = new Dictionary<string, long>(StringComparer.Ordinal);
        int previews = 0;
        foreach (var (asset, member) in members)
        {
            token.ThrowIfCancellationRequested();
            var summary = member.Summary!;
            string reason = summary.PreviewSkipReason ?? "模型以成套归档呈现";
            if (summary.PreviewAssetId is {} id)
            {
                var match = assets[id].Take(2).ToArray();
                if (match.Length == 1 && DynamicPortraitModels.IsPreviewFor(asset, member, match[0]))
                {
                    try
                    {
                        using var preview = DynamicPortraitModels.OpenVerifiedPreview(project.Root, match[0], asset, token);
                        previews++;
                        continue;
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) { }
                }
                reason = "静态预览文件或源模型未通过完整性核验。";
            }
            reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
        }
        return new(members.Length, previews, members.Length - previews,
            reasons.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new CountByName(pair.Key, pair.Value)).ToArray());
    }

    private static MetaFacts Meta(IReadOnlyList<AssetRecord> assets)
    {
        var subset = assets.Where(asset => MetaAssets.IsCategory(Category(asset)) ||
            asset.Meta != null || asset.MetaScriptDrops is { Count: > 0 }).ToArray();
        return new(subset.Length, subset.GroupBy(asset => asset.Meta?.Category ?? Category(asset), StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count()),
            subset.Count(asset => asset.MetaScriptDrops is { Count: > 0 }));
    }
}
