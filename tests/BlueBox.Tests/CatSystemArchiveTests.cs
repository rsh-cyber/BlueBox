using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static class CatSystemArchiveTests
{
    // The synthetic ciphertext was built independently with OpenSSL Blowfish ECB,
    // Matsumoto and Nishimura's MT19937, and the directory rules in GARbro ArcINT.cs.
    // CatSystem stores each Blowfish block as two little-endian words.
    private const string GoodCode = "4FCB894AC3D0F2370B77B8AEB4C37B18"; // BB-EXAMPLE
    private const string TailCode = "4FCB894AC3D0F2374C4500"; // BB-EXAMPLE with a clear LE and terminator
    private const string WrongCode = "63677079965E273ACA2623AFB14839A6"; // BB-ZYXWVUTS
    private const string CollidingCode = "4A71A64AC3AB83D7EA63987716BB8B2B"; // BB-MATCH010
    private const string DefaultCode = "82CF96C13223AA4F6127510CD4D17D9D"; // BB-EXAMPLE under windmill
    private const string KeyCode = "8FA1B8A88FA2B5EC"; // BlueBox! XOR CD
    private const string SceneName = "585666565A545A2E624B49";
    private const string WaveName = "656B7075722F59656A6F6C5F30312E4F6A4E";
    private const string ImageName = "666C715957596B562F95978C612E5A5A33";
    private const string SceneNamePlain = "opening.cst";
    private const string WaveNamePlain = "voice/voice_01.wav";
    private const string ImageNamePlain = "pictures/風景.hg3";
    private const int RecordSize = 72;
    private const int SceneRow = 8 + RecordSize;
    private const int WaveRow = SceneRow + RecordSize;
    private const int ImageRow = WaveRow + RecordSize;
    private const int WaveSize = 131118;

    private static readonly byte[] Scene = Convert.FromHexString(
        "4361745363656E653B00000043000000789C336640001E28CD0FC42240CC6850909CAB50969F999C1A6F60C8C0A8D8FB9D8151A1FFE744FFA60F5D5E4DEB9BEE346D6F7462000024A80FCA");
    private static readonly byte[] SceneEncrypted = Convert.FromHexString(
        "45AA21554ADE11491CAB3455FD0E109A3B487F735D080876F1A215BE66776586652D4FB939A39175E800549986B60F0A469589D9E4E76EF0A02D6FE4D1C1D3E3EE7D40BA81F71A10A80FCA");
    private static readonly byte[] Image = Convert.FromHexString(
        "48472D330C000000000300000000000009000000737464696E666F0038000000280000000100000002000000200000000700000003000000140000000C000000010000000000000000000000696D6730303030000000000032000000000000000200000010000000080000000A00000002000000789C639812A0E437611503000ADA028F789C13E40000002C001A");
    private static readonly byte[] ImageEncrypted = Convert.FromHexString(
        "F87D7567E9B25BE0A35291C8D33E0FB8F253CFDB605C3B25420C526604F6288F54E3CE936A065858119753C1D44113CF78B4C026D8D06A4829673128AD1157D87CE0EF77248F9ED4A458EB23B1550AC34715F3C996B66CAB43565DC49510C4DF45B2B75B045E84C32B374F2426A1184C4955622A8CB1B059870ABCFB74B71CA03BA81BD7552061C30000002C001A");

    internal static void Run(string root, Action<string, Action> test)
    {
        test("CatSystem2 加密 KIF 扫描、逐字节提取、CatScene 文案与语音、HG-3 整理", () =>
        {
            var folder = MakeFolder(root, "完整");
            var archive = WriteArchive(folder, Kif());
            var exe = WritePe(folder, "game.exe", GoodCode);
            var candidate = Scan(folder);
            var coverage = candidate.PackageCoverage.Single(item => item.Source == Path.GetFileName(archive));
            Require(candidate.CanExtract && coverage.DirectoryReadable && coverage.DirectoryEntries == 3,
                "扫描未核验加密目录或统计包含了密钥记录");
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "CatSystem2完整输出"));
            var members = project.Assets.Where(asset => asset.Package == Path.GetFileName(archive)).ToArray();
            Require(members.Select(a => a.Name).SequenceEqual([SceneNamePlain, WaveNamePlain, ImageNamePlain]),
                "目录名遗漏、顺序错误或暴露了 __key__.dat");
            foreach (var (asset, expected) in members.Zip(new[] { Scene, Wave(), Image }))
            {
                Require(File.ReadAllBytes(asset.RawPath).SequenceEqual(expected) && asset.StoredSize == expected.Length
                    && asset.DecodedSize == expected.Length && asset.Sha256 == SafeFiles.HashFile(asset.RawPath),
                    "Blowfish 分块、末尾明文、记录尺寸或哈希错误：" + asset.Name);
            }
            Require(project.Document.SourceFingerprints.GetValueOrDefault(exe) == SafeFiles.HashFile(exe)
                && project.Document.ArchiveCompanions?[archive].SequenceEqual([exe]) == true, "缺少验证密钥所用 EXE 的指纹");
            var report = ProjectTextService.Run(project);
            var line = project.Lines.Single();
            Require(report.ParsedScripts == 1 && report.VoiceBindings == 1 && line.Speaker == "桜"
                && line.Original == "錠前を開けます。" && line.VoicePaths.SequenceEqual([members[1].RawPath]), "CatScene 文案或直接语音关联有误");
            var organized = ProjectOrganizer.Run(project);
            Require(organized.Hg3Frames == 1 && organized.ConfirmedVoice == 1 && members[2].CanPreview,
                "解密媒体未进入 HG-3 与语音整理");
        });
        test("CatSystem2 从封包同目录与游戏根读取 PE，独立载荷证据排除错误 V_CODE2", () =>
        {
            var folder = MakeFolder(root, "唯一核验");
            var packFolder = Directory.CreateDirectory(Path.Combine(folder, "packs")).FullName;
            var archive = WriteArchive(packFolder, Kif());
            var good = WritePe(folder, "game.exe", GoodCode);
            WritePe(packFolder, "decoy.exe", WrongCode);
            var candidate = Scan(folder);
            Require(candidate.CanExtract && candidate.Packages.Contains(archive), "多个不同密钥时未根据载荷排除错误候选");
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "CatSystem2唯一核验输出"));
            Require(project.Document.ArchiveCompanions?[archive].SequenceEqual([good]) == true, "错误密钥被计入有效来源");
        });
        test("CatSystem2 相同 V_CODE2 的两个 PE 视为一个密钥", () =>
        {
            var folder = MakeFolder(root, "相同密钥");
            var archive = WriteArchive(folder, Kif(sceneOnly: true));
            var first = WritePe(folder, "a.exe", GoodCode);
            var second = WritePe(folder, "b.exe", DefaultCode, includeKey: false, codeLanguage: 0x0409);
            var candidate = Scan(folder);
            Require(candidate.CanExtract, "重复的等价 V_CODE2 被误报冲突");
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "CatSystem2相同密钥输出"));
            Require(project.Document.ArchiveCompanions?[archive].SequenceEqual([first, second]) == true,
                "同一密钥的 PE 来源记录不完整");
        });
        test("CatSystem2 没有 KEY_CODE 时采用标准 windmill 资源密钥", () =>
        {
            var folder = MakeFolder(root, "默认密钥");
            WriteArchive(folder, Kif(sceneOnly: true));
            WritePe(folder, "game.exe", DefaultCode, includeKey: false);
            Require(Scan(folder).CanExtract, "缺少 KEY_CODE 的标准 PE 无法恢复 V_CODE2");
        });
        test("CatSystem2 V_CODE2 的最后不足八字节按明文处理", () =>
        {
            var folder = MakeFolder(root, "PE资源尾部");
            var archive = WriteArchive(folder, Kif(sceneOnly: true));
            WritePe(folder, "game.exe", TailCode);
            var candidate = Scan(folder);
            Require(candidate.CanExtract && candidate.Packages.Contains(archive),
                "V_CODE2 资源的明文尾部未参与目录名称计算");
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "CatSystem2PE资源尾部输出"));
            var script = project.Assets.Single(asset => asset.Package == Path.GetFileName(archive));
            Require(script.Name == SceneNamePlain && File.ReadAllBytes(script.RawPath).SequenceEqual(Scene),
                "分块 V_CODE2 没有恢复正确的 CatScene 条目");
        });
        test("CatSystem2 仅含画面脚本的加密 KIF 可通过 FES 结构核验", () =>
        {
            var folder = MakeFolder(root, "画面脚本");
            byte[] payload = Convert.FromHexString("F02EA0801919F00E450FDB0A51F2A97476E7148D2345750A37C9DFC7FCDB44A2E6A8E2494371C65F");
            const int tableEnd = 8 + 2 * RecordSize;
            var data = Kif(sceneOnly: true);
            Array.Resize(ref data, tableEnd + payload.Length);
            data.AsSpan(SceneRow, RecordSize).Clear();
            Convert.FromHexString("5469536564542E5A5A4B").CopyTo(data, SceneRow);
            Convert.FromHexString("190556E3808B7612").CopyTo(data, SceneRow + 64);
            payload.CopyTo(data, tableEnd);
            var archive = WriteArchive(folder, data, "screen.int");
            WritePe(folder, "game.exe", GoodCode);
            var candidate = Scan(folder);
            Require(candidate.CanExtract && candidate.Packages.Contains(archive), "未使用 FES 载荷核验文件名");
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "CatSystem2画面脚本输出"));
            var screen = project.Assets.Single(asset => asset.Package == Path.GetFileName(archive));
            Require(screen.Name == "screen.fes" && File.ReadAllBytes(screen.RawPath).SequenceEqual(
                Convert.FromHexString("46455300180000001000000000000000789CD3D75708492D2E51284E2E4A4DCDE3E50200290E04D6")), "FES 原件不一致");
        });
        test("CatSystem2 混合内容保留未知条目，报告文件名可对照的数量并拒绝冲突密钥", () =>
        {
            var folder = MakeFolder(root, "混合内容");
            const int tableEnd = 8 + 3 * RecordSize;
            byte[] opaque = Convert.FromHexString("9455383F7256942F12EBF09D76");
            var data = Kif(sceneOnly: true);
            Array.Resize(ref data, tableEnd + Scene.Length + opaque.Length);
            Dword(data, 4, 3);
            Dword(data, 72, tableEnd);
            Convert.FromHexString("80177EC0B2CBF12C").CopyTo(data, SceneRow + 64);
            data.AsSpan(WaveRow, RecordSize).Clear();
            Convert.FromHexString("777965772F627472676D2E6C6E54").CopyTo(data, WaveRow);
            Convert.FromHexString("98C75C9093E8A7CE").CopyTo(data, WaveRow + 64);
            SceneEncrypted.CopyTo(data, tableEnd);
            opaque.CopyTo(data, tableEnd + Scene.Length);
            var archive = WriteArchive(folder, data);
            WritePe(folder, "game.exe", GoodCode);
            var candidate = Scan(folder);
            var coverage = candidate.PackageCoverage.Single(item => item.Source == Path.GetFileName(archive));
            Require(candidate.CanExtract && coverage.DirectoryReadable && coverage.DirectoryEntries == 2 && !coverage.DirectoryIsPartial,
                "未知载荷影响了整包提取");
            Require(coverage.Warning.Contains("独立载荷类型对照 1 条") && coverage.Warning.Contains("其余 1 条")
                && candidate.Warnings.Any(warning => warning.Contains(coverage.Warning)), "混合目录没有报告文件名核验范围");
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "CatSystem2混合内容输出"));
            var preserved = project.Assets.Single(asset => asset.Name == "data/table.dat");
            Require(File.ReadAllBytes(preserved.RawPath).SequenceEqual(Convert.FromHexString("C200A74DE8E00D1C12EBF09D76")),
                "未知载荷提取错误或变化");

            WritePe(folder, "alternate.exe", CollidingCode);
            Refused(folder, "V_CODE2", "冲突");
        });
        test("CatSystem2 明文 KIF 仍可扫描提取，无需 EXE", () =>
        {
            var folder = MakeFolder(root, "明文");
            byte[] plain = new byte[8 + RecordSize + Scene.Length];
            "KIF\0"u8.CopyTo(plain);
            Dword(plain, 4, 1);
            "opening.cst\0"u8.CopyTo(plain.AsSpan(8));
            Dword(plain, 72, 80);
            Dword(plain, 76, (uint)Scene.Length);
            Scene.CopyTo(plain, 80);
            WriteArchive(folder, plain);
            var candidate = Scan(folder);
            Require(candidate.CanExtract && candidate.EstimatedEntries == 1, "明文目录扫描退化");
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "CatSystem2明文输出"));
            Require(File.ReadAllBytes(project.Assets.Single().RawPath).SequenceEqual(Scene), "明文条目输出退化");
        });

        test("CatSystem2 缺少有效 PE V_CODE2 时标明需要密钥", () =>
        {
            var folder = MakeFolder(root, "缺少密钥");
            WriteArchive(folder, Kif());
            WritePe(folder, "helper.exe", null);
            Refused(folder, "缺少", "V_CODE2");
        });
        test("CatSystem2 错误 V_CODE2 产生安全文件名时仍拒绝输出", () =>
        {
            var folder = MakeFolder(root, "错误密钥");
            WriteArchive(folder, Kif());
            WritePe(folder, "game.exe", WrongCode);
            Refused(folder, "V_CODE2", "校验");
        });
        test("CatSystem2 两个不同 V_CODE2 同时通过条目核验时报告冲突", () =>
        {
            var folder = MakeFolder(root, "冲突密钥");
            WriteArchive(folder, Kif(sceneOnly: true));
            WritePe(folder, "a.exe", GoodCode);
            WritePe(folder, "b.exe", CollidingCode);
            Refused(folder, "V_CODE2", "冲突");
        });
        test("CatSystem2 完整有效的 V_CODE2 资源无法证明未知文件名时待核", () =>
        {
            var folder = MakeFolder(root, "缺少载荷证据");
            var data = Kif(sceneOnly: true);
            data.AsSpan(8 + 2 * RecordSize).Clear();
            WriteArchive(folder, data);
            WritePe(folder, "game.exe", GoodCode);
            Refused(folder, "V_CODE2", "缺少", "证据");
        });
        test("CatSystem2 PE 资源 RVA 超出文件节时报告可读的诊断", () =>
        {
            var folder = MakeFolder(root, "PE资源越界");
            WriteArchive(folder, Kif());
            WritePe(folder, "game.exe", GoodCode, badRva: true);
            Refused(folder, "V_CODE2", "PE 资源");
        });
        test("CatSystem2 拒绝解密目录字段指向索引自身或文件边界外", () =>
        {
            foreach (var (label, geometry) in new[] { ("偏移", "089F93BE9DA9F0AC"), ("长度", "7B673D586D6BF087") })
            {
                var folder = MakeFolder(root, "边界" + label);
                var data = Kif();
                Convert.FromHexString(geometry).CopyTo(data, SceneRow + 64);
                WriteArchive(folder, data);
                WritePe(folder, "game.exe", GoodCode);
                Refused(folder, "目录", "越界");
            }
        });
        test("CatSystem2 拒绝解密的路径穿越、大小写重名和文件目录冲突", () =>
        {
            foreach (var (label, row, name, issue) in new[]
            {
                ("穿越", SceneRow, "2E2E2F555363535751572E594846", "路径"),
                ("重名", WaveRow, "4C6A746A6E686E2E507977", "重名"),
                ("父级", ImageRow, "67656F656963692E6B54522F615554624E2E565633", "目录冲突")
            })
            {
                var folder = MakeFolder(root, label);
                var data = Kif();
                data.AsSpan(row, 64).Clear();
                Convert.FromHexString(name).CopyTo(data, row);
                WriteArchive(folder, data);
                WritePe(folder, "game.exe", GoodCode);
                Refused(folder, issue);
            }
        });
        test("CatSystem2 复用的 Blowfish 匹配 Schneier 全零测试向量的 Windows 字序", () =>
        {
            byte[] block = Convert.FromHexString("4597F94E78DD9861");
            new ArchiveBlowfish(new byte[8]).DecodeLittleEndianWords(block, default);
            Require(block.SequenceEqual(new byte[8]), "Blowfish 测试向量或字序不符");
        });
    }

    private static void Refused(string folder, params string[] terms)
    {
        var candidate = Scan(folder);
        Require(!candidate.CanExtract && candidate.Warnings.Any(w => terms.All(term => w.Contains(term, StringComparison.Ordinal))),
            "待核诊断缺少 " + string.Join(" / ", terms) + "。实际为 " + string.Join(" | ", candidate.Warnings));
    }

    private static GameCandidate Scan(string folder) =>
        new GameScanner().Scan(folder).Candidates.Single(c => c.EngineId == "catsystem2");

    private static string MakeFolder(string root, string name) =>
        Directory.CreateDirectory(Path.Combine(root, "CatSystem2" + name)).FullName;

    private static string WriteArchive(string folder, byte[] data, string filename = "scene.int")
    {
        string archive = Path.Combine(folder, filename);
        File.WriteAllBytes(archive, data);
        return archive;
    }

    private static byte[] Kif(bool sceneOnly = false)
    {
        int tableEnd = 8 + (sceneOnly ? 2 : 4) * RecordSize;
        byte[] bytes = new byte[tableEnd + Scene.Length + (sceneOnly ? 0 : WaveSize + Image.Length)];
        "KIF\0"u8.CopyTo(bytes);
        Dword(bytes, 4, sceneOnly ? 2U : 4U);
        "__key__.dat\0"u8.CopyTo(bytes.AsSpan(8));
        Dword(bytes, 72, (uint)tableEnd);
        Dword(bytes, 76, 5489); // The first MT19937 output is D091BB5C.
        WriteRow(SceneRow, SceneName, sceneOnly ? "1763184D4FC293BD" : "C19A415C5064DE85");
        SceneEncrypted.CopyTo(bytes, tableEnd);
        if (sceneOnly) return bytes;
        WriteRow(WaveRow, WaveName, "265DB297CAA51441");
        WriteRow(ImageRow, ImageName, "88FE0B81BCFEBD70");
        var wav = bytes.AsSpan(tableEnd + Scene.Length, WaveSize);
        Convert.FromHexString("69A642061E0D7BF484410D9ADFFB3D3B0F8A7D7BCD13F156108B99E5EBF2638B29A39A39F3E89B71708C39CBB602D9A5").CopyTo(wav);
        byte[] loop = Convert.FromHexString("A7E8B7D9422C2D30");
        for (int i = 48; i < (WaveSize & ~7); i += 8) loop.CopyTo(wav[i..]);
        wav[(WaveSize & ~7)..^1].Fill(0x80);
        ImageEncrypted.CopyTo(bytes, tableEnd + Scene.Length + WaveSize);
        return bytes;

        void WriteRow(int at, string name, string geometry)
        {
            Convert.FromHexString(name).CopyTo(bytes, at);
            Convert.FromHexString(geometry).CopyTo(bytes, at + 64);
        }
    }

    private static byte[] Wave()
    {
        byte[] data = new byte[WaveSize];
        Convert.FromHexString("524946462600020057415645666D74201000000001000100401F0000401F0000010008006461746101000200").CopyTo(data, 0);
        data.AsSpan(44, WaveSize - 45).Fill(0x80);
        return data;
    }

    internal static string WritePe(string folder, string filename, string? code, bool includeKey = true, bool badRva = false,
        ushort codeLanguage = 0x0411)
    {
        var resources = new List<(string Type, string Name, byte[] Data)>();
        if (code != null) resources.Add(("DATA", "V_CODE2", Convert.FromHexString(code)));
        if (includeKey) resources.Add(("KEY", "KEY_CODE", Convert.FromHexString(KeyCode)));

        // One non-executable .rsrc section and no code or entry point.
        const int optional = 0x98, section = 0x178, raw = 0x200, rva = 0x1000;
        byte[] data = new byte[0x400];
        "MZ"u8.CopyTo(data);
        Dword(data, 0x3c, 0x80);
        "PE\0\0"u8.CopyTo(data.AsSpan(0x80));
        Word(data, 0x84, 0x014c);
        Word(data, 0x86, 1);
        Word(data, 0x94, 0xe0);
        Word(data, 0x96, 0x0102);
        Word(data, optional, 0x10b);
        Dword(data, optional + 8, raw);
        Dword(data, optional + 28, 0x400000);
        Dword(data, optional + 32, rva);
        Dword(data, optional + 36, raw);
        Dword(data, optional + 56, 0x2000);
        Dword(data, optional + 60, raw);
        Word(data, optional + 68, 3);
        Dword(data, optional + 92, 16);
        Dword(data, optional + 112, rva);
        Dword(data, optional + 116, 0x180);
        ".rsrc"u8.CopyTo(data.AsSpan(section));
        Dword(data, section + 8, raw);
        Dword(data, section + 12, rva);
        Dword(data, section + 16, raw);
        Dword(data, section + 20, raw);
        Dword(data, section + 36, 0x40000040);
        Word(data, raw + 12, (ushort)resources.Count);

        for (int i = 0; i < resources.Count; i++)
        {
            var (type, name, payload) = resources[i];
            int typeDirectory = 0x20 + 0x18 * i, nameDirectory = 0x50 + 0x18 * i;
            int typeString = 0x80 + 0x30 * i, nameString = typeString + 0x10;
            int dataEntry = 0xe0 + 0x10 * i, resource = 0x110 + 0x40 * i;
            Dword(data, raw + 16 + 8 * i, (uint)typeString | 0x80000000);
            Dword(data, raw + 20 + 8 * i, (uint)typeDirectory | 0x80000000);
            Word(data, raw + typeDirectory + 12, 1);
            Dword(data, raw + typeDirectory + 16, (uint)nameString | 0x80000000);
            Dword(data, raw + typeDirectory + 20, (uint)nameDirectory | 0x80000000);
            Word(data, raw + nameDirectory + 14, 1);
            Dword(data, raw + nameDirectory + 16, type == "DATA" ? codeLanguage : 0x0411U);
            Dword(data, raw + nameDirectory + 20, (uint)dataEntry);
            WriteString(typeString, type);
            WriteString(nameString, name);
            Dword(data, raw + dataEntry, badRva && type == "DATA" ? uint.MaxValue : (uint)(rva + resource));
            Dword(data, raw + dataEntry + 4, (uint)payload.Length);
            payload.CopyTo(data, raw + resource);
        }
        var path = Path.Combine(folder, filename);
        File.WriteAllBytes(path, data);
        return path;

        void WriteString(int at, string text)
        {
            Word(data, raw + at, (ushort)text.Length);
            Encoding.Unicode.GetBytes(text).CopyTo(data, raw + at + 2);
        }
    }

    private static void Dword(byte[] buffer, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(at), value);
    private static void Word(byte[] buffer, int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at), value);

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
}
