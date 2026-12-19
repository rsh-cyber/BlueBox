using BlueBox.Core;

namespace BlueBox.Desktop;

internal sealed class ProjectBrowseView
{
    internal const string Voiced = "有配音的台词";
    internal const string Indexed = "目录已对应的台词";
    internal const string Candidate = "候选配音的台词";
    internal const string UpdateText = "更新补丁文案";
    internal const string ExternalText = "外置语言文案";

    internal static string? SelectedLayer(string mode) => mode switch
    {
        "group:" + UpdateText => "patch",
        "group:" + ExternalText => "external",
        _ => null
    };

    private sealed class TextList
    {
        private readonly List<DialogueLine> rows;
        private readonly Dictionary<(string? Speaker, string? Route, string? Language), List<DialogueLine>> slices = [];

        internal TextList(List<DialogueLine> rows, bool speakers, bool routes, CancellationToken token, bool translations = false)
        {
            this.rows = rows;
            if (!speakers && !routes && !translations) return;
            foreach (var line in rows)
            {
                token.ThrowIfCancellationRequested();
                Index(line, null);
                if (translations && line.PatchReadings is { } readings)
                    foreach (var language in readings.Select(ReadingBucket).OfType<string>().Distinct(StringComparer.Ordinal))
                        Index(line, language);
            }

            void Index(DialogueLine line, string? language)
            {
                if (language != null) Add(slices, (null, null, language), line);
                if (speakers) Add(slices, (line.DisplaySpeaker, null, language), line);
                if (routes) Add(slices, (null, line.StoryRoute, language), line);
                if (speakers && routes) Add(slices, (line.DisplaySpeaker, line.StoryRoute, language), line);
            }
        }

        internal IEnumerable<string> Languages => slices.Keys
            .Where(key => key.Speaker == null && key.Route == null && key.Language != null).Select(key => key.Language!);

        internal List<DialogueLine> Get(string? speaker, string? route, string? language) => speaker == null && route == null && language == null
            ? rows : slices.GetValueOrDefault((speaker, route, language)) ?? [];
    }

    internal sealed record LanguageChoice(string? Bucket, string Name);
    internal sealed record StoryChoice(StorySelection Selection, string Name);
    internal StorySources? Sources { get; }
    internal StoryChoice[] StoryChoices { get; } = [];

    internal static string SourceLabel(StorySelection selection) => selection switch
    {
        StorySelection.Common => "公共（scn）",
        StorySelection.Adult => "分支（adult）",
        StorySelection.AllAge => "分支（allage）",
        StorySelection.WithAdult => "公共 + adult",
        StorySelection.WithAllAge => "公共 + allage",
        StorySelection.Unconfirmed => "来源未确认",
        _ => "所有版本（含重叠）"
    };

    internal sealed record Filter(string Mode, string Query, string? Speaker, string? Route, bool Suggestions,
        string? TranslationLanguage = null, StorySelection Version = StorySelection.All);
    internal sealed record FilterResult(List<AssetRecord>? Assets, List<DialogueLine>? Lines);

    private static readonly string[] NonStoryCategories = ["界面文案", "测试文案", "制作名单", "脚本资料"];
    private readonly Dictionary<string, List<AssetRecord>> assets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AssetRecord?> portraitPreviews = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AssetRecord?> portraitPrimaries = new(StringComparer.Ordinal);
    private readonly Dictionary<AssetRecord, string> alternateNames = [];
    private readonly Dictionary<string, TextList> text = new(StringComparer.Ordinal);
    private readonly TextList? suggestedText;

    internal ProjectSession Project { get; }
    internal string[] Speakers { get; }
    internal string[] Routes { get; }
    internal LanguageChoice[] TranslationLanguages { get; }
    internal string[] Categories { get; }
    internal int Images { get; }
    internal int Audio { get; }
    internal int StoryLines { get; }
    internal int VoicedStoryLines { get; }
    internal int BoundLines { get; }
    internal int BoundTracks { get; }
    internal int DistinctTracks { get; }
    internal int Suggestions { get; }
    internal bool HasPatch { get; }
    internal bool HasMeta => assets.ContainsKey("meta");
    internal bool HasDynamicPortraits => assets.ContainsKey("group:" + DynamicPortraitModels.Category);
    internal bool HasPgd { get; }
    internal bool UnconvertedPgd { get; }
    internal bool HasSceneAudio { get; }
    internal bool HasOrganizedReport { get; }
    internal bool CanRecheck { get; }
    internal List<AssetRecord> Videos { get; }
    internal int UnconvertedAsfVideos { get; }
    internal List<AssetRecord> Layers { get; }
    internal List<AssetRecord> AllImageLayers { get; }
    internal List<CompositionOutput> CompositionOutputs { get; }
    internal AssetRecord? FindPortraitPreview(string id) => portraitPreviews.GetValueOrDefault(id);
    internal AssetRecord? FindPortraitPrimary(string id) => portraitPrimaries.GetValueOrDefault(id);

    internal ProjectBrowseView(ProjectSession project, CancellationToken token)
    {
        Project = project;
        ResourceGroups.Apply(project, token);
        DialogueOrder.Apply(project, token);
        ProjectTextService.RefreshStages(project);
        if (project.Document.PackageCoverage.Count == 0 && !project.Document.Imported && project.Document.Engine == "Kirikiri / XP3" &&
            project.Assets.Count > 0 && project.Assets.All(asset => PackageCoverage.IsBootstrap(asset.Name)) &&
            project.Document.Status.StartsWith("提取完成", StringComparison.Ordinal))
            project.Document.Status = "旧项目仅导出启动脚本，主体资源待复查";
        token.ThrowIfCancellationRequested();

        var assetCategories = new HashSet<string>(StringComparer.Ordinal);
        var collapsed = new HashSet<string>(project.Document.CollapsedPatchScripts ?? [], StringComparer.OrdinalIgnoreCase);
        foreach (var asset in project.Assets)
        {
            token.ThrowIfCancellationRequested();
            assetCategories.Add(asset.BrowseCategory);
            if (!collapsed.Contains(asset.Id)) Add(assets, "all", asset);
            if (asset.Kind is not ("all" or "pending")) Add(assets, asset.Kind, asset);
            Add(assets, "group:" + asset.BrowseCategory, asset);
            if (MetaAssets.IsCategory(asset.BrowseCategory)) Add(assets, "meta", asset);
            if (DynamicPortraitModels.IsGeneratedPreview(asset) && !portraitPreviews.TryAdd(asset.Id,asset))
                portraitPreviews[asset.Id]=null;
            if (asset.DynamicPortraits?.Any(member=>member.Summary?.PreviewAssetId!=null)==true &&
                !portraitPrimaries.TryAdd(asset.Id,asset))portraitPrimaries[asset.Id]=null;
            if ((asset.IsImage && !asset.CanPreview) || asset.VideoIssue.Length > 0 || asset.Error.Length > 0 ||
                asset.ContentVerified == false)
                Add(assets, "pending", asset);
            if (asset.IsImage) Images++;
            if (asset.IsAudio) Audio++;
            if (asset.Name.EndsWith(".pgd", StringComparison.OrdinalIgnoreCase))
            {
                HasPgd = true;
                UnconvertedPgd |= !asset.CanPreview;
            }
            string name = asset.DisplayName;
            if (name != asset.Name) alternateNames[asset] = name;
        }
        Videos = assets.GetValueOrDefault("video") ?? [];
        UnconvertedAsfVideos = Videos.Count(a => a.ExternalMediaFormat is "wmv" or "asf" && a.VideoMp4.Length == 0);

        var labels = new HashSet<string>(StringComparer.Ordinal);
        var rows = new Dictionary<string, List<DialogueLine>>(StringComparer.Ordinal);
        var categories = new HashSet<string>(StringComparer.Ordinal);
        var tracks = new VoiceBindingTally();
        foreach (var line in project.Lines)
        {
            token.ThrowIfCancellationRequested();
            tracks.Add(line);
            if (line.IsSeparateStoryLayer)
            {
                string layer = line.SourceLayer == "patch" ? UpdateText : ExternalText;
                Add(rows, "group:" + layer, line);
                categories.Add(layer);
                labels.Add(line.DisplaySpeaker);
                continue;
            }
            if (line.HasPatchText) Add(rows, "patch-text", line);
            if (line.PatchSuggestion != null) Suggestions++;
            if (line.IsStoryText)
            {
                labels.Add(line.DisplaySpeaker);
                if (!line.PatchOnly) Add(rows, "story", line);
                if (line.VoicePaths.Count > 0) AddVoice(Voiced);
                if (line.VoiceCandidatePath.Length > 0) AddVoice(Candidate);
                if (line.IndexedVoiceEntries.Count > 0 && line.VoicePaths.Count == 0) AddVoice(Indexed);
            }
            else if (NonStoryCategories.Contains(line.TextFolder))
            {
                Add(rows, "group:" + line.TextFolder, line);
                categories.Add(line.TextFolder);
            }

            void AddVoice(string category)
            {
                Add(rows, "group:" + category, line);
                if (!line.PatchOnly) categories.Add(category);
            }
        }
        BoundLines = tracks.Lines;
        BoundTracks = tracks.Tracks;
        DistinctTracks = tracks.Distinct;
        IEnumerable<string> routes = project.Document.ScenarioRoutes.Values;
        if (project.Document.Engine is "Unity" or "Ren'Py")
            routes = routes.Concat(project.Lines.Where(line => line.NativeSection is { Length: > 0 } && line.StoryRoute.Length > 0)
                .Select(line => line.StoryRoute));
        var routeNames = routes.Distinct(StringComparer.Ordinal).ToArray();
        foreach (var (name, matches) in rows)
        {
            token.ThrowIfCancellationRequested();
            text.Add(name, new(matches, UsesSpeaker(name), UsesRoute(name) && routeNames.Length > 0, token, translations: name == "patch-text"));
        }
        if (Suggestions > 0 && rows.TryGetValue("patch-text", out var patch))
            suggestedText = new(patch.Where(line => line.PatchSuggestion != null).ToList(), true, routeNames.Length > 0, token, translations: true);
        TranslationLanguages = [new(null, "全部译文"), .. (text.GetValueOrDefault("patch-text")?.Languages ?? [])
            .OrderBy(EmbeddedMultilingualText.LanguagePriority).Select(bucket => new LanguageChoice(bucket, EmbeddedMultilingualText.LanguageDisplayName(bucket)))];
        StoryLines = rows.GetValueOrDefault("story")?.Count ?? 0;
        Sources = StorySources.Read(project, token);
        if (Sources is { } groups)
        {
            StoryChoice Choice(StorySelection selection, int count) => new(selection, $"{SourceLabel(selection)} · {count:N0}");
            StoryChoices = [
                Choice(StorySelection.All, StoryLines),
                Choice(StorySelection.WithAdult, groups.Common + groups.Adult),
                Choice(StorySelection.WithAllAge, groups.Common + groups.AllAge),
                Choice(StorySelection.Common, groups.Common),
                Choice(StorySelection.Adult, groups.Adult),
                Choice(StorySelection.AllAge, groups.AllAge),
                Choice(StorySelection.Unconfirmed, groups.Unconfirmed)
            ];
        }
        VoicedStoryLines = rows.GetValueOrDefault("group:" + Voiced)?.Count(line => !line.PatchOnly) ?? 0;
        HasPatch = rows.ContainsKey("patch-text");
        Speakers = ["全部说话人", .. labels.Order(StringComparer.CurrentCulture)];
        Routes = ["全部路线", .. routeNames];
        Categories = ["按类别筛选", .. new[] {UpdateText, ExternalText, Voiced, Indexed, Candidate, "界面文案", "测试文案"}.Where(categories.Contains),
            .. categories.Where(category => category is "制作名单" or "脚本资料"), .. assetCategories.Order()];
        AllImageLayers = ProjectComposition.Layers(project, allImages: true);
        Layers = AllImageLayers.Where(asset => asset.BrowseCategory == "立绘" ||
            (asset.BrowseCategory.Length == 0 && asset.Category == "立绘")).ToList();
        CompositionOutputs = project.Document.CompositionOutputs.Where(output =>
            SafeFiles.Within(output.Path, project.Root) && File.Exists(output.Path)).ToList();
        HasSceneAudio = project.Document.SceneAudioEvents > 0 && File.Exists(Path.Combine(project.Root, "诊断", "场景音频索引.html"));
        HasOrganizedReport = File.Exists(Path.Combine(project.Root, ProjectOrganizer.Folder, "整理报告.json"));
        CanRecheck = CanRecheckSource(project);
        token.ThrowIfCancellationRequested();
    }

    internal static bool CanRecheckSource(ProjectSession? project) => project is { Document.Imported: false } &&
        !CoExtractionProject.HasInstalledCoExtraction(project.Document) &&
        Path.IsPathFullyQualified(project.Document.SourceRoot) && Directory.Exists(project.Document.SourceRoot) &&
        (project.Document.SelectedDiscImage is not { } image ||
            Path.IsPathFullyQualified(image) && GameScanner.IsDiscImage(image) && File.Exists(image) &&
            SafeFiles.Within(image, project.Document.SourceRoot));

    private static void Add<TKey, T>(Dictionary<TKey, List<T>> groups, TKey name, T item) where TKey : notnull
    {
        if (!groups.TryGetValue(name, out var group)) groups.Add(name, group = []);
        group.Add(item);
    }

    internal static bool IsText(string mode) => UsesSpeaker(mode) ||
        mode is "group:界面文案" or "group:测试文案" or "group:制作名单" or "group:脚本资料";

    internal static bool UsesSpeaker(string mode) => UsesRoute(mode) || mode is
        "group:" + Voiced or "group:" + Candidate or "group:" + Indexed;

    internal static bool UsesRoute(string mode) => mode is "story" or "patch-text" || SelectedLayer(mode) != null;

    private static string? ReadingBucket(PatchReading reading) => string.IsNullOrWhiteSpace(reading.Text)
        ? null : EmbeddedMultilingualText.CanonicalLanguageBucket(reading.Language);

    internal static IEnumerable<PatchReading> TranslationReadings(DialogueLine line, string? language)
    {
        IEnumerable<PatchReading> readings = line.PatchReadings ?? [];
        if (language != null) readings = readings.Where(reading => ReadingBucket(reading) == language);
        return readings.OrderBy(reading => EmbeddedMultilingualText.LanguagePriority(reading.Language));
    }

    internal FilterResult Find(Filter filter, CancellationToken token)
    {
        bool hasQuery = filter.Query.Length > 0;
        bool Has(string value) => value.Contains(filter.Query, StringComparison.OrdinalIgnoreCase);
        if (IsText(filter.Mode))
        {
            var slice = filter.Suggestions ? suggestedText : text.GetValueOrDefault(filter.Mode);
            if (slice == null) return new(null, []);
            string? language = filter.Mode == "patch-text" ? filter.TranslationLanguage : null;
            var source = slice.Get(filter.Speaker, filter.Route, language);
            if (!hasQuery && filter.Version == StorySelection.All) return new(null, source);
            var lines = new List<DialogueLine>();
            foreach (var line in source)
            {
                token.ThrowIfCancellationRequested();
                if (filter.Version != StorySelection.All && Sources?.Includes(line, filter.Version) != true) continue;
                if (!hasQuery || Has(line.Original) || Has(line.DisplaySpeaker) || Has(line.Speaker) || Has(line.VoiceName) ||
                    Has(line.SourceScript) || Has(line.VoiceCall?.Script ?? "") || Has(line.ScriptCall?.Label ?? "") ||
                    line.OriginalLanguage != null && (Has(line.StoryRoute) || Has(line.OriginalLanguage)) ||
                    line.IndexedVoiceEntries.Any(Has) || filter.Mode == "patch-text" &&
                    (line.PatchReadings?.Any(p => (language == null || ReadingBucket(p) == language) &&
                     (Has(p.Text) || Has(p.Speaker) || p.Language != null && Has(p.Language) ||
                      p.PsbReference is { } linked && Has(linked.Caption))) == true ||
                     line.PsbReference is { } reference && Has(reference.Caption) || line.PatchSuggestion is { } candidate && Has(candidate.Text)))
                    lines.Add(line);
            }
            return new(null, lines);
        }

        if (!assets.TryGetValue(filter.Mode, out var candidates)) return new([], null);
        if (!hasQuery) return new(candidates, null);
        var matches = new List<AssetRecord>();
        foreach (var asset in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (Has(asset.Name) || Has(asset.BrowseCategory) || Has(asset.BrowseGroup) || Has(asset.Package) ||
                asset.DynamicPortraits?.Any(member => Has(member.Group)) == true ||
                alternateNames.TryGetValue(asset, out var name) && Has(name)) matches.Add(asset);
        }
        return new(matches, null);
    }
}
