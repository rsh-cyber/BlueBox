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
        internal bool HasGaps => UnreadablePackages > 0 || UnexportedEntries > 0 || RejectedEntries > 0 ||
            PartialDirectories > 0 || Coverage.Any(row => row.SourceRole == "unknown");
    }
    internal sealed record AssetCluster(string Category, string Prefix, int Count, IReadOnlyList<string> Samples);
    internal sealed record ClassificationFacts(IReadOnlyDictionary<string, int> Categories, int PendingAssets,
        IReadOnlyDictionary<string, int> PendingByCategory, IReadOnlyList<AssetCluster> Clusters);
    internal sealed record DialogueFacts(int ScriptFiles, int? ParsedScripts, int? FailedScripts, int Lines, int StoryLines,
        int NamedLines, int DistinctSpeakers, int NarrationLines, int UnresolvedSpeakerLines, int DeclaredSpeakerLines,
        int VoiceLinks, int UnvoicedLines, int MissingVoiceReferences, int UnalignedTranslations, int MissingDependencies,
        int TranslatedLines, IReadOnlyDictionary<string, int> TranslationLanguages, int? UnparsedScripts, string ReportState)
    {
        public IReadOnlyDictionary<string, int> ByKind { get; init; } = new Dictionary<string, int>();
        internal required DialogueLineCounts Counts { get; init; }
        public StorySourceReport? StorySources { get; init; }
        public int UndeterminedSpeakerLines { get; init; }
        public int BodyLines => Counts.BodyLines;
        public int ChoiceLines => Counts.ChoiceLines;
        public int BodyVoiceLinks => Counts.BodyVoiceLinks;
        public int LinkedVoiceTracks { get; init; }
        public int BoundVoiceTracks { get; init; }
        public int DistinctVoiceTracks => LinkedVoiceTracks;
        public string PlaybackVerification => "not-measured";
        public int OtherTextLines => Counts.OtherTextLines;
        public int PatchOnlyLines => Counts.PatchOnlyLines;
        public int UnclassifiedLines => Counts.UnclassifiedLines;
        public required DialogueEvidence DialogueEvidence { get; init; }
        public string? DialogueUnavailableReason => DialogueEvidence.DialogueUnavailableReason;
    }
    internal sealed record ModelFacts(int Models, int L2Previews, int L1Fallbacks, IReadOnlyList<CountByName> FallbackReasons);
    internal sealed record MetaFacts(int Assets, IReadOnlyDictionary<string, int> Categories, int ScriptDropAssets);
    internal sealed record Facts(PackageFacts Packages, ClassificationFacts Classification, DialogueFacts Dialogue,
        ModelFacts DynamicPortraits, MetaFacts Meta);
    private sealed record Recommendation(string Id, string Description, long Count,
        [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        AgentToolGuidance.ToolAction? Action=null);

    // Quick views never read asset or dialogue files. Keep history separate from live verdicts.
    internal static AgentResult Quick(string root, bool mediaOnly, CancellationToken token, DiagnosticTimings? metrics)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(2));
        using var lease = EnterQuickRead();
        ProjectMutationGate.VerifyNoPendingTransaction(root);
        var header = AgentCommands.TryReadWorkspaceProject(root, limitBytes: 128L * 1024 * 1024) ??
            throw new InvalidDataException("快速查看需要可读取且不超过 128 MiB 的蓝匣项目头。若只有资源目录，请执行完整诊断。");
        token.ThrowIfCancellationRequested();
        var origin = header.CoExtraction;
        var latest = origin?.Patches.LastOrDefault();
        var saved = File.GetLastWriteTimeUtc(Path.Combine(root, CoExtractionPatchSnapshots.ProjectIndex));
        metrics?.IndexComplete(root, headerOnly: true);
        return new(new
        {
            project = root, header.ProjectId, header.Title, header.Engine, goal = mediaOnly ? "media-only" : "project",
            verification = new
            {
                state = "not-rechecked", canCertify = false, scope = "saved-project-header",
                uncheckedAreas = new[] { "directory-tree", "asset-index", "dialogue-index", "media", "scripts", "source-coverage" }
            },
            history = new
            {
                headerSavedUtc = saved, header.AssetCount, header.DialogueCount, header.VoiceLinks,
                scriptAcceptanceRecordedUtc = origin?.ScriptAcceptanceRecordedUtc,
                scriptAcceptance = ScriptCounters(origin?.ScriptAcceptance),
                patchCount = origin?.Patches.Count ?? 0,
                latestPatch = latest == null ? null : new
                {
                    latest.SnapshotId, latest.AppliedUtc, latest.AddedAssets, latest.UpdatedAssets,
                    latest.AddedDialogue, latest.UpdatedDialogue
                }
            },
            recommendedActions = new[] { new { id = "diagnose-strict", description = "去掉 --quick 后重新核验原件、台词和语音。" } }
        }, 2, ["仅显示已保存的项目摘要，未复核文件变动和引用。不得用于完整验收或公开提案。"]);

        IDisposable EnterQuickRead()
        {
            try { return ProjectMutationGate.Enter(root, wait.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { throw new IOException("项目正在更新，快速查看暂时不可用。"); }
        }
    }

    private static object? ScriptCounters(ScriptAcceptance? audit) => audit == null ? null : new
    {
        audit.State, audit.OrdinaryState, audit.MappedWitnessScripts, audit.DeclaredScripts, audit.ReadableScripts, audit.UncheckedDialogueScripts,
        audit.UncheckedScriptAssets, audit.Messages, audit.Choices, audit.ExplicitVoiceReferences,
        audit.VerifiedVoiceBindings, audit.StandaloneVoiceCalls, audit.MissingEntries, audit.ExtraEntries,
        audit.TextMismatches, audit.KindMismatches, audit.SpeakerMismatches, audit.VoiceMismatches,
        audit.UnreadableRulesOrScripts, audit.BinaryMappings, audit.HostScripts
    };

    internal static AgentResult Diagnose(ProjectSession project, int sampleLimit, CancellationToken token, string? portableRoot = null,
        bool summary = false, bool mediaOnly = false, DiagnosticTimings? metrics = null, int detailSkip = 0)
    {
        string reportPath = SafeFiles.Child(project.Root, Path.Combine("诊断", "文案解析报告.json"));
        ProjectOrganizer.CheckPath(project.Root, reportPath);
        var report = File.Exists(reportPath) ? DataJson.Load<TextParsingReport>(reportPath) : null;
        var facts = Analyze(project, report, summary ? null : sampleLimit, token);
        var packages = facts.Packages;
        var gaps = ExtractionGap.Collect(packages.Coverage);
        var sourceCoverage = ProjectSourceCoverage.From(project);
        var classification = facts.Classification;
        var dialogue = facts.Dialogue;
        metrics?.ClassificationComplete();
        var scriptAcceptance = project.Document.CoExtraction == null ? null : ScriptWitnessAudit.Evaluate(project, token);
        var scriptRecovery = ScriptDiscovery.Project(project,token,scriptAcceptance?.BinaryMappings,scriptAcceptance?.HostScripts);
        var host = project.Document.CoExtraction?.HostEvidence;
        var imageReadiness = project.Document.CoExtraction == null ? null : HostTlgPreviews.Measure(project, token);
        if (dialogue.BodyLines == 0 && project.Document.CoExtraction != null)
            dialogue = dialogue with { DialogueEvidence = DialogueEvidence.From(project, report, dialogue.Counts, scriptRecovery, scriptAcceptance) };
        var speakerCandidates = SpeakerCandidates.Inspect(project, scriptAcceptance?.BinaryMappings,
            detailSkip, summary ? Math.Min(5, sampleLimit) : sampleLimit, token);
        metrics?.ScriptsComplete(scriptRecovery.SampledBytes);
        var warnings = new List<string>();
        var (tier, engineMatches) = LocalEngineFallback.Diagnose(project, portableRoot ?? BlindRoundPaths.DefaultState, token, warnings.Add);
        tier = AgentSourceRouting.Tier(tier, packages.Coverage);
        var sourceRoutes = AgentSourceRouting.Routes(packages.Coverage, project.Document.SourceRoot, engineMatches);
        var recommendations = new List<Recommendation>();
        var scriptAction = mediaOnly ? null : AgentToolGuidance.ScriptAction(project,scriptRecovery);
        if (scriptRecovery.Unresolved > 0)
            recommendations.Add(new("inspect-script-candidates",
                $"有 {scriptRecovery.Unresolved} 份疑似编译剧本待核，尚无映射 {scriptRecovery.UnmappedFiles} 份，已按区段核对 {scriptRecovery.StaticFragments} 段。先试读一段，再换样本复查。归档不等于解析，保留原件和位置。",scriptRecovery.Unresolved,scriptAction));
        Add("check-script-originals", "候选原件有变动或不可读。先核实项目路径和原件哈希。",scriptRecovery.Conflicts);
        if(scriptRecovery.Truncated) Add("review-script-scope","候选抽查已达预算，请分组检查未覆盖文件。",1);
        Add("issue-feedback", "官方读取器已命中，请按 sourceRoutes 的具体失败阶段准备问题反馈。", sourceRoutes.Count(r => r.NextAction == "issue-feedback"));
        if (packages.HasGaps)
        {
            Add("independent-explore", "先确认该来源为主体且官方未命中，再核对本机引擎。", sourceRoutes.Count(r => r.NextAction == "confirm-source-before-local-engine"));
            if (tier == LocalEngineResolution.Recipe)
                Add("local-engine-recipe", "可复核本机引擎库中已确认的方案指引。", engineMatches.Count);
        }
        Add("external-archive-unpack", "核对未读封包和缺失条目，使用对该格式已有授权的可复核读取办法。",
            packages.Coverage.Count(row => row.SourceRole == "primary" && row.Incomplete));
        Add("review-unclassified-sources", "核对用途待定的文件特征与来源引用。", packages.Coverage.Count(row => row.SourceRole == "unknown"));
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
            (dialogue.FailedScripts ?? 0) + (dialogue.UnparsedScripts ?? (dialogue.BodyLines == 0 ? dialogue.ScriptFiles : 0)));
        if (!mediaOnly && dialogue.BodyLines == 0 && (dialogue.ChoiceLines > 0 || dialogue.PatchOnlyLines > 0 ||
            dialogue.DialogueEvidence.UnexportedCandidates > 0 || dialogue.DialogueEvidence.BinaryCandidates > 0))
            Add("review-missing-body", dialogue.DialogueEvidence.NextAction ?? "核对正文来源和脚本解析状态。", 1);
        Add("inspect-speaker-evidence", "说话人暂无可判定证据。核对消息框、独立角色表、页面事件与语音通道，勿自动算作旁白。", dialogue.UndeterminedSpeakerLines);
        Add("resolve-speakers", "检查未核对说话人的角色声明、独立名单及脚本指令。", dialogue.UnresolvedSpeakerLines);
        if (!mediaOnly && speakerCandidates is { Total: > 0 })
            Add("review-speaker-candidates", "检查 speakerCandidates 中的姓名标签与紧邻正文。用 --detail-skip 和 --sample-limit 分页，核对原件和控制指令后再判断人物归属。", speakerCandidates.Total);
        if (dialogue is { BodyLines: > 0, BodyVoiceLinks: 0, MissingVoiceReferences: 0 } &&
            (project.Assets.Any(asset => asset.IsAudio && Category(asset) == "角色语音") ||
                project.Assets.Where(asset => asset.IsAudio && Category(asset) is "其他音频" or "其他" or "音频").Take(10).Count() == 10))
            Add("link-dialogue-voices", "项目有已导出音轨但台词尚未关联语音。请先运行 voice-align --mode inspect 反查脚本语音调用，确认后通过 voice-align --mode match 或 patch 绑定。",
                dialogue.BodyLines);
        Add("resolve-voice-references", "核对缺失或歧义的语音引用与已导出音轨。", dialogue.MissingVoiceReferences);
        Add("resolve-resource-dependencies", "对照脚本和封包覆盖报告查缺失资源。", dialogue.MissingDependencies);
        Add("align-unpaired-translations", "为独立译文查找经结构或标识验证的原句。", dialogue.UnalignedTranslations);
        Add("review-dynamic-portrait-preview", "查看静态预览回退理由，保留可验证的模型与纹理。",
            facts.DynamicPortraits.FallbackReasons.Where(reason => reason.Name != "模型以成套归档呈现").Sum(reason => reason.Count));
        if (scriptAcceptance?.State == "needs-review")
            Add("review-script-witnesses", "逐条核对源剧本消息、选项、说话人与语音见证，详见 scriptAcceptance。", 1);
        if (mediaOnly)
            recommendations.RemoveAll(r => r.Id is "inspect-script-candidates" or "check-script-originals" or "review-script-scope" or
                "parse-unhandled-scripts" or "review-script-witnesses" or "resolve-speakers" or "link-dialogue-voices" or
                "resolve-voice-references" or "align-unpaired-translations");
        if (recommendations.Count > 0) warnings.Add("项目含可分派的待核项，详见 recommendedActions。");
        var goal = mediaOnly ? "media-only" : "project";
        var toolHints = AgentToolGuidance.ForProject(sourceCoverage.UnmappedExternalAssets > 0, recommendations.Select(r => r.Id), sourceRoutes,
            missingDialogue: !mediaOnly && scriptRecovery.Unresolved > 0 && dialogue.BodyLines == 0,
            reviewPixels: sourceCoverage.Quality?.Images > 0, project: project, scriptAction: scriptAction);
        var completion = AgentSourceRouting.Completion(true, CoverageSummary.HasOutput(project), dialogue,
            project: project);
        if (summary)
        {
            var formats = sourceCoverage.Quality?.Formats;
            return new(new
            {
                project = project.Root, project.Document.Title, project.Document.Engine, project.Document.Status,
                goal, assets = project.Assets.Count, resolutionTier = tier, coverageSummary = sourceCoverage.NativeSummary,
                extractionGaps = gaps.Take(5), extractionGapCount = gaps.Length, extractionGapsTruncated = gaps.Length > 5,
                sourceCoverage = new
                {
                    sourceCoverage.ProjectAssets, sourceCoverage.HasExternalInput, sourceCoverage.UnmappedExternalAssets,
                    externalPackages = sourceCoverage.ExternalPackages.Length, packages.TotalPackages, packages.UnreadablePackages,
                    packages.UnexportedEntries, packages.RejectedEntries, packages.PartialDirectories,
                    formats = formats == null ? null : new
                    {
                        deferredCount = formats.DeferredConversions.Sum(g => g.Count),
                        deferredConversions = formats.DeferredConversions.Take(8),
                        unverifiedCount = formats.UnverifiedContainers.Sum(g => g.Count),
                        unverifiedContainers = formats.UnverifiedContainers.Take(8),
                        originalVideoCount = formats.OriginalVideos.Length,
                        originalVideos = formats.OriginalVideos.Take(8),
                        truncated = formats.DeferredConversions.Length > 8 || formats.UnverifiedContainers.Length > 8 ||
                            formats.OriginalVideos.Length > 8
                    }
                },
                sourceRoutes = sourceRoutes.Take(5), routeCount = sourceRoutes.Count(),
                classification = new { classification.PendingAssets, classification.PendingByCategory },
                dialogue, scriptRecovery = scriptRecovery with { Groups = scriptRecovery.Groups.Take(3).ToArray() },
                groupCount = scriptRecovery.Groups.Count,
                scriptAcceptance = ScriptCounters(scriptAcceptance), speakerCandidates,
                failedAudioFiles = host?.AudioFailures.Length, cgCoverage = host?.CgCoverage,
                packageLedger = host?.PackageLedger.Select(p => p.Bounded()),
                imageReadiness,
                completion, toolHints, recommendedActions = recommendations
            }, warnings.Count > 0 ? 2 : 0, warnings);
        }
        return new(new
        {
            project = project.Root, project.Document.Title, project.Document.Engine, project.Document.Status,
            coverageSummary = sourceCoverage.NativeSummary, sourceCoverage, project.Document.AuxiliarySources,
            extractionGaps = gaps, extractionGapCount = gaps.Length, extractionGapsTruncated = false,
            inferenceMode = "rules", assets = project.Assets.Count,
            packages = packages.TotalPackages > 0 ? (object)packages : new { state = "unrecorded", scope = "current-project-native", coverage = Array.Empty<PackageCoverage>() },
            facts.Classification, dialogue,
            project.Document.ExtractionSource, extractionSourceDescription = ExtractionSource.Describe(project.Document.ExtractionSource),
            resolutionTier = tier, localEngineMatches = engineMatches, sourceRoutes,
            goal, toolHints, completion,
            audioFailures = host?.AudioFailures, cgCoverage = host?.CgCoverage,
            packageLedger = host?.PackageLedger,
            imageReadiness,
            scriptAcceptance, scriptRecovery, speakerCandidates, facts.DynamicPortraits, facts.Meta, recommendedActions = recommendations,
        }, warnings.Count > 0 ? 2 : 0, warnings);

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
        return new(rows.Count, main.Count(row => row.SourceRole == "primary"),
            main.Count(row => row.SourceRole == "primary" && !row.DirectoryReadable), main.Sum(row => row.Unexported),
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
        if (project.Assets.Any(a => a.ExternalReview?.IsMetadata == true))
            scripts = Math.Min(scripts, project.Assets.Count(a => a.Kind == "script" && a.ExternalReview?.IsMetadata != true));
        var tracks = new VoiceBindingTally();
        var languages = new Dictionary<string, int>(StringComparer.Ordinal);
        var byKind = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var lineLanguages = new HashSet<string>(StringComparer.Ordinal);
        int translatedLines = 0;
        foreach (var line in lines)
        {
            token.ThrowIfCancellationRequested();
            tracks.Add(line);
            lineLanguages.Clear();
            string kind = line.Kind is "dialogue" or "narration" or "choice" or "script-text" or
                "system-text" or "test-text" or "credits-text" or "technical-text" ? line.Kind : "other";
            byKind[kind] = byKind.GetValueOrDefault(kind) + 1;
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
        var counts = DialogueLineCounts.From(lines, token);
        return new(scripts, report?.ParsedScripts, report?.FailedScripts, lines.Count, story.Length,
            named.Length, named.Select(line => line.Speaker).Distinct(StringComparer.Ordinal).Count(),
            story.Count(line => line.SpeakerBindingStatus == "narrator"),
            story.Count(line => line.SpeakerBindingStatus is "conflict" or "unresolved" or "missing"),
            story.Count(line => line.SpeakerBindingStatus == "unresolved" && line.DeclaredSpeaker is { Length: > 0 }),
            tracks.Lines, lines.Count - tracks.Lines,
            story.Count(line => line.VoiceStatus is "missing-reference" or "ambiguous-reference"),
            lines.Count(line => line.PatchOnly), project.Document.MissingDependencies,
            translatedLines, languages.OrderBy(pair => EmbeddedMultilingualText.LanguagePriority(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            report == null ? null : Math.Max(0, scripts - report.ParsedScripts - report.FailedScripts),
            report?.State ?? "unrecorded") { ByKind = byKind, Counts = counts, LinkedVoiceTracks = tracks.Distinct,
                BoundVoiceTracks = tracks.Tracks,
                UndeterminedSpeakerLines = story.Count(line => line.Kind != "choice" && string.IsNullOrWhiteSpace(line.Speaker)
                    && line.SpeakerBindingStatus is not ("narrator" or "conflict" or "unresolved" or "missing")),
                StorySources = BlueBox.Core.StorySources.Read(project, token)?.Compare(project, token),
                DialogueEvidence = DialogueEvidence.From(project, report, counts) };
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
