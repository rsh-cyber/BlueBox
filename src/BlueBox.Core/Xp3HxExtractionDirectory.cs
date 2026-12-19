using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BlueBox.Core;

public sealed record CoHxMemberIdentity(string EditionId, string Archive, string ArchiveSha256, int OuterIndex,
    string StoredName, int ArchiveSlot, int FilterFlag, string DomainHash, string FileHash, string ExpectedAdler32);

public static partial class Xp3Archive
{
    internal sealed record HxItem(CoHxMemberIdentity Identity, Entry Entry, Xp3Hxv4Compat.Mapping? Map, bool Bootstrap);
    internal sealed record HxDirectory(HxItem[] Items, int Flag, Xp3Hxv4CompatProfile? Profile);

    // Some unprotected archives explicitly omit directory checksums for the entire directory.
    // Keep exactly the same structural gate as the ordinary XP3 reader. Never waive an individual mismatch.
    private static bool SegmentChecksumsOnly(List<Entry> entries) => entries.Count >= 2 &&
        entries.All(e => !e.Protected && e.Hash == 0 && e.Plain > 0 && e.Segments.Length > 0 &&
            e.Segments.All(s => s.Packed && s.Plain > 0 && s.Stored >= 6));

    private static uint CombinedTrailerAdler(FileStream archive, Entry entry, CancellationToken token)
    {
        const long modulus = 65521;
        long a = 1, b = 0;
        Span<byte> trailer = stackalloc byte[4];
        foreach (var segment in entry.Segments)
        {
            token.ThrowIfCancellationRequested();
            archive.Position = segment.Position + segment.Stored - 4;
            archive.ReadExactly(trailer);
            uint sum = BinaryPrimitives.ReadUInt32BigEndian(trailer);
            // Combine A(x||y), B(x||y) from independent zlib trailers, before reading the payload.
            b = (b + (sum >> 16) + segment.Plain % modulus * (a + modulus - 1)) % modulus;
            a = (a + (sum & 65535) + modulus - 1) % modulus;
        }
        return (uint)((b << 16) | a);
    }

    internal static HxDirectory ExtractionDirectory(FileStream input, CoHxTarget target, string edition,
        Func<Xp3Hxv4CompatProfile> getProfile, CoHxPackageSummary stats, CancellationToken token)
    {
        var hx = new HxOuter { AllowPlain = true };
        try { ReadDirectory(input, target.Path, 0, token, hx: hx); }
        catch (InvalidDataException) { throw new HxExtractionError("invalid-directory"); }
        stats.OuterEntryCount = hx.Entries.Count;
        stats.ProtectedCount = hx.Entries.Count(e => e.Protected);
        stats.PlainCount = stats.OuterEntryCount - stats.ProtectedCount;
        bool trailers = hx.Plain && SegmentChecksumsOnly(hx.Entries);
        stats.ChecksumSource = trailers ? "zlib-trailers" : "outer-adler";
        Dictionary<int, Xp3Hxv4Compat.Mapping> maps = [];
        Xp3Hxv4CompatProfile? profile = null;
        if (!hx.Plain)
        {
            profile = getProfile();
            var proof = new CoHxEvidence(edition, profile.BootstrapSha256, "index", "invalid-directory");
            try { maps = AuthenticateHx(input, hx, profile, token, ref proof); }
            catch (AuthenticationTagMismatchException) { throw new HxExtractionError("mac-mismatch"); }
            catch (HxDirectoryError e) { throw new HxExtractionError(e.Message); }
            catch (InvalidDataException e) when (e.Message is "hx-mapping-shape" or
                "hx-index-count" or "hx-index-tail") { throw new HxExtractionError(e.Message); }
            catch (InvalidDataException) { throw new HxExtractionError(proof.Code); }
            catch (CryptographicException) { throw new HxExtractionError("authentication-failed"); }
            stats.AuthenticatedRecords = proof.Index!.Records;
        }

        var items = new HxItem[hx.Entries.Count];
        for (int i = 0; i < items.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            var entry = hx.Entries[i];
            bool bootstrap = !hx.Plain && !entry.Protected &&
                (IsBootstrap(entry.Name) || IsNotice(input, entry, entry.Name, false) ||
                 (i == 0 && IsNotice(input, entry, entry.Name, true, hxMarker: true)));
            if (bootstrap) stats.BootstrapSkippedCount++;
            if (trailers)
                entry = entry with { Hash = CombinedTrailerAdler(input, entry, token), SegmentChecksumsOnly = true };
            var map = maps.GetValueOrDefault(i);
            if (entry.Protected && map != null) stats.MappedCount++;
            var id = new CoHxMemberIdentity(edition, stats.Archive, target.Sha256, i, entry.StoredName ?? entry.Name,
                map?.ArchiveSlot ?? -1, map?.FilterFlag ?? -1, map?.DomainHash ?? "", map?.FileHash ?? "", $"{entry.Hash:X8}");
            items[i] = new(id, entry, map, bootstrap);
        }
        return new(items, hx.Flags & 1, profile);
    }
}

internal sealed class HxExtractionError(string code) : Exception(code);
