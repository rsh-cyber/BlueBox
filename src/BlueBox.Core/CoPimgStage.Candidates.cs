using System.Security.Cryptography;

namespace BlueBox.Core;

internal sealed partial class CoPimgStage
{
    // Only the active extractor can publish a table for this host and task. Never reconstruct
    // this set from the checkpoint journal or by enumerating user-editable staging directories.
    private readonly Dictionary<string, (string TaskId, CoHxReceipt Receipt)> catalogOwners =
        new(StringComparer.OrdinalIgnoreCase);
    private const int MaxCatalogs = 8;
    private const int MaxBases = (4096 - 16) / 2; // reserve all 16 caller candidates

    internal bool RememberExtraction(string? taskId, CoHxTarget target, CoHxReceipt row)
    {
        if (row.Status != "verified" || row.Identity.ArchiveSha256 != target.Sha256 ||
            row.Identity.Archive != target.RelativePath.Replace('\\', '/')) return false;
        if (taskId is { Length: > 0 })
        {
            owners[row.RelativePath] = taskId;
            lastAudit = null;
        }
        Remember(row);
        bool replaced = catalogOwners.Remove(row.RelativePath);
        if (string.IsNullOrEmpty(taskId) || catalogOwners.Count >= MaxCatalogs ||
            CatalogKind(row) != "imagediffmap" || !TrustedCatalog(row))
            return replaced;
        catalogOwners[row.RelativePath] = (taskId, row);
        return true;
    }

    private static string? CatalogKind(CoHxReceipt row)
    {
        string name = Path.GetFileName(row.Collision ? row.OriginalResolvedPath : row.RelativePath);
        if (name.Equals("imagediffmap.csv", StringComparison.OrdinalIgnoreCase)) return "imagediffmap";
        return name.Equals("cglist.csv", StringComparison.OrdinalIgnoreCase) ? "cglist" : null;
    }

    private static bool TrustedCatalog(CoHxReceipt row) =>
        row.Bytes is > 0 and <= KirikiriCgDiffCatalog.MaxBytes && TrustedLogicalName(row);

    internal static bool TrustedLogicalName(CoHxReceipt row)
    {
        string logical = row.Collision ? row.OriginalResolvedPath : row.RelativePath;
        if (row.Status != "verified" ||
            row.ActualAdler32.Length != 8 || row.ActualAdler32 != row.Identity.ExpectedAdler32 ||
            !Xp3HxNameResolver.IsSafePath(row.RelativePath) || !Xp3HxNameResolver.IsSafePath(logical)) return false;
        // Recheck any prior output name against the original identity, even on a repaired member.
        if (row.NameSource == "outer-plain")
            return row.Identity.ArchiveSlot == -1 && row.Identity.StoredName.Replace('\\', '/') == logical;
        if (row.NameSource is not ("candidate-hash" or "hx-names") || row.Identity.ArchiveSlot != 0) return false;
        var exact = new Xp3HxNameResolver(candidateNames: [logical]).Resolve(row.Identity, true, row.Magic);
        return exact.NameSource == "candidate-hash" &&
            exact.RelativePath.Equals(logical, StringComparison.OrdinalIgnoreCase);
    }

    private sealed partial class Run
    {
        private bool SelectedCatalog(CoHxReceipt row) => CatalogKind(row) != null &&
            stage.owners.TryGetValue(row.RelativePath, out var owner) && owner == command.TaskId;

        private CoHxCatalogPreview? PreviewCatalogs(CoHxReceipt[] authorized)
        {
            // The scope and edition were checked by Compose. Only the current task's live receipts
            // are candidates. No checkpoint, unowned test input, or directory scan grants access.
            var tables = new List<(CoHxCatalogCandidate Candidate, HashSet<string> Keys)>();
            var rejectedArchives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int rejected = 0, seen = 0;
            long remaining = 2L * KirikiriCgDiffCatalog.MaxBytes;
            bool truncated = false;
            foreach (var row in authorized)
            {
                token.ThrowIfCancellationRequested();
                if (!SelectedCatalog(row)) continue;
                if (++seen > MaxCatalogs) { truncated = true; break; }
                if (command.Scope == "catalog") Report(row);
                string kind = CatalogKind(row)!;
                string archive = row.Identity.Archive;
                if (archive.Length > 255 || row.RelativePath.Length > 255 || row.Bytes > remaining)
                {
                    truncated = true;
                    if (command.Scope == "catalog") Report(row, examined: true);
                    continue;
                }
                try
                {
                    if (!Xp3HxNameResolver.IsSafePath(archive) || !TrustedCatalog(row))
                        throw new InvalidDataException("invalid-catalog");
                    remaining -= row.Bytes;
                    using var file = Open(row);
                    byte[] bytes = new byte[(int)row.Bytes];
                    file.ReadExactly(bytes);
                    if (MappedPayload.Adler(bytes).ToString("X8") != row.Identity.ExpectedAdler32)
                        throw new InvalidDataException("invalid-catalog");
                    var parsed = KirikiriCgDiffCatalog.Preview(bytes, kind == "cglist", token);
                    tables.Add((new(kind, archive, row.RelativePath, row.Sha256, parsed.Encoding,
                        parsed.Rows, parsed.Keys.Count, false), parsed.Keys));
                }
                catch (Exception ex) when (ex is HxExtractionError or InvalidDataException or IOException or
                    UnauthorizedAccessException or ArgumentException or OverflowException)
                {
                    rejected++;
                    rejectedArchives.Add(archive);
                }
                if (command.Scope == "catalog") Report(row, examined: true);
            }
            if (seen == 0 && command.Scope != "catalog") return null;
            var conflicts = tables.GroupBy(t => t.Candidate.Kind)
                .Where(group => group.Select(t => t.Candidate.Sha256).Distinct().Skip(1).Any())
                .Select(group => group.Key).ToHashSet();
            var candidates = tables.Select(t => t.Candidate with { VersionConflict = conflicts.Contains(t.Candidate.Kind) })
                .ToArray();
            var pairs = new List<CoHxCatalogPair>();
            // A pair is a suggestion, never a version selection. Do not infer a winner from a
            // patch filename, row count, partial enumeration or a shared tag across archives.
            if (!truncated)
                foreach (var group in tables.GroupBy(t => t.Candidate.Archive, StringComparer.OrdinalIgnoreCase))
                {
                    if (rejectedArchives.Contains(group.Key) || group.Count() != 2 ||
                        group.First().Candidate.Kind == group.Last().Candidate.Kind) continue;
                    var list = group.Single(t => t.Candidate.Kind == "cglist");
                    var map = group.Single(t => t.Candidate.Kind == "imagediffmap");
                    var selector = new CoTaskCommand("invoke", ToolId: CoHxPlan.Compose, Scope: "staged",
                        CgListPath: list.Candidate.RelativePath, DiffMapPath: map.Candidate.RelativePath);
                    if (!selector.ValidExtractionOptions()) continue;
                    int matched = 0;
                    foreach (string tag in list.Keys)
                    {
                        token.ThrowIfCancellationRequested();
                        if (map.Keys.Contains(tag)) matched++;
                    }
                    if (matched != 0) pairs.Add(new(group.Key, list.Candidate.RelativePath, map.Candidate.RelativePath, matched));
                }
            // Multiple lists may intentionally share the sole map. Keep these possibilities
            // distinct from same-archive recommendations. Neither list is preselected.
            var shared = new List<CoHxCatalogPair>();
            if (!truncated && rejected == 0 && tables.Count(t => t.Candidate.Kind == "cglist") > 1 &&
                tables.Where(t => t.Candidate.Kind == "imagediffmap").ToArray() is [var single])
            {
                foreach (var list in tables.Where(t => t.Candidate.Kind == "cglist"))
                {
                    if (pairs.Any(p => p.CgListPath == list.Candidate.RelativePath)) continue;
                    int matched = list.Keys.Count(single.Keys.Contains);
                    if (matched != 0) shared.Add(new(single.Candidate.Archive, list.Candidate.RelativePath,
                        single.Candidate.RelativePath, matched));
                }
            }
            return new(candidates, pairs.ToArray(), conflicts.Count != 0, truncated, rejected)
            {
                SharedMapPairs = shared.Count > 0 ? shared.ToArray() : null
            };
        }
    }

    internal IEnumerable<string> CatalogCandidates(string root, string edition, string? taskId, CancellationToken token)
    {
        var active = catalogOwners.Values.Where(o => o.TaskId == taskId && o.Receipt.Identity.EditionId == edition &&
            inputs.GetValueOrDefault(o.Receipt.RelativePath) == o.Receipt).Take(2).ToArray();
        return active is [var only] ? ReadCandidates(root, only.Receipt, token) : [];
    }

    private static IEnumerable<string> ReadCandidates(string root, CoHxReceipt row, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string[] names;
        try
        {
            string file = SafeFiles.CheckProjectPath(root, SafeFiles.Child(root, "extract/" + row.RelativePath));
            using var input = File.OpenRead(file);
            if (input.Length != row.Bytes) yield break;
            byte[] bytes = new byte[(int)row.Bytes];
            input.ReadExactly(bytes);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != row.Sha256 ||
                MappedPayload.Adler(bytes).ToString("X8") != row.Identity.ExpectedAdler32) yield break;
            names = KirikiriCgDiffCatalog.BaseFiles(bytes, token);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
            or ArgumentException or OverflowException)
        {
            // Optional discovery fails closed. Explicit catalog use still reports the read/parse error.
            yield break;
        }
        foreach (string name in CatalogNames(names, token)) yield return name;
    }

    internal static IEnumerable<string> CatalogNames(IEnumerable<string> names, CancellationToken token)
    {
        var stems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            token.ThrowIfCancellationRequested();
            // Logical stems only. Catalog strings can never direct filesystem reads or select a subfolder.
            if (name.Length is 0 or > 125) continue;
            string stem = name.ToLowerInvariant();
            if (stem.EndsWith(".pimg", StringComparison.Ordinal)) stem = stem[..^5];
            else if (stem.EndsWith(".psb", StringComparison.Ordinal)) stem = stem[..^4];
            if (stem.Length is 0 or > 120 || !stem.All(c => char.IsLetterOrDigit(c) || c is '-' or '_') ||
                !Xp3HxNameResolver.IsSafePath(stem) || !stems.Add(stem)) continue;
            yield return stem + ".pimg";
            yield return stem + ".psb";
            if (stems.Count == MaxBases) yield break;
        }
    }
}
