using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal static class ArtemisScenarioPictures
{
    private const string VerifiedState = "PFS IPT 像素已核验";
    private const string PendingState = "PFS IPT 原件已保留，像素待核";
    private const int MaxDescriptorBytes = 128 * 1024;
    private const int MaxTileBytes = 64 * 1024 * 1024;
    private const long TilePixelBudget = 64L * 1024 * 1024;
    private static readonly StringComparer Names = StaticScenarioFiles.Names;

    internal static bool Restore(ProjectSession project, CancellationToken token)
    {
        var packages = project.Document.PackageCoverage
            .Where(row => IsPfs(row) && row.DirectoryReadable && !row.DirectoryIsPartial)
            .Select(row => StaticScenarioFiles.Member(row.Source)).OfType<string>().ToHashSet(Names);
        if (packages.Count == 0) return false;
        var groups = project.Assets.Where(asset => asset.ArchiveIndex.HasValue && asset.EntranceEngine == null &&
                asset.ParentResource == null && StaticScenarioFiles.Member(asset.Package) is { } package && packages.Contains(package))
            .GroupBy(asset => StaticScenarioFiles.Member(asset.Package)!, Names);

        bool changed = false;
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            var descriptors = group.Where(asset => asset.State != VerifiedState || !asset.CanPreview ||
                    asset.ArtemisIptTiles is not { Count: > 0 })
                .Select(asset => (Asset: asset, Member: Member(asset)))
                .Where(row => row.Member?.EndsWith(".ipt", StringComparison.OrdinalIgnoreCase) == true).ToArray();
            if (descriptors.Length == 0) continue;
            var peers = group.ToLookup(Member, Names);
            foreach (var (asset, member) in descriptors)
            {
                token.ThrowIfCancellationRequested();
                changed |= Restore(project.Root, asset, member!, peers, token);
            }
        }
        return changed;
    }

    private static bool Restore(string root, AssetRecord asset, string member, ILookup<string?, AssetRecord> peers, CancellationToken token)
    {
        string folder = member[..(member.LastIndexOf('/') + 1)];
        long remainingBytes = 128L * 1024 * 1024;
        var witnesses = new Dictionary<string, ArtemisIptTile>(Names);
        try
        {
            byte[] descriptor = ReadPayload(root, asset, MaxDescriptorBytes, token);
            var picture = LegacyPictures.ReadArtemisIpt(descriptor, ReadPeer, token, out int x, out int y,
                out int width, out int height, TilePixelBudget, requireVisibleTile: true);
            string target = SafeFiles.Child(root, "图像转换/" + asset.Id + picture.Ext);
            ProjectOrganizer.CheckPath(root, target);
            asset.PreviewSha256 = SafeFiles.WriteNew(target, picture.Body);
            asset.PreviewPath = target;
            asset.PreviewByteLength = picture.Body.Length;
            asset.Kind = "image";
            asset.Category = "其他图像";
            asset.PayloadReader = WrappedPictures.Owner("IPT");
            asset.Width = width;
            asset.Height = height;
            asset.OffsetX = x;
            asset.OffsetY = y;
            asset.ArtemisIptTiles = witnesses.Values.ToList();
            asset.Error = "";
            asset.State = VerifiedState;
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            DecoderFallbackException or ArgumentException or OverflowException)
        {
            if (asset.State == PendingState && asset.Error == error.Message) return false;
            asset.Kind = "other";
            asset.Category = "待解码资源";
            asset.PreviewPath = "";
            asset.PreviewByteLength = 0;
            asset.PreviewSha256 = "";
            asset.PayloadReader = null;
            asset.ArtemisIptTiles = null;
            asset.Error = error.Message;
            asset.State = PendingState;
            return true;
        }

        byte[] ReadPeer(string name)
        {
            if (StaticScenarioFiles.Member(name) is not { } leaf || leaf.Contains('/'))
                throw new InvalidDataException("IPT 图块名称不是同目录文件。");
            string path = folder + leaf;
            if (peers[path].Take(2).ToArray() is not [var peer])
                throw new InvalidDataException("同一 PFS 内 IPT 图块缺失或重名：" + path);
            byte[] bytes = ReadPayload(root, peer, Math.Min(MaxTileBytes, remainingBytes), token);
            remainingBytes -= bytes.Length;
            witnesses.TryAdd(path, new(path, peer.Id, peer.Sha256));
            return bytes;
        }
    }

    private static byte[] ReadPayload(string root, AssetRecord asset, long budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ProjectOrganizer.CheckPath(root, asset.RawPath);
        using var input = File.OpenRead(asset.RawPath);
        if (input.Length <= 0 || input.Length > budget || input.Length != asset.DecodedSize || asset.Sha256.Length != 64)
            throw new InvalidDataException("PFS 图像原件长度不符或超出核验预算：" + asset.Name);
        byte[] bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (!Names.Equals(asset.Sha256, Convert.ToHexString(SHA256.HashData(bytes))))
            throw new InvalidDataException("PFS 图像原件 SHA-256 不符：" + asset.Name);
        return bytes;
    }

    private static string? Member(AssetRecord asset) =>
        StaticScenarioFiles.Member(asset.ArchiveMember ?? asset.OriginalName ?? asset.Name);

    private static bool IsPfs(PackageCoverage row) => row.Format == "PFS" && !row.Temporary;

    internal sealed class TileProof(ProjectSession project, CancellationToken token)
    {
        private HashSet<string>? packages;
        private HashSet<string>? completePackages;
        private ILookup<string, AssetRecord>? members;
        private readonly Dictionary<AssetRecord, bool> verifiedTiles = [];

        internal bool Verify(AssetRecord asset)
        {
            if (!asset.ArchiveIndex.HasValue || Member(asset) is not { } member ||
                !member.EndsWith(".ipt", StringComparison.OrdinalIgnoreCase) ||
                StaticScenarioFiles.Member(asset.Package) is not { } package) return true;
            Load();
            if (!packages!.Contains(package)) return true;
            if (!completePackages!.Contains(package) || asset.ArtemisIptTiles is not { Count: > 0 } witnesses) return false;

            string directory = member[..(member.LastIndexOf('/') + 1)];
            var paths = new HashSet<string>(Names);
            foreach (var witness in witnesses)
            {
                token.ThrowIfCancellationRequested();
                if (StaticScenarioFiles.Member(witness.Member) is not { } path ||
                    !Names.Equals(path[..(path.LastIndexOf('/') + 1)], directory) ||
                    !path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || !paths.Add(path) ||
                    members![Key(package, path)].Take(2).ToArray() is not [var peer] ||
                    !Names.Equals(peer.Id, witness.AssetId) || !Names.Equals(peer.Sha256, witness.Sha256) ||
                    !VerifyTile(peer)) return false;
            }
            return true;
        }

        private void Load()
        {
            if (packages != null) return;
            var rows = project.Document.PackageCoverage.Where(IsPfs).ToArray();
            packages = rows.Select(row => StaticScenarioFiles.Member(row.Source)).OfType<string>().ToHashSet(Names);
            completePackages = rows.Where(row => row.DirectoryReadable && !row.DirectoryIsPartial)
                .Select(row => StaticScenarioFiles.Member(row.Source)).OfType<string>().ToHashSet(Names);
            members = project.Assets.Where(asset => asset.ArchiveIndex.HasValue && asset.EntranceEngine == null &&
                    asset.ParentResource == null && StaticScenarioFiles.Member(asset.Package) is { } name && packages.Contains(name) &&
                    Member(asset) != null)
                .ToLookup(asset => Key(StaticScenarioFiles.Member(asset.Package)!, Member(asset)!), Names);
        }

        private bool VerifyTile(AssetRecord tile)
        {
            if (verifiedTiles.TryGetValue(tile, out bool result)) return result;
            try
            {
                token.ThrowIfCancellationRequested();
                ProjectOrganizer.CheckPath(project.Root, tile.RawPath);
                using var input = File.OpenRead(tile.RawPath);
                result = input.Length is > 0 and <= MaxTileBytes && input.Length == tile.DecodedSize &&
                    tile.Sha256.Length == 64 && Names.Equals(Convert.ToHexString(SHA256.HashData(input)), tile.Sha256);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                result = false;
            }
            return verifiedTiles[tile] = result;
        }

        // Member() rejects control characters, so this separates package and entry unambiguously.
        private static string Key(string package, string member) => package + '\0' + member;
    }
}
