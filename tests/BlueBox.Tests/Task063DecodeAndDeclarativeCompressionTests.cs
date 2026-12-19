using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal static partial class Task063DecodeAndDeclarativeCompressionTests
{
    private const int Limit = 128 * 1024 * 1024;
    private static readonly byte[] Mask = [0xa7, 0x2c, 0x51];
    private static readonly string[] Codecs = ["zlib", "deflate", "zstd", "lz4", "lzss", "crilayla"];

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task063-decode");
        foreach (string tag in new[] { "BGI", "GRD", "GAL" })
            test("TASK-063 auto and explicit legacy decode preserve " + tag + " pixels", () =>
            {
                var (bytes, w, h, pixels) = LegacyFixture(tag);
                foreach (string format in new[] { "auto", "LeGaCy:" + tag.ToLowerInvariant() })
                {
                    bool auto = format == "auto";
                    string name = tag + (auto ? "-auto" : "-explicit");
                    string source = WriteFixture(work, name + (auto ? "." + tag.ToLowerInvariant() : ".bin"), bytes);
                    string output = Path.Combine(work, name + ".png");
                    var invocation = Decode(source, output, format);
                    Expect(invocation, 0, "decode");
                    var row = invocation.Data.GetProperty("outputs")[0];
                    Require(invocation.Data.GetProperty("format").GetString() == "legacy:" + tag &&
                        row.GetProperty("format").GetString() == "png" && row.GetProperty("width").GetInt32() == w &&
                        row.GetProperty("height").GetInt32() == h, "The output did not report the canonical legacy tag and raster.");
                    var raster = WrappedPictures.DecodePngPixels(File.ReadAllBytes(output), default);
                    Require(raster.Width == w && raster.Height == h && raster.Bgra.SequenceEqual(pixels),
                        "The decoded PNG did not preserve the fixture pixels.");
                    Require(File.ReadAllBytes(source).SequenceEqual(bytes), "The input image changed.");
                }
            });

        test("TASK-063 legacy decode rejects an unknown tag and incomplete single-file images", () =>
        {
            var (bgi, _, _, _) = LegacyFixture("BGI");
            string input = WriteFixture(work, "invalid-tag.bgi", bgi);
            string output = Path.Combine(work, "invalid-legacy.png");
            var unknown = Decode(input, output, "legacy:no-such-tag");
            Expect(unknown, 1, "decode");
            Require(unknown.Json.GetProperty("error").GetProperty("message").GetString()!.Contains("no-such-tag", StringComparison.Ordinal),
                "An unknown tag should be reported as an argument error with the supplied tag.");
            Expect(Decode(WriteFixture(work, "incomplete.bgi", bgi[..^1]), output, "legacy:bgi"), 3);

            byte[] indexed = [66, 77, 0, 0, 1, 0, 0, 0, 8, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 12];
            Expect(Decode(WriteFixture(work, "missing-palette.lsg", indexed), output, "auto"), 3);

            var (multiple, _, _, _) = LegacyFixture("GAL");
            BinaryPrimitives.WriteInt32LittleEndian(multiple.AsSpan(27), 2);
            Expect(Decode(WriteFixture(work, "missing-frame.gal", multiple), output, "legacy:GAL"), 3);
            Require(!File.Exists(output), "An incomplete image reached the output.");
        });

        test("TASK-063 an explicit legacy tag must match the input structure", () =>
        {
            string input = WriteFixture(work, "wrong-container.bmp", Bitmap());
            string output = Path.Combine(work, "mislabelled.png");
            Expect(Decode(input, output, "legacy:PIC/SPRITE"), 3, "decode");
            Require(!File.Exists(output), "A normal BMP was accepted as a Sprite PIC container.");
        });

        test("TASK-063 legacy MGR accepts a complete raster and rejects a first-frame-only conversion", () =>
        {
            var input = WriteFixture(work, "single.mgr", Mgr(1));
            string output = Path.Combine(work, "mgr-single.png");
            Expect(Decode(input, output, "legacy:mgr"), 0, "decode");
            Require(WrappedPictures.DecodePngPixels(File.ReadAllBytes(output), default).Bgra.SequenceEqual(new byte[] { 17, 55, 89, 255 }),
                "The complete MGR raster changed.");
            input = WriteFixture(work, "multiple.mgr", Mgr(2));
            output = Path.Combine(work, "mgr-partial.png");
            Expect(Decode(input, output, "legacy:MGR"), 3, "decode");
            Require(!File.Exists(output), "The first MGR image was published as the whole file.");
        });

        test("TASK-063 legacy TIFF accepts one page and rejects multiple IFDs", () =>
        {
            string input = WriteFixture(work, "single.tiff", Tiff(1));
            string output = Path.Combine(work, "tiff-single.png");
            Expect(Decode(input, output, "legacy:TIFF"), 0, "decode");
            Require(WrappedPictures.DecodePngPixels(File.ReadAllBytes(output), default).Bgra.SequenceEqual(new byte[] { 17, 55, 89, 255 }),
                "The complete TIFF page changed.");
            input = WriteFixture(work, "multiple.tiff", Tiff(2));
            output = Path.Combine(work, "tiff-partial.png");
            Expect(Decode(input, output, "auto"), 3, "decode");
            Require(!File.Exists(output), "The first TIFF page was published as the whole file.");
        });

        test("TASK-063 legacy PNG wrappers do not replace APNG with a static first frame", () =>
        {
            string input = WriteFixture(work, "animated.ykg", AnimatedYkg());
            string output = Path.Combine(work, "apng-partial.png");
            Expect(Decode(input, output, "legacy:YKG"), 3, "decode");
            Require(!File.Exists(output), "The legacy wrapper discarded the APNG's animation.");
        });

        test("TASK-063 the 16M legacy raster budget is applied before TLG and PGD allocate", () =>
        {
            const int wide = 4_100, high = 4_096;
            byte[] tlg = new byte[28];
            "TLG5.0\0raw\x1a"u8.CopyTo(tlg);
            tlg[11] = 3;
            BinaryPrimitives.WriteInt32LittleEndian(tlg.AsSpan(12), wide);
            BinaryPrimitives.WriteInt32LittleEndian(tlg.AsSpan(16), high);
            BinaryPrimitives.WriteInt32LittleEndian(tlg.AsSpan(20), high);

            byte[] pgd = new byte[40];
            "GE\x1c\0"u8.CopyTo(pgd);
            BinaryPrimitives.WriteInt32LittleEndian(pgd.AsSpan(12), wide);
            BinaryPrimitives.WriteInt32LittleEndian(pgd.AsSpan(16), high);
            "11_C"u8.CopyTo(pgd.AsSpan(28));
            BinaryPrimitives.WriteInt32LittleEndian(pgd.AsSpan(32), 4 * wide * high);
            var service = new AgentCommands(work);
            foreach (var (extension, tag, data) in new[] { ("tlg", "TLG", tlg), ("pgd", "PGD/11_C", pgd) })
            {
                string source = WriteFixture(work, "oversized-legacy." + extension, data);
                string output = Path.Combine(work, extension + "-over-budget.png");
                long before = GC.GetAllocatedBytesForCurrentThread();
                RejectInvalid(() => service.Decode(source, output, "legacy:" + tag));
                Require(GC.GetAllocatedBytesForCurrentThread() - before < 8L * 1024 * 1024 && !File.Exists(output),
                    "The legacy " + tag + " decoder allocated a raster or expand buffer before applying its pixel cap.");
            }

            BinaryPrimitives.WriteInt32LittleEndian(tlg.AsSpan(12), 1);
            BinaryPrimitives.WriteInt32LittleEndian(tlg.AsSpan(16), 1);
            BinaryPrimitives.WriteInt32LittleEndian(tlg.AsSpan(24), 18);
            BinaryPrimitives.WriteInt32LittleEndian(pgd.AsSpan(12), 1);
            BinaryPrimitives.WriteInt32LittleEndian(pgd.AsSpan(16), 1);
            BinaryPrimitives.WriteInt32LittleEndian(pgd.AsSpan(32), 4);
            BinaryPrimitives.WriteInt32LittleEndian(pgd.AsSpan(36), 6);
            byte[] smallTlg = [.. tlg, 1, 1, 0, 0, 0, 3, 1, 1, 0, 0, 0, 7, 1, 1, 0, 0, 0, 12];
            byte[] smallPgd = [.. pgd, 0, 4, 10, 7, 19, 255];
            foreach (var (path, tag, data) in new[] { ("budget-ok.tlg", "TLG", smallTlg), ("budget-ok.pgd", "PGD/11_C", smallPgd) })
            {
                string source = WriteFixture(work, path, data);
                string output = Path.Combine(work, path + ".png");
                Expect(Decode(source, output, "legacy:" + tag), 0);
                Require(WrappedPictures.DecodePngPixels(File.ReadAllBytes(output), default).Bgra.SequenceEqual(new byte[] { 10, 7, 19, 255 }),
                    "The budgeted reader changed the pixel of the supported " + tag + " fixture.");
            }
        });

        test("TASK-063 db query and capabilities report callable decoder IDs", () =>
        {
            var all = Invoke("db", "query", "--quiet");
            Expect(all, 0, "db query");
            var formats = all.Data.GetProperty("formats").EnumerateArray()
                .ToDictionary(item => item.GetProperty("id").GetString()!, StringComparer.Ordinal);
            foreach (var (id, decoder) in new[] { ("bgi", "legacy:BGI"), ("grd", "legacy:GRD"), ("gal", "legacy:GAL"),
                ("gal/x", "legacy:GAL/X200"), ("hg-2", "legacy:HG2"), ("tlg", "tlg"), ("nwa", "nwa"),
                ("psb-scn", "psb"), ("lz4", "lz4") })
                Require(formats[id].GetProperty("decodeFormat").GetString() == decoder, "Incorrect decodeFormat for " + id);
            foreach (string id in new[] { "xp3", "renpy-rpyc", "kag", "zip" })
                Require(!formats[id].TryGetProperty("decodeFormat", out var unsupported) || unsupported.ValueKind == JsonValueKind.Null,
                    "A container or script advertised a nonexistent standalone decoder.");

            var caps = Invoke("capabilities", "--quiet");
            Expect(caps, 0, "capabilities");
            var ids = caps.Data.GetProperty("decoders").EnumerateArray().Select(item => item.GetProperty("id").GetString()).ToArray();
            Require(new[] { "png", "tlg", "pgd", "g00", "psb", "nwa", "fsb5", "webp", "legacy:*" }.Concat(Codecs).All(ids.Contains),
                "The new capabilities hid an existing decoder or omitted a registered mode.");
        });

        foreach (string codec in Codecs)
            test("TASK-063 " + codec + " decompresses with and without a declared length", () =>
            {
                byte[] body = codec == "crilayla" ? Wave() : "verified decoded bytes"u8.ToArray();
                byte[] packed = CompressFixture(codec, body);
                string source = WriteFixture(work, codec + ".packed", packed);
                string output = Path.Combine(work, codec + ".expanded");
                VerifyOutput(Decode(source, output, codec), output, body, codec == "crilayla" ? "wav" : null);
                foreach (int wrong in new[] { body.Length - 1, body.Length + 1 })
                {
                    string path = output + ".wrong";
                    Expect(Decode(source, path, codec, "--expected-size", Decimal(wrong)), 3, "decode");
                    Require(!File.Exists(path), "An output with a mismatching length was published.");
                }

                ApplyMask(packed);
                string xorSource = WriteFixture(work, codec + ".xor", packed);
                string xorOutput = Path.Combine(work, codec + ".xor-expanded");
                VerifyOutput(Decode(xorSource, xorOutput, codec, "--xor-hex", "A72c51", "--expected-size", Decimal(body.Length)),
                    xorOutput, body, codec == "crilayla" ? "wav" : null);
                Require(File.ReadAllBytes(xorSource).SequenceEqual(packed), "XOR preprocessing changed the source file.");
            });

        test("TASK-063 raw LZ4 requires a size and explicit frame mode preserves raw contents", () =>
        {
            byte[] data = "raw LZ4"u8.ToArray();
            string source = WriteFixture(work, "raw.lz4", [(byte)(data.Length << 4), .. data]);
            string output = Path.Combine(work, "raw-lz4.bin");
            Expect(Decode(source, output, "lz4"), 1, "decode");
            VerifyOutput(Decode(source, output, "lz4", "--expected-size", Decimal(data.Length)), output, data, null);

            string frame = WriteFixture(work, "auto.lz4", CompressFixture("lz4", data));
            string model = Path.Combine(work, "unchanged-auto-psb");
            Expect(Decode(frame, model, "auto"), 3, "decode");
            Require(!Directory.Exists(model), "Auto switched a LZ4-wrapped input from PSB to binary publishing.");
        });

        test("TASK-063 LZSS overlapping matches cannot be clipped to satisfy an external size", () =>
        {
            string input = WriteFixture(work, "overlap.lzss", [0x01, (byte)'Q', 0xee, 0xf4]);
            string output = Path.Combine(work, "overlap.bin");
            VerifyOutput(Decode(input, output, "lzss", "--expected-size", "8"), output, "QQQQQQQQ"u8.ToArray(), null);
            string rejected = Path.Combine(work, "overlap-short.bin");
            Expect(Decode(input, rejected, "lzss", "--expected-size", "7"), 3);
            Require(!File.Exists(rejected), "LZSS shortened a match to reach the asserted output length.");
        });

        test("TASK-063 decompression names directory output from content and reports its head", () =>
        {
            var (bgi, _, _, _) = LegacyFixture("BGI");
            foreach (var (name, data, expectedFormat, suffix) in new[]
            {
                ("square", Png(), "png", ".png"), ("audio", Wave(), "wav", ".wav"), ("bitmap", Bitmap(), "bmp", ".bmp"),
                ("bgi-stream", bgi, "legacy:BGI", ".bin"), ("opaque", new byte[] { 8, 9, 10 }, (string?)null, ".bin")
            })
            {
                string source = WriteFixture(work, name + ".zlib", CompressFixture("zlib", data));
                string directory = Path.Combine(work, name + "-parts");
                string output = Path.Combine(directory, name + suffix);
                VerifyOutput(Decode(source, directory, "zlib"), output, data, expectedFormat);
            }
        });

        test("TASK-063 stream options enforce limits and remain exclusive to explicit codecs", () =>
        {
            string source = WriteFixture(work, "option-source.png", Png());
            var output = Path.Combine(work, "option-result.bin");
            Expect(Decode(source, output, "auto", "--expected-size", "16"), 1, "decode");
            Expect(Decode(source, output, "png", "--xor-hex", "01"), 1, "decode");
            foreach (string invalid in new[] { "0", "-1", Decimal(Limit + 1), "2147483648" })
                Expect(Decode(source, output, "zlib", "--expected-size", invalid), 1, "decode");
            foreach (string invalid in new[] { "F", "0G", new string('a', 130) })
                Expect(Decode(source, output, "zlib", "--xor-hex", invalid), 1, "decode");
            Expect(Decode(WriteFixture(work, "empty.zlib", []), output, "zlib"), 3, "decode");
            string giant = WriteFixture(work, "oversized.zlib", []);
            using (var stream = File.OpenWrite(giant)) stream.SetLength((long)Limit + 1);
            Expect(Decode(giant, output, "zlib"), 3, "decode");
            Require(!File.Exists(output), "An invalid decode command published a file.");
        });

        test("TASK-063 malformed or truncated compression never publishes partial data", () =>
        {
            byte[] plain = "TRUNCATED PAYLOAD"u8.ToArray();
            foreach (string codec in Codecs)
            {
                byte[] data = codec == "crilayla" ? Wave() : plain;
                string input = WriteFixture(work, codec + "-truncated.bin", CompressFixture(codec, data)[..^1]);
                string output = Path.Combine(work, codec + "-partial.bin");
                Expect(Decode(input, output, codec, "--expected-size", Decimal(data.Length)), 3, "decode");
                if (codec != "lzss") Expect(Decode(input, output, codec), 3, "decode");
                Require(!File.Exists(output), "Truncated " + codec + " left an output.");
            }
            string dangling = WriteFixture(work, "dangling-lzss.bin", [0x01]);
            Expect(Decode(dangling, Path.Combine(work, "dangling-expanded.bin"), "lzss"), 3);
        });

        test("TASK-063 unbounded zlib expansion stops at the 128 MiB output budget", () =>
        {
            using var packed = new MemoryStream();
            using (var zip = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            {
                var zero = new byte[64 * 1024];
                for (int written = 0; written < Limit; written += zero.Length) zip.Write(zero);
                zip.WriteByte(0);
            }
            string input = WriteFixture(work, "limit-zlib.bin", packed.ToArray());
            string output = Path.Combine(work, "limit-zlib-expanded.bin");
            var result = Decode(input, output, "zlib");
            Expect(result, 3, "decode");
            Require(result.Json.GetProperty("error").GetProperty("message").GetString()!.Contains("上限", StringComparison.Ordinal) &&
                !File.Exists(output), "The decoder did not reject a stream which expanded beyond the enforced cap.");
        });

        test("TASK-063 stream output respects the staged decode collision contract", () =>
        {
            byte[] body = "must stay intact"u8.ToArray();
            string source = WriteFixture(work, "conflict.zlib", CompressFixture("zlib", body));
            string target = WriteFixture(work, "conflict.bin", [3, 1, 4]);
            Expect(Decode(source, source, "zlib"), 1);
            Expect(Decode(source, target, "zlib"), 3);
            Require(File.ReadAllBytes(target).SequenceEqual(new byte[] { 3, 1, 4 }) &&
                !Directory.EnumerateDirectories(work, ".bluebox-decode-*").Any(), "A conflict replaced data or left a staging directory.");
        });

        test("TASK-063 MCP exposes the tool catalog and invokes the upgraded decode on both frames", () =>
        {
            foreach (bool framed in new[] { false, true })
            {
                string folder = Path.Combine(work, framed ? "mcp-length" : "mcp-lines");
                var (bgi, _, _, pixels) = LegacyFixture("BGI");
                string image = WriteFixture(folder, "original.bin", bgi);
                byte[] payload = Png();
                byte[] packed = CompressFixture(framed ? "lzss" : "zlib", payload);
                ApplyMask(packed);
                string stream = WriteFixture(folder, "blob.bin", packed);
                using var client = new Task031McpClient(folder, quiet: true);
                client.Initialize(contentLength: framed);
                var tools = client.Request("tools/list", contentLength: framed).GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
                Require(tools.Length == Task031McpClient.ToolNames.Length, "Decode should extend an existing MCP tool.");
                var schema = ToolProperties(tools, "bluebox_decode");
                Require(schema.TryGetProperty("xorHex", out _) && schema.GetProperty("expectedSize").GetProperty("maximum").GetInt32() == Limit,
                    "The MCP schema omitted the decode options or output budget.");
                var supported = ToolProperties(tools, "bluebox_local_engine_propose").GetProperty("proposal").GetProperty("properties")
                    .GetProperty("declarativeSpec").GetProperty("properties").GetProperty("compression").GetProperty("enum");
                Require(new[] { "none" }.Concat(Codecs).SequenceEqual(supported.EnumerateArray().Select(v => v.GetString())),
                    "The compression enum was not synchronized with declarative validation.");
                string png = Path.Combine(folder, "mcp-image.png");
                client.Call("bluebox_decode", new { path = image, output = png, format = "legacy:bgi" }, contentLength: framed);
                Require(WrappedPictures.DecodePngPixels(File.ReadAllBytes(png), default).Bgra.SequenceEqual(pixels),
                    "The static raster did not survive MCP dispatch.");
                string result = Path.Combine(folder, "mcp-stream.png");
                JsonElement data = client.Call("bluebox_decode", new
                {
                    path = stream, output = result, format = framed ? "lzss" : "zlib",
                    xorHex = "A72C51", expectedSize = payload.Length
                }, contentLength: framed).GetProperty("data");
                VerifyBytes(data, result, payload, "png");
            }
        });

        RunDeclarative(root, test);
    }

    private static JsonElement ToolProperties(JsonElement[] tools, string name) =>
        tools.Single(tool => tool.GetProperty("name").GetString() == name).GetProperty("inputSchema").GetProperty("properties");

    private static Invocation Decode(string source, string destination, string format, params string[] options) =>
        Invoke(["decode", source, "--output", destination, "--format", format, "--quiet", .. options]);

    private static void VerifyOutput(Invocation call, string path, byte[] data, string? detected)
    {
        Expect(call, 0, "decode");
        VerifyBytes(call.Data, path, data, detected);
    }

    private static void VerifyBytes(JsonElement reply, string path, byte[] data, string? detected)
    {
        var row = reply.GetProperty("outputs").EnumerateArray().Single();
        string? format = row.TryGetProperty("detectedFormat", out var field) ? field.GetString() : null;
        Require(File.ReadAllBytes(path).SequenceEqual(data) && row.GetProperty("relativePath").GetString() == Path.GetFileName(path) &&
            row.GetProperty("bytes").GetInt32() == data.Length && row.GetProperty("sha256").GetString() == SafeFiles.HashFile(path) &&
            row.GetProperty("headHex").GetString() == Convert.ToHexString(data.AsSpan(0, Math.Min(32, data.Length))) &&
            format == detected, "Raw bytes, filename, hash, or decoded content identification differed.");
    }

    private static string Decimal(int n) => n.ToString(CultureInfo.InvariantCulture);
}
