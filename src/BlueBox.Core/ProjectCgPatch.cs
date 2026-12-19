namespace BlueBox.Core;

public sealed record CoVerifiedPackage(string Archive, string ArchiveSha256, int[] Indexes);
public sealed record CoCgPatchOutput(string AssetId, string Sha256, string ContainerAssetId,
    string ContainerSha256, int[] OrderedLayerIds, bool ExplicitBase);

// These fields stay in the project header (and hence the normal patch snapshot).
// A patch never replaces the independently committed resume catalog.
internal static class ProjectCgPatch
{
    internal static CoHostEvidence MergeLedger(CoHostEvidence current, CoHostEvidence? prior,
        CoPackageLedger[] batch, CoHxReceipt[] members)
    {
        var known = (prior?.VerifiedPackages ?? []).ToDictionary(p => (p.Archive, p.ArchiveSha256));
        var ledger = (prior?.PackageLedger ?? []).ToDictionary(p => (p.Archive, p.ArchiveSha256));
        var verified = members.ToLookup(m => (m.Identity.Archive, m.Identity.ArchiveSha256), m => m.Identity.OuterIndex);
        const string executable = "executable-or-shortcut";
        foreach (var entry in batch)
        {
            var key = (entry.Archive, entry.ArchiveSha256);
            var ids = verified[key].ToHashSet();
            if (known.TryGetValue(key, out var previous)) ids.UnionWith(previous.Indexes);
            known[key] = new(entry.Archive, entry.ArchiveSha256, ids.Order().ToArray());
            if (!ledger.TryGetValue(key, out var old))
            {
                ledger.Add(key, entry);
                continue;
            }
            if (old.TargetCount != entry.TargetCount) throw new InvalidDataException("同一封包的成员总数不一致。");
            // Legacy headers have only a count. Keep that lower bound until enough
            // independently identified members have been verified, never add counts.
            int count = Math.Max(Math.Max(old.VerifiedCount, entry.VerifiedCount), ids.Count);
            var details = old.Details.Concat(entry.Details).GroupBy(d => d.OuterIndex)
                .Select(g => g.LastOrDefault(d => d.Reason == executable) ?? g.Last())
                .Where(d => d.Reason == executable || !ids.Contains(d.OuterIndex))
                .OrderBy(d => d.OuterIndex).ToArray();
            int excluded = details.Count(d => d.Reason == executable);
            int rejected = details.Length - excluded;
            if (count > entry.TargetCount - rejected || count < excluded)
                throw new InvalidDataException("封包新旧覆盖记录无法安全合并。");
            ledger[key] = entry with
            {
                VerifiedCount = count, RejectedCount = rejected, ExcludedExecutableCount = excluded,
                Details = details, Reasons = details.GroupBy(d => d.Reason).ToDictionary(g => g.Key, g => g.Count())
            };
        }
        return current with
        {
            PackageLedger = ledger.Values.ToArray(), LastPackageBatch = batch,
            VerifiedPackages = known.Values.ToArray()
        };
    }

    internal static CoHostEvidence Append(string root, CoHostEvidence current, CoHostEvidence? prior,
        CoCommitBatch batch, Dictionary<string, AssetRecord> published)
    {
        var images = batch.Images.Where(i => i.Kind == "composed" && published.ContainsKey(i.RelativePath)).ToArray();
        var proofs = new List<CoCgPatchOutput>(prior?.CgPatchOutputs ?? []);
        var coverage = current.CgCoverage;
        if (prior?.CgCoverage is { } original && images.Length != 0)
        {
            coverage = original with { UniqueImages = checked(original.UniqueImages + images.Length) };
            if (original.ResumeCatalogSha256 != null && ProjectCgResumeService.Stored(root, original) is { } stored)
            {
                var containers = stored.Containers.ToDictionary(c => c.AssetId, StringComparer.OrdinalIgnoreCase);
                foreach (var image in images)
                {
                    if (!containers.TryGetValue("extract/" + image.Source, out var container) ||
                        container.Sha256 != image.ContainerSha256 || image.StackLayerIds.Length == 0) continue;
                    var asset = published[image.RelativePath];
                    if (asset.Sha256 != image.FileSha256 || asset.Package != container.Package ||
                        asset.SourceBinding?.SourceSha256 != container.PackageSha256) continue;
                    proofs.Add(new(asset.Id, asset.Sha256, container.AssetId, container.Sha256,
                        image.StackLayerIds, image.ExplicitBaseVerified));
                }
                var active = Overlay(stored, proofs.ToArray());
                var pending = active.Plans.Where(p => p.OutputAssetId == null).ToArray();
                var catalogs = original.Catalogs.ToArray();
                int selected = Array.FindLastIndex(catalogs, c => !c.SingleOnly && c.CatalogSha256 == active.CatalogSha256);
                if (selected < 0) throw new InvalidDataException("未找到当前 CG 续合目录。");
                catalogs[selected] = catalogs[selected] with { RemainingPlans = pending.Length };
                coverage = coverage with
                {
                    RemainingPlans = pending.Length, Catalogs = catalogs,
                    EstimatedRemainingBytes = pending.Sum(p => p.EstimatedBytes)
                };
            }
        }
        return current with
        {
            CgCoverage = coverage, CgPatchOutputs = proofs.Count == 0 ? null : proofs.ToArray(),
            CgPatchBatches = batch.CgCoverage is { } page
                ? [.. prior?.CgPatchBatches ?? [], page] : prior?.CgPatchBatches
        };
    }

    // Only credit an output bound to this exact source and ordered stack. The planner
    // subsequently checks its managed path, digest, package, source and actual layers.
    internal static ProjectCgResumeCatalog Overlay(ProjectCgResumeCatalog catalog, CoCgPatchOutput[]? outputs)
    {
        if (outputs is not { Length: > 0 }) return catalog;
        var map = outputs.ToLookup(o => (o.ContainerAssetId, o.ContainerSha256, string.Join(",", o.OrderedLayerIds)));
        return catalog with
        {
            Plans = catalog.Plans.Select(plan =>
            {
                if (plan.OutputAssetId != null) return plan;
                var proof = map[(plan.ContainerAssetId, plan.ContainerSha256, string.Join(",", plan.OrderedLayerIds))]
                    .FirstOrDefault(o => !plan.ExplicitStack || o.ExplicitBase);
                return proof == null ? plan : plan with { OutputAssetId = proof.AssetId, OutputSha256 = proof.Sha256 };
            }).ToArray()
        };
    }
}
