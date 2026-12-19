using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using BlueBox.Core;
using BlueBox.Desktop;

internal static partial class Task061CpkTelemetryCoverageAndFallbackTests
{
    private const int TelemetryMiB = 1024 * 1024;
    private static readonly byte[] TelemetryArchiveMagic = [0xfa, 0, 0x8e, 3, 0x0c, 0, 0xd2, 0];

    private static void RunCoverage(string work, Action<string, Action> test, Action<Task> pump)
    {
        test("TASK-061 scan-skipped known archives are incomplete, excluding temporary and placeholder rows", () =>
        {
            var row = new PackageCoverage { Source = "private-main.cpk", Format = "CRI CPK" };
            CheckCoverage(DesktopTelemetry.IsIncompleteArchive(row), "The unread known archive did not qualify without an extraction attempt.");
            CheckCoverage(!DesktopTelemetry.IsIncompleteArchive(new() { Format = "CRI CPK", Temporary = true }) &&
                !DesktopTelemetry.IsIncompleteArchive(new() { Format = "待识别封包" }) &&
                !DesktopTelemetry.IsIncompleteArchive(new() { Format = "EXE" }) &&
                !DesktopTelemetry.IsIncompleteArchive(new()), "A temporary or placeholder source qualified as a failed archive.");
            CheckCoverage(!DesktopTelemetry.IsIncompleteArchive(new() { Format = "XP3", Attempted = true, DirectoryReadable = true,
                DirectoryEntries = 1, Exported = 1 }), "A complete archive qualified as a failure.");
        });

        test("TASK-061 a known unread archive produces a sanitized directory failure with an empty or PE-only owner", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "unread-archive-payload")).FullName;
            const string main = "private-main.cpk";
            WriteTelemetryData(Path.Combine(root, main), 128);
            string launcher = Path.Combine(root, "launcher.exe");
            var row = new PackageCoverage { Source = main, Format = "CRI CPK" };
            foreach (var game in new GameCandidate[]
            {
                new() { Root = root },
                new() { Root = root, EngineId = "catalog-archives", Packages = [launcher], PackageReaders = { [launcher] = "EXE" } },
                new() { Root = root, EngineId = "catalog-archives", AdditionalEntrances =
                    [new() { Root = root, Packages = [Path.Combine(root, main)] }] }
            })
            {
                var failure = DesktopTelemetry.ArchiveFailure(game, row);
                CheckCoverage(failure.EngineId.Length > 0, "Directory coverage lost the engine label in a mixed or ownerless extraction.");
                var envelope = TelemetrySanitizer.CreateExtractFailure(failure);
                using var serialized = JsonDocument.Parse(TelemetrySanitizer.ValidateAndSerialize(envelope));
                var payload = serialized.RootElement.GetProperty("payload");
                CheckCoverage(payload.GetProperty("format").GetString() == "CRI CPK" &&
                    payload.GetProperty("errorCategory").GetString() == "invalid-data" &&
                    payload.GetProperty("errorStage").GetString() == "directory" &&
                    !serialized.RootElement.GetRawText().Contains(main, StringComparison.Ordinal),
                    "The unread archive's sanitized report did not retain its format and directory failure.");
            }
        });

        test("TASK-061 a scanned CPK with an unreadable directory is reported after extracting the launcher", () =>
        {
            string archive = WriteCpk(work, "coverage-skipped-cpk", null, CpkExtendedItoc(true),
                (CpkContentOffset, CpkPayloads().Plain));
            string root = Path.GetDirectoryName(archive)!;
            var archiveOnly = new GameScanner(null, null, Path.Combine(work, "empty-telemetry-portable")).Scan(root);
            CheckCoverage(archiveOnly.CanReportUnknownEngine && (archiveOnly.TrialFolder?.CanTrial == true ||
                archiveOnly.Candidates.Any(candidate => candidate.CanTrial)),
                "The unread archive alone disabled the normal recovery trial.");
            string launcher = Path.Combine(root, "launcher.exe");
            File.WriteAllBytes(launcher, CoverageLauncher());
            WriteTelemetryData(Path.Combine(root, "unidentified.dat"), 128);

            using var fixture = new Task056TelemetryUiTests.TelemetryWindowFixture(work, "coverage-cpk-window", pump, enabled: true);
            var scan = fixture.Scan(root);
            var game = scan.Candidates.Single(candidate => candidate.CanExtract && candidate.PackageReaders.GetValueOrDefault(launcher) == "EXE");
            fixture.Extract();
            CheckCoverage(game.PackageCoverage.Any(row => row.Source == Path.GetFileName(archive) && row.Format == "CPK" && !row.DirectoryReadable) &&
                !game.Packages.Contains(archive, StringComparer.OrdinalIgnoreCase),
                "The recognized CPK directory failure did not reach the selected launcher coverage.");
            CheckSkippedArchiveExtraction(fixture, Path.GetFileName(archive), "CPK");
        });

        test("TASK-061 only companion-qualified BIN/HED failures follow the selected official entry", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "coverage-skipped-hed")).FullName;
            string archive = Path.Combine(root, "cg.bin");
            WriteTelemetryData(archive, 128);
            File.WriteAllBytes(Path.Combine(root, "cg.pak"), "hed\0\u0001\0\0\0"u8.ToArray());
            File.WriteAllText(Path.Combine(root, "avking.map"), "//BG FILES = 1\nimage.bmp\n");
            WriteTelemetryData(Path.Combine(root, "voice.bin"), 128);
            File.WriteAllBytes(Path.Combine(root, "voice.pak"), new byte[8]);
            File.WriteAllBytes(Path.Combine(root, "launcher.exe"), CoverageLauncher());
            string xp3 = Path.Combine(root, "readable.xp3");
            File.WriteAllBytes(xp3, Xp3Tests.MakeOrdinary(("gfx/exported.png", CoveragePng(), false)));

            using var fixture = new Task056TelemetryUiTests.TelemetryWindowFixture(work, "coverage-hed-window", pump, enabled: true);
            var scan = fixture.Scan(root);
            var game = scan.Candidates.Single(candidate => candidate.EngineId == "kirikiri" && candidate.Packages.Contains(xp3));
            fixture.Extract();
            CheckCoverage(game.PackageCoverage.Any(row => row.Source == "cg.bin" && row.Format == "BIN/HED" && !row.DirectoryReadable),
                "The failed BIN/HED directory did not follow the selected XP3 entry's coverage.");
            CheckCoverage(game.PackageCoverage.All(row => row.Source != "voice.bin" || row.Format == "待识别封包"),
                "A same-named .pak without the HED signature was promoted to known BIN/HED coverage.");
            CheckSkippedArchiveExtraction(fixture, "cg.bin", "BIN/HED");
        });

        test("TASK-061 loose media and readable official archives do not trigger unknown-engine collection", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "recognized-telemetry-input")).FullName;
            string loose = Directory.CreateDirectory(Path.Combine(root, "loose")).FullName;
            byte[] png = CoveragePng();
            File.WriteAllBytes(Path.Combine(loose, "picture.png"), png);
            var scanner = new GameScanner(null, null, Path.Combine(root, "portable"));
            CheckCoverage(!scanner.Scan(loose).CanReportUnknownEngine, "A media-only directory was marked as an unknown engine.");
            WriteTelemetryData(Path.Combine(loose, "opaque.dat"), 10 * TelemetryMiB);
            CheckCoverage(scanner.Scan(loose).CanReportUnknownEngine, "A loose image was mistaken for a readable main archive.");

            string official = Directory.CreateDirectory(Path.Combine(root, "official")).FullName;
            File.WriteAllBytes(Path.Combine(official, "main.xp3"), Xp3Tests.MakeOrdinary(("gfx/valid.png", png, false)));
            WriteTelemetryData(Path.Combine(official, "opaque.dat"), 10 * TelemetryMiB);
            var scan = scanner.Scan(official);
            CheckCoverage(scan.Candidates.Any(candidate => candidate.PackageCoverage.Any(row => row.Format == "XP3" && row.DirectoryReadable)) &&
                !scan.CanReportUnknownEngine, "A directory with a readable official XP3 was wrongly marked as unknown.");
        });

        test("TASK-061 the two unread archive size thresholds apply even when a launcher can extract", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "launcher-telemetry-input")).FullName;
            File.WriteAllBytes(Path.Combine(root, "launcher.exe"), CoverageLauncher());
            WriteTelemetryData(Path.Combine(root, "opaque-main.dat"), 9 * TelemetryMiB);
            string segment = Path.Combine(root, "opaque-part.dat");
            WriteTelemetryData(segment, TelemetryMiB - 1);
            WriteTelemetryData(Path.Combine(root, "runtime.dll"), 2 * TelemetryMiB);
            var scanner = new GameScanner(null, null, Path.Combine(work, "empty-telemetry-portable"));
            var below = scanner.Scan(root);
            CheckCoverage(below.Candidates.Any(candidate => !candidate.CanTrial && candidate.CanStart &&
                candidate.PackageReaders.Values.Contains("EXE")) && !below.CanReportUnknownEngine,
                "A subthreshold archive or supporting binary counted toward the minimum.");

            WriteTelemetryData(segment, TelemetryMiB);
            using var fixture = new Task056TelemetryUiTests.TelemetryWindowFixture(work, "launcher-coverage", pump);
            var scan = fixture.Scan(root);
            CheckCoverage(scan.CanReportUnknownEngine && fixture.Banner == Visibility.Collapsed,
                "An extractable launcher either masked an unread main archive or displayed the prompt.");
            CheckCoverage(HasCoverageMagic(TelemetrySanitizer.CreateUnknownEngine(scan), ".dat"),
                "The scan inventory omitted the unread archive's extension or technical magic.");
        });

        test("TASK-061 verified declarative extraction supplies an automatic clue and keeps the banner hidden", () =>
        {
            string root = Directory.CreateDirectory(Path.Combine(work, "local-telemetry-input")).FullName;
            string archive = Path.Combine(root, "content.bbx61");
            byte[] png = CoveragePng();
            const int directory = 128, payload = directory + 24;
            using (var writer = new BinaryWriter(File.Create(archive)))
            {
                writer.Write(TelemetryArchiveMagic);
                writer.Write(1);
                writer.BaseStream.Position = directory;
                writer.Write("witness.png"u8);
                writer.BaseStream.Position = directory + 16;
                writer.Write(payload);
                writer.Write(png.Length);
                writer.Write(png);
                writer.BaseStream.SetLength(64 * 1024);
            }
            string portable = Path.Combine(work, "local-coverage", "portable");
            string staging = Directory.CreateDirectory(Path.Combine(work, "local-telemetry-evidence")).FullName;
            File.WriteAllBytes(Path.Combine(staging, "witness.png"), png);
            string evidence = Path.Combine(work, "local-telemetry-project");
            new AgentCommands(portable).Ingest(staging, evidence, sourceRoot: root);
            var store = new LocalEngineStore(portable);
            var draft = store.Propose(new LocalEngineProposal
            {
                Name = "Coverage fixture", EngineId = "fixture-061-coverage", ExecutionKind = "declarative-archive",
                Extensions = [".bbx61"], MagicHex = Convert.ToHexString(TelemetryArchiveMagic),
                Summary = "Fixture with one verified PNG and bounded directory.",
                DeclarativeSpec = new()
                {
                    Count = new() { Offset = 8, Width = 4 }, DirectoryOffset = directory,
                    Entries = new()
                    {
                        RecordSize = 24, NameLength = 16, Offset = new() { Offset = 16, Width = 4 },
                        StoredLength = new() { Offset = 20, Width = 4 }
                    }
                }
            }, archive, evidence);
            store.ConfirmProposal(draft.Id);

            using (var fixture = new Task056TelemetryUiTests.TelemetryWindowFixture(work, "local-coverage", pump))
            {
                var scan = fixture.Scan(root);
                CheckCoverage(scan.Candidates.Any(candidate => candidate.ResolutionTier == LocalEngineResolution.Mechanical && candidate.CanExtract),
                    "The declarative archive did not provide a verified mechanical extraction route.");
                CheckCoverage(scan.CanReportUnknownEngine && fixture.Banner == Visibility.Collapsed,
                    "The mechanical extraction route hid the official coverage gap or displayed the prompt.");
                var saved = JsonSerializer.Deserialize<ScanResult>(JsonSerializer.Serialize(scan, DataJson.Options), DataJson.Options)!;
                CheckCoverage(HasCoverageMagic(TelemetrySanitizer.CreateUnknownEngine(saved), ".bbx61"),
                    "A mechanical candidate without the transient inventory lost its declared source.");
            }
            using var optedIn = new Task056TelemetryUiTests.TelemetryWindowFixture(work, "local-coverage", pump, enabled: true);
            optedIn.Scan(root);
            optedIn.Wait(() => optedIn.Requests.Count == 1);
            var sent = optedIn.Requests.Single();
            CheckCoverage(sent.GetProperty("kind").GetString() == "unknown-engine" &&
                sent.GetProperty("submissionMode").GetString() == "auto" && HasCoverageMagic(sent.GetProperty("payload"), ".bbx61"),
                "The Desktop scan did not automatically send the path-free local archive clue.");
        });

        test("TASK-061 one extraction queues two distinct failures in severity order", () =>
        {
            using var fixture = new Task056TelemetryUiTests.TelemetryWindowFixture(work, "coverage-ranking", pump, enabled: true, holdResponse: true);
            string root = Directory.CreateDirectory(Path.Combine(work, "coverage-ranking-input")).FullName;
            var game = new GameCandidate { Root = root, EngineId = "catalog-archives" };
            PackageCoverage[] coverage =
            [
                new() { Source = "many.zip", Format = "ZIP", Attempted = true, DirectoryReadable = true, DirectoryEntries = 200, RejectedEntries = 100 },
                new() { Source = "unread-small.cpk", Format = "CRI CPK", Attempted = true },
                new() { Source = "partial.xp3", Format = "XP3", Attempted = true, DirectoryReadable = true, DirectoryEntries = 400, RejectedEntries = 200 },
                new() { Source = "unread-large.cpk", Format = "CRI CPK", Attempted = true, RejectedEntries = 8 },
                new() { Source = "fewer.bin", Format = "BIN/HED", Attempted = true, DirectoryReadable = true, DirectoryEntries = 20, RejectedEntries = 5 }
            ];
            // The two CPK entries otherwise have distinct wire fingerprints. One must still be excluded within this run.
            WriteTelemetryData(Path.Combine(root, coverage[1].Source), 128);
            WriteTelemetryData(Path.Combine(root, coverage[3].Source), TelemetryMiB);
            typeof(MainWindow).GetMethod("CollectExtractionTelemetry", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(fixture.Window, [game, coverage, null]);
            fixture.Wait(() => fixture.Outbox.GetSummary().PendingCount >= 2 && fixture.Requests.Count == 1);
            fixture.Reply.TrySetResult(true);
            fixture.Wait(() => fixture.Requests.Count >= 2);
            JsonElement[] sent = fixture.Requests.Select(request => request.GetProperty("payload")).ToArray();
            CheckCoverage(sent is [var directoryFailure, var entryFailure] && directoryFailure.GetProperty("format").GetString() == "CRI CPK" &&
                directoryFailure.GetProperty("errorStage").GetString() == "directory" &&
                directoryFailure.GetProperty("rejectedEntries").GetInt64() == 8 && entryFailure.GetProperty("format").GetString() == "XP3",
                "Directory priority, the impact tie-breaker, or tuple deduplication selected the wrong reports.");
        });
    }

    private static byte[] CoveragePng() => PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [19, 52, 91, 255] });

    private static void CheckSkippedArchiveExtraction(Task056TelemetryUiTests.TelemetryWindowFixture fixture, string source, string format)
    {
        var session = fixture.Window.CurrentSession;
        CheckCoverage(session is { Assets.Count: > 0 } && session.Document.PackageCoverage.Any(row =>
            row.Source == source && row.Format == format && !row.DirectoryReadable && !row.Attempted) &&
            session.Document.PackageCoverage.Any(row => row.DirectoryReadable && row.Exported > 0),
            "The extraction did not retain the skipped archive and the successfully exported source.");
        fixture.Wait(() => fixture.Outbox.GetSummary().SentCount == 1);
        var request = fixture.Requests.Single();
        var payload = request.GetProperty("payload");
        CheckCoverage(request.GetProperty("kind").GetString() == "extract-failure" &&
            payload.GetProperty("format").GetString() == format && payload.GetProperty("errorStage").GetString() == "directory" &&
            payload.GetProperty("errorCategory").GetString() == "invalid-data" &&
            !request.GetRawText().Contains(source, StringComparison.OrdinalIgnoreCase),
            "The queued extraction failure omitted the recognized format, stage or category, or exposed the source path.");
    }

    private static bool HasCoverageMagic(TelemetryEventEnvelope envelope, string extension) => HasCoverageMagic(envelope.Payload, extension);

    private static bool HasCoverageMagic(JsonElement payload, string extension) => payload.GetProperty("magicSamples").EnumerateArray()
        .Any(sample => sample.GetProperty("extension").GetString() == extension &&
            sample.GetProperty("headHex").GetString()!.StartsWith("fa008e030c00d200", StringComparison.Ordinal));

    private static void WriteTelemetryData(string path, long length)
    {
        using var file = File.Create(path);
        file.Write(TelemetryArchiveMagic);
        file.SetLength(length);
    }

    private static byte[] CoverageLauncher()
    {
        byte[] image = LiveMakerVffTests.WrapPe([], out _, trailer: false);
        const int section = 0x178, directory = 0x200, address = 0x1000;
        byte[] png = CoveragePng();
        ".rsrc"u8.CopyTo(image.AsSpan(section));
        SetInt32(section + 36, 0x40000040);
        SetInt32(0x98 + 112, address);
        SetInt32(0x98 + 116, 0x100);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(directory + 12), 1);
        SetInt32(directory + 16, unchecked((int)0x80000070));
        SetInt32(directory + 20, unchecked((int)0x80000020));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(directory + 0x2e), 1);
        SetInt32(directory + 0x30, 1);
        SetInt32(directory + 0x34, unchecked((int)0x80000038));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(directory + 0x46), 1);
        SetInt32(directory + 0x48, 0x0409);
        SetInt32(directory + 0x4c, 0x50);
        SetInt32(directory + 0x50, address + 0x90);
        SetInt32(directory + 0x54, png.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(directory + 0x70), 3);
        "P\0N\0G\0"u8.CopyTo(image.AsSpan(directory + 0x72));
        png.CopyTo(image, directory + 0x90);
        return image;

        void SetInt32(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(offset), value);
    }

    private static void CheckCoverage(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
