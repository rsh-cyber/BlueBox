using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BlueBox.Core.Workflows;

namespace BlueBox.Core;

/// <summary>Command result shared by host transports. Exit code 2 carries usable partial results.</summary>
public sealed record AgentResult(object? Data, int ExitCode = 0, IReadOnlyList<string>? Warnings = null)
{
    public string? FailureReason { get; init; }
    public IReadOnlyList<IntakeIssue>? Issues { get; init; }
}

/// <summary>Headless BlueBox operations over explicit, local file paths.</summary>
public sealed partial class AgentCommands(string portableRoot)
{
    public ToolLibrary Tools => new(portableRoot);

    public const int MaxLocalEngineDryRunSamples = 32;
    public const int MaxLocalEngineOracleCases = LocalEngineOracleVerifier.MaxCases;
    public static string[] FormatKinds => [.. AgentFormatDb.ValidKinds];
    public static string[] FormatCapabilities => [.. AgentFormatDb.ValidCapabilities];

    public AgentResult DryRunLocalEngine(string sourcePackage, LocalEngineProposal proposal, int sampleLimit = 10,
        CancellationToken token = default) => LocalEngineDryRun.Run(sourcePackage, proposal, sampleLimit, token);

    public AgentResult VerifyOracleLocalEngine(string sourcePackage, DeclarativeArchiveSpec spec,
        LocalEngineOracleCase[] cases, CancellationToken token = default) =>
        LocalEngineOracleVerifier.Verify(sourcePackage, spec, cases, token);

    public static void ValidateOracleCasesContract(LocalEngineOracleCase[] cases) =>
        _ = LocalEngineOracleVerifier.ValidateCasesContract(cases);

    public AgentResult Capabilities() => Capabilities(summary: false);
    public AgentResult Capabilities(bool summary) => AgentFormatDb.Capabilities(portableRoot, summary);
    public AgentResult Query(string? engine, string? extension, string? magic, bool stats = false) =>
        Query(engine, extension, magic, stats, CancellationToken.None);
    public AgentResult Query(string? engine, string? extension, string? magic, bool stats, CancellationToken token) =>
        AgentFormatDb.Query(portableRoot, engine, extension, magic, stats, token);
    public AgentResult Query(string? engine, string? extension, string? magic, bool stats, string? kind, string? capability,
        CancellationToken token = default) =>
        AgentFormatDb.Query(portableRoot, engine, extension, magic, stats, kind, capability, token);
    public AgentResult Rules(string? rulesPath = null, string? projectPath = null) =>
        AgentRulesExport.Export(OrganizeRules.Load(portableRoot,
            projectPath == null ? null : AgentPaths.Input(projectPath, directory: true), rulesPath));

    public AgentResult Inspect(string path, int maximumFiles = 20_000, int depth = 10, bool hash = false,
        IProgress<WorkProgress>? progress = null, CancellationToken token = default) =>
        AgentInspector.Inspect(AgentPaths.Input(path), portableRoot, maximumFiles, depth, hash, progress, token);

    public AgentResult Probe(string path, string mode, string anchor = "head", long offset = 0, int length = 256,
        int scanBytes = 16 * 1024 * 1024, int maxHits = 64, int sampleBytes = -1,
        bool structHint = false, CancellationToken token = default, string? reference = null,
        ProbeOptions? options = null, IProgress<WorkProgress>? progress = null)
    {
        options ??= new ProbeOptions();
        if (sampleBytes == -1) sampleBytes = mode == "script" ? 4096 : 16 * 1024;
        return mode switch
        {
            "script" => ScriptProbe.Probe(path, offset, sampleBytes, options, token, progress),
            "script-map" => new AgentResult(ScriptMapAudit.Probe(AgentPaths.Input(path,directory:true),token)),
            "ranges" => ExternalIngest.ProbeRanges(path, options, token, progress),
            "audio" => AgentAudioProbe.Verify(path, offset, options.EmbeddedAudio || offset != 0, options.SourceId, token),
            "pixels" or "range" or "manifest" => AgentMediaVerification.Probe(path, mode, reference, offset, token),
            _ => AgentBinaryProbe.Probe(AgentPaths.Input(path, directory: false), mode, anchor, offset, length, scanBytes,
                maxHits, sampleBytes, structHint, token, options, progress)
        };
    }

    public AgentResult Scan(string folder, string? excludeSourceList = null, string? readerPlan = null,
        IProgress<WorkProgress>? progress = null, CancellationToken token = default)
    {
        var (source, root) = AgentPaths.GameInput(folder);
        var (scanner, _, _) = Scanner(root, excludeSourceList, readerPlan);
        var report = scanner.Scan(source, progress, token);
        var entrances = Entrances(report);
        var warnings = ScanWarnings(report);
        var sourceRoutes = AgentSourceRouting.FromScan(report, entrances);
        return new(new
        {
            report.SelectedFolder, report.SelectedDiscImage, report.FolderKind, report.Guidance, report.SuggestedFolder, report.Candidates,
            report.ResolutionTier, report.LocalEngineMatches, runtime = ExtractionSource.CurrentRuntime,
            entrances = EntranceSummaries(entrances), report.ReaderTrials, report.TrialFolder, report.Notes, report.FilesVisited,
            report.HeadersChecked, report.HeaderBytesRead, report.SkippedDirectories, report.ExtensionCounts,
            report.Truncated, report.DepthLimited, report.ProbeLimited, report.AccessFailures,
            sourceRoutes, toolHints = AgentToolGuidance.ForScan(report, entrances, sourceRoutes),
        }, warnings.Count > 0 ? 2 : 0, warnings);
    }

    public async Task<AgentResult> ExtractAsync(string folder, string output, bool compose = true, int? entrance = null,
        string? excludeSourceList = null, string? readerPlan = null, bool enableSemantic = true,
        IProgress<WorkProgress>? progress = null, CancellationToken token = default, ProjectCommandOptions? options = null,
        ExtractionMode mode = ExtractionMode.Default)
    {
        var (source, root) = AgentPaths.GameInput(folder);
        var target = AgentPaths.Output(output, directory: true);
        CheckEngineLibraryPath(target);
        AgentPaths.KeepReadOnly(root, target);
        AgentPaths.KeepReadOnly(target, root);
        AgentPaths.CheckProjectTree(target, token);
        var rules = OrganizeRules.Load(portableRoot, target, options?.RulesPath);
        string? settings = PrepareRegistration(options, target, root, excludeSourceList, readerPlan, options?.RulesPath);
        var (scanner, scoped, readerFingerprint) = Scanner(root, excludeSourceList, readerPlan);
        bool existing = File.Exists(Path.Combine(target, "bluebox.project.json"));
        if (mode == ExtractionMode.RetryFailed && !existing)
            throw new ArgumentException("--retry-failed 需要有提取记录的项目目录。");
        if (scoped && (mode == ExtractionMode.Default || !existing) && Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            throw new ArgumentException("应用源排除清单时，请使用空输出目录。");
        var watch = Stopwatch.StartNew();
        var scan = scanner.Scan(source, progress, token);
        var available = Entrances(scan);
        bool Allowed(GameCandidate game) => game.CanStart && (!scoped || game.EngineId == "yuris" && game.CanExtract);
        GameCandidate? selected;
        if (entrance is int index)
        {
            if ((uint)index >= (uint)available.Length || !Allowed(available[index]))
                throw new ArgumentException("--entrance 超出范围或入口不适用于当前提取条件。");
            selected = available[index];
        }
        else
        {
            selected = GameScanner.SelectDefaultExtractionCandidate(available, scoped);
        }
        var warnings = ScanWarnings(scan);
        warnings.AddRange(rules.Warnings);
        if (selected == null)
        {
            string reasonCode = CoverageSummary.NoEntryReason(scan, scoped);
            warnings.Add(CoverageSummary.NoEntryMessage(reasonCode));
            var missingRoutes = AgentSourceRouting.FromScan(scan, available);
            var blocked = ExtractionGap.Collect(available.SelectMany(g => g.PackageCoverage), scan: true);
            return new(new { source, entrances = EntranceSummaries(available), scan.Guidance, scan.FilesVisited,
                action = "no-entry",
                extractionGaps = blocked, extractionGapCount = blocked.Length, extractionGapsTruncated = false,
                registrationStatus = new { requested = settings != null, registered = false },
                outcome = "no-result", reasonCode, diagnosticOnly = false, assets = 0, lines = 0,
                sourceRoutes = missingRoutes, toolHints = AgentToolGuidance.ForScan(scan, available, missingRoutes, noOutput: true, scoped: scoped),
                completion = AgentSourceRouting.Completion(false, false),
                runtime = ExtractionSource.CurrentRuntime,
                coverageSummary = CoverageSummary.From(available.SelectMany(c => c.PackageCoverage).DistinctBy(r => r.Source, StringComparer.OrdinalIgnoreCase), 0),
                scan.Truncated, scan.ProbeLimited, scan.DepthLimited, scan.SkippedDirectories, scan.AccessFailures }, 1, warnings)
                { FailureReason = reasonCode };
        }
        var result = await ProjectWorkflow.ExtractAsync(selected, target, compose, progress, token,
            enableSemantic: enableSemantic, rules: rules, mode: mode, readerFingerprint: readerFingerprint,
            scanLimited: AgentSourceRouting.Limited(scan));
        bool deferred = result.Execution.Action is "needs-resume" or "no-retryable";
        if (deferred)
            warnings.Add(result.Execution.Action == "needs-resume" ? "已有项目尚不完整，请复核剩余缺口后使用 --resume。" :
                "没有可安全重试的独立失败包，请核对未完成阶段、来源或配置。");
        var overview = AgentProjectDiagnostics.Analyze(result.Project, result.Text, sampleLimit: null, token);
        var coverageSummary = CoverageSummary.From(result.Project.Document);
        var gaps = ExtractionGap.Collect(overview.Packages.Coverage);
        if (coverageSummary.PrimaryGaps > 0) warnings.Add("主体封包存在未读或未导出条目。");
        if (coverageSummary.Unknown > 0) warnings.Add($"另有 {coverageSummary.Unknown} 个来源待核，详情见封包覆盖报告。");
        warnings.AddRange(gaps.Where(g => g.Role == "primary").Take(8).Select(g => g.Description));
        string protection = PackageCoverage.ProtectionSummary(overview.Packages.Coverage);
        if (protection.Length > 0 && overview.Packages.Coverage.Any(row => row.Xp3Protection?.Status == "profile-unverified"))
            warnings.Add(protection);
        if (result.Text.FailedScripts > 0 || result.Text.Errors.Count > 0) warnings.Add("部分脚本文案未通过解析。");
        if (result.Project.Document.MissingDependencies > 0) warnings.Add("脚本引用存在缺失依赖。");
        if (result.Project.Document.PgdFailed > 0) warnings.Add("部分 PGD 未转换。");
        if (result.Composition.Failed > 0) warnings.Add("部分合成配方未完成。");
        if (result.Organization?.Issues.Count > 0) warnings.Add("整理报告中存在待核项。");
        bool diagnosticOnly = !CoverageSummary.HasOutput(result.Project);
        if (diagnosticOnly) warnings.Add("没有导出可用资源，已保留诊断结果。");
        var registration = diagnosticOnly || deferred ? null : Register(settings, result.Project, warnings);
        var (outcome, reason, exitCode) = coverageSummary.Classify(!diagnosticOnly, warnings.Count > 0);
        var sourceRoutes = AgentSourceRouting.Routes(overview.Packages.Coverage, result.Project.Document.SourceRoot,
            result.Project.Document.LocalEngineMatches, AgentSourceRouting.Limited(scan));
        return new(new
        {
            outcome, reasonCode = reason, diagnosticOnly, coverageSummary, sourceCoverage = ProjectSourceCoverage.From(result.Project), result.Project.Document.AuxiliarySources,
            result.Execution.Action, result.Execution,
            extractionGaps = gaps, extractionGapCount = gaps.Length, extractionGapsTruncated = false,
            registrationStatus = new { requested = settings != null, registered = registration?.registered == true },
            source, project = result.Project.Root, entrance = Array.IndexOf(available, selected),
            resolutionTier = AgentSourceRouting.Tier(result.Project.Document.ResolutionTier, overview.Packages.Coverage),
            sourceRoutes, toolHints = AgentToolGuidance.ForScan(scan, [selected], sourceRoutes, diagnosticOnly, selected: Array.IndexOf(available, selected)),
            scan.Truncated, scan.DepthLimited, scan.ProbeLimited, scan.AccessFailures, scan.SkippedDirectories,
            completion = AgentSourceRouting.Completion(true, !diagnosticOnly, overview.Dialogue, result.Composition),
            localEngineMatches = result.Project.Document.LocalEngineMatches ?? [],
            result.Project.Document.ExtractionSource, extractionSourceDescription = ExtractionSource.Describe(result.Project.Document.ExtractionSource),
            engine = selected.EngineId, status = result.Project.Document.Status, inferenceMode = "rules",
            assets = result.Project.Assets.Count, lines = result.Project.Lines.Count, overview.Classification.Categories,
            overview.Dialogue, overview.Packages, overview.Meta, overview.DynamicPortraits, result.Project.Document.MissingDependencies,
            semanticMatching = new { enabled = enableSemantic, result.Text.Semantic.State, result.Text.Semantic.Suggestions },
            result.Project.Document.IndexedVoiceLinks, organization = result.Organization, composition = result.Composition,
            elapsedMs = watch.ElapsedMilliseconds, registration,
        }, exitCode, warnings) { FailureReason = diagnosticOnly ? reason : null };
    }

    public const int MaxDecodeStreamBytes = LegacyCompression.MaxOutput;

    public AgentResult Decode(string input, string output, string format = "auto", CancellationToken token = default) =>
        Decode(input, output, format, null, null, token);

    public AgentResult Decode(string input, string output, string format, string? xorHex, int? expectedSize, CancellationToken token = default)
    {
        var source = AgentPaths.Input(input, directory: false);
        var target = AgentPaths.Output(output);
        CheckEngineLibraryPath(target);
        AgentPaths.KeepReadOnly(source, target);
        try { return AgentDecoder.Decode(source, target, format, token, xorHex, expectedSize); }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
        {
            // Add bounded, path-free facts to the original error without changing its type or exit code.
            try { error.Data["decodeEvidence"] = AgentDecoder.Rejection(source, format, error); }
            catch (Exception readError) when (readError is IOException or UnauthorizedAccessException or ArgumentException) { }
            throw;
        }
    }

    public AgentResult Diagnose(string folder, int sampleLimit = 5, CancellationToken token = default,
        bool summary = false, bool mediaOnly = false, bool quick = false, bool timings = false, int detailSkip = 0)
    {
        if (sampleLimit is < 0 or > 100) throw new ArgumentException("--sample-limit 必须为 0–100。");
        if (detailSkip is < 0 or > 200000 || (quick && detailSkip != 0))
            throw new ArgumentException("diagnose 的 --detail-skip 需要 0–200000，快速查看不支持候选分页。");
        token.ThrowIfCancellationRequested();
        var metrics = timings ? new DiagnosticTimings() : null;
        string root = AgentPaths.Input(folder, directory: true);
        AgentResult result;
        if (quick)
        {
            result = AgentProjectDiagnostics.Quick(root, mediaOnly, token, metrics);
        }
        else
        {
            AgentPaths.CheckProjectTree(root, token);
            metrics?.TreeComplete();
            var project = ProjectRepository.OpenForDiagnostics(root, token, metrics);
            result = AgentProjectDiagnostics.Diagnose(project, sampleLimit, token, portableRoot, summary, mediaOnly, metrics, detailSkip);
        }
        return metrics?.Complete(result) ?? result;
    }

    public AgentResult Organize(string folder, bool parseText = false, IProgress<WorkProgress>? progress = null,
        CancellationToken token = default, ProjectCommandOptions? options = null, string? portableRulesPath = null) =>
        Organize(folder, parseText, progress, token, options, portableRulesPath, expectedPortableRevision: null);

    public AgentResult Organize(string folder, string portableRulesPath, string expectedPortableRevision, bool parseText = false,
        IProgress<WorkProgress>? progress = null, CancellationToken token = default, ProjectCommandOptions? options = null) =>
        Organize(folder, parseText, progress, token, options, portableRulesPath, expectedPortableRevision);

    private AgentResult Organize(string folder, bool parseText, IProgress<WorkProgress>? progress,
        CancellationToken token, ProjectCommandOptions? options, string? portableRulesPath, string? expectedPortableRevision)
    {
        string root = AgentPaths.Input(folder, directory: true);
        CheckEngineLibraryPath(root);
        AgentPaths.CheckProjectTree(root, token);
        using var mutation = ProjectMutationGate.Enter(root, token);
        var project = ProjectRepository.OpenForOutput(root, token);
        if (project.Document.Imported) throw new ArgumentException("导入结果为只读，请选择有蓝匣项目清单的目录。");
        var rules = OrganizeRules.Load(portableRoot, root, options?.RulesPath, portableRulesPath, expectedPortableRevision);
        string? settings = PrepareRegistration(options, root, project.Document.SourceRoot,
            project.Document.CoExtraction?.StagedRoot, options?.RulesPath, portableRulesPath);
        bool externalText = CoExtractionProject.PreservesExternalText(project.Document);
        TextParsingReport? text = !externalText && (parseText || ProjectTextService.NeedsVoiceUpgrade(project))
            ? ProjectTextService.Run(project, progress, token) : null;
        var report = ProjectOrganizer.Run(project, progress, token, rules: rules, allowExternalMediaTools: project.Document.CoExtraction == null);
        var warnings = new List<string>(rules.Warnings);
        if (parseText && externalText) warnings.Add("项目含外部共解文案，已保留台词及补丁，仅重跑整理。");
        if (text is not null && (text.FailedScripts > 0 || text.Errors.Count > 0)) warnings.Add("部分脚本文案未通过解析。");
        if (report.Issues.Count > 0) warnings.Add("整理报告中存在待核项。");
        var registration = Register(settings, project, warnings);
        return new(new { project = root, inferenceMode = "rules", text, organization = report, registration },
            warnings.Count > 0 ? 2 : 0, warnings);
    }

    /// <summary>Validate a host's explicit report destination before starting a command with side effects.</summary>
    public static string ReportDestination(string output, bool mutates, string? operationOutput, params string?[] readInputs)
    {
        var result = AgentPaths.Output(output);
        foreach (var path in readInputs)
        {
            if (path == null) continue;
            string input = AgentPaths.Input(path);
            try { AgentPaths.KeepReadOnly(input, result); }
            catch (ArgumentException error) { throw WithReportOverlapHint(error); }
        }
        if (operationOutput != null) KeepReportDisjoint(AgentPaths.Output(operationOutput), result);
        if (Directory.Exists(result)) AgentPaths.Output(output, directory: false);
        if (mutates && File.Exists(result)) throw new IOException("已有 JSON 报告已保留，写入命令需要新的报告路径。");
        return result;
    }

    private static void KeepReportDisjoint(string path, string report)
    {
        try { AgentPaths.KeepDisjoint(path, report); }
        catch (ArgumentException error) { throw WithReportOverlapHint(error); }
    }

    private static ArgumentException WithReportOverlapHint(ArgumentException error) => new(
        error.Message + " 请将 --output-json 指定的报告路径放在输入、项目和命令输出目录之外，或省略 --output-json 并读取标准输出 JSON。", error);

    public static void SaveReport(string path, byte[] json) => SafeFiles.WriteNew(AgentPaths.Output(path, directory: false), json);

    private (GameScanner Scanner, bool Scoped, string? Fingerprint) Scanner(string root, string? excludeSourceList, string? readerPlan)
    {
        List<string>? exclusions = null;
        if (excludeSourceList != null)
        {
            using var json = ReadOptions(excludeSourceList);
            if (json.RootElement.ValueKind != JsonValueKind.Array) throw new ArgumentException("排除清单必须是路径数组。");
            exclusions = [];
            foreach (var value in json.RootElement.EnumerateArray())
            {
                if (value.ValueKind != JsonValueKind.String) throw new ArgumentException("排除清单必须是路径数组。");
                exclusions.Add(AgentPaths.SourceMember(root, value.GetString()!, allowAbsolute: true));
            }
        }
        Dictionary<string, string>? plan = null;
        if (readerPlan != null)
        {
            using var json = ReadOptions(readerPlan);
            if (json.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("读取器计划必须是相对路径和读取器标识的对象。");
            plan = new(StringComparer.OrdinalIgnoreCase);
            foreach (var item in json.RootElement.EnumerateObject())
            {
                string path = AgentPaths.SourceMember(root, item.Name, allowAbsolute: false);
                if (item.Value.ValueKind != JsonValueKind.String || item.Value.GetString() is not { Length: > 0 and <= 512 } reader ||
                    !plan.TryAdd(path, reader))
                    throw new ArgumentException("读取器计划含重复路径或非法读取器标识。");
            }
        }
        string? fingerprint = plan == null && exclusions == null ? null :
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                excluded = exclusions?.Order(StringComparer.OrdinalIgnoreCase),
                readers = plan?.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            })));
        return (new(plan == null ? null : (path, _) => plan.GetValueOrDefault(path), exclusions, portableRoot), exclusions?.Count > 0, fingerprint);
    }

    private static JsonDocument ReadOptions(string path)
    {
        using var input = File.OpenRead(AgentPaths.Input(path, directory: false));
        if (input.Length > 4 * 1024 * 1024) throw new ArgumentException("输入选项 JSON 文件超过 4 MiB。");
        using var reader = new StreamReader(input, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        return JsonDocument.Parse(reader.ReadToEnd());
    }

    internal static GameCandidate[] Entrances(ScanResult report) => report.Candidates
        .Concat(report.Candidates.SelectMany(candidate => candidate.AdditionalEntrances))
        .Concat(report.TrialFolder is {} trial ? [trial] : []).ToArray();

    internal static object[] EntranceSummaries(IEnumerable<GameCandidate> candidates) => candidates.Select((game, index) =>
    {
        var inventory = new ScanSourceOverview(game);
        return (object)new
        {
            index, game.DuplicateOf, game.Root, game.Title, game.EngineId, game.Engine, game.EntryKind, game.EstimatedEntries,
            game.ResolutionTier, game.LocalEngineId, game.LocalEngineName,
            game.CanExtract, game.CanTrial, game.CanStart, packages = inventory.Rows.Count,
            coverageSummary = inventory.Coverage, coverageStage = "scan", sourceTypes = inventory.Types, inventory.DirectoryEntries,
            sourceInventory = inventory.Rows.Select(p => new { p.Source, p.SourceRole, p.Format, p.DirectoryReadable, p.DirectoryEntries }),
        };
    }).ToArray();

    internal static List<string> ScanWarnings(ScanResult report)
    {
        var warnings = new List<string>();
        if (report.Truncated || report.DepthLimited || report.ProbeLimited) warnings.Add("扫描达到预算或深度限制。");
        if (report.SkippedDirectories > 0 || report.AccessFailures > 0) warnings.Add("部分目录或文件未能扫描，请先核对访问权限和扫描范围。");
        if (!Entrances(report).Any(game => game.CanStart)) warnings.Add(report.Guidance);
        return warnings;
    }
}
