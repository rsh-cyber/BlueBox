using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task072VoiceTests
{
    private const string NekoTag = "NEKOPACK/4";
    private const string WillTag = "ARC/WillV2";

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task072-voice")).FullName;
        test("TASK-072 NEKOPACK4A reads protected, small, empty and validated plaintext members", () =>
        {
            byte[] plain = "protected Neko payload"u8.ToArray();
            byte[] small = [0xA5, 0x12, 0, 0x7F, 0xFF, 6, 9];
            byte[] ogg = OggPage();
            byte[] wave = Convert.FromHexString("524946462600000057415645666D74201000000001000100401F0000803E00000200100064617461020000000040");
            byte[] png = Convert.FromHexString("89504E470D0A1A0A0000000D49484452000000010000000108060000001F15C489" +
                "00000010494441547801010500FAFF00102040FF02240170BFDDC4D80000000049454E44AE426082");
            string path = Save(work, "voice-a.pak", Neko('A',
                ("packed.bin", Protect(plain)), ("tiny.bin", small), ("empty.bin", []),
                ("clear.ogg", ogg), ("clear.wav", wave), ("clear.png", png)));
            var members = ReadValid(path, NekoTag, 6).ToDictionary(row => row.Name, ReadBytes);
            Require(members["packed.bin"].SequenceEqual(plain), "Protected member was not restored.");
            Require(members["tiny.bin"].SequenceEqual(small), "Small member bytes changed.");
            Require(members["empty.bin"].Length == 0, "Empty member was lost or altered.");
            Require(members["clear.ogg"].SequenceEqual(ogg), "Plaintext Ogg was altered.");
            Require(members["clear.wav"].SequenceEqual(wave), "Plaintext WAVE was altered.");
            Require(members["clear.png"].SequenceEqual(png), "Plaintext PNG was altered.");
        });

        test("TASK-072 NEKOPACK4S reads its single-member directory", () =>
        {
            byte[] plain = "single member after the 4S index"u8.ToArray();
            string path = Save(work, "voice-s-packed.pak", Neko('S', ("packed.bin", Protect(plain))));
            Require(ReadBytes(ReadValid(path, NekoTag, 1).Single()).SequenceEqual(plain),
                "4S protected payload was not restored.");

            byte[] ogg = OggPage();
            path = Save(work, "voice-s-clear.pak", Neko('S', ("clear.ogg", ogg)));
            Require(ReadBytes(ReadValid(path, NekoTag, 1).Single()).SequenceEqual(ogg),
                "4S plaintext Ogg was not preserved.");

            byte[] small = [1, 2, 3];
            path = Save(work, "voice-s-tiny.pak", Neko('S', ("tiny.bin", small)));
            Require(ReadBytes(ReadValid(path, NekoTag, 1).Single()).SequenceEqual(small),
                "4S small payload was not preserved.");
        });

        test("TASK-072 NEKOPACK/4 rejects out-of-range entries and truncated names", () =>
        {
            byte[] bytes = Neko('A', ("bad.bin", Protect("payload"u8)));
            const int nameStart = 18;
            const int nameSize = 8;
            int mask = NameMask(bytes.AsSpan(nameStart, nameSize));
            Put(bytes, nameStart + nameSize, (bytes.Length + 1) ^ mask);
            RejectDirectory(Save(work, "neko-outside.pak", bytes), NekoTag);
            Put(bytes, 14, 256);
            RejectDirectory(Save(work, "neko-truncated.pak", bytes), NekoTag);
        });

        test("TASK-072 NEKOPACK/4 rejects unverified payloads without losing valid members", () =>
        {
            byte[] brokenOgg = OggPage();
            brokenOgg[^1] ^= 1;
            byte[] overBudget = Protect("invalid size"u8);
            Put(overBudget, overBudget.Length - 4, LegacyCompression.MaxOutput + 1);
            byte[] brokenZlib = Protect("invalid zlib"u8);
            brokenZlib[^5] ^= 1;
            string path = Save(work, "neko-invalid-members.pak", Neko('A',
                ("broken.ogg", brokenOgg), ("large.bin", overBudget), ("broken.bin", brokenZlib), ("ok.bin", [8, 7])));
            Inspect(path, NekoTag, 4);
            var rejected = new List<string>();
            var valid = CatalogArchives.Read(path, NekoTag, default, (_, name, _) => rejected.Add(name), work).Single();
            Require(valid.Name == "ok.bin" && ReadBytes(valid).SequenceEqual(new byte[] { 8, 7 }),
                "A bad member affected the valid member.");
            Require(rejected.SequenceEqual(new[] { "broken.ogg", "large.bin", "broken.bin" }),
                "Malformed media or zlib content escaped rejection.");
        });

        test("TASK-072 ARC/WillV2 reads UTF-16LE paths with zero index padding", () =>
        {
            byte[] ogg = OggPage();
            byte[] second = "second entry"u8.ToArray();
            string path = Save(work, "Voice.arc", Will(7, ("\\音声\\a.ogg", ogg), ("/voice/b.bin", second)));
            var members = ReadValid(path, WillTag, 2).ToDictionary(row => row.Name, ReadBytes);
            Require(members["音声/a.ogg"].SequenceEqual(ogg), "WillV2 lost or altered the first member.");
            Require(members["voice/b.bin"].SequenceEqual(second), "WillV2 lost or altered the second member.");
        });

        test("TASK-072 ARC/WillV2 rejects nonzero index padding, unsafe names and invalid offsets", () =>
        {
            byte[] ogg = OggPage();
            byte[] bytes = Will(4, ("voice.ogg", ogg));
            int paddingEnd = 8 + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)) - 1;
            bytes[paddingEnd] = 255;
            RejectDirectory(Save(work, "will-junk.arc", bytes), WillTag);
            bytes[paddingEnd] = 0;
            Put(bytes, 12, bytes.Length);
            RejectDirectory(Save(work, "will-outside.arc", bytes), WillTag);
            RejectDirectory(Save(work, "will-parent.arc", Will(4, ("\\..\\voice.ogg", ogg))), WillTag);
        });
    }

    private static byte[] Neko(char version, params (string Name, byte[] Body)[] members)
    {
        byte[][] names = members.Select(row => Encoding.ASCII.GetBytes(row.Name + "\0")).ToArray();
        int start = (version == 'A' ? 14 : 10) + names.Sum(name => 12 + name.Length);
        using var bytes = new MemoryStream();
        using var output = new BinaryWriter(bytes);
        output.Write("NEKOPACK4"u8);
        output.Write((byte)version);
        if (version == 'A') output.Write(start - 14);
        int data = start;
        for (int i = 0; i < members.Length; ++i)
        {
            byte[] name = names[i];
            byte[] body = members[i].Body;
            int mask = NameMask(name);
            output.Write(name.Length);
            output.Write(name);
            output.Write((body.Length == 0 ? 14 : data) ^ mask);
            output.Write(body.Length ^ mask);
            data += body.Length;
        }
        foreach (var row in members) output.Write(row.Body);
        return bytes.ToArray();
    }

    private static int NameMask(ReadOnlySpan<byte> name)
    {
        int mask = 0;
        foreach (byte value in name) mask += unchecked((sbyte)value);
        return mask;
    }

    private static byte[] Protect(ReadOnlySpan<byte> plain)
    {
        using var bytes = new MemoryStream();
        using (var deflate = new ZLibStream(bytes, CompressionMode.Compress, leaveOpen: true)) deflate.Write(plain);
        byte[] result = new byte[bytes.Length + 4];
        bytes.ToArray().CopyTo(result, 0);
        Put(result, result.Length - 4, plain.Length);
        int key = result.Length / 8 + 0x22;
        for (int i = 0; i < 4; ++i) result[i] ^= (byte)(key << (3 * i));
        return result;
    }

    private static byte[] Will(int padding, params (string Name, byte[] Body)[] members)
    {
        byte[][] names = members.Select(row => Encoding.Unicode.GetBytes(row.Name + "\0")).ToArray();
        using var bytes = new MemoryStream();
        using var output = new BinaryWriter(bytes);
        output.Write(members.Length);
        output.Write(names.Sum(name => 8 + name.Length) + padding);
        int relative = 0;
        for (int i = 0; i < members.Length; ++i)
        {
            output.Write(members[i].Body.Length);
            output.Write(relative);
            output.Write(names[i]);
            relative += members[i].Body.Length;
        }
        output.Write(new byte[padding]);
        foreach (var row in members) output.Write(row.Body);
        return bytes.ToArray();
    }

    private static byte[] OggPage() =>
        Convert.FromHexString("4F676753000600000000000000000100000000000000DD835D7E0103424258");

    private static ResourceSlice[] ReadValid(string path, string tag, int count)
    {
        Inspect(path, tag, count);
        return CatalogArchives.Read(path, tag, default, (_, name, error) =>
            throw new InvalidOperationException($"{name} was rejected: {error}"), Path.GetDirectoryName(path)!).ToArray();
    }

    private static void Inspect(string path, string tag, int count)
    {
        byte[] prefix = File.ReadAllBytes(path);
        var file = new ScanFile { Path = path, Length = prefix.LongLength };
        Require(LegacyArchives.Candidates(prefix.AsSpan(0, Math.Min(96, prefix.Length)), file).Contains(tag),
            $"Candidate precheck did not recognize {tag}.");
        using var source = File.OpenRead(path);
        Require(LegacyArchives.Inspect(source, tag, default, file.Directory) == count,
            $"Wrong directory member count for {tag}.");
    }

    private static void RejectDirectory(string path, string tag)
    {
        using var source = File.OpenRead(path);
        try { LegacyArchives.Inspect(source, tag, default, Path.GetDirectoryName(path)!); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException($"Malformed directory was accepted by {tag}.");
    }

    private static byte[] ReadBytes(ResourceSlice row)
    {
        if (row.Decoded is { } decoded) return decoded;
        using var input = row.OpenPayload?.Invoke() ?? File.OpenRead(row.Source);
        if (row.OpenPayload == null) input.Position = row.Offset;
        byte[] result = new byte[checked((int)row.Length)];
        input.ReadExactly(result);
        return result;
    }

    private static string Save(string work, string name, byte[] contents)
    {
        string path = Path.Combine(work, name);
        File.WriteAllBytes(path, contents);
        return path;
    }

    private static void Put(byte[] bytes, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
