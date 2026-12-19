using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using BlueBox.Core;

internal static class Task052ScanTests
{
    private const int ImageEnd = 0x400;
    private const int CountOffset = ImageEnd + 8;
    private const int DirectoryOffset = ImageEnd + 16;
    private const int PayloadOffset = DirectoryOffset + 24;
    private const int LargeOverlay = 65_536;
    private static readonly byte[] Picture = PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [15, 54, 230, 255] });

    internal static void Run(string root, Action<string, Action> test)
    {
        foreach (string anchor in new[] { "tail", "pe-overlay" })
        {
            test($"TASK-052 {anchor} magic survives confirmation, rescan and absolute-offset extraction", () =>
            {
                var (portable, game, evidence) = Prepare(root, anchor);
                string archive = Path.Combine(game, "fixture-game.exe");
                File.WriteAllBytes(archive, PackedPe());
                LocalEngineProposal proposal = anchor == "tail"
                    ? At(Declarative(), anchor, 2, "4C32")
                    : At(Declarative(), anchor, 4, "42353221");
                var store = new LocalEngineStore(portable);
                var pending = store.Propose(proposal, archive, evidence);
                Check(pending.Verification.IndependentlyReproduced, "The proposal did not replay the anchored archive.");
                var confirmed = store.ConfirmProposal(pending.Id);
                var scanner = new GameScanner(null, null, portable);
                var candidate = scanner.Scan(game).Candidates.Single();
                var hit = candidate.LocalEngineMatches.Single();
                Check(candidate.CanExtract && hit.Id == confirmed.Id &&
                    hit.ResolutionTier == LocalEngineResolution.Mechanical, "Rescan did not use the confirmed anchor.");

                string output = Path.Combine(Path.GetDirectoryName(game)!, "extracted");
                var extracted = new ExtractionService().Extract(candidate, output);
                var witness = extracted.Assets.Single(row => row.Name == "witness.png");
                Check(witness.Offset == PayloadOffset && File.ReadAllBytes(witness.RawPath).SequenceEqual(Picture),
                    "The magic anchor shifted an absolute archive field or payload offset.");

                using (var changed = File.OpenWrite(archive))
                {
                    changed.Position = anchor == "tail" ? changed.Length - 2 : ImageEnd + 4;
                    changed.WriteByte(0x2a);
                }
                Reject(() => _ = LocalEngineArchiveReader.Read(archive, game, proposal, CancellationToken.None).FirstOrDefault(), "魔数");
                Check(scanner.Scan(game).LocalEngineMatches.Count == 0, "Rescan used a signature that has changed.");
            });
        }

        test("TASK-052 the verifier rejects implicit and explicit generic MZ signatures for executable packages", () =>
        {
            var (portable, game, evidence) = Prepare(root, "generic-mz");
            var store = new LocalEngineStore(portable);
            byte[] valid = PackedPe();
            foreach (string extension in new[] { ".exe", ".dll", ".bb52" })
            {
                string path = Path.Combine(game, "guard" + extension);
                File.WriteAllBytes(path, valid);
                var recipe = Recipe(extension);
                Reject(() => store.Propose(recipe, path, evidence), "通用 MZ");
                Reject(() => store.Propose(recipe with { MagicHex = "4D5A00" }, path, evidence), "通用 MZ");
                var allowed = store.Propose(At(recipe, "head", ImageEnd + 4, "42353221"), path, evidence);
                Check(allowed.MagicHex == "42353221", "A distinct explicit signature was rejected.");
            }

            string namedExecutable = Path.Combine(game, "no-pe-header.dll");
            File.WriteAllBytes(namedExecutable, "not a PE"u8.ToArray());
            Reject(() => store.Propose(Recipe(".dll"), namedExecutable, evidence), "通用 MZ");
        });

        test("TASK-052 magic anchors reject missing signatures, invalid ranges and PE images without an overlay", () =>
        {
            var (portable, game, evidence) = Prepare(root, "invalid-anchor");
            var store = new LocalEngineStore(portable);
            string path = Path.Combine(game, "bounds.exe");
            byte[] valid = PackedPe();
            File.WriteAllBytes(path, valid);
            var recipe = Recipe(".exe");
            Reject(() => store.Propose(At(recipe, "unknown", 4, "00000000"), path, evidence), "magicAnchor");
            Reject(() => store.Propose(At(recipe, "tail", 0, null), path, evidence), "魔数");
            Reject(() => store.Propose(At(recipe, "tail", 1, "4C32"), path, evidence), "魔数");
            Reject(() => store.Propose(At(recipe, "tail", int.MaxValue, "4C32"), path, evidence), "魔数");
            Reject(() => store.Propose(At(recipe, "pe-overlay", int.MaxValue, "42353221"), path, evidence), "Overlay");

            "B52!"u8.CopyTo(valid.AsSpan(ImageEnd - 4));
            File.WriteAllBytes(path, valid[..ImageEnd]);
            Reject(() => store.Propose(At(recipe, "pe-overlay", 0, "42353221"), path, evidence), "Overlay");
            BinaryPrimitives.WriteUInt32LittleEndian(valid.AsSpan(0x178 + 16), uint.MaxValue);
            File.WriteAllBytes(path, valid);
            Reject(() => store.Propose(At(recipe, "pe-overlay", 4, "42353221"), path, evidence), "Overlay");
        });

        test("TASK-052 confirmed rules upgrade the existing unknown card and preserve the original inventory", () =>
        {
            var (portable, game, evidence) = Prepare(root, "merge");
            string archive = Path.Combine(game, "fixture-game.exe");
            string other = Path.Combine(game, "repair-helper.exe");
            File.WriteAllBytes(archive, PackedPe());
            File.WriteAllBytes(other, LiveMakerVffTests.WrapPe([], out _, trailer: false));
            File.WriteAllBytes(Path.Combine(game, "opaque.dat"), "sidecar contents"u8.ToArray());
            File.WriteAllBytes(Path.Combine(game, "loose.ogg"), [0xff, 0, 0x80, 0x29, 0x71]);
            var scanner = new GameScanner(null, null, portable);
            var baseline = scanner.Scan(game).Candidates.Single();
            Check(baseline.EngineId == "unknown" && baseline.TotalFiles == 4 && baseline.LooseMediaFiles == 1 &&
                baseline.RecommendedExe == archive && baseline.PackageCoverage.Any(row => row.Source == "opaque.dat"),
                "The fixture did not produce the expected unknown card.");

            // Use explicit head-relative magic so this also covers the legacy scanner's merge behavior.
            var store = new LocalEngineStore(portable);
            var record = store.ConfirmProposal(store.Propose(
                At(Declarative(), "head", ImageEnd + 4, "42353221"), archive, evidence).Id);
            var result = scanner.Scan(game);
            Check(result.Candidates.Count == 1, "Confirmed local rules added a second card for the same directory.");
            var merged = result.Candidates.Single();
            var match = merged.LocalEngineMatches.Single();
            var serialized = JsonSerializer.SerializeToElement(match, DataJson.Options);
            Check(merged.Confidence == "confirmed-local" && merged.CanExtract && merged.LocalEngineId == record.Id &&
                match.Id == record.Id && serialized.GetProperty("lineageId").GetString() is { Length: > 0 } &&
                serialized.GetProperty("revision").GetInt32() == 1,
                "The merged card lost the confirmed record and its lineage.");
            Check(merged.TotalFiles == baseline.TotalFiles && merged.LooseMediaFiles == baseline.LooseMediaFiles &&
                merged.RecommendedExe == baseline.RecommendedExe && merged.EntryKind == baseline.EntryKind &&
                merged.OtherExecutables.SequenceEqual(baseline.OtherExecutables) &&
                merged.ProgramCandidates.Select(row => row.Path).SequenceEqual(baseline.ProgramCandidates.Select(row => row.Path)) &&
                merged.IndependentSources.SequenceEqual(baseline.IndependentSources) &&
                merged.ResourceFileExamples.SequenceEqual(baseline.ResourceFileExamples) &&
                merged.Evidence.Any(item => item.Kind == "executable") &&
                merged.PackageCoverage.Any(row => row.Source == "opaque.dat" && !row.DirectoryReadable) &&
                merged.PackageCoverage.Any(row => row.Source == Path.GetFileName(archive) && row.DirectoryReadable),
                "Upgrading the unknown card discarded original scan evidence.");
            Check(merged.Score > baseline.Score && merged.Stages.Count == baseline.Stages.Count &&
                merged.Stages.Single(stage => stage.Name == "引擎识别").State == "available" &&
                merged.Stages.Single(stage => stage.Name == "资源提取").State == "available" &&
                merged.Stages.Single(stage => stage.Name == "文案与语音").State ==
                    baseline.Stages.Single(stage => stage.Name == "文案与语音").State,
                "Stage availability did not reflect the confirmed local reader.");
        });

        test("TASK-052 a large unknown overlay skips Win32 resources while a smaller overlay keeps them", () =>
        {
            var (portable, game, _) = Prepare(root, "overlay-size");
            string file = Path.Combine(game, "resource-game.exe");
            var scanner = new GameScanner(null, null, portable);
            foreach (int length in new[] { 0, LargeOverlay - 1, LargeOverlay })
            {
                var image = LiveMakerVffTests.WrapPe(new byte[length], out _, trailer: false);
                AddWin32Resource(image);
                File.WriteAllBytes(file, image);
                var scan = scanner.Scan(game);
                var candidate = scan.Candidates.Single();
                Check(candidate.ProgramCandidates.Single().OverlayBytes == length, $"PE section end is wrong for {length} bytes.");
                if (length == LargeOverlay)
                {
                    Check(candidate.EngineId == "unknown" && candidate.ResolutionTier == LocalEngineResolution.Independent &&
                        !candidate.CanExtract && candidate.Formats.All(format => format.Name != "EXE"),
                        "A Win32 resource masked the unknown archive in the large overlay.");
                }
                else
                {
                    Check(candidate.CanExtract && candidate.ResolutionTier == LocalEngineResolution.Official &&
                        candidate.PackageReaders[file] == "EXE",
                        "The fallback for a normal Win32 resource executable was lost.");
                }
            }
        });

        test("TASK-052 a recognized LiveMaker overlay retains official priority over a matching local recipe", () =>
        {
            var (portable, game, evidence) = Prepare(root, "official-livemaker");
            string archive = Path.Combine(game, "official-game.exe");
            byte[] image = LiveMakerVffTests.PeArchive(("large.bin", new byte[LargeOverlay]));
            AddWin32Resource(image);
            File.WriteAllBytes(archive, image);
            var store = new LocalEngineStore(portable);
            store.ConfirmProposal(store.Propose(At(Recipe(".exe"), "pe-overlay", 0, "7666"), archive, evidence).Id);

            var scan = new GameScanner(null, null, portable).Scan(game);
            var candidate = scan.Candidates.Single();
            Check(candidate.ResolutionTier == LocalEngineResolution.Official && candidate.EngineId == "livemaker" &&
                candidate.PackageReaders[archive] == "DAT/vf" && candidate.ProgramCandidates.Single().OverlayBytes >= LargeOverlay &&
                scan.LocalEngineMatches.Count == 0, "A generic PE resource or local recipe shadowed a known LiveMaker overlay.");
        });

        test("TASK-052 diagnosis and extraction refresh advisory evidence against the current revision and signature", () =>
        {
            var (portable, game, evidence) = Prepare(root, "stale-scan");
            string archive = Path.Combine(game, "fixture-game.exe");
            File.WriteAllBytes(archive, PackedPe());
            var store = new LocalEngineStore(portable);
            var recipe = At(Recipe(".exe"), "tail", 2, "4C32");
            var first = store.ConfirmProposal(store.Propose(recipe, archive, evidence).Id);
            var candidate = new GameScanner(null, null, portable).Scan(game).Candidates.Single();
            string work = Path.GetDirectoryName(game)!;
            var extracted = new ExtractionService().Extract(candidate, Path.Combine(work, "v1"));
            Check(extracted.Document.LocalEngineMatches?.Single().Id == first.Id, "The initial advisory was absent.");

            var upgrade = recipe with { LineageId = first.LineageId, Summary = "Updated recipe" };
            var second = store.ConfirmProposal(store.Propose(upgrade, archive, evidence).Id);
            var diagnosis = LocalEngineFallback.Diagnose(extracted, portable, CancellationToken.None);
            Check(diagnosis.Matches.Count == 1 && diagnosis.Matches[0].Id == second.Id &&
                diagnosis.Matches[0].Revision == 2, "Diagnosis did not find the current revision for a known source.");
            var refreshed = new ExtractionService().Extract(candidate, Path.Combine(work, "v2"));
            Check(refreshed.Document.LocalEngineMatches?.Single().Id == second.Id,
                "Extraction kept stale advice from the screen used to start it.");

            using (var changed = File.OpenWrite(archive))
            {
                changed.Position = changed.Length - 2;
                changed.WriteByte(0x2a);
            }
            var invalidated = new ExtractionService().Extract(candidate, Path.Combine(work, "after-change"));
            Check(invalidated.Document.LocalEngineMatches is not { Count: > 0 } &&
                LocalEngineFallback.Diagnose(refreshed, portable, CancellationToken.None).Matches.Count == 0,
                "A signature that no longer matches was treated as active evidence.");
        });

        test("TASK-052 offline diagnosis preserves only the exact sealed revision recorded by the project", () =>
        {
            var (portable, game, evidence) = Prepare(root, "offline-diagnose");
            string archive = Path.Combine(game, "fixture-game.exe");
            File.WriteAllBytes(archive, PackedPe());
            var store = new LocalEngineStore(portable);
            var recipe = At(Recipe(".exe"), "tail", 2, "4C32") with { Summary = "Verified recipe" };
            var first = store.ConfirmProposal(store.Propose(recipe, archive, evidence).Id);
            var candidate = new GameScanner(null, null, portable).Scan(game).Candidates.Single();
            string work = Path.GetDirectoryName(game)!;
            var extracted = new ExtractionService().Extract(candidate, Path.Combine(work, "v1"));
            var stored = extracted.Document.LocalEngineMatches!.Single();
            extracted.Document.LocalEngineMatches = [stored with
            {
                Name = "Cached name", EngineId = "cached-id", ExecutionKind = "reader-route",
                ResolutionTier = LocalEngineResolution.Mechanical, Summary = "Cached summary", AlgorithmNotes = "Cached notes",
                LineageId = null, Revision = 0
            }];
            string detached = SafeFiles.Child(work, "detached-game");
            Directory.Move(game, detached);

            var warnings = new List<string>();
            var offline = LocalEngineFallback.Diagnose(extracted, portable, CancellationToken.None, warnings.Add);
            Check(offline.Tier == LocalEngineResolution.Recipe && offline.Matches.Count == 1 &&
                offline.Matches[0] == stored && warnings.Any(message => message.Contains("未重新核对源封包", StringComparison.Ordinal)),
                "Offline diagnosis lost the evidence, trusted cached fields, or presented the result as a live match.");

            Directory.Move(detached, game);
            var second = store.ConfirmProposal(store.Propose(recipe with { LineageId = first.LineageId, Summary = "Revision two" },
                archive, evidence).Id);
            var refreshed = new ExtractionService().Extract(candidate, Path.Combine(work, "v2"));
            Check(refreshed.Document.LocalEngineMatches?.Single().Id == second.Id, "The second project did not record revision two.");
            Directory.Move(game, detached);
            Check(LocalEngineFallback.Diagnose(extracted, portable, CancellationToken.None).Matches.Count == 0,
                "An offline project claimed a superseded revision or matched its replacement without source bytes.");

            string confirmedFile = Path.Combine(portable, "Data", "engine-library", "local-engines.jsonl");
            string signed = File.ReadAllText(confirmedFile);
            string changed = signed.Replace("Revision two", "Changed summary", StringComparison.Ordinal);
            Check(changed != signed, "The fixture did not modify a signed field.");
            File.WriteAllText(confirmedFile, changed);
            Check(LocalEngineFallback.Diagnose(refreshed, portable, CancellationToken.None).Matches.Count == 0,
                "Offline diagnosis returned a tampered confirmed record.");
            File.WriteAllText(confirmedFile, signed);
            Check(store.DeleteRecord(second.Id) &&
                LocalEngineFallback.Diagnose(refreshed, portable, CancellationToken.None).Matches.Count == 0,
                "Offline diagnosis returned a deleted confirmed record.");
        });
    }

    private static (string Portable, string Game, string Evidence) Prepare(string root, string name)
    {
        string work = Path.Combine(root, "task052-scan", name);
        string game = Directory.CreateDirectory(Path.Combine(work, "game")).FullName;
        string portable = Directory.CreateDirectory(Path.Combine(work, "portable")).FullName;
        string staging = Directory.CreateDirectory(Path.Combine(work, "staging")).FullName;
        string evidence = Path.Combine(work, "evidence");
        File.WriteAllBytes(Path.Combine(staging, "witness.png"), Picture);
        new AgentCommands(portable).Ingest(staging, evidence, sourceRoot: game);
        return (portable, game, evidence);
    }

    private static LocalEngineProposal Declarative() => Recipe(".exe") with
    {
        ExecutionKind = "declarative-archive",
        DeclarativeSpec = new()
        {
            Count = new() { Offset = CountOffset, Width = 4 },
            DirectoryOffset = DirectoryOffset,
            Entries = new()
            {
                NameLength = 16, RecordSize = 24,
                Offset = new() { Offset = 16, Width = 4 },
                StoredLength = new() { Offset = 20, Width = 4 }
            }
        },
    };

    private static LocalEngineProposal Recipe(string extension) => new()
    {
        Name = "Synthetic archive", EngineId = "fixture-052", Extensions = [extension],
        ExecutionKind = "ai-recipe", AlgorithmNotes = "Read fixture entry boundaries and verify the PNG payload."
    };

    private static LocalEngineProposal At(LocalEngineProposal proposal, string anchor, int offset, string? magic) =>
        proposal with { MagicAnchor = anchor, MagicOffset = offset, MagicHex = magic };

    private static byte[] PackedPe()
    {
        byte[] image = LiveMakerVffTests.WrapPe(new byte[LargeOverlay], out _, trailer: false, emptySection: true);
        "B52!"u8.CopyTo(image.AsSpan(ImageEnd + 4));
        Write(image, CountOffset, 1);
        "witness.png"u8.CopyTo(image.AsSpan(DirectoryOffset));
        Write(image, DirectoryOffset + 16, PayloadOffset);
        Write(image, DirectoryOffset + 20, Picture.Length);
        Picture.CopyTo(image, PayloadOffset);
        "L2"u8.CopyTo(image.AsSpan(image.Length - 2));
        return image;
    }

    private static void AddWin32Resource(byte[] image)
    {
        // The lone PE section contains one named PNG resource and has no code.
        const int section = 0x178, directory = 0x200, address = 0x1000;
        ".rsrc"u8.CopyTo(image.AsSpan(section));
        Write(image, section + 36, 0x40000040);
        Write(image, 0x98 + 112, address);
        Write(image, 0x98 + 116, 0x100);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(directory + 12), 1);
        Write(image, directory + 16, unchecked((int)0x80000070));
        Write(image, directory + 20, unchecked((int)0x80000020));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(directory + 0x20 + 14), 1);
        Write(image, directory + 0x30, 1);
        Write(image, directory + 0x34, unchecked((int)0x80000038));
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(directory + 0x38 + 14), 1);
        Write(image, directory + 0x48, 0x0409);
        Write(image, directory + 0x4c, 0x50);
        Write(image, directory + 0x50, address + 0x90);
        Write(image, directory + 0x54, Picture.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(directory + 0x70), 3);
        "P\0N\0G\0"u8.CopyTo(image.AsSpan(directory + 0x72));
        Picture.CopyTo(image, directory + 0x90);
    }

    private static void Write(byte[] image, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(offset), value);

    private static void Reject(Action action, string diagnostic)
    {
        try { action(); }
        catch (InvalidDataException error) when (error.Message.Contains(diagnostic, StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("The verifier accepted an invalid signature or did not report " + diagnostic);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
