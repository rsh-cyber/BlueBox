using System.IO;
using BlueBox.Core;
using static Task029CliTests;

internal static partial class TopicCIntakeCommitTests
{
    private static void PreviewTests(string root, Action<string, Action> test)
    {
        test("TASK-098 host TLG5/6/0 verified PNGs, original retention, byte/file quotas and mid-write disk floor", () =>
        {
            var observations = new List<object>();
            foreach (string mode in new[] { "normal", "file-limit", "byte-limit", "disk-pressure" })
            {
                var packet = Fixture(Area(root));
                var binding = packet.Binding;
                byte[] pixel = [.. "TLG5.0\0raw\x1a"u8, 3, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 18, 0, 0, 0,
                    1, 1, 0, 0, 0, 3, 1, 1, 0, 0, 0, 7, 1, 1, 0, 0, 0, 12];
                byte[] tile = [.. "TLG6.0\0raw\x1a"u8, .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(1),
                    .. BitConverter.GetBytes(1), .. BitConverter.GetBytes(2), .. BitConverter.GetBytes(2),
                    0, 0, .. BitConverter.GetBytes(2), 2];
                byte[] wrapped = [.. "TLG0.0\0sds\x1a"u8, .. BitConverter.GetBytes(pixel.Length), .. pixel];
                var huge = pixel.ToArray();
                BitConverter.GetBytes(32000).CopyTo(huge, 12);
                BitConverter.GetBytes(32000).CopyTo(huge, 16);
                var rows = new List<CoHxReceipt>();
                foreach (byte[] bytes in new[] { pixel, tile, wrapped, pixel[..^1], huge })
                {
                    int index = rows.Count + 1;
                    string name = $"anonymous-{index}.tlg";
                    string hash = SafeFiles.WriteNew(SafeFiles.Child(binding.StagingRoot, "extract/" + name), bytes);
                    var id = packet.Batch.Members[0].Identity with { OuterIndex = index, StoredName = name,
                        ExpectedAdler32 = MappedPayload.Adler(bytes).ToString("X8") };
                    rows.Add(new(id, "verified", bytes.Length, hash, id.ExpectedAdler32, "TLG", name, "anonymous"));
                }
                if (mode == "file-limit") binding = binding with { Budget = binding.Budget with { MaxFiles = 6 } };
                if (mode == "byte-limit") binding = binding with { Budget = binding.Budget with { MaxBytes = rows.Sum(r => r.Bytes) + 1 } };
                var progress = new List<CoStepProgress>();
                bool pressure = false;
                var bridge = new CoTaskCommitBridge(packet.Portable)
                {
                    ProgressReported = progress.Add,
                    Fault = stage => pressure = mode == "disk-pressure" && stage == "tlg-preview",
                    Probe = _ => new("project", pressure ? CoCommitIo.DefaultFloor : 1L << 34, 4096)
                };
                var result = bridge.Finish(binding, CoWritePolicy.CreateProject, false, new(rows.ToArray(), [], null), default);
                if (mode == "disk-pressure")
                {
                    Require(result is { Written: false, FailedStage: "tlg-preview", ErrorCategory: "disk-space-low" }
                        && !Directory.Exists(binding.PlannedOutputRoot), "Low-space preview not stopped: " + result.Status);
                    observations.Add(new { mode, result.FailedStage, result.ErrorCategory, result.Written });
                    continue;
                }
                int expected = mode switch { "normal" => 3, "file-limit" => 1, _ => 0 };
                Require(result.Status == "completed" && result.GeneratedPreviews == expected &&
                    progress.Any(r => r.Stage == "tlg-preview" && r.StageCompletedItems == 5),
                    $"preview {mode} failed: {result.Status} {result.FailedStage} {result.ErrorCategory} {result.GeneratedPreviews}");
                var project = ProjectRepository.Open(binding.PlannedOutputRoot);
                var summary = HostTlgPreviews.Measure(project, default);
                Require(summary == new KirikiriImageReadiness(expected, 0, 5 - expected) &&
                    summary == project.Document.CoExtraction!.ImageReadiness && result.GeneratedPreviewBytes ==
                    project.Assets.Sum(a => a.PreviewByteLength), "Incorrect preview counts: " + summary);
                foreach (var asset in project.Assets)
                {
                    var row = rows.Single(r => "extract/" + r.RelativePath == asset.Name);
                    Require(SafeFiles.HashFile(asset.RawPath) == row.Sha256, "Original changed");
                    using var raw = File.OpenRead(asset.RawPath);
                    using var original = File.OpenRead(SafeFiles.Child(binding.StagingRoot, asset.Id));
                    Require(ProbeSource.WindowsIdentity(raw.SafeFileHandle) != ProbeSource.WindowsIdentity(original.SafeFileHandle),
                        "Unexpected hard link into staging");
                    if (!asset.CanPreview) { Require(asset.Error.Length > 0, "Missing raw-only reason"); continue; }
                    var actual = WrappedPictures.DecodePngPixels(File.ReadAllBytes(asset.PreviewPath), default);
                    Require(SafeFiles.Within(asset.PreviewPath, SafeFiles.Child(project.Root, "PNG")) &&
                        TlgImage.Decode(File.ReadAllBytes(asset.RawPath)).Bgra.SequenceEqual(actual.Bgra), "Wrong PNG pixels");
                }
                observations.Add(new { mode, summary, result.GeneratedPreviewBytes, result.GeneratedPreviews,
                    reasons = project.Assets.Select(a => a.Error).ToArray(), result.ReserveFloorBytes });
            }
            DataJson.Save(Path.Combine(root, "task098-preview.json"), observations);
        });
        if (Environment.GetEnvironmentVariable("BLUEBOX_TEST_098_TLG_PROJECT") is { Length: > 0 } projectPath)
            test("TASK-098 optional read-only TLG and PBD replay in private copy", () => ReplayStand(root, projectPath));
    }

    private static void ReplayStand(string root, string source)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "stand-copy")).FullName;
        var copy = new ProjectSession { Root = work, Document = new() { Engine = "Kirikiri / XP3", CoExtraction = new() } };
        var items = DataJson.ReadLines<AssetRecord>(SafeFiles.CheckProjectPath(source, Path.Combine(source, "assets.jsonl")))
            .Where(a => a.Id.StartsWith("extract/fgimage/", StringComparison.Ordinal) && a.ExternalMediaFormat is "tlg" or "pbd")
            .ToArray();
        Require(items.Length == 2546 && items.All(a => a.SourceBinding?.Source == "fgimage.xp3"), "Source set changed.");
        using var io = new CoCommitIo(root, work, floor: 24L << 30);
        io.EnableHostPreviews(6L << 30, 3000);
        io.Plan(items.Select(a => a.StoredSize), []);
        int tables = 0, verifiedPng = 0;
        foreach (var a in items)
        {
            string raw = SafeFiles.CheckProjectPath(source, SafeFiles.Child(source, "资源/" + a.Id));
            string path = SafeFiles.Child(work, "资源/" + a.Id);
            io.Check(a.StoredSize);
            Require(new FileInfo(raw).Length == a.StoredSize &&
                SafeFiles.CopyRange(raw, 0, a.StoredSize, path, default) == a.Sha256, "Source hash mismatch");
            a.RawPath = path;
            a.KirikiriStandMemberName = "";
            copy.Assets.Add(a);
            if (a.ExternalMediaFormat == "pbd")
            {
                using var stream = File.OpenRead(path);
                var media = ExternalMediaProbe.Inspect(stream, a.Name, a.Sha256, default);
                if (media.Category == "PBD 立绘表") tables++;
                continue;
            }
            HostTlgPreviews.Write(copy, a, io, null, default);
            if (a.PreviewPath.Length == 0) continue;
            var raster = WrappedPictures.DecodePngPixels(File.ReadAllBytes(a.PreviewPath), default);
            Require(raster.Width == a.Width && raster.Height == a.Height, "Reopen failed.");
            verifiedPng++;
        }
        int recipes = KirikiriStandRecipes.Refresh(copy, default);
        var counts = HostTlgPreviews.Measure(copy, default);
        DataJson.Save(Path.Combine(root, "task098-tlg-readonly.json"), new
        {
            originalWrites = 0, mode = "private-copy", inputs = items.Length, tables, verifiedPng, recipes, counts,
            maxPixels = HostTlgPreviews.MaxPixels, maxFileBytes = HostTlgPreviews.MaxBytes,
            largestCanvas = items.Where(a => a.PreviewPath.Length > 0).OrderByDescending(a => (long)a.Width * a.Height)
                .Select(a => new { a.Width, a.Height, a.PreviewByteLength }).FirstOrDefault(),
            io.PreviewBytes, reasons = items.Where(a => a.Error.Length > 0).GroupBy(a => a.Error).ToDictionary(g => g.Key, g => g.Count())
        });
        Require(verifiedPng == 2510 && tables == 36 && recipes == 0 && counts == new KirikiriImageReadiness(2510, 0, 0),
            "Anonymous material was bound or an expected preview was lost.");
    }
}
