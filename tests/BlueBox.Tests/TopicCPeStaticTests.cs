using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static class TopicCPeStaticTests
{
    private const uint TextRva = 0x1000, ITextRva = 0x7000, DataRva = 0x3000, IatRva = 0x4180;
    private const int PeOffset = 0x80, Optional = PeOffset + 24;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, nint securityAttributes);

    private static void W16(byte[] bytes, int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at), value);
    private static void W32(byte[] bytes, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), value);
    private static void W64(byte[] bytes, int at, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(at), value);

    private static int Raw(uint rva) => rva switch
    {
        >= 0x1000 and < 0x1200 => 0x400 + (int)(rva - 0x1000),
        >= 0x7000 and < 0x7200 => 0x600 + (int)(rva - 0x7000),
        >= 0x3000 and < 0x3400 => 0x800 + (int)(rva - 0x3000),
        >= 0x4000 and < 0x4400 => 0xc00 + (int)(rva - 0x4000),
        >= 0x6000 and < 0x6200 => 0x1000 + (int)(rva - 0x6000),
        _ => throw new InvalidOperationException("Fixture RVA.")
    };

    private static byte[] MakePe(bool x64)
    {
        var bytes = new byte[0x1200];
        "MZ"u8.CopyTo(bytes);
        W32(bytes, 0x3c, PeOffset);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(PeOffset));
        W16(bytes, PeOffset + 4, x64 ? (ushort)0x8664 : (ushort)0x14c);
        W16(bytes, PeOffset + 6, 6);
        ushort optionalSize = x64 ? (ushort)0xf0 : (ushort)0xe0;
        W16(bytes, PeOffset + 20, optionalSize);
        W16(bytes, PeOffset + 22, x64 ? (ushort)0x2022 : (ushort)0x0102);
        W16(bytes, Optional, x64 ? (ushort)0x20b : (ushort)0x10b);
        W32(bytes, Optional + 4, 0x400);
        W32(bytes, Optional + 8, 0xa00);
        W32(bytes, Optional + 16, TextRva);
        W32(bytes, Optional + 20, TextRva);
        ulong imageBase = x64 ? 0x140000000UL : 0x400000UL;
        if (x64) W64(bytes, Optional + 24, imageBase);
        else
        {
            W32(bytes, Optional + 24, DataRva);
            W32(bytes, Optional + 28, (uint)imageBase);
        }
        W32(bytes, Optional + 32, 0x1000);
        W32(bytes, Optional + 36, 0x200);
        W16(bytes, Optional + 40, 6);
        W16(bytes, Optional + 48, 6);
        W32(bytes, Optional + 56, 0x8000);
        W32(bytes, Optional + 60, 0x400);
        W16(bytes, Optional + 68, 3);
        int dir = Optional + (x64 ? 112 : 96);
        W32(bytes, dir - 4, 16);
        W32(bytes, dir, 0x3100); W32(bytes, dir + 4, 0x90);
        W32(bytes, dir + 8, 0x4000); W32(bytes, dir + 12, 80);

        int section = Optional + optionalSize;
        void Section(string name, uint va, uint virtualSize, uint raw, uint rawSize, uint flags)
        {
            Encoding.ASCII.GetBytes(name).CopyTo(bytes, section);
            W32(bytes, section + 8, virtualSize); W32(bytes, section + 12, va);
            W32(bytes, section + 16, rawSize); W32(bytes, section + 20, raw); W32(bytes, section + 36, flags);
            section += 40;
        }
        Section(".text", TextRva, 0x80, 0x400, 0x200, 0x60000020);
        Section(".itext", ITextRva, 9, 0x600, 0x200, 0x60000020);
        Section(".rdata", DataRva, 0x400, 0x800, 0x400, 0x40000040);
        Section(".idata", 0x4000, 0x400, 0xc00, 0x400, 0xc0000040);
        Section(".bss", 0x5000, 0x40, 0, 0, 0xc0000080);
        Section(".data", 0x6000, 0x240, 0x1000, 0x200, 0xc0000040);
        bytes.AsSpan(Raw(TextRva), 0x80).Fill(0x90);
        bytes[Raw(TextRva) + 0x80] = 0xcc; // raw alignment padding, unmapped
        bytes.AsSpan(Raw(ITextRva), 9).Fill(0x90);
        bytes[Raw(ITextRva) + 8] = 0x0f; // truncated instruction, no following raw padding may be decoded
        bytes[Raw(0x6000) + 0x1fe] = 0xaa;
        bytes[Raw(0x6000) + 0x1ff] = 0xbb;

        void Ascii(uint rva, string value) => Encoding.ASCII.GetBytes(value + "\0").CopyTo(bytes, Raw(rva));
        Ascii(DataRva, "Fixture message");
        Encoding.Unicode.GetBytes("Wide message\0").CopyTo(bytes, Raw(0x3040));
        W32(bytes, Raw(0x3080), 0x11223344);

        // Full export directory: a named function, forwarder, and ordinal-only function.
        int exports = Raw(0x3100);
        W32(bytes, exports + 12, 0x3190);
        W32(bytes, exports + 16, 1); W32(bytes, exports + 20, 3); W32(bytes, exports + 24, 2);
        W32(bytes, exports + 28, 0x3140); W32(bytes, exports + 32, 0x3150); W32(bytes, exports + 36, 0x3160);
        W32(bytes, Raw(0x3140), TextRva); W32(bytes, Raw(0x3144), 0x3170); W32(bytes, Raw(0x3148), ITextRva);
        W32(bytes, Raw(0x3150), 0x31a0); W32(bytes, Raw(0x3154), 0x31b0);
        W16(bytes, Raw(0x3160), 0); W16(bytes, Raw(0x3162), 1);
        Ascii(0x3170, "other.Export"); Ascii(0x3190, "fixture.dll");
        Ascii(0x31a0, "ExportOne"); Ascii(0x31b0, "Forwarded");

        // Three descriptors, name + ordinal thunks, FT fallback, and a bound FT which
        // deliberately looks like an RVA but must not be followed.
        void Descriptor(int i, uint oft, uint stamp, uint name, uint ft)
        {
            int at = Raw(0x4000) + 20 * i;
            W32(bytes, at, oft); W32(bytes, at + 4, stamp);
            W32(bytes, at + 12, name); W32(bytes, at + 16, ft);
        }
        Descriptor(0, 0x4100, 0, 0x40a0, IatRva);
        Descriptor(1, 0, 0, 0x40c0, 0x41b0);
        Descriptor(2, 0, 1, 0x40e0, 0x41d0);
        Ascii(0x40a0, "KERNEL32.dll"); Ascii(0x40c0, "fallback.dll"); Ascii(0x40e0, "bound.dll");
        ulong ordinalBit = x64 ? 0x8000000000000000UL : 0x80000000UL;
        int thunkSize = x64 ? 8 : 4;
        void Thunks(uint rva, params ulong[] entries)
        {
            for (int i = 0; i < entries.Length; i++)
            {
                int at = Raw(rva) + i * thunkSize;
                if (x64) W64(bytes, at, entries[i]); else W32(bytes, at, (uint)entries[i]);
            }
        }
        Thunks(0x4100, 0x4200, ordinalBit | 7, 0);
        Thunks(IatRva, 0x4220, ordinalBit | 9, 0); // OFT must win
        Thunks(0x41b0, 0x4220, ordinalBit | 2, 0);
        Thunks(0x41d0, 0x4220, 0);
        W16(bytes, Raw(0x4200), 4); Ascii(0x4202, "ReadFile");
        W16(bytes, Raw(0x4220), 2); Ascii(0x4222, "FallbackName");

        int pos = Raw(TextRva);
        void Emit(params byte[] code) { code.CopyTo(bytes, pos); pos += code.Length; }
        void Address(uint target, uint origin = TextRva, int raw = 0x400)
        {
            uint operand = x64 ? unchecked((uint)((long)target - (origin + (pos - raw) + 4L))) : checked((uint)(imageBase + target));
            W32(bytes, pos, operand);
            pos += 4;
        }
        Emit(0xff, 0x15); Address(IatRva); // call [iat]
        if (x64) Emit(0x48, 0x8d, 0x05); else Emit(0x8d, 0x05);
        Address(DataRva);
        if (x64) Emit(0x48, 0x8b, 0x05); else Emit(0xa1);
        Address(0x3040);
        if (x64) Emit(0x48, 0x8b, 0x45, 0xf0); else Emit(0x8b, 0x45, 0xf0);
        Emit(0x8b, 0x04, 0x85); W32(bytes, pos, (uint)(x64 ? 0x3000 : imageBase + DataRva)); pos += 4;
        Emit(0xe8); W32(bytes, pos, unchecked((uint)((long)ITextRva - (TextRva + (pos - Raw(TextRva)) + 4L)))); pos += 4;
        if (x64) Emit(0x64, 0x48, 0x8b, 0x04, 0x25); else Emit(0x64, 0xa1);
        W32(bytes, pos, (uint)(x64 ? 0x3000 : imageBase + DataRva));
        pos += 4;
        // Second executable section: a negative RIP-relative displacement in x64.
        pos = Raw(ITextRva);
        if (x64) Emit(0x48, 0x8d, 0x05); else Emit(0x8d, 0x05);
        Address(DataRva, ITextRva, Raw(ITextRva));
        return bytes;
    }

    private static JsonElement Data(AgentResult result) => JsonSerializer.SerializeToElement(result.Data, DataJson.LineOptions);

    private static void PrivateError(Action action, string privatePath)
    {
        try { action(); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or UnauthorizedAccessException)
        {
            Require(!error.Message.Contains(privatePath, StringComparison.OrdinalIgnoreCase) &&
                !error.Message.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase) &&
                !System.Text.RegularExpressions.Regex.IsMatch(error.Message, @"[A-Za-z]:[\\/]"),
                "PE errors exposed a host path.");
            return;
        }
        throw new InvalidOperationException("Invalid PE request succeeded.");
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "pe-fixture")).FullName;
        string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        string x86 = Path.Combine(source, "fixture32.exe"), x64 = Path.Combine(source, "fixture64.dll");
        File.WriteAllBytes(x86, MakePe(false)); File.WriteAllBytes(x64, MakePe(true));
        var agent = new AgentCommands(Path.Combine(work, "portable"));
        string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();

        test("PE / offline MIT license is copied byte-for-byte with the Iced runtime", () =>
        {
            string installed = Path.GetDirectoryName(Locate())!;
            string packagedLicense = Path.Combine(installed, "licenses", "iced-LICENSE.txt");
            var repository = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(repository.FullName, "BlueBox.slnx")))
                repository = repository.Parent ?? throw new InvalidOperationException("Repository locator.");
            string sourceLicense = Path.Combine(repository.FullName, "src", "BlueBox.Core", "Licenses", "iced-LICENSE.txt");
            Require(File.Exists(Path.Combine(installed, "Iced.dll")) &&
                File.ReadAllBytes(sourceLicense).SequenceEqual(File.ReadAllBytes(packagedLicense)) &&
                File.ReadAllText(packagedLicense).Contains("Permission is hereby granted", StringComparison.Ordinal),
                "Offline Iced runtime or MIT license was not packaged.");
        });

        test("PE / strict RVA formats across the full uint range", () =>
        {
            foreach ((string value, uint expected) in new[] { ("0x0",0u),("0XFFFFFFFF",uint.MaxValue),
                ("4294967295",uint.MaxValue),("0000000000",0u),("0x343F8",0x343f8u) })
                Require(PeStaticAnalyzer.TryParseRva(value, out uint actual) && actual == expected, "Valid RVA.");
            foreach (string? value in new[] { null, "", "0x", "0x100000000", "4294967296", "343F8", "mod+0x1000",
                "+1", "-1", "0x_1", " 16", "16 ", "0x1\n", "00000000000", "０" })
                Require(!PeStaticAnalyzer.TryParseRva(value, out _), "Invalid RVA accepted.");
        });

        test("PE / both architectures, section mapping, name and ordinal imports and forwarded exports", () =>
        {
            foreach (var (path, arch, dll) in new[] { (x86,"x86",false), (x64,"x64",true) })
            {
                using (var stream = File.OpenRead(path))
                using (var reader = new System.Reflection.PortableExecutable.PEReader(stream))
                    Require(reader.PEHeaders.PEHeader != null && reader.PEHeaders.SectionHeaders.Length == 6,
                        "Fixture must have a real PE section table.");
                var response = agent.Pe(path, "info");
                var data = Data(response);
                Require(data.GetProperty("arch").GetString() == arch && data.GetProperty("isDll").GetBoolean() == dll &&
                    data.GetProperty("relativePath").ValueKind == JsonValueKind.Null &&
                    data.GetProperty("fileName").GetString() == Path.GetFileName(path) &&
                    data.GetProperty("sha256").GetString() == Hash(path) &&
                    data.GetProperty("sha256Prefix").GetString() == Hash(path)[..12] &&
                    data.GetProperty("entryPointRva").GetString() == "0x1000", "PE metadata.");
                var sections = data.GetProperty("sections").EnumerateArray().ToArray();
                var text = sections.Single(s => s.GetProperty("name").GetString() == ".text");
                Require(sections.Length == 6 && sections.Count(s => s.GetProperty("flags").GetString() == "RX") == 2 &&
                    text.GetProperty("mappedSize").GetUInt32() == 0x80 && text.GetProperty("readableRawSize").GetUInt32() == 0x80 &&
                    sections.Single(s => s.GetProperty("name").GetString() == ".bss").GetProperty("hasBssTail").GetBoolean(), "Section mapping.");
                var imports = data.GetProperty("imports").EnumerateArray().ToArray();
                var symbols = imports[0].GetProperty("symbols").EnumerateArray().ToArray();
                Require(imports.Length == 3 && imports[0].GetProperty("dll").GetString() == "KERNEL32.dll" &&
                    symbols[0].GetProperty("name").GetString() == "ReadFile" && symbols[0].GetProperty("iatRva").GetUInt32() == IatRva &&
                    symbols[1].GetProperty("name").ValueKind == JsonValueKind.Null &&
                    symbols[1].GetProperty("ordinal").GetInt32() == 7 && symbols[1].GetProperty("symbol").GetString() == "#7" &&
                    imports[1].GetProperty("symbols")[0].GetProperty("name").GetString() == "FallbackName" &&
                    imports[1].GetProperty("symbols")[1].GetProperty("ordinal").GetInt32() == 2 &&
                    imports[2].GetProperty("bound").GetBoolean() && imports[2].GetProperty("symbols").GetArrayLength() == 0 &&
                    response.Warnings!.Any(w => w.Contains("绑定导入")), "Import thunk handling.");
                var exports = data.GetProperty("exports").EnumerateArray().ToArray();
                Require(exports.Length == 3 && exports[0].GetProperty("name").GetString() == "ExportOne" &&
                    exports[1].GetProperty("forwarded").GetBoolean() && exports[2].GetProperty("name").ValueKind == JsonValueKind.Null &&
                    exports[2].GetProperty("ordinal").GetUInt32() == 3 && !data.GetProperty("exportsTruncated").GetBoolean(),
                    "Export table and forwarder.");
            }
        });

        test("PE / disassembly honors IAT, ASCII, UTF16, direct branches and rejects indexed/stack/FS annotations", () =>
        {
            foreach (string path in new[] { x86, x64 })
            {
                string original = Hash(path);
                var data = Data(agent.Pe(path, "disasm", rva: "0x1000", count: 7));
                var instructions = data.GetProperty("instructions").EnumerateArray().ToArray();
                string? Annotation(int i) => instructions[i].GetProperty("annotation").GetString();
                Require(instructions.Length == 7 && instructions[0].GetProperty("mnemonic").GetString() == "call" &&
                    Annotation(0) == "import: KERNEL32.dll!ReadFile" &&
                    Annotation(1) == "addr-str: \"Fixture message\"" && Annotation(2) == "str: \"Wide message\"" &&
                    Annotation(3) == null && Annotation(4) == null && Annotation(6) == null &&
                    instructions[5].GetProperty("branchTargetRva").GetString() == "0x7000" &&
                    !data.GetProperty("endOfSection").GetBoolean() && data.GetProperty("nextRva").ValueKind == JsonValueKind.String &&
                    !data.TryGetProperty("sha256", out _), "Disassembly annotations or paging.");
                var second = Data(agent.Pe(path, "disasm", rva: "0x7000", count: 30));
                var rows = second.GetProperty("instructions").EnumerateArray().ToArray();
                Require(rows[0].GetProperty("annotation").GetString() == "addr-str: \"Fixture message\"" &&
                    rows[^1].GetProperty("invalid").GetBoolean() &&
                    second.GetProperty("endOfSection").GetBoolean() && second.GetProperty("nextRva").ValueKind == JsonValueKind.Null &&
                    Hash(path) == original, "Second section or invalid trailing instruction / source mutation.");
                PrivateError(() => agent.Pe(path, "disasm", rva: "0x1080"), work);
                PrivateError(() => agent.Pe(path, "disasm", rva: "0x3000"), work);
            }
        });

        test("PE / mapped slice distinguishes bounded raw, alignment padding and zero fill", () =>
        {
            var tail = Data(agent.Pe(x64, "slice", rva: "0x61FE", length: 70, structHint: true));
            Require(tail.GetProperty("rawBytesRead").GetInt32() == 2 &&
                tail.GetProperty("zeroFilledBytes").GetInt32() == 64 &&
                tail.GetProperty("returnedLength").GetInt32() == 66 &&
                tail.GetProperty("truncated").GetBoolean() && tail.GetProperty("endOfSection").GetBoolean() &&
                tail.GetProperty("hex").GetString() == "AABB" + new string('0', 128) &&
                tail.GetProperty("structHint").GetProperty("u32Le").GetArrayLength() == 16, "Virtual tail.");
            var bss = Data(agent.Pe(x86, "slice", rva: "0x5000", length: 4));
            Require(bss.GetProperty("rawBytesRead").GetInt32() == 0 && bss.GetProperty("zeroFilledBytes").GetInt32() == 4 &&
                bss.GetProperty("hex").GetString() == "00000000", "BSS was read from disk.");
            var padding = Data(agent.Pe(x86, "slice", rva: "0x107F", length: 2));
            Require(padding.GetProperty("returnedLength").GetInt32() == 1 && padding.GetProperty("hex").GetString() == "90" &&
                padding.GetProperty("endOfSection").GetBoolean() && padding.GetProperty("truncated").GetBoolean(), "Alignment exposed.");
            PrivateError(() => agent.Pe(x86, "slice", rva: "0x1080"), work);
        });

        test("PE / unsigned high RVA, invalid raw extent and strict malformed headers", () =>
        {
            byte[] high = MakePe(true);
            int section = Optional + 0xf0 + 5 * 40;
            W32(high, section + 12, 0xfffff000);
            W32(high, Optional + 56, 0xfffff240);
            string highPath = Path.Combine(source, "high.dll");
            File.WriteAllBytes(highPath, high);
            Require(Data(agent.Pe(highPath, "slice", rva: "0xFFFFF1FE", length: 4)).GetProperty("hex").GetString() == "AABB0000",
                "RVA was treated as signed.");
            string malformed = Path.Combine(source, "broken.dll");
            var mutations = new Action<byte[]>[]
            {
                b => b[0] = 0, b => b[PeOffset] = 0, b => W16(b, PeOffset + 6, 97),
                b => W16(b, PeOffset + 4, 0x14c), b => W16(b, PeOffset + 20, 95),
                b => W32(b, Optional + 56, 0), b => W32(b, Optional + 60, 0),
                b => W32(b, Optional + 0xf0 + 40 + 12, TextRva),
                b => { W32(b, section + 12, 0xfffffffe); W32(b, section + 8, 16); }
            };
            foreach (var mutate in mutations)
            {
                byte[] bad = MakePe(true); mutate(bad); File.WriteAllBytes(malformed, bad);
                PrivateError(() => agent.Pe(malformed, "info"), work);
            }
            byte[] invalidRaw = MakePe(true);
            W32(invalidRaw, section + 20, 0x1160);
            File.WriteAllBytes(malformed, invalidRaw);
            var result = agent.Pe(malformed, "info");
            Require(Data(result).GetProperty("sections")[5].GetProperty("readableRawSize").GetUInt32() == 0 &&
                result.Warnings!.Any(w => w.Contains("原始范围无效")), "Invalid raw range not diagnosed.");
            PrivateError(() => agent.Pe(malformed, "slice", rva: "0x6000"), work);
            File.WriteAllBytes(malformed, new byte[63]);
            PrivateError(() => agent.Pe(malformed, "info"), work);
            using (var big = File.Create(malformed)) big.SetLength((128L << 20) + 1);
            PrivateError(() => agent.Pe(malformed, "info"), work);
            File.Delete(malformed);
        });

        test("PE / bounded import and export table errors do not follow arbitrary addresses", () =>
        {
            byte[] bytes = MakePe(true);
            W64(bytes, Raw(0x4100), 0x100000000UL);
            W32(bytes, Raw(0x3100) + 20, 5000);
            W32(bytes, Raw(0x3100) + 24, 5000);
            W32(bytes, Raw(0x3100) + 32, 0xffffffff);
            string file = Path.Combine(source, "bad-tables.dll");
            File.WriteAllBytes(file, bytes);
            var report = Data(agent.Pe(file, "info"));
            Require(report.GetProperty("importsTruncated").GetBoolean() && report.GetProperty("exportsTruncated").GetBoolean() &&
                report.GetProperty("imports")[0].GetProperty("symbols").GetArrayLength() == 0 &&
                report.GetProperty("exports").GetArrayLength() <= 1024, "Unbounded or invented table entries.");

            bytes = MakePe(true);
            W32(bytes, Raw(0x4000) + 16, 0);
            File.WriteAllBytes(file, bytes);
            var noIat = Data(agent.Pe(file, "info")).GetProperty("imports")[0].GetProperty("symbols");
            Require(noIat[0].GetProperty("name").GetString() == "ReadFile" &&
                noIat[0].GetProperty("iatRva").ValueKind == JsonValueKind.Null, "Missing FirstThunk invented IAT address.");
            W64(bytes, Raw(0x4100), 0x43fd);
            File.WriteAllBytes(file, bytes);
            var crossing = Data(agent.Pe(file, "info"));
            Require(crossing.GetProperty("importsTruncated").GetBoolean() &&
                crossing.GetProperty("imports")[0].GetProperty("symbols").GetArrayLength() == 0,
                "Import-by-name read across raw section boundary.");
        });

        test("PE / relative authorized input, escape rejection, hard links and junctions", () =>
        {
            var relative = Data(agent.Pe("fixture32.exe", "info", sourceRoot: source));
            Require(relative.GetProperty("relativePath").GetString() == "fixture32.exe", "Relative shape.");
            foreach (var (path, scope) in new (string,string?)[]
            {
                ("fixture32.exe",null), ("fixture32.exe"," "), ("../source/fixture32.exe",source),
                (x86,source), ("C:fixture32.exe",source), ("fixture32.exe. ",source), ("bad\0.exe",source),
                (source,null), (Path.Combine(source,"missing.exe"),null),
                (@"\\invalid-host\share\file.exe",null), ("file.exe",@"\\invalid-host\share")
            })
                PrivateError(() => agent.Pe(path, "info", sourceRoot: scope), work);
            string link = Path.Combine(source, "hard.exe");
            if (OperatingSystem.IsWindows())
            {
                Require(CreateHardLinkW(link, x86, 0), "Hard link fixture.");
                try { PrivateError(() => agent.Pe(link, "info"), work); }
                finally { File.Delete(link); }
                string junction = Path.Combine(work, "junction");
                Task045EngineUpdateHardeningTests.CreateJunction(junction, source);
                try { PrivateError(() => agent.Pe("fixture32.exe", "info", sourceRoot: junction), work); }
                finally { Directory.Delete(junction); }
            }
            using var locked = new FileStream(x86, FileMode.Open, FileAccess.Read, FileShare.None);
            PrivateError(() => agent.Pe(x86, "info"), work);
        });

        test("PE / annotation and preview redact embedded host paths and usernames", () =>
        {
            string privateName = Environment.UserName;
            byte[] bytes = MakePe(true);
            bytes.AsSpan(Raw(DataRva), 48).Clear();
            string embedded = @"C:\Users\" + privateName;
            byte[] text = Encoding.ASCII.GetBytes(embedded + "\0");
            if (text.Length > 48) text = Encoding.ASCII.GetBytes("C:\\Users\\private\0");
            text.CopyTo(bytes, Raw(DataRva));
            string file = Path.Combine(source, privateName + "-fixture.dll");
            File.WriteAllBytes(file, bytes);
            var info = Data(agent.Pe(Path.GetFileName(file), "info", sourceRoot: source));
            Require(info.GetProperty("fileName").GetString() == "[redacted]" &&
                info.GetProperty("relativePath").GetString() == "[redacted]", "Private filename.");
            var disasm = Data(agent.Pe(file, "disasm", rva: "0x1000", count: 2));
            Require(disasm.GetProperty("instructions")[1].GetProperty("annotation").GetString() == "addr-str: \"[redacted]\"",
                "Embedded path leaked into annotation.");
            var slice = Data(agent.Pe(file, "slice", rva: "0x3000", length: 48));
            Require(slice.GetProperty("asciiPreview").GetString() == "[redacted]", "Embedded path leaked into preview.");
        });

        test("PE / CLI modes, private receipts, invalid parameters and stdout only", () =>
        {
            var cli = Locate();
            var info = InvokeFrom(cli, "pe", x64, "--mode", "info", "--quiet");
            Expect(info, 0, "pe");
            Require(info.Data.GetProperty("arch").GetString() == "x64" && info.Data.GetProperty("sha256").GetString() == Hash(x64),
                "CLI info.");
            string receipts = Path.Combine(work, "receipts");
            var disasm = InvokeFrom(cli, "--receipts", receipts, "pe", "fixture64.dll", "--source-root", source,
                "--mode", "disasm", "--rva", "0x1000", "--count", "1", "--quiet");
            Expect(disasm, 0, "pe");
            string summary = Directory.GetFiles(receipts, "*.summary.json").Single();
            using var doc = JsonDocument.Parse(File.ReadAllText(summary));
            Require(doc.RootElement.GetProperty("source").GetString() == "fixture64.dll" &&
                doc.RootElement.GetProperty("range").GetProperty("rva").GetString() == "0x1000" &&
                doc.RootElement.GetProperty("range").GetProperty("count").GetInt32() == 1, "PE receipt range or source privacy.");
            var defaultSlice = InvokeFrom(cli, "--receipts", receipts, "pe", x86, "--mode", "slice", "--rva", "0x5000", "--quiet");
            Expect(defaultSlice, 0, "pe");
            using var defaultReceipt = JsonDocument.Parse(File.ReadAllText(Directory.GetFiles(receipts, "*.summary.json").Single(f => f != summary)));
            Require(defaultReceipt.RootElement.GetProperty("range").GetProperty("length").GetInt32() == 256 &&
                defaultReceipt.RootElement.GetProperty("source").GetString() == "fixture32.exe", "Default receipt range.");
            string outFile = Path.Combine(work, "forbidden.json");
            foreach (string[] args in new[]
            {
                new[] {"pe",x86,"--mode","info","--rva","1"},
                ["pe",x86,"--mode","disasm","--rva","343F8"],
                ["pe",x86,"--mode","disasm","--rva","0x1000","--count","257"],
                ["pe",x86,"--mode","slice","--rva","0x1000","--count","1"],
                ["pe",x86,"--mode","slice","--rva","0x1000","--length","16385"],
                ["pe",x86,"--mode","info","--output-json",outFile],
                ["pe","fixture32.exe","--source-root"," ","--mode","info"],
                ["pe","../source/fixture32.exe","--source-root",source,"--mode","info"],
                ["pe",Path.Combine(source,"missing-"+Environment.UserName+".exe"),"--mode","info"]
            })
            {
                var failure = InvokeFrom(cli, [..args, "--quiet"]);
                Expect(failure, 1, "pe");
                string message = failure.Json.GetProperty("error").GetProperty("message").GetString()!;
                Require(!message.Contains(work, StringComparison.OrdinalIgnoreCase) &&
                    !message.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase), "CLI error privacy.");
                Require(!File.Exists(outFile), "PE wrote an output report.");
            }
        });

        test("PE / real MCP registry, safe schemas and bounded calls", () =>
        {
            using var client = new Task031McpClient(Path.Combine(work, "mcp"));
            client.Initialize();
            var tools = client.Request("tools/list").GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
            var tool = tools.Single(t => t.GetProperty("name").GetString() == "bluebox_pe");
            Require(tools.Length == 39 && tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean() &&
                !tool.GetProperty("annotations").GetProperty("destructiveHint").GetBoolean(), "MCP metadata.");
            var data = client.Call("bluebox_pe", new { path = "fixture32.exe", sourceRoot = source, mode = "info" }).GetProperty("data");
            Require(data.GetProperty("arch").GetString() == "x86" && data.GetProperty("relativePath").GetString() == "fixture32.exe",
                "MCP info.");
            var slice = client.Call("bluebox_pe", new { path = x64, mode = "slice", rva = "0x5000", length = 8, structHint = true }).GetProperty("data");
            Require(slice.GetProperty("zeroFilledBytes").GetInt32() == 8, "MCP slice.");
            var disasm = client.Call("bluebox_pe", new { path = x64, mode = "disasm", rva = "0x1000", count = 1 }).GetProperty("data");
            Require(disasm.GetProperty("instructions")[0].GetProperty("annotation").GetString() == "import: KERNEL32.dll!ReadFile",
                "MCP disasm.");
            foreach (object args in new object[]
            {
                new { path = x64, mode = "info", structHint = false },
                new { path = x64, mode = "info", rva = "0" },
                new { path = x64, mode = "disasm", rva = "0x100000000" },
                new { path = x64, mode = "slice", rva = "0", count = 1 },
                new { path = "fixture32.exe", sourceRoot = "", mode = "info" },
                new { path = "../fixture32.exe", sourceRoot = source, mode = "info" },
                new { path = x64, mode = "disasm", rva = "1", count = 257 },
                new { path = x64, mode = "slice", rva = "1", length = 16385 }
            })
            {
                var error = client.Request("tools/call", new { name = "bluebox_pe", arguments = args }).GetProperty("error");
                Require(error.GetProperty("code").GetInt32() == -32602 &&
                    !error.GetProperty("message").GetString()!.Contains(work, StringComparison.OrdinalIgnoreCase), "MCP parameter rejection.");
            }
            var missing = client.Call("bluebox_pe", new { path = Path.Combine(source, "missing.exe"), mode = "info" }, exitCode: 1);
            Require(!missing.GetProperty("error").GetProperty("message").GetString()!.Contains(work, StringComparison.OrdinalIgnoreCase),
                "MCP path error privacy.");
            client.End();
        });

        test("PE / blind round absolute and relative path isolation", () =>
        {
            string portable = Path.Combine(work, "round-kit");
            string cli = Task032WorkspaceTests.CopyCli(portable);
            File.WriteAllText(Path.Combine(portable, BlindTestMode.MarkerFileName), BlindTestMode.MarkerValue);
            JsonElement Create()
            {
                var result = InvokeFrom(cli, "workspace", "--new-round", "--quiet");
                Expect(result, 0);
                return result.Data.GetProperty("blindWorkspace");
            }
            var roundA = Create();
            var roundB = Create();
            string aWork = roundA.GetProperty("work").GetString()!, bWork = roundB.GetProperty("work").GetString()!;
            File.Copy(x86, Path.Combine(aWork, "fixture.exe"));
            File.Copy(x86, Path.Combine(bWork, "fixture.exe"));
            string id = roundA.GetProperty("roundId").GetString()!;
            Expect(InvokeFrom(cli, "pe", x86, "--mode", "info", "--quiet"), 0);
            Expect(InvokeFrom(cli, "--round", id, "pe", "fixture.exe", "--source-root", aWork, "--mode", "info", "--quiet"), 0);
            foreach (string[] parameters in new[]
            {
                new[] {"pe",Path.Combine(bWork,"fixture.exe"),"--mode","info"},
                ["pe","fixture.exe","--source-root",bWork,"--mode","info"],
                ["pe","../fixture.exe","--source-root",aWork,"--mode","info"]
            })
            {
                var denied = InvokeFrom(cli, ["--round", id, ..parameters, "--quiet"]);
                Expect(denied, 1, "pe");
                Require(!denied.Json.GetProperty("error").GetProperty("message").GetString()!.Contains(work, StringComparison.OrdinalIgnoreCase),
                    "Cross-round path disclosure.");
            }
        });
    }
}
