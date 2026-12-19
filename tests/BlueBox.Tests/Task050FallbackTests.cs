using System.IO;
using System.IO.Compression;
using System.Text.Json;
using BlueBox.Core;

internal static class Task050FallbackTests
{
    private static readonly byte[] Picture = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [61, 29, 171, 255] });

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-050 confirmed declarative rule enables mechanical scan and extraction; pending and deleted rules do not", () =>
        {
            var (portable, game, project) = Prepare(root, "declarative");
            string archive = Path.Combine(game, "example.bb50");
            WriteDeclarative(archive, "BB50"u8, 4, 8);
            var recipe = Declarative(".bb50", "42423530", 4, 8);
            var store = new LocalEngineStore(portable);
            var commands = new AgentCommands(portable);
            string before = SafeFiles.HashFile(archive);
            var proposal = store.Propose(recipe, archive, project);
            Check(Data(commands.Scan(game)).GetProperty("resolutionTier").GetString() == LocalEngineResolution.Independent &&
                Data(commands.Query(null, ".bb50", null)).GetProperty("localEngines").GetArrayLength() == 0,
                "A pending rule escaped into scan or the engine database.");
            store.ConfirmProposal(proposal.Id);

            var scan = Data(commands.Scan(game));
            Check(scan.GetProperty("resolutionTier").GetString() == LocalEngineResolution.Mechanical &&
                scan.GetProperty("localEngineMatches").EnumerateArray().Single().GetProperty("id").GetString() == proposal.Id &&
                Data(commands.Query(recipe.EngineId, ".bb50", recipe.MagicHex)).GetProperty("localEngines").GetArrayLength() == 1,
                "The confirmed rule did not produce a local extraction candidate.");
            string output = Path.Combine(Path.GetDirectoryName(game)!, "native-output");
            var result = Data(commands.ExtractAsync(game, output, compose: false, enableSemantic: false).GetAwaiter().GetResult());
            var asset = ProjectRepository.Open(output).Assets.Single(a => a.Name == "witness.png");
            Check(result.GetProperty("resolutionTier").GetString() == LocalEngineResolution.Mechanical &&
                Data(commands.Diagnose(output)).GetProperty("resolutionTier").GetString() == LocalEngineResolution.Mechanical &&
                File.ReadAllBytes(asset.RawPath).SequenceEqual(Picture) && SafeFiles.HashFile(archive) == before,
                "The verified local archive did not round-trip its bytes.");

            Check(store.DeleteRecord(proposal.Id), "The confirmed rule was not removed.");
            Check(Data(commands.Scan(game)).GetProperty("resolutionTier").GetString() == LocalEngineResolution.Independent &&
                Data(commands.Query(null, ".bb50", null)).GetProperty("localEngines").GetArrayLength() == 0,
                "A deleted rule still influenced discovery.");
        });

        test("TASK-050 official ZIP succeeds without considering the matching confirmed route", () =>
        {
            var (portable, game, project) = Prepare(root, "official-first");
            string archive = WriteZip(game);
            var route = ZipRoute();
            var store = new LocalEngineStore(portable);
            var pending = store.Propose(route, archive, project);
            store.ConfirmProposal(pending.Id);
            var commands = new AgentCommands(portable);
            var scan = Data(commands.Scan(game));
            Check(scan.GetProperty("resolutionTier").GetString() == LocalEngineResolution.Official &&
                scan.GetProperty("localEngineMatches").GetArrayLength() == 0, "An official ZIP triggered the local rule.");
            string output = Path.Combine(Path.GetDirectoryName(game)!, "official-output");
            var extract = Data(commands.ExtractAsync(game, output, compose: false, enableSemantic: false).GetAwaiter().GetResult());
            Check(extract.GetProperty("resolutionTier").GetString() == LocalEngineResolution.Official &&
                extract.GetProperty("localEngineMatches").GetArrayLength() == 0 &&
                ProjectRepository.Open(output).Assets.Any(row => row.Name == "witness.png"),
                "Extraction used the local library after a successful official read.");
        });

        test("TASK-050 an official archive read failure retries confirmed declarative and routed payloads", () =>
        {
            foreach (string family in new[] { "declarative", "route", "softpal", "bruns" })
            {
                var (portable, game, project) = Prepare(root, "failed-official-" + family);
                string archive;
                LocalEngineProposal recipe;
                var official = new GameCandidate { EngineId = "kirikiri", Engine = "Kirikiri / XP3", Title = "Official",
                    Root = game, CanExtract = true, LocalEnginePortableRoot = portable };
                if (family == "declarative")
                {
                    archive = Path.Combine(game, "broken.xp3");
                    byte[] magic = [0x58, 0x50, 0x33, 13, 10, 32, 10, 26, 0x8b, 0x67, 1];
                    WriteDeclarative(archive, magic, 24, 32);
                    recipe = Declarative(".xp3", Convert.ToHexString(magic), 24, 32);
                }
                else if (family == "route")
                {
                    archive = WriteZip(game);
                    recipe = ZipRoute();
                }
                else
                {
                    bool softpal = family == "softpal";
                    archive = Path.Combine(game, softpal ? "data.pac" : "group.bb50");
                    byte[] magic = softpal ? "BB50"u8.ToArray() : "EENZ"u8.ToArray();
                    WriteDeclarative(archive, magic, 4, 8);
                    recipe = Declarative(Path.GetExtension(archive), Convert.ToHexString(magic), 4, 8);
                    official.EngineId = family;
                    official.Engine = softpal ? "Softpal / PAC" : "Bruns";
                }
                var store = new LocalEngineStore(portable);
                store.ConfirmProposal(store.Propose(recipe, archive, project).Id);
                // Represents an earlier scan or explicitly selected official candidate that fails on the actual read.
                official.Packages = [archive];
                official.PackageCoverage = [new() { Source = Path.GetFileName(archive), Format = official.Engine, DirectoryEntries = 1 }];
                string output = Path.Combine(Path.GetDirectoryName(game)!, "recovered");
                var result = new ExtractionService().Extract(official, output);
                using var coverage = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output, "诊断", "封包覆盖报告.json")));
                Check(result.Document.ResolutionTier == LocalEngineResolution.Mechanical && result.Assets.Count == 1 &&
                    File.ReadAllBytes(result.Assets[0].RawPath).SequenceEqual(Picture) &&
                    result.Document.PackageCoverage.Single().ExportedContent == 1 && result.Document.Status == "主体封包已全部导出" &&
                    coverage.RootElement.GetProperty("exportedContent").GetInt64() == 1 &&
                    coverage.RootElement.GetProperty("packages")[0].GetProperty("directoryReadable").GetBoolean(),
                    "The failed official package did not reach the confirmed local implementation.");
            }
        });

        test("TASK-050 directory-readable KIF and ZIP with invalid media retry confirmed payloads without losing the official export", () =>
        {
            foreach (bool zip in new[] { false, true })
            {
                string family = zip ? "zip-payload" : "kif-payload";
                var (portable, game, project) = Prepare(root, family);
                string archive = Path.Combine(game, zip ? "payload.zip" : "payload.int");
                const byte xor = 0x28;
                byte[] wrapped = Picture.Select(b => (byte)(b ^ xor)).ToArray();
                LocalEngineProposal recipe;
                if (zip)
                {
                    // A normal, stored ZIP. Its directory and CRC describe the opaque bytes faithfully.
                    using (var zipFile = ZipFile.Open(archive, ZipArchiveMode.Create))
                    {
                        var entry = zipFile.CreateEntry("witness.png", CompressionLevel.NoCompression);
                        entry.LastWriteTime = new DateTimeOffset(2024, 1, 1, 0, 0, 2, TimeSpan.Zero);
                        using var member = entry.Open();
                        member.Write(wrapped);
                    }
                    recipe = Declarative(".zip", "504B0304", 4, 0) with
                    {
                        DeclarativeSpec = new()
                        {
                            // This fixture has one fixed-size central entry and a local DOS time field of 1.
                            Count = new() { Offset = 10, Width = 2 }, DirectoryOffsetFromEnd = 79,
                            Entries = new() { NameOffset = 46, NameLength = 11, RecordSize = 57,
                                Offset = new() { Offset = 42, Width = 4 }, StoredLength = new() { Offset = 20, Width = 4 } },
                            PayloadOffsetBase = 41, PayloadXorHex = "28"
                        }
                    };
                }
                else
                {
                    WriteDeclarative(archive, "KIF\0"u8, 4, 8, wrapped, 64, 72);
                    var kif = Declarative(".int", "4B494600", 4, 8, 64, 72);
                    recipe = kif with { DeclarativeSpec = kif.DeclarativeSpec! with { PayloadXorHex = "28" } };
                }
                var store = new LocalEngineStore(portable);
                store.ConfirmProposal(store.Propose(recipe, archive, project).Id);
                var commands = new AgentCommands(portable);
                Check(Data(commands.Scan(game)).GetProperty("resolutionTier").GetString() == LocalEngineResolution.Official,
                    "An unread payload must not displace a recognized official directory during scan.");
                string output = Path.Combine(Path.GetDirectoryName(game)!, "media-recovered");
                var result = Data(commands.ExtractAsync(game, output, compose: false, enableSemantic: false).GetAwaiter().GetResult());
                var reopened = ProjectRepository.Open(output);
                Check(result.GetProperty("resolutionTier").GetString() == LocalEngineResolution.Mechanical &&
                    reopened.Assets.Count == 2 && reopened.Assets.Any(row => row.Error.Length == 0 && File.ReadAllBytes(row.RawPath).SequenceEqual(Picture)) &&
                    reopened.Assets.Any(row => row.Category == "待解码资源" && File.ReadAllBytes(row.RawPath).SequenceEqual(wrapped)) &&
                    reopened.Document.PackageCoverage.Single().ExportedContent == 1,
                    "A directory-only official match prevented byte-verified recovery of the failed member.");
                var rescanned = new GameScanner(null, null, portable).Scan(game);
                var retried = new ExtractionService().Extract(GameScanner.SelectDefaultExtractionCandidate(rescanned.Candidates, false)!, output);
                Check(retried.Assets.Count == 2 && retried.Document.ResolutionTier == LocalEngineResolution.Mechanical,
                    "Retry did not reuse both outputs from the first run.");
            }
        });

        test("TASK-050 confirmed AI recipes only produce advisory matches and independent exploration remains explicit", () =>
        {
            var (portable, game, project) = Prepare(root, "advisory");
            string archive = Path.Combine(game, "advice.bb51");
            WriteDeclarative(archive, "BB51"u8, 4, 8);
            var recipe = new LocalEngineProposal
            {
                Name = "Advisory fixture", EngineId = "fixture-advice", ExecutionKind = "ai-recipe",
                MagicHex = "42423531", Extensions = [".bb51"], Summary = "Synthetic archive with opaque entries",
                AlgorithmNotes = "Read the witnessed offsets and recheck the PNG before ingestion."
            };
            var commands = new AgentCommands(portable);
            Check(Data(commands.Scan(game)).GetProperty("resolutionTier").GetString() == LocalEngineResolution.Independent,
                "Unmatched archives must signal independent exploration.");
            var store = new LocalEngineStore(portable);
            var accepted = store.ConfirmProposal(store.Propose(recipe, archive, project).Id);
            var scan = Data(commands.Scan(game));
            Check(scan.GetProperty("resolutionTier").GetString() == LocalEngineResolution.Recipe &&
                scan.GetProperty("localEngineMatches")[0].GetProperty("id").GetString() == accepted.Id &&
                scan.GetProperty("localEngineMatches")[0].GetProperty("algorithmNotes").GetString() == recipe.AlgorithmNotes &&
                !scan.GetProperty("entrances").EnumerateArray().Any(item => item.GetProperty("canExtract").GetBoolean()) &&
                Data(commands.Diagnose(project)).GetProperty("resolutionTier").GetString() == LocalEngineResolution.Recipe,
                "An advisory recipe was absent or became mechanically actionable.");
        });

        test("TASK-050 auto-update and generic command outputs exclude the local engine library", () =>
        {
            var (portable, _, _) = Prepare(root, "protected");
            string privatePath = Path.Combine(portable, "Data", "engine-library", "local-engines.jsonl");
            CheckThrows(() => UpdateInstallPathPolicy.IsToolExcluded("Data/engine-library/local-engines.jsonl", false, []));
            CheckThrows(() => UpdateInstallPathPolicy.ValidateDeletion("Data/engine-library/pending.jsonl", []));
            CheckThrows(() => new AgentCommands(portable).CheckPortableReportTarget(privatePath));
            Check(!File.Exists(privatePath), "Path refusal created a protected library file.");
        });
    }

    private static (string Portable, string Game, string Project) Prepare(string root, string label)
    {
        string work = Path.Combine(root, "task050-fallback", label);
        string game = Directory.CreateDirectory(Path.Combine(work, "game")).FullName;
        string portable = Directory.CreateDirectory(Path.Combine(work, "portable")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(work, "stage")).FullName;
        string project = Path.Combine(work, "evidence-project");
        File.WriteAllBytes(Path.Combine(stage, "witness.png"), Picture);
        new AgentCommands(portable).Ingest(stage, project, sourceRoot: game);
        return (portable, game, project);
    }

    private static LocalEngineProposal ZipRoute() => new()
    {
        Name = "Native ZIP witness", EngineId = "fixture-zip", ExecutionKind = "reader-route", Extensions = [".zip"],
        MagicHex = "504B0304", Summary = "Verified built-in ZIP route",
        ReaderRoute = new LocalEngineReaderRoute { Family = "catalog-archives", Tag = "ZIP" }
    };

    private static LocalEngineProposal Declarative(string extension, string magic, int countOffset, int tableOffset,
        int nameLength = 16, int recordSize = 24) => new()
    {
        Name = "Declarative fixture", EngineId = "fixture-archive", ExecutionKind = "declarative-archive",
        Extensions = [extension], MagicHex = magic, Summary = "A bounded fixed-layout archive",
        DeclarativeSpec = new DeclarativeArchiveSpec
        {
            Count = new DeclarativeArchiveField { Offset = countOffset, Width = 4 },
            DirectoryOffset = tableOffset,
            Entries = new DeclarativeArchiveEntrySpec
            {
                NameLength = nameLength, RecordSize = recordSize, Offset = new DeclarativeArchiveField { Offset = nameLength, Width = 4 },
                StoredLength = new DeclarativeArchiveField { Offset = nameLength + 4, Width = 4 }
            }
        }
    };

    private static string WriteZip(string game)
    {
        string file = Path.Combine(game, "archive.zip");
        using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
        using var stream = zip.CreateEntry("witness.png").Open();
        stream.Write(Picture);
        return file;
    }

    private static void WriteDeclarative(string path, ReadOnlySpan<byte> magic, int count, int table, byte[]? payload = null,
        int nameLength = 16, int recordSize = 24)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(magic);
        if (count > 11) writer.Write(long.MaxValue);
        writer.BaseStream.Position = count;
        writer.Write(1);
        writer.BaseStream.Position = table;
        writer.Write("witness.png"u8);
        writer.BaseStream.Position = table + nameLength;
        writer.Write(table + recordSize);
        writer.Write((payload ?? Picture).Length);
        writer.Write(payload ?? Picture);
    }

    private static JsonElement Data(AgentResult result) => JsonSerializer.SerializeToElement(result.Data, DataJson.Options);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private static void CheckThrows(Action check)
    {
        try { check(); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException) { return; }
        throw new InvalidDataException("A protected output path was accepted.");
    }
}
