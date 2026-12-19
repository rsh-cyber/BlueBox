using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task071FormatsATests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task071-formats-a")).FullName;
        test("TASK-071 AliceSoft FLAT extracts padded media and an inflated LIBL entry", () =>
        {
            byte[] packed;
            using (var destination = new MemoryStream())
            {
                using (var zlib = new ZLibStream(destination, CompressionMode.Compress, leaveOpen: true))
                    zlib.Write("Test compressed data"u8);
                packed = destination.ToArray();
            }
            byte[] png = PixelPng();
            byte[] fixture = Write(writer =>
            {
                Section(writer, "ELNA", []);
                Section(writer, "FLAT", []);
                Section(writer, "MTLC", []);
                Section(writer, "LIBL", Write(library =>
                {
                    library.Write(2);
                    library.Write(0);
                    library.Write(2);
                    library.Write(4 + png.Length);
                    library.Write(0x10203040);
                    library.Write(png);
                    Align(library);
                    library.Write(0);
                    library.Write(5);
                    library.Write(4 + packed.Length);
                    library.Write(20);
                    library.Write(packed);
                    Align(library);
                }));
            });
            string path = Save(work, "flat", "library.flat", fixture);
            var rows = ReadArchive(path, "FLAT", 2);
            Require(rows[0].Name == "LIBL_000.png" && Bytes(rows[0]).SequenceEqual(png), "FLAT image front padding was not removed.");
            Require(rows[1].Name == "LIBL_001.dat" && Bytes(rows[1]).AsSpan().SequenceEqual("Test compressed data"u8),
                "FLAT type 5 payload did not inflate to the original bytes.");
            File.WriteAllBytes(path, fixture[..^1]);
            RejectArchive(path, "FLAT");
        });

        test("TASK-071 Elf HED reads the paired BIN and rejects a traversal name", () =>
        {
            string path = Save(work, "hed", "cg.bin", "picture bytes"u8.ToArray());
            string directory = Path.GetDirectoryName(path)!;
            File.WriteAllBytes(Path.Combine(directory, "cg.pak"), Write(writer =>
            {
                writer.Write("hed\0"u8);
                writer.Write(1);
                writer.Write(0);
                writer.Write(13);
            }));
            string map = Path.Combine(directory, "avking.map");
            File.WriteAllText(map, "//BG FILES = 1\npicture.hiz\n");
            var row = ReadArchive(path, "BIN/HED", 1).Single();
            Require(row.Name == "picture.hiz" && Bytes(row).AsSpan().SequenceEqual("picture bytes"u8), "HED paired package returned the wrong row.");
            string alternateIndex = Path.Combine(directory, "cg.hed");
            File.Move(Path.Combine(directory, "cg.pak"), alternateIndex, overwrite: true);
            Require(Bytes(ReadArchive(path, "BIN/HED", 1).Single()).SequenceEqual(Bytes(row)), "HED alias did not select the authentic sidecar.");
            RejectLinkedCompanion(path, "BIN/HED");
            File.WriteAllText(map, "//BG FILES = 1\n../picture.hiz\n");
            RejectArchive(path, "BIN/HED");
        });

        test("TASK-071 Elf HIP splits both entries and preserves the HIZ raster", () =>
        {
            byte[] hiz = new byte[81];
            "hiz\0"u8.CopyTo(hiz);
            Put(hiz, 4, 100);
            Put(hiz, 8, 1 ^ unchecked((int)0xaa5a5a5a));
            Put(hiz, 12, 1 ^ unchecked((int)0xac9326af));
            Put(hiz, 20, 4 ^ 0x19739d6a);
            new byte[] { 0x0f, 3, 17, 29, 255 }.CopyTo(hiz, 76);
            byte[] anm = "anm\0test"u8.ToArray();
            byte[] hip = new byte[24 + hiz.Length + anm.Length];
            "hip\0"u8.CopyTo(hip);
            Put(hip, 12, 24);
            Put(hip, 16, 24 + hiz.Length);
            hiz.CopyTo(hip, 24);
            anm.CopyTo(hip, 24 + hiz.Length);
            string path = Save(work, "hip", "hero.hip", hip);
            var rows = ReadArchive(path, "HIP/ARC", 2);
            Require(rows[0].Name == "hero_00.hiz" && Bytes(rows[0]).SequenceEqual(hiz) &&
                rows[1].Name == "hero_01.anm" && Bytes(rows[1]).SequenceEqual(anm), "HIP members did not retain their original ranges.");
            PictureEquals(LegacyPictures.DecodeStandalone(hip, "HIP", "hero.hip", default), 1, 1, [3, 17, 29, 255]);
            Put(hip, 16, hip.Length + 1);
            File.WriteAllBytes(path, hip);
            RejectArchive(path, "HIP/ARC");
        });

        test("TASK-071 Minori FAR unwraps its sector-padded BIP payload", () =>
        {
            byte[] archive = new byte[4096];
            "FaV2"u8.CopyTo(archive);
            Put(archive, 4, 3);
            Put(archive, 16, 1);
            Put(archive, 20, 1);
            "LZSS"u8.CopyTo(archive.AsSpan(2048));
            Put(archive, 2056, 7);
            "BIPDATA"u8.CopyTo(archive.AsSpan(2060));
            string path = Save(work, "far", "media.far", archive);
            var row = ReadArchive(path, "FAR/DC", 1).Single();
            Require(row.Name == "media00000.bip" && Bytes(row).AsSpan().SequenceEqual("BIPDATA"u8),
                "FAR sector wrapper bytes were included in the BIP.");
            Put(archive, 2056, 2048);
            File.WriteAllBytes(path, archive);
            RejectArchive(path, "FAR/DC");
        });

        test("TASK-071 Qlie DPNG exposes a tile plus its coordinates and still decodes the canvas", () =>
        {
            byte[] png = PixelPng();
            byte[] data = Write(writer =>
            {
                writer.Write("DPNG"u8);
                writer.Write(1);
                writer.Write(1);
                writer.Write(2);
                writer.Write(1);
                writer.Write(1);
                writer.Write(0);
                writer.Write(1);
                writer.Write(1);
                writer.Write(png.Length);
                writer.Write(0L);
                writer.Write(png);
            });
            string path = Save(work, "dpng", "layer.dpng", data);
            var rows = ReadArchive(path, "DPNG/ARC", 2);
            var tile = rows.Single(row => row.Name == "tile_0000_1_0.png");
            Require(Bytes(tile).SequenceEqual(png) && tile.X == 1 && tile.W == 1, "DPNG tile offsets or contents changed.");
            using var meta = JsonDocument.Parse(Bytes(rows.Single(row => row.Name == ".dpngmetadata")));
            Require(meta.RootElement.GetProperty("CanvasWidth").GetInt32() == 2 &&
                meta.RootElement.GetProperty("Entries")[0].GetProperty("PosX").GetInt32() == 1, "DPNG canvas or tile metadata is missing.");
            Identify(Save(work, "dpng-composite", "layer.png", data), "DPNG", 1);
            PictureEquals(LegacyPictures.DecodeStandalone(data, "DPNG", "layer.png", default), 2, 1,
                [0, 0, 0, 0, 3, 17, 29, 255]);
            Put(data, 20, 2);
            File.WriteAllBytes(path, data);
            RejectArchive(path, "DPNG/ARC");
        });

        test("TASK-071 NekoNyan Sprite DAT streams decrypted data and rejects traversal", () =>
        {
            var file = new byte[1062];
            Put(file, 0xd4, 1);
            Convert.FromHexString("6E561456545694565F4933D640529456").CopyTo(file, 1024);
            Convert.FromHexString("FAEDE8B3F3F4F9B4F8EDF496").CopyTo(file, 1040);
            Convert.FromHexString("D7E6E68DE8F1849225A2").CopyTo(file, 1052);
            string path = Save(work, "neko", "sprite.dat", file);
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "app.info"), "Sprite sample\nAokana\n");
            var entry = ReadArchive(path, "NEKO/SPR", 1).Single();
            Require(entry.Name == "dir/one.bin" && entry.OpenPayload != null &&
                Bytes(entry).AsSpan().SequenceEqual("sprite DAT"u8), "NekoNyan DAT did not decrypt the named payload.");
            using (var input = entry.OpenPayload!())
            {
                Span<byte> first = stackalloc byte[3], remainder = stackalloc byte[7];
                input.ReadExactly(first);
                input.ReadExactly(remainder);
                Require(first.SequenceEqual("spr"u8) && remainder.SequenceEqual("ite DAT"u8), "NekoNyan cipher restarted across reads.");
            }
            RejectLinkedCompanion(path, "NEKO/SPR");
            Convert.FromHexString("B4B4B3F9ECEDF2B4F8EDF496").CopyTo(file, 1040);
            File.WriteAllBytes(path, file);
            RejectArchive(path, "NEKO/SPR");
        });

        test("TASK-071 Elf GPX restores indexed colors in both scan directions", () =>
        {
            byte[] body = new byte[718 + 3];
            body[10] = 29;
            body[11] = 17;
            body[12] = 3;
            new byte[] { 0x85, 0x21, 0x00 }.CopyTo(body, 718);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), 3);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6), 1);
            Identify(Save(work, "gpx", "elf.gpx", body), "GPX", 1);
            PictureEquals(LegacyPictures.DecodeStandalone(body, "GPX", "elf.gpx", default), 3, 1,
                [3, 17, 29, 255, 3, 17, 29, 255, 3, 17, 29, 255]);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(6), 3);
            BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(8), 1);
            PictureEquals(LegacyPictures.DecodeStandalone(body, "GPX", "elf.gpx", default), 1, 3,
                [3, 17, 29, 255, 3, 17, 29, 255, 3, 17, 29, 255]);
            Reject(() => LegacyPictures.DecodeStandalone(body[..^1], "GPX", "elf.gpx", default));
        });

        test("TASK-071 Softpal EPEG restores base and differential frames with the embedded track", () =>
        {
            byte[] data = new byte[1494];
            "EPEG"u8.CopyTo(data);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), 8);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), 8);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(16), 2);
            Put(data, 20, 25000);
            Put(data, 28, 2);
            Put(data, 36, 72);
            Put(data, 44, 178);
            Put(data, 56, -1);
            Put(data, 64, 4);
            Put(data, 68, 4);
            Put(data, 72, 96);
            Put(data, 76, 98);
            data[81] = 96;
            data.AsSpan(82 + 32, 64).Fill(42);
            Put(data, 178, 96);
            Put(data, 182, 98);
            data[187] = 96;
            data.AsSpan(188 + 32, 64).Fill(42 ^ 91);
            Put(data, 1442, 356);
            byte[] samples = [0x34, 0x12, 0x78, 0x56, 0x11, 0x22, 0x33, 0x44];
            samples.CopyTo(data, 1486);
            string path = Save(work, "epeg", "anim.epg", data);
            Identify(path, "EPEG/AV", 3);
            var rows = CatalogArchives.Read(path, "EPEG/AV", default, null, Path.GetDirectoryName(path)!).ToArray();
            Require(rows.Length == 3 && rows.Take(2).All(row => row.W == 8 && row.H == 8), "EPEG frame count or dimensions differ.");
            Require(rows[2].Name == "anim.wav" && Bytes(rows[2]).AsSpan(44).SequenceEqual(samples), "EPEG compound extraction lost the embedded PCM.");
            byte[] first = [42, 42, 42, 255];
            byte[] second = [91, 91, 91, 255];
            PictureEquals(WrappedPictures.DecodePngPixels(Bytes(rows[0]), default), 8, 8, Enumerable.Repeat(first, 64).SelectMany(p => p).ToArray());
            PictureEquals(WrappedPictures.DecodePngPixels(Bytes(rows[1]), default), 8, 8, Enumerable.Repeat(second, 64).SelectMany(p => p).ToArray());
            PictureEquals(LegacyPictures.DecodeStandalone(data, "EPEG", "anim.epg", default), 8, 8,
                Enumerable.Repeat(first, 64).SelectMany(p => p).ToArray());
            Put(data, 44, data.Length);
            File.WriteAllBytes(path, data);
            Reject(() => CatalogArchives.Read(path, "EPEG/AV", default, null, Path.GetDirectoryName(path)!).ToArray());
        });

        test("TASK-071 Softpal EPEG audio emits the exact stereo PCM bytes in WAV", () =>
        {
            byte[] data = new byte[150];
            "EPEG"u8.CopyTo(data);
            Put(data, 44, 10);
            Put(data, 64, 4);
            Put(data, 68, 4);
            Put(data, 98, 20);
            byte[] samples = [0x34, 0x12, 0x78, 0x56, 0x11, 0x22, 0x33, 0x44];
            samples.CopyTo(data, 142);
            string path = Save(work, "epeg-audio", "track.epg", data);
            Identify(path, "EPG/AUDIO", 1);
            var audio = LegacyAudio.Decode(path, "track.epg", "EPG/AUDIO", default);
            Require(audio.Extension == ".wav" && audio.Data.AsSpan(0, 4).SequenceEqual("RIFF"u8) &&
                audio.Data.AsSpan(44).SequenceEqual(samples), "EPEG embedded audio bytes changed.");
            Put(data, 98, -1);
            File.WriteAllBytes(path, data);
            Reject(() => LegacyAudio.Decode(path, "track.epg", "EPG/AUDIO", default));
        });

        test("TASK-071 AliceSoft PACTEX exports decoded nested EX data", () =>
        {
            byte[] payload = Write(writer =>
            {
                writer.Write(5);
                byte[] block = Write(value =>
                {
                    ExString(value, "entries");
                    value.Write(2);
                    value.Write(3);
                    byte[] str = Write(item => ExString(item, "台詞"));
                    value.Write(str.Length);
                    value.Write(str);
                    value.Write(1);
                    value.Write(4);
                    value.Write(253);
                });
                writer.Write(block.Length);
                writer.Write(block);
            });
            byte[] wrapped = Write(writer =>
            {
                using var zlib = new ZLibStream(writer.BaseStream, CompressionMode.Compress, leaveOpen: true);
                zlib.Write(payload);
            });
            for (int i = 0; i < wrapped.Length; i++)
            {
                int value = wrapped[i], count = BitOperations.PopCount((uint)value);
                int shift = count % 2 == 0 ? count : 8 - count;
                wrapped[i] = (byte)((value << shift) | (value >> (8 - shift)));
            }
            byte[] data = Write(writer =>
            {
                writer.Write("HEAD"u8);
                writer.Write(0);
                writer.Write("EXTF"u8);
                writer.Write(0L);
                writer.Write("DATA"u8);
                writer.Write(wrapped.Length);
                writer.Write(payload.Length);
                writer.Write(wrapped);
            });
            string path = Save(work, "ex", "text.ex", data);
            using var decoded = ReadScript(path, "PACTEX");
            var block = decoded.RootElement.GetProperty("blocks")[0];
            var members = block.GetProperty("value");
            Require(block.GetProperty("name").GetString() == "entries" &&
                members[0].GetProperty("value").GetString() == "台詞" &&
                members[1].GetProperty("value").GetInt32() == 253, "AliceSoft nested EX values changed.");
            Put(data, 28, int.MaxValue);
            File.WriteAllBytes(path, data);
            Reject(() => ScriptPayloads.Decode(path, "text.ex", "PACTEX", default));
        });

        test("TASK-071 Liar GSC reads a valid extended header and indexed Shift-JIS text", () =>
        {
            byte[] text = Encoding.GetEncoding(932).GetBytes("台詞\0");
            byte[] data = new byte[44 + text.Length];
            Put(data, 0, data.Length);
            Put(data, 4, 40);
            Put(data, 12, 4);
            Put(data, 16, text.Length);
            text.CopyTo(data, 44);
            string path = Save(work, "gsc", "text.gsc", data);
            using var decoded = ReadScript(path, "GSC");
            Require(decoded.RootElement.GetProperty("rows")[0].GetProperty("text").GetString() == "台詞",
                "GSC indexed text changed.");
            Put(data, 40, text.Length);
            File.WriteAllBytes(path, data);
            Reject(() => ScriptPayloads.Decode(path, "text.gsc", "GSC", default));
        });

        test("TASK-071 Elf SCX decrypts table references and reads row metadata", () =>
        {
            byte[] text = Encoding.GetEncoding(932).GetBytes("一行\0");
            var data = new byte[288 + text.Length];
            "scx\0"u8.CopyTo(data);
            Put(data, 4, 0x127CC7);
            Put(data, 8, 1);
            Put(data, 36, 7);
            Put(data, 40, 288);
            data[74] = 0x34;
            data[75] = 0x12;
            text.CopyTo(data, 288);
            byte[] encrypted = EncodeScxFixture(data);
            string path = Save(work, "scx", "text.scx", encrypted);
            using var decoded = ReadScript(path, "SCX/elf");
            var row = decoded.RootElement.GetProperty("rows")[0];
            Require(row.GetProperty("text").GetString() == "一行" && row.GetProperty("id").GetInt32() == 0x1234,
                "SCX decrypted offset, item id, or string changed.");
            Put(data, 40, data.Length);
            File.WriteAllBytes(path, EncodeScxFixture(data));
            Reject(() => ScriptPayloads.Decode(path, "text.scx", "SCX/elf", default));
        });
    }

    private static JsonDocument ReadScript(string path, string tag)
    {
        string name = Path.GetFileName(path);
        Identify(path, tag, 1);
        Require(CatalogArchives.Read(path, tag, default, null, Path.GetDirectoryName(path)!).Single().Name == name,
            "The compiled script could not pass catalog extraction.");
        return JsonDocument.Parse(ScriptPayloads.Decode(path, name, tag, default).Data);
    }

    private static void ExString(BinaryWriter writer, string text)
    {
        byte[] bytes = Encoding.GetEncoding(932).GetBytes(text + "\0");
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static byte[] EncodeScxFixture(byte[] clear)
    {
        byte[] output = clear.ToArray();
        byte[] mask = Convert.FromHexString("A9B3F287DCAF1367D591EC");
        for (int i = 8; i < output.Length; i++)
            output[i] ^= (byte)(mask[(i - 8) % mask.Length] + i - 8);
        return output;
    }

    private static ResourceSlice[] ReadArchive(string path, string tag, int count)
    {
        Identify(path, tag, count);
        using (var source = File.OpenRead(path))
            Require(LegacyArchives.Inspect(source, tag, default, Path.GetDirectoryName(path)!) == count,
                "Wrong archive member count for " + tag);
        return CatalogArchives.Read(path, tag, default, (_, name, error) =>
            throw new InvalidOperationException($"Archive member {name} rejected: {error}"), Path.GetDirectoryName(path)!).ToArray();
    }

    private static void RejectArchive(string path, string tag)
    {
        using var source = File.OpenRead(path);
        Reject(() => LegacyArchives.Inspect(source, tag, default, Path.GetDirectoryName(path)!));
    }

    private static void RejectLinkedCompanion(string path, string tag)
    {
        string source = Path.GetDirectoryName(path)!;
        string alias = source + "-junction";
        if (OperatingSystem.IsWindows()) Task045EngineUpdateHardeningTests.CreateJunction(alias, source);
        else Directory.CreateSymbolicLink(alias, source);
        try { RejectArchive(Path.Combine(alias, Path.GetFileName(path)), tag); }
        finally { Directory.Delete(alias); }
    }

    private static void Identify(string path, string expected, int count)
    {
        var inventory = new ScanInventory(Path.GetDirectoryName(path)!, default);
        inventory.Collect(null);
        var file = inventory.Files.Single(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
        byte[] header = inventory.Read(file, 0, (int)Math.Min(file.Length, 4096));
        CatalogArchives.Inspect(inventory, file, header);
        var hit = inventory.Findings.SingleOrDefault(item => item.NativeReadable);
        Require(hit?.ReaderKey == expected && hit.Entries == count,
            $"The catalog did not identify {file.Name} as {expected}. Matched {hit?.ReaderKey ?? "none"}.");
    }

    private static void Reject(Action read)
    {
        try { read(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Malformed input was accepted.");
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

    private static byte[] PixelPng() => PgdPng.Encode(new PgdRaster { Width = 1, Height = 1, Bgra = [3, 17, 29, 255] }, default);

    private static void PictureEquals(PgdRaster result, int width, int height, byte[] pixels) =>
        Require(result.Width == width && result.Height == height && result.Bgra.SequenceEqual(pixels), "The decoded raster differs from the known pixels.");

    private static string Save(string root, string directory, string name, byte[] data)
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, directory)).FullName, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static byte[] Write(Action<BinaryWriter> build)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        build(writer);
        return output.ToArray();
    }

    private static void Put(byte[] bytes, int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);

    private static void Align(BinaryWriter writer)
    {
        while (writer.BaseStream.Position % 4 != 0) writer.Write((byte)0);
    }

    private static void Section(BinaryWriter writer, string type, byte[] bytes)
    {
        writer.Write(Encoding.ASCII.GetBytes(type));
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
