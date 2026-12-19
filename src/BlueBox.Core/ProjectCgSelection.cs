using System.Security.Cryptography;
using System.Text.Json;

namespace BlueBox.Core;

// Only the verified project copy can feed the planner. A choice identifies two recorded
// entries and never supplies a filename to open, a new package or a grant to run native code.
internal static class ProjectCgSelection
{
    internal static CoHxReceipt[]? Capture(CoCommitBatch batch, Dictionary<string, AssetRecord> published)
    {
        if (batch.CgCoverage?.PendingSelection is not { } pending) return null;
        var paths = pending.Candidates.Select(c => c.RelativePath).ToHashSet(StringComparer.Ordinal);
        return batch.Members.Where(m => (m.Magic is "PSB" or "PIMG" || paths.Contains(m.RelativePath)) &&
            published.ContainsKey("extract/" + m.RelativePath))
            .Select(m => m with { CallId = "", Reason = "" }).ToArray();
    }

    internal static CoCommitBatch? Select(ProjectSession project, CoCgCoverage coverage, CoHxCatalogPair? choice)
    {
        if (coverage.PendingSelection is not { } pending)
        {
            if (choice != null) throw new InvalidDataException("项目的 CG 来源已确定，请重新打开项目。");
            return null;
        }
        if (choice == null) throw new InvalidDataException("CG 目录有多个版本，请先选择来源。");
        if (coverage.ResumeCatalogSha256 != null || pending.Truncated || !pending.Choices().Contains(choice) ||
            project.Document.CoExtraction?.HostEvidence?.PendingCgSources is not { Length: > 0 } rows)
            throw new InvalidDataException("所选 CG 来源不在项目的有效候选中。");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        CoHxReceipt Match(string kind, string path)
        {
            if (pending.Candidates.Where(c => c.Kind == kind && c.RelativePath == path).Take(2).ToArray() is not [var c] ||
                rows.Where(m => m.RelativePath == path).Take(2).ToArray() is not [var row] ||
                row.Identity.Archive != c.Archive || row.Sha256 != c.Sha256 || !CoPimgStage.TrustedLogicalName(row) ||
                !CoExtractionPatchSnapshots.IsDigest(row.Sha256)) throw new InvalidDataException("目录来源已变更。");
            hash.AppendData("1"u8);
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(row.Identity));
            hash.AppendData(Convert.FromHexString(row.Sha256));
            return row;
        }
        var list = Match("cglist", choice.CgListPath);
        var map = Match("imagediffmap", choice.DiffMapPath);
        var selected = new CoCgCatalogCoverage(Convert.ToHexString(hash.GetHashAndReset()),
            map.RelativePath, map.Identity.Archive, list.RelativePath, list.Identity.Archive, 0, 0)
        {
            CgListSha256 = list.Sha256, DiffMapSha256 = map.Sha256
        };
        var original = project.Assets.Where(a => a.Id == a.Name && a.CgImageProof is { Resumed: false })
            .Select(a =>
            {
                var proof = a.CgImageProof!;
                if (!proof.SourceId.StartsWith("extract/", StringComparison.Ordinal) || proof.OutputId != a.Id ||
                    proof.OutputSha256 != a.Sha256) throw new InvalidDataException("原有成图证据无法复核。");
                return new CoPimgOutput("composed", proof.SourceId["extract/".Length..], 0, a.Name, a.StoredSize, a.Sha256)
                    { ContainerSha256 = proof.SourceSha256, StackLayerIds = proof.OrderedLayerIds };
            }).ToArray();
        if (original.Length != coverage.UniqueImages)
            throw new InvalidDataException("原有成图数量与逐图证据不一致，已保留待办。");
        return new(rows, original, null)
        {
            CgCoverage = coverage with { PendingSelection = null, Catalogs = [.. coverage.Catalogs, selected] }
        };
    }
}
