using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;
using static Task029CliTests;

internal static partial class TopicCIntakeAuditTests
{
    private static void RegisterFormatDiagnostics(string root, Action<string, Action> test)
    {
        test("TASK-098 format and package summaries replace per-file skips, preserve unverified envelopes and locate WMV originals",
            () => CheckFormatIntake(root));
        test("TASK-098 invalid bytecode sections and text envelopes do not acquire a known container label", () =>
        {
            var bytecode = BytecodeSections();
            var compressed = Task039bStandPresetTests.EncodeTextStream("テスト", 2);
            foreach (var bytes in new[] { bytecode[..7], bytecode[..^1], compressed[..^1],
                         Task039bStandPresetTests.EncodeTextStream("odd", 0)[..^1], new byte[] { 254, 254, 3, 255, 254 } })
                Reject(bytes);
            foreach (int offset in new[] { 12, 16, 44, 48 })
            {
                var damaged = bytecode.ToArray();
                damaged[offset] ^= 1;
                Reject(damaged);
            }
            compressed[21] ^= 1;
            Reject(compressed);

            static void Reject(byte[] bytes)
            {
                using var stream = new MemoryStream(bytes);
                try { _ = ExternalMediaProbe.Inspect(stream, "label.bin", "", default); }
                catch (InvalidDataException) { return; }
                throw new InvalidOperationException("Malformed container acquired a format.");
            }
        });
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_098_READONLY_PROJECT") is { Length: > 0 } project)
            test("TASK-098 optional read-only format replay checks package groups and known container envelopes",
                () => ReplayFormats(root, project));
    }

    private static byte[] BytecodeSections()
    {
        // TJS2100 followed by a 32-byte DATA section and a 16-byte OBJS section.
        byte[] bytes = new byte[60];
        "TJS2100\0"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), bytes.Length);
        "DATA"u8.CopyTo(bytes.AsSpan(12));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 32);
        "OBJS"u8.CopyTo(bytes.AsSpan(44));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(48), 16);
        return bytes;
    }

    private static void CheckFormatIntake(string root)
    {
        string work = Path.Combine(root, "format-review");
        string source = Directory.CreateDirectory(Path.Combine(work, "source")).FullName;
        string stage = Directory.CreateDirectory(Path.Combine(work, "stage")).FullName;
        string portable = Directory.CreateDirectory(Path.Combine(work, "portable")).FullName;
        string output = Path.Combine(work, "project");
        var hints = new Dictionary<string, object>();
        void Add(string name, string package, byte[] data)
        {
            string packagePath = Path.Combine(source, package);
            if (!File.Exists(packagePath)) File.WriteAllText(packagePath, "sample " + package);
            File.WriteAllBytes(Path.Combine(stage, name), data);
            hints.Add(name, new { sourcePackage = package, sourceKind = "member" });
        }

        for (int i = 0; i < 10; i++)
            Add($"item{i}.psb", i < 6 ? "data.xp3" : "patch.xp3", TopicCComposePlanTests.Fixture());
        // External --no-decode retains TLG even when the trusted host would preview it.
        Add("pending.tlg", "data.xp3", "TLG5.0\0raw\x1a"u8.ToArray());
        Add("bytecode.bin", "data.xp3", BytecodeSections());
        for (byte mode = 0; mode <= 2; mode++)
            Add($"text{mode}.txt", "patch.xp3", Task039bStandPresetTests.EncodeTextStream("sample[p]", mode));
        var original = AsfFixture();
        Add("clip.bin", "video.xp3", original);
        string manifest = Path.Combine(stage, ExternalIngest.ManifestName);
        DataJson.Save(manifest, new { schemaVersion = 1, assetHints = hints });
        var plan = ExternalIngest.Prepare(stage, output, portable, manifest, "format sample", "Kirikiri / XP3", source,
            null, false, false, default);
        var intake = ExternalIngest.Run(plan, null, default);
        var reopened = ProjectRepository.Open(output);
        _ = new ProjectBrowseView(reopened, default);
        // A mixed PSB/PIMG package has distinct browse categories but a single wire format.
        reopened.Assets.Single(a => a.Id == "item0.psb").Category = "分层图像";
        var quality = ProjectSourceCoverage.From(reopened).Quality!;
        var formats = quality.Formats!;
        var skipped = intake.Warnings.Where(w => w.Contains("跳过转换")).ToArray();
        Require(skipped.Length == 3 && skipped.All(w => !w.Contains("item")) &&
            formats.DeferredConversions is [{ Package: "data.xp3", Format: "psb", Count: 6 },
                { Package: "data.xp3", Format: "tlg", Count: 1 }, { Package: "patch.xp3", Format: "psb", Count: 4 }] &&
            intake.Issues.Where(i => i.Code == "conversion-deferred").Sum(i => i.Count) == 11 &&
            intake.Issues.Where(i => i.Code == "structure-only").Sum(i => i.Count) == 4,
            "Deferred outputs did not aggregate independently by package and format.");
        var records = reopened.Assets.Where(a => a.ContentVerified == false).ToArray();
        Require(records.Length == 4 && formats.UnverifiedContainers.Length == 4 &&
            records.All(a => a.Package == a.SourceBinding?.Source && a.State.Contains("内容未核验") &&
                a.Error == "" && a.BrowseCategory == a.Category && a.Kind == "other") &&
            records.Single(a => a.Package == "data.xp3").Category == "TJS2 字节码" &&
            Enumerable.Range(0, 3).All(m => records.Any(a => a.Package == "patch.xp3" &&
                a.ExternalMediaFormat == "kirikiri-text-" + m && a.BrowseCategory.Contains($"模式 {m}"))) &&
            quality.BinaryScripts == 0 && quality.TextFiles == 0 && quality.MediaFiles == 1 &&
            reopened.Lines.Count == 0, "A structure was lost or counted as verified content.");
        var video = formats.OriginalVideos.Single();
        Require(video is { Package: "video.xp3", RelativePath: "资源/clip.bin", Format: "wmv" } &&
            video.ConversionHint.Contains("另存 MP4") &&
            File.ReadAllBytes(SafeFiles.Child(output, video.RelativePath)).SequenceEqual(original),
            "No intact video original or transcode guidance.");
        var listing = DataJson.ReadLines<JsonElement>(Path.Combine(output, "整理结果", "资源清单.jsonl"));
        var entry = listing.Single(e => e.GetProperty("id").GetString() == "clip.bin");
        Require(entry.GetProperty("originalRelativePath").GetString() == video.RelativePath &&
            entry.GetProperty("conversionHint").GetString() == video.ConversionHint,
            "WMV manifest did not reference the original.");
        var summary = AgentProjectDiagnostics.Diagnose(reopened, 3, default, portable, summary: true);
        var result = JsonSerializer.SerializeToElement(summary.Data, DataJson.LineOptions)
            .GetProperty("sourceCoverage").GetProperty("formats");
        Require(result.GetProperty("unverifiedCount").GetInt32() == 4 && result.GetProperty("deferredCount").GetInt32() == 11 &&
            result.GetProperty("originalVideoCount").GetInt32() == 1, "Diagnostic counts drifted.");
        DataJson.Save(Path.Combine(root, "task098-format-gates.json"), new { skipped, formats, quality.MediaFiles, quality.BinaryScripts,
            quality.TextFiles, manifestOriginalLocated = true, count = reopened.Assets.Count });
    }

    private static void ReplayFormats(string root, string project)
    {
        string inventory = SafeFiles.CheckProjectPath(project, Path.Combine(project, "assets.jsonl"));
        var rows = new List<AssetRecord>();
        int checkedFiles = 0;
        foreach (var asset in DataJson.ReadLines<AssetRecord>(inventory))
        {
            if (asset.State == IntakeFormatSummary.Deferred) { rows.Add(asset); continue; }
            if (!asset.Id.StartsWith("extract/", StringComparison.Ordinal) ||
                asset.ExternalMediaFormat != "unverified" && asset.ExternalMediaFormat != "wmv") continue;
            string file = SafeFiles.CheckProjectPath(project, SafeFiles.Child(project, "资源/" + asset.Id));
            using var input = File.OpenRead(file);
            byte[] head = new byte[8];
            int count = input.ReadAtLeast(head, head.Length, false);
            if (asset.ExternalMediaFormat != "wmv" && !head.AsSpan(0, count).StartsWith("TJS2"u8) &&
                !KirikiriTextStream.IsEncoded(head.AsSpan(0, count))) continue;
            input.Position = 0;
            Require(asset.StoredSize == input.Length && asset.Sha256 == SafeFiles.HashStream(input, default), "Asset changed.");
            input.Position = 0;
            var media = ExternalMediaProbe.Inspect(input, asset.Name, asset.Sha256, default);
            Require(asset.SourceBinding is { Kind: "member" } &&
                (media.Format == "wmv" && media is { Width: 1920, Height: 1080 } || !media.HasVerifiedContent),
                "Unbound or unexpected structure.");
            checkedFiles++;
            rows.Add(new AssetRecord
            {
                Name = asset.Name, Kind = media.Kind, Category = media.Category, Package = asset.SourceBinding!.Source,
                RawPath = file, ExternalMediaFormat = media.Format, SourceBinding = asset.SourceBinding
            });
        }
        var report = IntakeFormatSummary.Measure(project, rows)!;
        int tjs = rows.Count(a => a.ExternalMediaFormat == "tjs2");
        int text = rows.Count(a => a.ExternalMediaFormat == "kirikiri-text-1");
        int prior = report.DeferredConversions.Sum(g => g.Count);
        Require(prior == 3826 && report.DeferredConversions.Length == 10 && report.OriginalVideos.Length == 7 &&
            checkedFiles == 565 && tjs == 256 && text == 302 && report.UnverifiedContainers.Sum(g => g.Count) == 558,
            $"Third-run count drift: deferred {prior}, groups {report.DeferredConversions.Length}, WMV {report.OriginalVideos.Length}, checked {checkedFiles}, TJS2 {tjs}, text {text}.");
        DataJson.Save(Path.Combine(root, "task098-format-readonly.json"), new
        {
            readOnly = true, historicalDeferredInputs = prior, foldedHistoricalGroups = report.DeferredConversions.Length,
            verifiedFileHashes = checkedFiles, tjs2 = tjs, kirikiriTextMode1 = text, wmv1080p = report.OriginalVideos.Length, report
        });
    }
}
