using System.IO;
using System.Text.Json;

internal static partial class Task062InspectAndProbeTests
{
    private static void RunProbe(string work, Action<string, Action> test)
    {
        test("TASK-062 filtered paging preserves rare targets beyond 256 hits and through window boundaries", () =>
        {
            byte[] payload = new byte[70_000];
            for (int i = 0; i < 300; i++) Convert.FromHexString("789C03").CopyTo(payload, i * 16);
            "OggS\0\x02"u8.CopyTo(payload.AsSpan(65_533));
            "RIFF\x24\0\0\0WAVE"u8.CopyTo(payload.AsSpan(69_987));
            string path = WriteProbeFixture(work, "paged-signatures.bin", payload);
            var page = ProbeData(path, "signatures", "--max-hits", "256");
            Task029CliTests.Require(page.GetProperty("scanComplete").GetBoolean() &&
                !page.GetProperty("detailsComplete").GetBoolean() && page.GetProperty("truncated").GetBoolean() &&
                page.GetProperty("omittedByType").GetProperty("OGG").GetInt32() == 1 &&
                page.GetProperty("nextOffset").ValueKind == JsonValueKind.Null &&
                page.GetProperty("nextDetailSkip").GetInt32() == 256, "Lost details confused with unscanned bytes.");
            string id = page.GetProperty("sourceId").GetString()!;
            var next = ProbeData(path, "signatures", "--detail-skip", "256", "--source-id", id);
            Task029CliTests.Require(next.GetProperty("hits").GetArrayLength() == 46 &&
                next.GetProperty("hits")[0].GetProperty("offset").GetInt64() == page.GetProperty("nextDetailOffset").GetInt64() &&
                next.GetProperty("detailsComplete").GetBoolean(), "Next page must expose omitted positions only.");
            var limited = ProbeData(path,"signatures","--total-bytes","65536","--types","OGG,WAV");
            Task029CliTests.Require(limited.GetProperty("totalHits").GetInt32()==0 &&
                !limited.GetProperty("scanComplete").GetBoolean() && limited.GetProperty("detailsComplete").GetBoolean() &&
                limited.GetProperty("requestedRangeComplete").GetBoolean() && limited.GetProperty("nextOffset").GetInt32()==65525,
                "A bounded search must not report full source coverage.");
            var resumed = ProbeData(path,"signatures","--types","OGG,WAV","--offset","65525","--source-id",id);
            Task029CliTests.Require(resumed.GetProperty("totalHits").GetInt32()==2,
                "A manually resumed scan must include headers crossing the prior window.");
            var audio = ProbeData(path, "signatures", "--scan-bytes", "65536", "--total-bytes", "134217728", "--types", "OGG,WAV");
            Task029CliTests.Require(audio.GetProperty("windows").GetInt32() == 2 &&
                audio.GetProperty("totalHits").GetInt32() == 2 && !audio.GetProperty("truncated").GetBoolean() &&
                audio.GetProperty("hits").EnumerateArray().Select(h=>h.GetProperty("offset").GetInt32()).SequenceEqual([65533,69987]),
                "Filter must run before capping the result and retain both cross-window and trailing signatures.");
            using var client = new Task031McpClient(work);
            client.Initialize();
            var mcp = client.Call("bluebox_probe", new { path, mode = "signatures", types = "OGG,WAV", totalBytes = 134217728, scanBytes = 65536 })
                .GetProperty("data");
            Task029CliTests.Require(mcp.GetProperty("hits").GetRawText() == audio.GetProperty("hits").GetRawText() &&
                mcp.GetProperty("sourceId").GetString() == id, "MCP and CLI disagree on filtered positions.");
            File.WriteAllBytes(path, payload[..^1]);
            ExpectProbeRejected(path, "signatures", "source-id", "--source-id", id);
            ExpectProbeRejected(path, "signatures", "total-bytes", "--total-bytes", "134217729");
            ExpectProbeRejected(path, "signatures", "types", "--types", "INVALID");
            ExpectProbeRejected(path, "signatures", "source-id", "--detail-skip", "1");
        });

        test("TASK-062 literal and ASCII evidence stays distinct and bounded", () =>
        {
            byte[] bytes = new byte[65_600];
            var pattern = Enumerable.Range(0,64).Select(x=>(byte)(x+32)).ToArray();
            pattern.CopyTo(bytes,65_515);
            string path = WriteProbeFixture(work, "literal-window.bin", bytes);
            var sample = ProbeData(path, "signatures", "--types", "LITERAL,ASCII", "--literal-hex", Convert.ToHexString(pattern),
                "--strings-min", "5", "--scan-bytes", "65536", "--total-bytes", "65600");
            Task029CliTests.Require(sample.GetProperty("totalHits").GetInt32() == 2 &&
                sample.GetProperty("hits").EnumerateArray().All(h=>h.GetProperty("offset").GetInt64()==65515) &&
                sample.GetProperty("hits")[1].GetProperty("sample").GetString()!.Length == 64, "Raw markers and text conflated.");
            var noAudio = ProbeData(path, "signatures", "--types", "OGG,WAV");
            Task029CliTests.Require(noAudio.GetProperty("totalHits").GetInt32() == 0, "Abundant ASCII is not audio.");
            var empty = ProbeData(path, "signatures", "--offset", "65600");
            Task029CliTests.Require(empty.GetProperty("scannedBytes").GetInt32() == 0 &&
                empty.GetProperty("scanComplete").GetBoolean(), "Empty final window was not complete.");
            ExpectProbeRejected(path, "signatures", "literal-hex", "--literal-hex", string.Join(',', Enumerable.Repeat("01",33)));
            ExpectProbeRejected(path, "signatures", "literal-hex", "--literal-hex", new string('A',130));
            ExpectProbeRejected(path, "signatures", "strings-min", "--strings-min", "0");
        });

        test("TASK-062 probe slices resolve anchors and return aligned integer hints", () =>
        {
            string path = WriteProbeFixture(work, "slice.bin", [0x61, 0x62, 1, 2, 3, 4, 5, 6, 7, 8, 0x59, 0x5A]);
            var head = ProbeData(path, "slice", "--offset", "2", "--length", "8", "--struct-hint");
            CheckProbeSlice(head, "head", 12, 2, 2, 8, false, "0102030405060708", "........");
            var hint = head.GetProperty("structHint");
            Task029CliTests.Require(hint.GetProperty("u32Le").EnumerateArray().Select(value => value.GetUInt32())
                .SequenceEqual(new uint[] { 0x04030201, 0x08070605 }) &&
                hint.GetProperty("u32Be").EnumerateArray().Select(value => value.GetUInt32())
                    .SequenceEqual(new uint[] { 0x01020304, 0x05060708 }) &&
                hint.GetProperty("u64Le").EnumerateArray().Select(value => value.GetUInt64())
                    .SequenceEqual(new ulong[] { 0x0807060504030201 }), "The aligned unsigned interpretations are incorrect.");

            var tail = ProbeData(path, "slice", "--anchor", "tail", "--offset", "1", "--length", "3");
            CheckProbeSlice(tail, "tail", 12, 1, 8, 3, false, "070859", "..Y");
            Task029CliTests.Require(tail.GetProperty("structHint").ValueKind == JsonValueKind.Null, "An optional structure hint was returned by default.");
            var shortTail = ProbeData(path, "slice", "--anchor", "tail", "--offset", "3", "--length", "20");
            CheckProbeSlice(shortTail, "tail", 12, 3, 0, 9, true, "616201020304050607", "ab.......");
            var eof = ProbeData(path, "slice", "--offset", "12", "--length", "2");
            CheckProbeSlice(eof, "head", 12, 12, 12, 0, true, "", "");

            string pe = WriteProbeFixture(work, "slice-pe.exe", MakeInspectPeImage());
            var overlay = ProbeData(pe, "slice", "--anchor", "pe-overlay", "--offset", "4", "--length", "6");
            CheckProbeSlice(overlay, "pe-overlay", 0xA54, 4, 0xA04, 6, false, "424F582D4F56", "BOX-OV");
        });

        test("TASK-062 probe rejects invalid options and anchors outside the file", () =>
        {
            string path = WriteProbeFixture(work, "range.bin", [1, 2, 3]);
            ExpectProbeRejected(path, "unsupported", "unsupported");
            ExpectProbeRejected(path, "slice", "middle", "--anchor", "middle");
            ExpectProbeRejected(path, "slice", "length", "--length", "0");
            ExpectProbeRejected(path, "slice", "length", "--length", "4097");
            ExpectProbeRejected(path, "slice", "offset", "--offset", "-1");
            ExpectProbeRejected(path, "slice", "offset", "--offset", "9223372036854775807");
            ExpectProbeRejected(path, "slice", "offset", "--anchor", "tail", "--offset", "4");
            ExpectProbeRejected(path, "slice", "PE Overlay", "--anchor", "pe-overlay");
            string peWithoutOverlay = WriteProbeFixture(work, "without-overlay.exe", MakeInspectPeImage()[..0xA00]);
            ExpectProbeRejected(peWithoutOverlay, "slice", "PE Overlay", "--anchor", "pe-overlay");
            ExpectProbeRejected(path, "signatures", "scan-bytes", "--scan-bytes", "0");
            ExpectProbeRejected(path, "signatures", "scan-bytes", "--scan-bytes", "67108865");
            ExpectProbeRejected(path, "signatures", "max-hits", "--max-hits", "0");
            ExpectProbeRejected(path, "signatures", "max-hits", "--max-hits", "257");
            ExpectProbeRejected(path, "xor-scan", "sample-bytes", "--sample-bytes", "15");
            ExpectProbeRejected(path, "xor-scan", "sample-bytes", "--sample-bytes", "65537");
            ExpectProbeRejected(path, "slice", "sample-bytes", "--sample-bytes", "15");
        });

        test("TASK-062 probe counts signatures past the hit cap and across a read boundary", () =>
        {
            var bytes = new byte[65_600];
            Convert.FromHexString("89504E470D0A1A0A").CopyTo(bytes, 13);
            "OggS\0\x02"u8.CopyTo(bytes.AsSpan(64));
            "RIFF\x24\0\0\0WAVE"u8.CopyTo(bytes.AsSpan(113));
            "OggS\0\x04"u8.CopyTo(bytes.AsSpan(211));
            Convert.FromHexString("789C03").CopyTo(bytes, 509);
            Convert.FromHexString("789C07").CopyTo(bytes, 713);
            Convert.FromHexString("789D03").CopyTo(bytes, 917);
            Convert.FromHexString("28B52FFD").CopyTo(bytes, 1153);
            "CRILAYLA"u8.CopyTo(bytes.AsSpan(65_533));
            Convert.FromHexString("89504E470D0A1A0A").CopyTo(bytes, 65_570);
            string path = WriteProbeFixture(work, "signatures.bin", bytes);

            var data = ProbeData(path, "signatures", "--scan-bytes", "65580", "--max-hits", "6");
            Task029CliTests.Require(data.GetProperty("scanStart").GetInt64() == 0 &&
                data.GetProperty("scannedBytes").GetInt32() == 65_580 && data.GetProperty("totalHits").GetInt32() == 7 &&
                data.GetProperty("truncated").GetBoolean(),
                "The scan extent, cross-boundary detection, or total count differs from the fixture.");
            var counts = data.GetProperty("countsByType");
            Task029CliTests.Require(counts.GetProperty("PNG").GetInt32() == 2 && counts.EnumerateObject().Count() == 6,
                "Counts must include every hit, including hits beyond the detail limit.");
            var hits = data.GetProperty("hits").EnumerateArray().ToArray();
            Task029CliTests.Require(hits.Select(hit => hit.GetProperty("signature").GetString())
                    .SequenceEqual(new[] { "PNG", "OGG", "WAV", "ZLIB", "ZSTD", "CRILAYLA" }) &&
                hits.Select(hit => hit.GetProperty("offset").GetInt64()).SequenceEqual(new long[] { 13, 64, 113, 509, 1153, 65_533 }) &&
                hits[0].GetProperty("gapFromPrevious").ValueKind == JsonValueKind.Null &&
                hits.Skip(1).Select(hit => hit.GetProperty("gapFromPrevious").GetInt64())
                    .SequenceEqual(new long[] { 51, 49, 396, 644, 64_380 }), "The signature detail order, offsets, or gaps are incorrect.");

            var cut = ProbeData(path, "signatures", "--scan-bytes", "65534");
            Task029CliTests.Require(cut.GetProperty("scannedBytes").GetInt32() == 65_534 && cut.GetProperty("totalHits").GetInt32() == 5,
                "A partial signature outside the scan window was counted.");
            var tail = ProbeData(path, "signatures", "--anchor", "tail", "--offset", "2", "--scan-bytes", "32");
            Task029CliTests.Require(tail.GetProperty("scanStart").GetInt64() == 65_566 && tail.GetProperty("scannedBytes").GetInt32() == 32 &&
                tail.GetProperty("totalHits").GetInt32() == 1 && tail.GetProperty("hits")[0].GetProperty("offset").GetInt64() == 65_570,
                "Tail scanning did not stop at the requested distance from the end.");
        });

        test("TASK-062 probe distinguishes public header variants from malformed lookalikes", () =>
        {
            var fixtures = new (string Signature, byte[] Header)[]
            {
                ("JPEG", [0xFF, 0xD8, 0xFF, 0xE0]), ("JPEG", [0xFF, 0xD8, 0xFF, 0xE1]),
                ("JPEG", [0xFF, 0xD8, 0xFF, 0xDB]), ("JPEG", [0xFF, 0xD8, 0xFF, 0xEE]),
                ("BMP", [0x42, 0x4D, 58, 0, 0, 0, 0, 0, 0, 0, 54, 0, 0, 0]),
                ("WebP", "RIFF\x24\0\0\0WEBP"u8.ToArray()), ("TLG", "TLG0.0"u8.ToArray()),
                ("TLG", "TLG5.0"u8.ToArray()), ("TLG", "TLG6.0"u8.ToArray()),
                ("Gale", "Gale103"u8.ToArray()), ("Gale", "Gale107"u8.ToArray()), ("Gale", "GaleX200"u8.ToArray()),
                ("FSB5", "FSB5"u8.ToArray()), ("AVI", "RIFF\x24\0\0\0AVI "u8.ToArray()),
                ("MP4", "\0\0\0\u0018ftypisom"u8.ToArray()),
                ("ZIP", "PK\x03\x04"u8.ToArray()), ("LZ4", [0x04, 0x22, 0x4D, 0x18]), ("PSB", "PSB\0"u8.ToArray())
            };
            var invalid = new byte[][]
            {
                [0xFF, 0xD8, 0xFF, 0xE2], [0x42, 0x4D, 58, 0, 0, 0, 1, 0, 0, 0, 54, 0, 0, 0],
                [0x42, 0x4D, 0xFF, 0xFF, 0xFF, 0xFF, 0, 0, 0, 0, 54, 0, 0, 0], "Gale109"u8.ToArray(),
                [0, 0, 0, 24, (byte)'f', (byte)'t', (byte)'y', (byte)'p', 1, 2, 3, 4]
            };
            var bytes = new byte[(fixtures.Length + invalid.Length) * 64];
            int start = 0;
            foreach (byte[] header in fixtures.Select(fixture => fixture.Header).Concat(invalid))
            {
                header.CopyTo(bytes, start);
                start += 64;
            }
            var data = ProbeData(WriteProbeFixture(work, "signature-variants.bin", bytes), "signatures");
            Task029CliTests.Require(data.GetProperty("hits").EnumerateArray().Select(hit => hit.GetProperty("signature").GetString())
                .SequenceEqual(fixtures.Select(fixture => fixture.Signature)) && !data.GetProperty("truncated").GetBoolean(),
                "The detected public format variants differ from the fixture.");
        });

        test("TASK-062 probe finds XOR evidence in a public header and a resource table", () =>
        {
            byte[] png = new byte[56];
            Convert.FromHexString("89504E470D0A1A0A").CopyTo(png, 21);
            for (int i = 21; i < 53; i++) png[i] ^= 0xA7;
            var image = ProbeData(WriteProbeFixture(work, "xor-image.bin", png), "xor-scan",
                "--anchor", "tail", "--offset", "3", "--sample-bytes", "32");
            Task029CliTests.Require(image.GetProperty("sampleOffset").GetInt64() == 21 && image.GetProperty("sampleBytes").GetInt32() == 32,
                "The XOR mode used a different anchor window.");
            var imageCandidate = image.GetProperty("candidates").EnumerateArray().Single();
            Task029CliTests.Require(imageCandidate.GetProperty("keyHex").GetString() == "A7" &&
                imageCandidate.GetProperty("matchedMarkers").EnumerateArray().Any(marker => marker.GetString() == "PNG") &&
                imageCandidate.GetProperty("previewOffset").GetInt64() == 21 &&
                imageCandidate.GetProperty("previewAscii").GetString()!.StartsWith(".PNG....", StringComparison.Ordinal),
                "The PNG evidence, absolute preview offset, or XOR key differs from the fixture.");

            byte[] table = "assets/gui/title.PNG\0voices/line001.OgG\0"u8.ToArray();
            for (int i = 0; i < table.Length; i++) table[i] ^= 0x5A;
            var directory = ProbeData(WriteProbeFixture(work, "xor-directory.bin", table), "xor-scan");
            var tableCandidate = directory.GetProperty("candidates").EnumerateArray().Single();
            Task029CliTests.Require(tableCandidate.GetProperty("keyHex").GetString() == "5A" &&
                tableCandidate.GetProperty("matchedMarkers").EnumerateArray().Select(marker => marker.GetString()).ToHashSet()
                    .SetEquals(new[] { ".png", ".ogg" }) &&
                tableCandidate.GetProperty("previewAscii").GetString()!.Contains("assets/gui/title.PNG", StringComparison.Ordinal),
                "The resource table key or case-insensitive path evidence differs from the fixture.");

            foreach (var (name, contents, marker) in new[]
            {
                ("compact-names.bin", "a.png\0b.ogg\0c.wav\0", ".wav"),
                ("spaced-path.bin", "assets/Title (1).png\0", ".png")
            })
            {
                var encoded = System.Text.Encoding.ASCII.GetBytes(contents);
                for (int i = 0; i < encoded.Length; i++) encoded[i] ^= 0x5A;
                var result = ProbeData(WriteProbeFixture(work, name, encoded), "xor-scan");
                var candidate = result.GetProperty("candidates").EnumerateArray().Single();
                Task029CliTests.Require(candidate.GetProperty("keyHex").GetString() == "5A" &&
                    candidate.GetProperty("matchedMarkers").EnumerateArray().Any(item => item.GetString() == marker),
                    "A readable resource table with compact or spaced filenames lost its XOR evidence.");
            }
        });

        test("TASK-062 probe gives no XOR guesses for noise or extension-like fragments", () =>
        {
            var bytes = new byte[65_536];
            new Random(62).NextBytes(bytes);
            Convert.FromHexString("89504E470D0A1A0A").CopyTo(bytes, 0);
            ".png"u8.CopyTo(bytes.AsSpan(400));
            "photo.pngExtra"u8.CopyTo(bytes.AsSpan(800));
            var noise = ProbeData(WriteProbeFixture(work, "xor-noise.bin", bytes), "xor-scan", "--sample-bytes", "65536");
            Task029CliTests.Require(noise.GetProperty("candidates").GetArrayLength() == 0,
                "Noise, an unobfuscated marker, or an incomplete resource extension produced a candidate.");

            byte[] incidentalPath = new byte[80];
            Array.Fill(incidentalPath, (byte)1);
            "img/foo.png"u8.CopyTo(incidentalPath.AsSpan(32));
            for (int i = 0; i < incidentalPath.Length; i++) incidentalPath[i] ^= 0x91;
            var isolated = ProbeData(WriteProbeFixture(work, "xor-isolated-path.bin", incidentalPath), "xor-scan");
            Task029CliTests.Require(isolated.GetProperty("candidates").GetArrayLength() == 0,
                "An isolated path in a nonprintable context was enough to claim an XOR candidate.");
        });
    }

    private static string WriteProbeFixture(string work, string name, byte[] bytes)
    {
        string path = Path.Combine(work, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static JsonElement ProbeData(string path, string mode, params string[] options)
    {
        var result = Task029CliTests.Invoke(["probe", path, "--mode", mode, .. options]);
        Task029CliTests.Expect(result, 0, "probe");
        var data = result.Json.GetProperty("data");
        Task029CliTests.Require(data.GetProperty("mode").GetString() == mode && data.GetProperty("path").GetString() == path,
            "The probe result did not name the requested mode and file.");
        return data;
    }

    private static void ExpectProbeRejected(string path, string mode, string reason, params string[] options)
    {
        var result = Task029CliTests.Invoke(["probe", path, "--mode", mode, .. options]);
        Task029CliTests.Require(result.ExitCode is 1 or 3, "Probe accepted an invalid range or option: " + result.Json);
        Task029CliTests.Expect(result, result.ExitCode, "probe");
        Task029CliTests.Require(result.Json.GetProperty("error").GetProperty("message").GetString()!
            .Contains(reason, StringComparison.OrdinalIgnoreCase), "Probe returned an unrelated validation error: " + result.Json);
    }

    private static void CheckProbeSlice(JsonElement data, string anchor, long fileSize, long requestedOffset,
        long absoluteOffset, int size, bool truncated, string hex, string ascii)
    {
        Task029CliTests.Require(data.GetProperty("anchor").GetString() == anchor &&
            data.GetProperty("fileBytes").GetInt64() == fileSize && data.GetProperty("requestedOffset").GetInt64() == requestedOffset &&
            data.GetProperty("absoluteOffset").GetInt64() == absoluteOffset && data.GetProperty("readBytes").GetInt32() == size &&
            data.GetProperty("truncated").GetBoolean() == truncated && data.GetProperty("hex").GetString() == hex &&
            data.GetProperty("ascii").GetString() == ascii, "The selected byte range or slice representation or truncation is incorrect: " + data);
    }
}
