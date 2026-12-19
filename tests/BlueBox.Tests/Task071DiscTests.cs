using System.Buffers.Binary;
using System.IO;
using BlueBox.Core;
using BlueBox.Core.Workflows;

namespace BlueBox.Tests;

internal static class Task071DiscTests
{
    private const uint KnownSizeKey = 0xAA55AA55;
    private const uint KnownOffsetKey = 0x55AA55AA;
    private const string StagePrefix = ".bluebox-disc-staging-";

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task071-disc")).FullName;
        byte[] picture = Task024ProjectTests.Picture(31);

        test("TASK-071 optical AI5WIN validates the complete directory and isolates installer shells", () =>
        {
            byte[] archive = Ai5(0x55, KnownSizeKey, KnownOffsetKey, ("CELL.PNG", picture), ("FACE.PNG", picture));
            string image = WriteIso(work, "hybrid", ("GALLERY.ARC", archive), ("SETUP.EXE", "installer"u8.ToArray()),
                ("DATA1.CAB", "catalog"u8.ToArray()), ("_ISDEL.EXE", "uninstall"u8.ToArray()),
                ("SETUP.INS", "setup script"u8.ToArray()), ("LAYOUT.BIN", "setup layout"u8.ToArray()),
                ("DIRECTX/DXSETUP.EXE", "driver installer"u8.ToArray()), ("DIRECTX/VIDEO.DLL", "driver"u8.ToArray()),
                ("GAME/DIRECTX/NOTICE.TXT", "actual game notes"u8.ToArray()), ("GAME/README.TXT", "game"u8.ToArray()),
                ("README.TXT", "manual"u8.ToArray()));
            var candidate = Scan(image);
            var disc = candidate.OpticalDiscs.Single();
            Check(disc.Installer == null && !disc.Limited && disc.Archives.Single() is
                { Path: "GALLERY.ARC", Format: "ARC/AI5WIN", EngineId: "catalog-archives" }, disc.Description);
            string output = Path.Combine(work, "hybrid", "export");
            var project = Extract(candidate, output);
            var child = project.Document.PackageCoverage.Single(row => row.Format == "ARC/AI5WIN");
            Check(child.Source == "game.iso!/GALLERY.ARC" && child.ExportedContent == 2 && !child.Incomplete,
                "The nested AI5WIN package did not yield two checked images.");
            var optical = project.Document.PackageCoverage.Single(row => row.Source == "game.iso");
            Check(optical.ExpandedDiscMembers == 1 && optical.OmittedDiscMembers == 7 && !optical.Incomplete,
                "The optical coverage conflated expanded and intentionally omitted members.");
            Check(project.Assets.Count(asset => asset.Name.EndsWith(".PNG", StringComparison.OrdinalIgnoreCase) &&
                File.ReadAllBytes(asset.RawPath).AsSpan().SequenceEqual(picture)) == 2,
                "An AI5WIN image changed on extraction.");
            Check(project.Assets.Any(asset => asset.Name == "GAME/DIRECTX/NOTICE.TXT") &&
                project.Assets.Any(asset => asset.Name == "README.TXT") &&
                project.Assets.All(asset => !IsShell(asset.Name) && asset.Name != "GALLERY.ARC"),
                "An installer artifact was exported or ordinary disc data was filtered.");
            Check(Stages(output) == 0, "A disc staging directory survived the workflow.");
        });

        test("TASK-071 optical AI5WIN rejects overlapping, duplicated and unsafe directory rows", () =>
        {
            byte[] overlap = Ai5(0x55, KnownSizeKey, KnownOffsetKey, ("A.PNG", picture), ("B.PNG", picture));
            overlap.AsSpan(28, 4).CopyTo(overlap.AsSpan(56, 4));
            byte[] duplicate = Ai5(0x55, KnownSizeKey, KnownOffsetKey, ("A.PNG", picture), ("A.PNG", picture));
            byte[] traversal = Ai5(0x55, KnownSizeKey, KnownOffsetKey, ("A.PNG", picture), ("../B.PNG", picture));
            string image = WriteIso(work, "bad-entries", ("OVERLAP.ARC", overlap), ("DUPLICATE.ARC", duplicate),
                ("UNSAFE.ARC", traversal), ("SETUP.EXE", "installer"u8.ToArray()), ("DATA1.CAB", "catalog"u8.ToArray()),
                ("DIRECTX/DXSETUP.EXE", "driver"u8.ToArray()));
            var candidate = Scan(image);
            var disc = candidate.OpticalDiscs.Single();
            Check(disc is { PackageCount: 0, Installer: "InstallShield", Limited: false }, disc.Description);
            string output = Path.Combine(work, "bad-entries", "export");
            var project = Extract(candidate, output);
            Check(project.Assets.Any(asset => asset.Name == "DIRECTX/DXSETUP.EXE") && Stages(output) == 0,
                "The direct installation-disc route did not preserve visible members.");
        });

        test("TASK-071 optical AI5WIN infers an unknown tightly packed scheme with two verified media headers", () =>
        {
            byte[] inferred = Ai5(0x93, 0x13572468, 0x24681357, ("A.PNG", picture), ("B.PNG", picture));
            byte[] spoof = Ai5(0x93, 0x13572468, 0x24681357, ("A.PNG", picture), ("B.PNG", new byte[picture.Length]));
            string image = WriteIso(work, "inferred", ("PICTURES.ARC", inferred), ("SPOOF.ARC", spoof));
            var disc = Scan(image).OpticalDiscs.Single();
            Check(disc.Archives.Single() is { Path: "PICTURES.ARC", Format: "ARC/AI5WIN" }, disc.Description);
        });

        test("TASK-071 optical AI5WIN rejects a directory beyond the per-member budget and continues scanning", () =>
        {
            byte[] tiny = [1];
            byte[] oversized = Ai5(0x55, KnownSizeKey, KnownOffsetKey, Enumerable.Range(0, 10_000)
                .Select(index => ($"{index:D5}.dat", tiny)).ToArray());
            byte[] valid = Ai5(0x55, KnownSizeKey, KnownOffsetKey, ("CELL.PNG", picture));
            string image = WriteIso(work, "budget", ("A.ARC", oversized), ("B.ARC", valid));
            var disc = Scan(image).OpticalDiscs.Single();
            Check(disc.Limited && disc.Archives.Single() is { Path: "B.ARC", Format: "ARC/AI5WIN" },
                "A large directory suppressed the probe of a different member or was accepted from a partial index.");
        });

        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_TASK071_ISAKU") is { Length: > 0 } source)
            test("TASK-071 real Isaku ISO expands all five AI5WIN archives and omits driver payloads", () => VerifyRetail(work, source));
    }

    private static void VerifyRetail(string work, string image)
    {
        var expected = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["BG.ARC"] = 648, ["DATA.ARC"] = 536, ["MES.ARC"] = 284, ["MUSIC.ARC"] = 105, ["VOICE.ARC"] = 8286
        };
        var candidate = Scan(image);
        var disc = candidate.OpticalDiscs.Single();
        Check(disc.Installer == null && disc.Archives.All(row => row.Format == "ARC/AI5WIN") &&
            expected.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(disc.Archives.Select(row => row.Path)), disc.Description);
        string output = Path.Combine(work, "real-isaku");
        var project = Extract(candidate, output);
        var nested = project.Document.PackageCoverage.Where(row => row.Format == "ARC/AI5WIN").ToArray();
        Check(nested.Length == expected.Count && nested.All(row => !row.Incomplete && row.RejectedEntries == 0 &&
            row.ExportedContent == expected[row.Source[(row.Source.IndexOf("!/", StringComparison.Ordinal) + 2)..]]),
            string.Join(", ", nested.Select(row => $"{row.Source} {row.ExportedContent}/{row.DirectoryEntries} rejected={row.RejectedEntries}")));
        Check(project.Assets.All(asset => !IsShell(asset.Name)) && Stages(output) == 0,
            "Driver, installer or staging files survived the real extraction.");
        DataJson.Save(Path.Combine(work, "isaku-metrics.json"), new
        {
            scan = disc, archives = nested, projectAssets = project.Assets.Count,
            optical = project.Document.PackageCoverage.Single(row => row.Source == Path.GetFileName(image)),
            parsedLines = project.Lines.Count, namedLines = project.Lines.Count(line => !string.IsNullOrWhiteSpace(line.Speaker)),
            confirmedVoice = project.Lines.Count(line => line.VoicePaths.Count > 0), stageDirectories = Stages(output)
        });
    }

    private static bool IsShell(string name) => name.StartsWith("DIRECTX/", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(name).ToUpperInvariant() is "SETUP.EXE" or "AUTORUN.EXE" or "UNINST.EXE" or "_ISDEL.EXE" or
            "DATA1.CAB" or "SETUP.INS" or "LAYOUT.BIN";

    private static int Stages(string root) => Directory.EnumerateDirectories(root, StagePrefix + "*", SearchOption.AllDirectories).Count();

    private static string WriteIso(string work, string label, params (string Path, byte[] Data)[] contents)
    {
        string folder = Directory.CreateDirectory(Path.Combine(work, label, "source")).FullName;
        string path = Path.Combine(folder, "game.iso");
        File.WriteAllBytes(path, Task070DiscFixtures.Iso(contents));
        return path;
    }

    private static GameCandidate Scan(string path)
    {
        var scan = new GameScanner().Scan(path);
        return GameScanner.SelectDefaultExtractionCandidate(scan.Candidates, scoped: false) ??
            throw new InvalidOperationException("No optical entry was selected. " + string.Join(", ", scan.Notes));
    }

    private static ProjectSession Extract(GameCandidate candidate, string output) =>
        Task.Run(() => ProjectWorkflow.ExtractAsync(candidate, output, autoCompose: false, enableSemantic: false))
            .GetAwaiter().GetResult().Project;

    private static byte[] Ai5(byte nameKey, uint sizeKey, uint offsetKey, params (string Name, byte[] Body)[] entries)
    {
        const int nameWidth = 20;
        const int rowWidth = nameWidth + 8;
        int dataAt = 4 + entries.Length * rowWidth;
        var archive = new byte[dataAt + entries.Sum(entry => entry.Body.Length)];
        BinaryPrimitives.WriteInt32LittleEndian(archive, entries.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            var row = archive.AsSpan(4 + i * rowWidth, rowWidth);
            DataJson.Japanese.GetBytes(entry.Name, row[..nameWidth]);
            for (int j = 0; j < nameWidth; j++) row[j] ^= nameKey;
            BinaryPrimitives.WriteUInt32LittleEndian(row[nameWidth..], (uint)entry.Body.Length ^ sizeKey);
            BinaryPrimitives.WriteUInt32LittleEndian(row[(nameWidth + 4)..], (uint)dataAt ^ offsetKey);
            entry.Body.CopyTo(archive, dataAt);
            dataAt += entry.Body.Length;
        }
        return archive;
    }

    private static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }
}
