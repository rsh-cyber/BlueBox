using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task069IsoCueFixtures
{
    internal const string IsoName = "HELLO.TXT";
    internal static readonly byte[] IsoPayload = "BlueBox optical data\n"u8.ToArray();
    private const int BlockSize = 2048;
    private const int AudioSectorSize = 2352;
    private const int VolumeSectors = 32;

    internal static void Run(string root, Action<string, Action> test)
    {
        string directory = Directory.CreateDirectory(Path.Combine(root, "task069-iso-cue")).FullName;
        test("TASK-069 ISO PVD, CP932 and multi-extent file written across nonadjacent sectors", () =>
        {
            byte[] image = CreateOldNamesIso(out byte[] joined);
            WithIso(image, directory, "names.iso", (reader, files) =>
            {
                Require(files.Format == "ISO9660" && files.Files.Count == 4, "Unexpected ISO primary directory.");
                VerifyFile(reader, files, IsoName, IsoPayload);
                VerifyFile(reader, files, "音声.TXT", "old"u8);
                VerifyFile(reader, files, "JOINED.DAT", joined);
                VerifyFile(reader, files, "EMPTY.DAT", []);
            });
        });

        test("TASK-069 ISO Joliet decodes UTF-16BE Chinese and Japanese names", () =>
        {
            WithIso(CreateJolietIso(), directory, "joliet.iso", (reader, files) =>
            {
                Require(files.Files.Count == 2, "Joliet directory did not replace the primary directory.");
                VerifyFile(reader, files, "中文.txt", IsoPayload);
                VerifyFile(reader, files, "日本語.txt", "japan"u8);
            });
        });

        test("TASK-069 ISO Rock Ridge joins NM fragments through a SUSP continuation", () =>
        {
            WithIso(CreateRockRidgeIso(), directory, "rock-ridge.iso", (reader, files) =>
                VerifyFile(reader, files, "長い名前.txt", IsoPayload));
        });

        test("TASK-069 ISO uses disc-relative extents in a later session only with a matching root", () =>
        {
            int startLba = 100;
            byte[] image = CreateCookedIso();
            Both32(Sector(image, 16)[80..], startLba + VolumeSectors);
            Both32(Sector(image, 16)[158..], startLba + 20);
            var root = Sector(image, 20);
            Both32(root[2..], startLba + 20);
            Both32(root[36..], startLba + 20);
            Both32(root[70..], startLba + 21);
            WithIso(image, directory, "session.iso", (reader, files) => VerifyFile(reader, files, IsoName, IsoPayload), startLba);
            RequireInvalid(() => WithIso(image, directory, "bad-session.iso", static (_, _) => { }, startLba + 1));
        });

        test("TASK-069 ISO rejects circular directories, traversal and broken extent chains", () =>
        {
            (byte[] Name, int Extent, int Length, byte Flags)[] records =
            [
                ("LOOP"u8.ToArray(), 20, BlockSize, 2),
                ("../ESCAPE.TXT;1"u8.ToArray(), 21, 1, 0),
                ("CON.TXT;1"u8.ToArray(), 21, 1, 0),
                ("OUT.DAT;1"u8.ToArray(), VolumeSectors, 1, 0),
                ("UNFINISHED.DAT;1"u8.ToArray(), 30, BlockSize, 0x80)
            ];
            for (int i = 0; i < records.Length; i++)
            {
                byte[] image = CreateCookedIso();
                var record = records[i];
                Record(image.AsSpan(NextRecord(image, 20)), record.Extent, record.Length, record.Flags, record.Name);
                RequireInvalid(() => WithIso(image, directory, $"bad-{i}.iso", static (_, _) => { }));
            }
        });

        test("TASK-069 CUE mixed stride honors stored INDEX 00 and synthetic PREGAP", () =>
        {
            string cue = CreateMixedCue(directory, out byte[] track02, out byte[] track03);
            var disc = CueDiscImage.Read(cue, default);
            Require(disc.Companions.Count == 1 && Path.GetFileName(disc.Companions[0]) == "mixed image.bin",
                "CUE did not claim its single BIN companion.");
            var session = disc.Sessions.Single();
            Require(session.Tracks.Count == 3, "CUE lost data or audio tracks.");
            var data = session.Tracks[0];
            Require(data.SectorCount == 32 && data.Offset == 0 && data.SectorSize == BlockSize,
                "First data track extended into its next track's stored pregap.");
            using var reader = new DiscSectorReader(data);
            VerifyFile(reader, IsoDiscFileSystem.Read(reader, directory, default)!, IsoName, IsoPayload);
            VerifyAudio(session.Tracks[1], 33, track02);
            VerifyAudio(session.Tracks[2], 38, track03);
        });

        test("TASK-069 CUE audio-only sessions strip WAV chunks and swap MOTOROLA PCM", () =>
        {
            string cue = CreateAudioCue(directory, out byte[] audio);
            var disc = CueDiscImage.Read(cue, default);
            Require(disc.Sessions.Select(session => session.Number).SequenceEqual([1, 2]), "CUE lost session numbers.");
            VerifyAudio(disc.Sessions[0].Tracks.Single(), 0, audio);
            VerifyAudio(disc.Sessions[1].Tracks.Single(), 1, audio);
        });

        test("TASK-069 CUE reads raw Mode 1 and XA Mode 2 files through their physical sector headers", () =>
        {
            foreach (int mode in new[] { 1, 2 })
            {
                string bin = $"mode{mode}.bin";
                File.WriteAllBytes(Path.Combine(directory, bin), CreateRawIso(mode));
                string path = Path.Combine(directory, $"mode{mode}.cue");
                File.WriteAllText(path, $"FILE {bin} BINARY\nTRACK 01 MODE{mode}/2352\nINDEX 01 00:00:00");
                var track = CueDiscImage.Read(path, default).Sessions.Single().Tracks.Single();
                using var reader = new DiscSectorReader(track);
                VerifyFile(reader, IsoDiscFileSystem.Read(reader, directory, default)!, IsoName, IsoPayload);
            }
        });

        test("TASK-069 CUE rejects traversal, missing INDEX 01, and truncated WAV", () =>
        {
            string path = Path.Combine(directory, "invalid.cue");
            File.WriteAllBytes(Path.Combine(directory, "truncated.wav"), "RIFF\x40\0\0\0WAVE"u8.ToArray());
            foreach (string cue in new[]
            {
                "FILE \"../mixed image.bin\" BINARY\nTRACK 01 AUDIO\nINDEX 01 00:00:00",
                "FILE \"mixed image.bin\" BINARY\nTRACK 01 AUDIO\nINDEX 00 00:00:00",
                "FILE truncated.wav WAVE\nTRACK 01 AUDIO\nINDEX 01 00:00:00"
            })
            {
                File.WriteAllText(path, cue);
                RequireInvalid(() => CueDiscImage.Read(path, default));
            }
        });
    }

    internal static byte[] CreateCookedIso()
    {
        byte[] image = new byte[VolumeSectors * BlockSize];
        Descriptor(Sector(image, 16), type: 1, root: 20);
        VolumeTerminator(Sector(image, 17));
        int at = RootDirectory(image, 20);
        Record(image.AsSpan(at), 21, IsoPayload.Length, 0, "HELLO.TXT;1"u8);
        IsoPayload.CopyTo(Sector(image, 21));
        return image;
    }

    internal static byte[] CreateOldNamesIso(out byte[] joined)
    {
        const int firstExtentBytes = 2039;
        byte[] image = CreateCookedIso();
        int at = NextRecord(image, 20);
        at += Record(image.AsSpan(at), 22, 3, 0, [0x89, 0xB9, 0x90, 0xBA, .. ".TXT;1"u8]);
        at += Record(image.AsSpan(at), 23, firstExtentBytes, 0x80, "JOINED.DAT;1"u8);
        at += Record(image.AsSpan(at), 25, 2, 0, "JOINED.DAT;1"u8);
        Record(image.AsSpan(at), 0, 0, 0, "EMPTY.DAT;1"u8);
        "old"u8.CopyTo(Sector(image, 22));
        Sector(image, 23).Fill(0xA5);
        "!\n"u8.CopyTo(Sector(image, 25));
        joined = new byte[firstExtentBytes + 2];
        joined.AsSpan(0, firstExtentBytes).Fill(0xA5);
        "!\n"u8.CopyTo(joined.AsSpan(firstExtentBytes));
        return image;
    }

    internal static byte[] CreateJolietIso()
    {
        byte[] image = CreateCookedIso();
        Descriptor(Sector(image, 17), type: 2, root: 26);
        "%/E"u8.CopyTo(Sector(image, 17)[88..]);
        VolumeTerminator(Sector(image, 18));
        int at = RootDirectory(image, 26);
        at += Record(image.AsSpan(at), 21, IsoPayload.Length, 0, Encoding.BigEndianUnicode.GetBytes("中文.txt;1"));
        Record(image.AsSpan(at), 22, 5, 0, Encoding.BigEndianUnicode.GetBytes("日本語.txt;1"));
        "japan"u8.CopyTo(Sector(image, 22));
        return image;
    }

    internal static byte[] CreateRockRidgeIso()
    {
        byte[] image = CreateCookedIso();
        Sector(image, 20).Clear();
        int at = RootDirectory(image, 20, [.. "SP"u8, 7, 1, 0xBE, 0xEF, 0]);
        ReadOnlySpan<byte> first = "長い"u8;
        ReadOnlySpan<byte> second = "名前.txt"u8;
        byte[] systemUse = new byte[first.Length + 5 + 28];
        "NM"u8.CopyTo(systemUse);
        systemUse[2] = (byte)(first.Length + 5);
        systemUse[3] = 1;
        systemUse[4] = 1;
        first.CopyTo(systemUse.AsSpan(5));
        Span<byte> continuation = systemUse.AsSpan(first.Length + 5);
        "CE"u8.CopyTo(continuation);
        continuation[2] = 28;
        continuation[3] = 1;
        Both32(continuation[4..], 27);
        Both32(continuation[12..], 13);
        Both32(continuation[20..], second.Length + 5);
        Span<byte> fragment = Sector(image, 27)[13..];
        "NM"u8.CopyTo(fragment);
        fragment[2] = (byte)(second.Length + 5);
        fragment[3] = 1;
        second.CopyTo(fragment[5..]);
        Record(image.AsSpan(at), 21, IsoPayload.Length, 0, "LONG.TXT;1"u8, systemUse);
        return image;
    }

    internal static byte[] CreateRawIso(int mode)
    {
        byte[] cooked = CreateCookedIso();
        byte[] raw = new byte[VolumeSectors * AudioSectorSize];
        for (int lba = 0; lba < VolumeSectors; lba++)
        {
            Span<byte> sector = raw.AsSpan(lba * AudioSectorSize, AudioSectorSize);
            sector[1..11].Fill(0xFF);
            sector[15] = (byte)mode;
            if (mode == 2)
            {
                sector[18] = 0x08; // XA Form 1 data submode, repeated in both copies of the subheader.
                sector[22] = 0x08;
            }
            Sector(cooked, lba).CopyTo(sector[(mode == 1 ? 16 : 24)..]);
        }
        return raw;
    }

    internal static string CreateMixedCue(string directory, out byte[] track02, out byte[] track03)
    {
        track02 = Pcm(2, 0x11, 0x73);
        track03 = Pcm(1, 0x76, 0x2B);
        using (var stream = File.Create(Path.Combine(directory, "mixed image.bin")))
        {
            stream.Write(CreateCookedIso());
            stream.Write(Pcm(1, 6, 5));
            stream.Write(track02);
            stream.Write(Pcm(1, 7, 5));
            stream.Write(track03);
        }
        string path = Path.Combine(directory, "mixed.cue");
        File.WriteAllText(path, """
            FILE "mixed image.bin" BINARY
              TRACK 01 MODE1/2048
                INDEX 01 00:00:00
              TRACK 02 AUDIO
                INDEX 00 00:00:32
                INDEX 01 00:00:33
              TRACK 03 AUDIO
                PREGAP 00:00:02
                INDEX 00 00:00:35
                INDEX 01 00:00:36
            """);
        return path;
    }

    internal static string CreateAudioCue(string directory, out byte[] audio)
    {
        audio = Pcm(1, 0x30, 0x56);
        byte[] wave = new byte[56 + audio.Length];
        "RIFF"u8.CopyTo(wave);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(4), wave.Length - 8);
        "WAVEJUNK\x03\0\0\0ABC\0fmt \x10\0\0\0"u8.CopyTo(wave.AsSpan(8));
        BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(32), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(34), 2);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(36), 44100);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(40), 176400);
        BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(44), 4);
        BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(46), 16);
        "data"u8.CopyTo(wave.AsSpan(48));
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(52), audio.Length);
        audio.CopyTo(wave.AsSpan(56));
        File.WriteAllBytes(Path.Combine(directory, "sample.wav"), wave);
        File.WriteAllBytes(Path.Combine(directory, "motorola.bin"), Pcm(1, 0x56, 0x30));
        string path = Path.Combine(directory, "audio.cue");
        File.WriteAllText(path, """
            REM SESSION 01
            FILE sample.wav WAVE
              TRACK 01 AUDIO
                INDEX 01 00:00:00
            REM SESSION 02
            FILE motorola.bin MOTOROLA
              TRACK 02 AUDIO
                INDEX 01 00:00:00
            """);
        return path;
    }

    private static void WithIso(byte[] image, string directory, string name, Action<DiscSectorReader, DiscDirectory> assert,
        long startLba = 0)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, image);
        using var reader = new DiscSectorReader(new TrackInfo(1, path, 0, VolumeSectors, TrackMode.Mode1, BlockSize, StartLba: startLba));
        var result = IsoDiscFileSystem.Read(reader, directory, default) ?? throw new InvalidOperationException("ISO signature was not recognized.");
        assert(reader, result);
    }

    private static void VerifyFile(DiscSectorReader reader, DiscDirectory directory, string name, ReadOnlySpan<byte> expected)
    {
        var file = directory.Files.SingleOrDefault(entry => entry.Name == name)
            ?? throw new InvalidOperationException($"ISO directory omitted {name}.");
        Require(file.Length == expected.Length, $"Unexpected length for {name}.");
        byte[] actual = new byte[expected.Length];
        int at = 0;
        foreach (var extent in file.Extents)
        {
            reader.ReadExactly(extent.Offset, actual.AsSpan(at, (int)extent.Length));
            at += (int)extent.Length;
        }
        Require(at == expected.Length && actual.AsSpan().SequenceEqual(expected), $"Unexpected bytes for {name}.");
    }

    private static void VerifyAudio(TrackInfo track, long startLba, byte[] expected)
    {
        Require(track.Mode == TrackMode.Audio && track.StartLba == startLba && track.SectorCount * AudioSectorSize == expected.Length,
            "Cue audio track has the wrong start or length.");
        byte[] actual = new byte[expected.Length];
        using (var stream = File.OpenRead(track.Path))
        {
            stream.Position = track.Offset;
            stream.ReadExactly(actual);
        }
        if (track.SwapAudio)
            for (int i = 0; i < actual.Length; i += 2)
                (actual[i], actual[i + 1]) = (actual[i + 1], actual[i]);
        Require(actual.AsSpan().SequenceEqual(expected), "Cue audio boundaries or byte order are incorrect.");
    }

    private static Span<byte> Sector(byte[] image, int lba) => image.AsSpan(lba * BlockSize, BlockSize);

    private static void Descriptor(Span<byte> descriptor, byte type, int root)
    {
        descriptor.Clear();
        descriptor[0] = type;
        "CD001\x01"u8.CopyTo(descriptor[1..]);
        Both32(descriptor[80..], VolumeSectors);
        Both16(descriptor[120..], 1);
        Both16(descriptor[124..], 1);
        Both16(descriptor[128..], BlockSize);
        Record(descriptor[156..], root, BlockSize, 2, [0]);
        descriptor[881] = 1;
    }

    private static void VolumeTerminator(Span<byte> record)
    {
        record.Clear();
        record[0] = 255;
        "CD001\x01"u8.CopyTo(record[1..]);
    }

    private static int RootDirectory(byte[] image, int lba, ReadOnlySpan<byte> systemUse = default)
    {
        int at = lba * BlockSize;
        at += Record(image.AsSpan(at), lba, BlockSize, 2, [0], systemUse);
        return at + Record(image.AsSpan(at), lba, BlockSize, 2, [1]);
    }

    private static int NextRecord(byte[] image, int lba)
    {
        int at = lba * BlockSize;
        while (image[at] != 0) at += image[at];
        return at;
    }

    private static int Record(Span<byte> destination, int extent, int length, byte flags, ReadOnlySpan<byte> name,
        ReadOnlySpan<byte> systemUse = default)
    {
        int systemUseOffset = 33 + name.Length + (name.Length % 2 == 0 ? 1 : 0);
        int size = systemUseOffset + systemUse.Length;
        size += size % 2;
        destination[..size].Clear();
        destination[0] = (byte)size;
        Both32(destination[2..], extent);
        Both32(destination[10..], length);
        destination[25] = flags;
        Both16(destination[28..], 1);
        destination[32] = (byte)name.Length;
        name.CopyTo(destination[33..]);
        systemUse.CopyTo(destination[systemUseOffset..]);
        return size;
    }

    private static void Both16(Span<byte> destination, int value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(destination, (ushort)value);
        BinaryPrimitives.WriteUInt16BigEndian(destination[2..], (ushort)value);
    }

    private static void Both32(Span<byte> destination, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(destination, value);
        BinaryPrimitives.WriteInt32BigEndian(destination[4..], value);
    }

    private static byte[] Pcm(int sectors, byte lo, byte hi)
    {
        byte[] samples = new byte[sectors * AudioSectorSize];
        for (int i = 0; i < samples.Length; i += 2)
        {
            samples[i] = lo;
            samples[i + 1] = hi;
        }
        return samples;
    }

    private static void RequireInvalid(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid disc image was accepted.");
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
