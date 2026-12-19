using System.IO;
using BlueBox.Core;

namespace BlueBox.Desktop;

internal sealed partial class CoWorkerHost : ICoPipelineExecutor
{
    CoPimgStage? ICoPipelineExecutor.HostStage => pimgStage;

    // Called on terminal cards after the last executor and checkpoint. This must not
    // take the consent lock while the scheduler is held. Retain only small receipts.
    void ICoPipelineExecutor.ReleaseStage()
    {
        pimgStage = new();
        verifiedProfile = null;
        preparedProfile = null;
    }

    CoCommitBatch ICoPipelineExecutor.CommitBatch(string taskId, string edition, CoHxTarget[] targets,
        CancellationToken token, Action<CoStepProgress>? progress) =>
        pimgStage.Batch(CoWorkerImage.LocalPath(root), taskId, edition, targets, token, progress);

    private static bool IsVoiceArchive(CoHxTarget target) =>
        Path.GetFileNameWithoutExtension(target.RelativePath).ToLowerInvariant() is "voice" or "voices";

    async Task<CoTaskOutput> ICoPipelineExecutor.RunPipelineAsync(CoTaskCommand command, CoHxPlan plan, string source,
        CoHxTarget[] targets, long bytesLeft, int filesLeft, CancellationToken token)
    {
        bool extract = command.ToolId == CoHxPlan.Pipeline || command.VoicePackageId != null;
        CancellationTokenSource cancellation;
        lock (consentGate)
        {
            if (disposed || fixture || command.ToolId is not (CoHxPlan.Pipeline or CoHxPlan.Audit) ||
                !command.ValidExtractionOptions() || string.IsNullOrEmpty(command.TaskId) ||
                targets.Length == 0 || targets.Any(t => !plan.Packages.Contains(t.PackageId)) ||
                command.VoicePackageId is { } voice && !targets.Any(t => t.PackageId == voice) ||
                command.PackageId is { } package && !targets.Any(t => t.PackageId == package))
                return new(false, FailureCode: "out-of-scope");
            if (extract && grant == null) return new(false, FailureCode: "profile-consent-required");
            cancellation = extract ? CancellationTokenSource.CreateLinkedTokenSource(token, grant!.Token)
                : CancellationTokenSource.CreateLinkedTokenSource(token);
        }
        using (cancellation)
        {
            if (extract) await deriveSlot.WaitAsync(cancellation.Token).ConfigureAwait(false);
            try
            {
                return await Task.Run(() => Pipeline(command, plan, source, targets, bytesLeft, filesLeft,
                    cancellation.Token)).ConfigureAwait(false);
            }
            finally { if (extract) deriveSlot.Release(); }
        }
    }

    private CoTaskOutput Pipeline(CoTaskCommand cmd, CoHxPlan plan, string source, CoHxTarget[] targets,
        long bytes, int files, CancellationToken token)
    {
        var completed = new List<string>();
        CoHxExtractSummary? extraction = null, voices = null;
        CoHxComposeSummary? images = null;
        CoHxScriptVoiceSummary? audit = null;
        string current = cmd.ToolId == CoHxPlan.Pipeline ? CoHxPlan.Extract : CoHxPlan.Audit;

        long Written() => (extraction?.BytesWritten ?? 0) + (images?.BytesWritten ?? 0) + (voices?.BytesWritten ?? 0);
        int Count() => (extraction?.ExtractedCount ?? 0) + (images?.ComposedCount ?? 0) +
            (images?.ExportedLayerCount ?? 0) + (voices?.ExtractedCount ?? 0);
        bool CanContinue(CoTaskOutput step) => cmd.ToolId == CoHxPlan.Pipeline &&
            step.FailureCode == "adler-mismatch" && step.HxExtract is { OnlyAuthenticatedRejections: true } &&
            extraction is { ExtractedCount: > 0 } or { SkippedExistingCount: > 0 };
        CoTaskOutput Result(string? failure = null)
        {
            var batches = new[] { extraction, voices }.OfType<CoHxExtractSummary>().ToArray();
            var rejected = batches.SelectMany(b => b.Rejections).Take(CoHxExtractSummary.MaxRejections).ToArray();
            int failed = batches.Sum(b => b.FailedCount);
            // A later stop always wins, even when an earlier package had a recoverable member rejection.
            string status = failure ?? (failed == 0 && images?.Status != "partial" ? "verified" : "partial");
            return new(failure == null, Written(), Count(), cmd.CallId!, FailureCode: failure)
            {
                HxExtract = extraction ?? voices, HxCompose = images, HxScriptVoice = audit,
                HxPipeline = new(status, current, Written(), Count())
                {
                    CompletedStages = completed.ToArray(), VoiceExtraction = extraction == null ? null : voices,
                    CatalogPreview = failure == "ambiguous-catalog" ? images?.CatalogPreview : null,
                    RemainingStages = failure == "ambiguous-catalog" || images?.QuotaBlocked == true
                        ? cmd.VoicePackageId == null ? [CoHxPlan.Compose, CoHxPlan.Audit]
                            : [CoHxPlan.Compose, "voice-lookup", CoHxPlan.Audit]
                        : [],
                    FailedCount = failed, FailedMembers = rejected,
                    FailedMembersTruncated = batches.Sum(b => b.AuthenticatedRejections) > rejected.Length,
                    PartialPackages = batches.SelectMany(b => b.RejectedArchives)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                }
            };
        }
        CoHxReceipt[] Members() => pimgStage.Members(cmd.TaskId!, plan.EditionId, targets);
        try
        {
            token.ThrowIfCancellationRequested();
            string stage = CoWorkerImage.LocalPath(root);
            if (cmd.ToolId == CoHxPlan.Pipeline)
            {
                var packages = targets.Where(t => t.PackageId != cmd.VoicePackageId && !IsVoiceArchive(t) &&
                    (cmd.PackageId == null || t.PackageId == cmd.PackageId)).ToArray();
                if (packages.Length == 0) return Result("no-source-package");
                var command = new CoTaskCommand("invoke", cmd.TaskId, cmd.CallId, cmd.PackageId, CoHxPlan.Extract,
                    Scope: cmd.PackageId == null ? "edition" : "package", MaxMembers: cmd.MaxMembers)
                    { ReportProgress = cmd.ReportProgress };
                cmd.ReportProgress?.Invoke(new(current, cmd.PackageId, PackageCount: packages.Length));
                var step = Extract(command, plan, source, packages, bytes, files, token);
                extraction = step.HxExtract;
                if (!step.Success && !CanContinue(step)) return Result(step.FailureCode ?? "extraction-failed");
                token.ThrowIfCancellationRequested();
                completed.Add(current);

                current = CoHxPlan.Compose;
                if (Members().Any(r => r.Magic is "PIMG" or "PSB"))
                {
                    cmd.ReportProgress?.Invoke(new(current));
                    var compose = new CoTaskCommand("invoke", cmd.TaskId, cmd.CallId, ToolId: current,
                        Scope: "staged", MaxImages: cmd.MaxImages, ExportLayers: cmd.ExportLayers,
                        CgListPath: cmd.CgListPath, DiffMapPath: cmd.DiffMapPath) { ReportProgress = cmd.ReportProgress };
                    images = pimgStage.Compose(stage, plan.EditionId, targets, compose, bytes - Written(),
                        files - Count(), token, CompositionLimits);
                    if (images.Status is not ("verified" or "partial")) return Result(images.Status);
                    if (images.QuotaBlocked) return Result();
                    if (images.ContainerCount > 0) completed.Add(current);
                }
            }

            current = CoHxPlan.Audit;
            cmd.ReportProgress?.Invoke(new(current));
            var rows = Members();
            if (rows.Length == 0) return Result("no-verified-input");
            if (cmd.VoicePackageId is string id)
            {
                // Inspect the authenticated index once, never substitute the first N unidentified members.
                var refs = CoScriptVoiceStage.Audit(stage, rows, cmd.MaxScripts, 0, token, publish: false,
                    progress: cmd.ReportProgress);
                audit = refs.Summary;
                if (audit.Status != "verified") return Result(audit.Status);
                if (refs.VoiceStems.Length != 0)
                {
                    current = "voice-lookup";
                    cmd.ReportProgress?.Invoke(new(current, id, 1, 1));
                    var query = new CoTaskCommand("invoke", cmd.TaskId, cmd.CallId, id, CoHxPlan.Extract,
                        Scope: "package", MaxMembers: cmd.MaxVoices ?? CoTaskCommand.DefaultVoiceBatch)
                        { ReportProgress = cmd.ReportProgress };
                    var selection = Extract(query, plan, source, [targets.Single(t => t.PackageId == id)],
                        bytes - Written(), files - Count(), token, refs.VoiceStems, completeScripts: !refs.Summary.SampleLimited,
                        voiceMounts: refs.VoiceMounts);
                    voices = selection.HxExtract;
                    if (!selection.Success && !CanContinue(selection))
                        return Result(selection.FailureCode ?? "voice-extraction-failed");
                    token.ThrowIfCancellationRequested();
                    completed.Add(current);
                    rows = Members();
                }
            }

            current = CoHxPlan.Audit;
            cmd.ReportProgress?.Invoke(new(current));
            audit = pimgStage.Audit(stage, rows, cmd.MaxScripts, token, voices, cmd.ReportProgress).Summary;
            if (audit.Status != "verified") return Result(audit.Status);
            completed.Add(current);
            return Result();
        }
        catch (OperationCanceledException) { return Result("cancelled"); }
        catch (InvalidDataException ex)
        {
            return Result(ex.Message is "no-verified-input" or "input-changed" or "dialogue-limit" or
                "script-witness-mismatch" or "audit-limit" or "ambiguous-input" or "voice-limit" ? ex.Message : "invalid-staging");
        }
        catch (Exception) { return Result("pipeline-failed"); }
    }
}
