using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class LiveMakerVffTests
{
    private const string Tag = "DAT/vf";
    private const int PeHeaderOffset = 0x80;
    private const int ImageLength = 1024;
    private static readonly CancellationToken Token = CancellationToken.None;

    internal static void Run(string root, Action<string, Action> test)
    {
        string Folder(string name)
        {
            string path = Path.Combine(root, "LiveMaker VFF", name);
            Directory.CreateDirectory(path);
            return path;
        }

        test("LiveMaker VFF 通过 PE32+ 尾部定位有填充的归档并记录实际物理来源", () =>
        {
            string folder = Folder("PE32+");
            string path = Path.Combine(folder, "renamed.exe");
            byte[] plain = "fixture bytes"u8.ToArray();
            byte[] vff = Volume(("画像\\test.bin", 1, plain));
            byte[] executable = WrapPe(vff, out int origin, padding: 39, pe32Plus: true);
            File.WriteAllBytes(path, executable);
            File.WriteAllBytes(Path.ChangeExtension(path, ".001"), [0x02]);
            File.WriteAllBytes(Path.ChangeExtension(path, ".ext"), [0x03]);

            Assert(LegacyArchives.Candidates(executable.AsSpan(0, 64), new ScanFile { Path = path, Length = executable.Length }).Contains(Tag),
                "PE 尾部 VFF 没有成为已有读取器的候选。");
            Assert(Inspect(path) == 1 && !LegacyArchives.CompanionPaths(path, Tag, folder).Any(),
                "PE 内部 VFF 目录或来源范围有误。");
            var row = LegacyArchives.Read(path, Tag, Token, null).Single();
            long dataAt = origin + vff.Length - plain.Length;
            Assert(row.Name == "画像/test.bin" && row.Offset == dataAt && row.ArchiveIndex == 0 &&
                row.Regions?.Single() == new SourceRegion(path, dataAt, plain.Length) && Payload(row).SequenceEqual(plain),
                "目录名称、物理偏移、来源区间或原始内容不符。");
        });

        test("LiveMaker VFF 能读取紧随 PE32 节的完整无尾标归档", () =>
        {
            string path = Path.Combine(Folder("无尾标"), "packed.exe");
            byte[] plain = "footerless payloadlv"u8.ToArray();
            File.WriteAllBytes(path, WrapPe(Volume(("entry.bin", 1, plain)), out int origin, trailer: false, emptySection: true));
            Assert(origin == ImageLength && Inspect(path) == 1 &&
                Payload(LegacyArchives.Read(path, Tag, Token, null).Single()).SequenceEqual(plain),
                "未能从物理 PE 覆盖区读取完整 VFF。");
            Assert(new GameScanner().Scan(Path.GetDirectoryName(path)!).Candidates.Single().CanExtract,
                "无原始数据节的残留指针遮蔽了 VFF 入口。");
        });

        test("LiveMaker PE VFF 四种载荷标志还原一致并保留空条目", () =>
        {
            string path = Path.Combine(Folder("四种载荷"), "sample.exe");
            byte[] plain = "plain fixture"u8.ToArray();
            byte[] packed = "zlib fixture"u8.ToArray();
            // Synthetic vectors checked against the local GARbro VffOpener shuffle routine.
            byte[] shuffled = Convert.FromHexString("02000000D3C800004142434445464748494A4B");
            byte[] shuffledPacked = Convert.FromHexString("03000000D3C800002C4ACE5548CB002F9DAC2829789C4BC82C4B2D4A05060A");
            byte[] archive = Volume(("plain.bin", 1, plain), ("packed.bin", 0, Compress(packed)),
                ("shuffled.bin", 2, shuffled), ("combined.bin", 3, shuffledPacked), ("empty.bin", 1, []));
            File.WriteAllBytes(path, WrapPe(archive, out _));

            var rows = LegacyArchives.Read(path, Tag, Token, (_, _, reason) => throw new Exception(reason)).ToArray();
            byte[][] expected = [plain, packed, "IJABCDGHEFK"u8.ToArray(), "archive fixture"u8.ToArray(), []];
            Assert(Inspect(path) == expected.Length && rows.Length == expected.Length, "未完整读取载荷条目。");
            for (int i = 0; i < expected.Length; i++)
                Assert(rows[i].ArchiveIndex == i && Payload(rows[i]).SequenceEqual(expected[i]), "载荷还原不符。" + rows[i].Name);
        });

        test("LiveMaker 独立 DAT 与 EXT 分卷保留完整字节和跨文件来源", () =>
        {
            string folder = Folder("分卷");
            string path = Path.Combine(folder, "sample.dat");
            byte[] plain = "payload across two files"u8.ToArray();
            byte[] packed = Compress("zlib across two files"u8.ToArray());
            var members = new (string, byte, byte[])[] { ("part/plain.bin", 1, plain), ("part/packed.bin", 0, packed) };

            File.WriteAllBytes(path, Volume(members));
            Assert(Inspect(path) == 2 && Payload(LegacyArchives.Read(path, Tag, Token, null).First()).SequenceEqual(plain),
                "内联目录 DAT 读取改变。");

            string ext = Path.ChangeExtension(path, ".ext"), first = Path.ChangeExtension(path, ".001"), second = Path.ChangeExtension(path, ".002");
            File.WriteAllBytes(ext, Index(members, external: true));
            File.WriteAllBytes(path, plain[..5]);
            File.WriteAllBytes(first, [.. plain[5..], .. packed[..4]]);
            File.WriteAllBytes(second, packed[4..]);
            Assert(Inspect(path) == 2 && LegacyArchives.CompanionPaths(path, Tag, folder).SequenceEqual([ext, first, second]),
                "EXT 或连续分卷未被登记为来源。");
            var rows = LegacyArchives.Read(path, Tag, Token, null).ToArray();
            Assert(rows[0].Regions?.SequenceEqual([new(path, 0, 5), new(first, 0, plain.Length - 5)]) == true &&
                rows[1].Regions?.SequenceEqual([new(first, plain.Length - 5, 4), new(second, 0, packed.Length - 4)]) == true &&
                Payload(rows[0]).SequenceEqual(plain) && Payload(rows[1]).AsSpan().SequenceEqual("zlib across two files"u8),
                "跨分卷的原始数据或 zlib 数据不符。");
            var game = new GameScanner().Scan(folder).Candidates.Single(c => c.CanExtract);
            Assert(game.EngineId == "catalog-archives" && game.PackageReaders[path] == Tag, "独立 DAT 的文件夹入口改变");
            var project = new ExtractionService().Extract(game, Path.Combine(root, "LiveMaker 独立分卷结果"));
            Assert(project.Assets.Count == 2 && project.Document.PackageCoverage.Single().Exported == 2 &&
                new[] { path, ext, first, second }.All(project.Document.SourceFingerprints.ContainsKey), "普通入口缺少分卷输出或来源指纹");

            File.WriteAllBytes(path, []);
            File.WriteAllBytes(first, [.. plain, .. packed[..4]]);
            Assert(new GameScanner().Scan(folder).Candidates.Single().CanExtract && Inspect(path) == 2,
                "空首卷遮蔽了有效 EXT 目录及后续分卷。");
        });

        test("LiveMaker 独立 DAT 保留带尾部填充的有效 zlib 成员", () =>
        {
            string path = Path.Combine(Folder("DAT 填充"), "sample.dat");
            byte[] plain = "legacy padded fixture"u8.ToArray();
            File.WriteAllBytes(path, Volume(("padded.bin", 0, [.. Compress(plain), 0, 0, 0, 0])));
            Assert(Payload(LegacyArchives.Read(path, Tag, Token, null).Single()).SequenceEqual(plain),
                "DAT 成员的 zlib 流在尾部填充之前结束，原始数据应可读取。");
        });

        test("LiveMaker VFF 拒绝非 PE、节内伪尾标和越界文件尾", () =>
        {
            string path = Path.Combine(Folder("边界"), "invalid.exe");
            byte[] vff = Volume(("entry.bin", 1, [1, 2, 3, 4]));
            byte[] valid = WrapPe(vff, out int origin);
            byte[] ne = (byte[])valid.Clone();
            "NE"u8.CopyTo(ne.AsSpan(PeHeaderOffset));
            byte[] badPe = (byte[])valid.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(badPe.AsSpan(0x3c), uint.MaxValue);
            byte[] section = (byte[])valid.Clone();
            vff.CopyTo(section, ImageLength - vff.Length);
            BinaryPrimitives.WriteInt32LittleEndian(section.AsSpan(section.Length - 6), ImageLength - vff.Length);
            byte[] outside = (byte[])valid.Clone();
            BinaryPrimitives.WriteInt32LittleEndian(outside.AsSpan(outside.Length - 6), outside.Length - 8);
            byte[] badMarker = (byte[])valid.Clone();
            badMarker[^1] = (byte)'X';
            byte[] unrelated = WrapPe([0x14, 0x12, 0x33, .. vff], out _, trailer: false);
            foreach (byte[] invalid in new[] { ne, badPe, section, outside, badMarker, unrelated, valid[..(origin + 8)] })
            {
                File.WriteAllBytes(path, invalid);
                InvalidDirectory(path);
            }
        });

        test("LiveMaker PE VFF 拒绝向上路径、非法标志和穿过尾标的载荷", () =>
        {
            string path = Path.Combine(Folder("损坏目录"), "invalid.exe");
            foreach (string invalidName in new[] { "../escape.bin", "C:\\escape.bin", "name:stream", "sub\\NUL.txt" })
            {
                File.WriteAllBytes(path, WrapPe(Volume((invalidName, 1, [42])), out _));
                InvalidDirectory(path);
            }

            File.WriteAllBytes(path, WrapPe(Volume(("flag.bin", 4, [42])), out _));
            InvalidDirectory(path);

            byte[] body = Volume(("tail.bin", 1, [42]));
            int table = 10 + 4 + "tail.bin".Length;
            long secondMask = unchecked((int)(0x75d6ee39u * 6u));
            BinaryPrimitives.WriteInt64LittleEndian(body.AsSpan(table + 8), (body.LongLength + 1) ^ secondMask);
            File.WriteAllBytes(path, WrapPe(body, out _));
            InvalidDirectory(path);
        });

        test("LiveMaker PE VFF 对损坏的压缩和乱序载荷逐项报告并继续提取", () =>
        {
            string path = Path.Combine(Folder("损坏载荷"), "invalid.exe");
            byte[] badZlib = Compress("truncated checksum"u8.ToArray())[..^1];
            byte[] badShuffle = [0, 0, 0, 0, 1, 2, 3, 4, 5, 6];
            byte[] archive = Volume(("bad-zlib.bin", 0, badZlib), ("bad-shuffle.bin", 2, badShuffle),
                ("valid.bin", 1, [17, 42]));
            File.WriteAllBytes(path, WrapPe(archive, out _));
            var rejected = new List<string>();
            var row = LegacyArchives.Read(path, Tag, Token, (_, name, _) => rejected.Add(name)).Single();
            Assert(Inspect(path) == 3 && rejected.SequenceEqual(["bad-zlib.bin", "bad-shuffle.bin"]) &&
                row.ArchiveIndex == 2 && row.Name == "valid.bin" && Payload(row).SequenceEqual(new byte[] { 17, 42 }),
                "损坏载荷未获得逐项诊断，或影响了后续有效条目。");
        });
    }

    internal static byte[] PeArchive(params (string Name, byte[] Payload)[] members) =>
        WrapPe(Volume(members.Select(member => (member.Name, (byte)1, member.Payload)).ToArray()), out _);

    internal static byte[] Volume(params (string Name, byte Flag, byte[] Stored)[] members) =>
        [.. Index(members, external: false), .. members.SelectMany(member => member.Stored)];

    internal static byte[] WrapPe(byte[] archive, out int origin, bool trailer = true, int padding = 0, bool pe32Plus = false, bool emptySection = false)
    {
        int optionalLength = pe32Plus ? 240 : 224;
        origin = ImageLength + padding;
        byte[] image = new byte[origin + archive.Length + (trailer ? 6 : 0)];
        "MZ"u8.CopyTo(image);
        BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(0x3c), PeHeaderOffset);
        "PE\0\0"u8.CopyTo(image.AsSpan(PeHeaderOffset));
        var coff = image.AsSpan(PeHeaderOffset + 4, 20);
        BinaryPrimitives.WriteUInt16LittleEndian(coff, pe32Plus ? (ushort)0x8664 : (ushort)0x014c);
        BinaryPrimitives.WriteUInt16LittleEndian(coff[2..], emptySection ? (ushort)2 : (ushort)1);
        BinaryPrimitives.WriteUInt16LittleEndian(coff[16..], (ushort)optionalLength);
        BinaryPrimitives.WriteUInt16LittleEndian(coff[18..], pe32Plus ? (ushort)0x0022 : (ushort)0x0102);
        var optional = image.AsSpan(PeHeaderOffset + 24, optionalLength);
        BinaryPrimitives.WriteUInt16LittleEndian(optional, pe32Plus ? (ushort)0x020b : (ushort)0x010b);
        BinaryPrimitives.WriteInt32LittleEndian(optional[32..], 4096);
        BinaryPrimitives.WriteInt32LittleEndian(optional[36..], 512);
        BinaryPrimitives.WriteInt32LittleEndian(optional[56..], 8192);
        BinaryPrimitives.WriteInt32LittleEndian(optional[60..], 512);
        BinaryPrimitives.WriteInt32LittleEndian(optional[(pe32Plus ? 108 : 92)..], 16);
        var section = image.AsSpan(PeHeaderOffset + 24 + optionalLength, 40);
        ".text"u8.CopyTo(section);
        BinaryPrimitives.WriteInt32LittleEndian(section[8..], 512);
        BinaryPrimitives.WriteInt32LittleEndian(section[12..], 4096);
        BinaryPrimitives.WriteInt32LittleEndian(section[16..], 512);
        BinaryPrimitives.WriteInt32LittleEndian(section[20..], 512);
        if (emptySection)
        {
            var bss = image.AsSpan(PeHeaderOffset + 24 + optionalLength + 40, 40);
            ".bss"u8.CopyTo(bss);
            BinaryPrimitives.WriteInt32LittleEndian(bss[20..], image.Length);
        }
        archive.CopyTo(image, origin);
        if (trailer)
        {
            BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(image.Length - 6), origin);
            "lv"u8.CopyTo(image.AsSpan(image.Length - 2));
        }
        return image;
    }

    private static byte[] Index((string Name, byte Flag, byte[] Stored)[] members, bool external)
    {
        byte[][] encoded = members.Select(member => DataJson.Japanese.GetBytes(member.Name)).ToArray();
        using var index = new MemoryStream();
        using var writer = new BinaryWriter(index);
        writer.Write("vf"u8);
        writer.Write(102u);
        writer.Write(members.Length);
        uint state = 0;
        foreach (byte[] name in encoded)
        {
            writer.Write(name.Length);
            foreach (byte value in name)
            {
                state = unchecked(state * 5 + 0x75d6ee39u);
                writer.Write((byte)(value ^ state));
            }
        }
        long offset = external ? 0 : index.Position + 8L * (members.Length + 1) + 10L * members.Length;
        state = 0;
        for (int i = 0; i <= members.Length; i++)
        {
            state = unchecked(state * 5 + 0x75d6ee39u);
            writer.Write(offset ^ unchecked((int)state));
            if (i < members.Length) offset += members[i].Stored.Length;
        }
        foreach (var member in members) writer.Write(member.Flag);
        writer.Write(new byte[9 * members.Length]);
        return index.ToArray();
    }

    private static byte[] Compress(byte[] plain)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZLibStream(stream, CompressionMode.Compress, leaveOpen: true)) zip.Write(plain);
        return stream.ToArray();
    }

    private static byte[] Payload(ResourceSlice row)
    {
        if (row.Decoded != null) return row.Decoded;
        using var payload = new MemoryStream();
        foreach (var region in row.Regions ?? [new(row.Source, row.Offset, row.Length)])
        {
            using var source = File.OpenRead(region.Path);
            source.Position = region.Offset;
            var bytes = new byte[checked((int)region.Length)];
            source.ReadExactly(bytes);
            payload.Write(bytes);
        }
        return payload.ToArray();
    }

    private static int Inspect(string path)
    {
        using var source = File.OpenRead(path);
        return LegacyArchives.Inspect(source, Tag, Token, Path.GetDirectoryName(path)!);
    }

    private static void InvalidDirectory(string path)
    {
        try { Inspect(path); }
        catch (InvalidDataException) { return; }
        throw new Exception("损坏或无关的 PE 被接受为 LiveMaker VFF。");
    }

    private static void Assert(bool actual, string message)
    {
        if (!actual) throw new Exception(message);
    }
}
