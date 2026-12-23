using System.Security.Cryptography;
using System.Text.Json;
using System.Collections.ObjectModel;

namespace BlueBox.Core;

public enum CoTaskState { PendingDecision, Active, Finalizing, Completed, Rejected, Stopped, Expired, Invalidated }
public enum CoStepState { Queued, Running, Verifying, Completed, Failed, Skipped, Cancelled }
public enum CoWritePolicy { StageOnly, CreateProject, PatchProject }

public sealed record CoTaskBudget(TimeSpan Duration, int MaxAttempts, long MaxBytes, int MaxFiles, int MaxConcurrency);

// Host-only data. Never serialize a binding into a broker response or accept one from an agent.
public sealed record CoTaskBinding(string TargetKind, string ProjectId, string ProjectRoot, string PlannedOutputRoot,
    string SourceRoot, int EntranceIndex, string BuildId, string BlindRoundId, string StagingRoot,
    Dictionary<string, string> Packages, string[] Tools, CoTaskBudget Budget)
{
    public Dictionary<string, string> Components { get; init; } = new();
    internal CoTracePlan? TracePlan { get; init; }
    internal CoTraceLimits? TraceLimits { get; init; }
    internal int MaxTraceAttempts { get; init; } = CoTraceContract.DefaultMaxTraceAttempts;
    internal CoEmuPlan? EmuPlan { get; init; }
    internal CoEmuLimits? EmuLimits { get; init; }
    internal int MaxEmuAttempts { get; init; } = CoEmuContract.DefaultMaxEmuAttempts;
    internal CoHxPlan? HxPlan { get; init; }
    internal CoHxCandidate[] HxPlanCandidates { get; init; } = [];
    internal string[] HxSkippedPackages { get; init; } = [];
    internal string[] HxWarnings { get; init; } = [];
    internal CoTaskCommitBridge? CommitBridge { get; init; }
    internal string? CheckpointRoot { get; init; }
}

public sealed record CoTaskCounters(int UserDecisionCount, int TaskCardDisplayCount, int ExtraConsentPromptCount,
    int ToolCallCount, int ExecutorStartCount, int WriteCount, int RegisterCount);
public sealed record CoStepProgress(string Stage, string? CurrentPackageId = null, int PackageIndex = 0,
    int PackageCount = 0, int ProcessedMembers = 0, int? QueuePosition = null)
{
    public int CompletedItems { get; init; }
    public int TotalItems { get; init; }
    // Keep the cumulative counters monotonic across host phases. These count the current phase only.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? StageCompletedItems { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? StageTotalItems { get; init; }
    public int NewlyProduced { get; init; }
    public int ReusedItems { get; init; }
    public long WrittenBytes { get; init; }
    public int UniqueImages { get; init; }
    public int CrossCatalogReused { get; init; }
    public int RemainingPlans { get; init; }
    public long EstimatedRemainingBytes { get; init; }
    public DateTimeOffset? LastProgressAtUtc { get; init; }
    // LastProgressAtUtc includes liveness updates for older clients. This clock advances only with work.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastEffectiveProgressAtUtc { get; init; }
}
public sealed record CoStepSnapshot(string CallId, string PackageId, string ToolId, CoStepState State, string? Reason)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoStepProgress? Progress { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoHxEvidence? HxEvidence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoHxExtractSummary? HxExtract { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoHxComposeSummary? HxCompose { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoHxScriptVoiceSummary? HxScriptVoice { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoHxPipelineSummary? HxPipeline { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoTraceReport? TraceReport { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoEmuReport? EmuReport { get; init; }
}
public sealed record CoTaskSnapshot(string TaskId, CoTaskState State, CoStepSnapshot[] Steps,
    int AttemptsLeft, long BytesLeft, int FilesLeft, int SecondsLeft,
    string[] Packages, string[] Tools, string[] Components, CoTaskCounters Counters,
    CoWritePolicy Policy, bool RegisterOnSuccess, string? Reason)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? HxPackages { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoHxCommitSummary? HxCommit { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoHxCatalogPreview? PendingCgSelection { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CgGuidance => PendingCgSelection == null ? null :
        Policy != CoWritePolicy.CreateProject ? "CG 来源未定。请先核对目录再明确选源。暂存或补丁不会自动创建可续合队列。" :
        HxCommit?.Written == true ? "项目已保存，CG 待选来源。打开项目，点击「选择 CG 来源」核对后继续。" :
        "CG 来源未定。请先列出候选和覆盖供用户选择。若暂缓，先建库保存待办，切勿宣称已完成成图。";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoPackageLedger[]? PackageLedger { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoStepProgress? FinalizingProgress { get; init; }
    public int? HostSecondsLeft { get; init; }
    public string PublicationState { get; init; } = "unpublished";
    // Keep the chosen mode in completed receipts. It does not confer any further write rights.
    internal static bool MatchesReadOnlyScope(string[] tools, string[] components) =>
        tools.Length is >= 1 and <= 2 && tools.Length == components.Length &&
        tools.Distinct(StringComparer.Ordinal).Count() == tools.Length &&
        tools.All(tool => tool switch
        {
            CoTraceContract.Action => components.Contains(CoTraceContract.Component),
            CoEmuContract.Action => components.Contains(CoEmuContract.Component),
            _ => false
        });

    private bool HasReadOnlyGrant => State is CoTaskState.Active or CoTaskState.Finalizing or CoTaskState.Completed &&
        Packages.Length == 0 && Policy == CoWritePolicy.StageOnly && !RegisterOnSuccess && MatchesReadOnlyScope(Tools, Components);
    private bool HasNativeGrant => State is CoTaskState.Active or CoTaskState.Finalizing or CoTaskState.Completed &&
        Components is [CoHxPlan.Component] && Packages.Length > 0 &&
        (Tools.Contains(CoHxPlan.Action) || Tools.Contains(CoHxPlan.Extract));
    public int AllowedPackageCount => HasNativeGrant ? Packages.Length : 0;
    public bool CanCommit => HasNativeGrant && State != CoTaskState.Completed && Tools.Contains(CoHxPlan.Extract) &&
        Policy is CoWritePolicy.CreateProject or CoWritePolicy.PatchProject && HxCommit?.Written != true;
    public string EffectiveMode => State switch
    {
        CoTaskState.PendingDecision => "pending",
        CoTaskState.Rejected or CoTaskState.Stopped or CoTaskState.Invalidated => "denied",
        CoTaskState.Expired => "expired",
        _ when HasReadOnlyGrant => "trace-only",
        _ when !HasNativeGrant => "simulation-only",
        _ when Policy == CoWritePolicy.StageOnly => "stage-only",
        _ => "commit-ready"
    };
    public string[] MissingRequirements => EffectiveMode switch
    {
        "pending" => ["等待桌面批准。正式入库需勾选真实组件、适用封包，确认隔离权限并选择写入策略。"],
        "denied" => ["任务未获授权、已停止或已失效。"],
        "expired" => ["本次授权已到期。"],
        _ when State == CoTaskState.Completed => [],
        "trace-only" => ["仅允许已授权的只读沙箱分析（动态探测或局部 CPU 验证），未授权项目写入或自动建库。"],
        "simulation-only" => ["仅允许诊断演练，未授权真实组件和项目写入。"],
        "stage-only" => ["仅允许暂存，未授权新建项目或追加补丁。"],
        _ when HxCommit?.Written == true => ["项目已发布，不得重复写入。"],
        _ => []
    };
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasCondensedHistory { get; init; }
}

public interface ICoTraceExecutor
{
    Task<CoTaskOutput> ExecuteTraceAsync(string callId, CoTracePlan plan, CoTraceLimits limits, CancellationToken token);
}

public interface ICoEmuExecutor
{
    Task<CoTaskOutput> ExecuteEmuAsync(string callId, CoEmuPlan plan, CoEmuLimits limits, CoEmuRequestSpec request, CancellationToken token);
}

public interface ICoTaskExecutor
{
    Task<CoTaskOutput> ExecuteAsync(CoTaskCommand command, CancellationToken token);
}

public sealed record CoTaskOutput(bool Success, long Bytes = 1, int Files = 1, string ArtifactIdentity = "probe",
    string SourceMember = "", string? FailureCode = null)
{
    internal CoHxEvidence? HxEvidence { get; init; }
    public CoHxExtractSummary? HxExtract { get; init; }
    public CoHxComposeSummary? HxCompose { get; init; }
    public CoHxScriptVoiceSummary? HxScriptVoice { get; init; }
    public CoHxPipelineSummary? HxPipeline { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoTraceReport? TraceReport { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CoEmuReport? EmuReport { get; init; }
}

/// <summary>One instance per desktop card. The broker authenticates its bound client before calling HandleAsync.</summary>
public sealed class CoTaskPolicy : IDisposable
{
    private sealed class Simulation : ICoTaskExecutor
    {
        public Task<CoTaskOutput> ExecuteAsync(CoTaskCommand command, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new CoTaskOutput(true, command.Limit ?? 1, 1, command.ToolId!));
        }
    }

    public static ICoTaskExecutor SimulatedExecutor { get; } = new Simulation();

    private sealed record Input(string Path, string Sha256, long Length, DateTime LastWrite)
    {
        internal CoPackageProof? Proof { get; init; }
        internal bool IsPackage { get; init; }
        public static Input Capture(string path, CancellationToken token, bool package = false)
        {
            token.ThrowIfCancellationRequested();
            path = AgentPaths.Input(path, false);
            using var file = File.OpenRead(path);
            var capture = CoPackageProof.HashAndCapture(file, token);
            return new(path, capture.Hash, capture.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle))
                { IsPackage = package, Proof = package ? capture.Proof : null };
        }
    }

    private sealed class Step(CoTaskCommand command, string digest)
    {
        public readonly CoTaskCommand Command = command;
        public readonly string Digest = digest;
        public readonly CancellationTokenSource Cancellation = new();
        public CoStepState State = CoStepState.Queued;
        public string? Reason;
        public bool Pending => State is CoStepState.Queued or CoStepState.Running or CoStepState.Verifying;
        public CoHxEvidence? Evidence;
        public CoHxExtractSummary? Extraction;
        public CoHxComposeSummary? Composition;
        public CoHxScriptVoiceSummary? Audit;
        public CoHxPipelineSummary? Pipeline;
        public CoTraceReport? TraceReport;
        public CoEmuReport? EmuReport;
        public bool IsTrace => Command.ToolId == CoTraceContract.Action;
        public bool IsEmu => Command.ToolId == CoEmuContract.Action;
        public bool IsWriter => CoHxPlan.IsWriter(Command.ToolId);
        public bool Extracting;
        private volatile CoStepProgress? progress;
        public void Report(CoStepProgress current) => progress = current;
        public CoStepSnapshot Snapshot(int? position = null) => new(Command.CallId!, Command.PackageId ?? "", Command.ToolId!, State, Reason)
        {
            TraceReport = this.TraceReport,
            EmuReport = this.EmuReport,
            HxEvidence = Evidence, HxExtract = Extraction, HxCompose = Composition, HxScriptVoice = Audit, HxPipeline = Pipeline,
            Progress = State switch
            {
                CoStepState.Queued => new("queued", Command.PackageId, QueuePosition: position),
                CoStepState.Running => progress ?? new(Command.Scope == "catalog" ? "catalog" : Command.ToolId!, Command.PackageId),
                CoStepState.Verifying => new("verifying", Command.PackageId),
                _ => null
            }
        };
    }

    private readonly object gate = new();
    private CoTaskBinding binding;
    private readonly CoStageRecovery.Writer checkpoints = new();
    internal CoTaskHistory? History => checkpoints.History;

    internal void TrackDesktop(string stateRoot)
    {
        lock (gate)
        {
            if (History != null || state != CoTaskState.PendingDecision) return;
            checkpoints.History = new(stateRoot, binding.StagingRoot, binding.SourceRoot,
                binding.ProjectRoot, binding.PlannedOutputRoot);
            checkpoints.History.Created();
        }
    }
    private readonly ICoTaskExecutor executor;
    private readonly TimeProvider clock;
    private readonly Func<bool>? stillValid;
    private readonly Func<bool>? monitorValid;
    private readonly SemaphoreSlim slots;
    // One writer per task manifest. A cancelled writer still owns this slot while its partial receipt settles.
    private readonly SemaphoreSlim extractSlot = new(1, 1);
    private readonly SemaphoreSlim traceSlot = new(1, 1);
    private readonly SemaphoreSlim emuSlot = new(1, 1);
    private int traceAttempts;
    private int emuAttempts;
    private readonly IReadOnlyDictionary<string, CoPackageProof>? traceProofs;
    private readonly IReadOnlyDictionary<string, CoPackageProof>? emuProofs;
    private readonly Dictionary<string, Input> packages;
    private readonly Dictionary<string, Input> components;
    private readonly Dictionary<string, Step> steps = new(StringComparer.Ordinal);
    private readonly HashSet<(string Package, string Member, string Target, string Artifact)> artifacts = [];
    private readonly CancellationTokenSource lifetime = new();
    private CoTaskState state = CoTaskState.PendingDecision;
    private string[] allowedPackages, allowedTools, allowedComponents;
    private Input[] inputs = [];
    private CoWritePolicy policy;
    private bool register;
    private CoHxCommitSummary? commit;
    private CoPackageLedger[]? terminalLedger;
    private string? reason;
    private DateTimeOffset deadline;
    private long grantedAt;
    public const int MinGrantMinutes = 1;
    public const int DefaultGrantMinutes = 60;
    public const int MaxGrantMinutes = 300;
    private static readonly TimeSpan HostWindow = TimeSpan.FromMinutes(30);
    private long? hostStartedAt;
    private DateTimeOffset hostDeadline;
    private ITimer? watchdog;
    private int checking;
    private int decisions, attempts, starts, writes, registrations, skipped;
    private long remainingBytes;
    private int remainingFiles;

    public string TaskId { get; } = Guid.NewGuid().ToString("N");
    public string? BindingDigest { get; private set; }
    internal int PackageStrongReads => packages.Values.Sum(p => p.Proof?.StrongReads ?? 1);
    internal int? TraceStrongReads(string relativePath) => traceProofs?.GetValueOrDefault(relativePath)?.StrongReads;
    internal int? EmuStrongReads(string relativePath) => emuProofs?.GetValueOrDefault(relativePath)?.StrongReads;
    internal long PackageBytes(string id) => packages[id].Length;
    private bool hostWriting;
    private int runningExecutors;
    internal bool HasActiveWriter { get { lock (gate) return hostWriting || runningExecutors != 0; } }
    // A detached, host-only view of the actual grant. No pending choices or writable bridge.
    private static CoTracePlan? CloneTrace(CoTracePlan? plan) => plan == null ? null :
        plan with { Files = [.. plan.Files], Warnings = [.. plan.Warnings], InitialProofs = null };
    private static CoEmuPlan? CloneEmu(CoEmuPlan? plan) => plan == null ? null :
        plan with { Files = [.. plan.Files], Warnings = [.. plan.Warnings], InitialProofs = null };

    private static IReadOnlyDictionary<string, CoPackageProof>? ForkProofs(IReadOnlyDictionary<string, CoPackageProof>? proofs)
        => proofs == null ? null : new ReadOnlyDictionary<string, CoPackageProof>(
            proofs.ToDictionary(p => p.Key, p => p.Value.Fork(), StringComparer.OrdinalIgnoreCase));

    internal CoTaskBinding? AuthorizedBinding
    {
        get
        {
            lock (gate)
                return BindingDigest != null && (binding.HxPlan != null || binding.TracePlan != null || binding.EmuPlan != null) ? binding with
                {
                    HxPlan = binding.HxPlan is { } plan ? plan with { Packages = [.. plan.Packages] } : null,
                    TracePlan = CloneTrace(binding.TracePlan),
                    EmuPlan = CloneEmu(binding.EmuPlan),
                    Packages = new(binding.Packages), Components = new(binding.Components),
                    Tools = [.. binding.Tools], CommitBridge = null
                } : null;
        }
    }
    internal CoTaskBinding? TerminalStage
    {
        get
        {
            lock (gate)
                return !hostWriting && runningExecutors == 0 &&
                    state is CoTaskState.Completed or CoTaskState.Stopped or CoTaskState.Expired or CoTaskState.Rejected
                    ? binding : null;
        }
    }

    public CoTaskPolicy(CoTaskBinding binding, ICoTaskExecutor? executor = null, TimeProvider? clock = null,
        Func<bool>? stillValid = null, CancellationToken preparationToken = default, Func<bool>? monitorValid = null)
    {
        var budget = binding.Budget;
        if (budget.Duration <= TimeSpan.Zero || budget.Duration.TotalSeconds > int.MaxValue ||
            budget.MaxAttempts < 1 || budget.MaxBytes < 1 || budget.MaxFiles < 1 || budget.MaxConcurrency < 1 ||
            string.IsNullOrWhiteSpace(binding.ProjectId) || string.IsNullOrWhiteSpace(binding.BuildId) ||
            string.IsNullOrWhiteSpace(binding.TargetKind) || binding.Tools.Length == 0 ||
            binding.Packages.Count == 0 && (binding.TracePlan == null || !binding.Tools.Contains(CoTraceContract.Action)) &&
            (binding.EmuPlan == null || !binding.Tools.Contains(CoEmuContract.Action)))
            throw new ArgumentException("共解目标、预算或可用范围无效。");

        string root = AgentPaths.Input(binding.SourceRoot);
        if (binding.StagingRoot.Split('/', '\\').Any(part => part is "." or ".."))
            throw new ArgumentException("共解暂存路径不能含相对目录段。");
        string staging = AgentPaths.Output(binding.StagingRoot, true);
        AgentPaths.KeepDisjoint(root, staging);
        static string Output(string path) => string.IsNullOrEmpty(path) ? "" : AgentPaths.Output(path, true);
        Dictionary<string, Input> Capture(Dictionary<string, string> paths, bool package = false)
        {
            var result = new Dictionary<string, Input>(StringComparer.Ordinal);
            foreach (var (id, path) in paths.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (!LogicalId(id) || !Path.IsPathFullyQualified(path))
                    throw new ArgumentException("共解输入标识或路径无效。");
                var full = Path.GetFullPath(path);
                if (!SafeFiles.Within(full, root) && !full.Equals(root, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("共解输入超出指定来源。");
                result.Add(id, Input.Capture(full, preparationToken, package));
            }
            return result;
        }

        var trace = CloneTrace(binding.TracePlan);
        traceProofs = ForkProofs(binding.TracePlan?.InitialProofs);
        CoTraceLimits? traceLimits = null;
        if (trace != null)
        {
            traceLimits = binding.TraceLimits ?? new();
            traceLimits.Validate();
            if (binding.MaxTraceAttempts is < 1 or > CoTraceContract.MaxAllowedTraceAttempts ||
                !CoTracePlanBuilder.Root(trace.SourceRoot).Equals(root, StringComparison.OrdinalIgnoreCase) ||
                trace.Files.Length is < 1 or > 1024 || trace.Files[0].Kind != "executable" ||
                trace.ExecutableRelativePath != trace.Files[0].RelativePath || trace.ExecutableSha256 != trace.Files[0].Sha256 ||
                !binding.Components.TryGetValue(CoTraceContract.Component, out string? exe) || !File.Exists(exe) ||
                !Path.GetFullPath(exe).Equals(trace.Files[0].SourcePath, StringComparison.OrdinalIgnoreCase) ||
                !CoTracePlanBuilder.Source(root, trace.ExecutableRelativePath).Equals(trace.Files[0].SourcePath, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("沙箱探测目标与选样清单不一致。");
        }
        var emu = CloneEmu(binding.EmuPlan);
        emuProofs = ForkProofs(binding.EmuPlan?.InitialProofs);
        CoEmuLimits? emuLimits = null;
        Input? emuComponent = null;
        if (emu != null)
        {
            emuLimits = binding.EmuLimits ?? new();
            try { emuLimits.Validate(); }
            catch (InvalidDataException error) { throw new ArgumentException("CPU 验证预算无效。", error); }
            if (binding.MaxEmuAttempts is < 1 or > CoEmuContract.MaxAllowedEmuAttempts ||
                !CoTracePlanBuilder.Root(emu.SourceRoot).Equals(root, StringComparison.OrdinalIgnoreCase) ||
                emu.Files.Length is < 1 or > 1024 || emu.Files.Any(f => f == null ||
                    !CoEmuPlanBuilder.IsRelative(f.RelativePath) || f.Bytes < 0 || f.Sha256 is not { Length: 64 } ||
                    !f.Sha256.All(char.IsAsciiHexDigit) || f.Kind is not ("pe-x86" or "pe-x64" or "sample")) ||
                emu.Files.Select(f => f.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != emu.Files.Length ||
                !binding.Components.TryGetValue(CoEmuContract.Component, out string? target) || !File.Exists(target))
                throw new ArgumentException("CPU 验证目标与选样清单不一致。");
            var chosen = emu.Files.FirstOrDefault(f => f.Kind == "pe-x86" && f.Bytes <= emuLimits.MaxTargetPeBytes &&
                string.Equals(f.SourcePath, Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase));
            if (chosen == null) throw new ArgumentException("CPU 验证目标与选样清单不一致。");
            try
            {
                using var file = CoEmuPlanBuilder.OpenVerified(emu, chosen,
                    emuProofs?.GetValueOrDefault(chosen.RelativePath), true, preparationToken);
                if (CoEmuPlanBuilder.Architecture(file, emuLimits.MaxTargetPeBytes) != chosen.Kind)
                    throw new InvalidDataException("invalid-pe");
                emuComponent = new(chosen.SourcePath, chosen.Sha256, file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            { throw new ArgumentException("CPU 验证目标与选样清单不一致。", error); }
        }
        packages = Capture(binding.Packages, package: true);
        // A preview default is not a grant. Defer opening the chosen EXE until the decision so
        // a disappeared alternative cannot block the other independently verified sources.
        var candidates = binding.HxPlanCandidates.Select(c => c with
            { Plan = c.Plan with { Packages = [.. c.Plan.Packages] } }).ToArray();
        components = Capture(binding.Components.Where(p => (candidates.Length == 0 ||
            p.Key != CoHxPlan.Component) && (emuComponent == null || p.Key != CoEmuContract.Component)).ToDictionary());
        if (emuComponent != null) components.Add(CoEmuContract.Component, emuComponent);
        if (trace != null && !components[CoTraceContract.Component].Sha256.Equals(trace.ExecutableSha256, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("沙箱探测目标的文件摘要已变化。");
        allowedPackages = packages.Keys.ToArray();
        allowedComponents = binding.Components.Keys.Order(StringComparer.Ordinal).ToArray();
        allowedTools = binding.Tools.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (!allowedTools.All(LogicalId)) throw new ArgumentException("工具标识无效。");
        this.binding = binding with
        {
            TracePlan = trace, TraceLimits = traceLimits,
            EmuPlan = emu, EmuLimits = emuLimits,
            HxPlan = binding.HxPlan is { } hx ? hx with { Packages = [.. hx.Packages] } : null,
            HxPlanCandidates = candidates, HxWarnings = [], HxSkippedPackages = [],
            SourceRoot = root, ProjectRoot = Output(binding.ProjectRoot),
            PlannedOutputRoot = Output(binding.PlannedOutputRoot), StagingRoot = staging,
            Packages = packages.ToDictionary(p => p.Key, p => p.Value.Path), Tools = allowedTools,
            Components = components.ToDictionary(p => p.Key, p => p.Value.Path)
        };
        this.executor = executor ?? SimulatedExecutor;
        this.clock = clock ?? TimeProvider.System;
        this.stillValid = stillValid;
        this.monitorValid = monitorValid ?? stillValid;
        remainingBytes = budget.MaxBytes;
        remainingFiles = budget.MaxFiles;
        slots = new(budget.MaxConcurrency, budget.MaxConcurrency);
    }

    private static bool LogicalId(string? text) => text is { Length: > 0 and <= 64 } &&
        text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string Digest(object data) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));

    // The request is already validated. Detach all mutable arrays and normalize equivalent
    // text encodings so a reordered JSON object or different hex case cannot change its identity.
    private static CoEmuRequestSpec NormalizeEmuRequest(CoEmuRequestSpec request) => request with
    {
        TargetPe = request.TargetPe.Replace('\\', '/'),
        Calls = request.Calls.Select(c => c with { Args = [.. c.Args] }).ToArray(),
        Inputs = request.Inputs?.Select(i => i with
            { Hex = i.Hex?.ToLowerInvariant(), RelPath = i.RelPath?.Replace('\\', '/') }).ToArray(),
        Output = request.Output is { } output ? output with { InitHex = output.InitHex?.ToLowerInvariant() } : null,
        Scratch = request.Scratch is { } scratch ? scratch with { InitHex = scratch.InitHex?.ToLowerInvariant() } : null,
        MemoryWrites = request.MemoryWrites?.Select(w => w with { Hex = w.Hex.ToLowerInvariant() }).ToArray(),
        Readbacks = request.Readbacks == null ? null : [.. request.Readbacks]
    };

    internal const long DefaultNativeBytes = 16L << 30;
    internal const long MediumNativeBytes = 32L << 30;
    internal const long LargeNativeBytes = 64L << 30;

    // Non-interactive callers keep their original budget. No wire command can set a grant.
    public bool Decide(bool approve, string[] packages, string[] tools, CoWritePolicy policy, bool register,
        string[]? components = null) => Decide(approve, packages, tools, policy, register, components, null);

    private bool TrySelectSource(int? index, out CoHxPlan? plan, out Input? source)
    {
        plan = binding.HxPlan;
        source = null;
        if (plan == null) return false;
        var choices = binding.HxPlanCandidates;
        if (choices.Length == 0)
            return index == null && components.TryGetValue(CoHxPlan.Component, out source) &&
                source.Sha256 == plan.SourceSha256;
        if (index == null && choices.Length != 1 || index < 0 || index >= choices.Length) return false;
        var selected = choices[index ?? 0];
        if (selected.Plan.EditionId != plan.EditionId ||
            !selected.Plan.Packages.SequenceEqual(plan.Packages)) return false;
        try
        {
            var path = AgentPaths.SourceMember(binding.SourceRoot, selected.Path, allowAbsolute: true);
            using var file = File.OpenRead(path);
            if (file.Length is < 512 or > 64L << 20 ||
                SafeFiles.HashStream(file, lifetime.Token) != selected.Plan.SourceSha256) return false;
            plan = selected.Plan;
            source = new(path, plan.SourceSha256, file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        {
            return false;
        }
    }

    private void FreezeTraceFile(CoTraceSampleFile item)
    {
        var plan = binding.TracePlan!;
        using var file = CoTracePlanBuilder.OpenVerified(plan, item,
            traceProofs?.GetValueOrDefault(item.RelativePath), false, lifetime.Token);
        if (item.Kind == "executable" && CoTracePlanBuilder.Architecture(file) != plan.Arch)
            throw new InvalidDataException("input-changed");
    }

    internal bool Decide(bool approve, string[] packages, string[] tools, CoWritePolicy policy, bool register,
        string[]? components, long? approvedBytes, int? candidateIndex = null, TimeSpan? approvedDuration = null)
    {
        lock (gate)
        {
            if (state != CoTaskState.PendingDecision) return false;
            if (!approve)
            {
                decisions++;
                History?.Authorization(false, false, CoWritePolicy.StageOnly, false, binding.Budget);
                End(CoTaskState.Rejected, "rejected");
                return true;
            }
            if (approvedDuration is { } customDuration &&
                (customDuration < TimeSpan.FromMinutes(MinGrantMinutes) ||
                 customDuration > TimeSpan.FromMinutes(MaxGrantMinutes))) return false;
            if (tools.Contains(CoHxPlan.Compose) && (!tools.Contains(CoHxPlan.Extract) || executor is not ICoPimgExecutor))
                return false;
            if (tools.Contains(CoHxPlan.Pipeline) && (!tools.Contains(CoHxPlan.Compose) || !tools.Contains(CoHxPlan.Audit)) ||
                tools.Contains(CoHxPlan.Audit) && (!tools.Contains(CoHxPlan.Extract) || executor is not ICoPipelineExecutor))
                return false;
            bool hx = tools.Contains(CoHxPlan.Action) || tools.Contains(CoHxPlan.Extract);
            bool trace = tools.Contains(CoTraceContract.Action);
            bool emu = tools.Contains(CoEmuContract.Action);
            bool readOnly = trace || emu;
            if (readOnly)
            {
                if (hx || packages.Length != 0 || policy != CoWritePolicy.StageOnly || register || approvedBytes != null ||
                    candidateIndex != null || components == null || !CoTaskSnapshot.MatchesReadOnlyScope(tools, components) ||
                    trace && (binding.TracePlan == null || executor is not ICoTraceExecutor) ||
                    emu && (binding.EmuPlan == null || executor is not ICoEmuExecutor)) return false;
            }
            else if (components?.Contains(CoTraceContract.Component) == true ||
                components?.Contains(CoEmuContract.Component) == true || packages.Length == 0) return false;
            if (approvedBytes is long tier && (!tools.Contains(CoHxPlan.Extract) ||
                binding.Budget.MaxBytes != DefaultNativeBytes ||
                tier is not (DefaultNativeBytes or MediumNativeBytes or LargeNativeBytes))) return false;
            // Diagnostics never imply a component grant, even on a card that offers real tools.
            if (!hx && (candidateIndex != null || policy != CoWritePolicy.StageOnly || components?.Contains(CoHxPlan.Component) == true) ||
                hx && tools.Any(t => t != CoHxPlan.Action && !CoHxPlan.IsWriter(t))) return false;
            CoHxPlan? plan = null;
            Input? source = null;
            if (hx && (executor is not ICoHxExecutor ||
                policy != CoWritePolicy.StageOnly && (!tools.Contains(CoHxPlan.Extract) ||
                    binding.CommitBridge == null || executor is not ICoPipelineExecutor) ||
                components is not [CoHxPlan.Component] || !TrySelectSource(candidateIndex, out plan, out source) ||
                packages.Except(plan!.Packages).Any())) return false;
            components ??= [];
            if (tools.Length == 0 || !Enum.IsDefined(policy) ||
                policy == CoWritePolicy.StageOnly && register ||
                policy == CoWritePolicy.CreateProject && binding.PlannedOutputRoot.Length == 0 ||
                policy == CoWritePolicy.PatchProject && binding.ProjectRoot.Length == 0 ||
                packages.Except(allowedPackages).Any() || tools.Except(allowedTools).Any() ||
                components.Except(allowedComponents).Any()) return false;
            // Validate the complete grant before mutating pending state. Worker dispatch, input
            // rechecks, checkpointing and the digest must all use this one source and scope.
            if (trace)
            {
                try
                {
                    foreach (var item in binding.TracePlan!.Files) FreezeTraceFile(item);
                }
                catch (Exception e) when (e is not OutOfMemoryException) { return false; }
            }
            if (emu)
            {
                try
                {
                    var approvedEmuPlan = binding.EmuPlan!;
                    foreach (var item in approvedEmuPlan.Files)
                    {
                        using var file = CoEmuPlanBuilder.OpenVerified(approvedEmuPlan, item,
                            emuProofs?.GetValueOrDefault(item.RelativePath), false, lifetime.Token);
                        if (item.Kind != "sample" && CoEmuPlanBuilder.Architecture(file, binding.EmuLimits!.MaxTargetPeBytes) != item.Kind)
                            throw new InvalidDataException("input-changed");
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException) { return false; }
            }
            var ids = packages.Distinct(StringComparer.Ordinal).ToArray();
            var componentIds = allowedComponents.Intersect(components).ToArray();
            var grantedBudget = approvedDuration is { } chosenDuration
                ? binding.Budget with { Duration = chosenDuration }
                : binding.Budget;
            var granted = binding with
            {
                Budget = grantedBudget,
                TracePlan = trace ? binding.TracePlan : null, TraceLimits = trace ? binding.TraceLimits : null,
                EmuPlan = emu ? binding.EmuPlan : null, EmuLimits = emu ? binding.EmuLimits : null,
                CommitBridge = readOnly ? null : binding.CommitBridge,
                HxPlanCandidates = [], HxPlan = plan == null ? null : plan with { Packages = ids },
                Components = source == null ? componentIds.ToDictionary(id => id, id => this.components[id].Path)
                    : new() { [CoHxPlan.Component] = source.Path },
                Packages = ids.ToDictionary(id => id, id => this.packages[id].Path),
                Tools = allowedTools.Intersect(tools).ToArray()
            };
            if (hx && policy == CoWritePolicy.PatchProject && !granted.CommitBridge!.BindProject(granted)) return false;

            binding = granted;
            if (source != null) this.components[CoHxPlan.Component] = source;
            allowedPackages = ids;
            allowedTools = granted.Tools;
            allowedComponents = componentIds;
            inputs = allowedPackages.Select(id => this.packages[id])
                .Concat(allowedComponents.Where(id => id != CoEmuContract.Component).Select(id => this.components[id])).ToArray();
            this.policy = policy;
            this.register = register;
            remainingBytes = approvedBytes ?? binding.Budget.MaxBytes;
            BindingDigest = Digest(new
            {
                TaskId, binding.TargetKind, binding.ProjectId, binding.ProjectRoot, binding.PlannedOutputRoot,
                binding.SourceRoot, binding.EntranceIndex, binding.BuildId, binding.BlindRoundId, binding.StagingRoot,
                Budget = binding.Budget with { MaxBytes = remainingBytes },
                binding.HxPlan, policy, register, allowedPackages, allowedTools, allowedComponents, inputs,
                TracePlan = binding.TracePlan is { } p ? new
                {
                    p.ExecutableRelativePath, p.ExecutableSha256, p.Arch, p.TotalBytes,
                    Files = p.Files.Select(f => new { f.RelativePath, f.Bytes, f.Sha256, f.Kind })
                } : null,
                binding.TraceLimits, binding.MaxTraceAttempts,
                EmuPlan = binding.EmuPlan is { } emuPlan ? new
                {
                    Files = emuPlan.Files.Select(f => new { f.RelativePath, f.Bytes, f.Sha256, f.Kind })
                } : null,
                binding.EmuLimits, binding.MaxEmuAttempts
            });
            decisions++;
            History?.Authorization(true, hx, policy, register, binding.Budget with { MaxBytes = remainingBytes }, readOnly: readOnly,
                maxTraceAttempts: trace ? binding.MaxTraceAttempts : null, maxEmuAttempts: emu ? binding.MaxEmuAttempts : null);
            state = CoTaskState.Active;
            grantedAt = clock.GetTimestamp();
            deadline = clock.GetUtcNow() + binding.Budget.Duration;
            var interval = TimeSpan.FromSeconds(1);
            watchdog = clock.CreateTimer(_ => MonitorTask(), null,
                binding.Budget.Duration < interval ? binding.Budget.Duration : interval, interval);
            return true;
        }
    }

    private bool Live => state is CoTaskState.Active or CoTaskState.Finalizing;

    // A backwards wall-clock adjustment must never prolong a grant.
    private double RemainingSeconds => Math.Min((deadline - clock.GetUtcNow()).TotalSeconds,
        (binding.Budget.Duration - clock.GetElapsedTime(grantedAt)).TotalSeconds);

    private double HostRemainingSeconds => Math.Min((hostDeadline - clock.GetUtcNow()).TotalSeconds,
        (HostWindow - clock.GetElapsedTime(hostStartedAt!.Value)).TotalSeconds);

    private void ExpireIfNeeded()
    {
        if (!Live) return;
        if (hostStartedAt != null)
        {
            if (HostRemainingSeconds <= 0) End(CoTaskState.Expired, "finish-timeout");
        }
        else if (RemainingSeconds <= 0) End(CoTaskState.Expired, "expired");
    }

    // Dispatch, acceptance and the watchdog share only task-local package proofs.
    private void MonitorTask()
    {
        // A slow input recheck must not hold up either deadline.
        lock (gate)
        {
            ExpireIfNeeded();
            if (!Live || Interlocked.Exchange(ref checking, 1) != 0) return;
        }
        try
        {
            string? error = ValidateInputs(lifetime.Token, metadataOnly: true);
            lock (gate)
                if (Live && error != null) End(CoTaskState.Invalidated, error);
        }
        finally { Volatile.Write(ref checking, 0); }
    }

    private string? ValidateInputs(CancellationToken token, bool metadataOnly = false, bool final = false)
    {
        try
        {
            foreach (var input in inputs)
            {
                token.ThrowIfCancellationRequested();
                if (input.Proof is { } proof)
                {
                    using var file = File.OpenRead(AgentPaths.Input(input.Path, false));
                    if (file.Length != input.Length || !proof.Verify(file, input.Sha256, token, force: final)) return "input-changed";
                    continue;
                }
                if (!input.IsPackage && metadataOnly && File.GetLastWriteTimeUtc(input.Path) == input.LastWrite &&
                    new FileInfo(input.Path).Length == input.Length) continue;
                if (Input.Capture(input.Path, token).Sha256 != input.Sha256) return "input-changed";
            }
            if (binding.TracePlan is { } tracePlan)
            {
                foreach (var sample in tracePlan.Files)
                {
                    var proof = traceProofs?.GetValueOrDefault(sample.RelativePath);
                    using var file = CoTracePlanBuilder.OpenVerified(tracePlan, sample, proof,
                        sample.Kind == "executable" || proof == null, token);
                }
            }
            if (binding.EmuPlan is { } emuPlan)
            {
                foreach (var sample in emuPlan.Files)
                {
                    var proof = emuProofs?.GetValueOrDefault(sample.RelativePath);
                    using var file = CoEmuPlanBuilder.OpenVerified(emuPlan, sample, proof, sample.Kind != "sample" || proof == null, token);
                }
            }
            return (metadataOnly ? monitorValid : stillValid)?.Invoke() == false ? "context-changed" : null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return "step-cancelled"; }
        catch (Exception) { return "input-changed"; } // host validation failures fail closed, never echo paths
    }

    private void End(CoTaskState terminal, string code)
    {
        state = terminal;
        reason = code;
        watchdog?.Dispose();
        _ = lifetime.CancelAsync();
        foreach (var step in steps.Values)
            if (step.Pending) Abort(step, code);
        ReleaseTerminal();
    }

    // Stop/expiry may race a writer or a checkpoint. Never drop a batch before both
    // have drained, or while registration retries can still use the live card.
    private void ReleaseTerminal()
    {
        if (Live || hostWriting || runningExecutors != 0) return;
        // A stage-only or interrupted task may have verified and rejected originals
        // but no commit receipt. Snapshot those counts before releasing host memory.
        if (terminalLedger == null && commit?.PackageLedger.Length is not > 0 &&
            binding.HxPlan is { } plan && executor is ICoPipelineExecutor { HostStage: { } stage })
            terminalLedger = stage.TerminalLedger(TaskId, plan.EditionId, Targets());
        if (checkpoints.Release() && binding.HxPlan != null && executor is ICoPipelineExecutor pipeline)
            pipeline.ReleaseStage();
    }

    private void Abort(Step step, string code)
    {
        CompleteStep(step, CoStepState.Cancelled, code);
        // Writers and live read-only sandbox steps must observe stop before cancellation is acknowledged.
        if (step.Extracting || step.IsTrace || step.IsEmu) step.Cancellation.Cancel();
        else _ = step.Cancellation.CancelAsync();
    }

    public void Stop()
    {
        lock (gate)
        {
            ExpireIfNeeded();
            if (Live || state == CoTaskState.PendingDecision) End(CoTaskState.Stopped, "stopped");
        }
    }

    public void Dispose() => Stop();

    public bool CancelStep(string callId)
    {
        lock (gate)
        {
            ExpireIfNeeded();
            if (!Live || !steps.TryGetValue(callId, out var step) || !step.Pending) return false;
            Abort(step, "step-cancelled");
            return true;
        }
    }

    public CoTaskSnapshot Snapshot()
    {
        lock (gate)
        {
            ExpireIfNeeded();
            double seconds = state == CoTaskState.PendingDecision ? binding.Budget.Duration.TotalSeconds :
                Live ? Math.Max(0, RemainingSeconds) : 0;
            var current = hostWriting ? binding.CommitBridge?.Published ?? commit : commit;
            // A retry may still be opening its checkpoint. Do not project the previous attempt's
            // failure into the live attempt or mutate the durable fail-closed receipt.
            if (state == CoTaskState.Finalizing && current is { Written: true, FailedStage: not "none" })
                current = current.Verifying();
            // One host-created instance represents one card. Core owns no dialog path.
            int queued = 0;
            var cg = steps.Values.LastOrDefault(s => s.Composition is { SelectionRequired: true }
                or { CatalogSha256: not null, Status: "verified" or "partial" })?.Composition;
            return new(TaskId, state, steps.Values.Select(s => s.Snapshot(s.State == CoStepState.Queued ? ++queued : null)).ToArray(),
                binding.Budget.MaxAttempts - attempts, remainingBytes, remainingFiles, (int)Math.Ceiling(seconds),
                [.. allowedPackages], [.. allowedTools], [.. allowedComponents],
                new(decisions, 1, 0, attempts, starts, current?.Written == true ? 1 : writes,
                    current?.Registered == true ? 1 : registrations), policy, register, reason)
            {
                HxCommit = current,
                PendingCgSelection = current?.Written == true ? current.PendingCgSelection :
                    cg is { SelectionRequired: true } ? cg.CatalogPreview : null,
                PackageLedger = terminalLedger is { Length: > 0 } ? terminalLedger : null,
                FinalizingProgress = state == CoTaskState.Finalizing ? binding.CommitBridge?.Progress : null,
                HostSecondsLeft = hostStartedAt == null ? null : Live ? (int)Math.Ceiling(Math.Max(0, HostRemainingSeconds)) : 0,
                PublicationState = current switch
                {
                    { Registered: true } => "registered",
                    { Written: true } when register => "published-pending-registration",
                    { Written: true } => "published",
                    _ => "unpublished"
                },
                HxPackages = BindingDigest != null && allowedTools.Contains(CoHxPlan.Extract)
                    ? allowedPackages.ToDictionary(id => id, RelativePackage) : null
            };
        }
    }

    private string RelativePackage(string id) =>
        Path.GetRelativePath(binding.SourceRoot, packages[id].Path).Replace('\\', '/');

    // Legacy steps own a fixed one-file reservation. The exclusive stream writer settles its measured output instead.
    private void CompleteStep(Step step, CoStepState status, string? error = null, CoTaskOutput? output = null)
    {
        step.State = status;
        step.Reason = error;
        if (step.IsWriter || step.IsTrace || step.IsEmu) return;
        remainingBytes += step.Command.Limit!.Value;
        remainingFiles++;
        string target = policy == CoWritePolicy.PatchProject ? binding.ProjectRoot : binding.PlannedOutputRoot;
        if (output != null && artifacts.Add((step.Command.PackageId!, output.SourceMember, target, output.ArtifactIdentity)))
        {
            remainingBytes -= output.Bytes;
            remainingFiles -= output.Files;
        }
    }

    private CoTaskReply Reply(bool ok, string code, Step? step = null)
    {
        var snapshot = Snapshot();
        return new(ok, code, snapshot, step == null ? null : snapshot.Steps.First(s => s.CallId == step.Command.CallId));
    }

    private CoTaskReply Closed() => Reply(false, state switch
    {
        CoTaskState.PendingDecision => "pending-decision",
        CoTaskState.Finalizing => "task-busy",
        CoTaskState.Completed => "task-ended",
        _ => reason ?? "invalidated"
    });

    private CoTaskReply StepReply(Step step) =>
        Reply(step.Pending || step.State == CoStepState.Completed,
              step.Reason ?? step.State.ToString().ToLowerInvariant(), step);

    public async Task<CoTaskReply> HandleAsync(CoTaskCommand command)
    {
        Step? admitted = null;
        lock (gate)
        {
            if (command.TaskId != TaskId && !(command.Action == "request" && command.TaskId == null))
                return new(false, "out-of-scope");
            if (command.CandidateNames is { Length: <= 16 } names)
                command = command with { CandidateNames = [.. names] };
            if (!command.ValidExtractionOptions() || command.Action != "invoke" &&
                (command.PackageId != null || command.ToolId != null || command.Limit != null) ||
                command.CallId != null && (!LogicalId(command.CallId) ||
                    command.Action is not ("invoke" or "cancel" or "result")))
                return new(false, "invalid-request");
            if (command.EmuRequest is { } emuRequest) command = command with { EmuRequest = NormalizeEmuRequest(emuRequest) };

            ExpireIfNeeded();
            switch (command.Action)
            {
                case "request":
                    return state switch
                    {
                        CoTaskState.PendingDecision => Reply(true, "pending-decision"),
                        CoTaskState.Active => Reply(true, "active"),
                        _ => Closed()
                    };
                case "status":
                case "result":
                    if (command.CallId != null)
                        return steps.TryGetValue(command.CallId, out Step? existing)
                            ? StepReply(existing) : Reply(false, "step-not-found");
                    return Reply(true, reason ?? (state == CoTaskState.PendingDecision
                        ? "pending-decision" : state.ToString().ToLowerInvariant()));
                case "cancel":
                    if (state == CoTaskState.Stopped && command.CallId == null) return Reply(true, "stopped");
                    if (!Live) return Closed();
                    if (command.CallId == null)
                    {
                        End(CoTaskState.Stopped, "stopped");
                        return Reply(true, "stopped");
                    }
                    if (!steps.TryGetValue(command.CallId, out Step? step)) return Reply(false, "step-not-found");
                    if (step.Pending) Abort(step, "step-cancelled");
                    return Reply(true, step.Reason ?? "completed", step);
                case "finish":
                    if (state == CoTaskState.Completed) return Reply(true, "completed");
                    if (state != CoTaskState.Active) return Closed();
                    if (steps.Values.Any(s => s.Pending || s.Extracting) ||
                        runningExecutors != 0 && (binding.TracePlan != null || binding.EmuPlan != null)) return Reply(false, "task-busy");
                    // Seal the authorised set once. Retries can only finish the same receipts, never
                    // restart a worker, add a new step or move the independent host deadline.
                    if (policy != CoWritePolicy.StageOnly && allowedTools.Contains(CoHxPlan.Extract) && hostStartedAt == null)
                    {
                        hostStartedAt = clock.GetTimestamp();
                        hostDeadline = clock.GetUtcNow() + HostWindow;
                    }
                    if (policy != CoWritePolicy.StageOnly) binding.CommitBridge?.BeginAttempt();
                    state = CoTaskState.Finalizing;
                    break;
                case "invoke":
                    if (hostStartedAt != null && RemainingSeconds <= 0) return Reply(false, "expired");
                    if (state != CoTaskState.Active) return Closed();
                    if (commit?.Written == true) return Reply(false, "registration-pending");
                    if (hostStartedAt != null) return Reply(false, "finish-pending");
                    bool writer = CoHxPlan.IsWriter(command.ToolId);
                    bool entire = writer && command.PackageId == null;
                    bool trace = command.ToolId == CoTraceContract.Action;
                    bool emu = command.ToolId == CoEmuContract.Action;
                    bool readOnly = trace || emu;
                    bool noPackage = entire || readOnly;
                    if (!LogicalId(command.CallId) || !noPackage && !LogicalId(command.PackageId) || !LogicalId(command.ToolId) ||
                        readOnly && (command.PackageId != null || command.Limit != null) ||
                        command.Limit is < 1 or > 1024) return Reply(false, "invalid-request");

                    bool derive = command.ToolId == CoHxPlan.Action;
                    if (derive && command.Limit != null) return Reply(false, "invalid-request");
                    int bytes = derive ? Xp3CoCompatProfile.MaxJsonBytes : command.Limit ?? 1;
                    string digest = trace ? Digest(new { command.ToolId, command.TraceTimeoutMs, command.TraceMaxEvents }) :
                        emu ? Digest(new { command.ToolId, command.EmuRequest }) :
                        writer ? Digest(command) : Digest(new { command.PackageId, command.ToolId, Limit = bytes });
                    if (steps.TryGetValue(command.CallId!, out Step? prior))
                        return prior.Digest == digest ? StepReply(prior) : Reply(false, "call-id-conflict");
                    bool unauthorized = !noPackage && !allowedPackages.Contains(command.PackageId) || !allowedTools.Contains(command.ToolId) ||
                        trace && (!allowedComponents.Contains(CoTraceContract.Component) || binding.TracePlan == null ||
                            binding.TraceLimits is not { } caps || command.TraceTimeoutMs > caps.TimeoutMs ||
                            command.TraceMaxEvents > caps.MaxEvents) ||
                        emu && (!allowedComponents.Contains(CoEmuContract.Component) || binding.EmuPlan == null || binding.EmuLimits == null) ||
                        command.VoicePackageId != null && !allowedPackages.Contains(command.VoicePackageId) ||
                        (derive || writer) && (binding.HxPlan == null || !entire && !binding.HxPlan.Packages.Contains(command.PackageId!) ||
                            !allowedComponents.Contains(CoHxPlan.Component));
                    string? scopeError = unauthorized ? "out-of-scope" : emu
                        ? command.EmuRequest!.ValidateAgainst(binding.EmuPlan!, binding.EmuLimits!) : null;
                    if (scopeError != null)
                    {
                        // Bound the receipt history even when a client repeatedly requests new out-of-scope IDs.
                        if (skipped >= 256) return Reply(false, scopeError);
                        var skippedStep = new Step(command, digest) { State = CoStepState.Skipped, Reason = scopeError };
                        steps.Add(command.CallId!, skippedStep);
                        skipped++;
                        return StepReply(skippedStep);
                    }
                    // Do not issue legacy reservations against the writer's live allowance.
                    if (!writer && steps.Values.Any(s => s.IsWriter && (s.Pending || s.Extracting)))
                        return Reply(false, "task-busy");
                    bool readOnlyCap = trace && traceAttempts >= binding.MaxTraceAttempts ||
                        emu && emuAttempts >= binding.MaxEmuAttempts;
                    // CoEmu grants have independently exhausted tools. Keep the other
                    // authorized tool and the final receipt available until the task ends.
                    bool otherReadOnlyAvailable =
                        (trace && allowedTools.Contains(CoEmuContract.Action) && emuAttempts < binding.MaxEmuAttempts) ||
                        (emu && allowedTools.Contains(CoTraceContract.Action) && traceAttempts < binding.MaxTraceAttempts);
                    if (readOnlyCap && otherReadOnlyAvailable && attempts < binding.Budget.MaxAttempts)
                    {
                        if (skipped >= 256) return Reply(false, "budget-exhausted");
                        var exhausted = new Step(command, digest) { State = CoStepState.Skipped, Reason = "budget-exhausted" };
                        steps.Add(command.CallId!, exhausted);
                        skipped++;
                        return StepReply(exhausted);
                    }
                    if (attempts >= binding.Budget.MaxAttempts || readOnlyCap ||
                        !readOnly && !writer && (bytes > remainingBytes || remainingFiles < 1))
                    {
                        End(CoTaskState.Invalidated, "budget-exhausted");
                        return Closed();
                    }
                    admitted = new Step(writer || readOnly ? command : command with { Limit = bytes }, digest);
                    steps.Add(command.CallId!, admitted);
                    attempts++;
                    if (trace) traceAttempts++;
                    else if (emu) emuAttempts++;
                    else if (!writer)
                    {
                        remainingBytes -= bytes;
                        remainingFiles--;
                    }
                    break;
                default:
                    return new(false, "invalid-request");
            }
        }
        return admitted == null ? await FinishAsync().ConfigureAwait(false)
            : await RunAsync(admitted).ConfigureAwait(false);
    }

    private async Task<CoTaskReply> RunAsync(Step step)
    {
        CancellationToken token = step.Cancellation.Token;
        bool acquired = false;
        bool writer = false, tracing = false, emulating = false;
        bool executing = false;
        try
        {
            if (step.IsTrace)
            {
                await traceSlot.WaitAsync(token).ConfigureAwait(false);
                tracing = true;
            }
            else if (step.IsEmu)
            {
                await emuSlot.WaitAsync(token).ConfigureAwait(false);
                emulating = true;
            }
            else if (step.IsWriter)
            {
                await extractSlot.WaitAsync(token).ConfigureAwait(false);
                writer = true;
            }
            await slots.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            string? error = await Task.Run(() => ValidateInputs(token), token).ConfigureAwait(false);
            var host = step.IsWriter && step.Command.Scope != "catalog" && error == null
                ? (executor as ICoPipelineExecutor)?.HostStage : null;
            Task<CoTaskOutput> running;
            lock (gate)
            {
                if (!CanPublish(step, error)) return StepReply(step);
                step.State = CoStepState.Running;
                starts++;
                executing = true;
                runningExecutors++;
            }
            if (host != null)
                await Task.Run(() => checkpoints.Begin(binding, token), token).ConfigureAwait(false);
            lock (gate)
            {
                if (!CanPublish(step, null)) return StepReply(step);
                // Admission and stop are serialized. Executors must recheck cancellation before starting work.
                if (step.IsWriter)
                {
                    bool pipeline = step.Command.ToolId is CoHxPlan.Pipeline or CoHxPlan.Audit;
                    var targets = Targets(pipeline ? null : step.Command.PackageId);
                    var local = step.Command with { ReportProgress = step.Report };
                    step.Extracting = true;
                    running = pipeline
                        ? ((ICoPipelineExecutor)executor).RunPipelineAsync(local, binding.HxPlan!,
                            components[CoHxPlan.Component].Path, targets, remainingBytes, remainingFiles, token)
                        : step.Command.ToolId == CoHxPlan.Compose
                        ? ((ICoPimgExecutor)executor).ComposeAsync(local, binding.HxPlan!.EditionId, targets,
                            remainingBytes, remainingFiles, token)
                        : ((ICoHxExecutor)executor).ExecuteExtractAsync(local, binding.HxPlan!,
                            components[CoHxPlan.Component].Path, targets, remainingBytes, remainingFiles, token);
                }
                else if (step.Command.ToolId == CoHxPlan.Action)
                {
                    var source = components[CoHxPlan.Component];
                    var target = packages[step.Command.PackageId!];
                    running = ((ICoHxExecutor)executor).ExecuteHxAsync(step.Command.CallId!, binding.HxPlan!,
                        source.Path, target.Path, target.Sha256, token);
                }
                else if (step.IsTrace)
                {
                    var caps = binding.TraceLimits!;
                    var effective = caps with
                    {
                        TimeoutMs = step.Command.TraceTimeoutMs ?? caps.TimeoutMs,
                        MaxEvents = step.Command.TraceMaxEvents ?? caps.MaxEvents
                    };
                    running = ((ICoTraceExecutor)executor).ExecuteTraceAsync(step.Command.CallId!,
                        CloneTrace(binding.TracePlan)!, effective, token);
                }
                else if (step.IsEmu)
                {
                    var request = NormalizeEmuRequest(step.Command.EmuRequest!);
                    var plan = CloneEmu(binding.EmuPlan)! with { InitialProofs = emuProofs };
                    running = ((ICoEmuExecutor)executor).ExecuteEmuAsync(step.Command.CallId!, plan,
                        request.EffectiveLimits(binding.EmuLimits!), request, token);
                }
                else running = executor.ExecuteAsync(step.Command, token);
            }
            CoTaskOutput output = await running.ConfigureAwait(false);
            bool checkpointFailed = false;
            // The fast return only reads a prior verified selection. Begin already checked
            // the evidence, and no new output or manifest needs a replacement checkpoint.
            if (host != null && output.HxExtract?.FastReturn != true &&
                (output.HxExtract != null || output.HxCompose != null || output.HxScriptVoice != null))
            {
                // A stop can race an atomic rename. Settle published rows and their budget once,
                // even if the caller has already cancelled the rest of this step.
                try
                {
                    await Task.Run(() => checkpoints.Progress(binding, TaskId, Targets(), policy, register, host,
                        CancellationToken.None)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { checkpointFailed = true; }
            }
            lock (gate)
            {
                if (step.IsWriter)
                {
                    step.Extracting = false;
                    // Charge committed checkpoints even if cancel/stop raced with the last atomic rename.
                    if (output.HxPipeline != null || output.HxCompose != null || output.HxExtract != null)
                    {
                        long bytes = output.HxPipeline?.BytesWritten ?? output.HxCompose?.BytesWritten ?? output.HxExtract!.BytesWritten;
                        long files = output.HxPipeline?.FilesWritten ?? (output.HxCompose is { } comp
                            ? (long)comp.ComposedCount + comp.ExportedLayerCount : output.HxExtract!.ExtractedCount);
                        if (bytes < 0 || bytes > remainingBytes || files < 0 || files > remainingFiles)
                        {
                            if (Live) End(CoTaskState.Invalidated, "budget-exhausted");
                            return StepReply(step);
                        }
                        remainingBytes -= bytes;
                        remainingFiles -= (int)files;
                        step.Extraction = output.HxExtract;
                        step.Composition = output.HxCompose;
                        step.Pipeline = output.HxPipeline;
                        step.Audit = output.HxScriptVoice;
                    }
                }
                if (!CanPublish(step, null)) return StepReply(step);
                step.State = CoStepState.Verifying;
            }
            error = await Task.Run(() => ValidateInputs(token), token).ConfigureAwait(false);
            lock (gate)
            {
                if (!CanPublish(step, error)) return StepReply(step);
                step.TraceReport = output.TraceReport;
                if (step.IsEmu) step.EmuReport = output.EmuReport;
                step.Evidence = output.HxEvidence;
                if (step.IsTrace)
                {
                    if (output.Success && step.TraceReport != null) CompleteStep(step, CoStepState.Completed);
                    else CompleteStep(step, CoStepState.Failed,
                        LogicalId(output.FailureCode) ? output.FailureCode : "execution-failed");
                }
                else if (step.IsEmu)
                {
                    if (output.Success && step.EmuReport is { Ok: true }) CompleteStep(step, CoStepState.Completed);
                    else CompleteStep(step, CoStepState.Failed,
                        LogicalId(output.FailureCode) ? output.FailureCode : "execution-failed");
                }
                else if (checkpointFailed)
                    CompleteStep(step, CoStepState.Failed, "checkpoint-failed");
                else if (!output.Success && LogicalId(output.FailureCode))
                    CompleteStep(step, CoStepState.Failed, output.FailureCode);
                else if (step.IsWriter)
                {
                    if (output.Success && (step.Extraction != null || step.Composition != null || step.Pipeline != null))
                        CompleteStep(step, CoStepState.Completed,
                            step.Pipeline?.Status == "partial" || step.Composition?.Status == "partial" ||
                            step.Extraction?.Status == "partial" ? "partial" : null);
                    else CompleteStep(step, CoStepState.Failed, "execution-failed");
                }
                else if (!output.Success || output.Bytes < 0 || output.Files < 0 || string.IsNullOrEmpty(output.ArtifactIdentity))
                    CompleteStep(step, CoStepState.Failed, "execution-failed");
                else if (output.Bytes > step.Command.Limit!.Value || output.Files > 1)
                    End(CoTaskState.Invalidated, "budget-exhausted");
                else
                    CompleteStep(step, CoStepState.Completed, output: output);
                return StepReply(step);
            }
        }
        catch (Exception)
        {
            lock (gate)
            {
                step.Extracting = false;
                ExpireIfNeeded();
                if (step.Pending) CompleteStep(step, CoStepState.Failed, "execution-failed");
                return StepReply(step);
            }
        }
        finally
        {
            if (executing) lock (gate)
            {
                runningExecutors--;
                ReleaseTerminal();
            }
            if (acquired) slots.Release();
            if (writer) extractSlot.Release();
            if (tracing) traceSlot.Release();
            if (emulating) emuSlot.Release();
        }
    }

    private bool CanPublish(Step step, string? error)
    {
        ExpireIfNeeded();
        if (state != CoTaskState.Active || !step.Pending) return false;
        if (error == null) return true;
        End(CoTaskState.Invalidated, error);
        return false;
    }

    private CoHxTarget[] Targets(string? id = null) => allowedPackages.Where(p => id == null || p == id)
        .Select(p => new CoHxTarget(p, packages[p].Path, packages[p].Sha256, RelativePackage(p))
            { Proof = packages[p].Proof }).ToArray();

    private async Task<CoTaskReply> FinishAsync()
    {
        string? error = commit?.Written == true ? null :
            await Task.Run(() => ValidateInputs(lifetime.Token, final: true)).ConfigureAwait(false);
        lock (gate)
        {
            ExpireIfNeeded();
            if (state != CoTaskState.Finalizing) return Closed();
            if (error != null)
            {
                if (policy != CoWritePolicy.StageOnly)
                {
                    commit = new CoHxCommitSummary(error, "", 0, 0, 0, null, false, false)
                        .Failed("preflight", error == "cancelled" ? "cancelled" : "verification-failed");
                    History?.Result(commit, register);
                }
                End(CoTaskState.Invalidated, error);
                return Closed();
            }
            if (policy == CoWritePolicy.StageOnly)
            {
                End(CoTaskState.Completed, "completed");
                return Reply(true, "completed");
            }
            hostWriting = true;
        }
        // Never hold the scheduler lock while opening a project or invoking the desktop registration callback.
        CoHxCommitSummary? result = null;
        try
        {
            result = await Task.Run(() =>
            {
                var selected = Targets();
                var batch = commit?.Written == true ? new CoCommitBatch([], [], null) :
                    ((ICoPipelineExecutor)executor).CommitBatch(TaskId, binding.HxPlan!.EditionId, selected,
                        lifetime.Token, binding.CommitBridge!.Report);
                var scoped = binding with { Packages = selected.ToDictionary(t => t.PackageId, t => t.Path) };
                batch = batch with { PreviewAllowance = (remainingBytes, remainingFiles) };
                return checkpoints.Finish(scoped, TaskId, selected, policy, register,
                    ((ICoPipelineExecutor)executor).HostStage, batch, lifetime.Token);
            }).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            error = e is OperationCanceledException ? "cancelled" :
                e is InvalidDataException && e.Message is "no-verified-input" or "input-changed" or "script-body-missing" or
                    "dialogue-limit" or "script-witness-mismatch" or "audit-limit" or "ambiguous-input" or "voice-limit"
                    ? e.Message : "commit-failed";
            result = binding.CommitBridge?.Published ??
                new CoHxCommitSummary(error, "", 0, 0, 0, null, false, false)
                    .Failed("preflight", CoCommitIo.Category(e, "preflight"));
        }
        if (result != null) History?.Result(result, register, registrationOnly: commit?.Written == true);
        lock (gate)
        {
            hostWriting = false;
            ReleaseTerminal();
            result ??= binding.CommitBridge?.Published;
            if (result != null)
            {
                if (result.Written && commit?.Written != true)
                {
                    remainingBytes -= result.GeneratedPreviewBytes;
                    remainingFiles -= result.GeneratedPreviews;
                }
                commit = result;
                if (result.Written) writes = 1;
                if (result.Registered) registrations = 1;
            }
            ExpireIfNeeded();
            if (state != CoTaskState.Finalizing) return Closed();
            if (result?.Status != "completed")
            {
                state = CoTaskState.Active;
                string failure = result?.Status ?? error ?? "commit-failed";
                return Reply(false, LogicalId(failure) ? failure : "commit-failed");
            }
            End(CoTaskState.Completed, "completed");
            return Reply(true, "completed");
        }
    }
}
