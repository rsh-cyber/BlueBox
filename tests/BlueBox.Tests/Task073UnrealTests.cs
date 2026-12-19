using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task073UnrealTests
{
    private const string PakTag = "PAK/UE";
    private const string AssetTag = "UEXP/UE";
    private const uint PakMagic = 0x5a6f12e1;

    internal static void Run(string work, Action<string, Action> test)
    {
        Directory.CreateDirectory(work);
        foreach (int layout in new[] { 1, 2, 3, 4, 5, 6, 7, 80, 8, 9, 10, 11 })
        {
            test($"TASK-073 Unreal PAK {LayoutLabel(layout)} reads its named index and payloads", () =>
            {
                byte[] stored = "stored"u8.ToArray();
                byte[] zipped = Enumerable.Range(0, 2800).Select(i => (byte)i).ToArray();
                byte[] gzipped = "gzip payload"u8.ToArray();
                var members = new[]
                {
                    new FixtureMember("plain.bin", stored),
                    new FixtureMember("音声.bin", zipped, 1, layout >= 3 ? 2048 : 0),
                    new FixtureMember("gzip.bin", gzipped, 2),
                };
                string path = Save(work, $"pak-{layout}.pak", Pak(layout, members));
                using var source = File.OpenRead(path);
                var (count, detail) = UnrealFormats.InspectDetail(source, path, PakTag, default);
                Require(count == 3 && detail.Contains(LayoutLabel(layout), StringComparison.Ordinal),
                    $"Wrong count or reported layout for {layout}: {detail}");
                var rows = CatalogArchives.Read(path, PakTag, default,
                    (_, name, issue) => throw new InvalidDataException($"{name}: {issue}"), work)
                    .ToDictionary(row => row.Name, Payload);
                foreach (var member in members)
                    Require(rows["Demo/Content/" + member.Name].SequenceEqual(member.Payload),
                        $"Payload differs in {layout}: {member.Name}");
            });
        }

        test("TASK-073 Unreal PAK reports a frozen, path-hash-only, or encrypted index", () =>
        {
            FixtureMember[] one = [new("ok.bin", [1])];
            RejectIndex(Save(work, "frozen.pak", Pak(9, one, frozen: true)), "Frozen");
            RejectIndex(Save(work, "hash-only.pak", Pak(10, one, omitDirectory: true)), "PathHash");
            RejectIndex(Save(work, "encrypted-index.pak", Pak(7, one, encryptedIndex: true)), "AES");
        });

        test("TASK-073 Unreal PAK refuses invalid footer and index extents and traversal", () =>
        {
            FixtureMember[] one = [new("ok.bin", [1])];
            byte[] footer = Pak(11, one);
            int magic = footer.Length - 204;
            BinaryPrimitives.WriteInt64LittleEndian(footer.AsSpan(magic + 8), long.MaxValue);
            RejectIndex(Save(work, "footer-range.pak", footer), "范围");
            byte[] badHash = Pak(2, one);
            badHash[^1] ^= 1;
            RejectIndex(Save(work, "index-hash.pak", badHash), "SHA-1");
            RejectIndex(Save(work, "bad-mount.pak", Pak(2, one, mount: "../../../../outside/")), "路径");
        });

        test("TASK-073 Unreal PAK reports restricted and damaged members while retaining valid members", () =>
        {
            string path = Save(work, "partial.pak", Pak(8, [
                new("ok.bin", [7, 5]),
                new("sealed.bin", [4, 5, 6], Flags: 1),
                new("oodle.bin", [1, 2, 3], Compression: 3),
                new("unknown.bin", [4], Compression: 4),
                new("outside.bin", [1, 2, 3], Compression: 1, BrokenRange: true),
                new("bad-zlib.bin", [8, 7], Compression: 1, BrokenTrailer: true),
                new("../escape.bin", [5]),
                new("deleted.bin", [], Flags: 2),
            ]));
            var rejected = new Dictionary<string, string>();
            var row = CatalogArchives.Read(path, PakTag, default,
                (_, name, issue) => rejected.Add(name, issue), work).Single();
            Require(row.Name == "Demo/Content/ok.bin" && Payload(row).SequenceEqual(new byte[] { 7, 5 }),
                "Failure in one member affected a valid neighbor.");
            Require(rejected.Count == 6 && rejected.Any(row => row.Key.EndsWith("sealed.bin") && row.Value.Contains("AES")) &&
                rejected.Any(row => row.Key.EndsWith("oodle.bin") && row.Value.Contains("Oodle")) &&
                rejected.Any(row => row.Key.EndsWith("unknown.bin") && row.Value.Contains("LZ4")) &&
                rejected.Any(row => row.Key.EndsWith("outside.bin") && row.Value.Contains("范围")) &&
                rejected.Any(row => row.Key.EndsWith("bad-zlib.bin") && row.Value.Contains("zlib")) &&
                rejected.Any(row => row.Key.EndsWith("escape.bin") && row.Value.Contains("路径")),
                "The six distinct member diagnostics were not reported.");
        });

        test("TASK-073 Unreal normal scan retains another PAK reader and extracts Unreal archive and split asset", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
            string path = Save(source, "inventory.pak", Pak(11, [new("report.csv", "id,name\n1,value\n"u8.ToArray())]));
            byte[] wave = Convert.FromHexString("524946462600000057415645666D74201000000001000100401F0000803E00000200100064617461020000000040");
            int mask = Encoding.ASCII.GetBytes("voice.wav").Sum(b => (int)b);
            using (var memory = new MemoryStream())
            {
                using var writer = new BinaryWriter(memory);
                writer.Write("NEKOPACK4S"u8);
                FString(writer, "voice.wav");
                writer.Write(32 ^ mask);
                writer.Write(wave.Length ^ mask);
                writer.Write(wave);
                Save(source, "neighbor.pak", memory.ToArray());
            }
            byte[] foreign = new byte[222];
            BinaryPrimitives.WriteUInt32LittleEndian(foreign.AsSpan(12), PakMagic);
            BinaryPrimitives.WriteInt32LittleEndian(foreign.AsSpan(16), 2);
            string falsePak = Save(source, "ordinary.pak", foreign);
            Save(source, "orphan.uexp", [8, 7]);
            string assetPath = Save(source, "Demo.uasset", Asset(-8, 522, 1004));
            byte[] exports = "split export bytes"u8.ToArray();
            Save(source, "Demo.uexp", exports);

            var scan = new GameScanner().Scan(source);
            var candidate = scan.Candidates.Single(game => game.PackageReaders.GetValueOrDefault(path) == PakTag);
            Require(candidate.PackageReaders.GetValueOrDefault(assetPath) == AssetTag &&
                !candidate.Packages.Any(package => Path.GetExtension(package).Equals(".uexp", StringComparison.OrdinalIgnoreCase)),
                "The asset and split export should be assigned to one canonical package.");
            Require(scan.Candidates.Any(game => game.PackageReaders.Values.Contains("NEKOPACK/4")),
                "Existing NEKOPACK reader lost its .pak route.");
            Require(!scan.Candidates.Any(game => game.PackageReaders.ContainsKey(falsePak)),
                "Unreal magic outside a valid footer position claimed a foreign .pak.");

            string output = Path.Combine(work, "output");
            var project = new ExtractionService().Extract(candidate, output, enableSemantic: false);
            var assets = project.Assets.ToDictionary(row => row.Name);
            Require(File.ReadAllText(assets["Demo/Content/report.csv"].RawPath) == "id,name\n1,value\n", "Wrong exported PAK member.");
            Require(File.ReadAllBytes(assets["Demo.uexp"].RawPath).SequenceEqual(exports), "Split export bytes were changed.");
            using var metadata = JsonDocument.Parse(File.ReadAllBytes(assets["Demo.uasset.metadata.json"].RawPath));
            Require(metadata.RootElement.GetProperty("fileVersionUE5").GetInt32() == 1004 &&
                    metadata.RootElement.GetProperty("nameCount").GetInt32() == 1,
                "Unexpected verified package metadata.");
        });

        test("TASK-073 Unreal asset rejects an invalid header size and recognizes an unpaired UE4 summary", () =>
        {
            byte[] bytes = Asset(-7, 0, 0);
            string valid = Save(work, "standalone.uasset", bytes);
            using (var source = File.OpenRead(valid))
                Require(UnrealFormats.Inspect(source, valid, AssetTag, default) == 1, "Standalone summary was not accepted.");
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), bytes.Length + 1);
            string invalid = Save(work, "short.uasset", bytes);
            using var invalidSource = File.OpenRead(invalid);
            try { UnrealFormats.Inspect(invalidSource, invalid, AssetTag, default); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("Out-of-range asset summary was accepted.");
        });

        test("TASK-073 Unreal asset retains metadata when its sidecar is empty", () =>
        {
            string path = Save(work, "empty-companion.uasset", Asset(-6, 522, 0));
            Save(work, "empty-companion.uexp", []);
            var notices = new List<string>();
            var row = CatalogArchives.Read(path, AssetTag, default,
                (_, name, error) => notices.Add(name + ": " + error), work).Single();
            using var metadata = JsonDocument.Parse(Payload(row));
            Require(metadata.RootElement.GetProperty("legacyVersion").GetInt32() == -6 &&
                notices.Single().Contains("empty-companion.uexp", StringComparison.Ordinal),
                "A bad companion should leave the valid package summary available.");
        });
    }

    private static byte[] Pak(int layout, FixtureMember[] members, bool frozen = false, bool omitDirectory = false,
        bool encryptedIndex = false, string mount = "../../../Demo/Content/")
    {
        int version = layout == 80 ? 8 : layout;
        using var file = new MemoryStream();
        using var body = new BinaryWriter(file);
        var table = new List<FixtureRecord>();
        foreach (var member in members)
        {
            byte[][] blocks;
            if (member.Compression is 1 or 2)
            {
                byte[][] plain = member.BlockSize > 0
                    ? member.Payload.Chunk(member.BlockSize).ToArray()
                    : [member.Payload];
                blocks = plain.Select(part => Compress(part, member.Compression == 2)).ToArray();
                if (member.BrokenTrailer) blocks[^1][^1] ^= 1;
            }
            else blocks = [member.Payload];

            int headerLength = (layout == 80 ? 45 : 48) + (version == 1 ? 8 : 0);
            if (version >= 3) headerLength += 5 + (member.Compression == 0 ? 0 : 4 + 16 * blocks.Length);
            var record = new FixtureRecord(member, file.Position, headerLength, blocks);
            table.Add(record);
            WriteRecord(body, record, layout, dataHeader: true);
            foreach (byte[] block in blocks)
            {
                body.Write(block);
                if ((member.Flags & 1) != 0) body.Write(new byte[(16 - block.Length % 16) % 16]);
            }
        }

        long indexAt = file.Position;
        byte[] namedDirectory = [];
        using var indexBytes = new MemoryStream();
        using var index = new BinaryWriter(indexBytes);
        FString(index, mount);
        index.Write(members.Length);
        if (version < 10)
        {
            foreach (var row in table)
            {
                FString(index, row.Member.Name, wide: row.Member.Name.Any(c => c > 127));
                WriteRecord(index, row, layout, dataHeader: false);
            }
        }
        else
        {
            using var encodedBytes = new MemoryStream();
            using var encoded = new BinaryWriter(encodedBytes);
            using var dirBytes = new MemoryStream();
            using var dir = new BinaryWriter(dirBytes);
            dir.Write(1);
            FString(dir, "/");
            dir.Write(members.Length);
            for (int i = 0; i < table.Count; i++)
            {
                var row = table[i];
                FString(dir, row.Member.Name, wide: row.Member.Name.Any(c => c > 127));
                if (i == 0)
                {
                    dir.Write(-1);
                    continue;
                }
                dir.Write((int)encodedBytes.Length);
                uint flags = 0xe0000000u | ((uint)row.Member.Compression << 23);
                if (row.Member.Compression != 0) flags |= (uint)row.Blocks.Length << 6;
                uint blockSize = (uint)(row.Member.BlockSize > 0 ? row.Member.BlockSize : row.Member.Payload.Length);
                bool extended = row.Member.Compression != 0 && (blockSize & 2047) != 0;
                if (row.Member.Compression != 0) flags |= extended ? 63 : blockSize >> 11;
                encoded.Write(flags);
                if (extended) encoded.Write(blockSize);
                encoded.Write((uint)row.Offset);
                encoded.Write(row.Member.Payload.Length);
                if (row.Member.Compression != 0)
                {
                    encoded.Write(row.StoredLength);
                    if (row.Blocks.Length > 1)
                        foreach (var block in row.Blocks) encoded.Write(block.Length);
                }
            }
            using var restBytes = new MemoryStream();
            using var rest = new BinaryWriter(restBytes);
            rest.Write((int)encodedBytes.Length);
            rest.Write(encodedBytes.ToArray());
            rest.Write(table.Count > 0 ? 1 : 0);
            if (table.Count > 0) WriteRecord(rest, table[0], layout, dataHeader: false);

            index.Write(0x0123456789abcdeful);
            index.Write(0); // No opaque path-hash table is needed by the named fixture.
            index.Write(omitDirectory ? 0 : 1);
            if (!omitDirectory)
            {
                namedDirectory = dirBytes.ToArray();
                index.Write(indexAt + indexBytes.Length + 36 + restBytes.Length);
                index.Write((long)namedDirectory.Length);
                index.Write(SHA1.HashData(namedDirectory));
            }
            index.Write(restBytes.ToArray());
        }
        byte[] rawIndex = indexBytes.ToArray();
        body.Write(rawIndex);
        body.Write(namedDirectory);

        if (version >= 7) body.Write(new byte[16]);
        if (version >= 4) body.Write((byte)(encryptedIndex ? 1 : 0));
        body.Write(PakMagic);
        body.Write(version);
        body.Write(indexAt);
        body.Write((long)rawIndex.Length);
        body.Write(SHA1.HashData(rawIndex));
        if (version == 9) body.Write((byte)(frozen ? 1 : 0));
        if (version >= 8)
            foreach (string method in (layout == 80 ? new[] { "Zlib", "Gzip", "Oodle", "LZ4" } : ["Zlib", "Gzip", "Oodle", "LZ4", ""]))
            {
                byte[] field = new byte[32];
                Encoding.ASCII.GetBytes(method).CopyTo(field, 0);
                body.Write(field);
            }
        return file.ToArray();
    }

    private static void WriteRecord(BinaryWriter output, FixtureRecord row, int layout, bool dataHeader)
    {
        int version = layout == 80 ? 8 : layout;
        output.Write(dataHeader ? 0L : row.Offset);
        output.Write((long)row.StoredLength);
        output.Write((long)row.Member.Payload.Length);
        if (layout == 80) output.Write((byte)row.Member.Compression);
        else output.Write(row.Member.Compression);
        if (version == 1) output.Write(123L);
        output.Write(new byte[20]);
        if (version < 3) return;
        if (row.Member.Compression != 0)
        {
            output.Write(row.Blocks.Length);
            long start = row.HeaderLength + (version < 5 ? row.Offset : 0);
            if (row.Member.BrokenRange) start += 999_999;
            foreach (var block in row.Blocks)
            {
                output.Write(start);
                output.Write(start + block.Length);
                start += block.Length;
            }
        }
        output.Write(row.Member.Flags);
        output.Write(row.Member.Compression == 0 ? 0 : row.Member.BlockSize > 0 ? row.Member.BlockSize : row.Member.Payload.Length);
    }

    private static byte[] Asset(int legacy, int version4, int version5)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        writer.Write(0x9e2a83c1u);
        writer.Write(legacy);
        writer.Write(0);
        writer.Write(version4);
        if (legacy <= -8) writer.Write(version5);
        writer.Write(0);
        writer.Write(0); // No custom versions.
        writer.Write(128);
        FString(writer, "None");
        writer.Write(0x80000000u);
        writer.Write(1);
        writer.Write(72);
        bytes.Position = 72;
        FString(writer, "Demo");
        bytes.SetLength(128);
        return bytes.ToArray();
    }

    private static byte[] Compress(byte[] value, bool gzip)
    {
        using var output = new MemoryStream();
        using (Stream codec = gzip
            ? new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)
            : new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
            codec.Write(value);
        return output.ToArray();
    }

    private static void FString(BinaryWriter writer, string value, bool wide = false)
    {
        byte[] bytes = (wide ? Encoding.Unicode : Encoding.UTF8).GetBytes(value + "\0");
        writer.Write(wide ? -bytes.Length / 2 : bytes.Length);
        writer.Write(bytes);
    }

    private static string LayoutLabel(int layout) => layout == 80 ? "v8A" : layout == 8 ? "v8B" : $"v{layout}";

    private static void RejectIndex(string path, string reason)
    {
        using var stream = File.OpenRead(path);
        try { UnrealFormats.Inspect(stream, path, PakTag, default); }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException)
        {
            Require(error.Message.Contains(reason, StringComparison.OrdinalIgnoreCase), $"Wrong reason: {error.Message}");
            return;
        }
        throw new InvalidOperationException("Invalid or unsupported index was accepted.");
    }

    private static byte[] Payload(ResourceSlice row)
    {
        if (row.Decoded is { } decoded) return decoded;
        using var stream = row.OpenPayload?.Invoke() ?? File.OpenRead(row.Source);
        if (row.OpenPayload == null) stream.Position = row.Offset;
        byte[] result = new byte[checked((int)row.Length)];
        stream.ReadExactly(result);
        return result;
    }

    private static string Save(string folder, string file, byte[] bytes)
    {
        string path = Path.Combine(folder, file);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed record FixtureMember(string Name, byte[] Payload, int Compression = 0, int BlockSize = 0, byte Flags = 0,
        bool BrokenRange = false, bool BrokenTrailer = false);
    private sealed record FixtureRecord(FixtureMember Member, long Offset, int HeaderLength, byte[][] Blocks)
    {
        public int StoredLength => Blocks.Sum(block => block.Length);
    }
}
