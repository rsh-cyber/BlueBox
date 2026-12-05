using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using BlueBox.Core;

internal static class MappedMediaTests
{
    private sealed record Chunk(string Name, int Offset, int Length)
    {
        public int Data => Offset + 8;
        public int Crc => Data + Length;
    }

    private sealed record Png(byte[] Bytes, List<Chunk> Chunks);

    private static uint Crc(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        }
        return ~crc;
    }

    private static byte[] Mask(byte[] bytes)
    {
        uint a = 1, b = 0;
        foreach (byte x in bytes)
        {
            a = (a + x) % 65521;
            b = (b + a) % 65521;
        }
        int boundary = 761 + (int)(((b << 16) | a) & 0x204);
        return bytes.Select((x, i) => (byte)(x ^ (i < boundary ? 0xb4 : 0x53))).ToArray();
    }

    private static Png Assemble(IEnumerable<(string Name, byte[] Data)> fields)
    {
        using var output = new MemoryStream();
        output.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var chunks = new List<Chunk>();
        Span<byte> number = stackalloc byte[4];
        foreach (var (name, body) in fields)
        {
            var chunk = new Chunk(name, (int)output.Position, body.Length);
            chunks.Add(chunk);
            BinaryPrimitives.WriteInt32BigEndian(number, body.Length);
            output.Write(number);
            output.Write(Encoding.ASCII.GetBytes(name));
            output.Write(body);
            uint crc = Crc(output.GetBuffer().AsSpan(chunk.Offset + 4, 4 + body.Length));
            BinaryPrimitives.WriteUInt32BigEndian(number, crc);
            output.Write(number);
        }
        return new(output.ToArray(), chunks);
    }

    private static byte[] Header(int width, int height, byte bits, byte color, bool interlaced)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = bits;
        header[9] = color;
        header[12] = (byte)(interlaced ? 1 : 0);
        return header;
    }

    private static Png Image(int seed, bool twoIdats = false)
    {
        const int width = 64, height = 48;
        var fields = new List<(string, byte[])> {
            ("IHDR", Header(width, height, 8, 2, false)),
            ("pHYs", [0, 0, 14, 196, 0, 0, 14, 196, 1])
        };
        using var pixels = new MemoryStream();
        using (var zlib = new ZLibStream(pixels, CompressionLevel.NoCompression, true))
        {
            var random = new Random(seed);
            byte[] row = new byte[1 + width * 3];
            for (int i = 0; i < height; i++)
            {
                random.NextBytes(row.AsSpan(1));
                zlib.Write(row);
            }
        }
        byte[] compressed = pixels.ToArray();
        if (twoIdats)
        {
            fields.Add(("IDAT", compressed[..4096]));
            fields.Add(("IDAT", compressed[4096..]));
        }
        else fields.Add(("IDAT", compressed));
        fields.Add(("IEND", []));
        return Assemble(fields);
    }

    internal static void Run(string root, Action<string, Action> test)
    {
        test("变换 PNG 同一 IDAT 两处差异跨掩码边界，头尾与多块组合还原后逐字节相同", () =>
        {
            var cases = new List<(string Name, byte[] Original, byte[] Stored)>();
            void Case(string name, Png png, Action<byte[], List<Chunk>> change)
            {
                byte[] masked = Mask(png.Bytes);
                change(masked, png.Chunks);
                cases.Add((name, png.Bytes, masked));
            }
            Case("cg/pair.png", Image(8), (data, chunks) =>
            {
                int idat = chunks.Single(c => c.Name == "IDAT").Data;
                data[0] ^= 0x80;
                data[1] ^= 0x47;
                data[idat + 145] ^= 0x49;
                data[idat + 4100] ^= 0xd4;
                data[^1] ^= 0x12;
            });
            var balanced = Image(29);
            Case("cg/balanced.png", balanced, (data, chunks) =>
            {
                var idat = chunks.Single(c => c.Name == "IDAT");
                int first = Array.FindIndex(balanced.Bytes, idat.Data + 91, 300, x => x < 255);
                int second = Array.FindIndex(balanced.Bytes, idat.Data + 2800, 300, x => x > 0);
                // Equal and opposite source-byte differences preserve the low Adler half.
                data[first] ^= (byte)(balanced.Bytes[first] ^ (balanced.Bytes[first] + 1));
                data[second] ^= (byte)(balanced.Bytes[second] ^ (balanced.Bytes[second] - 1));
            });
            Case("cg/multichunk.png", Image(44, true), (data, chunks) =>
            {
                var density = chunks.Single(c => c.Name == "pHYs");
                var idats = chunks.Where(c => c.Name == "IDAT").ToArray();
                data[density.Data + 2] ^= 0x20;
                data[idats[0].Data + 57] ^= 0x48;
                data[idats[0].Data + 1259] ^= 0x93;
                data[idats[1].Crc + 2] ^= 0x8c;
            });
            Case("cg/length.png", Image(71), (data, chunks) =>
            {
                var idat = chunks.Single(c => c.Name == "IDAT");
                data[idat.Offset] ^= 0x40;
                data[idat.Data + 96] ^= 0x33;
                data[idat.Data + 5001] ^= 0x56;
            });

            string game = Path.Combine(root, "变换PNG");
            Directory.CreateDirectory(game);
            Xp3MappedTests.WriteMappedPackage(Path.Combine(game, "image.xp3"), cases.ToArray());
            var candidate = new GameScanner().Scan(game).Candidates.Single(c => c.EngineId == "kirikiri");
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "变换PNG结果"));
            foreach (var item in cases)
            {
                var asset = project.Assets.Single(a => a.Name == item.Name);
                if (!File.ReadAllBytes(asset.RawPath).AsSpan().SequenceEqual(item.Original))
                    throw new Exception(item.Name + " 与生成时的 PNG 字节不一致。");
            }
        });

        test("变换 PNG 拒绝三处未知 IDAT 改动，也拒绝外层校验都正确的损坏 zlib", () =>
        {
            var damaged = Image(15);
            var idat = damaged.Chunks.Single(c => c.Name == "IDAT");
            byte[] masked = Mask(damaged.Bytes);
            masked[idat.Data + 67] ^= 0x63;
            masked[idat.Data + 831] ^= 0x11;
            masked[idat.Data + 3001] ^= 0x24;

            var invalid = Image(55);
            var compressed = invalid.Chunks.Single(c => c.Name == "IDAT");
            invalid.Bytes[compressed.Crc - 1] ^= 0x54;
            uint crc = Crc(invalid.Bytes.AsSpan(compressed.Offset + 4, 4 + compressed.Length));
            BinaryPrimitives.WriteUInt32BigEndian(invalid.Bytes.AsSpan(compressed.Crc), crc);

            string game = Path.Combine(root, "损坏PNG");
            Directory.CreateDirectory(game);
            string archive = Path.Combine(game, "image.xp3");
            Xp3MappedTests.WriteMappedPackage(archive,
                ("cg/three.png", damaged.Bytes, masked), ("cg/zlib.png", invalid.Bytes, Mask(invalid.Bytes)));
            var inspected = Xp3Archive.Inspect(archive, 0);
            if (inspected.ContentEntries != 2 || inspected.Sampled != 2 || inspected.VerifiedContent != 0)
                throw new Exception($"2 个损坏图像应当均被拒绝，实际抽查 {inspected.Sampled}，通过 {inspected.VerifiedContent}。");
        });

        test("变换 PNG 验证颜色位深、PLTE 顺序、每行过滤器、Adam7 空遍及 zlib 尾", () =>
        {
            string game = Path.Combine(root, "PNG像素约束");
            Directory.CreateDirectory(game);
            string pack = Path.Combine(game, "image.xp3");
            void Probe(string title, byte[] header, byte[] rows, byte[]? palette, bool valid,
                bool latePalette = false, bool truncate = false, bool plain = false)
            {
                var fields = new List<(string, byte[])> { ("IHDR", header) };
                if (palette != null && !latePalette) fields.Add(("PLTE", palette));
                using var data = new MemoryStream();
                using (var z = new ZLibStream(data, CompressionLevel.Fastest, true)) z.Write(rows);
                byte[] compressed = data.ToArray();
                fields.Add(("IDAT", truncate ? compressed[..^1] : compressed));
                if (palette != null && latePalette) fields.Add(("PLTE", palette));
                fields.Add(("IEND", []));
                byte[] bytes = Assemble(fields).Bytes;
                Xp3MappedTests.WriteMappedPackage(pack, ("cg/test.png", bytes, plain ? bytes : Mask(bytes)));
                var probe = Xp3Archive.Inspect(pack, 0);
                if (probe.Sampled != 1 || probe.VerifiedContent != (valid ? 1 : 0))
                    throw new Exception(title + " 的像素验证结果与预期不符。");
            }
            byte[] mono = Header(1, 1, 1, 3, false), palette = [0, 0, 0, 255, 255, 255];
            Probe("合法索引色", mono, [0, 0], palette, true);
            Probe("索引色缺失调色板", mono, [0, 0], null, false);
            Probe("未变换的合法索引色", mono, [0, 0], palette, true, plain: true);
            Probe("未变换但缺调色板的索引色", mono, [0, 0], null, false, plain: true);
            Probe("调色板出现在像素块后", mono, [0, 0], palette, false, latePalette: true);
            Probe("调色板超过索引深度", mono, [0, 0], new byte[9], false);
            Probe("调色板含截断表项", mono, [0, 0], new byte[4], false);
            Probe("灰度图含禁止的调色板", Header(1, 1, 8, 0, false), [0, 0], palette, false);
            Probe("真彩色不支持位深 4", Header(1, 1, 4, 2, false), [0, 0, 0], null, false);
            Probe("索引色不支持位深 16", Header(1, 1, 16, 3, false), [0, 0, 0], palette, false);
            Probe("zlib 末尾物理截断", mono, [0, 0], palette, false, truncate: true);

            byte[] interlaced = Header(3, 3, 1, 3, true);
            byte[] passRows = [0, 0, 1, 0, 2, 0, 3, 0, 4, 0, 0, 0];
            Probe("五个非空 Adam7 pass", interlaced, passRows, palette, true);
            passRows[^2] = 5;
            Probe("Adam7 最后一遍无效的过滤器", interlaced, passRows, palette, false);

            var wide = Header(21846, 2, 8, 2, false);
            const int rowLength = 21846 * 3 + 1;
            var wideRows = new byte[rowLength * 2];
            wideRows[rowLength] = 4;
            Probe("跨读取边界的合法过滤器", wide, wideRows, null, true);
            wideRows[rowLength] = 5;
            Probe("跨读取边界的非法过滤器", wide, wideRows, null, false);
        });
    }
}
