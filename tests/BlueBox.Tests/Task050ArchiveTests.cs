using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

internal static class Task050ArchiveTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task050-archives");
        test("TASK-050 catalog route reads a fixed native directory before JSON initialization", () =>
        {
            byte[] bytes = new byte[31];
            "UK"u8.CopyTo(bytes);
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), 1);
            "entry.bin"u8.CopyTo(bytes.AsSpan(4));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 28);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), 3);
            "cat"u8.CopyTo(bytes.AsSpan(28));
            string file = Write(work, "catalog-fixed", bytes);
            var row = Read(file, Routed("catalog-archives", "UK", "554B")).Single();
            Require(row.Name == "entry.bin" && Payload(row).AsSpan().SequenceEqual("cat"u8),
                "The fixed catalog route did not produce its original payload.");
        });

        test("TASK-050 declarative reader preserves the canonical source and fixed names from JSON", () =>
        {
            var spec = JsonSerializer.Deserialize<DeclarativeArchiveSpec>("""
                {"count":{"offset":4,"width":4},"directoryOffset":8,"entries":{
                  "nameKind":"fixed","nameLength":16,"recordSize":24,
                  "offset":{"offset":16,"width":4},"storedLength":{"offset":20,"width":4}}}
                """, DataJson.Options)!;
            string file = Write(work, "fixed", MakeFixed([("dir\\one.bin", "one"u8.ToArray()), ("two.bin", "two"u8.ToArray())]));
            var rows = Read(file, Recipe(spec)).ToArray();
            Require(rows.Length == 2 && rows[0].Source == Path.GetFullPath(file) && rows[0].Name == "dir/one.bin" &&
                rows[0].ArchiveIndex == 0 && rows[1].Name == "two.bin" && Payload(rows[1]).AsSpan().SequenceEqual("two"u8),
                "Fixed records did not preserve the source, relative name, or payload.");
        });

        foreach (string nameKind in new[] { "length-prefixed", "null-terminated" })
            test("TASK-050 declarative reader uses big-endian tail or pointer directories with " + nameKind, () =>
            {
                bool tail = nameKind == "null-terminated";
                var name = DataJson.Japanese.GetBytes("音声.bin");
                byte[] header = new byte[12];
                "TBX1"u8.CopyTo(header);
                BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), 1);
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(6), 16);
                byte[] fields = new byte[10];
                BinaryPrimitives.WriteUInt64BigEndian(fields, 2);
                BinaryPrimitives.WriteUInt16BigEndian(fields.AsSpan(8), 4);
                byte[] directory = tail ? [..name, 0, ..fields] : [0, (byte)name.Length, ..name, ..fields];
                ApplyMask(directory, [0xe1, 0x39, 0x02]);
                byte[] payload = [0x0c, 0x1d, 0x6b, 0x08];
                var spec = new DeclarativeArchiveSpec
                {
                    ByteOrder = "big", Count = Field(4, 2), DirectoryOffsetFromEnd = tail ? directory.Length : null,
                    DirectoryOffsetField = tail ? null : Field(6, 4), DirectoryXorHex = "E13902", PayloadXorHex = "6B30",
                    PayloadOffsetBase = 10,
                    Entries = new() { NameKind = nameKind, NameEncoding = "shift-jis", NameLengthWidth = tail ? null : 2,
                        Offset = Field(0, 8), StoredLength = Field(8, 2) }
                };
                string file = Write(work, nameKind, [..header, ..payload, ..directory]);
                var row = Read(file, Recipe(spec)).Single();
                Require(row.Offset == 12 && row.Name == "音声.bin" && Payload(row).AsSpan().SequenceEqual("g-\08"u8),
                    "The directory origin, name encoding, byte order, or XOR phase was incorrect.");
            });

        foreach (string codec in new[] { "zlib", "deflate", "zstd", "lz4", "lz4-frame" })
            test("TASK-050 declarative reader decodes " + codec + " with XOR and checks the declared expanded length", () =>
            {
                byte[] expected = "hello world"u8.ToArray();
                byte[] packed = Compress(codec, expected);
                ApplyMask(packed, [0xb1]);
                var spec = CompressedSpec(codec == "lz4-frame" ? "lz4" : codec);
                byte[] fileBytes = MakeCompressed(packed, expected.Length);
                string file = Write(work, codec, fileBytes);
                var row = Read(file, Recipe(spec)).Single();
                Require(row.Length == packed.Length && row.Decoded?.AsSpan().SequenceEqual(expected) == true,
                    "The archive codec did not reproduce the known bytes.");
                BinaryPrimitives.WriteInt32LittleEndian(fileBytes.AsSpan(32), expected.Length - 1);
                string wrongSize = Write(work, codec + "-length", fileBytes);
                Reject(() => Read(wrongSize, Recipe(spec)).FirstOrDefault());
            });

        string[] invalidNames = ["../escaped.bin", "C:/drive.bin", "CON.txt", "file.bin:ads", "a//b.txt", ""];
        foreach (string invalidName in invalidNames)
            test("TASK-050 declarative reader rejects an unsafe later entry before yielding an earlier entry " + invalidName, () =>
            {
                string file = Write(work, "name-reject-" + Array.IndexOf(invalidNames, invalidName),
                    MakeFixed([("valid.bin", [1]), (invalidName, [2])]));
                Reject(() => Read(file, Recipe(FixedSpec())).FirstOrDefault());
            });

        test("TASK-050 declarative reader rejects a zero or excessive count and a later out-of-file range", () =>
        {
            byte[] bytes = MakeFixed([("valid.bin", [1]), ("bad.bin", [2])]);
            foreach (uint count in new[] { 0u, 200_001u, uint.MaxValue })
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), count);
                string badCount = Write(work, "count-" + count, bytes);
                Reject(() => Read(badCount, Recipe(FixedSpec())).FirstOrDefault());
            }
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), 2);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(48), uint.MaxValue);
            string badRange = Write(work, "range", bytes);
            Reject(() => Read(badRange, Recipe(FixedSpec())).FirstOrDefault());
            Reject(() => Read(badRange, Recipe(FixedSpec() with { PayloadOffsetBase = long.MaxValue })).FirstOrDefault());
        });

        test("TASK-050 declarative reader rejects data that expands past the size or ratio budget", () =>
        {
            var recipe = Recipe(CompressedSpec("zlib"));
            byte[] tiny = Compress("zlib", "hello world"u8.ToArray());
            ApplyMask(tiny, [0xb1]);
            string tooLarge = Write(work, "limit", MakeCompressed(tiny, 128 * 1024 * 1024 + 1));
            string tooDense = Write(work, "ratio", MakeCompressed(tiny, 32 * 1024 * 1024));
            Reject(() => Read(tooLarge, recipe).FirstOrDefault());
            Reject(() => Read(tooDense, recipe).FirstOrDefault());
            string later = Write(work, "truncated-zlib", MakeCompressed(tiny[..^1], 11));
            Reject(() => Read(later, recipe).FirstOrDefault());
        });

        test("TASK-050 declarative reader enforces magic independently of file extension and supports cancellation", () =>
        {
            byte[] bytes = MakeFixed([("known.bin", [1])]);
            string file = Write(work, "cancel", bytes);
            var recipe = Recipe(FixedSpec() with { DirectoryOffset = null });
            Require(Read(file, recipe).Single().Offset == 32, "The directory should start after the declared header fields.");
            Require(Read(file, recipe with { MagicHex = Convert.ToHexString(bytes.AsSpan(0, 16)) }).Single().Name == "known.bin",
                "An inferred match prefix that includes the directory changed the layout.");
            Reject(() => Read(file, recipe with { MagicHex = "41424344" }).FirstOrDefault());
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try { _ = Read(file, recipe, canceled.Token).FirstOrDefault(); }
            catch (OperationCanceledException) { return; }
            throw new InvalidOperationException("An already canceled read returned a directory entry.");
        });

        test("TASK-050 local native route preserves original source and composes bounded payload XOR", () =>
        {
            byte[] bytes = new byte[148];
            "PACK"u8.CopyTo(bytes);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 1);
            "hello.bin"u8.CopyTo(bytes.AsSpan(8));
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(136), 4);
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(140), 144);
            "data"u8.CopyTo(bytes.AsSpan(144));
            ApplyMask(bytes.AsSpan(144), [0x12, 0xe3]);
            string file = Write(work, "routed", bytes);
            var recipe = Routed("reader-plan", "advdx", "5041434B", "12E3");
            var row = Read(file, recipe).Single();
            Require(row.Source == Path.GetFullPath(file) && row.Offset == 144 && Payload(row).AsSpan().SequenceEqual("data"u8),
                "Native routing lost the original source coordinates or did not apply the configured XOR.");
            Reject(() => LocalEngineArchiveReader.Validate(recipe with { ReaderRoute = recipe.ReaderRoute! with { Tag = "skip" } }));
            Reject(() => LocalEngineArchiveReader.Validate(recipe with { ReaderRoute = recipe.ReaderRoute! with { Family = "shell" } }));
        });

        test("TASK-050 native legacy route parses the registered tag and denies a different source root", () =>
        {
            byte[] bytes = new byte[58];
            "yanepack"u8.CopyTo(bytes);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), 1);
            "entry.bin"u8.CopyTo(bytes.AsSpan(12));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(44), 52);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(48), 6);
            "legacy"u8.CopyTo(bytes.AsSpan(52));
            string file = Write(work, "routed-legacy", bytes);
            var recipe = Routed("legacy-archives", "DAT/yanepack", "79616E657061636B");
            var row = Read(file, recipe).Single();
            Require(row.Name == "entry.bin" && row.Offset == 52 && Payload(row).AsSpan().SequenceEqual("legacy"u8),
                "The legacy route did not preserve the entry range.");
            Reject(() => LocalEngineArchiveReader.Read(file, Path.Combine(work, "unrelated"), recipe, default).FirstOrDefault());
        });

        test("TASK-050 local ZIP route validates all file names before decoding", () =>
        {
            var recipe = Routed("catalog-archives", "ZIP", "504B0304");
            string file = Write(work, "routed-zip", MakeZip("nested/second.bin"));
            var rows = Read(file, recipe).ToArray();
            Require(rows.Length == 2 && rows[1].Source == Path.GetFullPath(file) && rows[1].Name == "nested/second.bin" &&
                rows[1].Decoded?.AsSpan().SequenceEqual("member"u8) == true,
                "The ZIP route lost the decoded member or source identity.");
            string badName = Write(work, "routed-zip-invalid", MakeZip("../invalid.bin"));
            Reject(() => Read(badName, recipe).FirstOrDefault());
            Reject(() => LocalEngineArchiveReader.Validate(Routed("catalog-archives", "ZIP", "504B0304", "AB")));
        });

        test("TASK-050 local samples keep a bounded payload budget without truncating full extraction", () =>
        {
            var files = Enumerable.Range(0, 21).Select(i => ($"file{i}.bin", new[] { (byte)i })).ToArray();
            var recipe = Recipe(FixedSpec());
            string file = Write(work, "sample-limit", MakeFixed(files));
            var sample = LocalEngineArchiveReader.ReadSample(file, work, recipe, default).ToArray();
            Require(sample.Length is > 0 and <= 16 && Read(file, recipe).Count() == files.Length,
                "A bounded sample affected the completeness of full extraction.");
        });
    }

    private static DeclarativeArchiveField Field(int offset, int width) => new() { Offset = offset, Width = width };

    private static DeclarativeArchiveSpec FixedSpec() => new()
    {
        Count = Field(4, 4), DirectoryOffset = 8,
        Entries = new() { NameKind = "fixed", NameLength = 16, RecordSize = 24, Offset = Field(16, 4), StoredLength = Field(20, 4) }
    };

    private static DeclarativeArchiveSpec CompressedSpec(string codec)
    {
        var spec = FixedSpec();
        return spec with { Compression = codec, PayloadXorHex = "B1",
            Entries = spec.Entries with { RecordSize = 28, ExpandedLength = Field(24, 4) } };
    }

    private static LocalEngineProposal Recipe(DeclarativeArchiveSpec spec) => new()
    {
        Name = "Fixture", EngineId = "task050-fixture", ExecutionKind = "declarative-archive",
        Extensions = [".tbx"], MagicHex = "54425831", DeclarativeSpec = spec
    };

    private static LocalEngineProposal Routed(string family, string tag, string magic, string? payloadXor = null) => new()
    {
        Name = "Native fixture", EngineId = "task050-native-fixture", ExecutionKind = "reader-route",
        Extensions = [".tbx"], MagicHex = magic, ReaderRoute = new() { Family = family, Tag = tag, PayloadXorHex = payloadXor }
    };

    private static IEnumerable<ResourceSlice> Read(string path, LocalEngineProposal recipe, CancellationToken token = default) =>
        LocalEngineArchiveReader.Read(path, Path.GetDirectoryName(path)!, recipe, token);

    private static byte[] MakeFixed((string Name, byte[] Data)[] entries)
    {
        byte[] result = new byte[8 + 24 * entries.Length + entries.Sum(e => e.Data.Length)];
        "TBX1"u8.CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), entries.Length);
        int dataOffset = 8 + 24 * entries.Length;
        for (int i = 0; i < entries.Length; i++)
        {
            int row = 8 + i * 24;
            Encoding.UTF8.GetBytes(entries[i].Name.AsSpan(), result.AsSpan(row, 16));
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(row + 16), dataOffset);
            BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(row + 20), entries[i].Data.Length);
            entries[i].Data.CopyTo(result.AsSpan(dataOffset));
            dataOffset += entries[i].Data.Length;
        }
        return result;
    }

    private static byte[] MakeCompressed(byte[] packed, int decodedLength)
    {
        var result = new byte[36 + packed.Length];
        "TBX1"u8.CopyTo(result);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), 1);
        "hello.bin"u8.CopyTo(result.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), 36);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(28), packed.Length);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(32), decodedLength);
        packed.CopyTo(result.AsSpan(36));
        return result;
    }

    private static byte[] MakeZip(string secondName)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in new[] { "first.bin", secondName })
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write("member"u8);
            }
        return bytes.ToArray();
    }

    private static byte[] Compress(string codec, byte[] body)
    {
        if (codec == "zstd")
        {
            using var zstd = new ZstdSharp.Compressor();
            return zstd.Wrap(body).ToArray();
        }
        if (codec == "lz4") return [(byte)(body.Length << 4), ..body];
        if (codec == "lz4-frame") return [0x04, 0x22, 0x4d, 0x18, 0x60, 0x40, 0x82, (byte)body.Length, 0, 0, 0x80, ..body, 0, 0, 0, 0];
        using var result = new MemoryStream();
        using (Stream zip = codec == "zlib" ? new ZLibStream(result, CompressionLevel.Optimal, true) :
            new DeflateStream(result, CompressionLevel.Optimal, true)) zip.Write(body);
        return result.ToArray();
    }

    private static void ApplyMask(Span<byte> body, byte[] key)
    {
        for (int i = 0; i < body.Length; i++) body[i] ^= key[i % key.Length];
    }

    private static byte[] Payload(ResourceSlice slice)
    {
        if (slice.Decoded is { } decoded) return decoded;
        using var source = File.OpenRead(slice.Source);
        source.Position = slice.Offset;
        var body = new byte[checked((int)slice.Length)];
        source.ReadExactly(body);
        ApplyMask(body, [slice.XorKey]);
        return body;
    }

    private static string Write(string work, string key, byte[] bytes)
    {
        Directory.CreateDirectory(work);
        string path = Path.Combine(work, key + ".tbx");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("An invalid archive or recipe was accepted.");
    }
}
