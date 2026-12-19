using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace BlueBox.Core;

/// <summary>One per host. The live publication list, never a user-editable JSONL, grants read access.</summary>
internal sealed partial class CoPimgStage
{
    private readonly Dictionary<string, CoHxReceipt> inputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(CoHxMemberIdentity Id, string Kind, int Order), CoPimgOutput> outputs = [];
    private readonly HashSet<string> reserved = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> owners = new(StringComparer.OrdinalIgnoreCase);
    private sealed record Selection(string Task, string Edition, CoHxMemberIdentity? Map, CoHxMemberIdentity? List,
        CoCgCatalogCoverage? Catalog, int RemainingPlans, bool Single);
    // At most one summary per catalog selection, bounded by the host's call budget.
    private readonly List<Selection> selections = [];
    private readonly Dictionary<(string Task, string Edition), CoHxCatalogPreview> pendingCatalogs = [];
    private CoScriptVoiceResult? lastAudit;
    // One host per card. Never import codec proofs from the checkpoint or a project.
    private readonly CoScriptVoiceStage.AudioCache audioCache = new();
    private readonly CoScriptVoiceStage.VoiceNames voiceNames = new();

    internal void RememberVoiceNames(IGrouping<string, CoVoiceMatch>[] groups, Func<int, CoHxMemberIdentity> identity,
        CancellationToken token)
    {
        // A lookup can change binding even when every member was already extracted.
        completeVoices = null;
        lastAudit = null;
        voiceNames.Remember(groups, identity, token);
    }

    internal string[]? VoiceStems(string root, string taskId, string edition, CancellationToken token,
        Action<CoStepProgress>? progress = null) => VoiceStems(root, taskId, edition, token, out _, progress);

    internal string[]? VoiceStems(string root, string taskId, string edition, CancellationToken token,
        out string[] mounts,
        Action<CoStepProgress>? progress = null)
    {
        mounts = [];
        var rows = inputs.Values.Where(r => owners.GetValueOrDefault(r.RelativePath) == taskId &&
            r.Identity.EditionId == edition).ToArray();
        if (!rows.Any(r => r.Magic == "PSB" || Path.GetExtension(r.RelativePath).ToLowerInvariant()
            is ".scn" or ".ks" or ".psb")) return null;
        var audit = CoScriptVoiceStage.Audit(root, rows, null, 0, token, publish: false, progress: progress);
        if (audit.Summary.Status != "verified") throw new InvalidDataException(audit.Summary.Status);
        mounts = audit.VoiceMounts;
        return audit.ScriptPaths.Length == 0 ? null : audit.VoiceStems;
    }

    internal CoHxReceipt[] Members(string taskId, string edition, CoHxTarget[] targets)
    {
        var scope = targets.Select(t => (t.RelativePath.Replace('\\', '/'), t.Sha256)).ToHashSet();
        return inputs.Values.Where(r => owners.GetValueOrDefault(r.RelativePath) == taskId &&
            r.Identity.EditionId == edition && scope.Contains((r.Identity.Archive, r.Identity.ArchiveSha256))).ToArray();
    }

    internal CoScriptVoiceResult Audit(string root, CoHxReceipt[] rows, int? scripts, CancellationToken token,
        CoHxExtractSummary? voices = null, Action<CoStepProgress>? progress = null)
    {
        lastAudit = null;
        var result = CoScriptVoiceStage.Audit(root, rows, scripts, null, token, cache: audioCache, lookup: voices,
            voiceNames: voiceNames, progress: progress);
        if (!result.Summary.SampleLimited) lastAudit = result;
        return result;
    }

    internal CoCommitBatch Batch(string root, string taskId, string edition, CoHxTarget[] targets, CancellationToken token,
        Action<CoStepProgress>? progress = null)
    {
        var snapshot = Snapshot(taskId, edition, targets);
        var rows = snapshot.Members;
        if (rows.Length == 0) throw new InvalidDataException("no-verified-input");
        var audit = lastAudit ?? CoScriptVoiceStage.Audit(root, rows, null, null, token, publish: false, cache: audioCache,
            voiceNames: voiceNames, progress: progress);
        if (audit.Summary.Status != "verified") throw new InvalidDataException(audit.Summary.Status);
        return snapshot with { Audit = audit };
    }

    internal CoScriptVoiceStage.VoiceNames NamesForCheckpoint => voiceNames;

    // Step checkpoints must not perform an extra full script / audio audit or grant a sampled set.
    internal CoCommitBatch Snapshot(string taskId, string edition, CoHxTarget[] targets)
    {
        var rows = Members(taskId, edition, targets);
        var ids = rows.Select(r => r.Identity).ToHashSet();
        var images = outputs.Where(pair => ids.Contains(pair.Key.Id)).Select(pair => pair.Value).ToArray();
        var selected = selections.Where(s => s.Task == taskId && s.Edition == edition &&
            (s.Map == null || ids.Contains(s.Map)) && (s.List == null || ids.Contains(s.List))).ToArray();
        int count = images.Count(i => i.Kind == "composed");
        var pending = pendingCatalogs.GetValueOrDefault((taskId, edition));
        if (selected.Any(s => !s.Single) || pending != null && pending.Candidates.Any(c =>
                !inputs.TryGetValue(c.RelativePath, out var row) || row.Sha256 != c.Sha256 || !ids.Contains(row.Identity)))
            pending = null;
        return new(rows, images, lastAudit)
        {
            PackageLedger = Ledger(taskId, edition, targets, rows),
            CgCoverage = count == 0 && selected.Length == 0 && pending == null ? null : new(count,
                images.Count(i => i.CrossCatalogReused), selected.LastOrDefault(s => !s.Single)?.RemainingPlans ?? 0,
                selected.Select(s => s.Catalog).OfType<CoCgCatalogCoverage>().ToArray()) { PendingSelection = pending }
        };
    }

    internal void Remember(CoHxReceipt row)
    {
        if (row.Status == "verified")
        {
            completeVoices = null;
            inputs[row.RelativePath] = row;
        }
    }

    internal CoHxComposeSummary Compose(string root, string edition, CoHxTarget[] targets, CoTaskCommand command,
        long bytesLeft, int filesLeft, CancellationToken token, CoPimgLimits? limits = null)
    {
        var scope = targets.Select(t => (t.RelativePath.Replace('\\', '/'), t.Sha256)).ToHashSet();
        var authorized = inputs.Values.Where(r => r.Identity.EditionId == edition &&
            (!owners.TryGetValue(r.RelativePath, out var owner) || owner == command.TaskId) &&
            scope.Contains((r.Identity.Archive, r.Identity.ArchiveSha256))).ToArray();
        var summary = new Run(this, root, command, bytesLeft, filesLeft, token, limits ?? new()).Execute(authorized, targets);
        if (command.TaskId is { } task && command.Scope != "single")
        {
            if (summary.SelectionRequired && summary.CatalogPreview is { } preview)
                pendingCatalogs[(task, edition)] = preview;
            else if (summary.CatalogSha256 != null && summary.Status is "verified" or "partial")
                pendingCatalogs.Remove((task, edition));
        }
        return summary;
    }

    private sealed partial class Run(CoPimgStage stage, string root, CoTaskCommand command, long bytesLeft,
        int filesLeft, CancellationToken token, CoPimgLimits limits)
    {
        private readonly CoHxComposeSummary summary = command.Scope == "catalog"
            ? new() { Manifest = "", Summary = "" } : new();
        private FileStream? log;
        private CoHxReceipt? mapSource, listSource;
        private readonly Dictionary<(string Archive, string Sha256), CoStepProgress> progress = [];
        private CoStepProgress? lastProgress;
        private int totalPlans;
        private long measuredImageBytes;

        private bool SelectedContainer(CoHxReceipt row)
        {
            if (row.Magic is not ("PSB" or "PIMG")) return false;
            if (command.ContainerPath is not { } name || Same(row.RelativePath, name)) return true;
            if (stage.resolvedAliases.TryGetValue(row.Identity, out var alias) && Same(alias.LogicalName, name))
                return true;
            // A tag on an explicit map can select the colliding logical original. Keep every
            // candidate until Audit checks the source package and the complete ordered stack.
            return command.DiffName != null && command.DiffMapPath != null && row.Collision &&
                Same(row.OriginalResolvedPath, name) && TrustedLogicalName(row);
        }

        private void StartProgress(CoHxReceipt[] authorized, CoHxTarget[] targets)
        {
            if (command.ReportProgress == null) return;
            lastProgress = new(CoHxPlan.Compose);
            command.ReportProgress(lastProgress with { LastProgressAtUtc = DateTimeOffset.UtcNow });
            // Ordinals reflect first appearance in this queue, not all packages on the card.
            var queue = command.Scope == "catalog"
                ? authorized.Where(SelectedCatalog).Take(MaxCatalogs)
                : authorized.Where(SelectedContainer);
            var packages = queue.Select(r => (r.Identity.Archive, r.Identity.ArchiveSha256)).Distinct().ToArray();
            var ids = targets.ToLookup(t => (t.RelativePath.Replace('\\', '/'), t.Sha256), t => t.PackageId);
            for (int i = 0; i < packages.Length; i++)
                if (ids[packages[i]].Distinct().Take(2).ToArray() is [var id])
                    progress[packages[i]] = new(CoHxPlan.Compose, id, i + 1, packages.Length);
        }

        // Count input members examined once. Rendering may revisit a container for many plans.
        private void Report(CoHxReceipt row, bool examined = false)
        {
            if (command.ReportProgress == null) return;
            var key = (row.Identity.Archive, row.Identity.ArchiveSha256);
            if (!progress.TryGetValue(key, out var current)) current = new(CoHxPlan.Compose);
            else if (examined) progress[key] = current = current with { ProcessedMembers = current.ProcessedMembers + 1 };
            current = current with
            {
                CompletedItems = summary.CompletedPlans, TotalItems = totalPlans,
                NewlyProduced = summary.ComposedCount, ReusedItems = summary.SkippedExistingCount,
                WrittenBytes = summary.BytesWritten, UniqueImages = summary.UniqueImages,
                CrossCatalogReused = summary.CrossCatalogReused, RemainingPlans = summary.RemainingPlans,
                EstimatedRemainingBytes = summary.EstimatedRemainingBytes
            };
            if (lastProgress == current) return;
            lastProgress = current;
            command.ReportProgress(current with { LastProgressAtUtc = DateTimeOffset.UtcNow });
        }

        private string Checked(string relative)
        {
            if (!Xp3HxNameResolver.IsSafePath(relative)) throw new HxExtractionError("unsafe-path");
            try { return SafeFiles.CheckProjectPath(root, SafeFiles.Child(root, relative)); }
            catch (InvalidDataException) { throw new HxExtractionError("unsafe-path"); }
        }

        private FileStream Open(CoHxReceipt row)
        {
            long started = Stopwatch.GetTimestamp();
            var file = File.OpenRead(Checked("extract/" + row.RelativePath));
            try
            {
                if (file.Length != row.Bytes || SafeFiles.HashStream(file, token) != row.Sha256)
                    throw new HxExtractionError("input-changed");
                file.Position = 0;
                if (row.Magic is "PIMG" or "PSB")
                    limits.ContainerVerified?.Invoke(row.Bytes, Stopwatch.GetElapsedTime(started));
                return file;
            }
            catch { file.Dispose(); throw; }
        }

        private static string? Reason(Exception e) => e switch
        {
            HxExtractionError err => err.Message,
            OperationCanceledException => "cancelled",
            InvalidDataException err when err.Message is "missing-base" or "missing-resource" or "cyclic-diff" or
                "ambiguous-layer" or "missing-layer" or "invalid-geometry" or "unsupported-layer-type" or
                "partial-layer-without-base" or "conflicting-layer-stack" or "diff-plan-limit" or
                "decode-failed" or "empty-canvas" or "not-pimg" => err.Message,
            InvalidDataException or OverflowException or ArgumentException or IndexOutOfRangeException => "decode-failed",
            IOException or UnauthorizedAccessException or JsonException or CryptographicException => "io-error",
            _ => null
        };

        private void Failure(string code)
        {
            if (code == "decode-failed") summary.DecodeFailed++;
            else if (code is "missing-base" or "missing-resource" or "cyclic-diff" or "ambiguous-layer" or
                "missing-layer" or "invalid-geometry" or "unsupported-layer-type" or "partial-layer-without-base" or
                "conflicting-layer-stack" or "empty-canvas") summary.UncomposableCount++;
            summary.Status = code;
            summary.UnresolvedCount++;
            summary.UnresolvedReasons[code] = summary.UnresolvedReasons.GetValueOrDefault(code) + 1;
        }

        private void Record(string kind, object data)
        {
            JsonSerializer.Serialize(log!, new { command.CallId, kind, data }, CoTaskWire.Json);
            log!.WriteByte((byte)'\n');
        }

        internal CoHxComposeSummary Execute(CoHxReceipt[] authorized, CoHxTarget[] targets)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (authorized.Length == 0) throw new HxExtractionError("no-verified-input");
                var ids = authorized.Select(r => r.Identity).ToHashSet();
                summary.UniqueImages = stage.outputs.Count(o => o.Value.Kind == "composed" && ids.Contains(o.Key.Id));
                if (command.Scope != "catalog")
                    stage.RefreshAliases(root, authorized[0].Identity.EditionId, command.TaskId, token,
                        command.DiffMapPath, authorized);
                StartProgress(authorized, targets);
                summary.CatalogPreview = PreviewCatalogs(authorized);
                if (command.Scope == "catalog")
                {
                    if (summary.CatalogPreview is { Truncated: true } or { RejectedCount: > 0 })
                        summary.Status = "partial";
                    return summary;
                }
                // Never open an existing link for writing. Replace the journal on the same volume.
                AtomicFile(summary.Manifest, File.Exists(Checked(summary.Manifest)), output =>
                {
                    if (File.Exists(Checked(summary.Manifest)))
                    {
                        using var old = File.OpenRead(Checked(summary.Manifest));
                        if (old.Length > 256L << 20) throw new HxExtractionError("journal-limit");
                        old.CopyTo(output);
                    }
                    log = output;
                    try { Process(authorized); }
                    catch (Exception e) when (Reason(e) is string reason) { Failure(reason); }
                    Record("summary", summary);
                });
                AtomicFile(summary.Summary, File.Exists(Checked(summary.Summary)),
                    output => JsonSerializer.Serialize(output, summary, CoTaskWire.Json));
            }
            catch (Exception e) when (Reason(e) is string reason) { Failure(reason); }
            return summary;
        }

        private void Process(CoHxReceipt[] authorized)
        {
            // The metadata pass, raw layer export and all render plans use the same read-only
            // handle. A catalog may refer to multiple containers, so keep them pinned through binding.
            var entries = new List<CoPimgEntry>();
            try { Process(authorized, entries); }
            finally { foreach (var entry in entries) entry.Input.Dispose(); }
        }

        private void Process(CoHxReceipt[] authorized, List<CoPimgEntry> entries)
        {
            foreach (var row in authorized)
            {
                token.ThrowIfCancellationRequested();
                if (!SelectedContainer(row)) continue;
                Report(row);
                var file = Open(row);
                PimgContainer container;
                bool retained = false;
                try
                {
                    container = PsbPimgComposition.Read(file, token);
                    entries.Add(new(row, container, file));
                    retained = true;
                }
                catch (Exception e) when (Reason(e) is "not-pimg" or "decode-failed")
                {
                    // A valid PSB root without PIMG layers (including motion) is not a failed CG.
                    // Compiled scenarios may lack a resource index, so check them only on fallback.
                    if (Reason(e) == "not-pimg" || PsbScenario.IsVerifiedScript(file, token))
                    {
                        summary.NonPimgContainerCount++;
                        Record("non-pimg", new { row.RelativePath, row.Sha256 });
                        if (command.Scope == "single") throw new HxExtractionError("not-pimg");
                    }
                    else
                    {
                        Failure("decode-failed");
                        Record("container", new { row.RelativePath, row.Sha256, error = "decode-failed" });
                    }
                    Report(row, examined: true);
                    continue;
                }
                finally { if (!retained) file.Dispose(); }
                summary.ContainerCount++;
                Report(row, examined: true);
                summary.LayerCount += container.Layers.Length;
                var resolvedAlias = stage.resolvedAliases.GetValueOrDefault(row.Identity);
                if (resolvedAlias != null) summary.ResolvedAliasCount++;
                Record("container", new { row.RelativePath, row.Identity, row.Sha256, resolvedAlias, container.Width, container.Height });
                foreach (var layer in container.Layers)
                {
                    token.ThrowIfCancellationRequested();
                    Record("layer", new { row.RelativePath, layer });
                }
            }
            if (entries.Count == 0)
            {
                if (summary.UnresolvedCount == 0 && summary.NonPimgContainerCount == 0)
                    throw new HxExtractionError("no-verified-input");
                return;
            }
            var details = Audit(authorized, entries);
            if (command.Scope == "single" && entries.Count > 1)
            {
                // A logical name may also be the original's physical filename. Resolve the tag
                // before exporting layers so only the exact selected container can be published.
                var match = details.FirstOrDefault(d => command.DiffName != null && Same(d.Tag, command.DiffName));
                if (match?.Plan == null) throw new HxExtractionError(match?.Status ?? "ambiguous-container");
                entries = [entries.Single(e => Same(e.Receipt.RelativePath, match.Container))];
                summary.ContainerCount = 1;
                summary.LayerCount = entries[0].Container.Layers.Length;
            }
            var matches = details.Where(d => d.Plan != null).ToLookup(d => d.Container, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < entries.Count; i++)
            {
                string path = entries[i].Receipt.RelativePath;
                var entry = entries[i] = entries[i] with
                {
                    Container = KirikiriCgDiffCatalog.Bind(entries[i].Container, matches[path])
                };
                summary.DiffPlanCount += entry.Container.Plans.Length;
                foreach (var plan in entry.Container.Plans)
                {
                    token.ThrowIfCancellationRequested();
                    Record("plan", new { entry.Receipt.RelativePath, plan.Target.LayerId, plan.AmbiguousName, plan.Error,
                        plan.CatalogTag, stack = plan.Stack.Select(s => s.LayerId), names = plan.Stack.Select(s => s.Name) });
                }
            }
            if (command.ExportLayers == true)
                foreach (var entry in entries)
                {
                    Report(entry.Receipt);
                    foreach (var layer in entry.Container.Layers)
                    {
                        token.ThrowIfCancellationRequested();
                        if (layer.Resource != null) Export(entry.Input, entry, layer);
                    }
                }

            try { ComposePlans(entries, details); }
            finally { RememberSelection(entries[0].Receipt.Identity.EditionId); }
            // Missing bases reject individual orphan patches. Keep those rejections visible
            // without blocking later script/voice stages when this batch has usable images.
            if (command.Scope == "staged" && summary.UnresolvedCount > 0 &&
                (summary.ComposedCount > 0 || summary.SkippedExistingCount > 0) &&
                summary.UnresolvedReasons.Keys.All(reason => reason is "partial-layer-without-base" or "missing-base"))
                summary.Status = "partial";
        }

        private static string StackKey(PimgPlan plan) =>
            string.Join(",", plan.Stack.Select(l => l.LayerId.ToString(CultureInfo.InvariantCulture)));

        private void RememberSelection(string edition)
        {
            if (command.TaskId is not { } task) return;
            bool single = command.Scope == "single";
            var prior = stage.selections.Find(s => s.Task == task && s.Edition == edition &&
                s.Catalog?.CatalogSha256 == summary.CatalogSha256);
            // A single-image probe must never reset a partially completed full queue.
            if (single && (summary.CompletedPlans == 0 || prior is { Single: false })) return;
            if (prior != null) stage.selections.Remove(prior);
            var catalog = summary.CatalogSha256 == null ? null : new CoCgCatalogCoverage(summary.CatalogSha256,
                mapSource?.RelativePath, mapSource?.Identity.Archive, listSource?.RelativePath, listSource?.Identity.Archive,
                summary.SkippedExistingCount, summary.RemainingPlans)
            {
                CgListSha256 = listSource?.Sha256, DiffMapSha256 = mapSource?.Sha256, SingleOnly = single
            };
            stage.selections.Add(new(task, edition, mapSource?.Identity, listSource?.Identity, catalog,
                summary.RemainingPlans, single));
        }

        // The verified container digest binds all layer geometry, pixels, opacity and blend modes.
        // The CSV selects a stack; its filename, labels and unrelated rows do not affect the pixels.
        private static string PlanId(CoPimgEntry entry, PimgPlan plan) =>
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                renderer = "pimg-bgra-png-v1", entry.Receipt.Identity, entry.Receipt.Sha256,
                entry.Container.Width, entry.Container.Height, stack = StackKey(plan)
            })));

        private void ComposePlans(List<CoPimgEntry> entries, CgCatalogDetail[] details)
        {
            totalPlans = command.Scope == "single" ? 1 :
                entries.Sum(entry => entry.Container.Plans.Count(plan => plan.Error == null));
            summary.RemainingPlans = totalPlans;
            var pending = new List<PendingImage>();
            if (command.Scope == "single")
            {
                var entry = entries.Single();
                var model = entry.Container;
                // A tag may be an alias for a stack already emitted under a different tag.
                if (command.DiffName is string tag && details.FirstOrDefault(d => Same(d.Tag, tag) &&
                    d.Status != "unmapped-tag") is { } match)
                {
                    if (match.Plan == null) throw new HxExtractionError(match.Status);
                    Queue(entry, match.Plan, pending);
                    Render(pending);
                    return;
                }
                var plan = command.DiffName != null || command.LayerId != null
                    ? model.Select(command.DiffName, command.LayerId)
                    : model.Plans.FirstOrDefault(p => p.Error == null) ??
                      model.Plans.FirstOrDefault() ?? throw new InvalidDataException("missing-layer");
                Queue(entry, plan, pending);
                Render(pending);
                return;
            }

            // Report unresolved targets even when a small sample limit would have hidden them.
            // Interleave containers, sampling explicitly related bases and variants before unrelated singles.
            var queues = entries.Select(entry =>
            {
                var plans = entry.Container.Plans;
                var bases = plans.Where(p => p.CatalogTag != null && p.Stack.Length > 1)
                    .Select(p => p.Stack[0].Order).ToHashSet();
                var related = new List<PimgPlan>();
                var other = new List<PimgPlan>();
                foreach (var plan in plans)
                {
                    if (plan.Error != null) Queue(entry, plan, pending);
                    else if (command.MaxImages != null && bases.Contains(plan.Stack[0].Order)) related.Add(plan);
                    else other.Add(plan);
                }
                return (entry, related, other);
            }).ToArray();
            foreach (bool priority in new[] { true, false })
            {
                var active = queues.Select(q => (q.entry, plans: priority ? q.related : q.other))
                    .Where(q => q.plans.Count != 0).ToList();
                for (int i = 0; active.Count != 0; i++)
                {
                    foreach (var q in active)
                        Queue(q.entry, q.plans[i], pending);
                    active.RemoveAll(q => q.plans.Count == i + 1);
                }
            }
            Render(pending);
        }

        private void Render(List<PendingImage> pending)
        {
            summary.RemainingPlans = pending.Count;
            int limit = command.MaxImages ?? int.MaxValue;
            int offset = 0;
            while (offset < pending.Count && summary.ComposedCount < limit)
            {
                // Select fairly across containers before grouping. A rendering rejection does
                // not spend a slot. Refill the page from the next pending plans in that case.
                int count = Math.Min(pending.Count - offset, limit - summary.ComposedCount);
                foreach (var group in pending.GetRange(offset, count).GroupBy(p => p.Entry))
                foreach (var image in group)
                {
                    Report(image.Entry.Receipt);
                    ComposeOne(image);
                    if (summary.QuotaBlocked) { Report(image.Entry.Receipt); return; }
                    summary.RemainingPlans--;
                    EstimateRemaining();
                    Report(image.Entry.Receipt);
                }
                offset += count;
            }
            if (summary.RemainingPlans == 0) return;
            summary.SampleLimited = true;
            summary.EstimatedRemainingBytes = EstimateImageBytes() * summary.RemainingPlans;
            if (summary.BytesWritten >= bytesLeft) BlockQuota(EstimateImageBytes());
        }

        // Use actual PNG sizes, including verified reuse. Raw layer exports do not predict PNG sizes.
        private long EstimateImageBytes() => Math.Max(1, measuredImageBytes / Math.Max(1, summary.CompletedPlans));

        private void EstimateRemaining() => summary.EstimatedRemainingBytes =
            summary.CompletedPlans == 0 ? 0 : EstimateImageBytes() * summary.RemainingPlans;

        private void BlockQuota(long nextImageBytes)
        {
            summary.QuotaBlocked = true;
            summary.SampleLimited = true;
            if (summary.Status == "verified") summary.Status = "partial";
            long typical = summary.CompletedPlans == 0 ? nextImageBytes : EstimateImageBytes();
            summary.EstimatedRemainingBytes = nextImageBytes + typical * (summary.RemainingPlans - 1);
        }

        private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

        private CgCatalogDetail[] Audit(CoHxReceipt[] sources, List<CoPimgEntry> entries)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[]? ReadCsv(string? requested, string basename, out CoHxReceipt? selected)
            {
                selected = null;
                var rows = sources.Where(r => requested != null ? Same(requested, r.RelativePath) :
                    r.NameSource is "hx-names" or "candidate-hash" or "outer-plain" &&
                    Same(Path.GetFileName(r.OriginalResolvedPath.Length > 0 ? r.OriginalResolvedPath : r.RelativePath),
                        basename)).Take(2).ToArray();
                if (rows.Length > 1) throw new HxExtractionError("ambiguous-catalog");
                if (rows.Length == 0)
                {
                    if (requested != null) throw new HxExtractionError("no-verified-input");
                    hash.AppendData("0"u8);
                    return null;
                }
                using var file = Open(rows[0]);
                if (file.Length > KirikiriCgDiffCatalog.MaxBytes) throw new HxExtractionError("invalid-catalog");
                byte[] bytes = new byte[(int)file.Length];
                file.ReadExactly(bytes);
                hash.AppendData("1"u8);
                hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(rows[0].Identity));
                hash.AppendData(Convert.FromHexString(rows[0].Sha256));
                selected = rows[0];
                Record("catalog-source", new { basename, selected.Identity.Archive, selected.RelativePath, selected.Sha256 });
                return bytes;
            }
            byte[]? cg = ReadCsv(command.CgListPath, "cglist.csv", out listSource);
            byte[]? map = ReadCsv(command.DiffMapPath, "imagediffmap.csv", out mapSource);
            if (cg == null && map == null) return [];
            summary.CatalogSha256 = Convert.ToHexString(hash.GetHashAndReset());
            CgCatalogResult audit;
            try
            {
                var aliases = entries.Where(e => stage.resolvedAliases.ContainsKey(e.Receipt.Identity))
                    .ToDictionary(e => e.Receipt.RelativePath, e => stage.resolvedAliases[e.Receipt.Identity].LogicalName,
                        StringComparer.OrdinalIgnoreCase);
                // The suffix allocated by the extractor is never parsed as a name. A verified
                // collision receipt retains the authoritative original, including the directory.
                var preferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var selected = command.DiffMapPath != null && mapSource != null && TrustedCatalog(mapSource) &&
                    (listSource == null || listSource.Identity.Archive == mapSource.Identity.Archive &&
                        listSource.Identity.ArchiveSha256 == mapSource.Identity.ArchiveSha256) ? mapSource.Identity : null;
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    var row = entry.Receipt;
                    bool sameSource = selected != null && row.Identity.Archive == selected.Archive &&
                        row.Identity.ArchiveSha256 == selected.ArchiveSha256;
                    if (!(row.Collision || sameSource) || !TrustedLogicalName(row)) continue;
                    if (row.Collision) aliases[row.RelativePath] = row.OriginalResolvedPath;
                    if (sameSource) preferred.Add(row.RelativePath);
                }
                audit = KirikiriCgDiffCatalog.Audit(cg, map, entries.Select(e =>
                    (e.Receipt.RelativePath, e.Receipt.Collision ||
                        e.Receipt.NameSource is not ("candidate-hash" or "outer-plain" or "hx-names"),
                        e.Container)).ToArray(), token, aliases, preferred);
            }
            catch (InvalidDataException) { throw new HxExtractionError("invalid-catalog"); }
            summary.CatalogAudit = audit.Summary;
            Record("catalog-format", audit.Format);
            foreach (var row in audit.Definitions)
            {
                token.ThrowIfCancellationRequested();
                Record("catalog-definition", row);
            }
            foreach (var detail in audit.Details)
            {
                token.ThrowIfCancellationRequested();
                Record("catalog", detail);
            }
            return audit.Details;
        }
    }
}
