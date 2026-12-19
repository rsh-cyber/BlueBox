using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task073ClickteamGameCreatorTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        var work = Directory.CreateDirectory(Path.Combine(root, "task073-clickteam-gamecreator")).FullName;
        var json = "{\"name\":\"fixture\",\"enabled\":true}"u8.ToArray();
        test("TASK-073 GameCreator clear JSON preserves the payload and the wrapper name", () =>
        {
            string path = Save("creator", "Project.json", Zip(("data/config.json", json)));
            var session = Extract(path, "GC/JSON", "creator-output");
            Check(session.Assets.Any(asset => asset.Name == "Project.json" &&
                File.ReadAllBytes(asset.RawPath).SequenceEqual(json)), "GameCreator JSON route or original bytes changed.");
        });
        test("TASK-073 GameCreator clear multipart ZIP and ordinary ZIP keep their own paths", () =>
        {
            string path = Save("multi", "Project.json", Zip(("nested/a.json", json), ("nested/b.json", json)));
            var session = Extract(path, "GC/JSON", "creator-multi-output");
            Check(session.Assets.Select(a => a.Name).ToHashSet().IsSupersetOf(["nested/a.json", "nested/b.json"]),
                "GameCreator lost distinct paths.");
            string zip = Save("plain-zip", "normal.zip", File.ReadAllBytes(path));
            Check(Scan(zip).Findings.Any(f => f.ReaderKey == "ZIP" && f.NativeReadable), "An ordinary ZIP was rerouted.");
        });
        test("TASK-073 GameCreator Ogg wrappers remain extractable beyond the common media sample limit", () =>
        {
            byte[] ogg = Task034IntakeTests.Opus();
            string path = "";
            for (int i = 0; i < 6; i++) path = Save("creator-ogg", $"voice{i}.ogg", Zip(("inner.ogg", ogg)));
            var session = Extract(path, "GC/AUDIO", "creator-ogg-output");
            Check(session.Assets.Count(asset => asset.Kind == "audio" &&
                File.ReadAllBytes(asset.RawPath).SequenceEqual(ogg)) == 6, "GameCreator audio or directory sampling changed.");
        });
        test("TASK-073 GameCreator MP3 and MP4 wrappers preserve their validated original bytes", () =>
        {
            var mp3 = new byte[2 * 417];
            byte[] frame = [0xFF, 0xFB, 0x90, 0x00];
            frame.CopyTo(mp3, 0);
            frame.CopyTo(mp3, 417);
            byte[] mp4 = [0, 0, 0, 20, .. "ftypisom"u8, 0, 0, 2, 0, .. "isom"u8, 0, 0, 0, 9, .. "mdat"u8, 1];
            foreach (var (extension, reader, payload) in new[] { (".mp3", "GC/AUDIO", mp3), (".mp4", "ZIP/GC", mp4) })
            {
                string path = Save("creator-media", "clip" + extension, Zip(("inner" + extension, payload)));
                Check(Scan(path).Findings.Any(f => f.ReaderKey == reader && f.NativeReadable), "Missing GameCreator route.");
                var member = CatalogArchives.Read(path, reader, default, (_, _, error) =>
                    throw new InvalidOperationException(error), Path.GetDirectoryName(path)!).Single();
                Check(member.Name == "clip" + extension && member.Decoded.AsSpan().SequenceEqual(payload),
                    "GameCreator changed the media payload.");
            }
        });
        test("TASK-073 GameCreator denies protected, duplicate, unsafe and truncated ZIP metadata", () =>
        {
            byte[] locked = Zip(("config.json", json));
            int central = locked.AsSpan().IndexOf("PK\x01\x02"u8);
            locked[6] |= 1;
            locked[central + 8] |= 1;
            Reject(Save("locked", "Project.json", locked), "GC/JSON", "加密");
            Reject(Save("duplicate", "Project.json", Zip(("a.json", json), ("A.json", json))), "GC/JSON", "重复");
            Reject(Save("unsafe", "Project.json", Zip(("../a.json", json))), "GC/JSON", "路径");
            Reject(Save("truncated", "Project.json", locked[..^10]), "GC/JSON", "目录");
        });
        test("TASK-073 modern directory probes account for the shared scan budget", () =>
        {
            byte[] bytes = Zip(("config.json", json));
            string path = Save("probe-limit", "Project.json", bytes);
            var scan = new ScanInventory(Path.GetDirectoryName(path)!, default);
            scan.Collect(null);
            scan.Report.HeaderBytesRead = 32 * 1024 * 1024 - 1;
            CatalogArchives.Inspect(scan, scan.Files.Single(), bytes[..4]);
            Check(scan.Report.ProbeLimited && scan.Findings.All(f => !f.NativeReadable) &&
                scan.Report.ReaderTrials.Any(trial => trial.Reason == "probe-deferred"), "The modern probe bypassed the scan budget.");
        });
        test("TASK-073 public binary matching distinguishes GameMaker FORM from AIFF", () =>
        {
            Check(!AgentFormatDb.MatchPublicSignatures("FORM\0\0\0\u0010AIFF"u8).Contains("gamemaker-win") &&
                AgentFormatDb.MatchPublicSignatures("FORM\0\0\0\u0010GEN8"u8).Contains("gamemaker-win"),
                "Public inspection accepts an unrelated IFF form.");
        });
        test("TASK-073 Clickteam Fusion CCN extracts verified image and audio banks and compressed text", () =>
        {
            byte[] wav = Wave();
            byte[] data = Ccn((0x2224, 1, Packed(Encoding.Unicode.GetBytes("Fixture\0"))),
                (0x6666, 0, ImageBank()), (0x6668, 0, SoundBank(wav)), (0x1234, 0, [1, 2]));
            string path = Save("fusion", "game.ccn", data);
            var session = Extract(path, "CCN", "fusion-output");
            Check(session.Assets.Any(a => a.Name == "AppName.txt" && File.ReadAllText(a.RawPath) == "Fixture"),
                "Fusion text did not decode.");
            Check(session.Assets.Any(a => a.Name == "Sounds/tone.wav" && File.ReadAllBytes(a.RawPath).SequenceEqual(wav)),
                "Fusion WAV did not survive unchanged.");
            var image = session.Assets.Single(a => a.Name == "Images/img_00001.png");
            Check(WrappedPictures.DecodePngPixels(File.ReadAllBytes(image.RawPath), default).Bgra.SequenceEqual(new byte[] { 25, 17, 9, 233 }),
                "Fusion PNG pixel changed.");
        });
        test("TASK-073 Clickteam Fusion PE overlay is used only with a checked executable and CCN directory", () =>
        {
            byte[] exe = Pe();
            byte[] payload = Ccn((0x2224, 0, Encoding.Unicode.GetBytes("Overlay\0")));
            string path = Save("fusion-exe", "game.exe", [.. exe, .. payload]);
            var session = Extract(path, "CCN", "fusion-exe-output");
            Check(session.Assets.Any(a => a.Name == "AppName.txt" && File.ReadAllText(a.RawPath) == "Overlay"),
                "Fusion PE went through a different entry point.");
            File.WriteAllBytes(path, exe);
            Check(!Scan(path).Findings.Any(f => f.ReaderKey == "CCN"), "Ordinary PE was rerouted.");
            File.WriteAllBytes(path, [.. new byte[1024], .. payload]);
            Check(!Scan(path).Findings.Any(f => f.ReaderKey == "CCN"), "Overlay without a valid PE was read.");
        });
        test("TASK-073 Clickteam Fusion reports encrypted chunks, invalid names and truncated chunks", () =>
        {
            Reject(Save("fusion-locked", "game.ccn", Ccn((0x2224, 2, [1, 2, 3, 4]))), "CCN", "加密");
            Reject(Save("fusion-short", "game.ccn", Ccn((0x6668, 0, SoundBank(Wave())))[..^10]), "CCN", "截断");
            string path = Save("fusion-unsafe", "game.ccn", Ccn((0x2224, 0, Encoding.Unicode.GetBytes("Safe\0")),
                (0x6668, 0, SoundBank(Wave(), "../tone"))));
            var errors = new List<string>();
            var rows = CatalogArchives.Read(path, "CCN", default, (_, _, error) => errors.Add(error),
                Path.GetDirectoryName(path)!).ToArray();
            Check(rows.Length == 1 && errors.Any(error => error.Contains("路径")), "Unsafe sound name went unreported.");
        });

        string Save(string dir, string filename, byte[] bytes)
        {
            string path = Path.Combine(Directory.CreateDirectory(Path.Combine(work, dir)).FullName, filename);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        ProjectSession Extract(string path, string reader, string output)
        {
            var candidate = new GameScanner().Scan(Path.GetDirectoryName(path)!).Candidates.SingleOrDefault(c =>
                c.CanExtract && c.PackageReaders.TryGetValue(path, out var id) && id == reader);
            Check(candidate != null, "Game scan did not select " + reader);
            return new ExtractionService().Extract(candidate!, Path.Combine(work, output));
        }
    }

    private static ScanInventory Scan(string path)
    {
        var scan = new ScanInventory(Path.GetDirectoryName(path)!, default);
        scan.Collect(null);
        scan.Inspect(null);
        return scan;
    }

    private static void Reject(string path, string tag, string reason)
    {
        var scan = Scan(path);
        Check(!scan.Findings.Any(f => f.ReaderKey == tag && f.NativeReadable), tag + " accepted an invalid fixture.");
        Check(scan.Report.ReaderTrials.Any(trial => trial.Detail.Contains(reason)), "Expected diagnostic " + reason);
    }

    private static byte[] Zip(params (string Name, byte[] Payload)[] members)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var member in members)
            {
                using var input = zip.CreateEntry(member.Name).Open();
                input.Write(member.Payload);
            }
        return buffer.ToArray();
    }

    private static byte[] Ccn(params (int Id, int Mode, byte[] Bytes)[] chunks) => Write(w =>
    {
        w.Write("PAMU"u8);
        w.Write(770);
        w.Write(2);
        w.Write(292);
        foreach (var chunk in chunks)
        {
            w.Write((ushort)chunk.Id); w.Write((ushort)chunk.Mode); w.Write(chunk.Bytes.Length); w.Write(chunk.Bytes);
        }
        w.Write((ushort)0x7f7f); w.Write((ushort)0); w.Write(0);
    });

    private static byte[] ImageBank() => Write(w =>
    {
        byte[] raw = Write(image =>
        {
            image.Write(0); image.Write(1); image.Write(4); image.Write((short)1); image.Write((short)1);
            image.Write((byte)8); image.Write(new byte[15]); image.Write(new byte[] { 9, 17, 25, 233 });
        });
        byte[] packed = Deflate(raw);
        w.Write(1); w.Write(2); w.Write(raw.Length); w.Write(packed.Length); w.Write(packed);
    });

    private static byte[] SoundBank(byte[] wave, string name = "tone") => Write(w =>
    {
        byte[] nameBytes = Encoding.Unicode.GetBytes(name + "\0");
        w.Write(1); w.Write(2); w.Write(0); w.Write(1); w.Write(nameBytes.Length + wave.Length);
        w.Write(0x20); w.Write(8000); w.Write(nameBytes.Length / 2); w.Write(nameBytes); w.Write(wave);
    });

    private static byte[] Wave() => Write(w =>
    {
        w.Write("RIFF"u8); w.Write(38); w.Write("WAVEfmt "u8); w.Write(16);
        w.Write((short)1); w.Write((short)1); w.Write(8000); w.Write(8000); w.Write((short)1); w.Write((short)8);
        w.Write("data"u8); w.Write(2); w.Write(new byte[] { 64, 128 });
    });

    private static byte[] Packed(byte[] plain) => Write(w =>
    {
        byte[] packed = Deflate(plain);
        w.Write(plain.Length); w.Write(packed.Length); w.Write(packed);
    });

    private static byte[] Deflate(byte[] plain)
    {
        using var bytes = new MemoryStream();
        using (var zlib = new ZLibStream(bytes, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(plain);
        return bytes.ToArray();
    }

    private static byte[] Write(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        write(writer);
        return stream.ToArray();
    }

    private static byte[] Pe()
    {
        var bytes = new byte[1024];
        "MZ"u8.CopyTo(bytes);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(128));
        ".text"u8.CopyTo(bytes.AsSpan(392));
        Set(60, 128); Set(132, 0x00018664); Set(148, 0x000200f0); Set(152, 0x20b);
        Set(184, 4096); Set(188, 512); Set(208, 8192); Set(212, 512); Set(260, 16);
        Set(400, 1); Set(404, 4096); Set(408, 512); Set(412, 512);
        return bytes;
        void Set(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);
    }

    private static void Check(bool value, string error)
    {
        if (!value) throw new InvalidOperationException(error);
    }
}
