namespace BlueBox.Core.Workflows;

public sealed record ProjectExtractionResult(ProjectSession Project, TextParsingReport Text,
    CompositionReport Composition, OrganizationReport? Organization);

/// <summary>The extraction stages shared by desktop and headless clients.</summary>
public static class ProjectWorkflow
{
    public static async Task<ProjectExtractionResult> ExtractAsync(GameCandidate game, string output, bool autoCompose = true,
        IProgress<WorkProgress>? progress = null, CancellationToken token = default, bool organize = true,
        Func<ProjectSession, bool, IProgress<WorkProgress>?, CancellationToken, Task<CompositionReport>>? compose = null,
        bool enableSemantic = true, OrganizeRules? rules = null)
    {
        var project = await Task.Run(() => new ExtractionService().Extract(game, output, progress, token, enableSemantic: enableSemantic), token);
        var text = await Task.Run(() => ProjectTextService.Run(project, progress, token, enableSemantic: enableSemantic), token);
        await Task.Run(() => PgdConversionService.Run(project, progress, token), token);
        ResourceGroups.Apply(project, token, rules: rules);
        var composition = compose == null
            ? await Task.Run(() => ProjectCompositionService.Run(project, autoCompose, progress, token), token)
            : await compose(project, autoCompose, progress, token);
        ProjectTextService.RefreshStages(project);
        OrganizationReport? organization = null;
        try
        {
            if (organize) organization = await Task.Run(() => ProjectOrganizer.Run(project, progress, token, rules: rules), token);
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
        return new(project, text, composition, organization);
    }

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
