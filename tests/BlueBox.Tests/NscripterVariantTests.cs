using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class NscripterVariantTests
{
    private static readonly byte[] Spb = Convert.FromHexString("000200030AC16181A1C053DE00F000");
    private static readonly byte[] Lzss = Convert.FromHexString("A0D09DE8");
    // A minimal PCM WAV and the same bytes wrapped in NBZ using Python's standard bzip2 encoder.
    private static readonly byte[] Wav = Convert.FromHexString(
        "524946463400000057415645666D74201000000001000100401F0000803E000002001000646174611000000000000000000000000000000000000000");
    private static readonly byte[] WavNbz = Convert.FromHexString(
        "0000003C425A68313141592653597750857B000011FFC07000C000C00004016320118025020400400020002229FA53D1A0836202800C469A68D10828A025120533398E89AA76D7DB488478675AE4F3ADE1382EE48A70A120EEA10AF6");
    private static readonly byte[] TextNbz = Convert.FromHexString(
        "00000003425A6831314159265359820FA3870000008600100100102000219819816177245385090820FA3870");

    internal static void Run(string root, Action<string, Action> test)
    {
        test("NScripter 零前缀 NSA 和 NS2、SAR 与压缩资源衔接剧本和整理", () =>
        {
            string game = Fixture(root, "NScripterVariantScenario");
            Build(game, "arc.nsa", 2, new NscripterTests.Item("art/portrait.spb", 1, Spb, 0));
            Build(game, "arc1.nsa", 1, new("voice/0001.wav", 4, WavNbz, Wav.Length), new("letter.txt", 2, Lzss, 8),
                new("memo-nsa.nbz", 0, TextNbz, TextNbz.Length));
            Build(game, "arc.sar", 0, new NscripterTests.Item("memo.nbz", 0, TextNbz, TextNbz.Length));
            Build(game, "00.ns2", 1, new NscripterTests.Item("ns2.txt", 0, "one"u8.ToArray(), 3));
            Build(game, "01.ns2", 2, new NscripterTests.Item("audio/theme.nbz", 0, WavNbz, WavNbz.Length));
            File.WriteAllText(Path.Combine(game, "0.txt"), """
                *define
                nsa
                game
                *start
                bg "art/portrait.spb",1
                bgm "audio/theme.nbz"
                dv0001:「展開できた」@
                end
                """, new UTF8Encoding(true));

            var candidate = Scan(game);
            Require(candidate.CanExtract && candidate.Packages.Count == 5 && candidate.Warnings.Count == 0,
                "标准 NScripter 封包未全部识别。");
            var project = new ExtractionService().Extract(candidate, game + "-output");
            Require(project.Document.PackageCoverage.Count == 5 && project.Document.PackageCoverage.All(row => !row.Incomplete),
                "NScripter 封包覆盖数不符。");
            byte[] Bytes(string name) => File.ReadAllBytes(Asset(project, name).RawPath);
            Require(Bytes("audio/theme.nbz").SequenceEqual(Wav) && Bytes("voice/0001.wav").SequenceEqual(Wav),
                "NBZ 解出的 PCM 有误。");
            Require(Bytes("letter.txt").AsSpan().SequenceEqual("ABABABAB"u8), "NSA LZSS 的两项偏移或重叠回溯有误。");
            Require(Bytes("ns2.txt").AsSpan().SequenceEqual("one"u8), "NS2 的小端目录或前缀基准有误。");
            foreach (string name in new[] { "memo-nsa.nbz", "memo.nbz" })
                Require(Bytes(name).AsSpan().SequenceEqual("NBZ"u8), $"按扩展名识别 NBZ 失败（{name}）。");
            byte[] bitmap = Bytes("art/portrait.spb.bmp");
            Require(bitmap.Length == 78 && bitmap.AsSpan(0, 2).SequenceEqual("BM"u8), "SPB 位图无效。");

            var text = ProjectTextService.Run(project);
            Require(text.Errors.Count == 0 && project.Lines.Select(line => line.Original).SequenceEqual(["「展開できた」"]),
                "静态 NScripter 剧本未得到预期文案。");
            Require(project.Lines[0].VoicePaths.SequenceEqual([Asset(project, "voice/0001.wav").RawPath]),
                "NScripter 台词没有绑定 NBZ 展开的语音原件。");
            var organization = ProjectOrganizer.Run(project);
            Require(organization.Issues.Count == 0 && Asset(project, "art/portrait.spb.bmp").BrowseCategory == "背景" &&
                Asset(project, "audio/theme.nbz").BrowseCategory == "音乐", "压缩后的媒体未映射回脚本的原始资源名。");
        });

        test("NScripter 目录拒绝错误偏移、越界、路径穿越和名称冲突", () =>
        {
            string game = Fixture(root, "NScripterVariantDirectoryLimits");
            Build(game, "valid.nsa", 0, new NscripterTests.Item("valid", 0, [1], 1));
            string badBase = Build(game, "bad-base.nsa", 2, new NscripterTests.Item("item", 0, [1], 1));
            byte[] bytes = File.ReadAllBytes(badBase);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(4)) + 2);
            File.WriteAllBytes(badBase, bytes);
            string badSar = Build(game, "bad-range.sar", 0, new NscripterTests.Item("item", 0, [1], 1));
            bytes = File.ReadAllBytes(badSar);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(11), uint.MaxValue);
            File.WriteAllBytes(badSar, bytes);
            string badNs2 = Build(game, "bad-range.ns2", 0, new NscripterTests.Item("item", 0, [1], 1));
            bytes = File.ReadAllBytes(badNs2);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(10), uint.MaxValue);
            File.WriteAllBytes(badNs2, bytes);
            string nonzero = Build(game, "private.nsa", 2, new NscripterTests.Item("item", 0, [1], 1));
            bytes = File.ReadAllBytes(nonzero);
            bytes[0] = 0x61;
            File.WriteAllBytes(nonzero, bytes);
            string unsafePath = Build(game, "unsafe.nsa", 2, new NscripterTests.Item("..\\escape", 0, [1], 1));
            string clash = Build(game, "clash.nsa", 0, new("dir", 0, [1], 1), new("DIR/a", 0, [2], 1));
            string alias = Build(game, "alias.sar", 0, new("art.spb", 0, Spb, Spb.Length), new("ART.spb.bmp", 0, [1], 1));

            foreach (string malformed in new[] { badBase, badSar, badNs2, nonzero, unsafePath, clash, alias })
            {
                var probe = NscripterArchive.Probe(malformed, default);
                Require(probe.Count == 0 && probe.Coverage == null, $"接受了损坏的目录 {Path.GetFileName(malformed)}。");
            }
            var candidate = Scan(game);
            Require(candidate.Packages.Select(Path.GetFileName).SequenceEqual(["valid.nsa"]), "扫描将未核验的目录加入可提取封包。");
            var pending = candidate.PackageCoverage.SingleOrDefault(row => row.Source == "private.nsa");
            Require(pending is { DirectoryReadable: false, Incomplete: true } && pending.Warning.Contains("待核", StringComparison.Ordinal),
                "同目录的私有 NSA 没有保留待核原因。");
            var project = new ExtractionService().Extract(candidate, game + "-output");
            Require(project.Document.PackageCoverage.Any(row => row.Source == "private.nsa" && !row.Attempted && row.Exported == 0),
                "未核验的私有 NSA 进入提取。");
            string isolated = Fixture(root, "NScripterVariantPrivateOnly");
            File.Copy(nonzero, Path.Combine(isolated, "private.nsa"));
            Require(new GameScanner().Scan(isolated).Candidates.All(item => item.EngineId != "nscripter"),
                "仅凭失败的 NSA 扩展名产生了 NScripter 候选。");
        });

        test("NScripter 保留来源扩展名探测约束", () =>
        {
            string game = Fixture(root, "NScripterVariantRenamedSource");
            string nsa = Build(game, "arc.nsa", 0, new NscripterTests.Item("one.txt", 0, [49], 1));
            File.Move(nsa, Path.Combine(game, "arc.dat"));
            Require(new GameScanner().Scan(game).Candidates.All(candidate => candidate.EngineId != "nscripter"),
                "无内容签名的改名 NSA 被当成已确认的 NScripter 封包。");
        });

        test("NScripter 拒绝可被两种前缀基准解释的目录", () =>
        {
            string game = Fixture(root, "NScripterVariantAmbiguousLayout");
            // The one-byte-prefixed table has 256 rows and a relative base of 0x4140.
            // At byte zero it also looks like a one-row table with an absolute base of 0x41.
            var items = Enumerable.Range(0, 256).Select(index =>
            {
                int length = index switch { 0 => 44, 1 => 116, _ => 51 };
                string name = index.ToString("D3") + new string('x', length - 3);
                return new NscripterTests.Item(name, 0, [7], 1);
            }).ToArray();
            string path = Build(game, "arc.nsa", 1, items);
            var probe = NscripterArchive.Probe(path, default);
            Require(probe.Count == 0 && probe.Warning.Contains("多个可解释", StringComparison.Ordinal),
                "两个目录基准都成立时需要保留待核记录。");
        });

        test("NScripter 的 SPB 和 NBZ 以各自的载荷头确定展开尺寸", () =>
        {
            string game = Fixture(root, "NScripterVariantPayloadSize");
            Build(game, "arc.nsa", 0, new("portrait.bmp", 1, Spb, 99), new("memo.nbz", 4, TextNbz, 99));
            var project = new ExtractionService().Extract(Scan(game), game + "-output");
            byte[] bitmap = File.ReadAllBytes(Asset(project, "portrait.bmp").RawPath);
            Require(bitmap.Length == 78 && bitmap.AsSpan(0, 2).SequenceEqual("BM"u8),
                "SPB 的有效位图被目录中陈旧的原始长度拒绝或截错。");
            Require(File.ReadAllBytes(Asset(project, "memo.nbz").RawPath).AsSpan().SequenceEqual("NBZ"u8),
                "NBZ 没有使用载荷头中的实际展开尺寸。");
            Require(project.Document.PackageCoverage.Single() is { Exported: 2, RejectedEntries: 0 },
                "可按载荷头完整读取的条目被当成拒绝项。");
        });

        test("NScripter 隔离畸形压缩条目并继续提取其余成员", () =>
        {
            string game = Fixture(root, "NScripterVariantCodecLimits");
            byte[] badCrc = (byte[])TextNbz.Clone();
            badCrc[14] ^= 1;
            byte[] badLength = (byte[])TextNbz.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(badLength, 2);
            byte[] shortOutput = (byte[])TextNbz.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(shortOutput, 4);
            byte[] tooLarge = (byte[])TextNbz.Clone();
            BinaryPrimitives.WriteUInt32BigEndian(tooLarge, 128u * 1024 * 1024 + 1);
            string mixed = Build(game, "arc.nsa", 0,
                new("safe.bin", 0, [7], 1),
                new("crc.nbz", 4, badCrc, 3),
                new("more.nbz", 0, badLength, badLength.Length),
                new("budget.nbz", 4, tooLarge, 0),
                new("truncated.nbz", 4, TextNbz[..^1], 3),
                new("trailing.nbz", 4, [.. TextNbz, 0xAA], 3),
                new("size.nbz", 4, shortOutput, 99),
                new("unknown.nbz", 3, TextNbz, 3),
                new("budget.spb", 1, [255, 255, 255, 255, 10, 20, 30], 0),
                new("truncated.spb", 1, Spb[..7], 78),
                new("lzss.bin", 2, Lzss, 7),
                new("raw.bin", 0, [1], 2));
            string unsupported = Build(game, "unsupported.nsa", 2, new NscripterTests.Item("item.bin", 3, [1], 1));
            Require(NscripterArchive.Probe(mixed, default).Count == 10 && NscripterArchive.Probe(unsupported, default).Count == 0,
                "可读取成员数需要独立于目录总数。");
            var candidate = Scan(game);
            Require(candidate.Packages.Select(Path.GetFileName).SequenceEqual(["arc.nsa"]),
                "全部条目不支持的封包进入了提取列表。");
            var scanned = candidate.PackageCoverage.Single(row => row.Source == "arc.nsa");
            Require(scanned is { DirectoryReadable: true, DirectoryEntries: 12, ContentEntries: 12, RejectedEntries: 2, DirectoryIsPartial: true },
                "扫描覆盖应包含有效目录中的全部成员和声明阶段的拒绝记录。");
            var unextractable = candidate.PackageCoverage.Single(row => row.Source == Path.GetFileName(unsupported));
            Require(unextractable is { DirectoryReadable: true, DirectoryEntries: 1, ContentEntries: 1, RejectedEntries: 1, DirectoryIsPartial: true },
                "全部成员不支持时仍应识别并统计已验证的目录。");

            var project = new ExtractionService().Extract(candidate, game + "-output");
            Require(project.Assets is [{ Name: "safe.bin" }] && File.ReadAllBytes(project.Assets[0].RawPath).SequenceEqual(new byte[] { 7 }),
                "损坏压缩条目被导出，或有效兄弟条目丢失。");
            var extracted = project.Document.PackageCoverage.Single(row => row.Source == "arc.nsa");
            Require(extracted is { Attempted: true, DirectoryReadable: true, DirectoryEntries: 12, ContentEntries: 12,
                    Exported: 1, ExportedContent: 1, RejectedEntries: 11, Unexported: 11 },
                "提取覆盖缺少载荷失败数或重复计算了已在扫描阶段拒绝的记录。");
            Require(project.Document.PackageCoverage.Single(row => row.Source == "unsupported.nsa") is
                { Attempted: false, DirectoryReadable: true, DirectoryEntries: 1, Exported: 0, Unexported: 1, RejectedEntries: 1 },
                "提取覆盖丢失了全部成员不支持的已验证目录。");
            using var report = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(project.Root, "诊断", "提取模块报告.json")));
            var notes = report.RootElement.GetProperty("notes").EnumerateArray().Select(note => note.GetString()!).ToArray();
            void Check(string name, string issue) => Require(notes.Any(note => note.Contains($"/{name}：", StringComparison.Ordinal) &&
                note.Contains(issue, StringComparison.Ordinal)), $"缺少 {name} 的诊断（{issue}）。");
            Check("crc.nbz", "校验");
            Check("more.nbz", "输出范围");
            Check("budget.nbz", "上限");
            Check("truncated.nbz", "截断");
            Check("trailing.nbz", "流尾");
            Check("size.nbz", "BZip2 展开长度");
            Check("unknown.nbz", "压缩方法 3");
            Check("budget.spb.bmp", "上限");
            Check("truncated.spb.bmp", "截断");
            Check("lzss.bin", "超出声明长度");
            Check("raw.bin", "长度不一致");
            var rejected = report.RootElement.GetProperty("rejectedEntries").EnumerateArray().ToArray();
            Require(rejected.Length == 11 && rejected.Any(row => row.GetProperty("name").GetString() == "truncated.spb"),
                "提取诊断未独立登记损坏成员的原始名称。");
        });
    }

    private static string Fixture(string root, string name)
    {
        string game = Path.Combine(root, name);
        Directory.CreateDirectory(game);
        return game;
    }

    private static string Build(string game, string name, int prefix, params NscripterTests.Item[] items)
    {
        string path = Path.Combine(game, name);
        NscripterTests.Build(path, items);
        if (prefix > 0) File.WriteAllBytes(path, [.. new byte[prefix], .. File.ReadAllBytes(path)]);
        return path;
    }

    private static GameCandidate Scan(string game) => new GameScanner().Scan(game).Candidates.Single(item => item.EngineId == "nscripter");

    private static AssetRecord Asset(ProjectSession project, string name) => project.Assets.Single(asset => asset.Name == name);

    private static void Require(bool condition, string explanation)
    {
        if (!condition) throw new InvalidOperationException(explanation);
    }
}
