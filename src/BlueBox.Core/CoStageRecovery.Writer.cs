namespace BlueBox.Core;

internal static partial class CoStageRecovery
{
    // One host owns this directory for the card's lifetime. DeleteOnClose releases the lease
    // after a crash without reusing a broker identity or an authorization from the previous task.
    private const string HostLease = ".co-host-active";
    internal sealed class Writer
    {
        internal CoTaskHistory? History { get; set; }
        private FileStream? lease;
        private readonly Dictionary<string, (string Hash, bool Filtered)> filters = new(Names);
        private FileProof[]? lastEvidence;
        private bool durable = true;

        internal void Begin(CoTaskBinding binding, CancellationToken token)
        {
            if (binding.CheckpointRoot == null || binding.BlindRoundId.Length > 0) return;
            string root = AgentPaths.Output(binding.StagingRoot, true);
            Directory.CreateDirectory(root);
            string stage = Managed(binding.CheckpointRoot, root);
            using var guard = ProjectMutationGate.Enter(stage, token);
            if (lease == null)
            {
                if (Read(stage) != null) throw Invalid();
                lease = new FileStream(Child(stage, HostLease), FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, 4096, FileOptions.DeleteOnClose);
            }
            else if (lastEvidence != null && !lastEvidence.SequenceEqual(Evidence(stage, token)))
                throw Invalid();
        }

        internal bool Release()
        {
            lease?.Dispose();
            lease = null;
            lastEvidence = null;
            filters.Clear();
            filters.TrimExcess();
            return durable;
        }

        internal void Progress(CoTaskBinding binding, string taskId, CoHxTarget[] selected, CoWritePolicy policy,
            bool register, CoPimgStage host, CancellationToken token)
        {
            if (lease == null) return;
            durable = false;
            var batch = host.Snapshot(taskId, binding.HxPlan!.EditionId, selected);
            if (batch.Members.Length == 0) { durable = true; return; }
            Capture(binding, taskId, selected, policy, register, host, batch, "", token);
        }

        private Checkpoint Capture(CoTaskBinding binding, string taskId, CoHxTarget[] selected, CoWritePolicy policy,
            bool register, CoPimgStage host, CoCommitBatch batch, string pending, CancellationToken token)
        {
            bool saved = false;
            try
            {
                var result = CaptureCore(binding, taskId, selected, policy, register, host, batch, pending, token);
                saved = true;
                return result;
            }
            finally { History?.Checkpoint(saved); }
        }

        private Checkpoint CaptureCore(CoTaskBinding binding, string taskId, CoHxTarget[] selected, CoWritePolicy policy,
            bool register, CoPimgStage host, CoCommitBatch batch, string pending, CancellationToken token)
        {
            durable = false;
            string stage = Managed(binding.CheckpointRoot!, binding.StagingRoot);
            var aliases = host.NamesForCheckpoint;
            var rows = new List<Original>(batch.Members.Length);
            foreach (var row in batch.Members)
            {
                token.ThrowIfCancellationRequested();
                string name = "extract/" + row.RelativePath;
                if (!filters.TryGetValue(name, out var old) || old.Hash != row.Sha256)
                    filters[name] = old = (row.Sha256, ExternalMediaProbe.IsExecutable(Child(stage, name), name));
                rows.Add(new(row with { CallId = "" }, old.Filtered, aliases.Get(row.Identity))
                    { ResolvedAlias = host.AliasForCheckpoint(row.Identity) });
            }
            var plan = binding.HxPlan!;
            var evidence = Evidence(stage, token);
            if (pending.Length > 0 && lastEvidence != null && !lastEvidence.SequenceEqual(evidence)) throw Invalid();
            var saved = new Checkpoint(1, taskId, binding.SourceRoot, plan.EditionId,
                selected.Select(p => new Archive(p.PackageId, p.Path, p.Sha256)).ToArray(),
                new(CoHxPlan.Component, binding.Components[CoHxPlan.Component], plan.SourceSha256), policy,
                register, binding.ProjectRoot, binding.PlannedOutputRoot, [.. rows], batch.Images,
                aliases.Ambiguities(), evidence, Summarize(batch.Audit))
                { PendingTarget = pending, CgCoverage = batch.CgCoverage, PackageLedger = batch.PackageLedger };
            Save(stage, saved);
            lastEvidence = evidence;
            durable = true;
            return saved;
        }

        internal CoHxCommitSummary Finish(CoTaskBinding binding, string taskId, CoHxTarget[] selected,
            CoWritePolicy policy, bool register, CoPimgStage? host, CoCommitBatch batch, CancellationToken token)
        {
            var bridge = binding.CommitBridge!;
            if (lease == null || host == null) return bridge.Finish(binding, policy, register, batch, token);
            string stage = Managed(binding.CheckpointRoot!, binding.StagingRoot);
            using var guard = ProjectMutationGate.Enter(stage, token);
            string target = policy == CoWritePolicy.CreateProject ? binding.PlannedOutputRoot : binding.ProjectRoot;
            var saved = bridge.Published?.Written == true ? Read(stage, useMarker: false) ?? throw Invalid()
                : Capture(binding, taskId, selected, policy, register, host, batch, target, token);
            var result = bridge.Finish(binding, policy, register, batch, token);
            if (result.Written)
            {
                var final = Published(stage, saved, target, result);
                History?.Checkpoint(final.Status != "checkpoint-failed");
                return final;
            }
            if (policy == CoWritePolicy.PatchProject)
                Save(stage, saved with { PendingTarget = "" });
            return result;
        }
    }
}
