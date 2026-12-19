using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static class LocalEngineVerifier
{
    private const string Ingest = "ingest";
    private const string AssetsIndex = "assets.jsonl";
    private const int MaxIndexRows = 200_000;
    private const long MaxIndexBytes = 256L * 1024 * 1024;
    private const int MaxReplayBytes = 64 * 1024 * 1024;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions IndexJson = new(DataJson.Options) { AllowDuplicateProperties = false };

    private sealed record ProjectIndexes(Dictionary<string, AssetRecord> Assets, Dictionary<string, DialogueLine> Dialogue);
    private sealed record EvidenceScope(ProjectIndexes Live, ProjectIndexes After, ProjectIndexes? Before, PatchSnapshot? Snapshot,
        string? SnapshotSha256, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> PriorReceipts);
    private sealed record AssetProof(AssetRecord Asset, string RawDigest, string? PreviewDigest, bool Valid,
        bool RetainedOriginal = false, bool ModelMetadata = false);
    private sealed record DialogueKey(string Script, int Line, string Original);

    internal static LocalEngineRecord Verify(LocalEngineProposal request, string sourcePath, FileStream source, string projectRoot,
        CancellationToken token, LocalEngineRecord? expected = null)
    {
        var proposal = Normalize(request);
        ProjectMutationGate.VerifyNoPendingTransaction(projectRoot);
        var document = CoExtractionPatchService.ReadNativeDocument(projectRoot);
        string gameRoot = CheckSourceBinding(document, sourcePath, projectRoot);
        string extension = Path.GetExtension(sourcePath);
        if (!proposal.Extensions.Contains(extension, Names) || source.Length <= 0)
            throw new InvalidDataException("源封包必须非空，且扩展名与提案匹配。");
        Span<byte> prefix = stackalloc byte[64];
        var header = prefix[..source.ReadAtLeast(prefix, prefix.Length, false)];
        string headerHex = Convert.ToHexString(header);
        PeImageLayout? layout = null;
        if (LocalEngineMagic.Check(source, proposal, ref layout) is { } issue)
            throw new InvalidDataException(issue);
        if (proposal.MagicHex == null)
            proposal = proposal with { MagicHex = Convert.ToHexString(header[..Math.Min(16, header.Length)]) };
        source.Position = 0;
        string sourceSha256 = SafeFiles.HashStream(source, token);
        if (expected != null && (expected.SourceSampleSize != source.Length || expected.SourcePackageSha256 != sourceSha256 ||
            expected.BoundProjectId != document.ProjectId || expected.SourceHeaderHex != headerHex ||
            !Names.Equals(expected.BoundSourceRoot, gameRoot)))
            throw new InvalidDataException("待确认提案绑定的源封包或项目已经改变。");
        foreach (var entry in document.SourceFingerprints ?? [])
        {
            if (Names.Equals(entry.Key, sourcePath) && !Names.Equals(entry.Value, sourceSha256))
                throw BindingIssue("source-changed", "源封包 SHA-256 与项目原始记录不一致，请使用提取时的同一版本样本。");
        }

        var scope = ReadEvidenceScope(projectRoot, document, proposal.BoundSnapshotId!, token);
        // Legacy whole-project receipts did not include per-asset bindings in their signed evidence.
        bool legacyBatch = expected is { EvidenceAssetIds: null, Verification.SourceMappedAssets: null };
        var (verification, evidenceDigest, witnesses) = VerifyOutputs(projectRoot, scope, proposal.EvidenceAssetIds,
            Path.GetRelativePath(gameRoot, sourcePath).Replace('\\', '/'), sourceSha256, legacyBatch, gameRoot, expected == null || expected.Verification.Quality != null, token);
        bool reproduced = proposal.ExecutionKind != "ai-recipe";
        verification = verification with { IndependentlyReproduced = reproduced };
        // Older receipts signed the free-form alpha source but did not count color keys
        // or separate planes. Keep every original observation and its digest mandatory.
        if (expected?.Verification.Quality is { MediaEvidence: null } &&
            verification.Quality is { MediaEvidence: { FrameGroups: 0, AlphaOnly: 0, ColorOnly: 0, ColorAndAlpha: 0, SizeMismatch: 0 } } quality)
            verification = verification with { Quality = quality with { MediaEvidence = null } };
        if (expected != null && (expected.BoundSnapshotSha256 != scope.SnapshotSha256 ||
            expected.EvidenceSha256 != evidenceDigest || expected.Verification != verification))
            throw new InvalidDataException("待确认提案绑定的项目产物或补丁证据已经改变，请重新提交提案并审阅核验结果。");
        if (reproduced) Replay(sourcePath, gameRoot, proposal, witnesses, token);
        return new LocalEngineRecord(proposal)
        {
            SourcePackagePath = sourcePath,
            SourcePackageExtension = extension.ToLowerInvariant(),
            SourcePackageSha256 = sourceSha256,
            SourceSampleSize = source.Length,
            SourceHeaderHex = headerHex,
            BoundProjectPath = projectRoot,
            BoundSourceRoot = gameRoot,
            BoundProjectId = document.ProjectId,
            BoundSnapshotSha256 = scope.SnapshotSha256,
            EvidenceSha256 = evidenceDigest,
            Verification = verification
        };
    }

    internal static void ValidateStoredProposal(LocalEngineRecord record)
    {
        _ = Normalize(record);
        if (record.EvidenceAssetIds is { } selected &&
            (record.Verification.SourceMappedAssets is not int mapped || mapped < 0 || mapped > selected.Length ||
             record.Verification.ValidAssets != selected.Length || record.Verification.OutputCount != selected.Length ||
             record.Verification.ValidDialogue != 0 || record.Verification.RetainedOriginals != 0) ||
            record.EvidenceAssetIds == null && record.Verification.SourceMappedAssets is int count &&
            (count < 0 || count > record.Verification.ValidAssets))
            throw new InvalidDataException("本机引擎记录的所选证据与核验计数不一致。");
        if (record.MagicHex == null || !IsHex(record.SourceHeaderHex) || !record.Extensions.Contains(record.SourcePackageExtension, Names) ||
            record.SourceHeaderHex.Length != Math.Min(64L, record.SourceSampleSize) * 2 ||
            (record.BoundSnapshotId == Ingest ? record.BoundSnapshotSha256 != null
                : !CoExtractionPatchSnapshots.IsDigest(record.BoundSnapshotSha256)) ||
            record.Verification.IndependentlyReproduced != (record.ExecutionKind != "ai-recipe") ||
            record.Verification.ValidAssets < 0 || record.Verification.ValidDialogue < 0 || record.Verification.RetainedOriginals < 0 ||
            record.Verification.OutputCount <= 0 || record.Verification.ValidRate is < 0.9 or > 1 ||
            (long)record.Verification.ValidAssets + record.Verification.ValidDialogue is <= 0 ||
            (long)record.Verification.ValidAssets + record.Verification.ValidDialogue > record.Verification.OutputCount ||
            record.Verification.NetAddedAssets < 0 || record.Verification.NetAddedAssets > record.Verification.ValidAssets ||
            record.Verification.NetAddedDialogue < 0 || record.Verification.NetAddedDialogue > record.Verification.ValidDialogue ||
            record.BoundSnapshotId != Ingest && (long)record.Verification.NetAddedAssets + record.Verification.NetAddedDialogue <= 0)
            throw new InvalidDataException("本机引擎记录缺少有效的源封包或产物证明。");
    }

    internal static LocalEngineProposal Normalize(LocalEngineProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (!IsText(proposal.Name, 160, required: true) || !IsText(proposal.EngineId, 128, required: true) ||
            !IsText(proposal.Summary, 4096, multiline: true) ||
            !IsText(proposal.AlgorithmNotes, 32_768, required: proposal.ExecutionKind == "ai-recipe", multiline: true))
            throw new InvalidDataException("本机引擎名称、标识、摘要或算法说明无效。");
        if (proposal.Extensions is not { Length: > 0 and <= 32 } || proposal.Extensions.Any(extension => !IsExtension(extension)))
            throw new InvalidDataException("提案扩展名必须带点号且使用有效文件扩展名。");
        if (proposal.CompanionHints is not { Length: <= 32 } ||
            proposal.CompanionHints.Any(hint => !IsText(hint, 256, required: true)))
            throw new InvalidDataException("伴随文件提示无效。");
        if (proposal.EvidenceAssetIds is { } ids && (ids.Length is 0 or > 128 ||
            ids.Any(id => !IsText(id, 1024, required: true)) || ids.Distinct(Names).Count() != ids.Length))
            throw BindingIssue("invalid-evidence-selection", "evidenceAssetIds 需要 1 至 128 个不同的项目资产 ID。");
        string binding = proposal.BoundSnapshotId ?? Ingest;
        if (binding != Ingest)
        {
            try { _ = CoExtractionPatchSnapshots.RequireId(binding); }
            catch (InvalidDataException)
            {
                throw BindingIssue("snapshot-invalid", "快照 ID 的格式无效。请将对应成功补丁的 patch.data.snapshotId 填入 boundSnapshotId。");
            }
        }
        try { LocalEngineArchiveReader.Validate(proposal); }
        catch (InvalidDataException error)
        {
            throw new InvalidDataException("本机引擎复现规则无效：" + error.Message, error);
        }
        return proposal with
        {
            Name = proposal.Name.Trim(),
            EngineId = proposal.EngineId.Trim(),
            Extensions = proposal.Extensions.Select(extension => extension.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray(),
            CompanionHints = proposal.CompanionHints.ToArray(),
            MagicHex = proposal.MagicHex?.ToUpperInvariant(),
            EvidenceAssetIds = proposal.EvidenceAssetIds?.Order(StringComparer.Ordinal).ToArray(),
            BoundSnapshotId = binding
        };
    }

    private static bool IsText(string? value, int limit, bool required = false, bool multiline = false) =>
        value != null && value.Length <= limit && (!required || !string.IsNullOrWhiteSpace(value)) &&
        !value.Any(character => char.IsControl(character) && !(multiline && character is '\r' or '\n' or '\t'));

    internal static bool IsExtension(string? extension) =>
        extension is { Length: >= 2 and <= 32 } && extension[0] == '.' &&
        extension.AsSpan(1).IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_-+".AsSpan()) < 0;

    private static bool IsHex(string? value) =>
        value is { Length: >= 2 and <= 128 } && value.Length % 2 == 0 && value.All(Uri.IsHexDigit);

    private static InvalidDataException BindingIssue(string reason, string guidance)
    {
        var error = new InvalidDataException(guidance);
        error.Data["proposalReason"] = reason;
        return error;
    }

    private static string CheckSourceBinding(ProjectDocument document, string path, string projectRoot)
    {
        if (document.SourceRoot == null || !Path.IsPathFullyQualified(document.SourceRoot))
            throw BindingIssue("source-root-missing", "项目缺少明确的游戏源目录。入库时请用 ingest --source-root 指向原游戏目录。仅需报错时请使用问题反馈。");
        if (document.CoExtraction == null)
            throw BindingIssue("evidence-missing", "项目已有游戏源目录，仍缺少可核验的入库或补丁记录。请使用带 --source-root 的 ingest 项目，或绑定真实 patch 成功返回的快照。仅需报错时请使用问题反馈。");
        if (!Directory.Exists(document.SourceRoot))
            throw BindingIssue("source-root-offline", "游戏源目录暂时不可用，请恢复原目录后再核验来源。");
        string gameRoot = AgentPaths.Input(document.SourceRoot, directory: true);
        AgentPaths.KeepDisjoint(gameRoot, projectRoot);
        if (!SafeFiles.Within(path, gameRoot))
            throw BindingIssue("source-outside-root", "源封包不在所绑定项目的游戏源目录内。请核对源目录和样本版本。");
        _ = SafeFiles.CheckProjectPath(gameRoot, path);
        if (document.CoExtraction.Origin == Ingest)
        {
            string? staging = document.CoExtraction.StagedRoot;
            if (staging == null || !Path.IsPathFullyQualified(staging) || SafeFiles.Within(path, staging))
                throw BindingIssue("invalid-staging", "入库项目需要独立于提取暂存区的真实游戏源封包。请核对 ingest --source-root。");
        }
        return gameRoot;
    }

    private static EvidenceScope ReadEvidenceScope(string root, ProjectDocument document, string binding, CancellationToken token)
    {
        var history = document.CoExtraction?.Patches
            ?? throw new InvalidDataException("项目缺少有效的入库或补丁记录。");
        var historyIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var patch in history)
        {
            if (patch == null || patch.Id != patch.SnapshotId || !historyIds.Add(CoExtractionPatchSnapshots.RequireId(patch.SnapshotId)) ||
                !CoExtractionPatchSnapshots.IsDigest(patch.SnapshotSha256))
                throw new InvalidDataException("项目补丁历史包含无效或重复的快照引用。");
        }
        var live = ReadIndexes(document, relative =>
        {
            string path = CoExtractionPatchSnapshots.Checked(root, relative, directory: false);
            return File.Exists(path) ? File.OpenRead(path) : null;
        }, token);
        var snapshots = new CoExtractionPatchSnapshots(root);
        var priorReceipts = new Dictionary<string, IReadOnlyDictionary<string, string>>(Names);
        if (binding == Ingest)
        {
            if (document.CoExtraction!.Origin != Ingest)
                throw BindingIssue("snapshot-required", "省略 boundSnapshotId 时按入库记录核验。项目没有入库记录，请将对应成功补丁的 patch.data.snapshotId 填入 boundSnapshotId。");
            var ingest = history.Count == 0 ? live : ReadBackup(0);
            return new(live, ingest, null, null, null, priorReceipts);
        }
        int selected = history.FindIndex(patch => patch.SnapshotId == binding);
        if (selected < 0) throw BindingIssue("snapshot-unknown", "提案绑定的补丁快照不在当前项目历史中。请核对 boundSnapshotId 与本项目成功补丁的 patch.data.snapshotId。");
        var snapshot = ReadSnapshot(selected);
        var before = ReadBackup(selected, snapshot);
        var after = selected + 1 < history.Count ? ReadBackup(selected + 1) : live;
        for (int i = 0; i < selected; i++)
        {
            // The selected snapshot's verified pre-patch document already binds the earlier receipt hashes.
            var prior = ReadSnapshot(i, verifyBackups: false);
            priorReceipts.Add(prior.PatchId, prior.AddedFiles.ToDictionary(file => file.Path, file => file.Sha256, Names));
        }
        return new(live, after, before, snapshot, history[selected].SnapshotSha256, priorReceipts);

        PatchSnapshot ReadSnapshot(int index, bool verifyBackups = true)
        {
            var entry = history[index];
            var snapshot = snapshots.ReadSnapshot(new(entry.SnapshotId, entry.SnapshotSha256), document.ProjectId, token, verifyBackups);
            if (snapshot.CreatedUtc != entry.AppliedUtc || snapshot.Summary != new PatchChangeCount(
                entry.AddedAssets, entry.UpdatedAssets, entry.UpdatedDialogue, entry.AddedDialogue))
                throw new InvalidDataException("补丁快照与项目历史的收据不一致。");
            return snapshot;
        }

        ProjectIndexes ReadBackup(int index, PatchSnapshot? known = null)
        {
            var snapshot = known ?? ReadSnapshot(index);
            using var backup = snapshots.OpenBackupIndex(snapshot, CoExtractionPatchSnapshots.ProjectIndex, token)
                ?? throw new InvalidDataException("补丁快照缺少项目清单备份。");
            var prior = JsonSerializer.Deserialize<ProjectDocument>(backup, IndexJson)
                ?? throw new InvalidDataException("补丁快照的项目清单为空。");
            if (!Names.Equals(prior.SourceRoot, document.SourceRoot) ||
                !history.Take(index).SequenceEqual(prior.CoExtraction?.Patches ?? []))
                throw new InvalidDataException("补丁快照的来源或前序历史不符。");
            return ReadIndexes(prior, relative => snapshots.OpenBackupIndex(snapshot, relative, token), token);
        }
    }

    private static ProjectIndexes ReadIndexes(ProjectDocument document, Func<string, FileStream?> open, CancellationToken token)
    {
        using var assets = open(AssetsIndex);
        using var dialogue = open(CoExtractionProject.DialogueRelative);
        if (!string.IsNullOrEmpty(document.DialogueHash))
        {
            if (dialogue == null || !Names.Equals(document.DialogueHash, SafeFiles.HashStream(dialogue, token)))
                throw new InvalidDataException("项目台词索引的 SHA-256 不符。");
            dialogue.Position = 0;
        }
        return new(ReadRows<AssetRecord>(assets, asset => asset.Id, token), ReadRows<DialogueLine>(dialogue, line => line.Id, token));
    }

    private static Dictionary<string, T> ReadRows<T>(FileStream? input, Func<T, string> id, CancellationToken token) where T : class
    {
        var rows = new Dictionary<string, T>(Names);
        if (input == null) return rows;
        if (input.Length > MaxIndexBytes) throw new InvalidDataException("项目产物索引超出核验字节预算。");
        using var reader = new StreamReader(input, Utf8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.Length > 1024 * 1024 || rows.Count >= MaxIndexRows)
                throw new InvalidDataException("项目产物索引超出核验记录预算。");
            T? row;
            try { row = JsonSerializer.Deserialize<T>(line, IndexJson); }
            catch (JsonException error) { throw new InvalidDataException("项目产物索引无法读取。", error); }
            if (row == null || string.IsNullOrWhiteSpace(id(row)) || !rows.TryAdd(id(row), row))
                throw new InvalidDataException("项目产物索引存在无效或重复的记录标识。");
        }
        return rows;
    }

    private static (LocalEngineVerification Verification, string Evidence, IReadOnlyList<AssetProof> Witnesses) VerifyOutputs(
        string root, EvidenceScope scope, string[]? selectedIds, string sourceRelativePath, string sourceHash,
        bool legacyBatch, string gameRoot, bool includeQuality, CancellationToken token)
    {
        var after = scope.After;
        var before = scope.Before;
        var candidates = before == null
            ? after.Assets.Values.Where(asset => asset.ExternalMediaFormat != null).ToArray()
            : after.Assets.Values.Where(asset => !before.Assets.ContainsKey(asset.Id)).ToArray();
        var addedDialogue = before == null
            ? after.Dialogue.Values.Where(line => line.ExternalSource != null).ToArray()
            : after.Dialogue.Values.Where(line => !before.Dialogue.ContainsKey(line.Id)).ToArray();
        if (before != null && (scope.Snapshot!.Summary.AddedAssets != candidates.Length ||
            scope.Snapshot.Summary.AddedDialogue != addedDialogue.Length || before.Assets.Keys.Any(id => !after.Assets.ContainsKey(id)) ||
            before.Dialogue.Keys.Any(id => !after.Dialogue.ContainsKey(id))))
            throw new InvalidDataException("补丁快照收据与实际增量索引不一致。");
        if (before != null && candidates.Length == 0 && addedDialogue.Length == 0)
            throw new InvalidDataException("补丁快照没有新增有效资产或台词，净增量为零。");

        var receipts = scope.Snapshot?.AddedFiles.ToDictionary(file => file.Path, file => file.Sha256, Names);
        var proofs = new Dictionary<string, AssetProof>(Names);
        var knownDigests = (before?.Assets.Values ?? Enumerable.Empty<AssetRecord>()).Select(asset => asset.Sha256).ToHashSet(Names);
        var knownLines = (before?.Dialogue.Values ?? Enumerable.Empty<DialogueLine>())
            .Select(line => LineKey(line, before!.Assets)).ToHashSet();
        var scriptCache = new Dictionary<string, string[]?>(Names);
        var rawPaths = new HashSet<string>(Names);
        using var evidence = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int mapped = 0, retained = 0;
        var checkedAssets = new List<AssetRecord>();
        if (selectedIds != null)
        {
            var selectable = candidates.ToDictionary(asset => asset.Id, Names);
            candidates = selectedIds.Select(id => selectable.TryGetValue(id, out var asset) && asset.Id == id
                ? asset : throw BindingIssue("invalid-evidence-selection", "所选资产不属于绑定的入库记录或补丁新增项，请核对 evidenceAssetIds。")).ToArray();
            addedDialogue = [];
            AddEvidence(new { evidenceAssetIds = selectedIds });
        }
        int netAssets = 0, netDialogue = 0;
        var (assets, dialogue, considered) = VerifyBatch(candidates, addedDialogue, countNet: before != null);
        var replayWitnesses = proofs.Values.Where(proof => proof.Valid).ToArray();
        if (before != null)
        {
            if (netAssets == 0 && netDialogue == 0)
                throw new InvalidDataException("补丁快照没有新增有效资产或台词，净增量为零。");
            RequireValidRate(assets + dialogue, considered, "补丁快照");
        }
        if (before != null && selectedIds == null)
        {
            var priorAssets = after.Assets.Values.Where(asset => before.Assets.TryGetValue(asset.Id, out var prior) &&
                (asset.ExternalMediaFormat != null || prior.ExternalMediaFormat != null));
            var priorDialogue = after.Dialogue.Values.Where(line => before.Dialogue.TryGetValue(line.Id, out var prior) &&
                (line.ExternalSource != null || prior.ExternalSource != null));
            var previous = VerifyBatch(priorAssets, priorDialogue, countNet: false);
            assets += previous.Assets;
            dialogue += previous.Dialogue;
            considered += previous.Considered;
        }

        RequireValidRate(assets + dialogue, considered, "项目");
        var verification = new LocalEngineVerification(true, assets, dialogue, considered,
            (assets + dialogue) / (double)considered, netAssets, netDialogue, false)
            {
                SourceMappedAssets = legacyBatch ? null : mapped, RetainedOriginals = legacyBatch ? 0 : retained,
                Quality = includeQuality ? ExternalReviewCounts.Measure(checkedAssets) : null
            };
        return (verification, Convert.ToHexString(evidence.GetHashAndReset()), replayWitnesses);

        (int Assets, int Dialogue, int Considered) VerifyBatch(IEnumerable<AssetRecord> batchAssets,
            IEnumerable<DialogueLine> batchDialogue, bool countNet)
        {
            int validAssets = 0, validDialogue = 0, outputCount = 0;
            foreach (var asset in batchAssets.OrderBy(asset => asset.Id, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var proof = VerifyIndexedAsset(asset);
                if (!legacyBatch)
                {
                    if (selectedIds != null && !proof.Valid) throw BindingIssue("invalid-evidence-selection", "所选资产中含未通过内容核验的条目。");
                    if (asset.SourceBinding != scope.Live.Assets[asset.Id].SourceBinding ||
                        before != null && before.Assets.TryGetValue(asset.Id, out var prior) && prior.SourceBinding != asset.SourceBinding)
                        throw BindingIssue("evidence-source-changed", "所选资产的逐包来源记录已经改变。");
                    if (asset.SourceBinding is { } binding)
                    {
                        bool matches = Names.Equals(binding.Source, sourceRelativePath) && Names.Equals(binding.SourceSha256, sourceHash);
                        if (selectedIds != null && !matches)
                            throw BindingIssue("evidence-source-mismatch", "所选资产的逐包记录指向其他源封包或其他版本。");
                        if (matches && proof.Valid) mapped++;
                    }
                    AddEvidence(asset.SourceBinding);
                }
                if (includeQuality)
                {
                    if (asset.ExternalReview is { } priorReview)
                    {
                        var measured = ExternalAssetEvidence.Measure(asset, gameRoot, priorReview.ByteExact,
                            priorReview.Image, priorReview.TextRole, token);
                        if (priorReview != measured)
                            throw BindingIssue("evidence-source-changed", "资产的独立参照、区段或图像证据已变化，请重新核对。");
                        AddEvidence(priorReview);
                    }
                    if (proof.Valid) checkedAssets.Add(asset);
                }
                if (proof.RetainedOriginal) retained++;
                else outputCount++;
                if (!proof.Valid) continue;
                validAssets++;
                if (countNet && knownDigests.Add(proof.RawDigest)) netAssets++;
            }

            foreach (var line in batchDialogue.OrderBy(line => line.Id, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (line.ExternalSource is not { } claim || string.IsNullOrWhiteSpace(claim.AssetId) ||
                    !Names.Equals(line.SourceScript, claim.AssetId) || line.SourceLine <= 0 || string.IsNullOrWhiteSpace(line.Original) ||
                    !after.Assets.TryGetValue(claim.AssetId, out var script) || script.Kind != "script" || script.ExternalReview?.IsMetadata == true ||
                    !Names.Equals(script.Sha256, claim.Sha256) ||
                    !scope.Live.Dialogue.TryGetValue(line.Id, out var activeLine) || !SameDialogue(line, activeLine) ||
                    before != null && before.Dialogue.TryGetValue(line.Id, out var priorLine) && !SameDialogue(line, priorLine))
                    throw new InvalidDataException("台词产物的源脚本或有效索引未通过核验：" + line.Id);
                var proof = VerifyIndexedAsset(script);
                if (!proof.Valid || !ScriptWitnessAudit.ValidReading(line) || !CoExtractionProject.VerifySource(root, script, line.SourceLine, ScriptWitnessAudit.Raw(line), scriptCache, token))
                    throw new InvalidDataException("台词产物与已核验脚本行不一致：" + line.Id);
                validDialogue++;
                outputCount++;
                if (countNet && knownLines.Add(LineKey(line, after.Assets))) netDialogue++;
                AddEvidence(new { line.Id, line.SourceLine, line.Original, Digest = proof.RawDigest });
            }
            return (validAssets, validDialogue, outputCount);
        }

        AssetProof VerifyIndexedAsset(AssetRecord asset)
        {
            if (proofs.TryGetValue(asset.Id, out var existing)) return existing;
            if (!scope.Live.Assets.TryGetValue(asset.Id, out var live) || !SameAsset(asset, live))
                throw new InvalidDataException("项目产物索引相对绑定快照已经改变：" + asset.Id);
            if (before != null && before.Assets.TryGetValue(asset.Id, out var prior) && !SameAsset(asset, prior))
                throw new InvalidDataException("项目产物索引篡改了前序快照中的资产：" + asset.Id);
            string? patchId = ExternalIntake.PatchIdOf(asset.ExternalParentAssetId ?? asset.Id);
            var applicableReceipts = before != null && !before.Assets.ContainsKey(asset.Id) ? receipts :
                patchId == null ? null : scope.PriorReceipts.GetValueOrDefault(patchId);
            if (!rawPaths.Add(asset.RawPath))
                throw new InvalidDataException("多个产物记录重复指向同一个落盘文件：" + asset.RawPath);
            var proof = VerifyAsset(root, asset, applicableReceipts, token);
            if (proof.ModelMetadata)
            {
                string parentId = asset.ExternalParentAssetId!;
                if (!after.Assets.TryGetValue(parentId, out var parent) || parent.Id != parentId ||
                    !scope.Live.Assets.TryGetValue(parentId, out var liveParent) || liveParent.Id != parentId ||
                    parent.Id == asset.Id || parent.Name != asset.ParentResource ||
                    parent is not { Kind: "other", ExternalMediaFormat: "psb" or "lz4", ExternalParentAssetId: null })
                    throw new InvalidDataException("PSB 模型元数据缺少有效的父级产物：" + asset.Id);
                _ = VerifyIndexedAsset(parent);
                using var source = OpenAsset(root, parent.RawPath, parent.Sha256, parent.DecodedSize, null, token);
                bool reproduced = PsbResources.ReadStandalone(source, source.Name, token, (_, _, _) => { })
                    .Any(slice => slice.Decoder == PsbResources.ModelMetadataTag && slice.Decoded is { } data &&
                        Names.Equals(Convert.ToHexString(SHA256.HashData(data)), proof.RawDigest));
                if (!reproduced)
                    throw new InvalidDataException("PSB 模型元数据与父级产物的独立解析结果不一致：" + asset.Id);
            }
            proofs.Add(asset.Id, proof);
            AddEvidence(new { asset.Id, asset.Name, asset.OriginalName, asset.ArchiveMember, asset.RawPath, asset.PreviewPath,
                proof.RawDigest, proof.PreviewDigest, proof.Valid });
            return proof;
        }

        void AddEvidence<T>(T item)
        {
            evidence.AppendData(JsonSerializer.SerializeToUtf8Bytes(item, DataJson.LineOptions));
            evidence.AppendData("\n"u8);
        }
    }

    private static void RequireValidRate(int valid, int considered, string scope)
    {
        if (valid == 0 || valid * 10L < considered * 9L)
            throw new InvalidDataException($"{scope}产物有效率低于门槛，核验通过 {valid}/{considered}。仅计入可独立核验的产物。");
    }

    private static bool SameDialogue(DialogueLine line, DialogueLine other) =>
        line.ExternalSource is { } claim && other.ExternalSource is { } otherClaim &&
        Names.Equals(line.SourceScript, other.SourceScript) && Names.Equals(claim.AssetId, otherClaim.AssetId) &&
        Names.Equals(claim.Sha256, otherClaim.Sha256) && line.SourceLine == other.SourceLine && line.Original == other.Original;

    private static DialogueKey LineKey(DialogueLine line, Dictionary<string, AssetRecord> assets)
    {
        AssetRecord? source = line.SourceScript == null ? null : assets.GetValueOrDefault(line.SourceScript);
        string script = CoExtractionPatchSnapshots.IsDigest(source?.Sha256)
            ? source!.Sha256.ToUpperInvariant() : line.SourceScript ?? "";
        return new(script, line.SourceLine, line.Original);
    }

    private static bool SameAsset(AssetRecord asset, AssetRecord live) =>
        asset.Name == live.Name && asset.OriginalName == live.OriginalName && asset.ArchiveMember == live.ArchiveMember &&
        Names.Equals(asset.RawPath, live.RawPath) && Names.Equals(asset.PreviewPath, live.PreviewPath) &&
        asset.DecodedSize == live.DecodedSize && asset.PreviewByteLength == live.PreviewByteLength &&
        Names.Equals(asset.Sha256, live.Sha256) && Names.Equals(asset.PreviewSha256, live.PreviewSha256) &&
        asset.Kind == live.Kind && asset.Error == live.Error && asset.ExternalMediaFormat == live.ExternalMediaFormat &&
        asset.ExternalParentAssetId == live.ExternalParentAssetId && asset.ParentResource == live.ParentResource &&
        asset.ExternalReview == live.ExternalReview &&
        ExternalIntake.IsRetainedOriginal(asset) == ExternalIntake.IsRetainedOriginal(live);

    private static AssetProof VerifyAsset(string root, AssetRecord asset, IReadOnlyDictionary<string, string>? receipts,
        CancellationToken token)
    {
        try
        {
            bool retained = ExternalIntake.IsRetainedOriginal(asset);
            if (string.IsNullOrWhiteSpace(asset.Name) || asset.Error != "" && !retained)
                throw new InvalidDataException("索引包含损坏资源或缺少条目名称。");
            using var raw = OpenAsset(root, asset.RawPath, asset.Sha256, asset.DecodedSize, receipts, token);
            if (ExternalMediaProbe.IsExecutable(raw, asset.Name) || ExternalMediaProbe.IsExecutablePath(asset.RawPath) ||
                ExternalMediaProbe.IsExecutablePath(asset.OriginalName) || ExternalMediaProbe.IsExecutablePath(asset.ArchiveMember))
                throw new InvalidDataException("可执行文件不能作为提案产物。");
            if (retained)
            {
                if (!Names.Equals(asset.RawPath, SafeFiles.Child(root, "资源/" + asset.Id)) ||
                    ExternalMediaProbe.TryInspect(raw, asset.Name, asset.Sha256, token) != null ||
                    !ExternalMediaProbe.CanRetainUnknown(raw, asset.Name) || !ExternalMediaProbe.CanRetainUnknown(raw, asset.RawPath))
                    throw new InvalidDataException("待解码原件不符合外部原始留档条件。");
                return new(asset, asset.Sha256.ToUpperInvariant(), null, Valid: false, RetainedOriginal: true);
            }
            var media = ExternalMediaProbe.Inspect(raw, asset.Name, asset.Sha256, token);
            bool modelMetadata = media.Format == "script-text" && IsModelMetadata(asset, raw);
            if (asset.ExternalMediaFormat is { } indexedFormat && indexedFormat != media.Format && !modelMetadata)
                throw new InvalidDataException("真实产物与索引的媒体格式不符。");
            if (asset.Kind != media.Kind && !modelMetadata &&
                (asset.ExternalMediaFormat != null || asset.Kind is "audio" or "image" or "script" or "video"))
                throw new InvalidDataException("真实产物与索引的媒体类型不符。");
            string? previewDigest = null;
            bool verifiedConversion = true;
            if (asset.PreviewPath is { Length: > 0 } previewPath && !Names.Equals(previewPath, asset.RawPath))
            {
                using var preview = OpenAsset(root, previewPath, asset.PreviewSha256, asset.PreviewByteLength, receipts, token);
                if (media.RequiresDecode && media.Kind is "audio" or "image")
                {
                    bool? result = AgentDecoder.VerifyStandaloneMedia(raw, media.Format, token, asset.PreviewSha256);
                    if (result == false)
                        throw new InvalidDataException("转换产物与原始载荷的独立解码结果不一致。");
                    verifiedConversion = result == true;
                    media = ExternalMediaProbe.Inspect(preview, Path.GetFileName(previewPath), asset.PreviewSha256, token);
                    if (media.RequiresDecode || media.Kind != asset.Kind)
                        throw new InvalidDataException("转换产物的媒体格式与所声明的资源不符。");
                }
                else if (!Names.Equals(asset.Sha256, asset.PreviewSha256))
                    throw new InvalidDataException("直接预览副本与原始载荷的 SHA-256 不一致。");
                previewDigest = asset.PreviewSha256;
            }
            else if (asset.ExternalMediaFormat != null && !string.IsNullOrEmpty(asset.PreviewPath) &&
                (!Names.Equals(asset.Sha256, asset.PreviewSha256) || asset.DecodedSize != asset.PreviewByteLength))
                throw new InvalidDataException("直接预览索引与原始载荷的 SHA-256 或长度不一致。");
            else if (media.RequiresDecode && media.Kind is "audio" or "image" &&
                AgentDecoder.VerifyStandaloneMedia(raw, media.Format, token) == false)
                throw new InvalidDataException("原始载荷未通过独立解码。");
            bool valid = verifiedConversion && IsMediaEvidence(media);
            return new(asset, asset.Sha256.ToUpperInvariant(), previewDigest, valid, ModelMetadata: modelMetadata);
        }
        catch (Exception error) when (ExternalIntake.IsInputFailure(error) || error is InvalidOperationException or JsonException)
        {
            throw new InvalidDataException("项目产物未通过核验 " + asset.Id + "：" + error.Message, error);
        }
    }

    private static FileStream OpenAsset(string root, string assetPath, string hash, long length,
        IReadOnlyDictionary<string, string>? receipts, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(assetPath) || !Path.IsPathFullyQualified(assetPath) ||
            !CoExtractionPatchSnapshots.IsDigest(hash))
            throw new InvalidDataException("索引中的产物路径或 SHA-256 无效。");
        string relative = Path.GetRelativePath(root, assetPath).Replace('\\', '/');
        string path = CoExtractionPatchSnapshots.Checked(root, relative, directory: false);
        if (receipts != null && (!receipts.TryGetValue(relative, out string? receipt) || !Names.Equals(hash, receipt)))
            throw new InvalidDataException("补丁产物的 SHA-256 与快照收据不符。");
        var file = File.OpenRead(path);
        try
        {
            if (file.Length == 0 || file.Length != length ||
                !Names.Equals(SafeFiles.HashStream(file, token), hash))
                throw new InvalidDataException("产物为空、长度不符或 SHA-256 校验失败。");
            file.Position = 0;
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private static bool IsModelMetadata(AssetRecord asset, Stream input)
    {
        // ExternalIntake indexes generated PSB metadata as JSON. The generic probe identifies readable JSON as script text.
        const string FileName = PsbResources.ModelMetadataFileName;
        if (asset is not { ExternalMediaFormat: "json", Kind: "other", State: PsbResources.ModelMetadataTag,
            ExternalParentAssetId: { Length: > 0 } parentId, ParentResource: { Length: > 0 } parent, PreviewPath: "" } ||
            asset.Id != $"derived|{parentId}|{FileName}" || asset.Name != $"{parent}.layers/{FileName}")
            return false;
        input.Position = 0;
        return JsonSerializer.Deserialize<PsbModelMetadata>(input, IndexJson) is
            { Version: >= 2 and <= 4, Textures: not null, Parts: not null, Motions: not null, Expressions: not null };
    }

    private static bool IsMediaEvidence(ExternalMediaProbe.Media media) =>
        media.HasVerifiedContent && !media.RequiresDecode && (media.Kind is "audio" or "script" or "video" ||
            media.Kind == "image" && media.Width > 0 && media.Height > 0);

    private static void Replay(string source, string root, LocalEngineProposal proposal, IReadOnlyList<AssetProof> witnesses,
        CancellationToken token)
    {
        var members = new Dictionary<string, HashSet<string>>(Names);
        string fileName = Path.GetFileName(source) + "/";
        string relative = Path.GetRelativePath(root, source).Replace('\\', '/') + "/";
        foreach (var witness in witnesses)
        {
            AddName(witness.Asset.OriginalName, witness.RawDigest);
            AddName(witness.Asset.ArchiveMember, witness.RawDigest);
            AddName(witness.Asset.Name, witness.RawDigest);
        }
        try
        {
            bool matched = false;
            foreach (var slice in LocalEngineArchiveReader.ReadSample(source, root, proposal, token))
            {
                token.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(slice.Issue)) throw new InvalidDataException(slice.Issue);
                string name = (slice.OriginalName ?? slice.Name).Replace('\\', '/');
                if (!members.TryGetValue(name, out var hashes)) continue;
                byte[] bytes = ReplayBytes(slice, token);
                string digest = Convert.ToHexString(SHA256.HashData(bytes));
                if (!hashes.Contains(digest))
                    throw new InvalidDataException("条目解码字节与对应的核验产物不同：" + name);
                if (ProbePayload(slice.Name, bytes, digest, token)) matched = true;
            }
            if (!matched) throw new InvalidDataException("未抽样复现与项目产物同名、字节一致且可安全试读的载荷。");
        }
        catch (Exception error) when (ExternalIntake.IsInputFailure(error) || error is InvalidOperationException)
        {
            throw new InvalidDataException("本机引擎独立复现失败：" + error.Message, error);
        }

        void AddName(string? name, string digest)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            string member = name.Replace('\\', '/');
            if (member.StartsWith(relative, StringComparison.OrdinalIgnoreCase)) member = member[relative.Length..];
            else if (member.StartsWith(fileName, StringComparison.OrdinalIgnoreCase)) member = member[fileName.Length..];
            if (!members.TryGetValue(member, out var hashes)) members.Add(member, hashes = new(Names));
            hashes.Add(digest);
        }
    }

    internal static bool IsVerifiedPayload(ResourceSlice slice, CancellationToken token)
    {
        try
        {
            byte[] bytes = ReplayBytes(slice, token);
            return ProbePayload(slice.Name, bytes, Convert.ToHexString(SHA256.HashData(bytes)), token);
        }
        catch (Exception error) when (ExternalIntake.IsInputFailure(error) || error is InvalidOperationException)
        {
            return false;
        }
    }

    private static bool ProbePayload(string name, byte[] bytes, string digest, CancellationToken token) =>
        ProbePayloadKind(name, bytes, digest, token, requireSupported: true) != null;

    internal static string? VerifiedPayloadKind(string name, byte[] bytes, CancellationToken token) =>
        ProbePayloadKind(name, bytes, Convert.ToHexString(SHA256.HashData(bytes)), token, requireSupported: false);

    private static string? ProbePayloadKind(string name, byte[] bytes, string digest, CancellationToken token, bool requireSupported)
    {
        using var input = new MemoryStream(bytes, writable: false);
        if (ExternalMediaProbe.IsExecutable(input, name)) return null;
        var media = requireSupported ? ExternalMediaProbe.Inspect(input, name, digest, token) :
            ExternalMediaProbe.TryInspect(input, name, digest, token);
        if (media == null) return null;
        bool verified = media.RequiresDecode
            ? AgentDecoder.VerifyStandaloneMedia(input, media.Format, token) == true
            : IsMediaEvidence(media);
        if (!verified) return null;
        return media.Format == "script-text" ? "text" : media.Format;
    }

    internal static byte[] ReplayBytes(ResourceSlice slice, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long length = slice.Decoded?.Length ?? slice.Length;
        if (!string.IsNullOrEmpty(slice.Issue) || length is <= 0 or > MaxReplayBytes || slice.Regions != null)
            throw new InvalidDataException("条目不是预算内的有效单包载荷。");
        if (slice.Decoded is { } decoded) return decoded;
        using var input = File.OpenRead(AgentPaths.Input(slice.Source, directory: false));
        if (slice.Offset < 0 || slice.Offset > input.Length || length > input.Length - slice.Offset)
            throw new InvalidDataException("条目边界超出源封包。");
        input.Position = slice.Offset;
        byte[] result = new byte[(int)length];
        for (int position = 0; position < result.Length;)
        {
            token.ThrowIfCancellationRequested();
            var chunk = result.AsSpan(position, Math.Min(64 * 1024, result.Length - position));
            input.ReadExactly(chunk);
            if (slice.XorKey != 0)
                for (int i = 0; i < chunk.Length; i++) chunk[i] ^= slice.XorKey;
            position += chunk.Length;
        }
        return result;
    }
}
