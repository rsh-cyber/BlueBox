using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using BlueBox.Core;

internal static class Task029DecodeTests
{
    // An independent writer encoded a 15×10 BGRA ramp with four block filters,
    // two predictor modes, partial tiles and Golomb quotients using the escape form.
    private const string ColorTlg6 =
        "VExHNi4wAHJhdxoEAAAADwAAAAoAAAAgAgAABQAAAAADHgkc+wEAAIEAAAAA2/gwYnR2trYOBIIgCAIw8QRBEEIIERGRAAAAGHCCEEKIiEiSAAAADAAfQggREZEkAQAAAC7ByO/u7gfKAQAAgTgAAAAnLMvzGNMdMzMbGDuzbdv/A2Dwbdv+fwEAAAQ227b/XwAAABvb/6uqqqqqqqqqqqoKIRERAbQAAAARAABABEE1QVBcotHqRCsLvWDkqqqqCiACAACBAAAAAPt4cRrbunpaBgJBEAQB8PEHQRCEEEJERAIAAAAgAYwgCCGEEBGRBAAAACADnCAIIYQQEZEEAAAAIYGRp5SZmX8AAAADAAAAeWg8YAZBCCFEREQSsQAAAKEDAAAAWmPMzGzb9gAAAAAsZmbbtv8BEwAAAEePBpAAAAAhAAAAAIUhhBARkSQJAAAAQ9E=";

    // Three grayscale tiles with a filter map compressed against the initial LZSS dictionary.
    private const string GrayTlg6 = "VExHNi4wAHJhdxoBAAAAEwAAAAMAAACRAAAAAwAAAAEAAJEAAAARAAAAAFelqqqKa4OHa9u2kkQB";

    internal static void Run(string root, Action<string, Action> test)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "task029-decode")).FullName;
        string Source(string name, byte[] bytes)
        {
            string path = Path.Combine(folder, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        test("TASK-029 decode auto 识别改名 TLG5 并写出指定 PNG", () =>
        {
            string input = Source("蓝匣.tlg5.bin", Tlg5());
            string output = Path.Combine(folder, "图像.png");
            var files = Decode(input, output, "tlg", 0, folder);
            var png = files.Single();
            Image(png, "图像.png", 1, 1, [10, 7, 19, 255], folder);
            Require(File.ReadAllBytes(input).AsSpan().SequenceEqual(Tlg5()), "TLG5 原件字节发生变化。");
            DateTime lastWrite = File.GetLastWriteTimeUtc(output);
            var repeated = Decode(input, output, "tlg", 0, folder).Single();
            Require(repeated.GetProperty("sha256").GetString() == png.GetProperty("sha256").GetString() &&
                File.GetLastWriteTimeUtc(output) == lastWrite, "既有同内容 PNG 无法重用。");
        });

        test("TASK-029 decode TLG6 恢复 RGBA、块边界及 Golomb 转义", () =>
        {
            string input = Source("tile.tlg6.bin", Convert.FromBase64String(ColorTlg6));
            string output = Path.Combine(folder, "tlg6-tiles");
            var png = Decode(input, output, "tlg", 0, output).Single();
            byte[] pixels = new byte[15 * 10 * 4];
            int at = 0;
            for (int y = 0; y < 10; y++)
            for (int x = 0; x < 15; x++)
            {
                pixels[at++] = (byte)(130 + 2 * x - y);
                pixels[at++] = (byte)(20 + x + y);
                pixels[at++] = (byte)(8 + 2 * y);
                pixels[at++] = (byte)(126 - 3 * x + y);
            }
            Image(png, "tile.tlg6.png", 15, 10, pixels, output);
        });

        test("TASK-029 decode TLG0 内封装的灰度 TLG6 写出不透明 PNG", () =>
        {
            byte[] raw = Convert.FromBase64String(GrayTlg6);
            byte[] wrapper = new byte[15 + raw.Length];
            "TLG0.0\0sds\x1a"u8.CopyTo(wrapper);
            BinaryPrimitives.WriteInt32LittleEndian(wrapper.AsSpan(11), raw.Length);
            raw.CopyTo(wrapper, 15);
            string input = Source("gray.payload", wrapper);
            string output = Path.Combine(folder, "gray.png");
            var png = Decode(input, output, "tlg", 0, folder, "tlg").Single();
            byte[] pixels = new byte[19 * 3 * 4];
            int at = 0;
            for (int y = 0; y < 3; y++)
            for (int x = 0; x < 19; x++)
            {
                pixels[at++] = (byte)(44 - 2 * x + y);
                pixels[at++] = (byte)(44 - 2 * x + y);
                pixels[at++] = (byte)(44 - 2 * x + y);
                pixels[at++] = 255;
            }
            Image(png, "gray.png", 19, 3, pixels, folder);
        });

        test("TASK-029 decode auto 以 TGA 内外尺寸识别无魔数 PGD", () =>
        {
            byte[] data = new byte[46];
            data[8] = 1; data[12] = 1; data[26] = 2;
            data[36] = 1; data[38] = 1; data[40] = 32; data[41] = 0x28;
            new byte[] { 13, 37, 250, 192 }.CopyTo(data, 42);
            string input = Source("classic.tga-wrapper", data);
            string output = Path.Combine(folder, "classic-pgd");
            var png = Decode(input, output, "pgd", 0, output).Single();
            Image(png, "classic.png", 1, 1, [13, 37, 250, 192], output);
        });

        test("TASK-029 decode auto 核验无魔数 G00 压缩长度与画布", () =>
        {
            string input = Source("siglus.raw", [0, 1, 0, 1, 0, 12, 0, 0, 0, 3, 0, 0, 0, 1, 22, 123, 7]);
            string output = Path.Combine(folder, "g00-result");
            var png = Decode(input, output, "g00", 0, output).Single();
            Image(png, "siglus.png", 1, 1, [22, 123, 7, 255], output);
        });

        test("TASK-029 decode G00 多区域成套发布且拒绝单文件目标", () =>
        {
            string input = Source("siglus-regions.raw", G00Regions());
            string output = Path.Combine(folder, "g00-regions");
            var files = Decode(input, output, "g00", 0, output);
            Require(files.Length == 2, "G00 区域输出数不符。");
            Image(files[0], "siglus-regions.0000.png", 1, 1, [12, 22, 33, 44], output);
            Image(files[1], "siglus-regions.0001.png", 1, 1, [55, 66, 77, 88], output);

            string file = Path.Combine(folder, "g00-ambiguous.png");
            Decode(input, file, "", 1, folder);
            Require(!File.Exists(file), "G00 单文件冲突留下了部分图集。");
        });

        test("TASK-029 decode auto 以 RIFF WebP 魔数解析改名图像", () =>
        {
            byte[] fixture = Convert.FromBase64String("UklGRjwAAABXRUJQVlA4IDAAAADQAQCdASoEAAQAAQAcJaACdLoB+AADsAD+7ylH/nYNiXa8c//voB70A96Af4IAAAA=");
            string input = Source("still.g00", fixture);
            string output = Path.Combine(folder, "webp-result");
            var png = Decode(input, output, "webp", 0, output).Single();
            Size(png, 4, 4);
            Require(WrappedPictures.DecodePngPixels(File.ReadAllBytes(Path.Combine(output, "still.png")), default).Width == 4,
                "WebP 转 PNG 的像素解码未通过。");
        });

        test("TASK-029 decode auto 核验无魔数 NWA 并报告 WAV 元数据", () =>
        {
            string input = Source("nwa-voice.payload", SiglusGameTests.Nwa());
            string output = Path.Combine(folder, "nwa-result");
            var wav = Decode(input, output, "nwa", 0, output).Single();
            Audio(wav, "wav", 1, 8000, 8, 4);
            byte[] bytes = File.ReadAllBytes(Path.Combine(output, "nwa-voice.wav"));
            Require(bytes.Length == 48 && bytes.AsSpan(44).SequenceEqual(new byte[] { 128, 121, 129, 128 }), "NWA PCM 波形不符。");
        });

        test("TASK-029 decode FSB5 PCM 与 Vorbis 走不同输出格式", () =>
        {
            string input = Source("bank-pcm.bin", Task023Fsb5Tests.Bank(1, 8, 0, 3, [0, 128, 255]));
            string output = Path.Combine(folder, "bank.wav");
            Audio(Decode(input, output, "fsb5", 0, folder, "fsb5").Single(), "wav", 1, 44100, 8, 3);
            byte[] pcm = File.ReadAllBytes(output);
            Require(pcm.AsSpan(44).SequenceEqual(new byte[] { 0, 128, 255, 0 }), "FSB5 PCM 数据或 WAV 填充不符。");

            input = Source("bank-vorbis.bin", Task023Fsb5Tests.VorbisToneBank());
            output = Path.Combine(folder, "bank.ogg");
            Audio(Decode(input, output, "fsb5", 0, folder).Single(), "ogg", 1, 44100, null, 3308);
            Require(MappedOggRepair.Validate(File.ReadAllBytes(output), default), "FSB5 Ogg 页校验不符。");
        });

        test("TASK-029 decode LZ4 PSB 以 L2 生成可验证的预览与图集", () =>
        {
            string input = Source("pose-wrapped.bin", Task027PipelineTests.AffineFixture());
            string output = Path.Combine(folder, "psb-lz4");
            var files = Decode(input, output, "psb", 0, output);
            var preview = files.Single(p => Name(p) == "preview.png");
            Image(preview, "preview.png", 2, 1, [0, 0, 255, 128, 255, 0, 0, 128], output);
            var atlas = files.Single(p => Name(p) == "p#a.png");
            Image(atlas, "p#a.png", 2, 1, [0, 0, 255, 255, 255, 0, 0, 255], output);
            Require(files.Any(p => Name(p) == "model.emote.json") && files.Length == 3, "LZ4 PSB 应输出图集、模型与预览各一项。");
            using var model = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output, "model.emote.json")));
            Require(model.RootElement.GetProperty("version").GetInt32() == 2 &&
                model.RootElement.GetProperty("container").GetString() == "LZ4" &&
                model.RootElement.GetProperty("preview").GetProperty("previewFile").GetString() == "preview.png",
                "LZ4 PSB v2 元数据缺少容器或预览证据。");
        });

        test("TASK-029 decode 直读 PSB v2/v3/v4 并报告 L1 回退", () =>
        {
            foreach (int version in new[] { 2, 3, 4 })
            {
                string input = Source($"portrait-{version}.bin", Task026PsbTests.PlainMotionFixture(version));
                string output = Path.Combine(folder, $"psb-v{version}");
                var files = Decode(input, output, "psb", 2, output);
                Require(files.Select(Name).Order().SequenceEqual(new[] { "body#base.png", "model.emote.json" }), "L1 应保留图集和元数据。");
                using var model = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(output, "model.emote.json")));
                Require(model.RootElement.GetProperty("version").GetInt32() == version &&
                    model.RootElement.GetProperty("previewSkipReason").GetString()!.Length != 0, "L1 元数据遗漏版本或回退证据。");
            }
        });

        test("TASK-029 decode PSB v2 零标志表掩码沿用验证后的 viewer 副本", () =>
        {
            byte[] fixture = Task026PsbTests.ProtectedFixture(0xc37a1465);
            string input = Source("portrait-masked.bin", fixture);
            string output = Path.Combine(folder, "psb-masked");
            var files = Decode(input, output, "psb", 2, output);
            Require(files.Any(p => Name(p) == "viewer.psb"), "缺少 v2 查看副本。");
            byte[] viewer = File.ReadAllBytes(Path.Combine(output, "viewer.psb"));
            Require(viewer.AsSpan().SequenceEqual(Task026PsbTests.PlainMotionFixture(2)) && File.ReadAllBytes(input).AsSpan().SequenceEqual(fixture),
                "查看副本或只读源文件与独立样本不符。");
        });

        test("TASK-029 decode 拒绝截断、扩展名伪装与非 PSB 的 LZ4", () =>
        {
            var fixtures = new (string Name, byte[] Data, string Format)[]
            {
                ("extension-only.nwa", "not an audio file"u8.ToArray(), "auto"),
                ("extension-only.tlg", "not an image file"u8.ToArray(), "auto"),
                ("bad-siglus.bin", [0, 1, 0, 1, 0, 12, 0, 0, 0, 5, 0, 0, 0, 1, 22, 123, 7], "g00"),
                ("bad-tlg6.bin", Convert.FromBase64String(ColorTlg6)[..^1], "auto"),
                ("bad-nwa.bin", SiglusGameTests.Nwa()[..^1], "nwa"),
                ("bad-fsb5.bin", "FSB5"u8.ToArray(), "auto"),
                ("foreign-lz4.bin", [4, 34, 77, 24, 0x60, 0x40, 0x82, 4, 0, 0, 0x80, 68, 65, 84, 65, 0, 0, 0, 0], "auto"),
            };
            foreach (var (name, bytes, format) in fixtures)
            {
                string input = Source(name, bytes);
                string output = Path.Combine(folder, name + "-no-output", "nested");
                Decode(input, output, "", 3, output, format);
                Require(!Directory.Exists(Path.GetDirectoryName(output)!), "无效输入产生了输出目录。");
            }
        });

        test("TASK-029 decode 文件冲突时保留 PSB 同目录其他文件并撤销新产物", () =>
        {
            string input = Source("psb-conflict.bin", Task027PipelineTests.AffineFixture());
            string output = Directory.CreateDirectory(Path.Combine(folder, "psb-conflict")).FullName;
            string prior = Path.Combine(output, "preview.png");
            File.WriteAllBytes(prior, "已有预览"u8.ToArray());
            Decode(input, output, "", 3, output);
            Require(Directory.GetFileSystemEntries(output).SequenceEqual(new[] { prior }) && File.ReadAllBytes(prior).AsSpan().SequenceEqual("已有预览"u8),
                "发生输出冲突时改写了旧文件或发布了不完整产物。");
        });

        test("TASK-029 decode 并发 PSB 请求保留完整图集和既有文件", () =>
        {
            string input = Source("psb-repeat.bin", Task027PipelineTests.AffineFixture());
            string output = Directory.CreateDirectory(Path.Combine(folder, "psb-repeat")).FullName;
            string existing = Path.Combine(output, "prior.txt");
            File.WriteAllText(existing, "keep");
            var concurrent = new[]
            {
                Task.Run(() => Decode(input, output, "psb", 0, output)),
                Task.Run(() => Decode(input, output, "psb", 0, output)),
            };
            Task.WaitAll(concurrent);
            Require(concurrent[0].Result.Select(summary => summary.GetRawText()).SequenceEqual(
                concurrent[1].Result.Select(summary => summary.GetRawText())) &&
                Directory.GetFiles(output).Length == 4 && File.ReadAllText(existing) == "keep", "并发输出不完整或改写了既有文件。");
        });

        test("TASK-029 decode 禁止输出覆盖原件", () =>
        {
            byte[] bytes = Tlg5();
            string input = Source("source-overlap.tlg", bytes);
            Decode(input, input, "", 1, folder);
            Require(File.ReadAllBytes(input).AsSpan().SequenceEqual(bytes), "解码输出改写了原件。");
        });
    }

    private static JsonElement[] Decode(string source, string output, string format, int expectedCode, string outputRoot, string option = "auto")
    {
        var run = Task029CliTests.Invoke("decode", source, "--output", output, "--format", option, "--quiet");
        string diagnostic = run.Json.GetRawText();
        Require(run.ExitCode == expectedCode && run.Json.GetProperty("exitCode").GetInt32() == expectedCode &&
            run.Json.GetProperty("ok").GetBoolean() == (expectedCode is 0 or 2), $"解码退出码与信封不符：{diagnostic}");
        if (expectedCode is not (0 or 2)) return [];
        Require((run.Json.GetProperty("warnings").GetArrayLength() > 0) == (expectedCode == 2), "完整结果或部分结果的警告不符。");
        var data = run.Json.GetProperty("data");
        Require(data.GetProperty("format").GetString() == format, $"解码格式不符：{diagnostic}");
        var files = data.GetProperty("outputs").EnumerateArray().ToArray();
        foreach (var file in files)
        {
            string path = Path.Combine(outputRoot, Name(file));
            byte[] bytes = File.ReadAllBytes(path);
            Require(file.GetProperty("bytes").GetInt64() == bytes.Length &&
                file.GetProperty("sha256").GetString() == Convert.ToHexString(SHA256.HashData(bytes)), "解码产物长度或 SHA-256 不符。");
        }
        return files;
    }

    private static byte[] Tlg5() =>
        [.. "TLG5.0\0raw\x1a"u8, 3, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 18, 0, 0, 0,
            1, 1, 0, 0, 0, 3, 1, 1, 0, 0, 0, 7, 1, 1, 0, 0, 0, 12];

    private static byte[] G00Regions()
    {
        const int regionSize = 116 + 92 + 4;
        using var unpacked = new MemoryStream();
        using var regions = new BinaryWriter(unpacked);
        regions.Write(2);
        regions.Write(20); regions.Write(regionSize);
        regions.Write(20 + regionSize); regions.Write(regionSize);
        foreach (byte[] pixel in new byte[][] { [12, 22, 33, 44], [55, 66, 77, 88] })
        {
            regions.Write((ushort)1); regions.Write((ushort)1);
            regions.Write(new byte[112 + 6]);
            regions.Write((ushort)1); regions.Write((ushort)1);
            regions.Write(new byte[82]);
            regions.Write(pixel);
        }

        byte[] bytes = unpacked.ToArray();
        using var source = new MemoryStream();
        using var writer = new BinaryWriter(source);
        writer.Write((byte)2); writer.Write((ushort)2); writer.Write((ushort)1); writer.Write(2);
        writer.Write(new byte[24]);
        writer.Write(1); writer.Write(0); writer.Write(1); writer.Write(new byte[12]);
        writer.Write(8 + bytes.Length + (bytes.Length + 7) / 8);
        writer.Write(bytes.Length);
        for (int at = 0; at < bytes.Length; at += 8)
        {
            int count = Math.Min(8, bytes.Length - at);
            writer.Write((byte)((1 << count) - 1));
            writer.Write(bytes, at, count);
        }
        return source.ToArray();
    }

    private static void Size(JsonElement file, int width, int height) => Require(file.GetProperty("format").GetString() == "png" &&
        file.GetProperty("width").GetInt32() == width && file.GetProperty("height").GetInt32() == height, "解码 PNG 格式或尺寸不符。");

    private static void Image(JsonElement file, string name, int width, int height, byte[] pixels, string root)
    {
        Size(file, width, height);
        Require(Name(file) == name, "PNG 相对路径不符。");
        var decoded = WrappedPictures.DecodePngPixels(File.ReadAllBytes(Path.Combine(root, name)), default);
        Require(decoded.Width == width && decoded.Height == height && decoded.Bgra.AsSpan().SequenceEqual(pixels), "PNG 像素或画布与独立样本不符。");
    }

    private static void Audio(JsonElement file, string format, int channels, int rate, int? bits, int frames) =>
        Require(file.GetProperty("format").GetString() == format && file.GetProperty("channels").GetInt32() == channels &&
            file.GetProperty("sampleRate").GetInt32() == rate && file.GetProperty("sampleFrames").GetInt32() == frames &&
            (bits is {} value ? file.GetProperty("bitsPerSample").GetInt32() == value :
                !file.TryGetProperty("bitsPerSample", out var bps) || bps.ValueKind == JsonValueKind.Null), "音频元数据不符。");

    private static string Name(JsonElement file) => file.GetProperty("relativePath").GetString()!;
    private static void Require(bool condition, string message) => Task029CliTests.Require(condition, message);
}
