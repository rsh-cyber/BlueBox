using System.Buffers.Binary;
using System.IO;
using BlueBox.Core;

internal static partial class Task034ReaderTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task034-readers");
        string Game(string name) => Directory.CreateDirectory(Path.Combine(work, name, "input")).FullName;
        string Output(string name) => Path.Combine(work, name, "output");

        test("TASK-034 reader plan selects NWK explicitly and can skip it", () =>
        {
            string game = Game("nwk-plan");
            File.WriteAllBytes(Path.Combine(game, "voices.nwk"), VoiceBank(true, 1, 0, SiglusGameTests.Nwa()));
            var scan = new GameScanner((_, _) => "nwk").Scan(game);
            var trial = scan.ReaderTrials.Single(item => item.Source == "voices.nwk");
            Require(trial is { Reader: "nwk", Reason: "accepted", Selection: "显式试读计划" } &&
                scan.Candidates.Any(c => c.EngineId == "reallive-voice" && c.CanExtract), "NWK did not use the explicit reader plan.");

            var skipped = new GameScanner((_, _) => "skip").Scan(game);
            Require(skipped.ReaderTrials.Any(item => item.Source == "voices.nwk" && item.Reader == "skip") &&
                !skipped.Candidates.Any(c => c.EngineId == "reallive-voice" && c.CanExtract), "A skipped NWK still has a native entrance.");
        });

        test("TASK-034 named NWK samples nonempty tracks in a sparse directory", () =>
        {
            string game = Game("nwk-sparse");
            byte[] track = SiglusGameTests.Nwa();
            File.WriteAllBytes(Path.Combine(game, "voices.nwk"), VoiceBank(true, 20, 4, track));
            var candidate = new GameScanner().Scan(game).Candidates.SingleOrDefault(c => c.EngineId == "reallive-voice" && c.CanExtract);
            Require(candidate != null, "The only NWK track fell between fixed sample positions.");
            var project = new ExtractionService().Extract(candidate!, Output("nwk-sparse"), enableSemantic: false);
            var asset = project.Assets.Single(item => item.Name == "voices#00005.wav");
            Require(asset.ArchiveIndex == 4 && File.ReadAllBytes(asset.RawPath).AsSpan(44).SequenceEqual(track.AsSpan(44)),
                "NWK lost the source slot or PCM bytes.");
        });

        test("TASK-034 explicit OVK verifies a sparse bank while automatic unnamed detection stays strict", () =>
        {
            string game = Game("ovk-plan");
            byte[] track = ValkyriaEvidenceTests.CopyVorbisTone();
            byte[] bank = VoiceBank(false, 2, 1, track);
            File.WriteAllBytes(Path.Combine(game, "voices.bin"), bank);
            var ordinary = new GameScanner().Scan(game);
            Require(!ordinary.Candidates.Any(c => c.EngineId == "reallive-voice" && c.CanExtract),
                "An unnamed sparse bank was guessed without a reader plan.");
            var planned = new GameScanner((path, _) => Path.GetFileName(path) == "voices.bin" ? "ovk" : null).Scan(game);
            Require(planned.ReaderTrials.Any(item => item is { Source: "voices.bin", Reader: "ovk", Reason: "accepted" }),
                "The planned OVK failed to sample the later track.");
            var candidate = planned.Candidates.Single(c => c.EngineId == "reallive-voice" && c.CanExtract);
            var item = new ExtractionService().Extract(candidate, Output("ovk-plan"), enableSemantic: false).Assets.Single();
            Require(item.Name == "voices#00002.ogg" && item.ArchiveIndex == 1 && File.ReadAllBytes(item.RawPath).SequenceEqual(track),
                "OVK did not preserve the original slot and Vorbis payload.");
        });

        test("TASK-034 named Siglus OVK with an empty first slot can attest Scene.pck", () =>
        {
            string game = Game("siglus-ovk");
            byte[] track = ValkyriaEvidenceTests.CopyVorbisTone();
            SiglusGameTests.Write(game, "Scene.pck", SiglusGameTests.ArchiveDirectory());
            SiglusGameTests.Write(game, "koe/0001.ovk", VoiceBank(false, 2, 1, track));

            var scan = new GameScanner().Scan(game);
            var candidate = scan.Candidates.SingleOrDefault(item => item.EngineId == "siglus" && item.CanExtract);
            Require(candidate != null && candidate.Packages.Any(path => Path.GetFileName(path) == "0001.ovk"),
                "The valid later OVK slot did not confirm the Siglus scene entrance.");
            var project = new ExtractionService().Extract(candidate!, Output("siglus-ovk"), enableSemantic: false);
            var audio = project.Assets.Single(item => item.ArchiveIndex == 1 && item.Kind == "audio");
            Require(File.ReadAllBytes(audio.RawPath).SequenceEqual(track), "The recognized Siglus OVK failed full Vorbis extraction.");

            var planned = new GameScanner((path, _) => Path.GetFileName(path) == "0001.ovk" ? "ovk" : null).Scan(game);
            Require(planned.ReaderTrials.Any(item => item.Reader == "ovk" && item.Reason == "accepted" && item.Selection == "显式试读计划") &&
                planned.Candidates.Single(c => c.EngineId == "siglus").PackageReaders.Values.Contains(SiglusGame.Ovk),
                "The OVK plan discarded Siglus ownership and its slot checks.");
        });

        test("TASK-034 named SUD walks empty blocks before its first Vorbis payload", () =>
        {
            string game = Game("sud");
            byte[] track = ValkyriaEvidenceTests.CopyVorbisTone();
            const int firstPacket = 100;
            byte[] bank = new byte[firstPacket + track.Length];
            Put(bank, firstPacket - sizeof(uint), track.Length);
            track.CopyTo(bank, firstPacket);
            File.WriteAllBytes(Path.Combine(game, "voices.sud"), bank);
            File.WriteAllBytes(Path.Combine(game, "empty.sud"), new byte[128]);
            File.WriteAllBytes(Path.Combine(game, "unnamed.bin"), bank);
            var scan = new GameScanner().Scan(game);
            var entrance = scan.Candidates.SingleOrDefault(c => c.EngineId == "catalog-archives" && c.CanExtract);
            Require(entrance != null && entrance.PackageReaders.Count == 1 &&
                Path.GetFileName(entrance.PackageReaders.Single().Key) == "voices.sud" && entrance.PackageReaders.Single().Value == "SUD",
                "Catalog must recognize only the structurally proven named SUD.");
            var item = new ExtractionService().Extract(entrance!, Output("sud"), enableSemantic: false).Assets.Single();
            Require(item.Name == "00000.ogg" && File.ReadAllBytes(item.RawPath).SequenceEqual(track), "The later SUD track disappeared or was modified.");
        });

        test("TASK-034 explicit AdvDX trial runs despite an automatically valid Catalog PACK", () =>
        {
            string game = Game("pack-plan");
            string path = Path.Combine(game, "collision.pkd");
            byte[] archive = new byte[180];
            "PACK"u8.CopyTo(archive);
            Put(archive, 4, 1);
            "item.txt"u8.CopyTo(archive.AsSpan(8));
            // The CDPA and AdvDX indexes both fit but refer to distinct payloads.
            Put(archive, 40, 4);
            Put(archive, 44, 148);
            Put(archive, 136, 4);
            Put(archive, 140, 156);
            "cdpa"u8.CopyTo(archive.AsSpan(148));
            "pkd!"u8.CopyTo(archive.AsSpan(156));
            File.WriteAllBytes(path, archive);

            var normal = new GameScanner().Scan(game);
            Require(normal.Candidates.Any(c => c.PackageReaders.GetValueOrDefault(path) == "PACK/CDPA"),
                "Fixture does not establish the automatic Catalog collision.");
            var planned = new GameScanner((_, _) => "advdx").Scan(game);
            Require(planned.ReaderTrials.Any(item => item is { Source: "collision.pkd", Reader: "advdx", Reason: "accepted" }),
                "Catalog intercepted the explicit AdvDX choice.");
            var chosen = planned.Candidates.Single(c => c.EngineId == "advdx" && c.CanExtract);
            var item = new ExtractionService().Extract(chosen, Output("pack-plan"), enableSemantic: false).Assets.Single();
            Require(File.ReadAllBytes(item.RawPath).AsSpan().SequenceEqual("pkd!"u8), "Extraction followed the Catalog interpretation instead of the plan.");
        });

        test("TASK-034 explicit BGI and XP3 readers still enforce their format headers", () =>
        {
            string game = Game("known-plans");
            File.WriteAllBytes(Path.Combine(game, "legacy.arc"), BgiArchive(false, 1));
            File.WriteAllBytes(Path.Combine(game, "new.arc"), BgiArchive(true, 1));
            File.WriteAllBytes(Path.Combine(game, "data.xp3"), Xp3Tests.Make("evidence.txt", "reader plan"u8.ToArray()));
            var accepted = new Dictionary<string, string> { ["legacy.arc"] = "bgi1", ["new.arc"] = "bgi20", ["data.xp3"] = "xp3" };
            var scan = new GameScanner((path, _) => accepted.GetValueOrDefault(Path.GetFileName(path))).Scan(game);
            Require(accepted.All(pair => scan.ReaderTrials.Any(item => item.Source == pair.Key && item.Reader == pair.Value &&
                item.Reason == "accepted" && item.Selection == "显式试读计划")), "A correct explicit BGI or XP3 reader was ignored.");

            var mismatched = new GameScanner((path, _) => Path.GetFileName(path) == "legacy.arc" ? "bgi20" : "bgi1").Scan(game);
            Require(mismatched.ReaderTrials.All(item => item.Result == "candidate" && item.Reason == "directory-invalid") &&
                !mismatched.Candidates.Any(c => c.CanExtract), "The explicit plan overrode a conflicting format header.");
        });

        RunPortableProfileTests(work, test);
    }

    private static byte[] VoiceBank(bool nwk, int count, int trackSlot, byte[] audio)
    {
        int width = nwk ? 12 : 16;
        int payloadStart = sizeof(uint) + count * width;
        byte[] bank = new byte[payloadStart + audio.Length];
        Put(bank, 0, count);
        for (int index = 0; index < count; index++)
        {
            int row = sizeof(uint) + index * width;
            Put(bank, row, index == trackSlot ? audio.Length : 0);
            Put(bank, row + 4, payloadStart);
            Put(bank, row + 8, index + 1);
            if (!nwk) Put(bank, row + 12, index == trackSlot ? audio.Length : 0);
        }
        audio.CopyTo(bank, payloadStart);
        return bank;
    }

    private static void Put(byte[] bytes, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);

    private static byte[] BgiArchive(bool arc20, int count)
    {
        var payload = "plain fixture"u8;
        int width = arc20 ? 128 : 32;
        int nameBytes = arc20 ? 96 : 16;
        int dataStart = 16 + count * width;
        byte[] archive = new byte[dataStart + count * payload.Length];
        (arc20 ? "BURIKO ARC20"u8 : "PackFile    "u8).CopyTo(archive);
        Put(archive, 12, count);
        for (int i = 0; i < count; i++)
        {
            int row = 16 + i * width;
            System.Text.Encoding.ASCII.GetBytes($"file{i}.txt").CopyTo(archive, row);
            Put(archive, row + nameBytes, i * payload.Length);
            Put(archive, row + nameBytes + 4, payload.Length);
            payload.CopyTo(archive.AsSpan(dataStart + i * payload.Length));
        }
        return archive;
    }

    private static void Require(bool success, string message)
    {
        if (!success) throw new InvalidDataException(message);
    }

    static partial void RunPortableProfileTests(string work, Action<string, Action> test);
}
