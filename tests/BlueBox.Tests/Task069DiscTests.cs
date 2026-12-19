using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task069DiscTests
{
    private const int Block = 2048;
    private const int AudioSector = 2352;
    private const string IsoName = Task069IsoCueFixtures.IsoName;
    private static byte[] IsoData => Task069IsoCueFixtures.IsoPayload;

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task069-optical")).FullName;
        Task069IsoCueFixtures.Run(work, test);
        Task069UdfFixtures.Run(work, test);

        test("TASK-069 scan and extract ISO cooked, raw Mode 1/2, CP932, Joliet, Rock Ridge and fallback MDF", () =>
        {
            string source = Source(work, "iso");
            var isoEntry = new Dictionary<string, byte[]> { [IsoName] = IsoData };
            byte[] oldNames = Task069IsoCueFixtures.CreateOldNamesIso(out byte[] joined);
            byte[] missingSystemSector = Task069IsoCueFixtures.CreateRawIso(1);
            missingSystemSector.AsSpan(0, AudioSector).Clear();
            (string File, byte[] Image, string Format, IReadOnlyDictionary<string, byte[]> Entries)[] fixtures =
            [
                ("cooked.iso", Task069IsoCueFixtures.CreateCookedIso(), "ISO9660", isoEntry),
                ("raw1.iso", Task069IsoCueFixtures.CreateRawIso(1), "ISO9660", isoEntry),
                ("raw2.iso", Task069IsoCueFixtures.CreateRawIso(2), "ISO9660", isoEntry),
                ("raw-nosystem.iso", missingSystemSector, "ISO9660", isoEntry),
                ("old.iso", oldNames, "ISO9660", new Dictionary<string, byte[]>
                    { [IsoName] = IsoData, ["音声.TXT"] = "old"u8.ToArray(), ["JOINED.DAT"] = joined, ["EMPTY.DAT"] = [] }),
                ("joliet.iso", Task069IsoCueFixtures.CreateJolietIso(), "Joliet", new Dictionary<string, byte[]>
                    { ["中文.txt"] = IsoData, ["日本語.txt"] = "japan"u8.ToArray() }),
                ("rr.iso", Task069IsoCueFixtures.CreateRockRidgeIso(), "ISO9660", new Dictionary<string, byte[]>
                    { ["長い名前.txt"] = IsoData }),
                ("orphan.mdf", Task069IsoCueFixtures.CreateRawIso(1), "MDF / ISO9660", isoEntry)
            ];
            foreach (var fixture in fixtures) File.WriteAllBytes(Path.Combine(source, fixture.File), fixture.Image);
            var project = Extract(source, fixtures.Select(fixture => fixture.File));
            foreach (var fixture in fixtures)
            {
                Coverage(project, fixture.File, fixture.Format, fixture.Entries.Count);
                foreach (var entry in fixture.Entries) VerifyFile(project, fixture.File, entry.Key, entry.Value);
            }
        });

        test("TASK-069 scan and extract UDF 1.02, UDF 2.01 and ISO/UDF bridge files", () =>
        {
            string source = Source(work, "udf");
            File.WriteAllBytes(Path.Combine(source, "old.udf"), Task069UdfFixtures.Create());
            File.WriteAllBytes(Path.Combine(source, "pure.iso"), Task069UdfFixtures.Create(extended: true));
            byte[] bridge = Task069UdfFixtures.Create(extended: true);
            bridge.AsSpan(16 * Block, 3 * Block).CopyTo(bridge.AsSpan(26 * Block));
            byte[] iso = Task069IsoCueFixtures.CreateCookedIso();
            iso.AsSpan(16 * Block, 8 * Block).CopyTo(bridge.AsSpan(16 * Block));
            File.WriteAllBytes(Path.Combine(source, "bridge.iso"), bridge);
            var project = Extract(source, ["old.udf", "pure.iso", "bridge.iso"]);
            foreach (string file in new[] { "old.udf", "pure.iso", "bridge.iso" })
            {
                Coverage(project, file, file == "bridge.iso" ? "ISO/UDF" : "UDF", Task069UdfFixtures.Expected.Count);
                foreach (var entry in Task069UdfFixtures.Expected) VerifyFile(project, file, entry.Key, entry.Value);
            }
        });

        test("TASK-069 scan and extract mixed BIN/CUE with 2 WAV tracks and no duplicated BIN", () =>
        {
            string source = Source(work, "mixed");
            string cue = Task069IsoCueFixtures.CreateMixedCue(source, out byte[] track02, out byte[] track03);
            string package = Path.GetFileName(cue);
            var project = Extract(source, [package]);
            Coverage(project, package, "BIN/CUE", 3);
            VerifyFile(project, package, IsoName, IsoData);
            VerifyWave(project, package, 2, track02);
            VerifyWave(project, package, 3, track03);
            Require(project.Document.ArchiveCompanions?.TryGetValue(cue, out var companions) == true &&
                companions.SequenceEqual([Path.Combine(source, "mixed image.bin")]),
                "The BIN companion was not fingerprinted with its descriptor.");
        });

        test("TASK-069 scan and extract audio-only CUE WAV and MOTOROLA without loose companion exports", () =>
        {
            string source = Source(work, "audio");
            string cue = Path.GetFileName(Task069IsoCueFixtures.CreateAudioCue(source, out byte[] pcm));
            var project = Extract(source, [cue]);
            Coverage(project, cue, "CueAudio", 2);
            VerifyWave(project, cue, 1, pcm);
            VerifyWave(project, cue, 2, pcm);
            Require(ProjectRepository.Open(project.Root).Assets.Count == 2, "CD-DA tracks did not persist on project reopen.");
        });

        test("TASK-069 scan and extract MDS, CCD, Nero DAO/TAO, DiscJuggler and both WinOnCD signatures", () =>
        {
            string source = Source(work, "toc");
            byte[] pcm = Enumerable.Range(0, 2 * AudioSector).Select(i => (byte)(i * 31 + i / 257)).ToArray();
            var descriptors = Task069TocFixtures.Create(source, Task069IsoCueFixtures.CreateCookedIso(), pcm);
            var project = Extract(source, descriptors.Select(path => Path.GetFileName(path)));
            foreach (string descriptor in descriptors)
            {
                string package = Path.GetFileName(descriptor);
                string format = Path.GetExtension(package) switch { ".mds" => "MDF/MDS", ".ccd" => "CCD/IMG", var ext => ext[1..].ToUpperInvariant() };
                Coverage(project, package, format, 2);
                VerifyFile(project, package, IsoName, IsoData);
                VerifyWave(project, package, 2, pcm);
            }
            Require(project.Assets.Count == 2 * descriptors.Count, "A descriptor or companion was scanned twice.");
        });

        RunBoundaries(work, test);
    }

    private static void RunBoundaries(string work, Action<string, Action> test)
    {
        test("TASK-069 malformed TOC is not promoted to a readable package", () =>
        {
            string source = Source(work, "malformed");
            foreach (string file in Task069TocFixtures.CreateMalformed(source))
                Reject<InvalidDataException>(() => DiscImages.Open(file, source, default));
            var scan = new GameScanner().Scan(source);
            Require(!scan.Candidates.SelectMany(candidate => candidate.PackageReaders.Values).Contains(DiscImages.ReaderKey),
                "A broken TOC was promoted to a verified archive.");
        });

        test("TASK-069 verified CUE claims a companion larger than 10 MiB and respects explicit exclusion", () =>
        {
            string source = Source(work, "companion");
            string cue = Path.Combine(source, "album.cue");
            string bin = Path.Combine(source, "album.bin");
            using (var output = File.Create(bin)) output.SetLength(AudioSector * 4700L);
            File.WriteAllText(cue, "FILE album.bin BINARY\nTRACK 01 AUDIO\nINDEX 01 00:00:00\n");
            var scan = new GameScanner().Scan(source);
            Require(scan.Candidates.Single().Packages.SequenceEqual([cue]) && !scan.HasUnexplainedLargeArchives &&
                scan.Candidates.Single().PackageCoverage.Single().Source == "album.cue", "The BIN companion leaked into scan coverage.");
            scan = new GameScanner(null, [bin]).Scan(source);
            Require(!scan.Candidates.Any(candidate => candidate.Packages.Contains(cue)), "A CUE was allowed to use an excluded file.");
            File.Delete(cue);
            Require(new GameScanner().Scan(source).HasUnexplainedLargeArchives, "An unrelated bare BIN was silently claimed.");
        });

        test("TASK-069 descriptor ownership prevents a verified ISO companion from becoming a second package", () =>
        {
            string source = Source(work, "companion-iso");
            string cue = Path.Combine(source, "album.cue");
            File.WriteAllBytes(Path.Combine(source, "album.iso"), Task069IsoCueFixtures.CreateCookedIso());
            File.WriteAllText(cue, "FILE album.iso BINARY\nTRACK 01 MODE1/2048\nINDEX 01 00:00:00\n");
            File.Copy(cue, Path.Combine(source, "duplicate.cue"));
            var project = Extract(source, ["album.cue"]);
            Coverage(project, "album.cue", "BIN/CUE", 1);
            VerifyFile(project, "album.cue", IsoName, IsoData);
        });

        test("TASK-069 changing a companion after scan cannot expand the approved source list", () =>
        {
            string source = Source(work, "companion-scope");
            string cue = Path.Combine(source, "scope.cue");
            string excluded = Path.Combine(source, "excluded.bin");
            byte[] image = Task069IsoCueFixtures.CreateCookedIso();
            File.WriteAllBytes(Path.Combine(source, "approved.bin"), image);
            File.WriteAllBytes(excluded, image);
            const string tracks = " BINARY\nTRACK 01 MODE1/2048\nINDEX 01 00:00:00\n";
            File.WriteAllText(cue, "FILE approved.bin" + tracks);
            var candidate = new GameScanner(null, [excluded]).Scan(source).Candidates.Single();
            File.WriteAllText(cue, "FILE excluded.bin" + tracks);
            Reject<InvalidDataException>(() => DiscImages.Read(cue, source, default, candidate.DiscCompanions[cue]).ToArray());
            var project = new ExtractionService().Extract(candidate, source + "-output");
            Require(project.Assets.Count == 0 && !project.Document.SourceFingerprints.ContainsKey(excluded),
                "Extraction read a replacement companion excluded by the scan.");
        });

        test("TASK-069 cue companion and source path reject traversal, devices and real junctions", () =>
        {
            string source = Source(work, "paths");
            string outside = Source(work, "path-target");
            File.WriteAllBytes(Path.Combine(outside, "image.bin"), new byte[AudioSector]);
            string link = Path.Combine(source, "alias.bin");
            if (OperatingSystem.IsWindows()) Task045EngineUpdateHardeningTests.CreateJunction(link, outside);
            else Directory.CreateSymbolicLink(link, outside);
            try
            {
                string cue = Path.Combine(source, "unsafe.cue");
                foreach (string name in new[] { "../path-target/image.bin", "alias.bin/image.bin", "alias.bin", "NUL.bin" })
                {
                    File.WriteAllText(cue, $"FILE \"{name}\" BINARY\nTRACK 01 AUDIO\nINDEX 01 00:00:00\n");
                    Reject<InvalidDataException>(() => DiscImages.Open(cue, source, default));
                }
                Reject<InvalidDataException>(() => DiscPaths.Open(Path.Combine(link, "image.bin")).Dispose());
                Require(new GameScanner().Scan(source).Candidates.All(candidate => !candidate.Packages.Contains(cue)),
                    "The scan accepted a reparse-point companion.");
            }
            finally { Directory.Delete(link); }
        });

        test("TASK-069 2336 XA, 2324 cooked Form 2 and 2048 cooked Form 1 map logical blocks", () =>
        {
            string source = Source(work, "blocks");
            byte[] iso = Task069IsoCueFixtures.CreateCookedIso();
            int count = iso.Length / Block;
            foreach (var (size, mode, offset) in new[] { (2336, TrackMode.Mode2, 8), (2324, TrackMode.Mode2Form2, 0), (2048, TrackMode.Mode2Form1, 0) })
            {
                string path = Path.Combine(source, $"sector-{size}.bin");
                var stored = new byte[count * size];
                for (int i = 0; i < count; i++)
                {
                    if (size == 2336) stored[i * size + 2] = stored[i * size + 6] = 8;
                    iso.AsSpan(i * Block, Block).CopyTo(stored.AsSpan(i * size + offset));
                }
                File.WriteAllBytes(path, stored);
                var track = new TrackInfo(1, path, 0, count, mode, size);
                using var reader = new DiscSectorReader(track);
                var directory = IsoDiscFileSystem.Read(reader, source, default)!;
                using var payload = DiscPayloads.OpenFile(track, directory.Files.Single(), default);
                Require(payload.Length == IsoData.Length && ReadAll(payload).AsSpan().SequenceEqual(IsoData), "Sector stride or payload offset shifted file data.");
            }
        });

        test("TASK-069 CD-DA stream supports unaligned seeks, subchannels and exact 16-bit byte swap", () =>
        {
            string source = Source(work, "seek-wave");
            string path = Path.Combine(source, "stream.bin");
            byte[] physical = new byte[3 * 2448];
            byte[] expected = new byte[3 * AudioSector];
            for (int frame = 0; frame < 3; frame++)
            {
                var span = physical.AsSpan(frame * 2448, 2448);
                span[AudioSector..].Fill(0xe9);
                for (int i = 0; i < AudioSector; i++) span[i] = (byte)(frame * 37 + i * 13);
                for (int i = 0; i < AudioSector; i++) expected[frame * AudioSector + i] = span[i ^ 1];
            }
            File.WriteAllBytes(path, physical);
            var track = new TrackInfo(1, path, 0, 3, TrackMode.Audio, 2448, SwapAudio: true);
            using var wave = DiscPayloads.OpenWave(track, default);
            Require(AudioProof.CompletePcm(wave, default), "The streamed WAV does not pass AudioProof.");
            wave.Position = 44 + AudioSector - 3;
            Span<byte> across = stackalloc byte[11];
            wave.ReadExactly(across);
            Require(across.SequenceEqual(expected.AsSpan(AudioSector - 3, across.Length)), "Odd seek across sectors swapped the wrong sample bytes.");
            wave.Position = 44;
            Require(ReadAll(wave).AsSpan().SequenceEqual(expected), "Audio included subchannel data or wrong byte order.");
        });

        test("TASK-069 normal extraction streams a 257 MiB file starting beyond the 2 GiB offset", () => LargeExtraction(work));

        test("TASK-069 short or long stream fails safely and does not overwrite an existing target", () =>
        {
            string source = Source(work, "payload-errors");
            string target = Path.Combine(source, "target.bin");
            File.WriteAllBytes(target, [8]);
            Reject<EndOfStreamException>(() => SafeFiles.CopyPayload(() => new MemoryStream([1]), 2, target, default));
            Reject<InvalidDataException>(() => SafeFiles.CopyPayload(() => new MemoryStream([1, 2]), 1, target, default));
            Require(File.ReadAllBytes(target).AsSpan().SequenceEqual(new byte[] { 8 }) && Directory.GetFiles(source).Length == 1,
                "A failed streamed file replaced the target or left temporary data.");
        });
    }

    private static void LargeExtraction(string work)
    {
        string source = Source(work, "large");
        string image = Path.Combine(source, "large.iso");
        const int first = (int)(2L * 1024 * 1024 * 1024 / Block) + 2;
        const int byteCount = 257 * 1024 * 1024;
        const int volume = first + byteCount / Block;
        byte[] start = Task069IsoCueFixtures.CreateCookedIso();
        Both32(start.AsSpan(16 * Block + 80), volume);
        Both32(start.AsSpan(20 * Block + 70), first);
        Both32(start.AsSpan(20 * Block + 78), byteCount);
        "LARGE.BIN;1"u8.CopyTo(start.AsSpan(20 * Block + 101));
        string? extracted = null;
        try
        {
            string expected;
            using (var disk = File.Create(image))
            {
                disk.SetLength((long)volume * Block);
                disk.Write(start);
                disk.Position = (long)first * Block;
                disk.Write("first"u8);
                disk.Position = disk.Length - 4;
                disk.Write("last"u8);
                disk.Position = (long)first * Block;
                expected = Convert.ToHexString(SHA256.HashData(disk));
            }
            var project = Extract(source, ["large.iso"]);
            Coverage(project, "large.iso", "ISO9660", 1);
            var asset = project.Assets.Single();
            extracted = asset.RawPath;
            Require(asset.Name == "LARGE.BIN" && asset.DecodedSize == byteCount && SafeFiles.HashFile(extracted) == expected,
                "Large ISO entry lost bytes, truncated the physical offset, or failed streaming extraction.");
        }
        finally
        {
            File.Delete(image);
            if (extracted != null) File.Delete(extracted);
        }
    }

    private static void Both32(Span<byte> value, int number)
    {
        BinaryPrimitives.WriteInt32LittleEndian(value, number);
        BinaryPrimitives.WriteInt32BigEndian(value[4..], number);
    }

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name + " for invalid disc data.");
    }

    private static string Source(string root, string name) => Directory.CreateDirectory(Path.Combine(root, name + "-source")).FullName;

    private static ProjectSession Extract(string source, IEnumerable<string> files)
    {
        var scan = new GameScanner().Scan(source);
        var candidate = GameScanner.SelectDefaultExtractionCandidate(scan.Candidates, scoped: false);
        Require(candidate is { EngineId: "catalog-archives", CanExtract: true },
            "The normal scan did not supply an optical-disc extraction candidate. " + string.Join("; ", scan.Notes));
        Require(candidate!.Packages.Select(path => Path.GetFileName(path)).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(files) &&
            candidate.PackageReaders.Values.All(value => value == DiscImages.ReaderKey) && candidate.IndependentSources.Count == 0 &&
            !scan.HasUnexplainedLargeArchives, "The native candidate duplicated or omitted a disc or companion: " +
            string.Join(", ", candidate.Packages.Select(path => Path.GetFileName(path))));
        return new ExtractionService().Extract(candidate, source + "-output");
    }

    private static void Coverage(ProjectSession project, string package, string format, int count)
    {
        var coverage = project.Document.PackageCoverage.Single(entry => entry.Source == package);
        Require(coverage.Format == format && coverage.DirectoryEntries == count && coverage.Exported == count && !coverage.Incomplete,
            $"{package}: expected complete {format} coverage {count}, got {coverage.Format} {coverage.Exported}/{coverage.DirectoryEntries} ({coverage.Warning}).");
    }

    private static AssetRecord Asset(ProjectSession project, string package, string name) =>
        project.Assets.Single(asset => asset.Package == package && asset.OriginalName == name);

    private static void VerifyFile(ProjectSession project, string package, string name, byte[] expected) =>
        Require(File.ReadAllBytes(Asset(project, package, name).RawPath).AsSpan().SequenceEqual(expected), $"{package} data {name} changed.");

    private static void VerifyWave(ProjectSession project, string package, int track, byte[] expected)
    {
        var asset = Asset(project, package, $"Tracks/Track{track:D2}.wav");
        using var wave = File.OpenRead(asset.RawPath);
        Require(asset.Kind == "audio" && asset.ArchiveLayout == "CD-DA" && wave.Length == 44 + expected.Length &&
            AudioProof.CompletePcm(wave, default), $"{package} track {track} failed PCM WAV validation.");
        wave.Position = 44;
        Require(ReadAll(wave).AsSpan().SequenceEqual(expected), $"{package} track {track} PCM changed.");
    }

    private static byte[] ReadAll(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
