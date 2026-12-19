namespace BlueBox.Core;

public sealed record ProjectCommandOptions(string? RulesPath = null, bool Register = false,
    string? SettingsPath = null, string? ReportPath = null);

public sealed partial class AgentCommands
{
    private string PortableRulesPath => Path.Combine(portableRoot, "Data", OrganizeRules.FileName);
    private string LocalEngineDirectory => Path.Combine(portableRoot, "Data", "engine-library");
    public const int DefaultVoiceAlignmentSamples = 15;
    public const int MaxVoiceAlignmentSamples = 50;

    private void CheckEngineLibraryPath(string path)
    {
        AgentPaths.KeepDisjoint(LocalEngineDirectory, path);
        AgentPaths.KeepDisjoint(Path.Combine(portableRoot, "Data", "issue-proposals"), path);
        foreach (string protectedPath in ToolDirectories()) AgentPaths.KeepDisjoint(protectedPath, path);
    }

    private IEnumerable<string> ToolDirectories()
    {
        yield return Path.Combine(portableRoot, "工具库");
        yield return Path.Combine(portableRoot, "Data", "tool-library");
        yield return Path.Combine(portableRoot, "Data", "community-tool-posts");
    }

    public AgentResult LocalEngineList(CancellationToken token = default)
    {
        if (BlindTestMode.IsActive) throw new ArgumentException("盲测不读取历史本机引擎。可在本轮项目验证后提交新方案供用户审核。");
        var inventory = new LocalEngineStore(portableRoot).List(token);
        return new(inventory with
        {
            Confirmed = inventory.Confirmed.Select(record => record with { ConfirmSeal = null }).ToArray()
        }, inventory.Warnings.Count == 0 ? 0 : 2, inventory.Warnings);
    }

    public AgentResult LocalEnginePropose(string source, string project, LocalEngineProposal proposal, CancellationToken token = default)
    {
        var pending = new LocalEngineStore(portableRoot).Propose(proposal, source, project, token);
        const string confirmation = "提案已进入待确认池。请在桌面端「AI 共解 → 本机引擎」或「设置 → 使用说明 → 本机引擎」审阅并点击确认写入，或在本机交互式终端运行 local-engine confirm <id>。";
        var submissionPreflight = TelemetrySanitizer.CheckRecipeShareability(pending);
        return new(new { proposal = pending, confirmationRequired = true, submissionPreflight },
            Warnings: submissionPreflight == null ? [confirmation] : [confirmation, submissionPreflight.Message]);
    }

    public AgentResult LocalEngineWithdraw(string id, CancellationToken token = default)
    {
        if (!new LocalEngineStore(portableRoot).WithdrawProposal(id, token))
            throw new ArgumentException("未找到可撤回的本机引擎待确认提案。", nameof(id));
        return new(new { id });
    }

    public void CheckPortableReportTarget(string path)
    {
        KeepReportDisjoint(PortableRulesPath, path);
        KeepReportDisjoint(UserSettingsStore.GetDefaultPath(portableRoot), path);
        KeepReportDisjoint(LocalEngineDirectory, path);
        KeepReportDisjoint(Path.Combine(portableRoot, "Data", "issue-proposals"), path);
        KeepReportDisjoint(Path.Combine(portableRoot, "Data", "telemetry"), path);
        foreach (string protectedPath in ToolDirectories()) KeepReportDisjoint(protectedPath, path);
    }

    public AgentResult Ingest(string staged, string output, string? manifest = null, string? title = null, string? engine = null,
        string? sourceRoot = null, bool decode = true, bool saveRules = false, ProjectCommandOptions? options = null,
        IProgress<WorkProgress>? progress = null, CancellationToken token = default,
        bool strict = false, string? reviewId = null, bool summary = false)
    {
        CheckEngineLibraryPath(AgentPaths.Output(output, directory: true));
        var plan = ExternalIngest.Prepare(staged, output, portableRoot, manifest, title, engine, sourceRoot,
            options?.RulesPath, saveRules, decode, token);
        strict |= reviewId != null;
        if (reviewId != null && !string.Equals(reviewId, plan.Review.ReviewId, StringComparison.OrdinalIgnoreCase))
            return IntakeDiagnostics.Blocked(plan.Review, "review-changed", "清单、台词文件或暂存目录清单已改变，请重新预检。");
        if (strict && !plan.Review.CanProceed)
            return IntakeDiagnostics.Blocked(plan.Review, "invalid-dialogue", "台词预检未通过，未发布项目。");
        string? settings = PrepareRegistration(options, plan.Target, plan.StagedRoot, plan.SourceRoot, plan.ManifestPath, plan.RulesPath);
        ExternalIngest.Result result;
        try { result = ExternalIngest.Run(plan, progress, token, strict); }
        catch (DialogueDeclined error)
        {
            return IntakeDiagnostics.Blocked(plan.Review, "verification-failed", error.Message, error);
        }
        var warnings = result.Warnings.ToList();
        var project = result.Project;
        var registration = Register(settings, project, warnings);
        var issues = result.Issues.ToList();
        if (plan.SourceRoot == null)
        {
            const string note = "未提供 --source-root 绑定原始游戏目录；项目可正常浏览整理，但后续无法基于此项目提交本机引擎提案。";
            warnings.Add(note);
            issues.Add(new("missing-source-root", "sourceRoot", note, 1, "notice"));
        }
        var overview = AgentProjectDiagnostics.Analyze(project, null, sampleLimit: null, token);
        if (overview.Dialogue.BodyLines > 0 && overview.Dialogue.BodyVoiceLinks == 0 && AgentVoiceAlignment.HasVoiceCandidates(project))
        {
            const string note = "已入库台词尚未关联语音；若脚本含语音调用，可用 voice-align 反查并批量对齐，或在入库清单填写 voiceRelativePath。";
            warnings.Add(note);
            issues.Add(new("missing-voice-links", "voiceRelativePath", note, 1, "notice"));
        }
        // Preserve the legacy exit code for purely advisory source/voice guidance.
        int exitCode = warnings.Count == issues.Count(i => i.Severity == "notice") ? 0 : 2;
        var verification = project.Document.CoExtraction?.ScriptAcceptance;
        var intakeVerification = project.Document.CoExtraction?.IntakeVerification;
        string state = result.Rejected != 0 ? "partial" : verification?.State ?? "unrecorded";
        if (summary)
            return new(new
            {
                state, published = true, intakeVerification, project = project.Root, assets = project.Assets.Count, lines = project.Lines.Count,
                result.Imported, result.Rejected, dialogueReview = plan.Review, scriptAcceptance = verification,
                overview.Dialogue, registration
            }, exitCode, warnings) { Issues = issues };
        return new(new
        {
            state, published = true, intakeVerification, result.Imported, result.Rejected, dialogueReview = plan.Review,
            project = project.Root, project.Document.Title, project.Document.Engine, project.Document.Status,
            assets = project.Assets.Count, lines = project.Lines.Count, overview.Dialogue, overview.DynamicPortraits,
            overview.Meta, overview.Classification.Categories,
            project.Document.ExtractionSource, extractionSourceDescription = ExtractionSource.Describe(project.Document.ExtractionSource),
            scriptAcceptance = project.Document.CoExtraction?.ScriptAcceptance,
            sourceCoverage = ProjectSourceCoverage.From(project), coExtraction = project.Document.CoExtraction, organization = result.Organization, registration
        }, exitCode, warnings) { Issues = issues };
    }

    public AgentResult VoiceAlignInspect(string folder, int sampleLimit = DefaultVoiceAlignmentSamples, CancellationToken token = default)
    {
        ValidateVoiceSampleLimit(sampleLimit);
        string root = AgentPaths.Input(folder, directory: true);
        using var guard = ProjectMutationGate.Enter(root, token);
        AgentPaths.CheckProjectTree(root, token);
        ProjectMutationGate.VerifyNoPendingTransaction(root);
        _ = MutationDocument(root);
        return AgentVoiceAlignment.Inspect(ProjectRepository.OpenForVoiceAlignment(root, token), sampleLimit, token);
    }

    public AgentResult VoiceAlignMatch(string folder, string ruleFile, bool dryRun = true, int sampleLimit = DefaultVoiceAlignmentSamples,
        ProjectCommandOptions? options = null, CancellationToken token = default)
    {
        string path = AgentPaths.Input(ruleFile, directory: false);
        return VoiceAlignMatch(folder, AgentVoiceAlignment.ReadRule(path, token), dryRun, sampleLimit, options, path, token);
    }

    public AgentResult VoiceAlignMatch(string folder, System.Text.Json.JsonElement rule, bool dryRun = true,
        int sampleLimit = DefaultVoiceAlignmentSamples, ProjectCommandOptions? options = null, CancellationToken token = default) =>
        VoiceAlignMatch(folder, AgentVoiceAlignment.ReadRule(rule), dryRun, sampleLimit, options, null, token);

    private AgentResult VoiceAlignMatch(string folder, VoiceAlignmentRule rule, bool dryRun, int sampleLimit,
        ProjectCommandOptions? options, string? ruleFile, CancellationToken token)
    {
        ValidateVoiceSampleLimit(sampleLimit);
        if (dryRun && options != null && (options.Register || options.RulesPath != null || options.SettingsPath != null || options.ReportPath != null))
            throw new ArgumentException("语音试配为只读，整理和登记选项仅用于正式应用。");
        string root = AgentPaths.Input(folder, directory: true);
        CheckEngineLibraryPath(root);
        using var guard = ProjectMutationGate.Enter(root, token);
        AgentPaths.CheckProjectTree(root, token);
        ProjectMutationGate.VerifyNoPendingTransaction(root);
        var document = MutationDocument(root);
        string? settings = dryRun ? null : PrepareRegistration(options, root, document.SourceRoot,
            document.CoExtraction?.StagedRoot, ruleFile, options?.RulesPath);
        var plan = AgentVoiceAlignment.Match(ProjectRepository.OpenForVoiceAlignment(root, token), rule, sampleLimit, token);
        var warnings = plan.Warnings.ToList();
        if (dryRun)
            return new(new { mode = "match", dryRun = true, plan.Strategy, plan.Summary, plan.Samples, plan.Issues },
                warnings.Count == 0 ? 0 : 2, warnings);

        var patch = plan.Bindings.Count == 0 ? null :
            CoExtractionPatchService.Patch(root, plan.Bindings, plan.Provenance, portableRoot, options?.RulesPath, token);
        if (patch != null)
        {
            warnings.AddRange(patch.Warnings.Take(sampleLimit));
            if (patch.Warnings.Count > sampleLimit)
                warnings.Add($"另有 {patch.Warnings.Count - sampleLimit} 条补丁和整理提示，详见项目整理报告。");
        }
        bool applied = patch?.SnapshotId is { Length: > 0 };
        var registration = applied ? Register(settings, patch!.Project, warnings) : null;
        return new(new
        {
            mode = "match", dryRun = false, applied, snapshotId = applied ? patch!.SnapshotId : null,
            updatedDialogue = patch?.UpdatedDialogue ?? 0, registration,
            plan.Strategy, plan.Summary, plan.Samples, plan.Issues
        }, warnings.Count == 0 && applied ? 0 : 2, warnings.Select(AgentVoiceAlignment.ResponseText).ToArray());
    }

    private static void ValidateVoiceSampleLimit(int sampleLimit)
    {
        if (sampleLimit is < 1 or > MaxVoiceAlignmentSamples)
            throw new ArgumentException("语音对齐的 sampleLimit 必须为 1–50。");
    }

    public AgentResult Patch(string folder, string manifestOrDirectory, bool decode = true,
        ProjectCommandOptions? options = null, CancellationToken token = default, bool preflight = false, bool summary = false)
    {
        string root = AgentPaths.Input(folder, directory: true);
        CheckEngineLibraryPath(root);
        string patch = AgentPaths.Input(manifestOrDirectory);
        string patchRoot = Directory.Exists(patch) ? patch : Path.GetDirectoryName(patch)!;
        AgentPaths.KeepDisjoint(root, patchRoot);
        if (preflight)
        {
            if (options?.Register == true) throw new ArgumentException("补丁预检不能注册项目。");
            var review = PatchPreflight.Inspect(root, patch, options?.RulesPath, token);
            return new(review, review.CanProceed ? 0 : 2, review.Issues.Select(i => i.Message).ToArray())
                { Issues = review.Issues };
        }
        var document = MutationDocument(root);
        string? settings = PrepareRegistration(options, root, patchRoot, document.SourceRoot, document.CoExtraction?.StagedRoot, options?.RulesPath);
        var result = CoExtractionPatchService.Patch(root, patch, portableRoot, options?.RulesPath, noDecode: !decode, token);
        return PatchResponse(result, settings, summary);
    }

    public AgentResult Rollback(string folder, string? snapshot = null, ProjectCommandOptions? options = null,
        CancellationToken token = default, string? portableRulesPath = null)
    {
        string root = AgentPaths.Input(folder, directory: true);
        CheckEngineLibraryPath(root);
        var document = MutationDocument(root);
        string? settings = PrepareRegistration(options, root, document.SourceRoot, document.CoExtraction?.StagedRoot, portableRulesPath);
        var result = CoExtractionPatchService.Rollback(root, snapshot, portableRoot, token, portableRulesPath);
        return PatchResponse(result, settings);
    }

    private static AgentResult PatchResponse(CoExtractionPatchResult result, string? settings, bool summary = false)
    {
        var warnings = result.Warnings.ToList();
        var registration = Register(settings, result.Project, warnings);
        var issues = result.Issues.ToList();
        int other = warnings.Count - issues.Sum(i => i.Count);
        if (other > 0) issues.Add(new("patch-review", "patch", "其他变更仍需核对。查看完整补丁警告。", other, "warning"));
        if (summary)
            return new(new
            {
                project = result.Project.Root, result.SnapshotId, result.Impact, result.AddedAssets, result.UpdatedAssets,
                result.UpdatedDialogue, result.AddedDialogue, scriptAcceptance = result.Project.Document.CoExtraction?.ScriptAcceptance,
                assets = result.Project.Assets.Count, lines = result.Project.Lines.Count, registration
            }, warnings.Count == 0 ? 0 : 2, warnings) { Issues = issues };
        return new(new
        {
            project = result.Project.Root, result.SnapshotId, result.Impact, result.Provenance, result.AddedAssets, result.UpdatedAssets,
            sourceCoverage = ProjectSourceCoverage.From(result.Project),
            result.Project.Document.ExtractionSource, extractionSourceDescription = ExtractionSource.Describe(result.Project.Document.ExtractionSource),
            scriptAcceptance = result.Project.Document.CoExtraction?.ScriptAcceptance,
            result.UpdatedDialogue, result.AddedDialogue, result.RemovedFiles, result.RolledBackSnapshots, result.PreservedMetadata,
            assets = result.Project.Assets.Count, lines = result.Project.Lines.Count, registration
        }, warnings.Count == 0 ? 0 : 2, warnings) { Issues = issues };
    }

    private static ProjectDocument MutationDocument(string root)
    {
        string file = SafeFiles.Child(root, "bluebox.project.json");
        if (!File.Exists(file)) throw new ArgumentException("导入结果为只读，请选择蓝匣原生项目。");
        file = AgentPaths.Input(file, directory: false);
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
        if (settings != null) CheckEngineLibraryPath(settings);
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

    private sealed record RegistrationReceipt(string path, bool registered);
    private static RegistrationReceipt? Register(string? path, ProjectSession project, List<string> warnings)
    {
        if (path == null) return null;
        try
        {
            _ = new UserSettingsStore(path).Register(project);
            return new(path, true);
        }
        catch (Exception error) when (ExternalIntake.IsInputFailure(error) || error is System.Text.Json.JsonException)
        {
            warnings.Add("项目处理已完成，登记未成功：" + error.Message);
            return new(path, false);
        }
    }
}
