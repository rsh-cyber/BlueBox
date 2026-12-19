using System.IO;
using System.Security.Cryptography;
using BlueBox.Core;

internal static partial class Task067Xp3ModernTests
{
    private static void RunRiddleArchives(string directory, string sample, Action<string, Action> test)
    {
        const string label = "XP3 RiddleCxCrypt（Riddle Joker）";
        test("TASK-103 real Riddle Joker scans all nine XP3s with only explicitly deferred video allowed", () =>
        {
            string[] names = ["bgimage.xp3", "bgm.xp3", "data.xp3", "evimage.xp3", "fgimage.xp3", "patch.xp3",
                "scn.xp3", "video.xp3", "voice.xp3"];
            var edition = KirikiriEditionInventory.Inspect(sample);
            var game = new GameScanner().Scan(sample).Candidates.Single(c => c.EngineId == "kirikiri");
            Require(game.CanExtract && game.Packages.Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal)
                    .SequenceEqual(names) && edition.Packages.Select(p => p.RelativePath).Order(StringComparer.Ordinal)
                    .SequenceEqual(names) && edition.Packages.Sum(p => p.Entries) == 47023,
                "The normal Riddle Joker scan lost an XP3 or an index entry.");
            foreach (var package in edition.Packages)
            {
                var row = game.PackageCoverage.Single(r => r.Source == package.RelativePath);
                Require(package is { Family: "yuz:", DirectoryReadable: true } &&
                    row is { DirectoryReadable: true, RejectedEntries: 0 } && row.DirectoryEntries == package.Entries - 1,
                    $"{package.RelativePath}: inconsistent inventory or missing notice exclusion.");
                if (package is { RelativePath: "video.xp3", Entries: 13, Stage: "profile-unverified" })
                {
                    Require(edition is { TrustedRoute: "normal-readonly", RecommendedRoute: "normal-readonly",
                        StaticCandidateCount: 1, DeferredPackages: ["video.xp3"], ApprovableCount: 0 } &&
                        edition.CompatibilityLeads.FirstOrDefault() is { Match: "manifest-match", Scope: "tested-sample" },
                        "TASK-113 Riddle video route, candidate counts or source evidence diverged.");
                    Require(package.OfficialProfile == null && package.Evidence.Contains("超出抽验预算", StringComparison.Ordinal) &&
                        row is { Verified: 0, Sampled: 0, Xp3Protection: { Status: "profile-unverified", VerifiedProfile: null } } &&
                        row.Warning.Contains("超出抽验预算", StringComparison.Ordinal),
                        "A deferred video must retain its budget evidence without a fabricated proof.");
                }
                else
                {
                    Require(package is { Stage: "official-profile-matched", OfficialProfile: label } &&
                        row is { VerifiedContent: > 0, Xp3Protection: { Status: "profile-verified", VerifiedProfile: label } } &&
                        row.Verified == row.Sampled, $"{package.RelativePath}: {package.Evidence} {row.Warning}");
                }
                Console.WriteLine($"TASK-103 REAL {package.RelativePath} entries={package.Entries} {package.Stage} {package.Evidence}");
            }
        });

        test("TASK-103 real Riddle Joker extraction verifies all twelve complete video payloads", () =>
        {
            var profiles = Xp3CxCatalog.Load(Path.Combine(directory, "no-external-config"));
            var warnings = new List<string>();
            var rejects = new List<string>();
            Xp3ProtectionCoverage? coverage = null;
            ReadOnlySpan<byte> asf = [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0, 0xAA, 0, 0x62, 0xCE, 0x6C];
            int wmv = 0, mp4 = 0;
            long bytes = 0;
            foreach (var video in Xp3Archive.Read(Path.Combine(sample, "video.xp3"), 0, warnings, default,
                (_, asset, reason) => rejects.Add($"{asset}: {reason}"), profiles, (_, report) => coverage = report))
            {
                if (video.Decoded is not { Length: > 16 } data || IsRawDigest(video.Name))
                    throw new InvalidDataException($"Missing video payload or filename for {video.Name}.");
                if (data.AsSpan().StartsWith(asf)) wmv++;
                else if (data.AsSpan(4, 4).SequenceEqual("ftyp"u8)) mp4++;
                else throw new InvalidDataException($"Unexpected video signature for {video.Name}.");
                bytes += data.Length;
            }
            Require(coverage is { Status: "profile-verified", VerifiedProfile: label } && rejects.Count == 0 &&
                wmv == 11 && mp4 == 1 && bytes == 1688920438,
                $"video.xp3 WMV={wmv} MP4={mp4} bytes={bytes} rejected={rejects.Count}. " +
                string.Join(" | ", rejects.Take(3)) + " " + string.Join(" | ", warnings.Take(3)));
            Console.WriteLine($"TASK-103 REAL video.xp3 WMV={wmv} MP4={mp4} bytes={bytes} rejected={rejects.Count}");
        });
    }

    private static void RunRealArchives(string directory, string sample, Action<string, Action> test)
    {
        var profiles = Xp3CxCatalog.Load(Path.Combine(directory, "no-external-config"));
        test("TASK-067 real Café Stella eleven XP3 directories and bounded samples verify with embedded profiles", () =>
        {
            string[] archives = Directory.GetFiles(sample, "*.xp3").Order(StringComparer.OrdinalIgnoreCase).ToArray();
            Require(archives.Length == 11, "Unexpected original sample archive inventory.");
            int entries = 0, mapped = 0, previews = 0, placeholders = 0;
            foreach (string archive in archives)
            {
                var report = Xp3Archive.Inspect(archive, 0, profiles);
                Console.WriteLine($"TASK-067 REAL {Path.GetFileName(archive)} {report.Warning}");
                Require(report.Protection is { Status: "profile-verified", VerifiedProfile: { } label } &&
                    label.Contains("RiddleCxCrypt", StringComparison.Ordinal) && label.Contains("Stella", StringComparison.Ordinal) &&
                    report.RejectedEntries == 0 && report.Verified == report.Sampled && report.Verified > 0 && report.PlaceholderEntries == 1,
                    $"{Path.GetFileName(archive)}: {report.Warning}");
                entries += report.DirectoryEntries;
                mapped += report.MappedEntries;
                previews += report.Verified;
                placeholders += report.PlaceholderEntries;
            }
            Require(entries == 48057 && mapped == 48056 && placeholders == 11, "The original archive name inventory is incomplete.");
            Console.WriteLine($"TASK-067 REAL TOTAL archives={archives.Length} entries={entries} mapped={mapped} verified={previews} notices={placeholders}");
        });

        test("TASK-067 real Café Stella main and scn extract with named dialogue, images and video verify", () =>
        {
            string output = Directory.CreateDirectory(Path.Combine(directory, "real-output")).FullName;
            var project = new ProjectSession { Root = output, Document = new() { Engine = "Kirikiri" } };
            foreach (string name in new[] { "main.xp3", "scn.xp3" })
            {
                string archive = Path.Combine(sample, name);
                var warnings = new List<string>();
                var rejects = new List<string>();
                int written = 0;
                long totalBytes = 0;
                foreach (var item in Xp3Archive.Read(archive, 0, warnings, default,
                    (_, asset, reason) => rejects.Add($"{asset}: {reason}"), profiles))
                {
                    Require(!IsRawDigest(item.Name), "The real output contains an unresolved encoded filename.");
                    string id = name + "/" + item.Name;
                    string destination = SafeFiles.Child(output, id);
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    string digest;
                    long size;
                    if (item.Decoded is { } data)
                    {
                        File.WriteAllBytes(destination, data);
                        size = data.Length;
                        digest = Convert.ToHexString(SHA256.HashData(data));
                    }
                    else
                    {
                        digest = SafeFiles.CopyRange(item.Source, item.Offset, item.Length, destination, default);
                        size = item.Length;
                    }
                    written++;
                    totalBytes += size;
                    project.Assets.Add(new()
                    {
                        Id = id, Name = item.Name, RawPath = destination, Package = name, OriginalName = item.Name,
                        Kind = item.Name.EndsWith(".scn", StringComparison.OrdinalIgnoreCase) ? "script" : "other",
                        Sha256 = digest, DecodedSize = size, StoredSize = item.Length
                    });
                }
                int expected = name == "main.xp3" ? 60 : 74;
                Require(written == expected && rejects.Count == 0, $"{name}: wrote {written}/{expected}; " +
                    string.Join(" | ", rejects.Take(4)) + " " + string.Join(" | ", warnings.Take(3)));
                Console.WriteLine($"TASK-067 REAL READ {name} files={written} bytes={totalBytes} rejected={rejects.Count}");
            }

            var text = new TextParsingReport();
            PsbScenario.Append(project, text, project.Lines, null, default);
            int named = project.Lines.Count(line => !string.IsNullOrWhiteSpace(line.Speaker));
            int speakers = project.Lines.Select(line => line.Speaker).Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.Ordinal).Count();
            Require(text.ParsedScripts > 0 && text.FailedScripts == 0 && project.Lines.Count > 0 && named > 0 && speakers > 0,
                $"PSB parsed={text.ParsedScripts} failed={text.FailedScripts} lines={project.Lines.Count} named={named} speakers={speakers}. " +
                string.Join(" | ", text.Errors.Take(4)));
            Console.WriteLine($"TASK-067 REAL PSB parsed={text.ParsedScripts} failed={text.FailedScripts} lines={project.Lines.Count} named={named} speakers={speakers} warnings={text.Errors.Count}");

            var background = Xp3Archive.Read(Path.Combine(sample, "bgimage.xp3"), 0, [], default, profiles: profiles)
                .FirstOrDefault(item => item.Decoded != null && item.Name.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
            Require(background?.Decoded != null, "No verified PNG background sample.");
            var raster = WrappedPictures.DecodePngPixels(background!.Decoded!, default, allowAlignedZeroPadding: true);
            CheckPixels(raster, "PNG background");

            var portrait = Xp3Archive.Read(Path.Combine(sample, "fgimage.xp3"), 0, [], default, profiles: profiles)
                .FirstOrDefault(item => item.Decoded is { } bytes && TlgImage.HasSignature(bytes));
            Require(portrait?.Decoded != null, "No verified TLG foreground sample.");
            CheckPixels(TlgImage.Decode(portrait!.Decoded!), "TLG foreground");

            ReadOnlySpan<byte> asf = [0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0, 0xAA, 0, 0x62, 0xCE, 0x6C];
            int videos = 0;
            long verifiedVideoBytes = 0;
            foreach (var video in Xp3Archive.Read(Path.Combine(sample, "video.xp3"), 0, [], default, profiles: profiles)
                .Where(item => item.Name.EndsWith(".wmv", StringComparison.OrdinalIgnoreCase)).Take(2))
            {
                Require(video.Decoded is { } data && data.AsSpan().StartsWith(asf), "The verified video has no ASF header.");
                videos++;
                verifiedVideoBytes += video.Decoded!.Length;
            }
            Require(videos == 2, "Two complete video payloads did not verify at extraction time.");
            Console.WriteLine($"TASK-067 REAL WMV extraction samples={videos} bytes={verifiedVideoBytes}");

            static void CheckPixels(PgdRaster raster, string format)
            {
                Require(raster.Width > 0 && raster.Height > 0 && raster.Bgra.Length == raster.Width * raster.Height * 4,
                    $"The verified {format} did not decode into pixels.");
                Console.WriteLine($"TASK-067 REAL {format} {raster.Width}x{raster.Height}");
            }
        });
    }

    private static bool IsRawDigest(string name) => name.Length == 32 && name.All(char.IsAsciiHexDigit);
}
