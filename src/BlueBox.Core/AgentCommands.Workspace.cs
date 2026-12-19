using System.Text.Json;

namespace BlueBox.Core;

public sealed partial class AgentCommands
{
    public AgentResult RegisterExistingProject(string folder, string? settingsPath = null,
        string? reportPath = null, CancellationToken token = default)
    {
        string root = AgentPaths.Input(folder, directory: true);
        CheckEngineLibraryPath(root);
        using var guard = ProjectMutationGate.Enter(root, token);
        var project = ProjectRepository.OpenLibraryProject(root, token: token);
        string settings = PrepareRegistration(new(Register: true, SettingsPath: settingsPath, ReportPath: reportPath),
            root, project.Document.SourceRoot, project.Document.CoExtraction?.StagedRoot)!;
        token.ThrowIfCancellationRequested();
        bool added = new UserSettingsStore(settings).RegisterExisting(project);
        return new(new
        {
            project = root, project.Document.ProjectId, project.Document.Title,
            project.Document.ExtractionSource, extractionSourceDescription = ExtractionSource.Describe(project.Document.ExtractionSource),
            registration = new { path = settings, registered = true, alreadyRegistered = !added }
        });
    }

    public AgentResult Workspace(string? settingsPath = null) => Workspace(settingsPath, reportPath: null);

    public AgentResult Workspace(string? settingsPath, string? reportPath)
    {
        string path = AgentPaths.Output(settingsPath ?? UserSettingsStore.GetDefaultPath(portableRoot), directory: false);
        if (reportPath != null)
        {
            reportPath = AgentPaths.Output(reportPath, directory: false);
            KeepReportDisjoint(path, reportPath);
            CheckPortableReportTarget(reportPath);
        }

        var (settings, exists) = new UserSettingsStore(path).ReadSnapshot();
        bool configured = !string.IsNullOrWhiteSpace(settings.OutputBase);
        string rules = Path.GetFullPath(PortableRulesPath);
        var projects = settings.Recent.Select(record => DescribeWorkspaceProject(record, reportPath)).ToArray();
        return new(new
        {
            settingsPath = path,
            settingsExists = exists,
            blindWorkspace = BlindRoundPaths.Current,
            explorationBudget = ExplorationBudget.Policy,
            outputBase = UserSettingsStore.ResolveOutputBase(portableRoot, settings.OutputBase),
            outputBaseConfigured = configured,
            settings.AutoCompose,
            portableRulesPath = rules,
            portableRulesExists = File.Exists(rules),
            projectCount = projects.Length,
            projects
        });
    }

    private static object DescribeWorkspaceProject(RecentProject record, string? reportPath)
    {
        string? root = TryResolveWorkspaceProjectRoot(record.Root);
        if (root != null && reportPath != null) KeepReportDisjoint(root, reportPath);
        bool exists = Directory.Exists(root);
        var current = exists ? TryReadWorkspaceProject(root!) : null;
        string availability = record.Availability(exists, current);
        if (availability == "different-project") current = null;
        if (current != null) record.UpdateCoExtraction(current);
        var extractionSource = current == null ? record.ExtractionSource : current.ExtractionSource;
        return new
        {
            record.Root,
            title = string.IsNullOrWhiteSpace(current?.Title) ? record.Title : current.Title,
            engine = string.IsNullOrWhiteSpace(current?.Engine) ? record.Engine : current.Engine,
            status = string.IsNullOrWhiteSpace(current?.Status) ? record.RecordStatus : current.Status,
            coverage = current == null ? record.Coverage : ProjectTextService.Summary(current),
            sourceRoot = current?.SourceRoot ?? record.SourceRoot,
            assetCount = current?.AssetCount ?? record.AssetCount,
            dialogueCount = current?.DialogueCount ?? record.DialogueCount,
            registeredUtc = record.RegisteredUtc == default ? (DateTime?)null : record.RegisteredUtc,
            lastOpenedUtc = record.LastOpenedUtc == default ? (DateTime?)null : record.LastOpenedUtc,
            extractionSource, extractionSourceDescription = ExtractionSource.Describe(extractionSource),
            coExtractionOrigin = current?.CoExtraction?.Origin,
            record.PatchCount,
            record.CoExtractionBadge,
            availability,
            existsOnDisk = exists
        };
    }

    private static string? TryResolveWorkspaceProjectRoot(string root)
    {
        if (!Path.IsPathFullyQualified(root)) return null;
        try { return AgentPaths.Output(root, directory: true); }
        catch (Exception error) when (IsUnavailableWorkspaceProject(error)) { return null; }
    }

    internal static ProjectDocument? TryReadWorkspaceProject(string root, long? limitBytes = null)
    {
        try
        {
            // Check the leaf and its ancestors before opening the atomically replaced project header.
            string path = AgentPaths.Output(Path.Combine(root, CoExtractionPatchSnapshots.ProjectIndex), directory: false);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                limitBytes.HasValue ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete);
            if (limitBytes.HasValue && stream.Length > limitBytes.Value) return null;
            using var reader = new StreamReader(stream);
            using var header = JsonDocument.Parse(reader.ReadToEnd(), new JsonDocumentOptions { AllowDuplicateProperties = false });
            var fields = header.RootElement;
            if (fields.ValueKind != JsonValueKind.Object) return null;
            var names = fields.EnumerateObject().Select(field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!names.Contains("schemaVersion") || !names.Contains("projectId") ||
                !names.Contains("assetCount") || !names.Contains("dialogueCount"))
                return null;
            var current = fields.Deserialize<ProjectDocument>(DataJson.Options);
            if (current is not { SchemaVersion: 1, TextStatus: not null, AssetCount: >= 0, DialogueCount: >= 0 } ||
                string.IsNullOrWhiteSpace(current.ProjectId) ||
                (string.IsNullOrWhiteSpace(current.Title) && string.IsNullOrWhiteSpace(current.Engine)))
                return null;
            if (current.CoExtraction is { } origin &&
                (origin.Origin is not ("ingest" or "patch") || origin.Patches == null || origin.Patches.Any(patch => patch is null)))
                return null;
            return current;
        }
        catch (Exception error) when (IsUnavailableWorkspaceProject(error))
        {
            return null;
        }
    }

    private static bool IsUnavailableWorkspaceProject(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or JsonException or NotSupportedException;
}
