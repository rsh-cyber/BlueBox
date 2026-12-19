using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task074MusicTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task074-music")).FullName;
        test("TASK-074 MIDI formats 0, 1 and 2 retain music and report track and tempo events", () =>
        {
            for (int format = 0; format <= 2; format++)
            {
                var path = Save(work, $"smf-{format}", "song.mid", Midi(format));
                var expected = File.ReadAllBytes(path);
                var project = Extract(path, "MIDI", work, $"midi-output-{format}");
                var original = project.Assets.Single(asset => asset.Name == "song.mid");
                Check(original.Kind == "audio" && original.Category == "音乐" &&
                    File.ReadAllBytes(original.RawPath).SequenceEqual(expected), "MIDI raw bytes or category changed.");
                using var metadata = Metadata(project);
                Check(metadata.RootElement.GetProperty("format").GetString() == "MIDI" &&
                    metadata.RootElement.GetProperty("midiFormat").GetInt32() == format &&
                    metadata.RootElement.GetProperty("tracks").GetInt32() == (format == 0 ? 1 : 2) &&
                    metadata.RootElement.GetProperty("tempoChanges").GetInt32() == (format == 0 ? 1 : 2) &&
                    metadata.RootElement.GetProperty("ticksPerQuarter").GetInt32() == 96,
                    "MIDI metadata was not derived from the track data.");
            }
        });
        test("TASK-074 MIDI handles valid SMPTE division and rejects malformed event lengths or running status", () =>
        {
            byte[] smpte = Midi(0);
            smpte[12] = unchecked((byte)-25); smpte[13] = 40;
            var project = Extract(Save(work, "smpte", "song.midi", smpte), "MIDI", work, "midi-smpte-output");
            using var metadata = Metadata(project);
            Check(metadata.RootElement.GetProperty("smpteFramesPerSecond").GetInt32() == 25, "SMPTE base was lost.");
            Reject(Save(work, "midi-vlq", "bad.mid", Midi(0, [0x81, 0x80, 0x80, 0x80, 0])), "MIDI", "变长");
            Reject(Save(work, "midi-status", "bad.mid", Midi(0, [0, 0x3c, 0x40, 0])), "MIDI", "状态");
            Reject(Save(work, "midi-short", "bad.mid", Midi(0)[..^1]), "MIDI", "边界");
        });
        test("TASK-074 MIDI reports meter and distinguishes delayed tempo from initial tempo", () =>
        {
            byte[] data = [0, 0xff, 0x58, 4, 6, 3, 24, 8, 96, 0xff, 0x51, 3, 4, 0x93, 0xe0, 0, 0xff, 0x2f, 0];
            var project = Extract(Save(work, "meter", "song.mid", Midi(0, data)), "MIDI", work, "meter-output");
            using var metadata = Metadata(project);
            var info = metadata.RootElement;
            Check(info.GetProperty("firstTimeSignatureNumerator").GetInt32() == 6 &&
                info.GetProperty("firstTimeSignatureDenominator").GetInt32() == 8 &&
                info.GetProperty("timeSignatureChanges").GetInt32() == 1 &&
                info.GetProperty("initialTempoUsPerBeat").GetInt32() == 500000, "MIDI initial timing or meter was incorrect.");
            Reject(Save(work, "bad-meter", "bad.mid", Midi(0, [0, 0xff, 0x58, 0, 0, 0xff, 0x2f, 0])), "MIDI", "节拍");
        });
        test("TASK-074 MOD S3M XM and IT export original bytes and pattern metadata", () =>
        {
            foreach (var (tag, file) in new[] { ("MOD", Mod()), ("S3M", S3m()), ("XM", Xm()), ("IT", It()) })
            {
                string name = "score." + tag.ToLowerInvariant();
                var path = Save(work, tag, name, file);
                var project = Extract(path, tag, work, "module-output-" + tag);
                var original = project.Assets.Single(asset => asset.Name == name);
                Check(original.Kind == "audio" && original.Category == "音乐" &&
                    File.ReadAllBytes(original.RawPath).SequenceEqual(file), $"{tag} bytes or category changed.");
                using var metadata = Metadata(project);
                Check(metadata.RootElement.GetProperty("format").GetString() == tag &&
                    metadata.RootElement.GetProperty("patterns").GetInt32() == 1, $"{tag} pattern metadata missing.");
            }
        });
        test("TASK-074 Tracker validates pointers and rejects unrelated same-extension files", () =>
        {
            byte[] mod = Mod(); mod[952] = 64;
            byte[] s3m = S3m(); Set16(s3m, 97, ushort.MaxValue);
            byte[] xm = Xm(); Set16(xm, 343, 256);
            byte[] it = It(); Set32(it, 193, uint.MaxValue);
            foreach (var (tag, file) in new[] { ("MOD", mod), ("S3M", s3m), ("XM", xm), ("IT", it) })
            {
                string name = "bad." + tag.ToLowerInvariant();
                Reject(Save(work, "bad-" + tag, name, file), tag, "边界");
                string unrelated = Save(work, "plain-" + tag, name, new byte[1500]);
                var scan = Probe(unrelated);
                Check(!scan.Findings.Any(finding => finding.ReaderKey == tag), "An unrelated file selected " + tag);
            }
            var s3mEvent = S3m();
            s3mEvent[^1] = 0x20;
            Reject(Save(work, "s3m-truncated-event", "bad.s3m", s3mEvent), "S3M", "事件");
        });
    }

    private static byte[] Midi(int format, byte[]? track = null)
    {
        byte[] payload = track ?? [0, 0xff, 0x51, 3, 7, 0xa1, 0x20, 0, 0x90, 60, 100, 96, 60, 0, 0, 0xff, 0x2f, 0];
        int count = format == 0 ? 1 : 2;
        var bytes = new byte[14 + count * (8 + payload.Length)];
        "MThd"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(4), 6);
        BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(8), (short)format);
        BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(10), (short)count);
        BinaryPrimitives.WriteInt16BigEndian(bytes.AsSpan(12), 96);
        for (int i = 0; i < count; i++)
        {
            var row = bytes.AsSpan(14 + i * (8 + payload.Length));
            "MTrk"u8.CopyTo(row);
            BinaryPrimitives.WriteInt32BigEndian(row[4..], payload.Length);
            payload.CopyTo(row[8..]);
        }
        return bytes;
    }

    private static byte[] Mod()
    {
        var bytes = new byte[1084 + 1024 + 4];
        "Fixture MOD"u8.CopyTo(bytes);
        bytes[43] = 2;
        bytes[45] = 64;
        bytes[950] = 1;
        "M.K."u8.CopyTo(bytes.AsSpan(1080));
        bytes[^1] = 2;
        return bytes;
    }

    private static byte[] S3m()
    {
        var bytes = new byte[114 + 64];
        "Fixture S3M"u8.CopyTo(bytes);
        bytes[28] = 0x1a; bytes[29] = 16;
        Set16(bytes, 32, 1); Set16(bytes, 36, 1); Set16(bytes, 42, 1);
        "SCRM"u8.CopyTo(bytes.AsSpan(44));
        bytes.AsSpan(65, 31).Fill(255);
        Set16(bytes, 97, 7);
        Set16(bytes, 112, 66);
        return bytes;
    }

    private static byte[] Xm()
    {
        var bytes = new byte[346];
        "Extended Module: "u8.CopyTo(bytes);
        "Fixture XM"u8.CopyTo(bytes.AsSpan(17));
        bytes[37] = 0x1a;
        Set16(bytes, 58, 0x104); Set32(bytes, 60, 276); Set16(bytes, 64, 1); Set16(bytes, 68, 1);
        Set16(bytes, 70, 1); Set16(bytes, 76, 6); Set16(bytes, 78, 125);
        Set32(bytes, 336, 9); Set16(bytes, 341, 1); Set16(bytes, 343, 1);
        bytes[345] = 0x80;
        return bytes;
    }

    private static byte[] It()
    {
        var bytes = new byte[217];
        "IMPMFixture IT"u8.CopyTo(bytes);
        Set16(bytes, 32, 1); Set16(bytes, 38, 1); Set16(bytes, 40, 0x214); Set16(bytes, 42, 0x214);
        bytes.AsSpan(65, 63).Fill(255);
        Set32(bytes, 193, 208); Set16(bytes, 208, 1); Set16(bytes, 210, 1);
        return bytes;
    }

    private static void Set16(byte[] bytes, int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), value);
    private static void Set32(byte[] bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);

    private static ScanInventory Probe(string path)
    {
        var scan = new ScanInventory(Path.GetDirectoryName(path)!, default);
        scan.Collect(null); scan.Inspect(null);
        return scan;
    }

    private static void Reject(string path, string tag, string reason)
    {
        var scan = Probe(path);
        Check(!scan.Findings.Any(f => f.ReaderKey == tag && f.NativeReadable) &&
            scan.Report.ReaderTrials.Any(trial => trial.Detail.Contains(reason)), $"{tag} did not explain {reason}.");
    }

    private static JsonDocument Metadata(ProjectSession project) =>
        JsonDocument.Parse(File.ReadAllBytes(project.Assets.Single(asset => asset.Name.EndsWith(".metadata.json", StringComparison.Ordinal)).RawPath));

    private static ProjectSession Extract(string path, string tag, string work, string output)
    {
        var result = new GameScanner().Scan(Path.GetDirectoryName(path)!);
        var candidate = result.Candidates.SingleOrDefault(c => c.CanExtract && c.PackageReaders.GetValueOrDefault(path) == tag);
        Check(candidate != null, "No normal extraction route for " + tag);
        return new ExtractionService().Extract(candidate!, Path.Combine(work, output));
    }

    private static string Save(string root, string dir, string name, byte[] bytes)
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, dir)).FullName, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void Check(bool value, string error)
    {
        if (!value) throw new InvalidOperationException(error);
    }
}
