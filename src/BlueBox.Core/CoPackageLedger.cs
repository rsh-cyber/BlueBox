namespace BlueBox.Core;

public sealed record CoPackageDisposition(int OuterIndex, string Reason);

// A verified member may subsequently be excluded from intake. Thus target = verified +
// rejected + unselected, and admitted = verified - excluded. Derived images are separate.
public sealed record CoPackageLedger(string Archive, string ArchiveSha256, int TargetCount, int VerifiedCount,
    int RejectedCount, int ExcludedExecutableCount, Dictionary<string, int> Reasons, CoPackageDisposition[] Details)
{
    public int AdmittedCount => VerifiedCount - ExcludedExecutableCount;
    public int UnselectedCount => TargetCount - VerifiedCount - RejectedCount;
    public bool DetailsTruncated => Details.Length < RejectedCount + ExcludedExecutableCount;

    internal CoPackageLedger Exclude(IEnumerable<int> indexes)
    {
        const string reason = "executable-or-shortcut";
        var exclusions = indexes.Select(i => new CoPackageDisposition(i, reason)).ToArray();
        if (exclusions.Length == 0) return this;
        return this with
        {
            ExcludedExecutableCount = exclusions.Length,
            Reasons = new(Reasons) { [reason] = exclusions.Length },
            Details = Details.Concat(exclusions).OrderBy(item => item.OuterIndex).ToArray()
        };
    }

    // Keep the broker frame small even for exceptionally noisy archives. The project
    // retains all indices, and every reason and count survives the bounded response.
    internal CoPackageLedger Bounded() => Details.Length <= 64 ? this : this with { Details = Details[..64] };
}

internal sealed partial class CoPimgStage
{
    private sealed class ArchiveFacts(int targets)
    {
        internal readonly int Targets = targets;
        internal int Stems;
        internal readonly Dictionary<int, string> Rejections = [];
    }

    private readonly Dictionary<(string Task, string Edition, string Archive, string Digest), ArchiveFacts> archiveFacts = [];

    internal void ObserveDirectory(string? task, string edition, CoHxPackageSummary package)
    {
        if (task != null)
            archiveFacts.TryAdd((task, edition, package.Archive, package.ArchiveSha256), new(package.TargetCount));
    }

    internal void ObserveDisposition(string? task, CoHxReceipt receipt)
    {
        var id = receipt.Identity;
        if (task == null || !archiveFacts.TryGetValue((task, id.EditionId, id.Archive, id.ArchiveSha256), out var facts))
            return;
        if (receipt.Status is "verified" or "skipped-existing") facts.Rejections.Remove(id.OuterIndex);
        else if (receipt.Status is not ("cancelled" or "io-error" or "budget-exceeded" or "disk-space-low"))
            facts.Rejections[id.OuterIndex] = receipt.Status;
    }

    internal CoPackageLedger[] TerminalLedger(string task, string edition, CoHxTarget[] targets) =>
        Ledger(task, edition, targets, Members(task, edition, targets)).Select(p => p.Bounded()).ToArray();

    private CoPackageLedger[] Ledger(string task, string edition, CoHxTarget[] targets, CoHxReceipt[] rows)
    {
        // Only the host's live verified set establishes coverage. Replaying a page or a
        // checksum failure cannot increment a count, nor can an edited JSONL add a grant.
        var verified = rows.GroupBy(r => (r.Identity.Archive, r.Identity.ArchiveSha256))
            .ToDictionary(g => g.Key, g => g.Select(r => r.Identity.OuterIndex).ToHashSet());
        var result = new List<CoPackageLedger>();
        foreach (var target in targets)
        {
            string archive = target.RelativePath.Replace('\\', '/');
            if (!archiveFacts.TryGetValue((task, edition, archive, target.Sha256), out var facts)) continue;
            var members = verified.GetValueOrDefault((archive, target.Sha256));
            var rejected = facts.Rejections.Where(kv => members?.Contains(kv.Key) != true).OrderBy(kv => kv.Key)
                .Select(kv => new CoPackageDisposition(kv.Key, kv.Value)).ToArray();
            result.Add(new(archive, target.Sha256, facts.Targets, members?.Count ?? 0, rejected.Length, 0,
                rejected.GroupBy(r => r.Reason).ToDictionary(g => g.Key, g => g.Count()), rejected));
        }
        return [.. result];
    }
}
