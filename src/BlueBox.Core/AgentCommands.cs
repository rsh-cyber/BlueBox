using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BlueBox.Core.Workflows;

namespace BlueBox.Core;

/// <summary>Command result shared by host transports. Exit code 2 carries usable partial results.</summary>
public sealed record AgentResult(object? Data, int ExitCode = 0, IReadOnlyList<string>? Warnings = null);

/// <summary>Headless BlueBox operations over explicit, local file paths.</summary>
public sealed partial class AgentCommands(string portableRoot)
{
    public AgentResult Capabilities() => AgentFormatDb.Capabilities(portableRoot);
    public AgentResult Query(string? engine, string? extension, string? magic, bool stats = false) =>
        AgentFormatDb.Query(portableRoot, engine, extension, magic, stats);
    public AgentResult Rules(string? rulesPath = null, string? projectPath = null) =>
        AgentRulesExport.Export(OrganizeRules.Load(portableRoot,
            projectPath == null ? null : AgentPaths.Input(projectPath, directory: true), rulesPath));

    public AgentResult Inspect(string path, int maximumFiles = 20_000, int depth = 10, bool hash = false,
        IProgress<WorkProgress>? progress = null, CancellationToken token = default) =>
        AgentInspector.Inspect(AgentPaths.Input(path), maximumFiles, depth, hash, progress, token);

    public AgentResult Scan(string folder, string? excludeSourceList = null, string? readerPlan = null,
        IProgress<WorkProgress>? progress = null, CancellationToken token = default)
    {
        var root = AgentPaths.Input(folder, directory: true);
        var (scanner, _) = Scanner(root, excludeSourceList, readerPlan);
        var report = scanner.Scan(root, progress, token);
        var entrances = Entrances(report);
        var warnings = ScanWarnings(report);
        return new(new
        {
            report.SelectedFolder, report.FolderKind, report.Guidance, report.SuggestedFolder, report.Candidates,
            entrances = EntranceSummaries(entrances), report.ReaderTrials, report.TrialFolder, report.Notes, report.FilesVisited,
            report.HeadersChecked, report.HeaderBytesRead, report.SkippedDirectories, report.ExtensionCounts,
            report.Truncated, report.DepthLimited, report.ProbeLimited,
        }, warnings.Count > 0 ? 2 : 0, warnings);
    }

    public async Task<AgentResult> ExtractAsync(string folder, string output, bool compose = true, int? entrance = null,
        string? excludeSourceList = null, string? readerPlan = null, bool enableSemantic = true,
        IProgress<WorkProgress>? progress = null, CancellationToken token = default, ProjectCommandOptions? options = null)
    {
        var source = AgentPaths.Input(folder, directory: true);
        var target = AgentPaths.Output(output, directory: true);
        AgentPaths.KeepReadOnly(source, target);
        AgentPaths.KeepReadOnly(target, source);
        AgentPaths.CheckProjectTree(target, token);
        var rules = OrganizeRules.Load(portableRoot, target, options?.RulesPath);
        string? settings = PrepareRegistration(options, target, source, excludeSourceList, readerPlan, options?.RulesPath);
        var (scanner, scoped) = Scanner(source, excludeSourceList, readerPlan);
        if (scoped && Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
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
            warnings.Add(scoped ? "排除清单提取需要由清点结果约束的 YU-RIS 入口。" : "所选目录尚无可提取入口。");
            return new(new { source, entrances = EntranceSummaries(available), scan.Guidance }, 2, warnings);
        }
        var result = await ProjectWorkflow.ExtractAsync(selected, target, compose, progress, token,
            enableSemantic: enableSemantic, rules: rules);
        var overview = AgentProjectDiagnostics.Analyze(result.Project, result.Text, sampleLimit: null, token);
        if (overview.Packages.HasGaps) warnings.Add("主体封包存在未读或未导出条目。");
        if (result.Text.FailedScripts > 0 || result.Text.Errors.Count > 0) warnings.Add("部分脚本文案未通过解析。");
        if (result.Project.Document.MissingDependencies > 0) warnings.Add("脚本引用存在缺失依赖。");
        if (result.Project.Document.PgdFailed > 0) warnings.Add("部分 PGD 未转换。");
        if (result.Composition.Failed > 0) warnings.Add("部分合成配方未完成。");
        if (result.Organization?.Issues.Count > 0) warnings.Add("整理报告中存在待核项。");
        if (result.Project.Assets.Count == 0) warnings.Add("没有导出可用资源。");
        var registration = Register(settings, result.Project, warnings);
        return new(new
        {
            source, project = result.Project.Root, entrance = Array.IndexOf(available, selected),
            engine = selected.EngineId, status = result.Project.Document.Status, inferenceMode = "rules",
            assets = result.Project.Assets.Count, lines = result.Project.Lines.Count, overview.Classification.Categories,
            overview.Dialogue, overview.Packages, overview.Meta, overview.DynamicPortraits, result.Project.Document.MissingDependencies,
            semanticMatching = new { enabled = enableSemantic, result.Text.Semantic.State, result.Text.Semantic.Suggestions },
            result.Project.Document.IndexedVoiceLinks, organization = result.Organization, composition = result.Composition,
            elapsedMs = watch.ElapsedMilliseconds, registration,
        }, warnings.Count > 0 ? 2 : 0, warnings);
    }

    public AgentResult Decode(string input, string output, string format = "auto", CancellationToken token = default)
    {
        var source = AgentPaths.Input(input, directory: false);
        var target = AgentPaths.Output(output);
        AgentPaths.KeepReadOnly(source, target);
        return AgentDecoder.Decode(source, target, format, token);
    }

    public AgentResult Diagnose(string folder, int sampleLimit = 5, CancellationToken token = default)
    {
        if (sampleLimit is < 0 or > 100) throw new ArgumentException("--sample-limit 必须为 0–100。");
        string root = AgentPaths.Input(folder, directory: true);
        AgentPaths.CheckProjectTree(root, token);
        var project = ProjectRepository.Open(root, token);
        return AgentProjectDiagnostics.Diagnose(project, sampleLimit, token);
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

    private static (GameScanner Scanner, bool Scoped) Scanner(string root, string? excludeSourceList, string? readerPlan)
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
        return (new(plan == null ? null : (path, _) => plan.GetValueOrDefault(path), exclusions), exclusions?.Count > 0);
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

    internal static object[] EntranceSummaries(IEnumerable<GameCandidate> candidates) => candidates.Select((game, index) => (object)new
    {
        index, game.Root, game.Title, game.EngineId, game.Engine, game.EntryKind, game.EstimatedEntries,
        game.CanExtract, game.CanTrial, game.CanStart, packages = game.PackageCoverage.Count,
    }).ToArray();

    internal static List<string> ScanWarnings(ScanResult report)
    {
        var warnings = new List<string>();
        if (report.Truncated || report.DepthLimited || report.ProbeLimited) warnings.Add("扫描达到预算或深度限制。");
        if (!Entrances(report).Any(game => game.CanStart)) warnings.Add(report.Guidance);
        return warnings;
    }
}
