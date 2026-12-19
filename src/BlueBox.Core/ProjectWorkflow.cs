namespace BlueBox.Core.Workflows;

public enum ExtractionMode { Default, SkipExisting, Resume, RetryFailed }

public sealed record ExtractionExecution(string Action, int ReusedAssets, int RetriedPackages,
    string[] CompletedStages, string[] RetryablePackages, string[] PendingStages)
{
    public string[] ExecutedStages { get; init; } = [];
    public string[] RetriedSources { get; init; } = [];
}

public sealed record ProjectExtractionResult(ProjectSession Project, TextParsingReport Text,
    CompositionReport Composition, OrganizationReport? Organization)
{
    public ExtractionExecution Execution { get; init; } = new("extracted", 0, 0, [], [], []);
}

/// <summary>The extraction stages shared by desktop and headless clients.</summary>
public static class ProjectWorkflow
{
    public static bool HasPendingStage(string projectRoot, string projectId) =>
        WorkflowCheckpoint.HasPendingStage(projectRoot, projectId);

    public static Task<ProjectExtractionResult> ExtractAsync(GameCandidate game, string output, bool autoCompose = true,
        IProgress<WorkProgress>? progress = null, CancellationToken token = default, bool organize = true,
        Func<ProjectSession, bool, IProgress<WorkProgress>?, CancellationToken, Task<CompositionReport>>? compose = null,
        bool enableSemantic = true, OrganizeRules? rules = null, ExtractionMode mode = ExtractionMode.Default,
        string? readerFingerprint = null, bool scanLimited = false) => Task.Run(() =>
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        // A separate mutex serializes full workflows across processes, even when
        // the desktop renderer must acquire the project mutex on its STA thread.
        using var workflow = ProjectMutationGate.Enter(Path.Combine(output, ".bluebox-workflow"), token);
        using var protectedWrites = SafeFiles.ProtectProjectWrites(output);
        rules ??= OrganizeRules.Load(BlindRoundPaths.DefaultState, output);
        var state = new WorkflowCheckpoint(output, game, mode, autoCompose, organize, enableSemantic, rules,
            readerFingerprint, scanLimited);
        ProjectSession project;
        using (ProjectMutationGate.Enter(output, token))
        {
            using (state.VerifiedSources)
            {
                var existing = state.Prepare(token);
                if (existing != null && state.ReturnExisting) return state.Result(existing);
                if (state.ShouldRun("extract"))
                {
                    state.Begin("extract", existing);
                    project = new ExtractionService().ExtractWorkflow(game, output, progress, token, enableSemantic, state);
                    state.Commit("extract", project, token);
                }
                else project = existing!;
            }
            if (state.ShouldRun("text"))
            {
                state.Begin("text", project);
                state.Text = ProjectTextService.Run(project, progress, token, enableSemantic: enableSemantic);
                state.Commit("text", project, token);
            }
            if (state.ShouldRun("convert"))
            {
                state.Begin("convert", project);
                PgdConversionService.Run(project, progress, token);
                state.Commit("convert", project, token);
            }
            ResourceGroups.Apply(project, token, rules: rules);
            if (state.ShouldRun("compose")) state.Begin("compose", project);
        }
        if (state.ShouldRun("compose"))
        {
            state.Composition = compose == null
                ? ProjectCompositionService.Run(project, autoCompose, progress, token)
                : compose(project, autoCompose, progress, token).GetAwaiter().GetResult();
            using var mutation = ProjectMutationGate.Enter(output, token);
            ProjectMutationGate.VerifyCurrent(project);
            ProjectTextService.RefreshStages(project);
            state.Commit("compose", project, token);
        }
        if (organize && state.ShouldRun("organize"))
        {
            using var mutation = ProjectMutationGate.Enter(output, token);
            ProjectMutationGate.VerifyCurrent(project);
            state.Begin("organize", project);
            try
            {
                state.Organization = ProjectOrganizer.RunCore(project, progress, token, rules: rules, published: state.Published);
                state.Commit("organize", project, token);
            }
            catch (OperationCanceledException)
            {
                SaveCurrentStatus(project, "已暂停，分类整理可继续");
                throw;
            }
            catch (IOException)
            {
                SaveCurrentStatus(project, "分类整理未完成，可继续");
                throw;
            }
        }
        return state.Result(project);
    }, token);

    private static void SaveCurrentStatus(ProjectSession project, string status)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            using var mutation = ProjectMutationGate.Enter(project.Root, timeout.Token);
            ProjectMutationGate.VerifyCurrent(project);
            project.Document.Status = status;
            DataJson.Save(project.ProjectFile, project.Document);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            // The earlier error remains the caller's result. Another writer's current project state wins.
        }
    }
}
