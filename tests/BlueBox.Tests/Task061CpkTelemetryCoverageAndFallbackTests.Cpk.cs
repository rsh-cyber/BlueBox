using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

internal static partial class Task061CpkTelemetryCoverageAndFallbackTests
{
    private const int CpkTocOffset = 0x800;
    private const int CpkItocOffset = 0x1000;
    private const int CpkContentOffset = 0x1800;
    private static readonly (string Name, byte Type)[] CpkTocColumns =
        [("ID", 4), ("DirName", 10), ("FileName", 10), ("FileOffset", 6), ("FileSize", 4), ("ExtractSize", 4)];

    private static void RunCpk(string work, Action<string, Action> test)
    {
        test("TASK-061 CPK 多行 ITOC 保留 TOC 并导出明文与 CRILAYLA", () => VerifyCpkToc(work, true));
        test("TASK-061 CPK 单行扩展 ITOC 保留 TOC 中的原始偏移", () => VerifyCpkToc(work, false));

        test("TASK-061 CPK 经典 DataL/DataH ITOC 按编号和对齐提取", () =>
        {
            var (plain, packed, decoded) = CpkPayloads();
            byte[] low = CpkUtf("CpkItocL", [("ID", 2), ("FileSize", 2), ("ExtractSize", 2)],
                [7, plain.Length, plain.Length]);
            byte[] high = CpkUtf("CpkItocH", [("ID", 2), ("FileSize", 4), ("ExtractSize", 4)],
                [2, packed.Length, decoded.Length]);
            byte[] itoc = CpkUtf("CpkItocInfo", [("DataL", 11), ("DataH", 11)], [low, high]);
            string archive = WriteCpk(work, "cpk-classical-itoc", null, itoc,
                (CpkContentOffset, packed), (CpkContentOffset + 288, plain));

            AssertCpkOutput(ExtractCpk(archive), ("00002.wav", packed.Length, decoded), ("00007.wav", plain.Length, plain));
        });

        test("TASK-061 CPK 仅有扩展 ITOC 时拒绝空目录", () =>
        {
            byte[] itoc = CpkExtendedItoc(true);
            byte[] plain = CpkPayloads().Plain;
            AssertCpkRejected(WriteCpk(work, "cpk-itoc-only", null, itoc, (CpkContentOffset, plain)));
            AssertCpkRejected(WriteCpk(work, "cpk-empty-toc", CpkUtf("CpkTocInfo", CpkTocColumns), itoc,
                (CpkContentOffset, plain)));
        });
    }

    private static void VerifyCpkToc(string work, bool multipleRows)
    {
        const int plainOffset = CpkContentOffset + 0x28;
        const int packedOffset = CpkContentOffset + 0x200;
        var (plain, packed, decoded) = CpkPayloads();
        byte[] toc = CpkUtf("CpkTocInfo", CpkTocColumns,
            [8, "voice", "plain.wav", plainOffset - CpkTocOffset, plain.Length, plain.Length],
            [2, "voice", "packed.wav", packedOffset - CpkTocOffset, packed.Length, decoded.Length]);
        string archive = WriteCpk(work, multipleRows ? "cpk-multi-itoc" : "cpk-single-itoc", toc,
            CpkExtendedItoc(multipleRows), (plainOffset, plain), (packedOffset, packed));

        AssertCpkOutput(ExtractCpk(archive), ("voice/plain.wav", plain.Length, plain), ("voice/packed.wav", packed.Length, decoded));
    }

    private static byte[] CpkExtendedItoc(bool multipleRows) => CpkUtf("CpkExtendId", [("ID", 4), ("TocIndex", 4)],
        multipleRows ? [[8, 0], [2, 1]] : [[8, 0]]);

    private static ProjectSession ExtractCpk(string archive)
    {
        string directory = Path.GetDirectoryName(archive)!;
        var game = new GameScanner(null, null, directory).Scan(directory).Candidates.SingleOrDefault(candidate =>
            candidate.CanExtract && candidate.PackageReaders.GetValueOrDefault(archive) == "CPK")
            ?? throw new InvalidDataException("扫描未用 CPK 读取器识别合成封包。");
        if (game.PackageCoverage.Single(row => row.Source == Path.GetFileName(archive)) is not
            { DirectoryReadable: true, DirectoryEntries: 2 })
            throw new InvalidDataException("扫描未读出两个 CPK 目录条目。");

        var project = new ExtractionService().Extract(game, directory + "-output");
        if (project.Document.PackageCoverage.Single(row => row.Source == Path.GetFileName(archive)) is not
            { Attempted: true, Exported: 2, RejectedEntries: 0 })
            throw new InvalidDataException("CPK 未完整导出两个条目。");
        return project;
    }

    private static void AssertCpkOutput(ProjectSession project, params (string Name, int StoredSize, byte[] Data)[] expected)
    {
        foreach (var (name, storedSize, data) in expected)
        {
            var asset = project.Assets.SingleOrDefault(asset => asset.Name == name);
            if (asset == null || asset.Error.Length != 0 || asset.StoredSize != storedSize ||
                asset.DecodedSize != data.Length || !File.ReadAllBytes(asset.RawPath).AsSpan().SequenceEqual(data))
                throw new InvalidDataException($"CPK 导出条目 {name} 的载荷或大小与原件不一致。");
        }
    }

    private static void AssertCpkRejected(string archive)
    {
        using var source = File.OpenRead(archive);
        try { LegacyArchives.Inspect(source, "CPK", default, Path.GetDirectoryName(archive)!); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("无可用 TOC 的扩展 ITOC 被接受为空目录。");
    }

    private static (byte[] Plain, byte[] Packed, byte[] Decoded) CpkPayloads()
    {
        const int prefix = 256, tail = 252;
        const int waveHeader = 44;
        byte[] pcm = new byte[prefix - waveHeader + tail];
        pcm.AsSpan(0, prefix - waveHeader).Fill(0x62);
        for (int i = prefix - waveHeader; i < pcm.Length; i += 3)
            "1BS"u8.CopyTo(pcm.AsSpan(i));
        byte[] decoded = GameAudioPorts.MakeWave(pcm, 1, 8000, 16);
        byte[] plain = GameAudioPorts.MakeWave([1, 0, 2, 0, 3, 0, 4, 0], 1, 8000, 16);

        // The backwards bitstream contains literals S, B, 1 and a 249-byte match three bytes back.
        byte[] bits = Convert.FromHexString("A0F97F0030869029");
        using var packed = new MemoryStream();
        using var writer = new BinaryWriter(packed);
        writer.Write("CRILAYLA"u8);
        writer.Write(tail);
        writer.Write(bits.Length);
        writer.Write(bits);
        writer.Write(decoded.AsSpan(0, prefix));
        return (plain, packed.ToArray(), decoded);
    }

    private static string WriteCpk(string work, string name, byte[]? toc, byte[] itoc,
        params (int Offset, byte[] Bytes)[] entries)
    {
        string folder = Directory.CreateDirectory(Path.Combine(work, name)).FullName;
        string path = Path.Combine(folder, "voice.cpk");
        using var writer = new BinaryWriter(File.Create(path));
        byte[] header = CpkUtf("CpkHeader", [("ContentOffset", 6), ("TocOffset", 6), ("ItocOffset", 6), ("Align", 2)],
            [CpkContentOffset, toc == null ? 0 : CpkTocOffset, CpkItocOffset, 32]);
        WriteCpkChunk(writer, 0, "CPK "u8, header);
        if (toc != null) WriteCpkChunk(writer, CpkTocOffset, "TOC "u8, toc);
        WriteCpkChunk(writer, CpkItocOffset, "ITOC"u8, itoc);
        foreach (var (offset, bytes) in entries)
        {
            writer.BaseStream.Position = offset;
            writer.Write(bytes);
        }
        return path;
    }

    private static void WriteCpkChunk(BinaryWriter writer, int offset, ReadOnlySpan<byte> signature, byte[] table)
    {
        writer.BaseStream.Position = offset;
        writer.Write(signature);
        writer.Write(-1);
        writer.Write((long)table.Length);
        writer.Write(table);
    }

    private static byte[] CpkUtf(string name, (string Name, byte Type)[] columns, params object[][] rows)
    {
        using var strings = new MemoryStream();
        using var data = new MemoryStream();
        using var rowData = new MemoryStream();
        using var cells = new BinaryWriter(rowData);
        int StoreString(string value)
        {
            int offset = (int)strings.Position;
            strings.Write(Encoding.UTF8.GetBytes(value));
            strings.WriteByte(0);
            return offset;
        }

        int tableName = StoreString(name);
        int[] names = columns.Select(column => StoreString(column.Name)).ToArray();
        int rowWidth = columns.Sum(column => column.Type switch { 2 => 2, 4 or 10 => 4, _ => 8 });
        foreach (object[] row in rows)
        {
            for (int i = 0; i < columns.Length; i++)
            {
                switch (columns[i].Type)
                {
                    case 2: cells.Write(BinaryPrimitives.ReverseEndianness((ushort)(int)row[i])); break;
                    case 4: cells.Write(BinaryPrimitives.ReverseEndianness((int)row[i])); break;
                    case 6: cells.Write(BinaryPrimitives.ReverseEndianness((long)(int)row[i])); break;
                    case 10: cells.Write(BinaryPrimitives.ReverseEndianness(StoreString((string)row[i]))); break;
                    case 11:
                        byte[] blob = (byte[])row[i];
                        cells.Write(BinaryPrimitives.ReverseEndianness((int)data.Position));
                        cells.Write(BinaryPrimitives.ReverseEndianness(blob.Length));
                        data.Write(blob);
                        break;
                }
            }
        }

        int rowOffset = 32 + 5 * columns.Length;
        int stringOffset = rowOffset + (int)rowData.Length;
        int dataOffset = stringOffset + (int)strings.Length;
        using var table = new MemoryStream();
        using var writer = new BinaryWriter(table);
        writer.Write("@UTF"u8);
        writer.Write(BinaryPrimitives.ReverseEndianness(dataOffset + (int)data.Length - 8));
        writer.Write(BinaryPrimitives.ReverseEndianness(rowOffset - 8));
        writer.Write(BinaryPrimitives.ReverseEndianness(stringOffset - 8));
        writer.Write(BinaryPrimitives.ReverseEndianness(dataOffset - 8));
        writer.Write(BinaryPrimitives.ReverseEndianness(tableName));
        writer.Write(BinaryPrimitives.ReverseEndianness((ushort)columns.Length));
        writer.Write(BinaryPrimitives.ReverseEndianness((ushort)rowWidth));
        writer.Write(BinaryPrimitives.ReverseEndianness(rows.Length));
        for (int i = 0; i < columns.Length; i++)
        {
            writer.Write((byte)(0x50 | columns[i].Type));
            writer.Write(BinaryPrimitives.ReverseEndianness(names[i]));
        }
        rowData.WriteTo(table);
        strings.WriteTo(table);
        data.WriteTo(table);
        return table.ToArray();
    }
}
