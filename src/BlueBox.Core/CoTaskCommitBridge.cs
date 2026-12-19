using System.Text.Json;

namespace BlueBox.Core;

internal static class CoIntakeLimits
{
    internal const int MaxAssets = 200_000;
    internal const int ManifestBytes = 16 << 20;
    internal const int DialogueBytes = 64 << 20;
    internal const string IngestSize = "ingest-size";

    internal static void CheckAssets(long count)
    {
        if (count > MaxAssets) throw new InvalidDataException("asset-limit：外部资产超过 200000 项。");
    }

    internal static void CheckDialogue(long bytes)
    {
        if (bytes > DialogueBytes) throw new InvalidDataException("dialogue-size：外部台词 JSONL 超出 64 MiB。");
    }

    internal static void CheckManifest(long bytes, bool patch)
    {
        if (bytes > ManifestBytes) throw new InvalidDataException(patch
            ? "patch-size：补丁主清单超过 16 MiB。" : IngestSize + "：入库主清单超过 16 MiB。");
    }
}

// Kept entirely on the host. No file-system paths or imported text are sent back on the wire.
internal sealed record CoCommitBatch(CoHxReceipt[] Members, CoPimgOutput[] Images, CoScriptVoiceResult? Audit)
{
    public CoCgCoverage? CgCoverage { get; init; }
    public CoPackageLedger[] PackageLedger { get; init; } = [];
    // Captured by the scheduler at the transition to finalizing. Not a manifest grant.
    internal (long Bytes, int Files)? PreviewAllowance { get; init; }
}

public sealed record CoHxCommitSummary(string Status, string ProjectId, int Assets, int Dialogue, int VoiceLinks,
    string? SnapshotId, bool Written, bool Registered)
{
    public int VerifiedMembers { get; init; }
    public int VerifiedImages { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoHxCatalogPreview? PendingCgSelection { get; init; }
    public int GeneratedPreviews { get; init; }
    public long GeneratedPreviewBytes { get; init; }
    public int VerifiedScripts { get; init; }
    public int BoundTracks { get; init; }
    public int DistinctBoundTracks { get; init; }
    public string PlaybackVerification => "not-measured";
    public string? VoiceFollowUp => !Written || Dialogue == 0 ? null :
        SnapshotId != null && AddedAssets > 0 && PackageLedger.Any(p =>
            Path.GetFileNameWithoutExtension(p.Archive).StartsWith("voice", StringComparison.OrdinalIgnoreCase))
            ? "补充语音文件后请复核原台词的关联，保留已有译文和手工配音。请按剧本引用试配并逐轨试听。"
            : VoiceLinks == 0 && PackageLedger.Any(p => Path.GetFileNameWithoutExtension(p.Archive)
                .StartsWith("voice", StringComparison.OrdinalIgnoreCase))
                ? "语音包已登记，仍无台词关联。请核对剧本来源和语音范围。" : null;
    public int AddedAssets { get; init; }
    public int AddedDialogue { get; init; }
    public int BodyLines { get; init; }
    public int Choices { get; init; }
    public int NamedLines { get; init; }
    public int Speakers { get; init; }
    public int PatchOnlyLines { get; init; }
    public int ExternalDialogueCount { get; init; }
    public int SkippedExecutableAssets { get; init; }
    public CoPackageLedger[] PackageLedger { get; init; } = [];
    public string? ExclusionReason => SkippedExecutableAssets == 0 ? null : "executable-or-shortcut";
    public long ManifestBytes { get; init; }
    public long DialogueBytes { get; init; }
    public bool Diagnosed { get; init; }
    public bool PreflightPassed { get; init; }
    public string PreflightState { get; init; } = "not-started";
    public string FailedStage { get; init; } = "none";
    public string ErrorCategory { get; init; } = "none";
    public string CleanupState { get; init; } = "not-needed";
    public string RetryClass { get; init; } = "none";
    public CoVolumeEstimate[] Volumes { get; init; } = [];
    private CoVolumeEstimate? Critical => Volumes.MaxBy(v => v.ShortfallBytes);
    public long VolumeFreeBytes => Critical?.VolumeFreeBytes ?? 0;
    public long EstimatedPeakBytes => Critical?.EstimatedPeakBytes ?? 0;
    public long ReserveFloorBytes => Critical?.ReserveFloorBytes ?? 0;
    public long ShortfallBytes => Critical?.ShortfallBytes ?? 0;
    public int WrittenAssets => Status == "completed" ? AddedAssets : 0;
    public int WrittenDialogues => Status == "completed" ? AddedDialogue : 0;

    internal CoHxCommitSummary Verifying() => this with
    {
        Status = Status == "registration-pending" ? Status : "verifying-publication",
        FailedStage = "none", ErrorCategory = "none", RetryClass = "none"
    };

    internal CoHxCommitSummary Failed(string step, string category, CoCommitIo? io = null)
    {
        bool passed = PreflightPassed || io?.Passed == true;
        return this with
        {
            Status = Written && step == "reopen-verify" ? "reopen-failed" : Status,
            PreflightPassed = passed,
            PreflightState = passed ? "passed" : step is "preflight" or "disk-check" ? "failed" : "not-started",
            FailedStage = step, ErrorCategory = category,
            CleanupState = io?.Cleanup ?? CleanupState, Volumes = io?.Volumes ?? Volumes,
            RetryClass = category switch
            {
                "disk-space-low" => "free-space-first",
                "path-locked" or "access-denied" or "registration-busy" => "unlock-or-retry",
                "verification-failed" => "not-retryable",
                "timeout" or "cancelled" when !Written => "recover-from-stage",
                _ => "retry-now"
            }
        };
    }

    internal string? Advice()
    {
        if (FailedStage == "none") return null;
        var stage = FailedStage switch
        {
            "preflight" => "入库预检", "disk-check" => "磁盘预检", "bundle-prepare" => "清单准备",
        "ingest-copy" => "资产写入", "media-probe" => "媒体探测", "organize" => "项目整理", "atomic-publish" => "原子发布",
            "dialogue-bind" => "台词与语音绑定", "intake-verify" => "入库核对", "witness-verify" => "见证核对",
        "tlg-preview" => "TLG 预览生成", "stand-recipes" => "立绘配方核对",
            "dialogue-write" or "final-dialogue-write" => "台词写入", "index-save" or "final-index-save" => "索引保存",
            "organize-text" => "文本视图生成", "organize-manifest" => "整理清单写入",
            "intake-report" => "入库报告写入", "path-relocate" => "项目路径更新",
            "reopen-verify" => "项目重开核验", "register" => "资源库登记", _ => "提交"
        };
        var reason = ErrorCategory switch
        {
            "disk-space-low" => ShortfallBytes > 0
                ? $"空间不足，{(Critical?.Role == "prepare" ? "暂存卷" : "目标卷")}还需 {Math.Ceiling(ShortfallBytes / 1048576d)} MiB（{ShortfallBytes} 字节）"
                : "磁盘已满",
            "path-locked" => "文件被占用", "access-denied" => "访问被拒绝", "io-error" => "读写出错",
            "cancelled" => "操作取消", "timeout" => "操作超时", "verification-failed" => "内容校验不通过",
            "registration-busy" => "资源库正在使用中", _ => "内部错误"
        };
        string next = RetryClass switch
        {
            "free-space-first" => "先释放空间，保留暂存成果。",
            "unlock-or-retry" => "解除占用或检查权限后再试。",
            "not-retryable" => "请核对来源与文件完整性，勿反复提交。",
            "recover-from-stage" => "保留暂存，必要时从桌面重新验真恢复。",
            _ => ""
        };
        if (Written) next += "项目已发布，切勿重复建库。";
        if (RetryClass is not ("not-retryable" or "recover-from-stage"))
            next += "在原会话重试 bluebox_co_finish" + (FailedStage == "register" ? "，仅重试登记。" : "。");
        return $"{stage}失败，{reason}。{next}";
    }
}

/// <summary>One bridge per approved card. The write receipt survives a failed library update.</summary>
internal sealed partial class CoTaskCommitBridge(string portableRoot, Action<ProjectSession>? registerProject = null)
{
    private readonly object gate = new();
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private volatile CoHxCommitSummary? receipt;
    internal CoHxCommitSummary? Published => receipt;
    // The scheduler polls without taking the writer lock. Only one immutable sample is retained.
    private volatile CoStepProgress? progress;
    internal CoStepProgress? Progress => progress;
    internal void BeginAttempt()
    {
        if (receipt == null) Report(new("preflight"));
        else ResumeProgress("reopen-verify");
    }

    private readonly object progressGate = new();
    internal Action<CoStepProgress>? ProgressReported { get; init; }
    internal void Report(CoStepProgress value)
    {
        lock (progressGate)
        {
            var now = DateTimeOffset.UtcNow;
            var old = progress;
            bool moved = old == null || old.Stage != value.Stage || old.CompletedItems != value.CompletedItems ||
                old.StageCompletedItems != value.StageCompletedItems || old.WrittenBytes != value.WrittenBytes ||
                old.ProcessedMembers != value.ProcessedMembers || old.CurrentPackageId != value.CurrentPackageId;
            var sample = value with { LastProgressAtUtc = now, LastEffectiveProgressAtUtc = moved ? now : old?.LastEffectiveProgressAtUtc };
            progress = sample;
            ProgressReported?.Invoke(sample);
        }
    }

    // Hashing, JSON serialization and reopening can take longer than a whole batch of rows.
    // Repeat the last immutable position while blocked. Never invent work or publish after disposal.
    private sealed class Heartbeat : IDisposable
    {
        private readonly CoTaskCommitBridge owner;
        private readonly Timer timer;
        private bool stopped;

        internal Heartbeat(CoTaskCommitBridge owner)
        {
            this.owner = owner;
            timer = new Timer(Tick, null, 1000, 1000);
        }

        private void Tick(object? state)
        {
            lock (owner.progressGate)
                if (!stopped && owner.progress is { } last &&
                    DateTimeOffset.UtcNow - last.LastProgressAtUtc >= TimeSpan.FromSeconds(1))
                    owner.Report(last);
        }

        public void Dispose()
        {
            lock (owner.progressGate) stopped = true;
            timer.Dispose();
        }
    }

    private void ResumeProgress(string step) => Report((progress ?? new(step)) with { Stage = step });
    private bool registrationRequested;
    private int expectedAssets, expectedLines;
    private string? committedRoot;
    private string? baseline;
    internal Action? AfterPreflight { get; init; }
    internal Action? AfterPublication { get; init; }
    internal Func<string, CoCommitIo.Volume>? Probe { get; init; }
    internal Action<string>? Fault { get; init; }
    internal long ReserveFloor { get; init; } = CoCommitIo.DefaultFloor;

    private sealed class Refused(string code) : Exception(code);
    private static CoHxCommitSummary Failure(string code) => new(code, "", 0, 0, 0, null, false, false);

    private static string Fingerprint(string root, CancellationToken token)
    {
        ProjectMutationGate.VerifyNoPendingTransaction(root);
        var hashes = new List<string>();
        foreach (string id in new[] { CoExtractionPatchSnapshots.ProjectIndex, "assets.jsonl",
            CoExtractionProject.DialogueRelative, "分类索引.json", CoExtractionPatchSnapshots.RulesIndex })
        {
            var file = AgentPaths.SourceMember(root, id, false);
            if (!File.Exists(file)) { hashes.Add("-"); continue; }
            using var stream = File.OpenRead(file);
            hashes.Add(SafeFiles.HashStream(stream, token));
        }
        return string.Join("/", hashes);
    }

    private static void CheckTarget(CoTaskBinding binding, string target)
    {
        var document = CoExtractionPatchService.ReadNativeDocument(target);
        if (document.ProjectId != binding.ProjectId || document.ProjectId.Length > 128 ||
            document.ProjectId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
            !Names.Equals(AgentPaths.Input(document.SourceRoot, true), AgentPaths.Input(binding.SourceRoot, true)))
            throw new Refused("project-binding-changed");
    }

    internal bool BindProject(CoTaskBinding binding)
    {
        lock (gate)
        {
            try
            {
                string root = AgentPaths.Input(binding.ProjectRoot, true);
                CheckTarget(binding, root);
                string current = Fingerprint(root, default);
                baseline ??= current;
                return current == baseline;
            }
            catch (Exception ex) when (ExternalIntake.IsInputFailure(ex) || ex is Refused or JsonException) { return false; }
        }
    }

    // Keep the publication session off Finish's stack during the independent on-disk verification.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private (string ProjectId, string? Snapshot) Publish(string target, Bundle files, ExternalIngest.Plan? plan,
        CancellationToken token)
    {
        if (plan != null)
        {
            var created = ExternalIngest.Run(plan, null, token, strict: true, verifyIntake: files.VerifyPublication,
                rejectedAudio: files.RejectedAudio);
            return (created.Project.Document.ProjectId, null);
        }
        var patched = CoExtractionPatchService.Patch(target, files.Manifest, portableRoot, noDecode: true,
            token: token, verifyIntake: files.VerifyPublication, rejectedAudio: files.RejectedAudio);
        return (patched.Project.Document.ProjectId, patched.SnapshotId);
    }

    internal CoHxCommitSummary Finish(CoTaskBinding binding, CoWritePolicy policy, bool register,
        CoCommitBatch batch, CancellationToken token)
    {
        lock (gate)
        {
            using var heartbeat = new Heartbeat(this);
            if (receipt != null) return ResumePublication(token);
            if (policy == CoWritePolicy.StageOnly)
                return register ? Failure("registration-not-authorized") : Failure("completed");
            if (policy is not (CoWritePolicy.CreateProject or CoWritePolicy.PatchProject))
                return Failure("invalid-write-policy");
            Bundle? bundle = null;
            using var io = new CoCommitIo(binding.StagingRoot, policy == CoWritePolicy.PatchProject
                ? binding.ProjectRoot : binding.PlannedOutputRoot, Probe, ReserveFloor, Fault, Report);
            var allowance = batch.PreviewAllowance ??
                (Math.Max(0, binding.Budget.MaxBytes - batch.Members.Sum(m => m.Bytes) - batch.Images.Sum(i => i.Bytes)),
                 Math.Max(0, binding.Budget.MaxFiles - batch.Members.Length - batch.Images.Length));
            io.EnableHostPreviews(allowance.Item1, allowance.Item2);
            int verifiedMembers = batch.Members.Count(m => m.Status == "verified");
            int verifiedImages = batch.Images.Count(m => m.Kind == "composed" && m.Proof?.FileSha256 == m.FileSha256);
            int verifiedScripts = 0;
            CoHxCommitSummary Failed(string code, Exception? error = null)
            {
                string category = error == null ? "verification-failed" : CoCommitIo.Category(error, io.Step);
                if (receipt != null) return receipt = receipt.Failed(io.Step, category, io);
                return (Failure(category == "disk-space-low" ? category : code) with
                {
                    VerifiedMembers = verifiedMembers, VerifiedImages = verifiedImages, VerifiedScripts = verifiedScripts,
                    ManifestBytes = bundle?.ManifestBytes ?? 0, DialogueBytes = bundle?.DialogueBytes ?? 0,
                    SkippedExecutableAssets = bundle?.SkippedExecutableAssets ?? 0,
                    PackageLedger = (bundle?.PackageLedger ?? batch.PackageLedger).Select(p => p.Bounded()).ToArray()
                }).Failed(io.Step, category, io);
            }
            try
            {
                token.ThrowIfCancellationRequested();
                bool patch = policy == CoWritePolicy.PatchProject;
                string target = patch ? AgentPaths.Input(binding.ProjectRoot, true)
                    : AgentPaths.Output(binding.PlannedOutputRoot, true);
                var stage = AgentPaths.Input(binding.StagingRoot, true);
                AgentPaths.KeepDisjoint(stage, target);
                AgentPaths.KeepDisjoint(stage, binding.SourceRoot);
                AgentPaths.KeepDisjoint(target, binding.SourceRoot);
                if (!patch && binding.ProjectRoot.Length != 0) AgentPaths.KeepDisjoint(target, binding.ProjectRoot);
                if (patch)
                {
                    CheckTarget(binding, target);
                    baseline ??= Fingerprint(target, token);
                }
                if (batch.Members.Length == 0) throw new Refused("no-verified-input");
                long snapshotBytes = 0;
                if (patch)
                {
                    foreach (string id in new[] { "assets.jsonl", CoExtractionProject.DialogueRelative,
                        CoExtractionPatchSnapshots.ProjectIndex, "分类索引.json", CoExtractionPatchSnapshots.RulesIndex })
                    {
                        var file = new FileInfo(AgentPaths.SourceMember(target, id, false));
                        if (file.Exists) snapshotBytes = checked(snapshotBytes + 2 * file.Length);
                    }
                }
                io.Phase("bundle-prepare");
                CoHxCommitSummary committed;
                using (var files = bundle = new Bundle(stage, binding, batch, token))
                {
                    committed = Commit(files, patch, target, snapshotBytes);
                }
                return receipt = committed with { CleanupState = io.Cleanup };
            }
            catch (Refused ex) { return Failed(ex.Message); }
            catch (DialogueDeclined) { return Failed("dialogue-declined"); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                string code = ex.Message.Split('：', 2)[0];
                return Failed(code is "ingest-size" or "dialogue-size" or "patch-size" or "asset-limit"
                    ? code : ex is OperationCanceledException ? "cancelled" : "commit-failed", ex);
            }

            CoHxCommitSummary Commit(Bundle files, bool patch, string target, long snapshotBytes)
            {
                files.Prepare(patch ? target : null, snapshotBytes);
                verifiedScripts = files.VerifiedScripts;
                io.SetTotal(files.Assets.Count);
                io.Phase("preflight");
                string manifest = files.Manifest;
                // Readers may reopen the control files. Hold off replacement until publication,
                // then release both handles before the temporary bundle is removed.
                using var manifestLease = File.OpenRead(manifest);
                using var dialogueLease = files.DialogueBytes == 0 ? null :
                    File.OpenRead(SafeFiles.Child(files.Root, "lines.jsonl"));
                ExternalIngest.Plan? plan = null;
                if (patch)
                {
                    var check = PatchPreflight.Inspect(target, manifest, token: token);
                    if (!check.CanProceed || check.AddedAssets != files.Assets.Count || check.AddedDialogue != files.Rows.Count)
                        throw new Refused("patch-preflight-failed");
                }
                else
                {
                    plan = ExternalIngest.Prepare(files.Root, target, portableRoot, manifest, null, null,
                        binding.SourceRoot, null, false, false, token);
                    if (!plan.Review.CanProceed || plan.Files.Count != files.Assets.Count ||
                        plan.Review.UnresolvedVoices != 0 || plan.Review.Accepted != files.Rows.Count)
                        throw new Refused("ingest-preflight-failed");
                }
                io.Passed = true;
                AfterPreflight?.Invoke();
                token.ThrowIfCancellationRequested();
                using var transaction = ProjectMutationGate.Enter(target, token);
                if (patch)
                {
                    CheckTarget(binding, target);
                    if (Fingerprint(target, token) != baseline) throw new Refused("concurrent-edit");
                }
                files.Verify();
                token.ThrowIfCancellationRequested();
                var (projectId, snapshot) = Publish(target, files, plan, token);

                // The publication point has passed. Even a failed reopen must never trigger a second write.
                committedRoot = target;
                registrationRequested = register;
                expectedAssets = files.ExpectedAssets;
                expectedLines = files.ExpectedLines;
                receipt = new("verifying-publication", projectId, 0, 0, 0, snapshot, true, false)
                {
                    VerifiedMembers = verifiedMembers, VerifiedImages = verifiedImages, VerifiedScripts = verifiedScripts,
                    AddedAssets = files.Assets.Count, AddedDialogue = files.Rows.Count,
                    PendingCgSelection = batch.CgCoverage?.PendingSelection,
                    GeneratedPreviews = io.PreviewFiles, GeneratedPreviewBytes = io.PreviewBytes,
                    SkippedExecutableAssets = files.SkippedExecutableAssets,
                    PackageLedger = files.PackageLedger.Select(p => p.Bounded()).ToArray(),
                    ManifestBytes = files.ManifestBytes, DialogueBytes = files.DialogueBytes, PreflightPassed = true,
                    PreflightState = "passed", Volumes = io.Volumes
                };
                io.Phase("reopen-verify");
                AfterPublication?.Invoke();
                return VerifyAndRegister(token);
            }
        }
    }

    private CoHxCommitSummary ResumePublication(CancellationToken token)
    {
        if (receipt!.Status == "completed") return receipt;
        receipt = receipt.Verifying();
        try
        {
            using var transaction = ProjectMutationGate.Enter(committedRoot!, token);
            ResumeProgress("reopen-verify");
            Fault?.Invoke("reopen-verify");
            return VerifyAndRegister(token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { return receipt = receipt.Failed("reopen-verify", CoCommitIo.Category(ex, "reopen-verify")); }
    }

    private CoHxCommitSummary VerifyAndRegister(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var published = receipt!;
        var project = published.Diagnosed ? ProjectRepository.OpenForBrowse(committedRoot!, token)
            : ProjectRepository.Open(committedRoot!, token);
        if (project.Document.ProjectId != published.ProjectId || published.SnapshotId != null &&
            project.Document.CoExtraction?.Patches.LastOrDefault()?.SnapshotId != published.SnapshotId)
            throw new InvalidDataException("project-identity");
        if (!published.Diagnosed)
        {
            if (project.Assets.Count != expectedAssets || project.Lines.Count != expectedLines) throw new InvalidDataException("project-counts");
            _ = AgentProjectDiagnostics.Diagnose(project, 3, token, portableRoot, summary: true);
            var counts = DialogueLineCounts.From(project.Lines);
            var tracks = new VoiceBindingTally();
            foreach (var row in project.Lines)
            {
                token.ThrowIfCancellationRequested();
                tracks.Add(row);
            }
            receipt = published with
            {
                FailedStage = "none", ErrorCategory = "none", RetryClass = "none",
                Status = registrationRequested ? "registration-pending" : "completed", Diagnosed = true,
                Assets = project.Assets.Count, Dialogue = project.Lines.Count,
                VoiceLinks = tracks.Lines, BoundTracks = tracks.Tracks, DistinctBoundTracks = tracks.Distinct,
                BodyLines = counts.BodyLines, Choices = counts.ChoiceLines, PatchOnlyLines = counts.PatchOnlyLines,
                ExternalDialogueCount = project.Lines.Count(l => l.SourceLayer == "external" && DialogueLineCounts.IsBody(l)),
                NamedLines = project.Lines.Count(l => !string.IsNullOrWhiteSpace(l.Speaker)),
                Speakers = project.Lines.Select(l => l.Speaker).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Count()
            };
        }
        token.ThrowIfCancellationRequested();
        if (registrationRequested && !receipt!.Registered) return Register(project);
        return receipt = receipt! with { Status = "completed", FailedStage = "none", ErrorCategory = "none", RetryClass = "none" };
    }

    private CoHxCommitSummary Register(ProjectSession project)
    {
        // A registration-only retry can itself follow a failed identity check on the previous reopen.
        receipt = receipt! with { Status = "registration-pending" };
        try
        {
            if (CoCommitIo.Current is { } io) io.Phase("register");
            else
            {
                ResumeProgress("register");
                Fault?.Invoke("register");
            }
            if (registerProject == null) throw new InvalidOperationException();
            registerProject(project);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { return receipt = receipt!.Failed("register", CoCommitIo.Category(ex, "register")); }
        return receipt = receipt! with { Registered = true, Status = "completed",
            FailedStage = "none", ErrorCategory = "none", RetryClass = "none" };
    }
}
