using System.Buffers.Binary;
using System.IO;
using System.Text;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task074IcnsJpegTests
{
    internal static void Run(string work, Action<string, Action> test)
    {
        Directory.CreateDirectory(work);
        test("TASK-074 ICNS keeps PNG bytes and pairs reordered classic RGB and alpha blocks", () =>
        {
            byte[] alpha = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
            byte[] retina = SolidPng(32);
            byte[] pathPng = SolidPng(16);
            string path = Save(work, "multi.icns", Icns(("s8mk", alpha), ("ic11", retina),
                ("is32", ClassicRgb()), ("icp4", pathPng), ("icp4", pathPng)));
            var rows = Rows(path, "ICNS").ToDictionary(row => row.Name);
            Require(rows.Count == 4, "Wrong count for multi-size and duplicate icon files.");
            Require(Payload(rows["ic11_16x16@2x.png"]).SequenceEqual(retina), "Retina PNG bytes changed.");
            Require(Payload(rows["icp4_16x16.png"]).SequenceEqual(pathPng), "Original PNG bytes changed.");
            Require(Payload(rows["icp4_16x16_2.png"]).SequenceEqual(pathPng), "Duplicate icon was lost.");
            var raster = WrappedPictures.DecodePngPixels(Payload(rows["is32_16x16.png"]), default);
            for (int i = 0; i < 256; i++)
            {
                byte[] expected = [151, 79, i < 128 ? (byte)i : (byte)38, alpha[i]];
                Require(raster.Bgra.AsSpan(i * 4, 4).SequenceEqual(expected), $"Wrong classic mask pixel {i}.");
            }
        });

        test("TASK-074 ICNS isolates missing alpha, damaged PNG, and unsupported chunks", () =>
        {
            byte[] badPng = SolidPng(16);
            badPng[^1] ^= 1;
            string path = Save(work, "partial.icns", Icns(("is32", ClassicRgb()), ("icp4", badPng), ("ics8", [1]),
                ("il32", [255, 4]), ("ic07", SolidPng(128))));
            var diagnostics = new List<string>();
            var rows = Rows(path, "ICNS", (_, name, detail) => diagnostics.Add(name + " " + detail));
            Require(rows.Length == 2 && rows.Any(row => row.Name == "ic07_128x128.png"), "Damaged icon affected valid siblings.");
            var raster = WrappedPictures.DecodePngPixels(Payload(rows.Single(row => row.Name == "is32_16x16.png")), default);
            Require(Enumerable.Range(0, 256).All(i => raster.Bgra[i * 4 + 3] == 255), "Missing mask must produce opaque pixels.");
            Require(diagnostics.Any(issue => issue.Contains("s8mk")) && diagnostics.Any(issue => issue.Contains("CRC")) &&
                diagnostics.Any(issue => issue.Contains("ics8")) && diagnostics.Any(issue => issue.Contains("RLE")),
                string.Join(Environment.NewLine, diagnostics));
        });

        test("TASK-074 ICNS refuses a file or chunk length outside its container", () =>
        {
            byte[] original = Icns(("is32", ClassicRgb()));
            Rejected(Save(work, "short.icns", original[..^1]), "ICNS", "长度");
            WriteU32(original, 12, uint.MaxValue);
            Rejected(Save(work, "overrun.icns", original), "ICNS", "范围");
        });

        test("TASK-074 ICNS large classic RLE checks it32 prefix, plane bounds, and alpha", () =>
        {
            byte[] mask = Enumerable.Range(0, 128 * 128).Select(i => (byte)(i / 65)).ToArray();
            using var data = new MemoryStream();
            data.Write([0, 0, 0, 0]);
            foreach (byte value in new byte[] { 17, 85, 231 })
            {
                for (int i = 0; i < 126; i++) data.Write([255, value]);
                data.Write([129, value]);
            }
            string path = Save(work, "classic-large.icns", Icns(("it32", data.ToArray()), ("t8mk", mask)));
            var raster = WrappedPictures.DecodePngPixels(Payload(Rows(path, "ICNS").Single()), default);
            for (int i = 0; i < mask.Length; i++)
                Require(raster.Bgra.AsSpan(i * 4, 4).SequenceEqual(new byte[] { 231, 85, 17, mask[i] }),
                    $"Wrong 128×128 classic pixel {i}.");
        });

        if (VideoConversionService.Tool("ffmpeg") is not { } ffmpeg) return;

        foreach (var (input, output, extension, depth, color, bytesPerPixel) in new[]
        {
            ("gray", "gray", "j2k", 8, 0, 1),
            ("gray16le", "gray16le", "jp2", 16, 0, 2),
            ("rgb24", "rgb24", "jp2", 8, 2, 3),
            ("rgb48le", "rgb48le", "jp2", 16, 2, 6),
            ("rgba", "rgba", "jp2", 8, 6, 4),
            ("rgba64le", "rgba64le", "jp2", 16, 6, 8),
            ("ya8", "ya8", "jp2", 8, 4, 2),
        })
        {
            test($"TASK-074 JPEG 2000 {extension}/{input} preserves original bytes and reference pixels", () =>
            {
                string name = $"roundtrip-{input}";
                var (path, raw) = Encode(ffmpeg, work, name, extension, input, bytesPerPixel);
                if (color is 4 or 6)
                    File.WriteAllBytes(path, AddAlphaDefinition(File.ReadAllBytes(path), color == 4 ? 1 : 3));
                var original = File.ReadAllBytes(path);
                var row = Rows(path, extension.ToUpperInvariant(),
                    (_, _, detail) => throw new InvalidDataException(detail)).Single();
                Require(row.Name == $"{name}.{extension}" && row.W == 16 && row.H == 16 &&
                    row.Role == "image" && Payload(row).SequenceEqual(original), "JPEG 2000 original changed.");
                byte[] png = row.PreviewPng ?? throw new InvalidDataException("Missing PNG preview.");
                Require(png[24] == depth && png[25] == color, $"Unexpected PNG IHDR depth/type {png[24]}/{png[25]}.");
                string preview = Save(work, name + ".png", png);
                string actual = Path.Combine(work, name + ".actual");
                VideoTests.ProcessOutput(ffmpeg, "-v", "error", "-y", "-i", preview,
                    "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", output, actual);
                Require(File.ReadAllBytes(actual).SequenceEqual(raw), "PNG differs from the original reference pixels.");
            });
        }

        test("TASK-074 JPEG 2000 reports unverified precision, alpha, and subsampling and keeps originals", () =>
        {
            foreach (var (input, pixel, expected) in new[]
            {
                ("gray10le", 2, "位深"), ("rgba", 4, "通道"), ("yuv420p", 2, "采样"),
            })
            {
                var (path, _) = Encode(ffmpeg, work, $"retained-{input}", "jp2", input, pixel);
                var issues = new List<string>();
                var row = Rows(path, "JP2", (_, _, detail) => issues.Add(detail)).Single();
                Require(row.PreviewPng == null && Payload(row).SequenceEqual(File.ReadAllBytes(path)) &&
                    issues.Any(issue => issue.Contains(expected)), string.Join(Environment.NewLine, issues));
            }
        });

        test("TASK-074 JPEG 2000 validates SIZ, container box sizes, and codestream truncation", () =>
        {
            var (rawPath, _) = Encode(ffmpeg, work, "broken-source", "j2k", "gray", 1);
            byte[] j2k = File.ReadAllBytes(rawPath);
            Rejected(Save(work, "missing-eoc.j2k", j2k[..^2]), "J2K", "EOC");
            byte[] over = (byte[])j2k.Clone();
            WriteU32(over, 8, 50_000);
            Rejected(Save(work, "huge.j2k", over), "J2K", "尺寸");
            byte[] noStep = (byte[])j2k.Clone();
            noStep[43] = 0;
            Rejected(Save(work, "sampling.j2k", noStep), "J2K", "采样");
            int sot = j2k.AsSpan().IndexOf(new byte[] { 0xff, 0x90 });
            byte[] badTileLength = (byte[])j2k.Clone();
            WriteU32(badTileLength, sot + 6, uint.MaxValue);
            Rejected(Save(work, "bad-tile-length.j2k", badTileLength), "J2K", "Psot");
            byte[] badTileIndex = (byte[])j2k.Clone();
            badTileIndex[sot + 5] = 1;
            Rejected(Save(work, "bad-tile-index.j2k", badTileIndex), "J2K", "SOT");
            byte[] badPacket = [.. j2k.AsSpan(0, sot + 14), 0xff, 0xd9];
            Rejected(Save(work, "short-packet.j2k", badPacket), "J2K", "Psot");

            var (jp2Path, _) = Encode(ffmpeg, work, "boxed-source", "jp2", "gray", 1);
            byte[] jp2 = File.ReadAllBytes(jp2Path);
            int jp2c = jp2.AsSpan().IndexOf("jp2c"u8);
            byte[] box = (byte[])jp2.Clone();
            WriteU32(box, jp2c - 4, uint.MaxValue);
            Rejected(Save(work, "bad-box.jp2", box), "JP2", "范围");
            byte[] mismatch = (byte[])jp2.Clone();
            int ihdr = mismatch.AsSpan().IndexOf("ihdr"u8);
            WriteU32(mismatch, ihdr + 4, 17);
            Rejected(Save(work, "bad-ihdr.jp2", mismatch), "JP2", "SIZ");

            byte[] extended = [.. jp2.AsSpan(0, jp2c - 4), 0, 0, 0, 1, .. "jp2c"u8,
                .. new byte[8], .. jp2.AsSpan(jp2c + 4)];
            BinaryPrimitives.WriteUInt64BigEndian(extended.AsSpan(jp2c + 4), (ulong)(extended.Length - jp2c + 4));
            Require(Rows(Save(work, "large-box.jp2", extended), "JP2").Single().Length == extended.Length,
                "Valid extended-length box was not recognized.");
            byte[] untilEof = (byte[])jp2.Clone();
            WriteU32(untilEof, jp2c - 4, 0);
            Require(Rows(Save(work, "eof-box.jp2", untilEof), "JP2").Single().Length == untilEof.Length,
                "Valid end-of-file box was not recognized.");
        });

        test("TASK-074 ICNS embedded JP2 and J2K are preserved and normal scan/extraction routes images", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(work, "scan-source")).FullName;
            var (jp2Fixture, _) = Encode(ffmpeg, work, "embedded-jp2", "jp2", "gray", 1);
            var (j2kFixture, _) = Encode(ffmpeg, work, "embedded-j2k", "j2k", "gray", 1);
            byte[] jp2 = File.ReadAllBytes(jp2Fixture);
            byte[] j2k = File.ReadAllBytes(j2kFixture);
            byte[] png = SolidPng(32);
            string icns = Save(source, "app.icns", Icns(("icp4", jp2), ("ic04", j2k), ("ic11", png)));
            string boxed = Save(source, "scene.jp2", jp2);
            string naked = Save(source, "frame.j2c", j2k);
            string misleading = Save(source, "ordinary.icns", "ordinary bytes"u8.ToArray());
            var scan = new GameScanner().Scan(source);
            var candidate = scan.Candidates.Single(game => game.PackageReaders.GetValueOrDefault(icns) == "ICNS");
            Require(candidate.PackageReaders.GetValueOrDefault(boxed) == "JP2" &&
                candidate.PackageReaders.GetValueOrDefault(naked) == "J2K" &&
                !scan.Candidates.Any(game => game.PackageReaders.ContainsKey(misleading)),
                "Missing JP2 or J2K scan route, or foreign .icns claimed.");
            var project = new ExtractionService().Extract(candidate, Path.Combine(work, "scan-output"), enableSemantic: false);
            var assets = project.Assets;
            Require(assets.Count(asset => asset.Kind == "image") == 5 && assets.Count == 5,
                string.Join(Environment.NewLine, assets.Select(asset => $"{asset.Name}: {asset.Kind}")));
            foreach (var (name, content) in new[]
            {
                ("icp4_16x16.jp2", jp2), ("ic04_16x16.j2k", j2k), ("ic11_16x16@2x.png", png), ("scene.jp2", jp2),
                ("frame.j2c", j2k),
            })
            {
                var asset = assets.Single(item => item.Name == name);
                Require(File.ReadAllBytes(asset.RawPath).SequenceEqual(content), $"{name} original changed.");
                if (name is "scene.jp2" or "frame.j2c")
                    Require(File.Exists(asset.PreviewPath), $"{name} has no PNG preview in normal extraction.");
            }
        });
    }

    private static ResourceSlice[] Rows(string path, string key, Action<string, string, string>? reject = null)
    {
        Require(CatalogArchives.Handles(key), $"{key} is missing from the shared catalog.");
        return CatalogArchives.Read(path, key, default, reject, Path.GetDirectoryName(path)!).ToArray();
    }

    private static void Rejected(string path, string key, string expected)
    {
        try { Rows(path, key); }
        catch (InvalidDataException error) when (error.Message.Contains(expected, StringComparison.OrdinalIgnoreCase)) { return; }
        throw new InvalidDataException($"{Path.GetFileName(path)} should fail with a diagnosis containing {expected}.");
    }

    private static byte[] Payload(ResourceSlice row)
    {
        if (row.Decoded != null) return row.Decoded;
        using var input = File.OpenRead(row.Source);
        input.Position = row.Offset;
        byte[] result = new byte[checked((int)row.Length)];
        input.ReadExactly(result);
        return result;
    }

    private static byte[] ClassicRgb() => [
        127, .. Enumerable.Range(0, 128).Select(i => (byte)i), 253, 38,
        255, 79, 251, 79, 255, 151, 251, 151,
    ];

    private static byte[] SolidPng(int size)
    {
        byte[] bgra = new byte[size * size * 4];
        for (int pixel = 0; pixel < bgra.Length; pixel += 4)
        {
            bgra[pixel] = 38;
            bgra[pixel + 1] = 99;
            bgra[pixel + 2] = 132;
            bgra[pixel + 3] = 255;
        }
        return PgdPng.Encode(new PgdRaster { Width = size, Height = size, Bgra = bgra });
    }

    private static byte[] Icns(params (string Code, byte[] Data)[] entries)
    {
        byte[] data = new byte[8 + entries.Sum(entry => 8 + entry.Data.Length)];
        "icns"u8.CopyTo(data);
        WriteU32(data, 4, (uint)data.Length);
        int position = 8;
        foreach (var (code, chunk) in entries)
        {
            Encoding.ASCII.GetBytes(code, data.AsSpan(position, 4));
            WriteU32(data, position + 4, (uint)(8 + chunk.Length));
            chunk.CopyTo(data, position + 8);
            position += 8 + chunk.Length;
        }
        return data;
    }

    private static byte[] AddAlphaDefinition(byte[] jp2, int colorComponents)
    {
        int jp2h = jp2.AsSpan().IndexOf("jp2h"u8);
        int codestream = jp2.AsSpan().IndexOf("jp2c"u8) - 4;
        ushort channels = (ushort)(colorComponents + 1);
        byte[] definition = new byte[10 + channels * 6];
        WriteU32(definition, 0, (uint)definition.Length);
        "cdef"u8.CopyTo(definition.AsSpan(4));
        BinaryPrimitives.WriteUInt16BigEndian(definition.AsSpan(8), channels);
        for (ushort i = 0; i < channels; i++)
        {
            var item = definition.AsSpan(10 + i * 6, 6);
            BinaryPrimitives.WriteUInt16BigEndian(item, i);
            BinaryPrimitives.WriteUInt16BigEndian(item[2..], i == colorComponents ? (ushort)1 : (ushort)0);
            BinaryPrimitives.WriteUInt16BigEndian(item[4..], i == colorComponents ? (ushort)0 : (ushort)(i + 1));
        }
        byte[] result = [.. jp2.AsSpan(0, codestream), .. definition, .. jp2.AsSpan(codestream)];
        uint previous = BinaryPrimitives.ReadUInt32BigEndian(jp2.AsSpan(jp2h - 4));
        WriteU32(result, jp2h - 4, previous + (uint)definition.Length);
        return result;
    }

    private static (string Path, byte[] Raw) Encode(string ffmpeg, string work, string name, string extension, string pixelFormat, int bytes)
    {
        byte[] raw = Enumerable.Range(0, 16 * 16 * bytes).Select(i => (byte)(i * 37 + i / 11)).ToArray();
        if (pixelFormat == "gray10le")
            for (int i = 1; i < raw.Length; i += 2) raw[i] &= 3;
        if (pixelFormat == "yuv420p") Array.Resize(ref raw, 16 * 16 * 3 / 2);
        string input = Save(work, name + ".raw", raw);
        string output = Path.Combine(work, name + "." + extension);
        VideoTests.ProcessOutput(ffmpeg, "-v", "error", "-y", "-f", "rawvideo", "-pixel_format", pixelFormat,
            "-video_size", "16x16", "-i", input, "-frames:v", "1", "-c:v", "libopenjpeg", "-format", extension,
            "-numresolution", "3", "-irreversible", "0", "-f", "image2", "-update", "1", output);
        return (output, raw);
    }

    private static void WriteU32(byte[] data, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset), value);

    private static string Save(string work, string name, byte[] data)
    {
        string path = Path.Combine(work, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidDataException(message);
    }
}
