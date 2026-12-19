using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task071FormatsBTests
{
    private static readonly byte[] Payload = "fixture bytes"u8.ToArray();
    private static readonly byte[] SgbZipKey = Convert.FromHexString("4809149A30A954E100080E09143C4246");
    private static readonly byte[] RbZipKey = Convert.FromHexString("00080E09143C42464809149A30A954E1");
    private static readonly byte[] MemberKey = Convert.FromHexString("000E081E183712004887460B9C68A84B");

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task071-formats-b")).FullName;
        test("TASK-071 Solfa SEC4 exports metadata with decoded CP932 pointers and rejects out-of-bounds arrays", () =>
        {
            const string className = "背景画像";
            byte[] name = Encoding.GetEncoding(932).GetBytes(className);
            byte[] data = new byte[0x78 + name.Length + 2];
            "SEC4"u8.CopyTo(data);
            Put(data, 4, 0x57e42);
            Put(data, 12, 1);
            Put(data, 16, 1);
            Put(data, 72, 1);
            Put(data, 84, name.Length + 2);
            Put(data, 92, 0x6c);
            Put(data, 104, 0x78);
            Put(data, 0x6c, 41);
            Put(data, 0x74, 1);
            name.CopyTo(data, 0x79);
            string path = Save(work, "index.sec4", data);
            using var metadata = JsonDocument.Parse(Bytes(Archive(path, "SEC4", 1).Single()));
            var json = metadata.RootElement;
            Require(json.GetProperty("ClassName").GetString() == className &&
                json.GetProperty("Array1")[0].GetProperty("PointsToString").GetString() == className &&
                json.GetProperty("DataBlobStrings")[0].GetProperty("Value").GetString() == className,
                "SEC4 lost a referenced string.");
            Put(data, 72, int.MaxValue);
            File.WriteAllBytes(path, data);
            RejectArchive(path, "SEC4");
        });

        test("TASK-071 Solfa SGF decodes standalone RGB and archive-compressed BGRA frames", () =>
        {
            byte[] image = SgfFrame(compressed: false);
            string raw = Save(work, "standalone.sgf", image);
            CheckImage(raw, "SGF/SOLFA", [3, 17, 29, 255, 5, 7, 11, 255]);

            byte[] packed = SgfFrame(compressed: true);
            CheckImage(Save(work, "standalone-compressed.sgf", packed), "SGF/SOLFA", [31, 23, 17, 11, 37, 41, 43, 47]);
            byte[] archive = new byte[16 + image.Length + packed.Length];
            "SGF0"u8.CopyTo(archive);
            Put(archive, 4, 2);
            Put(archive, 12, image.Length);
            image.CopyTo(archive, 16);
            packed.CopyTo(archive, 16 + image.Length);
            string path = Save(work, "frames.sgf", archive);
            var frames = Archive(path, "SGF/SAS", 2);
            Require(Bytes(frames[0]).SequenceEqual(image), "SGF stored image bytes changed.");
            string second = Save(work, "second-frame.sgf", Bytes(frames[1]));
            CheckImage(second, "SGF/SOLFA", [31, 23, 17, 11, 37, 41, 43, 47]);
            Put(archive, 12, int.MaxValue);
            File.WriteAllBytes(path, archive);
            RejectArchive(path, "SGF/SAS");

            string corrupt = Save(work, "damaged-frame.sgf", image[..^1]);
            Reject(() => AgentDecoder.Decode(corrupt, corrupt + ".png", "legacy:SGF/SOLFA", default));
        });

        test("TASK-071 Zenos recovers the fixed-width index and checks LZSS output and bounds", () =>
        {
            byte[] body = "Data"u8.ToArray();
            byte[] data = new byte[32 + body.Length + 1];
            Put(data, 0, 1);
            "a.bin"u8.CopyTo(data.AsSpan(4));
            Put(data, 20, body.Length);
            Put(data, 24, body.Length + 1);
            Put(data, 28, 32);
            byte[] key = "PQRW"u8.ToArray();
            for (int i = 0; i < 28; i++) data[4 + i] = unchecked((byte)(data[4 + i] - key[i % key.Length]));
            data[32] = 15;
            body.CopyTo(data, 33);
            string path = Save(work, "zenos.arc", data);
            var row = Archive(path, "ARC/ZENOS", 1).Single();
            Require(row.Name == "a.bin" && Bytes(row).SequenceEqual(body), "Zenos changed the index or member bytes.");
            File.WriteAllBytes(path, data[..^1]);
            RejectArchive(path, "ARC/ZENOS");
        });

        test("TASK-071 ZeroNovel ARCH restores stored and zlib members and rejects traversal", () =>
        {
            string path = Save(work, "zeronovel.arch", ZeroNovel("rows/plain.dat"));
            var rows = Archive(path, "ARCH", 2);
            Require(rows.Select(row => row.Name).SequenceEqual(["rows/plain.dat", "packed.txt"]) &&
                rows.All(row => Bytes(row).SequenceEqual(Payload)), "ARCH changed a name or member.");
            File.WriteAllBytes(path, ZeroNovel("../escape.dat"));
            RejectArchive(path, "ARCH");
        });

        test("TASK-071 PlanTech PAC extracts the embedded BMP and decodes its native row order", () =>
        {
            byte[] data = PlanTech();
            string path = Save(work, "plantech.pac", data);
            var row = Archive(path, "PAC/PLANTECH", 1).Single();
            Require(row.Name.Equals("plantech.bmp", StringComparison.OrdinalIgnoreCase) && Bytes(row).SequenceEqual(data[8..]),
                "PAC changed its embedded BMP bytes.");
            Require(WrappedPictures.Candidate(data.AsSpan(8), ".bmp", data.Length - 8) == "BMP",
                "An ordinary BMP was claimed by the PAC wrapper.");
            CheckImage(path, "PAC/PLANTECH/IMAGE", [10, 20, 30, 255, 40, 50, 60, 255], 1, 2);
            Put(data, 4, data.Length);
            File.WriteAllBytes(path, data);
            RejectArchive(path, "PAC/PLANTECH");
            Reject(() => AgentDecoder.Decode(path, path + ".png", "legacy:PAC/PLANTECH/IMAGE", default));
        });

        test("TASK-071 Bakin RBPACK reads both ZIP key variants and appended compressed members", () =>
        {
            string path = Save(work, "bakin.rbpack", RbPack("assets/test.txt", "tail.txt"));
            var rows = Archive(path, "RBPACK", 3);
            Require(rows.Select(row => row.Name).SequenceEqual(["assets/test.txt", "core.cg", "tail.txt"]) &&
                rows.All(row => Bytes(row).SequenceEqual(Payload)), "RBPACK changed names or payload bytes.");
            File.WriteAllBytes(path, RbPack("assets/test.txt", "../escape.txt"));
            RejectArchive(path, "RBPACK");
            byte[] bad = RbPack("assets/test.txt", "good.txt");
            bad[24] ^= 1;
            File.WriteAllBytes(path, bad);
            RejectArchive(path, "RBPACK");
        });

        test("TASK-071 SGBPACK unwraps ZIP and member masking and rejects unsafe member paths", () =>
        {
            string path = Save(work, "builder.sgbpack", SgbPack("nested/member.txt"));
            var row = Archive(path, "SGBPACK", 1).Single();
            Require(row.Name == "nested/member.txt" && Bytes(row).SequenceEqual(Payload),
                "SGBPACK lost its member or second byte transform.");
            string zip64 = Save(work, "builder-zip64.sgbpack", SgbPack("nested/zip64.txt", zip64: true));
            var extended = Archive(zip64, "SGBPACK", 1).Single();
            Require(extended.Name == "nested/zip64.txt" && Bytes(extended).SequenceEqual(Payload),
                "SGBPACK lost an entry with ZIP64 directory offsets.");
            File.WriteAllBytes(path, SgbPack("nested/../../escape.txt"));
            RejectArchive(path, "SGBPACK");
        });

        test("TASK-071 TAD finds sequential image payloads and rejects unknown separators and oversized entries", () =>
        {
            byte[] pixels = [55, 17, 87, 255];
            byte[] png = PgdPng.Encode(new PgdRaster { Width = 1, Height = 1, Bgra = pixels }, default);
            byte[] data = [.. Encoding.ASCII.GetBytes(FormattableString.Invariant($"2 q{png.Length} q{Payload.Length} q")), .. png, .. Payload];
            string path = Save(work, "frames.tad", data);
            var rows = Archive(path, "TAD", 2);
            Require(rows[0].Name == "0000.png" && Bytes(rows[0]).SequenceEqual(png) && rows[1].Name == "0001.dat" &&
                Bytes(rows[1]).SequenceEqual(Payload), "TAD did not keep the member bytes and extensions.");
            data[2] = (byte)'x';
            File.WriteAllBytes(path, data);
            RejectArchive(path, "TAD");
            File.WriteAllBytes(path, [.. "1 q4294967295 q"u8, .. png]);
            RejectArchive(path, "TAD");
        });

        test("TASK-071 Crowd ANIM decrypts CP932 text across rolling key blocks and rejects invalid text offsets", () =>
        {
            const string content = "春奈「はじめまして。」\r\n窓から風が吹いた。";
            byte[] data = Convert.FromHexString(
                "000000011112131415161718191A1B1C1D1E1F201112131475161718191A1B1C1D1E1F20" +
                "111213161E1617181E1A1B1C1D1E1F20111213181E1617181E1A1B1C1D1E1F201112131A" +
                "1E1617181E1A1B1C1D1E1F201112131C1E1617181E1A1B1C1D1E1F201112131E1E161718" +
                "1E1A1B1C1D1E1F209E6680FE9F6395D59CAC99C39FC29D9593E192629F5B1A3C8F91B5B5" +
                "9FF98AB7938FDAA1C88FBF8BAC58");
            string source = Directory.CreateDirectory(Path.Combine(work, "crowd")).FullName;
            string path = Save(source, "scenario.dat", data);
            Require(ScriptPayloads.Candidate(data.AsSpan(0, 36), Path.GetFileName(path), data.Length) == "DAT/ANIM",
                "ANIM probe did not match.");
            var decoded = ScriptPayloads.Decode(path, Path.GetFileName(path), "DAT/ANIM", default);
            Require(decoded.Extension == ".txt" && Encoding.UTF8.GetString(decoded.Data) == content,
                "ANIM changed CP932 dialogue or narration.");
            var candidate = new GameScanner().Scan(source).Candidates.Single(game => game.EngineId == "catalog-archives");
            var project = new ExtractionService().Extract(candidate, Path.Combine(work, "crowd-project"), enableSemantic: false);
            var script = project.Assets.Single(asset => asset.Name == "scenario.dat");
            Require(script.Kind == "script" && File.ReadAllText(script.PreviewPath) == content &&
                File.ReadAllBytes(script.RawPath).SequenceEqual(data),
                "The normal ANIM extraction did not publish readable dialogue alongside its original.");
            data[27] = 0x7f;
            File.WriteAllBytes(path, data);
            Reject(() => ScriptPayloads.Decode(path, Path.GetFileName(path), "DAT/ANIM", default));
        });
    }

    private static byte[] SgfFrame(bool compressed)
    {
        byte[] pixels = compressed ? [31, 23, 17, 11, 37, 41, 43, 47] : [29, 17, 3, 11, 7, 5];
        byte[] body = compressed ? [255, 0, .. pixels] : pixels;
        byte[] image = new byte[48 + body.Length];
        image[0] = compressed ? (byte)2 : (byte)0;
        Put(image, 8, pixels.Length);
        Put(image, 28, 2);
        Put(image, 32, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(36), compressed ? (ushort)6 : (ushort)1);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(38), compressed ? (ushort)4 : (ushort)3);
        Put(image, 40, pixels.Length);
        body.CopyTo(image, 48);
        return image;
    }

    private static byte[] ZeroNovel(string name)
    {
        byte[] compressed = Zlib(Payload);
        const int firstData = 64 + 2 * 0x124;
        byte[] data = new byte[firstData + Payload.Length + compressed.Length];
        "ARCH"u8.CopyTo(data);
        Put(data, 4, 1);
        Put(data, 8, 2);
        Put(data, 12, 64);
        Row(64, name, firstData, Payload, false);
        Row(64 + 0x124, "packed.txt", firstData + Payload.Length, compressed, true);
        return data;

        void Row(int row, string member, int offset, byte[] stored, bool packed)
        {
            Encoding.UTF8.GetBytes(member, data.AsSpan(row));
            Put(data, row + 0x104, offset);
            Put(data, row + 0x108, Payload.Length);
            Put(data, row + 0x10c, stored.Length);
            data[row + 0x120] = packed ? (byte)1 : (byte)0;
            stored.CopyTo(data, offset);
        }
    }

    private static byte[] PlanTech()
    {
        byte[] data = new byte[70];
        Put(data, 4, data.Length - 8);
        "BM"u8.CopyTo(data.AsSpan(8));
        Put(data, 10, data.Length - 8);
        Put(data, 18, 54);
        Put(data, 22, 40);
        Put(data, 26, 1);
        Put(data, 30, 2);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(34), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(36), 24);
        Put(data, 42, 8);
        new byte[] {10, 20, 30, 0, 40, 50, 60, 0}.CopyTo(data, 62);
        return data;
    }

    private static byte[] RbPack(string mainName, string tailName)
    {
        byte[] zip = Zip((mainName, MemberKey), ("core.cg", RbZipKey));
        byte[] tail = Zlib(AddKey(Payload, MemberKey));
        byte[] name = Encoding.UTF8.GetBytes(tailName);
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        writer.Write("BKNPAK"u8);
        writer.Write((ushort)1);
        long totalPrefix = 1 + 1 + 4 + 1 + 16 + 8 + zip.Length - 8;
        writer.Write(totalPrefix);
        writer.Write((byte)1);
        writer.Write((byte)0);
        writer.Write(17U);
        writer.Write((byte)16);
        byte[] version = new byte[4];
        Put(version, 0, 17 + 0x9dd);
        writer.Write(MD5.HashData(version));
        writer.Write((long)zip.Length);
        writer.Write(AddKey(zip.AsSpan(8), RbZipKey, (int)output.Position));
        writer.Write(1U);
        writer.Write((byte)name.Length);
        writer.Write(AddKey(name, MemberKey, (int)output.Position));
        writer.Write((long)tail.Length);
        writer.Write((long)Payload.Length);
        writer.Write(tail);
        return output.ToArray();
    }

    private static byte[] SgbPack(string name, bool zip64 = false)
    {
        byte[] zip = Zip((name, MemberKey));
        if (zip64) zip = ToZip64(zip);
        return [.. "SGBDAT\0\0"u8, .. AddKey(zip.AsSpan(8), SgbZipKey)];
    }

    private static byte[] ToZip64(byte[] zip)
    {
        int footerAt = zip.Length - 22;
        int entryAt = BinaryPrimitives.ReadInt32LittleEndian(zip.AsSpan(footerAt + 16));
        byte[] entry = zip[entryAt..footerAt];
        int packed = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(20));
        int unpacked = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(24));
        int offset = BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(42));
        Put(entry, 20, -1);
        Put(entry, 24, -1);
        Put(entry, 42, -1);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(30), 28);

        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        writer.Write(zip.AsSpan(0, entryAt));
        writer.Write(entry);
        writer.Write((ushort)1);
        writer.Write((ushort)24);
        writer.Write((long)unpacked);
        writer.Write((long)packed);
        writer.Write((long)offset);
        long zip64At = bytes.Position;
        writer.Write("PK\x06\x06"u8);
        writer.Write(44L);
        writer.Write((ushort)45);
        writer.Write((ushort)45);
        writer.Write(0L);
        writer.Write(1L);
        writer.Write(1L);
        writer.Write(zip64At - entryAt);
        writer.Write((long)entryAt);
        writer.Write("PK\x06\x07"u8);
        writer.Write(0U);
        writer.Write(zip64At);
        writer.Write(1U);
        writer.Write("PK\x05\x06"u8);
        writer.Write(0U);
        writer.Write(ushort.MaxValue);
        writer.Write(ushort.MaxValue);
        writer.Write(uint.MaxValue);
        writer.Write(uint.MaxValue);
        writer.Write((ushort)0);
        return bytes.ToArray();
    }

    private static byte[] Zip(params (string Name, byte[] Key)[] members)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var member in members)
            {
                using var entry = zip.CreateEntry(member.Name, CompressionLevel.Optimal).Open();
                entry.Write(AddKey(Payload, member.Key));
            }
        }
        return output.ToArray();
    }

    private static byte[] AddKey(ReadOnlySpan<byte> data, byte[] key, int phase = 0)
    {
        byte[] encoded = new byte[data.Length];
        for (int i = 0; i < data.Length; i++) encoded[i] = unchecked((byte)(data[i] + key[(i + phase) % key.Length]));
        return encoded;
    }

    private static byte[] Zlib(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zip = new ZLibStream(output, CompressionMode.Compress, leaveOpen: true)) zip.Write(data);
        return output.ToArray();
    }

    private static ResourceSlice[] Archive(string path, string tag, int count)
    {
        byte[] prefix = File.ReadAllBytes(path);
        var file = new ScanFile { Path = path, Length = prefix.LongLength };
        Require(LegacyArchives.Candidates(prefix.AsSpan(0, Math.Min(prefix.Length, 96)), file).Contains(tag),
            "Archive detection did not match " + tag);
        using (var source = File.OpenRead(path))
            Require(LegacyArchives.Inspect(source, tag, default, file.Directory) == count, "Wrong member count for " + tag);
        return CatalogArchives.Read(path, tag, default, (_, name, error) =>
            throw new InvalidOperationException($"Archive member {name} rejected: {error}"), file.Directory).ToArray();
    }

    private static void CheckImage(string path, string tag, byte[] pixels, int width = 2, int height = 1)
    {
        string destination = path + ".png";
        var result = AgentDecoder.Decode(path, destination, "auto", default);
        Require(JsonSerializer.SerializeToElement(result.Data).GetProperty("format").GetString() == "legacy:" + tag,
            "Image recognition did not match " + tag);
        var raster = WrappedPictures.DecodePngPixels(File.ReadAllBytes(destination), default);
        Require(raster.Width == width && raster.Height == height && raster.Bgra.SequenceEqual(pixels),
            "Image pixels or dimensions changed for " + tag);
    }

    private static void RejectArchive(string path, string tag)
    {
        using var source = File.OpenRead(path);
        Reject(() => LegacyArchives.Inspect(source, tag, default, Path.GetDirectoryName(path)!));
    }

    private static void Reject(Action read)
    {
        try { read(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Malformed fixture was accepted.");
    }

    private static byte[] Bytes(ResourceSlice slice)
    {
        if (slice.Decoded is { } decoded) return decoded;
        byte[] bytes = new byte[checked((int)slice.Length)];
        using var input = slice.OpenPayload?.Invoke() ?? File.OpenRead(slice.Source);
        if (slice.OpenPayload == null) input.Position = slice.Offset;
        input.ReadExactly(bytes);
        return bytes;
    }

    private static string Save(string work, string name, byte[] bytes)
    {
        string path = Path.Combine(work, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void Put(byte[] data, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), value);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
