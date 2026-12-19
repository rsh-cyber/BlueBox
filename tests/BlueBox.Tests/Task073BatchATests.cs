using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task073BatchATests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task073-batch-a")).FullName;

        test("TASK-073 Godot PCK v1 extracts the original resource through the game scanner", () =>
        {
            byte[] payload = "extends Node\n"u8.ToArray();
            var path = Save(work, "v1", "project.pck", Pack(1, 0, 0, ("res://system/start.gd", payload, 0)));
            Check(CatalogScan(path).Report.ReaderTrials.Any(trial => trial.Detail.Contains("PCK v1", StringComparison.Ordinal)),
                "PCK v1 version was omitted from the scan evidence.");
            var project = Extract(path, "GODOT-PCK", work, "v1-extracted");
            Check(project.Assets.Any(asset => asset.Name == "system/start.gd" &&
                File.ReadAllBytes(asset.RawPath).SequenceEqual(payload)), "PCK v1 resource path or payload changed.");
        });

        test("TASK-073 Godot PCK v2 extracts standalone and PE packs with the documented offset modes", () =>
        {
            byte[] payload = "known resource"u8.ToArray();
            var loose = Save(work, "v2", "loose.pck", Pack(2, 0, 0, ("res://data.bin", payload, 0)));
            Check(Bytes(Read(loose, "GODOT-PCK", 1).Single()).SequenceEqual(payload), "PCK v2 standalone base changed.");

            var exe = Save(work, "embedded", "game.exe", Pe());
            foreach (var (version, flags, section) in new[] { (1, 0, false), (2, 0, true), (2, 2, true) })
            {
                byte[] embedded = Pack(version, flags, 1024, ("res://data.bin", payload, 0));
                var data = Write(w =>
                {
                    w.Write(Pe(section ? embedded.Length + 12 : 0));
                    w.Write(embedded);
                    w.Write((ulong)embedded.Length);
                    w.Write("GDPC"u8);
                });
                File.WriteAllBytes(exe, data);
                Check(Bytes(Read(exe, "GODOT-PCK", 1).Single()).SequenceEqual(payload), "Embedded PCK resolved the wrong base.");
                BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(data.Length - 12), ulong.MaxValue);
                File.WriteAllBytes(exe, data);
                Reject(exe, "GODOT-PCK", "偏移");
            }

            File.WriteAllBytes(exe, Pe());
            Check(!CatalogScan(exe).Findings.Any(f => f.ReaderKey == "GODOT-PCK"), "Ordinary PE selected the Godot reader.");
        });

        test("TASK-073 Godot rejects encrypted directories and reports locked members independently", () =>
        {
            byte[] fixture = Pack(2, 1, 0, ("res://locked.bin", new byte[48], 1));
            string path = Save(work, "encryption", "locked.pck", fixture);
            Reject(path, "GODOT-PCK", "加密目录");
            fixture = Pack(2, 0, 0, ("res://clear.bin", "clear"u8.ToArray(), 0), ("res://locked.bin", new byte[64], 1));
            File.WriteAllBytes(path, fixture);
            var reasons = new List<string>();
            var rows = Read(path, "GODOT-PCK", 2, (_, name, error) => reasons.Add(name + " " + error));
            Check(rows.Length == 1 && rows[0].Name == "clear.bin" &&
                reasons.Single().Contains("locked.bin") && reasons[0].Contains("加密"), "Encrypted member diagnostics lost context.");
        });

        test("TASK-073 Godot rejects malformed resource paths and reports corrupt MD5", () =>
        {
            string badPath = Save(work, "bad-path", "path.pck", Pack(1, 0, 0, ("res://../unsafe.bin", new byte[16], 0)));
            Reject(badPath, "GODOT-PCK", "条目");
            byte[] badMd5 = Pack(1, 0, 0, ("res://valid.bin", new byte[16], 0));
            badMd5[^1] = 1;
            string corrupt = Save(work, "bad-md5", "hash.pck", badMd5);
            var reasons = new List<string>();
            Check(Read(corrupt, "GODOT-PCK", 1, (_, _, error) => reasons.Add(error)).Length == 0 &&
                reasons.Single().Contains("MD5"), "Corrupt PCK payload was emitted.");
        });

        test("TASK-073 Godot STEX and CTEX preserve PNG bytes and reject a corrupt PNG CRC", () =>
        {
            byte[] png = PixelPng();
            foreach (bool ctex in new[] { false, true })
            {
                byte[] texture = Texture(png, ctex);
                string tag = ctex ? "GODOT-CTEX" : "GODOT-STEX";
                string path = Save(work, "textures", ctex ? "icon.ctex" : "icon.stex", texture);
                ResourceSlice row = Read(path, tag, 1).Single();
                Check(row.Name == "icon.png" && Bytes(row).SequenceEqual(png), "Godot texture returned different PNG bytes.");
                texture[^1] ^= 1;
                File.WriteAllBytes(path, texture);
                var reasons = new List<string>();
                Check(Read(path, tag, 1, (_, _, error) => reasons.Add(error)).Length == 0 &&
                    reasons.Single().Contains("CRC"), "Corrupt PNG passed Godot extraction.");
            }
            byte[] nested = Pack(2, 0, 0, ("res://.godot/imported/icon.ctex", Texture(png, true), 0));
            var archive = Save(work, "imported", "texture.pck", nested);
            Check(Read(archive, "GODOT-PCK", 1).Single().Name == ".godot/imported/icon.png",
                "PCK did not route an embedded texture through the texture reader.");
        });

        test("TASK-073 Godot STEX and CTEX extract both WebP framing variants byte for byte", () =>
        {
            byte[] webp = Convert.FromBase64String(
                "UklGRjwAAABXRUJQVlA4IDAAAADQAQCdASoEAAQAAQAcJaACdLoB+AADsAD+7ylH/nYNiXa8c//voB70A96Af4IAAAA=");
            foreach (bool ctex in new[] { false, true })
            {
                byte[] payload = ctex ? webp : [.. "WEBP"u8, .. webp];
                string path = Save(work, "webp", ctex ? "icon.ctex" : "icon.stex", Texture(payload, ctex, webp: true));
                string tag = ctex ? "GODOT-CTEX" : "GODOT-STEX";
                var result = Read(path, tag, 1).Single();
                Check(result.Name == "icon.webp" && result.W == 4 && result.H == 4 && Bytes(result).SequenceEqual(webp),
                    "Godot WebP frame or content changed.");
            }
        });

        test("TASK-073 Godot Ogg wrapper preserves container packets and rejects a bad page checksum", () =>
        {
            byte[] ogg = OggPage();
            byte[] wrapped = OggWrapper(ogg, fixedOffset: true);
            string path = Save(work, "sound", "effect.oggstr", wrapped);
            var row = Read(path, "GODOT-OGG", 1).Single();
            Check(row.Name == "effect.ogg" && row.Offset == 0x117 && Bytes(row).SequenceEqual(ogg), "Wrapped Ogg packets changed.");
            wrapped[0x117 + 22] ^= 1;
            File.WriteAllBytes(path, wrapped);
            var reasons = new List<string>();
            Check(Read(path, "GODOT-OGG", 1, (_, _, error) => reasons.Add(error)).Length == 0 &&
                reasons.Single().Contains("CRC"), "Invalid Ogg CRC passed extraction.");
        });

        test("TASK-073 Godot RSRC resolves indexed Ogg data and rejects duplicate attributes and other resource classes", () =>
        {
            byte[] ogg = OggPage();
            string path = Save(work, "sound-v3", "music.oggvorbisstr", OggWrapper(ogg));
            var row = Read(path, "GODOT-OGG", 1).Single();
            Check(row.Offset != 0x117 && Bytes(row).SequenceEqual(ogg), "RSRC indexed data did not resolve to the Ogg bytes.");
            File.WriteAllBytes(path, OggWrapper(ogg, duplicate: true));
            Reject(path, "GODOT-OGG", "重复");
            File.WriteAllBytes(path, OggWrapper(ogg, kind: "AudioStreamWAV"));
            Reject(path, "GODOT-OGG", "AudioStreamWAV");
        });

        test("TASK-073 GameMaker data.win exports verified texture pixels, audio and resource references", () =>
        {
            byte[] wav = Wave();
            string path = Save(work, "win", "data.win", Game(wav));
            Check(CatalogScan(path).Report.ReaderTrials.Any(trial => trial.Detail.Contains("GEN8 1.4.0.0", StringComparison.Ordinal)),
                "GameMaker GEN8 version was omitted from the scan evidence.");
            var project = Extract(path, "GAMEMAKER-WIN", work, "win-extracted");
            byte[] expected = PixelPng();
            var png = project.Assets.Where(a => a.Name.StartsWith("TXTR/") && a.Name.EndsWith(".png")).ToArray();
            Check(png.Length == 4 && png.All(asset => File.ReadAllBytes(asset.RawPath).SequenceEqual(expected)),
                "GameMaker plain, BZip2 and standard QOI raster outputs differ.");
            Check(project.Assets.Any(a => a.Name == "AUDO/00000.wav" && File.ReadAllBytes(a.RawPath).SequenceEqual(wav)),
                "GameMaker AUDO bytes changed.");
            JsonElement Json(string name)
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(project.Assets.Single(a => a.Name == name).RawPath));
                return doc.RootElement.Clone();
            }
            Check(Json("GEN8.json").GetProperty("name").GetString() == "fixture",
                "GEN8 did not resolve its STRG pointer.");
            Check(Json("STRG.json")[0].GetProperty("text").GetString() == "fixture",
                "STRG index did not preserve its UTF-8 value.");
            Check(Json("BGND.json")[0].GetProperty("texture").GetProperty("page").GetInt32() == 0 &&
                Json("SPRT.json")[0].GetProperty("frames")[0].GetProperty("page").GetInt32() == 0,
                "BGND / SPRT did not resolve TPAG to TXTR.");
        });

        test("TASK-073 GameMaker rejects chunk overflow, cross-chunk texture pointers and image budgets", () =>
        {
            byte[] original = Game(Wave());
            string path = Save(work, "win-error", "data.win", original);
            int txtr = original.AsSpan().IndexOf("TXTR"u8);
            var data = original.ToArray();
            Set(data, txtr + 4, int.MaxValue);
            File.WriteAllBytes(path, data);
            Reject(path, "GAMEMAKER-WIN", "TXTR");
            data = original.ToArray();
            Set(data, BitConverter.ToInt32(data, txtr + 12) + 4, 16);
            File.WriteAllBytes(path, data);
            Reject(path, "GAMEMAKER-WIN", "TXTR");
            byte[] qoi = GameQoi();
            qoi[4] = qoi[5] = 255;
            string standalone = Save(work, "qoi-error", "oversize.qoi", qoi);
            Reject(standalone, "GAMEMAKER-QOI", "尺寸");
        });

        test("TASK-073 GameMaker standalone GMQoi validates BZip2 stream CRC", () =>
        {
            byte[] source = CompressedQoi(true);
            string path = Save(work, "qoi", "icon.qoi", source);
            Check(Bytes(Read(path, "GAMEMAKER-QOI", 1).Single()).SequenceEqual(PixelPng()), "Standalone GMQoi pixels changed.");
            source[22] ^= 1;
            File.WriteAllBytes(path, source);
            var reasons = new List<string>();
            Check(Read(path, "GAMEMAKER-QOI", 1, (_, _, error) => reasons.Add(error)).Length == 0 &&
                reasons.Single().Contains("校验"), "Corrupt BZip2 stream was accepted.");
        });
    }

    private static byte[] Pack(int version, int flags, int origin, params (string Name, byte[] Bytes, int Flags)[] entries)
    {
        int header = version == 1 ? 88 : 100;
        int tableEnd = header + entries.Sum(e => 4 + (Encoding.UTF8.GetByteCount(e.Name) + 3 & ~3) + (version == 1 ? 32 : 36));
        return Write(w =>
        {
            w.Write("GDPC"u8);
            w.Write(version);
            w.Write(version + 2);
            w.Write(3);
            w.Write(0);
            if (version == 2)
            {
                w.Write(flags);
                w.Write((ulong)(tableEnd + ((flags & 2) != 0 ? 0 : origin)));
            }
            w.Write(new byte[64]);
            w.Write(entries.Length);
            long offset = version == 1 ? tableEnd + origin : 0;
            foreach (var entry in entries)
            {
                byte[] name = Encoding.UTF8.GetBytes(entry.Name);
                int padded = name.Length + 3 & ~3;
                w.Write(padded);
                w.Write(name);
                w.Write(new byte[padded - name.Length]);
                w.Write((ulong)offset);
                w.Write((ulong)entry.Bytes.Length);
                w.Write(MD5.HashData(entry.Bytes));
                if (version == 2) w.Write(entry.Flags);
                offset += entry.Bytes.Length;
            }
            foreach (var entry in entries) w.Write(entry.Bytes);
        });
    }

    private static byte[] Pe(int packLength = 0)
    {
        var bytes = new byte[1024];
        "MZ"u8.CopyTo(bytes);
        Set(bytes, 60, 128);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(128));
        bytes[132] = 0x64;
        bytes[133] = 0x86;
        bytes[134] = packLength == 0 ? (byte)1 : (byte)2;
        bytes[148] = 240;
        bytes[150] = 2;
        bytes[152] = 0x0b;
        bytes[153] = 2;
        Set(bytes, 184, 4096);
        Set(bytes, 188, 512);
        Set(bytes, 208, packLength == 0 ? 8192 : 12288);
        Set(bytes, 212, 512);
        Set(bytes, 260, 16);
        ".text"u8.CopyTo(bytes.AsSpan(392));
        Set(bytes, 400, 1);
        Set(bytes, 404, 4096);
        Set(bytes, 408, 512);
        Set(bytes, 412, 512);
        if (packLength != 0)
        {
            "pck"u8.CopyTo(bytes.AsSpan(432));
            Set(bytes, 440, 8);
            Set(bytes, 444, 8192);
            Set(bytes, 448, packLength);
            Set(bytes, 452, 1024);
        }
        return bytes;
    }

    private static byte[] Texture(byte[] image, bool ctex, bool webp = false) => Write(w =>
    {
        ushort dimension = webp ? (ushort)4 : (ushort)1;
        if (ctex)
        {
            w.Write("GST2"u8);
            w.Write(1);
            w.Write((int)dimension);
            w.Write((int)dimension);
            w.Write(new byte[20]);
            w.Write(webp ? 2 : 1);
            w.Write(dimension);
            w.Write(dimension);
            w.Write(0);
            w.Write(5);
        }
        else
        {
            w.Write("GDST"u8);
            w.Write(dimension);
            w.Write((ushort)0);
            w.Write(dimension);
            w.Write((ushort)0);
            w.Write(0);
            w.Write(1 << (webp ? 21 : 20));
            w.Write(1);
        }
        w.Write(image.Length);
        w.Write(image);
    });

    private static byte[] OggWrapper(byte[] ogg, bool fixedOffset = false, bool duplicate = false,
        string kind = "AudioStreamOGGVorbis") => Write(w =>
    {
        void String(string value)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value + "\0");
            w.Write(utf8.Length);
            w.Write(utf8);
        }
        void Data()
        {
            w.Write(1);
            w.Write(31);
            w.Write(ogg.Length);
            w.Write(ogg);
            w.Write(new byte[(4 - ogg.Length % 4) % 4]);
        }
        w.Write("RSRC"u8);
        w.Write(0);
        w.Write(0);
        w.Write(3);
        w.Write(5);
        w.Write(3);
        String(kind);
        w.Write(new byte[64]);
        w.Write(2);
        String("loop");
        String("data");
        w.Write(0); // External resource table.
        w.Write(1); // Internal resource table.
        String("local://1");

        int main = (int)w.BaseStream.Position + 8;
        if (fixedOffset)
            main = 0x117 - (4 + Encoding.UTF8.GetByteCount(kind) + 1 + 4 + 12 + 12);
        w.Write((long)main);
        w.Write(new byte[main - (int)w.BaseStream.Position]);
        String(kind);
        w.Write(duplicate ? 3 : 2);
        w.Write(0);
        w.Write(2);
        w.Write(1);
        Data();
        if (duplicate) Data();
        w.Write("RSRC"u8);
    });

    private static byte[] OggPage()
    {
        var data = new byte[60];
        "OggS"u8.CopyTo(data);
        data[5] = 6;
        data[14] = 33;
        data[26] = 2;
        data[27] = 30;
        data[28] = 1;
        "\x01vorbis"u8.CopyTo(data.AsSpan(29));
        data[40] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(41), 22050);
        data[57] = 0x86;
        data[58] = 1;
        data[59] = 0x44;
        uint crc = 0;
        foreach (byte b in data)
        {
            crc ^= (uint)b << 24;
            for (int i = 0; i < 8; i++)
                crc = (crc << 1) ^ ((crc & 0x80000000u) == 0 ? 0 : 0x04c11db7u);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(22), crc);
        return data;
    }

    private static byte[] Wave() => Write(w =>
    {
        w.Write("RIFF"u8); w.Write(38); w.Write("WAVEfmt "u8);
        w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(8000); w.Write(16000); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(2); w.Write((short)1024);
    });

    private static byte[] Game(byte[] wav) => Write(w =>
    {
        int Pos() => (int)w.BaseStream.Position;
        void At(int at, int value)
        {
            long saved = w.BaseStream.Position;
            w.BaseStream.Position = at;
            w.Write(value);
            w.BaseStream.Position = saved;
        }
        void Chunk(string label, Action body)
        {
            w.Write(Encoding.ASCII.GetBytes(label));
            int length = Pos();
            w.Write(0);
            body();
            At(length, Pos() - length - 4);
        }
        void Table(params Action[] records)
        {
            w.Write(records.Length);
            int table = Pos();
            w.Write(new byte[4 * records.Length]);
            for (int i = 0; i < records.Length; i++)
            {
                At(table + i * 4, Pos());
                records[i]();
            }
        }

        Chunk("FORM", () =>
        {
            int gen = 0, sprite = 0, background = 0, stringChars = 0, texturePage = 0;
            var texturePointers = new List<int>();
            Chunk("GEN8", () =>
            {
                gen = Pos();
                w.Write(new byte[128]);
                At(gen, 13 << 8);
                At(gen + 44, 1);
                At(gen + 48, 4);
                At(gen + 60, 640);
                At(gen + 64, 480);
            });
            Chunk("SPRT", () => Table(() =>
            {
                sprite = Pos();
                w.Write(new byte[68]);
                At(sprite + 4, 1); At(sprite + 8, 1); At(sprite + 56, 1);
            }));
            Chunk("BGND", () => Table(() => { background = Pos(); w.Write(new byte[20]); }));
            Chunk("TPAG", () => Table(() =>
            {
                texturePage = Pos();
                foreach (short value in new short[] { 0, 0, 1, 1, 0, 0, 1, 1, 1, 1, 0 }) w.Write(value);
            }));
            Chunk("STRG", () => Table(() =>
            {
                w.Write(7); stringChars = Pos();
                w.Write("fixture\0"u8);
            }));
            Chunk("TXTR", () =>
            {
                void TextureRecord()
                {
                    w.Write(0);
                    texturePointers.Add(Pos());
                    w.Write(0);
                }
                Table(TextureRecord, TextureRecord, TextureRecord, TextureRecord);
                byte[][] textures = [GameQoi(), CompressedQoi(false), StandardQoi(), PixelPng()];
                for (int i = 0; i < textures.Length; i++)
                {
                    At(texturePointers[i], Pos());
                    w.Write(textures[i]);
                }
            });
            Chunk("AUDO", () => Table(() => { w.Write(wav.Length); w.Write(wav); w.Write((short)0); }));
            foreach (int reference in new[] { gen + 4, gen + 8, gen + 40, gen + 100, sprite, background })
                At(reference, stringChars);
            At(background + 16, texturePage);
            At(sprite + 60, texturePage);
        });
    });

    private static byte[] GameQoi() => [102, 105, 111, 113, 1, 0, 1, 0, 5, 0, 0, 0, 255, 29, 17, 3, 222];
    private static byte[] StandardQoi() =>
        [113, 111, 105, 102, 0, 0, 0, 1, 0, 0, 0, 1, 4, 0, 255, 29, 17, 3, 222, 0, 0, 0, 0, 0, 0, 0, 1];

    private static byte[] CompressedQoi(bool withLength) => Write(w =>
    {
        w.Write("2zoq"u8); w.Write((ushort)1); w.Write((ushort)1);
        if (withLength) w.Write(17);
        w.Write(Convert.FromBase64String("QlpoOTFBWSZTWbeXXCgAAAXhguoAIAIBIKAAAAEAAKAAIhoAaEDQNBwyDRIoneJvxdyRThQkLeXXCgA="));
    });

    private static byte[] PixelPng() => PgdPng.Encode(new PgdRaster { Width = 1, Height = 1, Bgra = [3, 17, 29, 222] });

    private static ProjectSession Extract(string path, string tag, string root, string directory)
    {
        var candidate = new GameScanner().Scan(Path.GetDirectoryName(path)!).Candidates.SingleOrDefault(c =>
            c.CanExtract && c.PackageReaders.TryGetValue(path, out string? reader) && reader == tag);
        Check(candidate != null, "Game scan did not route " + Path.GetFileName(path) + " to " + tag);
        return new ExtractionService().Extract(candidate!, Path.Combine(root, directory));
    }

    private static ResourceSlice[] Read(string path, string tag, int count, Action<string, string, string>? reject = null)
    {
        var scan = CatalogScan(path);
        Check(scan.Findings.Any(x => x.ReaderKey == tag && x.NativeReadable && x.Entries == count),
            "Catalog failed to route " + Path.GetFileName(path) + " to " + tag);
        return CatalogArchives.Read(path, tag, default, reject ?? ((_, name, reason) =>
            throw new InvalidOperationException(name + " " + reason)), Path.GetDirectoryName(path)!).ToArray();
    }

    private static ScanInventory CatalogScan(string path)
    {
        var scan = new ScanInventory(Path.GetDirectoryName(path)!, default);
        scan.Collect(null);
        var file = scan.Files.Single(f => f.Path == path);
        CatalogArchives.Inspect(scan, file, scan.Read(file, 0, (int)Math.Min(file.Length, 4096)));
        return scan;
    }

    private static void Reject(string path, string tag, string detail)
    {
        var scan = CatalogScan(path);
        Check(!scan.Findings.Any(f => f.ReaderKey == tag && f.NativeReadable), "Malformed " + tag + " became readable.");
        Check(scan.Report.ReaderTrials.Any(trial => trial.Detail.Contains(detail, StringComparison.Ordinal)),
            "Reader did not report " + detail + " for " + Path.GetFileName(path));
    }

    private static byte[] Bytes(ResourceSlice row)
    {
        if (row.Decoded is { } decoded) return decoded;
        using var stream = File.OpenRead(row.Source);
        stream.Position = row.Offset;
        byte[] data = new byte[checked((int)row.Length)];
        stream.ReadExactly(data);
        return data;
    }

    private static string Save(string root, string folder, string name, byte[] bytes)
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(root, folder)).FullName, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Write(Action<BinaryWriter> build)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        build(writer);
        return output.ToArray();
    }

    private static void Set(byte[] data, int at, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(at), value);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
