using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static partial class Task062InspectAndProbeTests
{
    private static void RunInspect(string work, Action<string, Action> test)
    {
        string folder = Directory.CreateDirectory(Path.Combine(work, "inspect")).FullName;
        var commands = new AgentCommands(folder);

        test("TASK-062 inspect reports 64-byte previews and independent entropy windows", () =>
        {
            byte[] file = new byte[131_074];
            file.AsSpan(0, 32_768).Fill((byte)'A');
            for (int i = 32_768; i < 98_306; i++) file[i] = unchecked((byte)i);
            file.AsSpan(98_306).Fill((byte)'Z');

            var data = InspectSample("entropy.bin", file).Data;
            Task029CliTests.Require(data.GetProperty("headHex").GetString() == string.Concat(Enumerable.Repeat("41", 64)) &&
                data.GetProperty("headAscii").GetString() == new string('A', 64) &&
                data.TryGetProperty("tailHex", out var tailHex) && tailHex.GetString() == string.Concat(Enumerable.Repeat("5A", 64)) &&
                data.GetProperty("tailAscii").GetString() == new string('Z', 64), "Expected both 64-byte previews.");
            Task029CliTests.Require(data.GetProperty("entropy").GetProperty("sampleBytes").GetInt32() == 98_304,
                "The existing aggregate entropy sample changed.");
            var segments = data.GetProperty("segmentEntropy");
            CheckEntropy(segments.GetProperty("head"), 0, 32_768, 0);
            CheckEntropy(segments.GetProperty("middle"), 49_153, 32_768, 8);
            CheckEntropy(segments.GetProperty("tail"), 98_306, 32_768, 0);
            Task029CliTests.Require(data.GetProperty("pe").ValueKind == JsonValueKind.Null, "Ordinary data was mistaken for PE.");
        });
        test("TASK-062 inspect handles empty and short files", () =>
        {
            var cases = new[]
            {
                (Name: "empty.bin", Bytes: Array.Empty<byte>(), Hex: "", Ascii: "", Bits: 0d),
                (Name: "short.bin", Bytes: new byte[] { 0x41, 0x00, 0xff, 0x7e }, Hex: "4100FF7E", Ascii: "A..~", Bits: 2d),
            };
            foreach (var sample in cases)
            {
                var data = InspectSample(sample.Name, sample.Bytes).Data;
                Task029CliTests.Require(data.GetProperty("headHex").GetString() == sample.Hex &&
                    data.TryGetProperty("tailHex", out var tailHex) && tailHex.GetString() == sample.Hex &&
                    data.GetProperty("headAscii").GetString() == sample.Ascii && data.GetProperty("tailAscii").GetString() == sample.Ascii,
                    $"Short-file previews were incorrect for {sample.Name}.");
                var segments = data.GetProperty("segmentEntropy");
                foreach (string name in new[] { "head", "middle", "tail" })
                    CheckEntropy(segments.GetProperty(name), 0, sample.Bytes.Length, sample.Bits);
            }
        });
        test("TASK-062 inspect preserves whole-file aggregate entropy when segment windows overlap", () =>
        {
            byte[] file = new byte[65_537];
            file[32_768] = 0x80;
            var data = InspectSample("overlap.bin", file).Data;
            var aggregate = data.GetProperty("entropy");
            Task029CliTests.Require(aggregate.GetProperty("sampleBytes").GetInt32() == 65_537 &&
                aggregate.GetProperty("bitsPerByte").GetDouble() == 0.0003, "Aggregate entropy must count each source byte once.");
            CheckEntropy(data.GetProperty("segmentEntropy").GetProperty("middle"), 16_384, 32_768, 0.0005);
        });
        test("TASK-062 inspect identifies static PE sections, imports, version, and overlay", () =>
        {
            var (data, result) = InspectSample("native-fixture.dll", MakeInspectPeImage());
            Task029CliTests.Require(data.TryGetProperty("pe", out var pe) && pe.ValueKind == JsonValueKind.Object,
                "PE profiling is missing for the synthetic DLL.");
            Task029CliTests.Require(result.ExitCode == 0 && pe.GetProperty("machine").GetString() == "x64" &&
                pe.GetProperty("isDll").GetBoolean() && pe.GetProperty("sectionCount").GetInt32() == 3,
                "The DLL machine or section count was incorrect.");
            var sections = pe.GetProperty("sections");
            Task029CliTests.Require(sections.GetArrayLength() == 3 && sections[0].GetProperty("name").GetString() == ".text" &&
                sections[0].GetProperty("rawOffset").GetInt64() == 0x200 && sections[0].GetProperty("rawSize").GetInt64() == 0x200 &&
                sections[0].GetProperty("virtualSize").GetInt64() == 0x108 && sections[0].GetProperty("entropy").GetDouble() == 1 &&
                sections[1].GetProperty("name").GetString() == ".idata" && sections[2].GetProperty("name").GetString() == ".rsrc",
                "The static section report lost raw ranges, names or sample entropy.");
            var overlay = pe.GetProperty("overlay");
            Task029CliTests.Require(overlay.GetProperty("offset").GetInt64() == 0xa00 && overlay.GetProperty("bytes").GetInt64() == 84 &&
                overlay.GetProperty("headHex").GetString() == "424C5545424F582D4F5645524C415921" + string.Concat(Enumerable.Repeat("5A", 48)) &&
                overlay.GetProperty("headAscii").GetString() == "BLUEBOX-OVERLAY!" + new string('Z', 48),
                "The overlay report used the wrong range or preview.");
            Task029CliTests.Require(pe.GetProperty("imports").EnumerateArray().Select(name => name.GetString())
                .SequenceEqual(new[] { "KERNEL32.dll", "USER32.dll" }), "Native imports were not resolved or deduplicated.");
            var version = pe.GetProperty("versionInfo");
            Task029CliTests.Require(version.GetProperty("productName").GetString() == "Sample Product" &&
                version.GetProperty("fileDescription").GetString() == "Static inspection fixture" &&
                version.GetProperty("originalFilename").GetString() == "sample.dll" &&
                version.GetProperty("companyName").GetString() == "Example Studio" &&
                version.GetProperty("fileVersion").GetString() == "1.2.3.4", "Native version strings were missing or unsanitized.");
        });
        test("TASK-062 inspect survives an invalid MZ prefix and malformed optional PE data", () =>
        {
            var (fake, fakeResult) = InspectSample("false-mz.exe", [0x4d, 0x5a, 1, 2]);
            Task029CliTests.Require(fake.TryGetProperty("pe", out var absent) && absent.ValueKind == JsonValueKind.Null &&
                fakeResult.ExitCode is 0 or 2, "A truncated DOS header must leave pe null without failing inspection.");

            byte[] damaged = MakeInspectPeImage()[..0xa00];
            BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(0x400 + 12), uint.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(0x600 + 0x4c), uint.MaxValue);
            var (partial, result) = InspectSample("damaged-tables.dll", damaged);
            var pe = partial.GetProperty("pe");
            Task029CliTests.Require(result.ExitCode == 2 && result.Warnings is { Count: > 0 } &&
                pe.GetProperty("overlay").ValueKind == JsonValueKind.Null && pe.GetProperty("versionInfo").ValueKind == JsonValueKind.Null &&
                pe.GetProperty("imports").EnumerateArray().Any(name => name.GetString() == "USER32.dll"),
                "Invalid optional tables should preserve valid PE evidence and report a warning.");
        });

        (JsonElement Data, AgentResult Result) InspectSample(string name, byte[] file)
        {
            string path = Path.Combine(folder, name);
            File.WriteAllBytes(path, file);
            var result = commands.Inspect(path);
            return (JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions), result);
        }
    }

    private static void CheckEntropy(JsonElement segment, long offset, int bytes, double bits) =>
        Task029CliTests.Require(segment.GetProperty("offset").GetInt64() == offset &&
            segment.GetProperty("sampleBytes").GetInt32() == bytes && segment.GetProperty("bitsPerByte").GetDouble() == bits,
            $"Incorrect entropy window at {offset}: {segment}");

    internal static byte[] MakeInspectPeImage()
    {
        // This PE32+ DLL has three raw sections and no entry point.
        const int optional = 0x98, sections = 0x188, text = 0x200, imports = 0x400, resources = 0x600, overlay = 0xa00;
        byte[] file = new byte[overlay + 84];
        "MZ"u8.CopyTo(file);
        Dword(0x3c, 0x80);
        "PE\0\0"u8.CopyTo(file.AsSpan(0x80));
        Word(0x84, 0x8664);
        Word(0x86, 3);
        Word(0x94, 0xf0);
        Word(0x96, 0x2022);
        Word(optional, 0x20b);
        Dword(optional + 4, 0x200);
        Dword(optional + 8, 0x600);
        Dword(optional + 20, 0x1000);
        BinaryPrimitives.WriteUInt64LittleEndian(file.AsSpan(optional + 24), 0x180000000);
        Dword(optional + 32, 0x1000);
        Dword(optional + 36, 0x200);
        Dword(optional + 56, 0x4000);
        Dword(optional + 60, 0x200);
        Word(optional + 68, 3);
        Dword(optional + 108, 16);
        Dword(optional + 120, 0x2000);
        Dword(optional + 124, 4 * 20);
        Dword(optional + 128, 0x3000);
        Dword(optional + 132, 0x400);
        Section(sections, ".text"u8, 0x1000, text, 0x200, 0x108, 0x60000020);
        Section(sections + 40, ".idata"u8, 0x2000, imports, 0x200, 0x200, 0xc0000040);
        Section(sections + 80, ".rsrc"u8, 0x3000, resources, 0x400, 0x400, 0x40000040);
        file.AsSpan(text, 0x100).Fill(0xaa);
        file.AsSpan(text + 0x100, 0x100).Fill(0xbb);

        Import(0, 0xa0, "KERNEL32.dll\0"u8);
        Import(1, 0xb0, "kernel32.DLL\0"u8);
        Import(2, 0xc0, "USER32.dll\0"u8);

        // RT_VERSION (ID 16), resource ID 1, language 0x0409.
        Word(resources + 14, 1);
        Dword(resources + 16, 16);
        Dword(resources + 20, 0x80000018);
        Word(resources + 0x18 + 14, 1);
        Dword(resources + 0x18 + 16, 1);
        Dword(resources + 0x18 + 20, 0x80000030);
        Word(resources + 0x30 + 14, 1);
        Dword(resources + 0x30 + 16, 0x0409);
        Dword(resources + 0x30 + 20, 0x48);
        Dword(resources + 0x48, 0x3058);
        byte[] fixedInfo = new byte[52];
        BinaryPrimitives.WriteUInt32LittleEndian(fixedInfo, 0xfeef04bd);
        BinaryPrimitives.WriteUInt32LittleEndian(fixedInfo.AsSpan(4), 0x10000);
        BinaryPrimitives.WriteUInt32LittleEndian(fixedInfo.AsSpan(8), 0x10002);
        BinaryPrimitives.WriteUInt32LittleEndian(fixedInfo.AsSpan(12), 0x30004);
        byte[] version = VersionBlock("VS_VERSION_INFO", 52, 0, fixedInfo,
            VersionBlock("StringFileInfo", 0, 1, [], VersionBlock("040904B0", 0, 1, [],
                VersionString("ProductName", "Sample\u0001 Product"), VersionString("FileDescription", "Static inspection fixture"),
                VersionString("OriginalFilename", "sample.dll"), VersionString("CompanyName", "Example Studio"),
                VersionString("FileVersion", "1.2.3.4"))),
            VersionBlock("VarFileInfo", 0, 1, [], VersionBlock("Translation", 4, 0, [0x09, 0x04, 0xb0, 0x04])));
        Dword(resources + 0x4c, (uint)version.Length);
        version.CopyTo(file, resources + 0x58);

        "BLUEBOX-OVERLAY!"u8.CopyTo(file.AsSpan(overlay));
        file.AsSpan(overlay + 16).Fill((byte)'Z');
        return file;

        void Word(int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(offset), value);
        void Dword(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(offset), value);
        void Section(int offset, ReadOnlySpan<byte> name, uint rva, uint rawOffset, uint size, uint virtualSize, uint flags)
        {
            name.CopyTo(file.AsSpan(offset));
            Dword(offset + 8, virtualSize);
            Dword(offset + 12, rva);
            Dword(offset + 16, size);
            Dword(offset + 20, rawOffset);
            Dword(offset + 36, flags);
        }
        void Import(int index, int nameOffset, ReadOnlySpan<byte> name)
        {
            int descriptor = imports + 20 * index;
            Dword(descriptor, (uint)(0x2100 + 16 * index));
            Dword(descriptor + 12, (uint)(0x2000 + nameOffset));
            Dword(descriptor + 16, (uint)(0x2140 + 16 * index));
            name.CopyTo(file.AsSpan(imports + nameOffset));
        }
    }

    private static byte[] VersionString(string key, string value) =>
        VersionBlock(key, (ushort)(value.Length + 1), 1, Encoding.Unicode.GetBytes(value + '\0'));

    private static byte[] VersionBlock(string key, ushort valueLength, ushort type, ReadOnlySpan<byte> value, params byte[][] children)
    {
        byte[] encodedKey = Encoding.Unicode.GetBytes(key + '\0');
        int valueStart = (6 + encodedKey.Length + 3) & ~3;
        int childrenStart = (valueStart + value.Length + 3) & ~3;
        byte[] block = new byte[childrenStart + children.Sum(child => child.Length)];
        BinaryPrimitives.WriteUInt16LittleEndian(block, checked((ushort)block.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(2), valueLength);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(4), type);
        encodedKey.CopyTo(block, 6);
        value.CopyTo(block.AsSpan(valueStart));
        foreach (byte[] child in children)
        {
            child.CopyTo(block, childrenStart);
            childrenStart += child.Length;
        }
        return block;
    }
}
