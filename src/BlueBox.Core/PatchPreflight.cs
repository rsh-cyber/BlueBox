using System.Security.Cryptography;
using System.Text.Json;

namespace BlueBox.Core;

public sealed record PatchPreflightReport(bool CanProceed, long ManifestBytes, int MaxManifestBytes,
    string? ManifestSha256, int AddedAssets, int UpdatedAssets, int UpdatedDialogue, int AddedDialogue,
    IntakeIssue[] Issues, string[] DeferredChecks)
{
    public string Scope => "只读预检，数量为预期操作。实际文件、音轨、见证和最终变更仍以正式补丁重新核验为准。";
}

public static class PatchPreflight
{
    public static PatchPreflightReport Inspect(string projectPath, string patchPath, string? explicitRules = null,
        CancellationToken token = default) =>
        CoExtractionPatchService.InspectPatch(projectPath, patchPath, explicitRules, token);
}

internal static partial class CoExtractionPatchService
{
    private const string ReplayAdvice = "已存在同脚本、行号、类型和原文的台词。请先检查快照，确需追加相同项时使用唯一 ID。";
    private static HashSet<(string, int, string, string)> CommittedDialogue(ProjectSession project) =>
        project.Lines.Where(row => row.ExternalSource != null)
            .Select(row => (row.SourceScript, row.SourceLine, row.Original, row.Kind)).ToHashSet();

    private static ExternalDialogueInput DialogueInput(DialogueAddition addition) =>
        new(addition.SourceScript, addition.SourceLine, addition.Speaker, addition.Original, addition.Translation,
            addition.Kind, addition.VoiceRelativePath, addition.Evidence ?? "补丁清单", addition.RawOriginal);

    private static string ManifestError(JsonException error)
    {
        string field = ErrorPath(error);
        string reason = field.EndsWith(".voiceAssetId", StringComparison.Ordinal) && field.Contains(".addDialogue", StringComparison.Ordinal)
            ? "新增台词请用 voiceRelativePath，即使音轨已在项目中。"
            : field.EndsWith(".voiceRelativePath", StringComparison.Ordinal) && field.StartsWith("$.dialoguePatches", StringComparison.Ordinal)
              && !field.Contains(".addDialogue", StringComparison.Ordinal)
                ? "修改已有台词请用 voiceAssetId 指向项目音轨。"
                : "请检查 JSON 结构、字段名称、重复键和数据类型。";
        return $"补丁清单格式无效，位置 {field}。{reason}";
    }

    private static string ErrorPath(JsonException? error) =>
        error?.Path is { Length: <= 256 } field && !field.Any(char.IsControl) ? field : "$";

    internal static PatchPreflightReport InspectPatch(string projectPath, string patchPath, string? explicitRules,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string root = AgentPaths.Input(projectPath, directory: true);
        string input = AgentPaths.Input(patchPath);
        string manifestPath = Directory.Exists(input) ? AgentPaths.Input(Path.Combine(input, ManifestName), directory: false) : input;
        string source = Path.GetDirectoryName(manifestPath)!;
        AgentPaths.KeepDisjoint(root, source);
        var issues = new Dictionary<(string Code, string Field), IntakeIssue>();
        int addedAssets = 0, updatedAssets = 0, addedDialogue = 0, updatedDialogue = 0;
        long bytes = 0;
        string? digest = null;
        void Reject(string code, string field, string reason)
        {
            // A bad field repeated across many rows must cost one issue, not one full message per row.
            int bracket = field.IndexOf('[');
            string group = bracket < 0 ? field : field[..bracket] + field[(field.IndexOf(']', bracket) + 1)..];
            var key = (code, group);
            issues[key] = issues.TryGetValue(key, out var prior)
                ? prior with { Count = prior.Count + 1 } : new(code, field, reason);
        }
        PatchPreflightReport Report() => new(issues.Count == 0, bytes, ManifestLimit, digest,
            addedAssets, updatedAssets, updatedDialogue, addedDialogue, issues.Values.OrderByDescending(i => i.Count).ToArray(),
            ["asset-content", "audio-content", "script-evidence", "transaction"]);
        PatchManifest manifest;
        using (var stream = File.OpenRead(manifestPath))
        {
            bytes = stream.Length;
            if (bytes is > 0 and <= ManifestLimit)
            {
                digest = Convert.ToHexString(SHA256.HashData(stream));
                stream.Position = 0;
            }
            try { manifest = ReadManifest(stream); }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException or JsonException)
            {
                Reject(bytes is 0 or > ManifestLimit ? "patch-size" : "patch-manifest",
                    ErrorPath(ex.InnerException as JsonException), ex.Message);
                return Report();
            }
        }
        // No PrepareRegistration, recovery, staging directories or decoded media on the preview path.
        using var lease = ProjectMutationGate.Enter(root, token);
        ProjectMutationGate.VerifyNoPendingTransaction(root);
        AgentPaths.CheckProjectTree(root, token);
        _ = ReadNativeDocument(root);
        bool needsDialogue = manifest.DialoguePatches is { Length: > 0 } || manifest.AddDialogue is { Length: > 0 }
            || manifest.ScriptMaps is { Length: > 0 };
        var project = needsDialogue ? ProjectRepository.OpenForBrowse(root, token)
            : ProjectRepository.OpenPatchAssets(root, token);
        if (project.Document.Imported) throw new ArgumentException("导入结果为只读，无法应用补丁。");
        try
        {
            if (explicitRules != null)
            {
                string path = AgentPaths.Input(explicitRules, directory: false);
                if (manifest.RulesFile != null) AgentPaths.KeepDisjoint(path, Path.Combine(root, CoExtractionPatchSnapshots.RulesIndex));
                OrganizeRules.ValidateFile(path, root);
            }
            if (manifest.RulesFile != null)
                OrganizeRules.ValidateFile(AgentPaths.Input(AgentPaths.SourceMember(source, manifest.RulesFile, false), false), root);
        }
        catch (Exception error) when (ExternalIntake.IsInputWarning(error) || error is JsonException)
        { Reject("invalid-patch-rules", "rulesFile", "规则文件不存在、位置不安全或内容无效。"); }

        var staged = new Dictionary<string, (string Path, string? TextRole)>(Names);
        string? bindingRoot = project.Document.SourceRoot;
        if (Names.Equals(bindingRoot, project.Document.CoExtraction?.StagedRoot)) bindingRoot = null;
        foreach (var hint in manifest.AddAssets ?? [])
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string logical = ExternalIntake.LogicalInput(source, hint.Path);
                string relative = ExternalIntake.Relative(source, logical);
                string path = AgentPaths.Input(CoCommitIo.Current?.Resolve(source, relative) ?? logical, false);
                ExternalAssetEvidence.Validate(source, relative, hint.ByteExact, hint.SourceOffset, hint.SourceLength,
                    hint.ImageEvidence, hint.TextRole);
                if (hint.SourcePackage != null || hint.SourceKind != null || hint.SourceOffset != null || hint.SourceLength != null)
                {
                    if (string.IsNullOrWhiteSpace(bindingRoot) || string.IsNullOrWhiteSpace(hint.SourcePackage) ||
                        hint.SourceKind is not ("member" or "derived"))
                        throw new InvalidDataException();
                    var package = AgentPaths.Input(AgentPaths.SourceMember(bindingRoot, hint.SourcePackage, false), false);
                    if ((hint.SourceOffset != null || hint.SourceLength != null) &&
                        (hint.SourceOffset is not long offset || hint.SourceLength is not long length ||
                         offset < 0 || length <= 0 || offset > new FileInfo(package).Length - length))
                        throw new InvalidDataException();
                }
                using var stream = File.OpenRead(path);
                if (ExternalMediaProbe.IsExecutable(stream, relative)) throw new InvalidDataException();
                if (!staged.TryAdd(relative, (path, hint.TextRole))) Reject("duplicate-asset", "addAssets.path", "新增资产的相对路径重复。");
                else addedAssets++;
            }
            catch (Exception error) when (ExternalIntake.IsInputWarning(error))
            { Reject("invalid-asset", "addAssets.path", "新增资产不存在、类型不受理、来源或路径无效。"); }
        }

        var warnings = new List<string>();
        updatedAssets = ApplyAssetOverrides(project, manifest.AssetOverrides ?? [], warnings, token);
        foreach (var _ in warnings) Reject("invalid-override", "assetOverrides.assetId", "资产 ID 或分类覆盖不可用。");
        var assets = project.Assets.ToLookup(asset => asset.Id, Names);
        var byName = project.Assets.Where(asset => asset.Kind is "script" or "audio")
            .ToLookup(asset => asset.Name.Replace('\\', '/'), Names);
        var stagedTypes = new Dictionary<string, AssetRecord?>(Names);
        var scripts = new Dictionary<string, string[]?>(Names);
        var stagedScripts = new Dictionary<string, string[]?>(Names);
        var lines = project.Lines.ToLookup(row => row.Id, Names);
        var ids = project.Lines.Select(row => row.Id).ToHashSet(Names);
        // Compare only against committed rows. Equal options in the same new batch can be intentional.
        var committed = CommittedDialogue(project);
        var changed = new HashSet<string>(Names);
        var mapped = (project.Document.CoExtraction?.ScriptMaps ?? []).Select(map => map.WitnessScript).ToHashSet(Names);
        var newWitnesses = new HashSet<string>(Names);
        if (ScriptMapAudit.HasWitnessOverlap(project.Document.CoExtraction?.ScriptMaps, manifest.ScriptWitnesses) ||
            ScriptMapAudit.HasWitnessOverlap(manifest.ScriptMaps, project.Document.CoExtraction?.ScriptWitnesses) ||
            ScriptMapAudit.HasWitnessOverlap(manifest.ScriptMaps, manifest.ScriptWitnesses))
            Reject("mixed-witness", "scriptWitnesses", "普通剧本规则与编译映射不可共用见证文件。");
        foreach (var declaration in manifest.ScriptWitnesses ?? [])
        {
            token.ThrowIfCancellationRequested();
            string key = declaration.SourceScript.Replace('\\', '/');
            var witness = Unique(assets[key]);
            if (witness is not { Kind: "script", Error: "" } || witness.ExternalReview?.IsMetadata == true ||
                witness.ExternalMediaFormat == "script-binary" || !File.Exists(witness.RawPath))
                Reject("invalid-witness", "scriptWitnesses.sourceScript", "剧本规则必须引用唯一的已登记文本脚本 ID。");
        }
        if (manifest.ScriptMaps is { } maps)
        {
            bool Registered(string? path)
            {
                if (string.IsNullOrWhiteSpace(path)) return false;
                string id = path.Replace('\\', '/');
                return staged.TryGetValue(id, out var inputFile)
                    ? inputFile.TextRole is not ("reference-list" or "frame-description")
                    : Unique(assets[id]) is { } asset && asset.ExternalReview?.IsMetadata != true;
            }
            if (maps.Length == 0 || maps.Any(m => m == null || !Registered(m.SourceScript) ||
                !Registered(m.WitnessScript) || m.Entries is not { Length: > 0 } || m.OffsetBasis != "expanded" ||
                !CoExtractionPatchSnapshots.IsDigest(m.SourceSha256) || !CoExtractionPatchSnapshots.IsDigest(m.WitnessSha256) ||
                !CoExtractionPatchSnapshots.IsDigest(m.ParserSha256) || !newWitnesses.Add(m.WitnessScript.Replace('\\', '/'))))
                Reject("invalid-script-map", "scriptMaps", "脚本映射需要已登记或本次新增的原件、唯一见证、有效指纹与记录。");
        }

        AssetRecord? Resolve(string? relative)
        {
            if (string.IsNullOrWhiteSpace(relative)) return null;
            try
            {
                string key = ExternalIntake.Relative(root, SafeFiles.Child(root, relative));
                var known = byName[key];
                if (!staged.TryGetValue(key, out var fileInfo)) return Unique(known);
                if (!stagedTypes.TryGetValue(key, out var candidate))
                {
                    using var file = File.OpenRead(fileInfo.Path);
                    string hash = SafeFiles.HashStream(file, token);
                    file.Position = 0;
                    var media = ExternalMediaProbe.TryInspect(file, key, hash, token);
                    candidate = media?.Kind is "script" or "audio" ? new AssetRecord
                    {
                        Id = key, Name = key, Kind = media.Kind, RawPath = fileInfo.Path, Sha256 = hash,
                        DecodedSize = file.Length, StoredSize = file.Length, ExternalMediaFormat = media.Format
                    } : null;
                    if (candidate != null)
                        candidate.ExternalReview = ExternalAssetEvidence.Measure(candidate, null, null, null, fileInfo.TextRole, token);
                    stagedTypes[key] = candidate;
                }
                return candidate == null ? Unique(known) : known.Any() ? null : candidate;
            }
            catch (Exception error) when (ExternalIntake.IsInputWarning(error)) { return null; }
        }
        static bool UsableVoice(AssetRecord? asset) => asset is { Kind: "audio", Sha256.Length: 64, Error: "" }
            && File.Exists(asset.RawPath);

        void Add(DialogueAddition row, string field)
        {
            token.ThrowIfCancellationRequested();
            if (row.Id is string id && (string.IsNullOrWhiteSpace(id) || id.Length > 1024 || id.Any(char.IsControl) || !ids.Add(id)))
            { Reject("duplicate-dialogue", field + ".id", "新增台词 ID 无效或已存在。"); return; }
            var inputRow = DialogueInput(row);
            if (DialogueChecks.Check(inputRow) is { } issue)
            { Reject(issue.Code, field + "." + issue.Field, issue.Message); return; }
            var script = Resolve(row.SourceScript);
            if (script is not { Kind: "script", Error: "", Sha256.Length: 64 } ||
                script.ExternalReview?.IsMetadata == true || mapped.Contains(script.Id) || newWitnesses.Contains(script.Id))
            { Reject("invalid-source", field + ".sourceScript", "源脚本不存在、重名或不能用于普通台词。"); return; }
            if (row.Id == null && committed.Contains((script.Id, row.SourceLine, row.Original!, DialogueChecks.Kind(inputRow))))
            { Reject("possible-replay", field + ".id", ReplayAdvice); return; }
            bool added = stagedTypes.TryGetValue(script.Name, out var record) && ReferenceEquals(record, script);
            if (!CoExtractionProject.VerifySource(added ? source : root, script, row.SourceLine, row.RawOriginal ?? row.Original!,
                added ? stagedScripts : scripts, token))
            { Reject("source-mismatch", field + ".sourceLine", "脚本或原文与指定行不一致。"); return; }
            if (!string.IsNullOrEmpty(row.VoiceRelativePath) && !UsableVoice(Resolve(row.VoiceRelativePath)))
            { Reject("missing-voice", field + ".voiceRelativePath", "请给出唯一、有效的项目或本次新增音轨相对名称。"); return; }
            addedDialogue++;
        }
        for (int i = 0; i < manifest.AddDialogue?.Length; i++)
            Add(manifest.AddDialogue[i], $"addDialogue[{i}]");
        for (int i = 0; i < manifest.DialoguePatches?.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var change = manifest.DialoguePatches[i];
            string field = $"dialoguePatches[{i}]";
            if (change.AddDialogue != null)
            {
                if (change.Id != null || change.Speaker != null || change.Translation != null || change.VoiceAssetId != null)
                    Reject("mixed-actions", field, "一条操作不能同时修改和新增台词。");
                else Add(change.AddDialogue, field + ".addDialogue");
            }
            else if (string.IsNullOrWhiteSpace(change.Id) || Unique(lines[change.Id]) == null)
                Reject("missing-dialogue", field + ".id", "未找到唯一的台词 ID。");
            else if (change.VoiceAssetId != null && !UsableVoice(Unique(assets[change.VoiceAssetId])))
                Reject("missing-voice", field + ".voiceAssetId", "请引用已入库的唯一音轨 ID。");
            else if ((change.Speaker != null || change.Translation != null || change.Evidence != null || change.VoiceAssetId != null)
                && changed.Add(change.Id)) updatedDialogue++;
        }
        if (issues.Count == 0 && addedAssets + updatedAssets + addedDialogue + updatedDialogue == 0 &&
            manifest.RulesFile == null && manifest.ScriptMaps == null && manifest.ScriptWitnesses == null)
            Reject("empty-patch", "$", "补丁未包含可应用的变更。");
        return Report();
    }
}
