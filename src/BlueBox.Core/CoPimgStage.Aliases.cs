namespace BlueBox.Core;

// Only the display / matching name changes. Every read, receipt, plan and output keeps the physical identity.
internal sealed record CoPimgAlias(string LogicalName, string SourcePath, string SourceSha256);

internal sealed partial class CoPimgStage
{
    private Dictionary<CoHxMemberIdentity, CoPimgAlias> resolvedAliases = [];

    internal CoPimgAlias? AliasForCheckpoint(CoHxMemberIdentity id) => resolvedAliases.GetValueOrDefault(id);

    internal void RefreshAliases(string root, string edition, string? taskId, CancellationToken token,
        string? requestedMap = null, CoHxReceipt[]? scope = null)
    {
        resolvedAliases.Clear();
        if (string.IsNullOrEmpty(taskId)) return;
        var rows = (scope ?? inputs.Values.ToArray()).Where(row => row.Identity.EditionId == edition &&
            owners.GetValueOrDefault(row.RelativePath) == taskId).ToArray();
        resolvedAliases = ResolveAliases(root, rows, requestedMap, token);
    }

    // Called with the live, authorized set or a verified host checkpoint. Never use journal text as a grant.
    internal static Dictionary<CoHxMemberIdentity, CoPimgAlias> ResolveAliases(string root, CoHxReceipt[] rows,
        string? requestedMap, CancellationToken token)
    {
        var result = new Dictionary<CoHxMemberIdentity, CoPimgAlias>();
        var images = rows.Where(r => r.Magic is "PSB" or "PIMG" && r.Status == "verified").ToArray();
        if (!images.Any(i => i.NameSource == "anonymous")) return result;

        var maps = rows.Where(r => CatalogKind(r) == "imagediffmap" &&
            (requestedMap == null || r.RelativePath.Equals(requestedMap, StringComparison.OrdinalIgnoreCase)))
            .Take(2).ToArray();
        if (maps is not [var map] || !TrustedCatalog(map)) return result;
        return ResolveVerifiedAliases(images, map, ReadCandidates(root, map, token), token);
    }

    // Project intake supplies candidates from the verified project copy, never a staging path.
    internal static Dictionary<CoHxMemberIdentity, CoPimgAlias> ResolveVerifiedAliases(CoHxReceipt[] images,
        CoHxReceipt map, IEnumerable<string> candidates, CancellationToken token)
    {
        var result = new Dictionary<CoHxMemberIdentity, CoPimgAlias>();
        if (!TrustedCatalog(map)) return result;
        var resolver = new Xp3HxNameResolver(token: token, catalogNames: candidates);
        // Reject competing archives and collisions between .pimg and .psb: Audit matches by stem.
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in images)
        {
            token.ThrowIfCancellationRequested();
            if (row.Identity.EditionId != map.Identity.EditionId) continue;
            if (row.NameSource != "anonymous")
            {
                string physical = row.Collision ? row.OriginalResolvedPath : row.RelativePath;
                string known = Path.GetFileNameWithoutExtension(physical);
                if (!claimed.Add(known)) conflicts.Add(known);
                continue;
            }
            if (row.Identity.ArchiveSlot != 0 || row.Identity.DomainHash.Length != 16 ||
                row.Identity.FileHash.Length != 64) continue;
            var exact = resolver.Resolve(row.Identity, true, row.Magic);
            if (exact.NameSource != "candidate-hash" ||
                Path.GetExtension(exact.RelativePath) is not (".psb" or ".pimg")) continue;
            string stem = Path.GetFileNameWithoutExtension(exact.RelativePath);
            if (!claimed.Add(stem) || row.Reason is not ("" or "no-name-match") ||
                row.ActualAdler32.Length != 8 || row.ActualAdler32 != row.Identity.ExpectedAdler32 ||
                !Xp3HxNameResolver.IsSafePath(row.RelativePath))
            {
                conflicts.Add(stem);
                continue;
            }
            result[row.Identity] = new(exact.RelativePath, map.RelativePath, map.Sha256);
        }
        foreach (var pair in result.Where(p => conflicts.Contains(Path.GetFileNameWithoutExtension(p.Value.LogicalName))).ToArray())
            result.Remove(pair.Key);
        return result;
    }
}
