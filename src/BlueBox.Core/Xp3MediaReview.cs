using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

public sealed record Xp3MediaReview(string Report, string? PackageSha256, int Count, int Recorded, bool Truncated);

public static partial class Xp3Archive
{
    // Local evidence only. A valid signature or a successful decode cannot authorize publication.
    internal sealed class MediaAudit
    {
        private sealed record Member(int MemberNumber, string Name, long Stored, long Length,
            string DeclaredAdler32, string? ObservedAdler32, string? Signature, bool? ExtensionMatches,
            string Decoded, string Reason, bool Exported = false);
        private sealed class Observations
        {
            public int Total;
            public readonly List<Member> Members = [];
        }

        private readonly Dictionary<string, Observations> sources = new(StringComparer.OrdinalIgnoreCase);
        private long remaining = 2L * 1024 * 1024 * 1024;
        private int entries = 16384;
        private int nameBudget = 4 * 1024 * 1024;

        internal void Observe(string path, int number, string name, long stored, long plain, uint declared,
            string error, Func<byte[]> raw, CancellationToken token)
        {
            var ext = Path.GetExtension(name).ToLowerInvariant();
            if (ext is not (".png" or ".tlg" or ".wmv")) return;
            if (!sources.TryGetValue(path, out var source)) sources.Add(path, source = new());
            source.Total++;
            if (entries <= 0 || name.Length > nameBudget) return;
            entries--;
            nameBudget -= name.Length;
            string? signature = null, checksum = null;
            bool? match = null;
            string decoded = "budget-limited";
            // Re-read bounded segments only on final rejection. The decoder may have changed its trial buffer.
            if (plain is > 0 and <= 64 * 1024 * 1024 && stored is >= 0 and <= 64 * 1024 * 1024 &&
                remaining >= Math.Max(plain, stored))
            {
                remaining -= Math.Max(plain, stored);
                try
                {
                    token.ThrowIfCancellationRequested();
                    var data = raw();
                    checksum = Adler.Of(data).ToString("X8");
                    signature = data.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10}) ? "png" :
                        TlgImage.HasSignature(data) ? "tlg" : HasAsfHeader(data) ? "asf" : "unknown";
                    match = signature == (ext == ".wmv" ? "asf" : ext[1..]);
                    decoded = signature switch
                    {
                        "asf" => "header-only",
                        "png" or "tlg" => CheckPixels(signature, data, token),
                        _ => "unknown-signature"
                    };
                }
                catch(Exception ex) when(IsFormatError(ex) || ex is NotSupportedException)
                {
                    decoded = checksum == null ? "segments-unreadable" : "decode-failed";
                }
            }
            source.Members.Add(new(number, name, stored, plain, declared.ToString("X8"), checksum, signature, match,
                decoded, ArchiveDiagnostic.Classify("entry-payload",error)));
        }

        private static string CheckPixels(string signature, byte[] bytes, CancellationToken token)
        {
            const int maxPixels = 4096 * 4096;
            if (signature == "png")
            {
                if (bytes.Length < 33) return "decode-failed";
                ulong size = (ulong)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) *
                    BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20));
                if (size > maxPixels) return "budget-limited";
                if (!MappedPngRepair.Validate(bytes,token,allowArchivePadding:true)) return "decode-failed";
                _ = WrappedPictures.DecodePngPixels(bytes,token,allowAlignedZeroPadding:true);
            }
            else _ = TlgImage.Decode(bytes,maxPixels,token);
            return "pixels";
        }

        internal void Attach(ProjectSession project, PackageCoverage row)
        {
            if (sources.Count == 0 || !Path.IsPathFullyQualified(project.Document.SourceRoot)) return;
            var path = Path.GetFullPath(row.Source, project.Document.SourceRoot);
            if (!sources.TryGetValue(path, out var observations)) return;
            var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(row.Source)));
            var relative = Path.Combine("诊断", "XP3独立媒体", id + ".json");
            string target = SafeFiles.CheckProjectPath(project.Root, Path.Combine(project.Root,relative));
            var fingerprint = project.Document.SourceFingerprints.GetValueOrDefault(path);
            var summary = new Xp3MediaReview(relative,fingerprint,observations.Total,observations.Members.Count,
                observations.Total != observations.Members.Count);
            DataJson.Save(target, new { version=1, row.Source, packageSha256=fingerprint, summary.Count, summary.Truncated,
                scope="rejected-independent-media", checksumScope="unpacked-segments-before-filters",
                members=observations.Members });
            row.MediaReview = summary;
        }
    }
}
