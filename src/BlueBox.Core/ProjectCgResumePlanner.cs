using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

// Project-relative, data-only evidence. Never serialize file handles, physical paths or native task state.
internal sealed record ProjectCgResumeSource(string AssetId, string Sha256, long Bytes, string Package,
    string PackageSha256, string? LogicalName);

internal sealed record ProjectCgResumePlan([property: JsonPropertyName("catalogTag")] string Tag,
    string ContainerAssetId, string ContainerSha256, string Package, int[] OrderedLayerIds, string RenderVersion,
    int Width, int Height, bool ExplicitStack, long EstimatedBytes, string? OutputAssetId = null, string? OutputSha256 = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectCgAlias[]? EquivalentPlans { get; init; }
}

internal sealed record ProjectCgAlias(string Tag, string ContainerAssetId);

internal sealed record ProjectCgResumeCatalog(int SchemaVersion, string CatalogSha256, ProjectCgResumeSource DiffMap,
    ProjectCgResumeSource? CgList, ProjectCgResumeSource[] Containers, ProjectCgResumePlan[] Plans,
    int UnsupportedMultiContainerCount, int MappedMissingContainer, int InvalidStacks)
{
    // A previous CSV may have selected stacks no longer in the active queue.
    public ProjectCgResumePlan[] OtherCompleted { get; init; } = [];
}

internal static class ProjectCgResumePlanner
{
    private const string Version = "pimg-bgra-png-v1";
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static InvalidDataException Changed() => new("input-changed");
    private static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private sealed record Container(AssetRecord Asset, PimgContainer Model, string? LogicalName);

    private static ProjectCgResumeSource Source(AssetRecord a, string? name) =>
        new(a.Id, a.Sha256, a.StoredSize, a.Package, a.SourceBinding!.SourceSha256, name);

    // The document's RawPath is checked, never used as a grant. Re-open only inside this project's
    // managed raw tree and keep the same read handle from hashing through parsing or rendering.
    private static FileStream Open(ProjectSession project, AssetRecord asset, CancellationToken token, bool image = false)
    {
        token.ThrowIfCancellationRequested();
        bool patch = image && ExternalIntake.PatchIdOf(asset.Id) is { } id &&
            asset.Id == "ai_patch/" + id + "/" + asset.Name &&
            project.Document.CoExtraction?.Patches.Any(p => p.Id == id &&
                p.Provenance is { Agent: "BlueBox", Tool: "C-07", Note: "Host verified" }) == true;
        if ((!patch && asset.Id != asset.Name) || !asset.Name.StartsWith(image ? "composed/" : "extract/", StringComparison.Ordinal)
            || !Xp3HxNameResolver.IsSafePath(asset.Id) || !Xp3HxNameResolver.IsSafePath(asset.Package)
            || asset.StoredSize <= 0 || !Digest(asset.Sha256) || asset.SourceBinding is not { } binding
            || binding.Source != asset.Package || !Digest(binding.SourceSha256) || binding.Kind != (image ? "derived" : "member")
            || image && (asset.Kind != "image" || asset.ExternalMediaFormat != "png"
                || !asset.Id.EndsWith(".png", StringComparison.OrdinalIgnoreCase))) throw Changed();
        string path = SafeFiles.CheckProjectPath(project.Root, SafeFiles.Child(project.Root, "资源/" + asset.Id));
        if (!Path.IsPathFullyQualified(asset.RawPath) || !Names.Equals(Path.GetFullPath(asset.RawPath), path))
            throw Changed();
        var input = File.OpenRead(path);
        try
        {
            if (input.Length != asset.StoredSize || SafeFiles.HashStream(input, token) != asset.Sha256) throw Changed();
            input.Position = 0;
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    private static void Receipt(AssetRecord asset, CoHxReceipt row)
    {
        if (row.Status != "verified" || row.Bytes != asset.StoredSize || row.Sha256 != asset.Sha256
            || row.Identity.Archive != asset.Package || row.Identity.ArchiveSha256 != asset.SourceBinding?.SourceSha256
            || asset.Id != "extract/" + row.RelativePath) throw Changed();
    }

    // The store binds the complete sidecar SHA-256 in the host coverage. Even a bound plan is
    // never dispatched directly: reconstruct it from the selected CSVs and actual layer metadata.
    internal static ProjectCgResumeCatalog? Build(ProjectSession project, CoCommitBatch? batch,
        ProjectCgResumeCatalog? stored, CancellationToken token, Action<int, int>? verifying = null)
    {
        token.ThrowIfCancellationRequested();
        var origin = project.Document.CoExtraction;
        var coverage = batch?.CgCoverage ?? origin?.HostEvidence?.CgCoverage;
        if (coverage?.Catalogs.LastOrDefault(c => !c.SingleOnly && c.DiffMapPath != null) is not { } selected)
        {
            if (stored != null) throw Changed();
            return null;
        }
        if (batch == null && (origin is not { IntakeVerification: "host-verified",
                Provenance: { Agent: "BlueBox", Tool: "C-07" } } || stored == null && origin.Patches.Count != 0))
            throw new InvalidDataException("unverified-project");
        if (!Digest(selected.CatalogSha256) || stored != null &&
            (stored.SchemaVersion != 1 || stored.CatalogSha256 != selected.CatalogSha256)) throw Changed();

        var assets = new Dictionary<string, AssetRecord>(Names);
        foreach (var asset in project.Assets)
        {
            token.ThrowIfCancellationRequested();
            if (!assets.TryAdd(asset.Id, asset)) throw Changed();
        }
        AssetRecord Find(string id) => assets.TryGetValue(id, out var asset) ? asset : throw Changed();
        var members = batch?.Members.ToDictionary(m => "extract/" + m.RelativePath, Names);
        byte[] Csv(string? path, string? package, string? sha, out ProjectCgResumeSource result)
        {
            var asset = Find("extract/" + path);
            if (asset.Package != package || asset.Sha256 != sha || asset.StoredSize > KirikiriCgDiffCatalog.MaxBytes)
                throw Changed();
            if (members != null)
            {
                if (!members.TryGetValue(asset.Id, out var receipt)) throw Changed();
                Receipt(asset, receipt);
            }
            using var file = Open(project, asset, token);
            byte[] bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            result = Source(asset, path);
            return bytes;
        }
        var map = Csv(selected.DiffMapPath, selected.DiffMapPackage, selected.DiffMapSha256, out var diffMap);
        ProjectCgResumeSource? cgList = null;
        var list = selected.CgListPath == null ? null :
            Csv(selected.CgListPath, selected.CgListPackage, selected.CgListSha256, out cgList);
        if (stored != null && (stored.DiffMap != diffMap || stored.CgList != cgList)) throw Changed();

        bool legacy = batch == null && stored == null;
        var recorded = stored?.Containers.ToDictionary(c => c.AssetId, Names);
        var hostImages = members?.Values.Where(m => m.Magic is "PIMG" or "PSB").ToArray();
        var verifiedAliases = hostImages == null ? null : CoPimgStage.ResolveVerifiedAliases(hostImages,
            members![diffMap.AssetId], CoPimgStage.CatalogNames(KirikiriCgDiffCatalog.BaseFiles(map, token), token), token);
        var inputs = recorded != null ? recorded.Keys.Select(Find).ToArray() : hostImages != null
            ? hostImages.Select(m => assets.GetValueOrDefault("extract/" + m.RelativePath)).OfType<AssetRecord>().ToArray()
            : project.Assets.Where(a => a.Id.StartsWith("extract/", StringComparison.Ordinal)
                && (a.ExternalMediaFormat == "psb" || a.Id.EndsWith(".pimg", StringComparison.OrdinalIgnoreCase))).ToArray();
        var existing = legacy ? project.Assets.Where(a => a.Id.StartsWith("composed/", StringComparison.Ordinal)).ToArray() : [];
        int current = 0, total = inputs.Length + existing.Length + (stored?.Plans.Count(p => p.OutputAssetId != null) ?? 0)
            + (stored?.OtherCompleted.Length ?? 0) + (batch?.Images.Count(i => i.Kind == "composed") ?? 0);
        verifying?.Invoke(0, total);
        void Step() => verifying?.Invoke(++current, total);

        var containers = new Dictionary<string, Container>(Names);
        foreach (var asset in inputs.OrderBy(a => a.Id, Names))
        {
            token.ThrowIfCancellationRequested();
            string? logical;
            if (recorded != null)
            {
                var expected = recorded[asset.Id];
                logical = expected.LogicalName;
                if (asset.SourceBinding == null || expected != Source(asset, logical)) throw Changed();
            }
            else if (members != null)
            {
                var row = members[asset.Id];
                Receipt(asset, row);
                logical = verifiedAliases!.GetValueOrDefault(row.Identity)?.LogicalName;
                if (CoPimgStage.TrustedLogicalName(row))
                    logical = row.Collision ? row.OriginalResolvedPath : row.RelativePath;
            }
            else logical = LegacyName(asset);
            if (logical != null && !Xp3HxNameResolver.IsSafePath(logical)) throw Changed();
            using var input = Open(project, asset, token);
            try { containers.Add(asset.Id, new(asset, PsbPimgComposition.Read(input, token), logical)); }
            catch (InvalidDataException) when (recorded == null && !asset.Id.EndsWith(".pimg", StringComparison.OrdinalIgnoreCase))
            {
                // Generic PSBs also include scenarios and motion; they are not valid render inputs.
            }
            Step();
        }

        var completed = new Dictionary<string, ProjectCgResumePlan>();
        var duplicateOutputs = new List<ProjectCgResumePlan>();
        var outputIds = new HashSet<string>(Names);
        void Remember(ProjectCgResumePlan proof, AssetRecord asset)
        {
            if (!containers.TryGetValue(proof.ContainerAssetId, out var container) ||
                proof.OutputAssetId != asset.Id || proof.OutputSha256 != asset.Sha256 ||
                proof.ContainerSha256 != container.Asset.Sha256 || proof.Package != container.Asset.Package
                || proof.Width != container.Model.Width || proof.Height != container.Model.Height
                || proof.RenderVersion != Version || asset.Package != proof.Package ||
                asset.SourceBinding?.SourceSha256 != container.Asset.SourceBinding!.SourceSha256 ||
                !outputIds.Add(asset.Id)) throw Changed();
            using var file = Open(project, asset, token, image: true);
            if (!completed.TryAdd(Key(proof), proof)) duplicateOutputs.Add(proof);
            Step();
        }
        if (stored != null)
        {
            foreach (var plan in stored.Plans.Concat(stored.OtherCompleted))
            {
                token.ThrowIfCancellationRequested();
                if (plan.OutputAssetId != null) Remember(plan, Find(plan.OutputAssetId));
                else if (plan.OutputSha256 != null) throw Changed();
            }
        }
        else if (batch != null)
        {
            foreach (var image in batch.Images.Where(i => i.Kind == "composed"))
            {
                if (!containers.TryGetValue("extract/" + image.Source, out var input)
                    || image.ContainerSha256 != input.Asset.Sha256 || image.StackLayerIds.Length == 0) throw Changed();
                var output = Find(image.RelativePath);
                if (image.Bytes != output.StoredSize) throw Changed();
                Remember(new(image.CatalogTag ?? image.StackLayerNames.LastOrDefault() ?? "",
                    input.Asset.Id, input.Asset.Sha256, input.Asset.Package, image.StackLayerIds, Version,
                    input.Model.Width, input.Model.Height, image.ExplicitBaseVerified, image.Bytes,
                    image.RelativePath, image.FileSha256), output);
            }
        }
        else
        {
            if (existing.Length != 0) RecoverLegacy(project, containers, existing, map, Remember, token);
            RecoverCollisions(project, containers, map, diffMap, token);
        }

        var aliases = containers.Values.Where(c => c.LogicalName != null)
            .ToDictionary(c => c.Asset.Id, c => c.LogicalName!, Names);
        bool sameVersion = cgList == null || cgList.Package == diffMap.Package && cgList.PackageSha256 == diffMap.PackageSha256;
        var preferred = containers.Values.Where(c => sameVersion && c.Asset.Package == diffMap.Package &&
            c.Asset.SourceBinding!.SourceSha256 == diffMap.PackageSha256).Select(c => c.Asset.Id).ToHashSet(Names);
        var audit = KirikiriCgDiffCatalog.Audit(list, map,
            containers.Values.Select(c => (c.Asset.Id, true, c.Model)).ToArray(), token, aliases, preferred);
        var matches = audit.Details.Where(d => d.Plan != null).ToLookup(d => d.Container, Names);
        var plans = new List<ProjectCgResumePlan>();
        var keys = new Dictionary<string, int>();
        long average = completed.Count == 0 ? 0 : (long)completed.Values.Average(p => Find(p.OutputAssetId!).StoredSize);
        // The same bytes can occur in the original and patch. A selected CSV tag must win
        // over an identical unnamed native stack, even when the original sorts first.
        foreach (var item in containers.Values.OrderByDescending(c => matches.Contains(c.Asset.Id)))
        {
            token.ThrowIfCancellationRequested();
            var model = KirikiriCgDiffCatalog.Bind(item.Model, matches[item.Asset.Id]);
            foreach (var resolved in model.Plans)
            {
                if (resolved.Error != null) continue;
                var plan = Describe(item, resolved, average > 0 ? average : (long)model.Width * model.Height * 4);
                string key = Key(plan);
                if (!keys.TryAdd(key, plans.Count))
                {
                    int index = keys[key];
                    var first = plans[index];
                    plans[index] = first with
                    {
                        EquivalentPlans = [.. first.EquivalentPlans ?? [], new(plan.Tag, plan.ContainerAssetId)]
                    };
                    continue;
                }
                if (completed.Remove(key, out var done))
                {
                    plan = plan with { OutputAssetId = done.OutputAssetId, OutputSha256 = done.OutputSha256 };
                    // Equal digests in two archives represent identical layers. Keep the original
                    // output's provenance, not a second source selected by directory ordering.
                    if (done.ContainerAssetId != item.Asset.Id)
                        plan = plan with { ContainerAssetId = done.ContainerAssetId, Package = done.Package };
                }
                if (stored != null && (plans.Count >= stored.Plans.Length ||
                    !SamePlan(plan, stored.Plans[plans.Count]))) throw Changed();
                plans.Add(plan);
                CoIntakeLimits.CheckAssets(plans.Count);
            }
        }
        if (stored != null && (stored.Plans.Length != plans.Count ||
            stored.OtherCompleted.Length != completed.Count + duplicateOutputs.Count ||
            stored.UnsupportedMultiContainerCount != audit.Summary.UnsupportedMultiContainerCount ||
            stored.MappedMissingContainer != audit.Summary.MappedMissingContainer ||
            stored.InvalidStacks != audit.Summary.InvalidStacks)) throw Changed();
        if (containers.Count == 0 || plans.Count == 0) return null;
        return new(1, selected.CatalogSha256, diffMap, cgList,
            containers.Values.Select(c => Source(c.Asset, c.LogicalName)).ToArray(), plans.ToArray(),
            audit.Summary.UnsupportedMultiContainerCount, audit.Summary.MappedMissingContainer, audit.Summary.InvalidStacks)
        {
            OtherCompleted = [.. completed.Values, .. duplicateOutputs]
        };
    }

    private static string Key(ProjectCgResumePlan plan) =>
        plan.RenderVersion + "/" + plan.ContainerSha256 + "/" + string.Join(",", plan.OrderedLayerIds);

    private static bool SamePlan(ProjectCgResumePlan a, ProjectCgResumePlan b) =>
        a.Tag == b.Tag && a.ContainerAssetId == b.ContainerAssetId && a.ContainerSha256 == b.ContainerSha256 &&
        a.Package == b.Package && a.OrderedLayerIds.SequenceEqual(b.OrderedLayerIds) && a.RenderVersion == b.RenderVersion &&
        a.Width == b.Width && a.Height == b.Height && a.ExplicitStack == b.ExplicitStack &&
        a.OutputAssetId == b.OutputAssetId && a.OutputSha256 == b.OutputSha256;

    private static ProjectCgResumePlan Describe(Container c, PimgPlan plan, long bytes) =>
        new(plan.CatalogTag ?? plan.Target.Name, c.Asset.Id, c.Asset.Sha256, c.Asset.Package,
            plan.Stack.Select(l => l.LayerId).ToArray(), Version, c.Model.Width, c.Model.Height, plan.ExplicitStack, bytes);

    private static string? LegacyName(AssetRecord asset)
    {
        string path = asset.Id["extract/".Length..];
        string stem = Path.GetFileNameWithoutExtension(path);
        // Legacy captures have no original member identity. A generated filename is never
        // stripped to obtain a logical name and eight hash digits never confer an alias.
        if (stem.Contains("__idx", StringComparison.OrdinalIgnoreCase) ||
            stem.Length == 15 && stem[6] == '_' && stem[..6].All(char.IsAsciiDigit) && stem[7..].All(char.IsAsciiHexDigit))
            return null;
        return path;
    }

    // Legacy collisions without a completed image have lost their original identity. A
    // generated suffix can only nominate a sibling, never prove it. Require the selected
    // package and its verified CSV, an exact sibling asset and byte-identical full base.
    private static void RecoverCollisions(ProjectSession project, Dictionary<string, Container> containers,
        byte[] map, ProjectCgResumeSource source, CancellationToken token)
    {
        var candidates = containers.Values.Where(c => c.LogicalName == null && c.Asset.Package == source.Package &&
            c.Asset.SourceBinding!.SourceSha256 == source.PackageSha256 && c.Asset.Id.Contains("__idx", StringComparison.Ordinal))
            .ToArray();
        if (candidates.Length == 0) return;
        var names = CoPimgStage.CatalogNames(KirikiriCgDiffCatalog.BaseFiles(map, token), token).ToHashSet(Names);
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            string path = candidate.Asset.Id["extract/".Length..];
            int index = path.LastIndexOf("__idx", StringComparison.Ordinal);
            int dot = path.LastIndexOf('.');
            if (index < 1 || dot <= index + 5) continue;
            string logical = path[..index] + path[dot..];
            if (!names.Contains(logical) || !containers.TryGetValue("extract/" + logical, out var sibling) ||
                !Names.Equals(sibling.LogicalName, logical) || sibling.Asset.Package == source.Package) continue;
            string[] parts = path[(index + 5)..dot].Split('_');
            if (parts is not [var ordinal, var prefix] || ordinal.Length == 0 || !ordinal.All(char.IsAsciiDigit) ||
                prefix.Length != 8 || !(Xp3HxNameResolver.FileHash(logical, "").StartsWith(prefix, StringComparison.Ordinal) ||
                Xp3HxNameResolver.FileHash(logical, "xp3hnp").StartsWith(prefix, StringComparison.Ordinal))) continue;
            if (SameBase(sibling, candidate)) containers[candidate.Asset.Id] = candidate with { LogicalName = logical };
            else containers[sibling.Asset.Id] = sibling with { LogicalName = null }; // never silently fall back
        }

        bool SameBase(Container left, Container right)
        {
            if (left.Model.Width != right.Model.Width || left.Model.Height != right.Model.Height) return false;
            var layer = left.Model.Plans.FirstOrDefault(p => p is { Error: null, Stack.Length: 1 } &&
                p.Target.Opacity > 0 && p.Target.CoversCanvas(left.Model.Width, left.Model.Height))?.Target;
            if (layer?.Resource is not { } a) return false;
            var other = right.Model.Plans.FirstOrDefault(p => p is { Error: null, Stack.Length: 1 } &&
                p.Target.LayerId == layer.LayerId && p.Target.Name == layer.Name && p.Target.Opacity > 0 &&
                p.Target.CoversCanvas(right.Model.Width, right.Model.Height))?.Target;
            if (other?.Resource is not { } b || a.Length != b.Length || a.Length <= 0 || a.Format != b.Format) return false;
            using var x = Open(project, left.Asset, token);
            using var y = Open(project, right.Asset, token);
            x.Position = a.Offset;
            y.Position = b.Offset;
            byte[] first = new byte[65536], second = new byte[65536];
            int count;
            for (int remaining = a.Length; remaining > 0; remaining -= count)
            {
                token.ThrowIfCancellationRequested();
                count = Math.Min(first.Length, remaining);
                x.ReadExactly(first.AsSpan(0, count));
                y.ReadExactly(second.AsSpan(0, count));
                if (!first.AsSpan(0, count).SequenceEqual(second.AsSpan(0, count))) return false;
            }
            return true;
        }
    }

    private static void RecoverLegacy(ProjectSession project, Dictionary<string, Container> containers,
        AssetRecord[] images, byte[] map, Action<ProjectCgResumePlan, AssetRecord> remember, CancellationToken token)
    {
        // The legacy format did not store the stack. Directory and tag labels narrow the
        // search only. Require the actual ordered render to reproduce the entire signed-off PNG.
        var definitions = KirikiriCgDiffCatalog.Audit(null, map, [], token).Details
            .Where(d => d.Status == "mapped-missing-container").ToDictionary(d => d.Tag, Names);
        var lookup = containers.Values.ToLookup(c => (c.Asset.SourceBinding!.SourceSha256,
            Path.GetFileNameWithoutExtension(c.Asset.Id).ToUpperInvariant()));
        foreach (var group in images.GroupBy(i => (i.SourceBinding?.SourceSha256 ?? "",
                     Path.GetFileName(Path.GetDirectoryName(i.Id))?.ToUpperInvariant() ?? "")))
        {
            token.ThrowIfCancellationRequested();
            if (lookup[group.Key].Take(2).ToArray() is not [var item]) throw Changed();
            using var source = Open(project, item.Asset, token);
            string? logical = item.LogicalName;
            foreach (var image in group)
            {
                token.ThrowIfCancellationRequested();
                string tag = Path.GetFileNameWithoutExtension(image.Id);
                if (image.ExternalClassification?.Evidence is not { } evidence ||
                    !evidence.StartsWith("compose-pimg #", StringComparison.Ordinal) ||
                    !evidence.EndsWith(" sha256=" + image.Sha256, StringComparison.Ordinal)) throw Changed();
                PimgPlan? resolved = null;
                if (definitions.TryGetValue(tag, out var row))
                {
                    var plan = item.Model.ResolveStack(tag, row.LayerNames);
                    if (Matches(plan))
                    {
                        resolved = plan;
                        string name = row.BaseFile;
                        if (Path.GetExtension(name).Length == 0) name += ".pimg";
                        if (!Xp3HxNameResolver.IsSafePath(name) ||
                            logical != null && !Names.Equals(Path.GetFileNameWithoutExtension(logical),
                                Path.GetFileNameWithoutExtension(name))) throw Changed();
                        logical ??= name;
                    }
                }
                if (resolved == null)
                {
                    var native = item.Model.Select(tag);
                    if (native.Error != null || !Matches(native)) throw Changed();
                    resolved = native;
                }
                remember(Describe(item, resolved, image.StoredSize) with
                    { OutputAssetId = image.Id, OutputSha256 = image.Sha256 }, image);

                bool Matches(PimgPlan plan)
                {
                    var png = PsbPimgComposer.Render(source, item.Model, plan, token).Png;
                    return png.Length == image.StoredSize && Convert.ToHexString(SHA256.HashData(png)) == image.Sha256;
                }
            }
            containers[item.Asset.Id] = item with { LogicalName = logical };
        }
    }

    internal static byte[] Render(ProjectSession project, ProjectCgResumePlan plan, CancellationToken token)
    {
        using var renderer = OpenRenderer(project, plan, token);
        return renderer.Render(plan, token);
    }

    internal static Renderer OpenRenderer(ProjectSession project, ProjectCgResumePlan plan, CancellationToken token)
    {
        if (project.Assets.Where(a => a.Id == plan.ContainerAssetId).Take(2).ToArray() is not [var asset] ||
            asset.Sha256 != plan.ContainerSha256 || asset.Package != plan.Package) throw Changed();
        var input = Open(project, asset, token);
        try { return new(input, asset, PsbPimgComposition.Read(input, token)); }
        catch { input.Dispose(); throw; }
    }

    internal sealed class Renderer(FileStream input, AssetRecord asset, PimgContainer model) : IDisposable
    {
        public void Dispose() => input.Dispose();

        internal byte[] Render(ProjectCgResumePlan plan, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (asset.Id != plan.ContainerAssetId || asset.Sha256 != plan.ContainerSha256 || asset.Package != plan.Package ||
                plan.RenderVersion != Version || model.Width != plan.Width || model.Height != plan.Height ||
                plan.OrderedLayerIds.Length is 0 or > 32768) throw Changed();
            PimgPlan target;
            if (plan.ExplicitStack)
            {
                var names = model.Plans.Where(p => p.Error == null || p.Error == "partial-layer-without-base")
                    .ToDictionary(p => p.Target.LayerId, p => p.Target.Name);
                target = model.ResolveStack(plan.Tag, plan.OrderedLayerIds.Select(id =>
                    names.TryGetValue(id, out string? name) ? name : throw Changed()).ToArray());
            }
            else target = model.Select(null, plan.OrderedLayerIds[^1]);
            if (target.Error != null || target.ExplicitStack != plan.ExplicitStack ||
                !target.Stack.Select(l => l.LayerId).SequenceEqual(plan.OrderedLayerIds)) throw Changed();
            return PsbPimgComposer.Render(input, model, target, token).Png;
        }
    }
}
