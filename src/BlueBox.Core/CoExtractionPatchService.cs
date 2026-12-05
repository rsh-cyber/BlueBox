using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

internal sealed record CoExtractionPatchResult(ProjectSession Project, string SnapshotId, CoExtractionProvenance? Provenance,
    int AddedAssets, int UpdatedAssets, int UpdatedDialogue, int AddedDialogue, int RemovedFiles,
    IReadOnlyList<string> RolledBackSnapshots, string? PreservedMetadata, IReadOnlyList<string> Warnings);

internal static class CoExtractionPatchService
{
    private const string ManifestName = "patch-manifest.json";
    private const int ManifestLimit = 16 * 1024 * 1024;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly JsonSerializerOptions ManifestJson = new(DataJson.Options)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 32
    };

    private sealed record AssetOverride(string AssetId, string? BrowseCategory, string? BrowseGroup, string? CategoryEvidence);
    private sealed record DialoguePatch(string Id, string? Speaker, string? Translation, string? VoiceAssetId, string? Evidence,
        DialogueAddition? AddDialogue = null);
    private sealed record DialogueAddition(string? Id, string SourceScript, int SourceLine, string? Speaker, string? Original,
        string? Translation, string? Kind, string? VoiceRelativePath, string? Evidence, CoExtractionProvenance? Provenance = null);
    private sealed record PatchManifest(int SchemaVersion, CoExtractionProvenance? Provenance, ExternalAssetInput[]? AddAssets,
        AssetOverride[]? AssetOverrides, DialoguePatch[]? DialoguePatches, DialogueAddition[]? AddDialogue, string? RulesFile);

    internal static CoExtractionPatchResult Patch(string projectPath, string patchPath, string portableRoot, string? explicitRules = null,
        bool noDecode = false, CancellationToken token = default)
    {
        string root = AgentPaths.Input(projectPath, directory: true);
        _ = ReadNativeDocument(root);
        string input = AgentPaths.Input(patchPath);
        string manifestPath = Directory.Exists(input) ? AgentPaths.Input(Path.Combine(input, ManifestName), directory: false) : input;
        string source = Path.GetDirectoryName(manifestPath)!;
        AgentPaths.KeepDisjoint(root, source);
        var manifest = ReadManifest(manifestPath);
        string? ruleSource = manifest.RulesFile == null ? null : AgentPaths.Input(
            AgentPaths.SourceMember(source, manifest.RulesFile, allowAbsolute: false), directory: false);
        if (explicitRules != null)
        {
            explicitRules = AgentPaths.Input(explicitRules, directory: false);
            if (ruleSource != null) AgentPaths.KeepDisjoint(explicitRules, Path.Combine(root, CoExtractionPatchSnapshots.RulesIndex));
            OrganizeRules.ValidateFile(explicitRules, root);
        }

        using var guard = ProjectMutationGate.EnterTransaction(root, token);
        var snapshots = new CoExtractionPatchSnapshots(root);
        AgentPaths.CheckProjectTree(root, token);
        var warnings = new List<string>();
        _ = Recover(snapshots, portableRoot, warnings, token);
        string id = Guid.NewGuid().ToString("N");
        string work = snapshots.CreateWork(id);
        bool journalActive = false;
        try
        {
            string snapshotStage = Path.Combine(work, "snapshot");
            var backups = snapshots.BackUpIndexes(snapshotStage, token);
            var project = ProjectRepository.OpenForOutput(root, token);
            if (project.Document.Imported) throw new ArgumentException("导入结果为只读，无法应用补丁。");

            string? stagedRules = ruleSource == null ? null : StageRules(ruleSource, work, root);
            string intake = snapshots.IntakePath(id);
            var staging = new ProjectSession { Root = intake };
            ExternalIntake.AddAssets(staging, source, manifest.AddAssets ?? [], id, !noDecode, warnings, token);
            var assetCount = ApplyAssetOverrides(project, manifest.AssetOverrides ?? [], warnings, token);
            project.Assets.AddRange(staging.Assets);
            var dialogueCounts = ApplyDialogue(project, manifest, warnings, token);
            var counts = new PatchChangeCount(staging.Assets.Count, assetCount, dialogueCounts.Updated, dialogueCounts.Added);
            if (counts is { AddedAssets: 0, UpdatedAssets: 0, UpdatedDialogue: 0, AddedDialogue: 0 } && stagedRules == null)
            {
                if (warnings.Count == 0) warnings.Add("补丁未包含可应用的变更。");
                return Result(ProjectRepository.OpenForOutput(root, token), "", manifest.Provenance, counts, 0, [], null, warnings);
            }

            var addedFiles = snapshots.ReadStagedAdditions(id, token);
            var snapshot = new PatchSnapshot(1, project.Document.ProjectId, id, id, DateTimeOffset.UtcNow, manifest.Provenance,
                counts, backups, addedFiles);
            snapshots.VerifyCurrent(backups, token);
            var reference = snapshots.PublishSnapshot(snapshotStage, snapshot, token);
            snapshots.Start(new(1, snapshot.ProjectId, id, "apply", [reference]));
            journalActive = true;

            snapshots.PublishAdditions(snapshot, token);
            foreach (var asset in staging.Assets) ExternalIntake.Relocate(asset, intake, root);
            foreach (var line in project.Lines)
                for (int i = 0; i < line.VoicePaths.Count; i++)
                    if (SafeFiles.Within(line.VoicePaths[i], intake))
                        line.VoicePaths[i] = CoExtractionPatchSnapshots.Checked(root, ExternalIntake.Relative(intake, line.VoicePaths[i]), directory: false);
            if (stagedRules != null) File.Move(stagedRules, CoExtractionPatchSnapshots.Checked(root, CoExtractionPatchSnapshots.RulesIndex, directory: false), overwrite: true);
            (project.Document.CoExtraction ??= new() { Origin = "patch" }).Patches.Add(new(id, id, snapshot.CreatedUtc, manifest.Provenance,
                counts.AddedAssets, counts.UpdatedAssets, counts.UpdatedDialogue, counts.AddedDialogue, reference.Sha256));
            project.Document.AssetCount = project.Assets.Count;
            project.Document.DialogueCount = project.Lines.Count;
            project.Document.VoiceLinks = project.Lines.Count(line => line.VoicePaths.Count > 0);
            project.Document.VoiceCandidateCount = project.Lines.Count(line => line.VoiceCandidatePath.Length > 0);
            project.Document.IndexedVoiceLinks = project.Lines.Count(line => line.IndexedVoiceEntries.Count > 0);
            DynamicPortraitModels.Discover(project, token);
            CoExtractionProject.Save(project, token);
            Refresh(project, portableRoot, explicitRules, preserveCanonical: false, warnings, token);
            snapshots.Finish();
            journalActive = false;
            return Result(project, id, manifest.Provenance, counts, 0, [], null, warnings);
        }
        catch (Exception failure) when (journalActive)
        {
            try
            {
                _ = Recover(snapshots, portableRoot, warnings, CancellationToken.None);
                journalActive = false;
            }
            catch (Exception recoveryFailure)
            {
                throw new IOException("补丁提交中断，恢复记录已保留。" + failure.Message + " · " + recoveryFailure.Message, failure);
            }
            if (warnings.Count > 0 && failure is not OperationCanceledException)
                throw new IOException(failure.Message + " · " + string.Join("；", warnings), failure);
            throw;
        }
        finally
        {
            if (!journalActive) snapshots.RemoveWork(id, warnings);
        }
    }

    internal static CoExtractionPatchResult Rollback(string projectPath, string? snapshotId, string portableRoot,
        CancellationToken token = default, string? portableRulesPath = null)
    {
        string root = AgentPaths.Input(projectPath, directory: true);
        _ = ReadNativeDocument(root);
        if (snapshotId != null) _ = CoExtractionPatchSnapshots.RequireId(snapshotId);
        using var guard = ProjectMutationGate.EnterTransaction(root, token);
        var snapshots = new CoExtractionPatchSnapshots(root);
        AgentPaths.CheckProjectTree(root, token);
        var warnings = new List<string>();
        var recovered = Recover(snapshots, portableRoot, warnings, token, reportAbortedApply: true, portableRulesPath);
        if (recovered != null && (snapshotId == null || snapshotId == recovered.SnapshotId)) return recovered;

        var document = ReadNativeDocument(root);
        var suffix = HistorySuffix(document, snapshotId);
        var validated = suffix.Select(reference => snapshots.ReadSnapshot(reference, document.ProjectId, token)).ToArray();
        string id = Guid.NewGuid().ToString("N");
        string work = snapshots.CreateWork(id);
        bool journalActive = false;
        try
        {
            string before = Path.Combine(work, "before");
            var backups = snapshots.BackUpIndexes(before, token);
            snapshots.VerifyCurrent(backups, token);
            string digest = snapshots.PublishRollbackArchive(before, new(1, document.ProjectId, id, backups), token);
            var journal = new PatchJournal(1, document.ProjectId, id, "rollback", suffix, digest);
            snapshots.Start(journal);
            journalActive = true;
            var result = CompleteRollback(snapshots, journal, validated, portableRoot, warnings, token, portableRulesPath);
            journalActive = false;
            return result;
        }
        finally
        {
            if (!journalActive) snapshots.RemoveWork(id, warnings);
        }
    }

    private static CoExtractionPatchResult? Recover(CoExtractionPatchSnapshots store, string portableRoot,
        List<string> warnings, CancellationToken token, bool reportAbortedApply = false, string? portableRulesPath = null)
    {
        var journal = store.ReadJournal(token);
        if (journal == null) return null;
        var current = ReadNativeDocument(store.ProjectRoot);
        if (journal.ProjectId != current.ProjectId) throw new InvalidDataException("未完成的补丁事务属于其他项目。");
        var snapshots = journal.Snapshots.Select(reference => store.ReadSnapshot(reference, current.ProjectId, token)).ToArray();
        if (journal.Operation == "rollback")
        {
            var (previous, backups) = store.ReadRollbackArchive(journal.OperationId, journal.BeforeRollbackSha256!, current.ProjectId, token);
            if (!HistorySuffix(previous, journal.Snapshots[0].Id).SequenceEqual(journal.Snapshots))
                throw new InvalidDataException("未完成的回滚与原项目补丁历史不匹配。");
            if (store.PreserveLateEdits(journal.OperationId, backups, snapshots[0].BackupFiles, token) is { } retained)
                warnings.Add("中断后编辑的项目文件已另存：" + retained);
            warnings.Add("已继续上一次中断的回滚。");
            return CompleteRollback(store, journal, snapshots, portableRoot, warnings, token, portableRulesPath);
        }

        var snapshot = snapshots[0];
        string doc = CoExtractionPatchSnapshots.Checked(store.ProjectRoot, CoExtractionPatchSnapshots.ProjectIndex, directory: false);
        bool recorded = current.CoExtraction?.Patches?.Any(patch => patch?.SnapshotId == journal.Snapshots[0].Id &&
            patch.SnapshotSha256 == journal.Snapshots[0].Sha256) == true;
        if (!recorded && SafeFiles.HashFile(doc) != snapshot.BackupFiles[0].Sha256)
            throw new InvalidDataException("项目已改变，无法核验中断补丁的还原基线。");
        (ProjectSession project, int removed) = Restore(store, journal, snapshots, portableRoot, warnings, token, portableRulesPath);
        store.Finish();
        store.RemoveWork(journal.OperationId, warnings);
        if (reportAbortedApply) warnings.Add("已撤销上一次中断的补丁。");
        return Result(project, snapshot.SnapshotId, snapshot.Provenance, snapshot.Summary, removed,
            [snapshot.SnapshotId], null, warnings);
    }

    private static CoExtractionPatchResult CompleteRollback(CoExtractionPatchSnapshots store, PatchJournal journal,
        PatchSnapshot[] snapshots, string portableRoot, List<string> warnings, CancellationToken token, string? portableRulesPath)
    {
        (ProjectSession project, int removed) = Restore(store, journal, snapshots, portableRoot, warnings, token, portableRulesPath);
        store.Finish();
        store.RemoveWork(journal.OperationId, warnings);
        var selected = snapshots[0];
        return Result(project, selected.SnapshotId, selected.Provenance, selected.Summary, removed,
            snapshots.Select(snapshot => snapshot.SnapshotId).ToArray(), store.ArchivePath(journal.OperationId), warnings);
    }

    private static (ProjectSession Project, int Removed) Restore(CoExtractionPatchSnapshots store, PatchJournal journal,
        PatchSnapshot[] snapshots, string portableRoot, List<string> warnings, CancellationToken token, string? portableRulesPath)
    {
        store.RestoreIndexes(snapshots[0], token);
        int removed = store.RemoveAdditions(journal, snapshots, warnings, token);
        var restored = ProjectRepository.OpenForOutput(store.ProjectRoot, token);
        Refresh(restored, portableRoot, null, preserveCanonical: true, warnings, token, portableRulesPath);
        return (ProjectRepository.OpenForOutput(store.ProjectRoot, token), removed);
    }

    private static void Refresh(ProjectSession project, string portableRoot, string? explicitRules, bool preserveCanonical,
        List<string> warnings, CancellationToken token, string? portableRulesPath = null)
    {
        var rules = OrganizeRules.Load(portableRoot, project.Root, explicitRules, portableRulesPath);
        warnings.AddRange(rules.Warnings);
        var report = ProjectOrganizer.Run(project, token: token, rules: rules, allowExternalMediaTools: false,
            preserveCanonicalIndexes: preserveCanonical);
        warnings.AddRange(report.Issues);
    }

    private static PatchSnapshotReference[] HistorySuffix(ProjectDocument document, string? snapshotId)
    {
        var history = document.CoExtraction?.Patches ?? [];
        if (history.Count == 0) throw new ArgumentException("项目没有可回滚的补丁快照。");
        var ids = new HashSet<string>(Names);
        foreach (var entry in history)
            if (entry == null || entry.Id != entry.SnapshotId || !ids.Add(CoExtractionPatchSnapshots.RequireId(entry.SnapshotId)) ||
                !CoExtractionPatchSnapshots.IsDigest(entry.SnapshotSha256))
                throw new InvalidDataException("项目补丁历史含有无效或重复的快照引用。");
        int index = snapshotId == null ? history.Count - 1 : history.FindIndex(patch => patch.SnapshotId == snapshotId);
        if (index < 0) throw new ArgumentException("所选快照不在当前项目的有效补丁历史中。", nameof(snapshotId));
        return history.Skip(index).Select(patch => new PatchSnapshotReference(patch.SnapshotId, patch.SnapshotSha256)).ToArray();
    }

    private static ProjectDocument ReadNativeDocument(string root)
    {
        string path = CoExtractionPatchSnapshots.Checked(root, CoExtractionPatchSnapshots.ProjectIndex, directory: false);
        if (!File.Exists(path)) throw new ArgumentException("导入结果为只读，请选择带蓝匣项目清单的目录。");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(input);
        using var json = JsonDocument.Parse(reader.ReadToEnd());
        var document = json.RootElement.Deserialize<ProjectDocument>(DataJson.Options)
            ?? throw new InvalidDataException("项目清单为空。");
        if (document.Imported) throw new ArgumentException("导入结果为只读，无法应用补丁或回滚。");
        if (document.SchemaVersion != 1 || string.IsNullOrWhiteSpace(document.ProjectId) ||
            !json.RootElement.EnumerateObject().Any(property => Names.Equals(property.Name, "projectId")))
            throw new InvalidDataException("项目清单版本或项目 ID 无效。");
        return document;
    }

    private static PatchManifest ReadManifest(string path)
    {
        using var source = File.OpenRead(path);
        if (source.Length is 0 or > ManifestLimit) throw new ArgumentException("补丁清单大小无效或超过 16 MiB。");
        using var reader = new StreamReader(source, new System.Text.UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        PatchManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<PatchManifest>(reader.ReadToEnd(), ManifestJson); }
        catch (Exception error) when (error is JsonException or System.Text.DecoderFallbackException)
        { throw new ArgumentException("补丁清单格式无效：" + error.Message, error); }
        if (manifest?.SchemaVersion != 1 || manifest.AddAssets?.Any(asset => asset == null || string.IsNullOrWhiteSpace(asset.Path)) == true ||
            manifest.AssetOverrides?.Any(asset => asset == null) == true || manifest.DialoguePatches?.Any(line => line == null) == true ||
            manifest.AddDialogue?.Any(line => line == null) == true)
            throw new ArgumentException("补丁清单必须使用 schemaVersion 1 且不得包含空操作。");
        return manifest;
    }

    private static string StageRules(string source, string work, string projectRoot)
    {
        string target = Path.Combine(work, "rules.json");
        using var input = File.OpenRead(source);
        if (input.Length > OrganizeRules.MaxFileBytes) throw new ArgumentException("补丁规则文件过大。");
        SafeFiles.WriteReplacement(target, output => input.CopyTo(output));
        try { OrganizeRules.ValidateFile(target, projectRoot); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or JsonException)
        { throw new ArgumentException("补丁规则文件无效：" + error.Message, error); }
        return target;
    }

    private static int ApplyAssetOverrides(ProjectSession project, IEnumerable<AssetOverride> overrides,
        List<string> warnings, CancellationToken token)
    {
        var assets = project.Assets.ToLookup(asset => asset.Id, Names);
        var updated = new HashSet<string>(Names);
        foreach (var change in overrides)
        {
            token.ThrowIfCancellationRequested();
            var asset = Unique(assets[change.AssetId ?? ""]);
            if (asset == null || string.IsNullOrWhiteSpace(change.AssetId))
            {
                warnings.Add("未找到唯一的资产 ID：" + change.AssetId);
                continue;
            }
            if (change is { BrowseCategory: null, BrowseGroup: null, CategoryEvidence: null }) continue;
            var before = asset.ExternalClassification;
            var candidate = new ExternalAssetClassification(change.BrowseCategory ?? before?.Category,
                change.BrowseGroup ?? before?.Group, change.CategoryEvidence ?? before?.Evidence ?? "补丁清单");
            if (asset.DynamicPortraits is { Count: > 0 } || OrganizeRules.IsProtectedCategory(asset.Category) ||
                candidate.Category != null && OrganizeRules.IsProtectedCategory(candidate.Category) ||
                asset.Error.Length > 0 || !File.Exists(asset.RawPath) ||
                !OrganizeRules.TryExternalClassification(candidate, out string? category, out string? group))
            {
                warnings.Add("资产分类覆盖不可用：" + change.AssetId);
                continue;
            }
            var normalized = new ExternalAssetClassification(category, group, candidate.Evidence);
            if (before == normalized) continue;
            asset.ExternalClassification = normalized;
            updated.Add(asset.Id);
        }
        return updated.Count;
    }

    private static (int Updated, int Added) ApplyDialogue(ProjectSession project, PatchManifest manifest,
        List<string> warnings, CancellationToken token)
    {
        var lines = project.Lines.ToLookup(line => line.Id, Names);
        var assets = project.Assets.ToLookup(asset => asset.Id, Names);
        var changed = new HashSet<string>(Names);
        var additions = new List<DialogueAddition>(manifest.AddDialogue ?? []);
        foreach (var change in manifest.DialoguePatches ?? [])
        {
            token.ThrowIfCancellationRequested();
            if (change.AddDialogue != null)
            {
                if (change.Id != null || change.Speaker != null || change.Translation != null || change.VoiceAssetId != null)
                    throw new ArgumentException("单条台词补丁只能修改既有台词或追加台词。");
                additions.Add(change.AddDialogue);
                continue;
            }
            var line = Unique(lines[change.Id ?? ""]);
            if (line == null || string.IsNullOrWhiteSpace(change.Id))
            {
                warnings.Add("未找到唯一的台词 ID：" + change.Id);
                continue;
            }
            string evidence = change.Evidence ?? "补丁清单";
            bool updated = false;
            if (change.Speaker != null)
            {
                CoExtractionProject.ApplySpeaker(line, change.Speaker, evidence);
                updated = true;
            }
            if (change.Evidence != null)
            {
                line.ExternalEditEvidence = change.Evidence;
                updated = true;
            }
            if (change.Translation != null)
            {
                CoExtractionProject.ApplyTranslation(line, change.Translation, evidence);
                updated = true;
            }
            if (change.VoiceAssetId != null)
            {
                var voice = Unique(assets[change.VoiceAssetId]);
                if (voice == null || !CoExtractionProject.BindVoice(project, line, voice, token))
                    warnings.Add($"台词 {line.Id} 的项目音轨未通过核验：{change.VoiceAssetId}");
                else
                {
                    if (change.Evidence != null) line.VoiceEvidence += " · " + change.Evidence;
                    updated = true;
                }
            }
            if (updated) changed.Add(line.Id);
        }
        if (additions.Count == 0) return (changed.Count, 0);

        var sources = project.Assets.Where(asset => asset.Kind is "audio" or "script")
            .GroupBy(asset => asset.Name.Replace('\\', '/'), Names).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), Names);
        var ids = project.Lines.Select(line => line.Id).ToHashSet(Names);
        var scriptCache = new Dictionary<string, string[]?>(Names);
        int added = 0;
        foreach (var addition in additions)
        {
            token.ThrowIfCancellationRequested();
            string evidence = addition.Evidence ?? "补丁清单";
            var input = new ExternalDialogueInput(addition.SourceScript, addition.SourceLine, addition.Speaker,
                addition.Original, addition.Translation, addition.Kind, addition.VoiceRelativePath, evidence);
            string id = addition.Id ?? "ai_patch/" + Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(id) || id.Length > 1024 || id.Any(char.IsControl) || ids.Contains(id))
            {
                warnings.Add("新增台词 ID 无效或重复：" + id);
                continue;
            }
            var row = CoExtractionProject.MakeDialogue(project, input, id, sources, warnings, token, scriptCache);
            if (row?.ExternalSource is not { } proof) continue;
            row.ExternalSource = proof with { Provenance = addition.Provenance ?? manifest.Provenance };
            ids.Add(id);
            project.Lines.Add(row);
            added++;
        }
        return (changed.Count, added);
    }

    private static T? Unique<T>(IEnumerable<T> matches) where T : class
    {
        using var values = matches.GetEnumerator();
        if (!values.MoveNext()) return null;
        T first = values.Current;
        return values.MoveNext() ? null : first;
    }

    private static CoExtractionPatchResult Result(ProjectSession project, string snapshotId, CoExtractionProvenance? provenance,
        PatchChangeCount counts, int removed, IReadOnlyList<string> rolledBack, string? preserved, IReadOnlyList<string> warnings) =>
        new(project, snapshotId, provenance, counts.AddedAssets, counts.UpdatedAssets, counts.UpdatedDialogue, counts.AddedDialogue,
            removed, rolledBack, preserved, warnings);
}
