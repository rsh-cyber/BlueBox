using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

internal sealed record CoExtractionPatchResult(ProjectSession Project, string SnapshotId, CoExtractionProvenance? Provenance,
    int AddedAssets, int UpdatedAssets, int UpdatedDialogue, int AddedDialogue, int RemovedFiles,
    IReadOnlyList<string> RolledBackSnapshots, string? PreservedMetadata, IReadOnlyList<string> Warnings)
{
    internal PatchImpact? Impact { get; init; }
    internal IReadOnlyList<IntakeIssue> Issues { get; init; } = [];
}

internal sealed record PatchImpact(int AddedAssets, int UpdatedAssets, int AddedDialogue, int UpdatedDialogue,
    int VoiceLinksBefore, int VoiceLinksAfter, int UpdatedVoiceBindings, bool RulesChanged, bool ScriptEvidenceChanged)
{
    public int AddedVoiceLinks => Math.Max(0, VoiceLinksAfter - VoiceLinksBefore);
}

internal static partial class CoExtractionPatchService
{
    private const string ManifestName = "patch-manifest.json";
    private const int ManifestLimit = CoIntakeLimits.ManifestBytes;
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
        string? Translation, string? Kind, string? VoiceRelativePath, string? Evidence, CoExtractionProvenance? Provenance = null, string? RawOriginal = null);
    private sealed record PatchManifest(int SchemaVersion, CoExtractionProvenance? Provenance, ExternalAssetInput[]? AddAssets,
        AssetOverride[]? AssetOverrides, DialoguePatch[]? DialoguePatches, DialogueAddition[]? AddDialogue, string? RulesFile, ScriptWitness[]? ScriptWitnesses = null,
        ScriptMap[]? ScriptMaps = null);

    internal static CoExtractionPatchResult Patch(string projectPath, string patchPath, string portableRoot, string? explicitRules = null,
        bool noDecode = false, CancellationToken token = default, Action<ProjectSession, CoExtractionProject.VoiceProofCache>? verifyIntake = null,
        IReadOnlySet<string>? rejectedAudio = null)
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
        return Patch(root, source, manifest, ruleSource, portableRoot, explicitRules, noDecode, token, null, verifyIntake, rejectedAudio);
    }

    internal static CoExtractionPatchResult Patch(string projectPath, IReadOnlyList<AgentVoiceAlignment.Binding> bindings,
        CoExtractionProvenance provenance, string portableRoot, string? explicitRules, CancellationToken token)
    {
        string root = AgentPaths.Input(projectPath, directory: true);
        _ = ReadNativeDocument(root);
        var edits = bindings.Select(binding => new DialoguePatch(binding.Line.Id, null, null, binding.Asset.Id, binding.Evidence)).ToArray();
        var manifest = new PatchManifest(1, provenance, null, null, edits, null, null);
        return Patch(root, root, manifest, null, portableRoot, explicitRules, noDecode: true, token,
            bindings.ToDictionary(binding => binding.Line.Id, Names));
    }

    private static CoExtractionPatchResult Patch(string root, string source, PatchManifest manifest, string? ruleSource,
        string portableRoot, string? explicitRules, bool noDecode, CancellationToken token,
        IReadOnlyDictionary<string, AgentVoiceAlignment.Binding>? alignment, Action<ProjectSession, CoExtractionProject.VoiceProofCache>? verifyIntake = null,
        IReadOnlySet<string>? rejectedAudio = null)
    {
        manifest = manifest with { Provenance = manifest.Provenance?.AsExternal() };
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
        if (alignment != null) AgentVoiceAlignment.VerifyScriptWitnesses(root, alignment.Values, token);
        var io = CoCommitIo.Current;
        io?.Phase("ingest-copy");
        string id = Guid.NewGuid().ToString("N");
        string work = snapshots.CreateWork(id);
        io?.Track(work);
        bool journalActive = false;
        try
        {
            string snapshotStage = Path.Combine(work, "snapshot");
            var backups = snapshots.BackUpIndexes(snapshotStage, token);
            var project = ProjectRepository.OpenForPatch(root, token, out bool unchangedIndex);
            string? dialogueBaseline = backups.Single(b => b.Path == CoExtractionProject.DialogueRelative).Sha256;
            unchangedIndex &= dialogueBaseline != null && project.Document.DialogueHash == dialogueBaseline &&
                project.Document.DialogueCount == project.Lines.Count;
            if (project.Document.Imported) throw new ArgumentException("导入结果为只读，无法应用补丁。");

            string? stagedRules = ruleSource == null ? null : StageRules(ruleSource, work, root);
            string intake = snapshots.IntakePath(id);
            var staging = new ProjectSession { Root = intake };
            string? bindingRoot = project.Document.SourceRoot;
            if (Names.Equals(bindingRoot, project.Document.CoExtraction?.StagedRoot)) bindingRoot = null;
            var aliases = io == null ? null : new ProjectAssetAliases(io);
            ExternalIntake.AddAssets(staging, source, manifest.AddAssets ?? [], id, !noDecode, warnings, token,
                bindingRoot, manifest.Provenance?.Tool, rejectedAudio, aliases);
            var assetCount = ApplyAssetOverrides(project, manifest.AssetOverrides ?? [], warnings, token);
            project.Assets.AddRange(staging.Assets);
            int voicesBefore = project.Lines.Count(line => line.VoicePaths.Count > 0);
            var problems = new Dictionary<string, IntakeIssue>();
            var verifiedVoices = new CoExtractionProject.VoiceProofCache();
            var dialogueCounts = ApplyDialogue(project, manifest, warnings, token, alignment, problems, verifiedVoices);
            if (verifyIntake != null)
            {
                verifyIntake(project, verifiedVoices);
                // Attest this patch only. It cannot upgrade the origin of an existing project.
                manifest = manifest with { Provenance = CoExtractionProvenance.VerifiedByHost() };
            }
            var issues = problems.Values.OrderByDescending(i => i.Count).ToArray();
            int mapped = ScriptMapAudit.Append(project, manifest.ScriptMaps, token, staging.Assets);
            if ((manifest.ScriptWitnesses != null || manifest.ScriptMaps != null) &&
                (ScriptMapAudit.HasWitnessOverlap(project.Document.CoExtraction?.ScriptMaps, manifest.ScriptWitnesses) ||
                 ScriptMapAudit.HasWitnessOverlap(project.Document.CoExtraction?.ScriptMaps, project.Document.CoExtraction?.ScriptWitnesses)))
                throw new InvalidDataException("普通剧本规则与编译映射不可共用见证文件。");
            var counts = new PatchChangeCount(staging.Assets.Count, assetCount, dialogueCounts.Updated, dialogueCounts.Added + mapped);
            if (counts is { AddedAssets: 0, UpdatedAssets: 0, UpdatedDialogue: 0, AddedDialogue: 0 } && stagedRules == null && manifest.ScriptWitnesses == null && manifest.ScriptMaps == null)
            {
                if (warnings.Count == 0) warnings.Add("补丁未包含可应用的变更。");
                return Result(ProjectRepository.OpenForOutput(root, token), "", manifest.Provenance, counts, 0, [], null, warnings) with { Issues = issues };
            }

            var addedFiles = snapshots.ReadStagedAdditions(id, token);
            var snapshot = new PatchSnapshot(1, project.Document.ProjectId, id, id, DateTimeOffset.UtcNow, manifest.Provenance,
                counts, backups, addedFiles);
            snapshots.VerifyCurrent(backups, token);
            io?.Phase("atomic-publish");
            var reference = snapshots.PublishSnapshot(snapshotStage, snapshot, token);
            snapshots.Start(new(1, snapshot.ProjectId, id, "apply", [reference]));
            journalActive = true;

            snapshots.PublishAdditions(snapshot, token);
            foreach (var asset in staging.Assets) ExternalIntake.Relocate(asset, intake, root);
            foreach (var line in project.Lines)
                for (int i = 0; i < line.VoicePaths.Count; i++)
                    if (SafeFiles.Within(line.VoicePaths[i], intake))
                    {
                        unchangedIndex = false;
                        line.VoicePaths[i] = CoExtractionPatchSnapshots.Checked(root, ExternalIntake.Relative(intake, line.VoicePaths[i]), directory: false);
                    }
            if (stagedRules != null) File.Move(stagedRules, CoExtractionPatchSnapshots.Checked(root, CoExtractionPatchSnapshots.RulesIndex, directory: false), overwrite: true);
            (project.Document.CoExtraction ??= new() { Origin = "patch" }).Patches.Add(new(id, id, snapshot.CreatedUtc, manifest.Provenance,
                counts.AddedAssets, counts.UpdatedAssets, counts.UpdatedDialogue, counts.AddedDialogue, reference.Sha256));
            project.Document.AssetCount = project.Assets.Count;
            project.Document.DialogueCount = project.Lines.Count;
            project.Document.VoiceLinks = project.Lines.Count(line => line.VoicePaths.Count > 0);
            project.Document.VoiceCandidateCount = project.Lines.Count(line => line.VoiceCandidatePath.Length > 0);
            project.Document.IndexedVoiceLinks = project.Lines.Count(line => line.IndexedVoiceEntries.Count > 0);
            if (manifest.ScriptWitnesses != null)
                project.Document.CoExtraction.ScriptWitnesses = ScriptMapAudit.Merge(project.Document.CoExtraction.ScriptWitnesses, manifest.ScriptWitnesses);
            ScriptWitnessAudit.Refresh(project, warnings, token);
            CoExtractionProject.RefreshExternalCoverage(project, dialogueChanged: counts.AddedDialogue > 0 || counts.UpdatedDialogue > 0);
            DynamicPortraitModels.Discover(project, token);
            if (verifyIntake != null)
            {
                io?.Phase("stand-recipes", 2);
                int count = KirikiriStandRecipes.Refresh(project, token);
                io?.Advance();
                project.Document.CoExtraction!.ImageReadiness = HostTlgPreviews.Measure(project, token, count);
                io?.Advance();
            }
            bool reuseDialogue = unchangedIndex && counts is { UpdatedDialogue: 0, AddedDialogue: 0 } &&
                project.Document.VoiceLinks == voicesBefore;
            CoExtractionProject.Save(project, token, unchangedDialogueHash: reuseDialogue ? dialogueBaseline : null, io: io);
            Refresh(project, portableRoot, explicitRules, preserveCanonical: false, warnings, token,
                aliases: aliases);
            snapshots.Finish();
            journalActive = false;
            return Result(project, id, manifest.Provenance, counts, 0, [], null, warnings) with
            {
                Issues = issues,
                Impact = new(counts.AddedAssets, counts.UpdatedAssets, counts.AddedDialogue, counts.UpdatedDialogue,
                    voicesBefore, project.Document.VoiceLinks, dialogueCounts.Rebound, stagedRules != null,
                    manifest.ScriptWitnesses != null || manifest.ScriptMaps != null)
            };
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
        // A rollback restores the selected snapshot's indexes, not independent pages rendered later.
        // Refuse before publishing a journal, revoking bindings or replacing any live file.
        using (var original = snapshots.OpenBackupIndex(validated[0], CoExtractionPatchSnapshots.ProjectIndex, token)
            ?? throw new InvalidDataException("回滚快照缺少项目清单。"))
        {
            var before = JsonSerializer.Deserialize<ProjectDocument>(original, DataJson.Options)
                ?? throw new InvalidDataException("回滚快照的项目清单为空。");
            var coverage = document.CoExtraction?.HostEvidence?.CgCoverage;
            if (before.CoExtraction?.HostEvidence?.CgCoverage?.ResumeCatalogSha256 != coverage?.ResumeCatalogSha256)
                throw new InvalidDataException("此补丁之后已独立续合 CG，回滚会丢失新增图片索引。已保留项目，请选择续合之后的快照。");
            if (coverage != null) _ = ProjectCgResumeService.Stored(root, coverage);
        }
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
            var result = CompleteRollback(snapshots, journal, validated, document, portableRoot, warnings, token, portableRulesPath);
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
            if (store.PreserveLateEdits(journal, backups, snapshots[0].BackupFiles, token) is { } retained)
                warnings.Add("中断后编辑的项目文件已另存：" + retained);
            warnings.Add("已继续上一次中断的回滚。");
            return CompleteRollback(store, journal, snapshots, previous, portableRoot, warnings, token, portableRulesPath);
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
        PatchSnapshot[] snapshots, ProjectDocument beforeRollback, string portableRoot, List<string> warnings,
        CancellationToken token, string? portableRulesPath)
    {
        // Use the checked backup for retained bindings while the journal still blocks confirmation.
        ProjectDocument retained;
        using (var backup = store.OpenBackupIndex(snapshots[0], CoExtractionPatchSnapshots.ProjectIndex, token)
            ?? throw new InvalidDataException("回滚快照缺少保留的项目清单。"))
            retained = JsonSerializer.Deserialize<ProjectDocument>(backup, DataJson.Options)
                ?? throw new InvalidDataException("回滚快照中的项目清单为空。");
        new LocalEngineStore(portableRoot).RevokeSnapshots(store, retained, journal.Snapshots, token);
        // A verified historical attribution applies to the same native project across asset-only patches.
        var verifiedOrigin = retained.ExtractionSource == null && retained.ProjectId == beforeRollback.ProjectId &&
            string.Equals(retained.SourceRoot, beforeRollback.SourceRoot, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(beforeRollback.ExtractionSource?.EvidenceNote)
                ? beforeRollback.ExtractionSource : null;
        (ProjectSession project, int removed) = Restore(store, journal, snapshots, portableRoot, warnings,
            token, portableRulesPath, verifiedOrigin);
        store.Finish();
        store.RemoveWork(journal.OperationId, warnings);
        var selected = snapshots[0];
        return Result(project, selected.SnapshotId, selected.Provenance, selected.Summary, removed,
            snapshots.Select(snapshot => snapshot.SnapshotId).ToArray(), store.ArchivePath(journal.OperationId), warnings);
    }

    private static (ProjectSession Project, int Removed) Restore(CoExtractionPatchSnapshots store, PatchJournal journal,
        PatchSnapshot[] snapshots, string portableRoot, List<string> warnings, CancellationToken token,
        string? portableRulesPath, ExtractionSource? verifiedOrigin = null)
    {
        store.RestoreIndexes(snapshots[0], token);
        int removed = store.RemoveAdditions(journal, snapshots, warnings, token);
        RefreshRestoredIndexes(store, journal, snapshots, portableRoot, warnings, token, portableRulesPath, verifiedOrigin);
        return (ProjectRepository.OpenForOutput(store.ProjectRoot, token), removed);
    }

    // The organizer mutates the in-memory view. Release it before reopening the canonical snapshot.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void RefreshRestoredIndexes(CoExtractionPatchSnapshots store, PatchJournal journal,
        PatchSnapshot[] snapshots, string portableRoot, List<string> warnings, CancellationToken token,
        string? portableRulesPath, ExtractionSource? verifiedOrigin)
    {
        var restored = ProjectRepository.OpenForOutput(store.ProjectRoot, token);
        byte[]? refreshedIndex = null;
        bool dialogueReverted = snapshots.Any(snapshot => snapshot.Summary.AddedDialogue > 0 || snapshot.Summary.UpdatedDialogue > 0);
        if (journal.Operation == "rollback" && CoExtractionProject.RefreshExternalCoverage(restored, dialogueReverted))
        {
            // The restored asset and dialogue indexes keep their exact snapshot bytes.
            ProjectTextService.RefreshStages(restored);
            refreshedIndex = JsonSerializer.SerializeToUtf8Bytes(restored.Document, DataJson.Options);
        }
        if (restored.Document.ExtractionSource == null && verifiedOrigin != null)
        {
            restored.Document.ExtractionSource = verifiedOrigin;
            refreshedIndex = JsonSerializer.SerializeToUtf8Bytes(restored.Document, DataJson.Options);
        }
        Refresh(restored, portableRoot, null, preserveCanonical: true, warnings, token, portableRulesPath);
        if (refreshedIndex != null) store.PublishRestoredProject(journal, refreshedIndex, token);
    }

    private static void Refresh(ProjectSession project, string portableRoot, string? explicitRules, bool preserveCanonical,
        List<string> warnings, CancellationToken token, string? portableRulesPath = null,
        ProjectAssetAliases? aliases = null)
    {
        var rules = OrganizeRules.Load(portableRoot, project.Root, explicitRules, portableRulesPath);
        warnings.AddRange(rules.Warnings);
        var report = ProjectOrganizer.RunCore(project, progress: null, token: token, rules: rules, allowExternalMediaTools: false,
            preserveCanonicalIndexes: preserveCanonical, aliases: aliases);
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

    internal static ProjectDocument ReadNativeDocument(string root)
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
        return ReadManifest(source);
    }

    private static PatchManifest ReadManifest(Stream source)
    {
        if (source.Length is 0 or > ManifestLimit) throw new ArgumentException($"patch-size：补丁清单大小无效或超过 16 MiB。实际 {source.Length} 字节，最多 {ManifestLimit} 字节。");
        using var reader = new StreamReader(source, new System.Text.UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        PatchManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<PatchManifest>(reader.ReadToEnd(), ManifestJson); }
        catch (JsonException error)
        { throw new ArgumentException(ManifestError(error), error); }
        catch (System.Text.DecoderFallbackException error)
        { throw new ArgumentException("补丁清单编码无效，请使用 UTF-8。", error); }
        if (manifest?.SchemaVersion != 1 || manifest.AddAssets?.Any(asset => asset == null || string.IsNullOrWhiteSpace(asset.Path)) == true ||
            manifest.AssetOverrides?.Any(asset => asset == null) == true || manifest.DialoguePatches?.Any(line => line == null) == true ||
            manifest.AddDialogue?.Any(line => line == null) == true)
            throw new ArgumentException("补丁清单必须使用 schemaVersion 1 且不得包含空操作。");
        ScriptWitnessAudit.Validate(manifest.ScriptWitnesses);
        CoIntakeLimits.CheckAssets(manifest.AddAssets?.Length ?? 0);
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

    private static (int Updated, int Added, int Rebound) ApplyDialogue(ProjectSession project, PatchManifest manifest,
        List<string> warnings, CancellationToken token, IReadOnlyDictionary<string, AgentVoiceAlignment.Binding>? alignment,
        Dictionary<string, IntakeIssue> problems, CoExtractionProject.VoiceProofCache verifiedVoices)
    {
        if (manifest.DialoguePatches is not { Length: > 0 } && manifest.AddDialogue is not { Length: > 0 })
            return (0, 0, 0);
        var lines = project.Lines.ToLookup(line => line.Id, Names);
        var assets = project.Assets.ToLookup(asset => asset.Id, Names);
        var changed = new HashSet<string>(Names);
        var rebound = new HashSet<string>(Names);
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
                if (alignment != null) throw new InvalidDataException("语音对齐的目标台词已改变：" + change.Id);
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
                if (alignment != null && !MatchesVoiceAlignment(alignment[change.Id], line, voice, assets))
                    throw new InvalidDataException("语音对齐的台词、脚本或音轨索引已改变：" + change.Id);
                if (voice == null || !CoExtractionProject.BindVoice(project, line, voice, token, verifiedVoices))
                {
                    if (alignment != null) throw new InvalidDataException("语音对齐的音轨未通过提交前核验：" + change.VoiceAssetId);
                    warnings.Add($"台词 {line.Id} 的项目音轨未通过核验：{change.VoiceAssetId}");
                }
                else
                {
                    if (change.Evidence != null) line.VoiceEvidence += " · " + change.Evidence;
                    rebound.Add(line.Id);
                    updated = true;
                }
            }
            if (updated) changed.Add(line.Id);
        }
        if (additions.Count == 0) return (changed.Count, 0, rebound.Count);

        var sources = project.Assets.Where(asset => asset.Kind is "audio" or "script")
            .GroupBy(asset => asset.Name.Replace('\\', '/'), Names).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), Names);
        var ids = project.Lines.Select(line => line.Id).ToHashSet(Names);
        var scriptCache = new Dictionary<string, string[]?>(Names);
        var committed = CommittedDialogue(project);
        int added = 0, index = -1;
        void RecordProblem(string code, string field, string message)
        {
            problems[code] = problems.TryGetValue(code, out var prior) ? prior with { Count = prior.Count + 1 }
                : new(code, $"addDialogue[{index}].{field}", message, Record: index + 1);
        }
        foreach (var addition in additions)
        {
            token.ThrowIfCancellationRequested();
            index++;
            var input = DialogueInput(addition);
            string id = addition.Id ?? "ai_patch/" + Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(id) || id.Length > 1024 || id.Any(char.IsControl) || ids.Contains(id))
            {
                RecordProblem("duplicate-dialogue", "id", "新增台词 ID 无效或重复。");
                warnings.Add("新增台词 ID 无效或重复：" + id);
                continue;
            }
            var row = CoExtractionProject.MakeDialogue(project, input, id, sources, warnings, token, scriptCache, verifiedVoices);
            if (row?.ExternalSource is not { } proof)
            {
                var problem = DialogueChecks.Check(input);
                RecordProblem(problem?.Code ?? "invalid-source", problem?.Field ?? "sourceScript", problem?.Message ?? "来源或原文未通过核验。");
                continue;
            }
            if (addition.Id == null && committed.Contains((row.SourceScript, row.SourceLine, row.Original, row.Kind)))
            {
                RecordProblem("possible-replay", "id", ReplayAdvice);
                warnings.Add($"新增台词第 {index + 1} 条。{ReplayAdvice}");
                continue;
            }
            row.ExternalSource = proof with { Provenance = addition.Provenance?.AsExternal() ?? manifest.Provenance };
            ids.Add(id);
            project.Lines.Add(row);
            added++;
        }
        return (changed.Count, added, rebound.Count);
    }

    private static bool MatchesVoiceAlignment(AgentVoiceAlignment.Binding binding, DialogueLine line, AssetRecord? voice,
        ILookup<string, AssetRecord> assets) =>
        line.SourceLine == binding.Line.SourceLine && Names.Equals(line.SourceScript, binding.Line.SourceScript) &&
        line.Original == binding.Line.Original && line.Kind == binding.Line.Kind && line.PatchOnly == binding.Line.PatchOnly &&
        line.ExternalSource == binding.Line.ExternalSource &&
        line.VoicePaths.SequenceEqual(binding.Line.VoicePaths, Names) && voice != null && MatchesAsset(voice, binding.Asset) &&
        Names.Equals(voice.PreviewPath, binding.Asset.PreviewPath) && Names.Equals(voice.PreviewSha256, binding.Asset.PreviewSha256) &&
        voice.PreviewByteLength == binding.Asset.PreviewByteLength &&
        (binding.Script == null || Unique(assets[binding.Script.Id]) is { } script && MatchesAsset(script, binding.Script));

    private static bool MatchesAsset(AssetRecord current, AssetRecord expected) =>
        current.Kind == expected.Kind && current.Error == expected.Error && current.DecodedSize == expected.DecodedSize &&
        Names.Equals(current.RawPath, expected.RawPath) && Names.Equals(current.Sha256, expected.Sha256);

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
