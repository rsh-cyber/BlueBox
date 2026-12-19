using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class TopicCBresTests
{
    private const int Salt = 0x600, SaltRva = 0x2200;
    private const int Code = 0x200, Data = 0x400, Resources = 0x3400;
    private const int Base = 0x400000;

    internal static void Run(string root, Action<string, Action> test)
    {
        test("TASK-083 synthetic bres PE32, TJS call binding and movable DLL configuration", () =>
        {
            byte[] exe = Build(out byte[] dll);
            string path = Path.Combine(root, "static-PE.bin");
            File.WriteAllBytes(path, exe);
            var result = Xp3BresBootstrap.Read(path);
            Require(result.Prefix == "Bound prefix" && result.Unique == "Fixture" &&
                result.BootstrapBytes.SequenceEqual(Encoding.Unicode.GetBytes("Bound prefixTail")) &&
                result.ArchiveText.SequenceEqual(Encoding.Unicode.GetBytes("Fixture")), "TJS call or encoding");
            Require(result.Dll.SequenceEqual(dll) && result.DllSha256 == Convert.ToHexString(SHA256.HashData(dll)) &&
                result.Parameters.AsSpan().SequenceEqual("parameters"u8) && result.Seed.AsSpan().SequenceEqual("abcdefgh"u8),
                "wrong static PE payload");
            Require(result.CtorRva == 0 && result.BootstrapRva == 0 && result.ArchiveRva == 0,
                "unrecognized fixture should not be callable");
            Require(File.ReadAllBytes(path).SequenceEqual(exe), "static input changed");
            var evidence = JsonSerializer.SerializeToElement(result.Evidence);
            Require(evidence.GetProperty("tjsMagicPassed").GetBoolean() &&
                evidence.GetProperty("saltSource").GetString() == "pointer-size" &&
                evidence.GetProperty("configKeys").GetArrayLength() == 4, "incomplete static evidence");
        });

        test("TASK-083 explicit offset, RVA, packed salt anchor, custom zlib offset and missing optional plugin", () =>
        {
            byte[] exe = Build(out var dll, zlibOffset: 12);
            exe.AsSpan(Code, 20).Clear();
            Require(Xp3BresBootstrap.Read(exe, saltOffset: Salt, zlibOffset: 12).Dll.SequenceEqual(dll), "salt offset");
            Require(Xp3BresBootstrap.Read(exe, saltRva: SaltRva, zlibOffset: 12).Dll.SequenceEqual(dll), "salt RVA");
            Reject(() => Xp3BresBootstrap.Read(exe, zlibOffset: 12), "bres-salt");
            "V2Link\0"u8.CopyTo(exe.AsSpan(Salt + 8192));
            Require(Xp3BresBootstrap.Read(exe, zlibOffset: 12).Dll.SequenceEqual(dll), "salt anchor");
        });

        test("TASK-083 static bootstrap stops on malformed PE, invalid salt, unbound prefix or unknown layout", () =>
        {
            byte[] exe = Build(out _);
            Reject(() => Xp3BresBootstrap.Read(exe, saltRva: SaltRva, saltOffset: Salt), "bres-salt");
            Reject(() => Xp3BresBootstrap.Read(exe, saltRva: int.MaxValue), "bres-salt");
            Reject(() => Xp3BresBootstrap.Read(exe, saltOffset: Salt + 1), "bres-salt");
            Reject(() => Xp3BresBootstrap.Read(exe, zlibOffset: int.MaxValue), "bres-bootstrap");
            Reject(() => Xp3BresBootstrap.Read(Build(out _, unbound: true)), "bres-startup");
            Reject(() => Xp3BresBootstrap.Read(Build(out _, missingSeed: true)), "bootstrap-layout");
            Reject(() => Xp3BresBootstrap.Read(Build(out _, missingConfig: true)), "bootstrap-config");
            Dword(exe, Resources + 0x84 + 0x10, int.MaxValue);
            Reject(() => Xp3BresBootstrap.Read(exe), "bres-resources");
            Word(exe, 0x84, 0x8664);
            Reject(() => Xp3BresBootstrap.Read(exe), "bres-exe");
        });
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }

    private static void Reject(Action run, string stage)
    {
        try { run(); }
        catch (InvalidDataException e) when (e.Message.StartsWith(stage, StringComparison.Ordinal)) { return; }
        throw new InvalidDataException("Expected " + stage);
    }

    private static void Word(byte[] bytes, int index, int value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(index), (ushort)value);
    private static void Dword(byte[] bytes, int index, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(index), value);

    // Pure data fixtures. There is no executable entry point, import table or valid derivation routine.
    private static byte[] Pe(bool dll)
    {
        var bytes = new byte[dll ? Resources : Resources + 0x2000];
        "MZ"u8.CopyTo(bytes);
        Dword(bytes, 0x3c, 0x80);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(0x80));
        Word(bytes, 0x84, 0x14c);
        Word(bytes, 0x86, dll ? 2 : 3);
        Word(bytes, 0x94, 0xe0);
        Word(bytes, 0x96, dll ? 0x2102 : 0x102);
        int header = 0x98;
        Word(bytes, header, 0x10b);
        Dword(bytes, header + 28, Base);
        Dword(bytes, header + 32, 0x1000);
        Dword(bytes, header + 36, 0x200);
        Dword(bytes, header + 56, dll ? 0x5000 : 0x7000);
        Dword(bytes, header + 60, 0x200);
        Dword(bytes, header + 92, 16);
        Section(0, ".text", Code, 0x1000, 0x200);
        Section(1, ".rdata", Data, 0x2000, 0x3000);
        if (!dll)
        {
            Dword(bytes, header + 112, 0x5000);
            Dword(bytes, header + 116, 0x2000);
            Section(2, ".rsrc", Resources, 0x5000, 0x2000);
        }
        return bytes;

        void Section(int index, string name, int raw, int rva, int length)
        {
            int at = header + 0xe0 + index * 40;
            Encoding.ASCII.GetBytes(name).CopyTo(bytes, at);
            Dword(bytes, at + 8, length);
            Dword(bytes, at + 12, rva);
            Dword(bytes, at + 16, length);
            Dword(bytes, at + 20, raw);
            Dword(bytes, at + 36, index == 0 ? 0x60000020 : 0x40000040);
        }
    }

    internal static byte[] BuildPlanFixture(string unique = "Fixture", string prefix = "Bound prefix") =>
        Build(out _, planFixture: true, unique: unique, prefix: prefix);

    private static byte[] Build(out byte[] dll, int zlibOffset = 8, bool unbound = false,
        bool missingSeed = false, bool missingConfig = false, bool planFixture = false,
        string unique = "Fixture", string prefix = "Bound prefix")
    {
        var module = Pe(true);
        if (planFixture)
        {
            // Inert layout markers for the static recognizer. The image has no PE entry point or usable routines.
            Convert.FromHexString("56578BF9C70700000000C74704000000008D8740300000").CopyTo(module, Code + 0x40);
            const string marker = "558BEC83EC2CA10000000033C58945FC";
            Convert.FromHexString(marker + "53568B7508578D8338300000").CopyTo(module, Code + 0xC0);
            Convert.FromHexString(marker + "8B55088B45108DBB78300000").CopyTo(module, Code + 0x140);
        }
        using (var table = new BinaryWriter(new MemoryStream(module)))
        {
            table.BaseStream.Position = Data + 80;
            void Write(string label, byte[] value)
            {
                table.Write(Encoding.ASCII.GetBytes(label + "\0"));
                table.Write((ushort)value.Length);
                table.Write(value);
            }
            Write("PARAMS", "parameters"u8.ToArray());
            Write("UNIQUE", Encoding.Unicode.GetBytes(unique));
            Write("WARNING", "Tail"u8.ToArray());
            if (!missingConfig) Write("PUBKEY", "dummy"u8.ToArray());
        }
        if (!missingSeed)
        {
            byte[] marker = [0x66, 0x8b, 0x0d, 0, 0, 0, 0, 0xbe, 0, 0, 0, 0, 0x66, 0x83, 0xf9, 0x78, 0x0f, 0x45];
            Dword(marker, 3, Base + 0x2280 - 20);
            Dword(marker, 8, Base + 0x2280);
            marker.CopyTo(module, Code + 16);
            "abcdefgh"u8.CopyTo(module.AsSpan(Data + 0x280));
        }
        dll = module;
        var compressed = new MemoryStream();
        compressed.Write(new byte[zlibOffset]);
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, true)) zlib.Write(module);
        var boot = compressed.ToArray();
        var startup = Script(unbound, prefix);
        var exe = Pe(false);
        new Random(441).NextBytes(exe.AsSpan(Salt, 8192));
        byte[] assignment = [0xc7, 5, 0, 0, 0, 0, 0, 0, 0, 0, 0xc7, 5, 0, 0, 0, 0, 0, 0x20, 0, 0];
        Dword(assignment, 6, Base + SaltRva);
        assignment.CopyTo(exe, Code);
        Xp3BresBootstrap.Transform(startup, "root", exe.AsSpan(Salt, 8192), default);
        Xp3BresBootstrap.Transform(boot, "blob", exe.AsSpan(Salt, 8192), default);

        Dword(exe, Resources + 12, 0x10001);
        Child(0x10, Name(0x110, "TEXT"), 0x20);
        Child(0x18, 10, 0x38);
        Word(exe, Resources + 0x20 + 14, 1);
        Child(0x30, 127, 0x60);
        Word(exe, Resources + 0x38 + 12, 2);
        Child(0x48, Name(0x120, "STARTUP.TJS"), 0x84);
        Child(0x50, Name(0x140, "BOOTSTRAP"), 0xa8);
        Leaf(0x60, 0xd0, 0x200, Encoding.Unicode.GetBytes("bres://./root/"));
        Leaf(0x84, 0xe0, 0x400, startup);
        Leaf(0xa8, 0xf0, 0x800, boot);
        return exe;

        int Name(int at, string value)
        {
            Word(exe, Resources + at, value.Length);
            Encoding.Unicode.GetBytes(value).CopyTo(exe, Resources + at + 2);
            return int.MinValue | at;
        }

        void Child(int at, int id, int child)
        {
            Dword(exe, Resources + at, id);
            Dword(exe, Resources + at + 4, child | int.MinValue);
        }

        void Leaf(int at, int descriptor, int offset, byte[] payload)
        {
            Word(exe, Resources + at + 14, 1);
            Dword(exe, Resources + at + 16, 0x409);
            Dword(exe, Resources + at + 20, descriptor);
            Dword(exe, Resources + descriptor, 0x5000 + offset);
            Dword(exe, Resources + descriptor + 4, payload.Length);
            payload.CopyTo(exe, Resources + offset);
        }
    }

    private static byte[] Script(bool unbound, string prefix)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write("TJS2100\0"u8);
        writer.Write(0);
        writer.Write("DATA"u8);
        writer.Write(0);
        writer.Write(new byte[20]);
        writer.Write(4);
        foreach (string value in new[] { "All Rights Reserved. unrelated", "_bootStrap", prefix, "bres://./blob/bootstrap" })
        {
            writer.Write(value.Length);
            writer.Write(Encoding.Unicode.GetBytes(value));
            if ((value.Length & 1) != 0) writer.Write((short)0);
        }
        writer.Write(0);
        int objects = (int)output.Length;
        writer.Write("OBJS"u8);
        writer.Write(0);
        writer.Write(0);
        writer.Write(1);
        writer.Write("TJS2"u8);
        writer.Write(0);
        writer.Write(new byte[52]);
        writer.Write(9);
        foreach (short word in new short[] { 1, 2, 1, 100, 0, -2, 0, 1, (short)(unbound ? 3 : 2), 0 }) writer.Write(word);
        writer.Write(2);
        writer.Write(0x10003);
        writer.Write(0x20003);
        var data = output.ToArray();
        Dword(data, 8, data.Length);
        Dword(data, 16, objects - 12);
        Dword(data, objects + 4, data.Length - objects);
        Dword(data, objects + 20, data.Length - objects - 24);
        return data;
    }
}
