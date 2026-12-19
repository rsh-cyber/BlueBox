using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static partial class Task055TelemetryCoreTests
{
    private static void RunSanitizer(string root, Action<string, Action> test)
    {
        test("TASK-055 unknown engine reports bounded binary evidence and public runtime names only", () =>
        {
            var (folder, archive, overlay) = MakeTelemetryScanFixture(root);
            ScanResult scan = Scan(folder);
            TelemetryEventEnvelope first = TelemetrySanitizer.CreateUnknownEngine(scan);
            var samples = first.Payload.GetProperty("magicSamples").EnumerateArray().ToArray();
            JsonElement binary = samples.Single(sample => sample.GetProperty("extension").GetString() == ".dat");
            JsonElement pe = samples.Single(sample => sample.GetProperty("extension").GetString() == ".exe");
            CheckTelemetry(binary.GetProperty("headHex").GetString() == Convert.ToHexStringLower(archive.AsSpan(0, 64)) &&
                binary.GetProperty("tailHex").GetString() == Convert.ToHexStringLower(archive.AsSpan(archive.Length - 32)), "64-byte head or 32-byte tail was lost.");
            CheckTelemetry(pe.GetProperty("headHex").GetString() == "4d5a" && !pe.TryGetProperty("tailHex", out _) &&
                pe.GetProperty("overlayHeadHex").GetString() == Convert.ToHexStringLower(overlay), "PE metadata included executable content or lost its overlay.");
            CheckTelemetry(first.Payload.GetProperty("runtimeHints").EnumerateArray().Select(item => item.GetString())
                .SequenceEqual(["UnityPlayer.dll"]), "A private runtime or a non-whitelisted filename survived.");
            CheckTelemetry(first.Payload.GetProperty("readerTrials")[0].EnumerateObject().Select(p => p.Name)
                .SequenceEqual(["reader", "result", "reason"]), "Trial exposed a source or diagnostic message.");
            CheckTelemetry(first.Payload.GetProperty("hasPeOverlay").GetBoolean(), "Validated overlay was not reported.");

            string moved = folder + "-relocated";
            Directory.Move(folder, moved);
            ScanResult reordered = Scan(moved);
            reordered.ExtensionCounts = reordered.ExtensionCounts.Reverse().ToDictionary();
            reordered.ReaderTrials.Reverse();
            reordered.TrialFolder!.Packages.Reverse();
            TelemetryEventEnvelope second = TelemetrySanitizer.CreateUnknownEngine(reordered, "manual note");
            CheckTelemetry(first.FingerprintHash == second.FingerprintHash && first.EventId != second.EventId, "Relocation, ordering, note or event metadata changed the fingerprint.");
            SaveTelemetryContract(root, first);
        });

        test("TASK-055 hidden media, code, Unicode text and binary path fragments cannot become hexadecimal clues", () =>
        {
            string folder = NewTelemetryFixture(root);
            byte[] pathBearing = Enumerable.Repeat((byte)0, 128).ToArray();
            Encoding.ASCII.GetBytes(@"C:\X\Y").CopyTo(pathBearing, 15);
            File.WriteAllBytes(Path.Combine(folder, "paths.dat"), pathBearing);
            File.WriteAllBytes(Path.Combine(folder, "voice.bin"), "OggS\0Music"u8.ToArray());
            File.WriteAllBytes(Path.Combine(folder, "scene.dat"), Encoding.Unicode.GetBytes("這是一段遊戲台詞內容，在這裡結束。"));
            File.WriteAllBytes(Path.Combine(folder, "script.arc"), "YSTB\0\0\0\0\0\0\0\0"u8.ToArray());
            File.WriteAllBytes(Path.Combine(folder, "still.dat"), [0x89, .. "PNG\r\n\x1a\n"u8.ToArray(), 0, 0, 0, 0]);
            TelemetryEventEnvelope envelope = TelemetrySanitizer.CreateUnknownEngine(new ScanResult
            {
                SelectedFolder = folder, TelemetryScannedFiles = Directory.GetFiles(folder)
            });
            CheckTelemetry(envelope.Payload.GetProperty("magicSamples").GetArrayLength() == 0, "A text, path, media or compiled script supplied a binary sample.");
        });

        test("TASK-055 extraction failure uses standardized reasons and only aggregate extension counts", () =>
        {
            string folder = NewTelemetryFixture(root);
            string package = Path.Combine(folder, "private-source.dat");
            byte[] content = MakeTelemetryBinary(128);
            File.WriteAllBytes(package, content);
            var input = new TelemetryExtractFailure
            {
                EngineId = "test-engine", Format = "PKG", ReaderKey = "builtin-pkg",
                ErrorCategory = TelemetryErrorCategory.InvalidData, ErrorStage = TelemetryErrorStage.Directory,
                PackagePath = package, TotalEntries = 40, ExportedEntries = 10, RejectedEntries = 25, UnexportedEntries = 30,
                RejectedByExt = new Dictionary<string, int> { [".gal"] = 20, [".GAL"] = 3, [".lsb"] = 2, ["secret.gal"] = 4 },
                ErrorReasons = new Dictionary<TelemetryErrorCategory, int> { [TelemetryErrorCategory.InvalidData] = 25 }
            };
            TelemetryEventEnvelope envelope = TelemetrySanitizer.CreateExtractFailure(input);
            JsonElement rejected = envelope.Payload.GetProperty("rejectedByExt");
            CheckTelemetry(rejected.GetProperty(".gal").GetInt32() == 23 && rejected.GetProperty(".lsb").GetInt32() == 2 &&
                rejected.EnumerateObject().Count() == 2, "Extension counts contained a filename or failed to normalize case.");
            CheckTelemetry(envelope.Payload.GetProperty("errorReasons").GetProperty("invalid-data").GetInt32() == 25 &&
                envelope.Payload.GetProperty("errorStage").GetString() == "directory" &&
                envelope.Payload.GetProperty("headHex").GetString() == Convert.ToHexStringLower(content.AsSpan(0, 64)), "Failure diagnostic structure was incomplete.");
            CheckTelemetry(!ReadTelemetry(envelope).Contains("private-source", StringComparison.Ordinal), "Package name escaped aggregation.");
            var repeated = TelemetrySanitizer.CreateExtractFailure(input with { ExportedEntries = 8, UnexportedEntries = 32 }, "manual note");
            CheckTelemetry(envelope.FingerprintHash == repeated.FingerprintHash, "Progress or manual notes changed the failure fingerprint.");
            SaveTelemetryContract(root, envelope);
        });

        test("TASK-055 strict transport validation rejects private strings, forbidden keys, duplicate and unknown fields", () =>
        {
            var envelope = TelemetrySanitizer.CreateUnknownEngine(new ScanResult(), "manual note");
            string valid = ReadTelemetry(envelope);
            List<string> notes = [@"unexpected D:\X", @"path \\srv\share", "foo=/Users/test/bar", "see /home/test",
                "ghp_fake", "github_pat_fake", "sk-fake", "exampleghp_fake", "Bearer fake", "dpapi-hmac-sha256:fake"];
            if (Environment.UserName.Length >= 3) notes.Add("operator " + Environment.UserName);
            foreach (string note in notes)
                RejectTelemetry(() => TelemetrySanitizer.ValidateAndSerialize(envelope with { UserNote = note }));
            foreach (string injection in new[] { "\"sourcePackagePath\":\"safe\"", "\"confirmSeal\":\"safe\"",
                "\"__proto__\":{}", "\"extraField\":1", "\"filesVisited\":20", "\"extensionCounts\":{\".dat\":1,\".dat\":2}",
                "\"extensionCounts\":{\"C:/secret\":1}", "\"extensionCounts\":{\".dat\":{\"prototype\":1}}" })
            {
                string tampered = valid.Replace("\"payload\":{", "\"payload\":{" + injection + ",", StringComparison.Ordinal);
                RejectTelemetry(() => TelemetrySanitizer.ReadValidated(Encoding.UTF8.GetBytes(tampered)));
            }
            RejectTelemetry(() => TelemetrySanitizer.ReadValidated(Encoding.UTF8.GetBytes(valid.Insert(1, "\"schemaVersion\":1,"))));
            RejectTelemetry(() => TelemetrySanitizer.ReadValidated(Encoding.UTF8.GetBytes(valid + new string(' ', 32768))));
            string invalidUtf8 = valid.Replace("\"runtimeHints\":[]", "\"runtimeHints\":[\"testmarker\"]", StringComparison.Ordinal);
            byte[] invalidBytes = Encoding.UTF8.GetBytes(invalidUtf8);
            invalidBytes[invalidUtf8.IndexOf("testmarker", StringComparison.Ordinal)] = 0xff;
            RejectTelemetry(() => TelemetrySanitizer.ReadValidated(invalidBytes));
            RejectTelemetry(() => TelemetrySanitizer.ValidateAndSerialize(envelope with { UserNote = new string('X', 501) }));
            var badOs = envelope with { OsVersion = "Windows custom-device" };
            RejectTelemetry(() => TelemetrySanitizer.ValidateAndSerialize(badOs));
            var hiddenHex = new string('0', 80) + Convert.ToHexStringLower(@"D:\P\S"u8);
            var hiddenPayload = JsonSerializer.SerializeToElement(new { extensionCounts = new { }, magicSamples = new[] {
                new { extension = ".dat", sizeBucket = "<64KB", headHex = hiddenHex } }, runtimeHints = Array.Empty<string>(),
                readerTrials = Array.Empty<string>(), filesVisited = 1, packageCount = 1, hasPeOverlay = false });
            RejectTelemetry(() => TelemetrySanitizer.ValidateAndSerialize(envelope with { Payload = hiddenPayload }));
        });

        test("TASK-055 recipe requires an active verified seal and transmits only reviewed fields", () =>
        {
            if (!OperatingSystem.IsWindows()) return;
            string home = NewTelemetryFixture(root);
            string game = Directory.CreateDirectory(Path.Combine(home, "game")).FullName;
            string stage = Directory.CreateDirectory(Path.Combine(home, "stage")).FullName;
            string source = Path.Combine(game, "private-source.arc");
            string project = Path.Combine(home, "private-project");
            File.WriteAllBytes(source, MakeTelemetryBinary(128));
            File.WriteAllBytes(Path.Combine(stage, "witness.png"), PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [19, 52, 91, 255] }));
            _ = new AgentCommands(home).Ingest(stage, project, sourceRoot: game);
            var store = new LocalEngineStore(home);
            var pending = store.Propose(new LocalEngineProposal
            {
                Name = "Fixture archive", EngineId = "fixture-archive", ExecutionKind = "ai-recipe", Extensions = [".arc"],
                MagicHex = "01008000", Summary = "Fixed-width table", AlgorithmNotes = "Read the directory first."
            }, source, project);
            RejectTelemetry(() => TelemetrySanitizer.CreateLocalEngineRecipe(store, pending.Id));
            LocalEngineRecord confirmed = store.ConfirmProposal(pending.Id);
            TelemetryEventEnvelope accepted = TelemetrySanitizer.CreateLocalEngineRecipe(store, confirmed.Id, "reviewed clue");
            string json = ReadTelemetry(accepted);
            CheckTelemetry(accepted.Payload.GetProperty("verification").GetProperty("validAssets").GetInt32() == 1 &&
                !json.Contains("private-", StringComparison.Ordinal) && !json.Contains("confirmSeal", StringComparison.Ordinal) &&
                !json.Contains("sourceVerified", StringComparison.Ordinal) && !json.Contains("recipeReceipt", StringComparison.OrdinalIgnoreCase),
                "The signed recipe lost metrics or exposed private state.");
            SaveTelemetryContract(root, accepted);
            var outbox = new TelemetryOutbox(home);
            RejectTelemetry(() => outbox.Enqueue(accepted with { LocalRecipeReceipt = null }));
            RejectTelemetry(() => outbox.Enqueue(accepted with { UserNote = "modified note" }));
            CheckTelemetry(outbox.Enqueue(accepted), "The recipe issued by the builder was not authorized for enqueue.");
            string path = Directory.GetFiles(Path.Combine(home, "Data", "telemetry", "outbox"), "*.json").Single();
            File.WriteAllText(path, json.Replace("reviewed clue", "modified clue", StringComparison.Ordinal));
            CheckTelemetry(outbox.ReadPendingJson(accepted.EventId) == null && outbox.ListPending().Count == 0,
                "A substituted recipe was visible after its approved bytes changed.");
            foreach (string hints in new[] { "[\"save/private.dat\"]", "[\"../private.dat\"]", """["sub\\private.dat"]""" })
            {
                string unsafeRecipe = json.Replace("\"companionHints\":[]", "\"companionHints\":" + hints, StringComparison.Ordinal);
                RejectTelemetry(() => TelemetrySanitizer.ReadValidated(Encoding.UTF8.GetBytes(unsafeRecipe)));
            }
            string records = Path.Combine(home, "Data", "engine-library", "local-engines.jsonl");
            File.WriteAllText(records, File.ReadAllText(records).Replace("Fixed-width table", "altered table", StringComparison.Ordinal));
            RejectTelemetry(() => TelemetrySanitizer.CreateLocalEngineRecipe(store, confirmed.Id));
        });
    }

    private static string NewTelemetryFixture(string root) =>
        Directory.CreateDirectory(Path.Combine(root, "task055-sanitizer-" + Guid.NewGuid().ToString("N"))).FullName;

    private static (string Folder, byte[] Archive, byte[] Overlay) MakeTelemetryScanFixture(string root)
    {
        string folder = NewTelemetryFixture(root);
        byte[] content = MakeTelemetryBinary(256), overlay = MakeTelemetryBinary(64);
        File.WriteAllBytes(Path.Combine(folder, "private-archive.dat"), content);
        File.WriteAllBytes(Path.Combine(folder, "UnityPlayer.dll"), [0]);
        File.WriteAllBytes(Path.Combine(folder, "private-runtime.dll"), [0]);
        byte[] pe = File.ReadAllBytes(typeof(ScanResult).Assembly.Location);
        using var stream = new MemoryStream(pe);
        int sectionEnd = checked((int)PeImageLayout.Inspect(stream).RawSectionEnd);
        CheckTelemetry(sectionEnd > 0, "Managed PE fixture did not have a usable section boundary.");
        File.WriteAllBytes(Path.Combine(folder, "private-program.exe"), [.. pe[..sectionEnd], .. overlay]);
        return (folder, content, overlay);
    }

    private static byte[] MakeTelemetryBinary(int count) => Enumerable.Range(0, count / 4)
        .SelectMany(index => new byte[] { (byte)(index % 5 + 1), 0, 0x80, 0 }).ToArray();

    private static ScanResult Scan(string folder) => new()
    {
        SelectedFolder = folder, FilesVisited = 4, ExtensionCounts = new() { [".dat"] = 1, [".exe"] = 1, [".dll"] = 2 },
        TelemetryScannedFiles = Directory.GetFiles(folder),
        TrialFolder = new GameCandidate { EngineId = "unknown", Packages = [Path.Combine(folder, "private-archive.dat"), Path.Combine(folder, "private-program.exe")] },
        ReaderTrials = [new("private-archive.dat", "xp3", "candidate", "directory-invalid", @"D:\private-name", ""),
            new("private-archive.dat", "bgi20", "candidate", "directory-invalid", @"D:\private-name", "")]
    };

    private static string ReadTelemetry(TelemetryEventEnvelope envelope)
    {
        byte[] json = TelemetrySanitizer.ValidateAndSerialize(envelope);
        CheckTelemetry(TelemetrySanitizer.ReadValidated(json).FingerprintHash == envelope.FingerprintHash, "Transport validation lost the fingerprint.");
        return Encoding.UTF8.GetString(json);
    }

    private static void SaveTelemetryContract(string root, TelemetryEventEnvelope envelope)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "worker-contract")).FullName;
        File.WriteAllText(Path.Combine(folder, envelope.Kind + ".json"), ReadTelemetry(envelope));
    }

    private static void RejectTelemetry(Action run)
    {
        try { run(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Expected telemetry to fail closed.");
    }

    private static void CheckTelemetry(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
