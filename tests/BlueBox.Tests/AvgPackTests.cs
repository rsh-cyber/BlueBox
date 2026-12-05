using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class AvgPackTests
{
    private const int SceneHeaderSize = 99;
    private const string SceneName = "SEEN001.TXT";

    private sealed record Entry(string Name, byte[] Pack, int? StoredSize = null, int? UnpackedSize = null, bool IsPacked = true);

    internal static void Run(Action<string, Action> test, string root)
    {
        test("AVG32 PACL 解压重叠回溯，恢复 TPC32 台词与 0E30 路径", () =>
        {
            string fixture = Path.Combine(root, "AVG32 回溯场景");
            string game = Path.Combine(fixture, "输入");
            Directory.CreateDirectory(Path.Combine(game, "voice", "0"));
            File.WriteAllBytes(Path.Combine(game, "voice", "0", "1111.wav"),
                GameAudioPorts.MakeWave([0, 0, 1, 0], 1, 22050, 16));
            byte[] lines = Dialogue();
            WriteArchive(game, new Entry(SceneName, Backrefs(lines)));

            var project = Extract(fixture);
            AssertScene(project, SceneName, Scene(lines));
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Assert(report.ParsedScripts == 1 && report.Errors.Count == 0 && report.DisplayFragments == 3 && report.VoiceBindings == 3,
                "TPC32 台词和 0E30 语音未通过项目文案入口。" + string.Join(" / ", report.Errors));
            var voicePath = project.Assets.Single(a => a.Name == "1111.wav").RawPath;
            Assert(project.Lines.All(l => l.Original == "聞こえます。" && l.Speaker == "明" &&
                l.VoiceName == "0/1111" && l.VoiceStatus == "script-path" && l.VoicePaths.SequenceEqual([voicePath])),
                "TPC32 显示内容或明确语音引用不符。");
        });

        test("AVG32 全字面量条目兼容尾组对齐和档尾两字节差异", () =>
        {
            string fixture = Path.Combine(root, "AVG32 字面尾组");
            byte[] first = Scene([0, 0, 0, 0, 0, 0]);
            byte[] last = Scene([0, 0, 0]);
            byte[] firstPack = Literals(first, 7);
            byte[] lastPack = Literals(last, 2);
            WriteArchive(Path.Combine(fixture, "输入"),
                new Entry(SceneName, firstPack, firstPack.Length + 7), new Entry("SEEN002.TXT", lastPack, lastPack.Length + 2));

            var project = Extract(fixture);
            AssertScene(project, SceneName, first);
            AssertScene(project, "SEEN002.TXT", last);
        });

        test("AVG32 PACL 越界回溯、截断和超过声明输出的匹配保留原件", () =>
        {
            var badDistance = Backrefs([]);
            badDistance[23] = 0xFF;
            badDistance[24] = 0xFF;
            var truncated = Backrefs([])[..^1];
            BinaryPrimitives.WriteInt32LittleEndian(truncated.AsSpan(12), truncated.Length);
            var tooLong = Backrefs([]);
            tooLong[^2]++;
            VerifyRejected(Path.Combine(root, "AVG32 回溯边界"),
                (new("SEEN002.TXT", badDistance), "回溯"), (new("SEEN003.TXT", truncated), "截断"),
                (new("SEEN004.TXT", tooLong), "回溯"));
        });

        test("AVG32 PACL 超限、目录尺寸冲突和缺失表头只保留 PACK", () =>
        {
            byte[] oversized = MakePack([0x80, 0x54], 32 * 1024 * 1024 + 1);
            byte[] sizeConflict = Backrefs(Dialogue());
            byte[] wrongStoredSize = Backrefs([]);
            BinaryPrimitives.WriteInt32LittleEndian(wrongStoredSize.AsSpan(12), wrongStoredSize.Length + 1);
            VerifyRejected(Path.Combine(root, "AVG32 尺寸边界"),
                (new("SEEN002.TXT", oversized), "超限"),
                (new("SEEN003.TXT", sizeConflict, UnpackedSize: Scene(Dialogue()).Length + 1), "PACL"),
                (new("SEEN004.TXT", wrongStoredSize), "PACL"),
                (new("SEEN005.TXT", "PACK"u8.ToArray()), "表头"));
        });

        test("AVG32 PACK 拒绝非 TPC32、越界书签与任意尾部", () =>
        {
            var wrongMagic = Backrefs([]);
            wrongMagic[17] = (byte)'X';
            var badBookmarks = Scene([]);
            BinaryPrimitives.WriteInt32LittleEndian(badBookmarks.AsSpan(24), 1);
            var arbitraryTail = Literals(Scene([]), 5, [1, 2, 3, 4, 5]);
            var forgedAlignment = Literals(Scene([]), 5, "PACK\0"u8.ToArray());
            var compressedTail = Backrefs([]).Concat(new byte[] { (byte)'P' }).ToArray();
            BinaryPrimitives.WriteInt32LittleEndian(compressedTail.AsSpan(12), compressedTail.Length);
            VerifyRejected(Path.Combine(root, "AVG32 内容边界"),
                (new("SEEN002.TXT", wrongMagic), "TPC32"), (new("SEEN003.TXT", Literals(badBookmarks)), "书签"),
                (new("SEEN004.TXT", arbitraryTail), "尾部"), (new("SEEN005.TXT", forgedAlignment), "尾部"),
                (new("SEEN006.TXT", compressedTail), "尾部"));
        });

        test("AVG32 PACL 需要压缩标志和 PACK 魔数才能解码", () =>
        {
            string fixture = Path.Combine(root, "AVG32 PACL 压缩标志");
            byte[] deceptive = Backrefs(Dialogue());
            byte[] raw = [1, 2, 3, 4, 5];
            WriteArchive(Path.Combine(fixture, "输入"),
                new Entry("ordinary.bin", deceptive, IsPacked: false), new Entry("another.bin", raw));
            var project = Extract(fixture);
            Assert(project.Assets.Count == 2 && project.Assets.Single(a => a.Name == "ordinary.bin") is { } first &&
                File.ReadAllBytes(first.RawPath).SequenceEqual(deceptive) &&
                File.ReadAllBytes(project.Assets.Single(a => a.Name == "another.bin").RawPath).SequenceEqual(raw),
                "标志或魔数不成立时应按原名保留原始字节。");
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Assert(report.ParsedScripts == 0 && report.DisplayFragments == 0, "标记为原始载荷的 PACK 特征绕过了标志位。");
        });

        test("AVG32 PACL 坏 PACK 保留至下一条目边界并单列覆盖", () =>
        {
            string fixture = Path.Combine(root, "AVG32 PACK 物理边界");
            byte[] bad = Backrefs([]);
            BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(12), bad.Length + 8);
            byte[] lines = Dialogue();
            WriteArchive(Path.Combine(fixture, "输入"),
                new Entry("SEEN002.TXT", bad, StoredSize: bad.Length + 8), new Entry(SceneName, Backrefs(lines)));
            var project = Extract(fixture);
            var retained = project.Assets.Single(asset => asset.Name == "SEEN002.TXT.pack");
            Assert(retained.StoredSize == bad.Length && File.ReadAllBytes(retained.RawPath).SequenceEqual(bad),
                "保留的坏条目不应包含下一个成员的字节。");
            AssertScene(project, SceneName, Scene(lines));
            var coverage = project.Document.PackageCoverage.Single();
            Assert(coverage.DirectoryReadable && coverage.Exported == 2 && coverage.ExportedContent == 1 &&
                coverage.RejectedEntries == 1 && coverage.Incomplete, "原件保留不得计入解码成功。");
            using var diagnostics = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(project.Root, "诊断", "封包覆盖报告.json")));
            Assert(diagnostics.RootElement.GetProperty("exportedBootstrap").GetInt64() == 0 &&
                diagnostics.RootElement.GetProperty("retainedPack").GetInt64() == 1, "坏 PACK 原件应单列，不能计入启动脚本。");
        });

        test("AVG32 旧项目压缩场景可直接重建文案", () =>
        {
            string projectRoot = Path.Combine(root, "AVG32 旧项目");
            Directory.CreateDirectory(projectRoot);
            string path = Path.Combine(projectRoot, "chapter.bin.pack");
            File.WriteAllBytes(path, Backrefs(Dialogue()));
            var project = new ProjectSession { Root = projectRoot, Document = new() { Engine = "AVG32" } };
            project.Assets.Add(new() { Name = Path.GetFileName(path), Id = "old/chapter.bin.pack", RawPath = path, Sha256 = SafeFiles.HashFile(path) });
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Assert(report.ParsedScripts == 1 && report.DisplayFragments == 3 && report.Errors.Count == 0,
                "已经导出的正常 PACK 未能重建台词。" + string.Join(" / ", report.Errors));
        });

        test("AVG32 同一封包条目的旧 PACK 和新 TPC32 只解析一次", () =>
        {
            string projectRoot = Path.Combine(root, "AVG32 新旧场景并存");
            Directory.CreateDirectory(projectRoot);
            var project = new ProjectSession { Root = projectRoot, Document = new() { Engine = "AVG32" } };
            byte[] lines = Dialogue();
            byte[] packed = Backrefs(lines);
            const string package = "DAT/SEEN.TXT";
            const string id = package + "/" + SceneName;
            Add(SceneName + ".pack", packed, id + ".pack");
            Add(SceneName, Scene(lines), id);
            var report = ProjectTextService.Run(project, buildVoiceIndex: false);
            Assert(report.ParsedScripts == 1 && report.DisplayFragments == 3 && project.Lines.All(l => l.SourceScript == id),
                "同一封包条目的旧副本和新解压文件重复写入文案。" + string.Join(" / ", report.Errors));

            void Add(string name, byte[] data, string assetId)
            {
                string path = Path.Combine(projectRoot, name);
                File.WriteAllBytes(path, data);
                project.Assets.Add(new() { Name = name, Id = assetId, Package = package, Offset = 64, StoredSize = packed.Length,
                    DecodedSize = data.Length, RawPath = path, Sha256 = SafeFiles.HashFile(path) });
            }
        });

        test("AVG32 继续旧项目时已保留的坏 PACK 仍记录目录校验失败", () =>
        {
            string fixture = Path.Combine(root, "AVG32 继续旧项目");
            byte[] plain = Scene(Dialogue());
            WriteArchive(Path.Combine(fixture, "输入"), new Entry(SceneName, Backrefs(Dialogue()), UnpackedSize: plain.Length + 1));
            var previous = Extract(fixture);
            var old = previous.Assets.Single(a => a.Name == SceneName + ".pack");
            old.State = "";
            ProjectRepository.WriteAssetIndex(previous);

            Extract(fixture);
            var reopened = ProjectRepository.Open(previous.Root);
            Assert(reopened.Assets.Single().State.Contains("PACL", StringComparison.Ordinal), "旧条目的校验失败未写回项目索引。");
            var report = ProjectTextService.Run(reopened, buildVoiceIndex: false);
            Assert(report.ParsedScripts == 0 && report.DisplayFragments == 0, "旧副本绕过 PACL 尺寸校验进入了文案索引。");
        });
    }

    private static void VerifyRejected(string fixture, params (Entry Entry, string Reason)[] invalid)
    {
        byte[] lines = Dialogue();
        WriteArchive(Path.Combine(fixture, "输入"), [new(SceneName, Backrefs(lines)), .. invalid.Select(r => r.Entry)]);
        var project = Extract(fixture);
        foreach (var (entry, reason) in invalid)
        {
            var raw = project.Assets.SingleOrDefault(a => a.Name == entry.Name + ".pack");
            Assert(raw != null && File.ReadAllBytes(raw.RawPath).SequenceEqual(entry.Pack), $"{entry.Name} 未逐字节保留为 .pack。");
            Assert(project.Document.Notes.Any(n => n.Contains(entry.Name, StringComparison.Ordinal) && n.Contains(reason, StringComparison.Ordinal)),
                $"{entry.Name} 未报告 {reason}。" + string.Join(" / ", project.Document.Notes));
        }
        AssertScene(project, SceneName, Scene(lines));
        var report = ProjectTextService.Run(project, buildVoiceIndex: false);
        Assert(report.ParsedScripts == 1 && project.Lines.All(l => l.SourceScript.EndsWith(SceneName, StringComparison.Ordinal)),
            "损坏条目越过提取校验进入了文案索引。");
    }

    private static ProjectSession Extract(string fixture)
    {
        string game = Path.Combine(fixture, "输入");
        var candidate = new GameScanner().Scan(game).Candidates.Single(c => c.EngineId == "avg32");
        Assert(candidate.CanExtract && candidate.Packages.Count == 1, "扫描未启用 PACL 主读取器。");
        return new ExtractionService().Extract(candidate, Path.Combine(fixture, "输出"));
    }

    private static void AssertScene(ProjectSession project, string name, byte[] expected)
    {
        var asset = project.Assets.SingleOrDefault(a => a.Name == name);
        Assert(asset != null, $"{name} 未恢复为 TPC32。已生成 " + string.Join(", ", project.Assets.Select(a => a.Name)));
        Assert(asset!.DecodedSize == expected.Length && File.ReadAllBytes(asset.RawPath).SequenceEqual(expected), $"{name} 展开字节不符。");
    }

    private static byte[] Dialogue()
    {
        _ = DataJson.Japanese;
        using var stream = new MemoryStream();
        for (int i = 0; i < 3; i++)
        {
            stream.Write([0x0E, 0x30]);
            stream.Write("0/1111\0"u8);
            stream.WriteByte(0xFF);
            stream.Write(DataJson.Japanese.GetBytes("【明】聞こえます。"));
            stream.Write([0, 1]);
        }
        return stream.ToArray();
    }

    private static byte[] Scene(byte[] lines)
    {
        var scene = new byte[SceneHeaderSize + lines.Length];
        "TPC32"u8.CopyTo(scene);
        lines.CopyTo(scene, SceneHeaderSize);
        return scene;
    }

    private static byte[] Backrefs(ReadOnlySpan<byte> lines)
    {
        using var stream = new MemoryStream();
        // Six literals, then two 17-byte overlapping copies at distances 1 and 7.
        stream.Write([0xFC, (byte)'T', (byte)'P', (byte)'C', (byte)'3', (byte)'2', 0, 0x0F, 0, 0x6F, 0]);
        int literalsInSecondGroup = Math.Min(lines.Length, 4);
        byte flags = (byte)(0x0F & (0xFF << (4 - literalsInSecondGroup)));
        // Four matches produce the remaining 59 header bytes before the first script bytes.
        stream.Write([flags, 0x0F, 0, 0x0F, 0, 0x0F, 0, 0x06, 0]);
        stream.Write(lines[..literalsInSecondGroup]);
        WriteLiteralGroups(stream, lines[literalsInSecondGroup..]);
        return MakePack(stream.ToArray(), SceneHeaderSize + lines.Length);
    }

    private static byte[] Literals(byte[] plain, int padded = 0, byte[]? suffix = null)
    {
        using var stream = new MemoryStream();
        WriteLiteralGroups(stream, plain);
        if (suffix != null) stream.Write(suffix);
        return MakePack(stream.ToArray(), plain.Length, padded - (suffix?.Length ?? 0));
    }

    private static void WriteLiteralGroups(Stream stream, ReadOnlySpan<byte> plain)
    {
        while (!plain.IsEmpty)
        {
            int size = Math.Min(plain.Length, 8);
            stream.WriteByte(0xFF);
            stream.Write(plain[..size]);
            plain = plain[size..];
        }
    }

    private static byte[] MakePack(ReadOnlySpan<byte> body, int unpacked, int padded = 0)
    {
        var pack = new byte[16 + body.Length];
        "PACK"u8.CopyTo(pack);
        BinaryPrimitives.WriteInt32LittleEndian(pack.AsSpan(8), unpacked);
        BinaryPrimitives.WriteInt32LittleEndian(pack.AsSpan(12), pack.Length + padded);
        body.CopyTo(pack.AsSpan(16));
        return pack;
    }

    private static void WriteArchive(string game, params Entry[] entries)
    {
        Directory.CreateDirectory(game);
        using var stream = File.Create(Path.Combine(game, "SEEN.TXT"));
        using var writer = new BinaryWriter(stream);
        writer.Write("PACL"u8);
        writer.Write(new byte[12]);
        writer.Write(entries.Length);
        writer.Write(new byte[12]);
        int offset = 32 + 32 * entries.Length;
        foreach (var entry in entries)
        {
            var name = Encoding.ASCII.GetBytes(entry.Name);
            writer.Write(name);
            writer.Write(new byte[16 - name.Length]);
            writer.Write(offset);
            writer.Write(entry.StoredSize ?? entry.Pack.Length);
            writer.Write(entry.UnpackedSize ?? (entry.Pack.Length >= 12 ? BinaryPrimitives.ReadInt32LittleEndian(entry.Pack.AsSpan(8)) : SceneHeaderSize));
            writer.Write(entry.IsPacked ? 1 : 0);
            offset += entry.Pack.Length;
        }
        foreach (var entry in entries) writer.Write(entry.Pack);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
