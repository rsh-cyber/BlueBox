namespace BlueBox.Core;

public sealed record ProjectCommandOptions(string? RulesPath = null, bool Register = false,
    string? SettingsPath = null, string? ReportPath = null);

public sealed partial class AgentCommands
{
    private string PortableRulesPath => Path.Combine(portableRoot, "Data", OrganizeRules.FileName);

    public void CheckPortableReportTarget(string path)
    {
        KeepReportDisjoint(PortableRulesPath, path);
        KeepReportDisjoint(UserSettingsStore.GetDefaultPath(portableRoot), path);
    }

    public AgentResult Ingest(string staged, string output, string? manifest = null, string? title = null, string? engine = null,
        string? sourceRoot = null, bool decode = true, bool saveRules = false, ProjectCommandOptions? options = null,
        IProgress<WorkProgress>? progress = null, CancellationToken token = default)
    {
        var plan = ExternalIngest.Prepare(staged, output, portableRoot, manifest, title, engine, sourceRoot,
            options?.RulesPath, saveRules, decode, token);
        string? settings = PrepareRegistration(options, plan.Target, plan.StagedRoot, plan.SourceRoot, plan.ManifestPath, plan.RulesPath);
        var result = ExternalIngest.Run(plan, progress, token);
        var warnings = result.Warnings.ToList();
        var project = result.Project;
        var registration = Register(settings, project, warnings);
        var overview = AgentProjectDiagnostics.Analyze(project, null, sampleLimit: null, token);
        return new(new
        {
            project = project.Root, project.Document.Title, project.Document.Engine, project.Document.Status,
            assets = project.Assets.Count, lines = project.Lines.Count, overview.Dialogue, overview.DynamicPortraits,
            overview.Meta, overview.Classification.Categories,
            coExtraction = project.Document.CoExtraction, organization = result.Organization, registration
        }, warnings.Count == 0 ? 0 : 2, warnings);
    }

    public AgentResult Patch(string folder, string manifestOrDirectory, bool decode = true,
        ProjectCommandOptions? options = null, CancellationToken token = default)
    {
        string root = AgentPaths.Input(folder, directory: true);
        string patch = AgentPaths.Input(manifestOrDirectory);
        string patchRoot = Directory.Exists(patch) ? patch : Path.GetDirectoryName(patch)!;
        var document = MutationDocument(root);
        AgentPaths.KeepDisjoint(root, patchRoot);
        string? settings = PrepareRegistration(options, root, patchRoot, document.SourceRoot, document.CoExtraction?.StagedRoot, options?.RulesPath);
        var result = CoExtractionPatchService.Patch(root, patch, portableRoot, options?.RulesPath, noDecode: !decode, token);
        return PatchResponse(result, settings);
    }

    public AgentResult Rollback(string folder, string? snapshot = null, ProjectCommandOptions? options = null,
        CancellationToken token = default, string? portableRulesPath = null)
    {
        string root = AgentPaths.Input(folder, directory: true);
        var document = MutationDocument(root);
        string? settings = PrepareRegistration(options, root, document.SourceRoot, document.CoExtraction?.StagedRoot, portableRulesPath);
        var result = CoExtractionPatchService.Rollback(root, snapshot, portableRoot, token, portableRulesPath);
        return PatchResponse(result, settings);
    }

    private static AgentResult PatchResponse(CoExtractionPatchResult result, string? settings)
    {
        var warnings = result.Warnings.ToList();
        var registration = Register(settings, result.Project, warnings);
        return new(new
        {
            project = result.Project.Root, result.SnapshotId, result.Provenance, result.AddedAssets, result.UpdatedAssets,
            result.UpdatedDialogue, result.AddedDialogue, result.RemovedFiles, result.RolledBackSnapshots, result.PreservedMetadata,
            assets = result.Project.Assets.Count, lines = result.Project.Lines.Count, registration
        }, warnings.Count == 0 ? 0 : 2, warnings);
    }

    private static ProjectDocument MutationDocument(string root)
    {
        string file = AgentPaths.Input(SafeFiles.Child(root, "bluebox.project.json"), directory: false);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var document = System.Text.Json.JsonSerializer.Deserialize<ProjectDocument>(stream, DataJson.Options)
            ?? throw new InvalidDataException("项目清单为空。");
        if (document.Imported) throw new ArgumentException("导入结果为只读，请选择蓝匣原生项目。");
        foreach (string? path in new[] { document.SourceRoot, document.CoExtraction?.StagedRoot })
            if (path != null && Path.IsPathFullyQualified(path)) AgentPaths.KeepReadOnly(path, root);
        return document;
    }

    private string? PrepareRegistration(ProjectCommandOptions? options, string projectRoot, params string?[] inputs)
    {
        if (options == null) return null;
        if (options.SettingsPath != null && !options.Register) throw new ArgumentException("--settings-path 需要 --register。");
        string? settings = options.Register
            ? AgentPaths.Output(options.SettingsPath ?? UserSettingsStore.GetDefaultPath(portableRoot), directory: false)
            : null;
        var protectedPaths = inputs.OfType<string>().Where(path => !string.IsNullOrWhiteSpace(path))
            .Append(projectRoot).Append(PortableRulesPath);
        foreach (string path in protectedPaths)
        {
            if (settings != null) AgentPaths.KeepDisjoint(path, settings);
            if (options.ReportPath != null) KeepReportDisjoint(path, options.ReportPath);
        }
        if (options.ReportPath != null && settings != null) KeepReportDisjoint(settings, options.ReportPath);
        return settings;
    }

    private static object? Register(string? path, ProjectSession project, List<string> warnings)
    {
        if (path == null) return null;
        try
        {
            _ = new UserSettingsStore(path).Register(project);
            return new { path, registered = true };
        }
        catch (Exception error) when (ExternalIntake.IsInputFailure(error) || error is System.Text.Json.JsonException)
        {
            warnings.Add("项目处理已完成，登记未成功：" + error.Message);
            return new { path, registered = false };
        }
    }
}
