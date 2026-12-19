using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BlueBox.Core;

namespace BlueBox.Tests;

internal static class Task074SwfTests
{
    // Python LZMA1 with a 4 KiB dictionary, repacked with the SWF compressed-length field.
    private const string Zws = "WldTDR0AAAAeAAAAXQAQAAAABAAwyxgHQvMy+ghnierL8lu6dQuPGS3//5xOAAA=";

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task074-swf")).FullName;
        test("TASK-074 FWS, CWS and ZWS extract the same explicit PCM sound", () =>
        {
            byte[] body = Timeline(Tag(14, Sound(7, 0x3c, [48, 128])));
            foreach (var (name, bytes) in new[]
            {
                ("fws", Swf(body, false)), ("cws", Swf(body, true)), ("zws", Convert.FromBase64String(Zws))
            })
            {
                var rows = Read(Save(work, name, bytes));
                var sound = rows.Single(row => row.Name.EndsWith(".wav", StringComparison.Ordinal));
                Check(sound.Decoded is { } wave && wave.AsSpan().SequenceEqual(GameAudioPorts.MakeWave([48, 128], 1, 44100, 8)),
                    $"PCM bytes changed in {name}.");
            }
        });
        test("TASK-074 SWF nested timelines preserve PCM streaming, raw script and lossless palette alpha", () =>
        {
            byte[] palette = [64, 32, 16, 128, 0, 0, 0, 0];
            byte[] lossless = [3, 0, 3, 1, 0, 1, 0, 0, .. Zlib(palette)];
            byte[] sprite = [15, 0, 1, 0, .. Tag(45, [0, 0x3c, 2, 0]), .. Tag(19, [33, 99]),
                .. Tag(36, lossless), .. Tag(12, [7, 0]), .. Tag(1, []), .. Tag(0, [])];
            string path = Save(work, "nested", Swf(Timeline(Tag(39, sprite), Tag(1018, [1, 2, 3])), false));
            var candidate = Candidate(path);
            var project = new ExtractionService().Extract(candidate, Path.Combine(work, "nested-out"));
            var wav = project.Assets.Single(asset => asset.Name.EndsWith(".wav", StringComparison.Ordinal));
            Check(File.ReadAllBytes(wav.RawPath).AsSpan().SequenceEqual(GameAudioPorts.MakeWave([33, 99], 1, 44100, 8)),
                "Nested sound stream samples changed.");
            var image = project.Assets.Single(asset => asset.PreviewPath.EndsWith(".png", StringComparison.Ordinal));
            Check(WrappedPictures.DecodePngPixels(File.ReadAllBytes(image.PreviewPath), default).Bgra
                .AsSpan().SequenceEqual(new byte[] { 32, 64, 128, 128 }), "Nested paletted image was not unpremultiplied.");
            var script = project.Assets.Single(asset => asset.Name.EndsWith(".avm1", StringComparison.Ordinal));
            Check(File.ReadAllBytes(script.RawPath).AsSpan().SequenceEqual(new byte[] { 7, 0 }), "Raw actions changed.");
        });
        test("TASK-074 SWF JPEG2 and JPEG3 preserve original JPEG and validate separate alpha", () =>
        {
            byte[] jpeg = Jpeg();
            byte[] withSeparator = [.. jpeg[..2], 255, 217, 255, 216, .. jpeg[2..]];
            byte[] alpha = [4, 0, .. LE32(jpeg.Length), .. jpeg, .. Zlib([87])];
            string path = Save(work, "jpg", Swf(Timeline(Tag(21, [2, 0, .. withSeparator]), Tag(35, alpha)), true));
            var rows = Read(path);
            var raw = rows.Single(row => row.Name.EndsWith(".jpg", StringComparison.Ordinal));
            Check(raw.Decoded.AsSpan().SequenceEqual(jpeg), "JPEG2 changed the image stream.");
            var preview = rows.Single(row => row.PreviewPng != null).PreviewPng!;
            var pixels = WrappedPictures.DecodePngPixels(preview, default).Bgra;
            byte[] encoded = HgJpeg.Decode(jpeg, 1, 1);
            Check(pixels[3] == 87 && Enumerable.Range(0, 3).All(i =>
                pixels[i] == Math.Min(255, (encoded[i] * 255 + 43) / 87)), "JPEG3 premultiplied colors or alpha were not restored.");
        });
        test("TASK-074 SWF checks and rejoins MP3 stream blocks without their seek headers", () =>
        {
            var frame = new byte[417];
            new byte[] { 0xff, 0xfb, 0x90, 0 }.CopyTo(frame, 0);
            byte[] block = [0x80, 4, 0, 0, .. frame];
            byte[] explicitSound = [5, 0, 0x2e, .. LE32(1152), 0, 0, .. frame];
            var rows = Read(Save(work, "mp3", Swf(Timeline(Tag(14, explicitSound), Tag(45, [0, 0x2e, 0x80, 4, 0, 0]),
                Tag(19, block), Tag(1, []), Tag(19, block)), true)));
            Check(rows.Count(row => row.Name.EndsWith(".mp3", StringComparison.Ordinal)) == 2 &&
                rows.Single(row => row.Name.StartsWith("stream_", StringComparison.Ordinal)).Decoded.AsSpan()
                    .SequenceEqual(frame.Concat(frame).ToArray()), "SWF MP3 frame or stream header handling changed.");
        });
        test("TASK-074 SWF reports malformed compressed length or truncated nested tag", () =>
        {
            byte[] zws = Convert.FromBase64String(Zws);
            zws[8]--;
            Reject(Save(work, "bad-zws", zws));
            byte[] nested = [0, 0, 1, 0, .. Tag(14, Sound(7, 0x3c, [48, 128]))[..^3]];
            Reject(Save(work, "bad-sprite", Swf(Timeline(Tag(39, nested)), false)));
        });
        test("TASK-074 SWF keeps good members and reports a retained malformed JPEG", () =>
        {
            byte[] malformed = [2, 0, 255, 216, 255, 217];
            string path = Save(work, "damaged-jpeg", Swf(Timeline(Tag(14, Sound(7, 0x3c, [48, 128])),
                Tag(21, malformed)), false));
            var candidate = Candidate(path);
            var project = new ExtractionService().Extract(candidate, Path.Combine(work, "damaged-jpeg-out"));
            Check(project.Assets.Any(asset => asset.Name.EndsWith(".wav", StringComparison.Ordinal)),
                "A damaged JPEG suppressed a valid SWF member.");
            var raw = project.Assets.Single(asset => asset.Name.EndsWith(".tag-21.bin", StringComparison.Ordinal));
            var coverage = project.Document.PackageCoverage.Single(row => row.Format == "SWF");
            Check(File.ReadAllBytes(raw.RawPath).SequenceEqual(malformed) && raw.State.Contains("JPEG") &&
                coverage.RejectedEntries == 1 && coverage.Unexported == 0 && coverage.Warning.Contains("JPEG"),
                "Retained JPEG bytes or issue was not accounted for.");
        });
    }

    private static GameCandidate Candidate(string path)
    {
        var result = new GameScanner().Scan(Path.GetDirectoryName(path)!);
        return result.Candidates.SingleOrDefault(c => c.CanExtract && c.PackageReaders.GetValueOrDefault(path) == "SWF")
            ?? throw new InvalidOperationException("SWF did not enter normal extraction.");
    }

    private static ResourceSlice[] Read(string path)
    {
        _ = Candidate(path);
        return CatalogArchives.Read(path, "SWF", default, (_, name, error) => throw new InvalidOperationException(name + " " + error),
            Path.GetDirectoryName(path)!).ToArray();
    }

    private static void Reject(string path)
    {
        var scan = new GameScanner().Scan(Path.GetDirectoryName(path)!);
        Check(!scan.Candidates.Any(candidate => candidate.PackageReaders.GetValueOrDefault(path) == "SWF") &&
            scan.ReaderTrials.Any(trial => trial.Reader.EndsWith("SwfOpener", StringComparison.Ordinal)),
            "Malformed SWF was accepted or its directory failure was lost.");
    }

    private static byte[] Sound(byte id, byte format, byte[] pcm) => [id, 0, format, .. LE32(pcm.Length), .. pcm];

    private static byte[] Timeline(params byte[][] tags) =>
        [8, 0, 0, 24, 1, 0, .. tags.SelectMany(tag => tag), .. Tag(1, []), .. Tag(0, [])];

    private static byte[] Swf(byte[] body, bool compressed) =>
        [(byte)(compressed ? 'C' : 'F'), (byte)'W', (byte)'S', 13, .. LE32(body.Length + 8), .. (compressed ? Zlib(body) : body)];

    private static byte[] Tag(int code, byte[] body)
    {
        int field = code << 6 | Math.Min(63, body.Length);
        byte[] header = [(byte)field, (byte)(field >> 8)];
        return body.Length < 63 ? [.. header, .. body] : [.. header, .. LE32(body.Length), .. body];
    }

    private static byte[] LE32(int value)
    {
        byte[] data = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(data, value);
        return data;
    }

    private static byte[] Zlib(byte[] bytes)
    {
        using var result = new MemoryStream();
        using (var compressed = new ZLibStream(result, CompressionLevel.Fastest, leaveOpen: true)) compressed.Write(bytes);
        return result.ToArray();
    }

    private static byte[] Jpeg()
    {
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr24, null, new byte[] { 19, 51, 200 }, 3);
        var encoder = new JpegBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var result = new MemoryStream();
        encoder.Save(result);
        return result.ToArray();
    }

    private static string Save(string work, string name, byte[] bytes)
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(work, name)).FullName, name + ".swf");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void Check(bool pass, string error)
    {
        if (!pass) throw new InvalidOperationException(error);
    }
}
