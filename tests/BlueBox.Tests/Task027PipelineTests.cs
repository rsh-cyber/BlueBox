using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using BlueBox.Core;

internal static class Task027PipelineTests
{
    // Independent v2 writer output. One negative coordinate and two opaque source pixels at 128/255 opacity.
    private const string AffineModel = "eNoLCHZiYGJgYNCAYgZmBgZOINYFYkMgNgViGaAC3ue8jAxUBMo2YCoBRAgJQwUZWZiZmcQYtQy5WR0cWPyD+VgScxn5iniYOflEpHj5WOXEBNmU2TVk1RilpDjUtbTkOdW5NblMNIw0GLVNDXg07Yx4jdxcPMy8+FzsnSz4PfwCHQUEAwN8GCOcg0RC4/x8RYMTk6IYA9LEorOzxMNzC4skJLOKpUqlKzLLZKBuyAT6lCEprSq/sbW9b/L0qQuWrN6wdVtk1L7Dp89fuXrj1j1Sfdo9B0QWngCRu3YhxJPLGIoZGFKyGRjKgVQyA0NqDkN1RlFRUWVdfUNNU3NLbVt6R2eXb09vZv+EiZOysqZMmz9j5qzZfnOz5uUuXLQ4b+my5StWrlq/Zm3euoKNmzZv2X9w+46dewp37y04VFB4oOTI0WPHQ06eunDm7LmSkoslly6XXrv+7GbF7Tt3oQ4o5ZXlZWRiZmFlY+fg5OLm4eXjFxAUEg4WERUTl5CUkpZR5GXj5eLlB/KADAYmqfZp50WZFXkZwZBBkZeJl5kPSDAwiTKKsoDEmSDijLx8MIYojMEDYihAeMy87NzSQJLB2AwuwioFFpGTB3HYBCRBHB5+BRDFxML6j5WRha2BQZSVhZWJ7Q87C8huDhmw3awcrBwgC4RhNnHCGAwQBhsvC4egkIgM2A8sbOycogysjEDzJBlYmUSZQKJs3ALiMkHuTo4WDEn5KZUM2UXZRQy5+SWZ+XkMBfnFqQzFRcn6BfqJDFBDORgY/v//DyQAkoCU/A==";

    internal static void Run(string root, Action<string, Action> test)
    {
        foreach (int version in new[] { 2, 3, 4 })
            test($"TASK-027 LZ4 封装 PSB v{version} 的独立资源保留原件及内部版本证据", () =>
            {
                string folder = Create(root, "lz4-standalone-v" + version);
                byte[] bytes = Wrap(Task026PsbTests.PlainMotionFixture(version));
                string input = Path.Combine(folder, "portrait.psb");
                File.WriteAllBytes(input, bytes);
                var assets = PsbResources.Read(input, CancellationToken.None, (_, _, reason) => throw new InvalidDataException(reason)).ToArray();
                Require(assets[0].Length == bytes.Length && assets[0].Decoded == null && assets[0].ParentResource == null,
                    "独立封装原件被替换。");
                using var metadata = Metadata(assets);
                Require(metadata.RootElement.GetProperty("version").GetInt32() == version &&
                    metadata.RootElement.GetProperty("container").GetString() == "LZ4", "内层版本或封装证明缺失。");
            });

        test("TASK-027 XP3 内 LZ4 PSB 经普通入口成套整理和重开", () =>
        {
            string input = Create(root, "lz4-xp3");
            byte[] wrapped = Wrap(Task026PsbTests.PlainMotionFixture(4));
            File.WriteAllBytes(Path.Combine(input, "resources.xp3"), Xp3Tests.Make("avatars/portrait.psb", wrapped));
            var candidate = new GameScanner().Scan(input).Candidates.Single(game => game.EngineId == "kirikiri");
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "lz4-xp3-output"));
            var report = ProjectOrganizer.Run(project);
            Require(report.Issues.Count == 0 && report.Categories.GetValueOrDefault(DynamicPortraitModels.Category) == 3,
                "外层封装资源没有完整成套归档。");
            var reopened = ProjectRepository.OpenForBrowse(project.Root);
            var primary = reopened.Assets.Single(asset => asset.Name == "avatars/portrait.psb");
            Require(primary.DynamicPortraits?.Single().Summary is { Version: 4, TextureCount: 1 } &&
                primary.DynamicPortraits[0].Evidence.Contains("LZ4", StringComparison.Ordinal) &&
                File.ReadAllBytes(primary.RawPath).AsSpan().SequenceEqual(wrapped), "重开丢失封装证据或原件发生变化。");
            string output = Path.Combine(project.Root, ProjectOrganizer.Folder, DynamicPortraitModels.Category, "portrait");
            Require(File.Exists(Path.Combine(output, "portrait.psb.layers", "body#base.png")), "包内纹理相对路径未保留。");
        });

        test("TASK-027 损坏 LZ4 帧保留已验证的 XP3 原件且不生成模型子项", () =>
        {
            byte[] wrapped = Wrap(Task026PsbTests.PlainMotionFixture(2));
            wrapped[6] ^= 1;
            var original = new ResourceSlice("source.xp3", "portrait.psb", 0, wrapped.Length, wrapped);
            string failure = "";
            var slices = PsbResources.Expand([original], CancellationToken.None, (_, _, why) => failure = why).ToArray();
            Require(slices.SequenceEqual([original]) && failure.Contains("LZ4", StringComparison.Ordinal), "坏帧生成了子项或无诊断。");
        });

        test("TASK-027 明文模型的 PSB 对象、纹理和合成图贯通整理与项目重开", () =>
        {
            var project = MakePreviewProject(root, "affine-integration");
            var report = ProjectOrganizer.Run(project);
            Require(report.Issues.Count == 0 && report.Categories.GetValueOrDefault(DynamicPortraitModels.Category) == 4,
                "默认姿态未作为同套模型资源整理。");
            var reopened = ProjectRepository.OpenForBrowse(project.Root);
            var primary = reopened.Assets.Single(asset => asset.Name == "portraits/pose.psb");
            var summary = primary.DynamicPortraits!.Single().Summary!;
            Require(summary.PreviewFile == "pose.psb.layers/preview.png" && summary.PreviewWidth == 2 && summary.PreviewHeight == 1,
                "重开后没有精确关联到默认姿态预览。");
            string filename = Path.Combine(project.Root, ProjectOrganizer.Folder, DynamicPortraitModels.Category, "pose", "pose.psb.layers", "preview.png");
            var raster = WrappedPictures.DecodePngPixels(File.ReadAllBytes(filename), CancellationToken.None);
            Require(raster.Width == 2 && raster.Height == 1 && raster.Bgra.AsSpan().SequenceEqual(new byte[] { 0,0,255,128,255,0,0,128 }),
                "合成图与静态材质、透明度不一致。");
        });

        test("TASK-027 旧版模型元数据继续提取时保留旧原件并升级未编辑的整理副本", () =>
        {
            var project = MakePreviewProject(root, "affine-migrate");
            var metadata = project.Assets.Single(asset => asset.State == PsbResources.ModelMetadataTag);
            string oldPath = metadata.RawPath;
            var legacy=DataJson.Load<PsbModelMetadata>(oldPath) with
                {Container=null,Preview=null,PreviewSkipReason=null,PreviewRendererRevision=0};
            byte[] legacyBytes = JsonSerializer.SerializeToUtf8Bytes(legacy, DataJson.Options);
            File.WriteAllBytes(oldPath, legacyBytes);
            metadata.Sha256 = SafeFiles.HashFile(oldPath);
            metadata.DecodedSize = metadata.StoredSize = legacyBytes.Length;
            var image = project.Assets.Single(DynamicPortraitModels.IsGeneratedPreview);
            project.Assets.Remove(image);
            File.Delete(image.RawPath);
            project.Document.AssetCount = project.Assets.Count;
            ProjectRepository.WriteAssetIndex(project);
            DataJson.Save(project.ProjectFile, project.Document);
            Require(ProjectOrganizer.Run(project).Issues.Count == 0, "预备的旧 L1 整理未成功。");

            var game = new GameScanner().Scan(project.Document.SourceRoot).Candidates.Single(candidate => candidate.EngineId == "kirikiri");
            var upgraded = new ExtractionService().Extract(game, project.Root);
            var updatedReport = ProjectOrganizer.Run(upgraded);
            var updated = upgraded.Assets.Single(asset => asset.State == PsbResources.ModelMetadataTag);
            Require(updatedReport.Issues.Count == 0 && upgraded.Assets.Count == 4 &&
                File.ReadAllBytes(oldPath).AsSpan().SequenceEqual(legacyBytes) && updated.RawPath != oldPath,
                "补提破坏旧原件、重复索引或未刷新可证明的派生整理.");
            var repeated = new ExtractionService().Extract(game, project.Root);
            Require(repeated.Assets.Count == 4 && ProjectOrganizer.Run(repeated).Issues.Count == 0, "重复补提未保持幂等。");
        });

        foreach(bool compressed in new[]{false,true})
            test($"TASK-027 同名{(compressed?"压缩":"未压缩")} XP3 原图与生成预览保留独立原件", () =>
            {
                string stem=compressed?"name-clash-packed":"name-clash-plain";
                string input=Create(root,stem);
                const string previewName="portraits/pose.psb.layers/preview.png";
                byte[] image=PgdPng.Encode(new PgdRaster {Width=1,Height=1,Bgra=[0,255,0,255]},CancellationToken.None);
                File.WriteAllBytes(Path.Combine(input,"models.xp3"),Xp3Tests.MakeOrdinary(
                    ("portraits/pose.psb",AffineFixture(),false),(previewName,image,compressed)));
                var game=new GameScanner().Scan(input).Candidates.Single(candidate=>candidate.EngineId=="kirikiri");
                var project=new ExtractionService().Extract(game,Path.Combine(root,stem+"-output"));
                var stored=project.Assets.Single(asset=>asset.Name==previewName && asset.ParentResource==null);
                var preview=project.Assets.Single(DynamicPortraitModels.IsGeneratedPreview);
                Require(stored.Id!=preview.Id && stored.RawPath!=preview.RawPath && File.ReadAllBytes(stored.RawPath).AsSpan().SequenceEqual(image),
                    "派生预览与封包原图冲突。");
                Require(ProjectOrganizer.Run(project).Issues.Count==0 &&
                    project.Document.PackageCoverage.Single().Exported==2,"同名 PNG 破坏成套整理或覆盖计数。");
            });

        test("TASK-027 XP3 受保护条目与未通过校验的扩展名分开报告", () =>
        {
            string input = Create(root, "protected-coverage");
            byte[] script = Enumerable.Repeat((byte)17, 8192).ToArray();
            File.WriteAllBytes(Path.Combine(input, "unavailable.xp3"), Xp3Tests.Make("scene.psb", script, transform: true, badHash: true));
            File.WriteAllBytes(Path.Combine(input, "readable.xp3"), Xp3Tests.Make("entry.txt", "readable example"u8.ToArray()));
            var candidate = new GameScanner().Scan(input).Candidates.Single(game => game.EngineId == "kirikiri");
            var inventory=Xp3Archive.InspectDirectory(Path.Combine(input,"unavailable.xp3"));
            Require(inventory.Entries==1 && inventory.ProtectedByExtension.GetValueOrDefault(".psb")==1,
                "目录清点应保留原始保护标志。");
            var project = new ExtractionService().Extract(candidate, Path.Combine(root, "protected-coverage-output"));
            JsonElement coverage = DataJson.Load<JsonElement>(Path.Combine(project.Root, "诊断", "封包覆盖报告.json"));
            var protectedArchive = coverage.GetProperty("packages").EnumerateArray().Single(r => r.GetProperty("source").GetString() == "unavailable.xp3");
            var details = protectedArchive.GetProperty("xp3Protection");
            Require(details.GetProperty("protectedEntries").GetInt32() == 1 &&
                details.GetProperty("unverifiedByExtension").GetProperty(".psb").GetInt32() == 1 &&
                details.GetProperty("status").GetString() == "profile-unverified" &&
                details.GetProperty("configurationHint").GetString()!.Contains("Xp3Cx.user.json", StringComparison.Ordinal), "缺少精确保护状态或配置指引。");
            var plain = coverage.GetProperty("packages").EnumerateArray().Single(r => r.GetProperty("source").GetString() == "readable.xp3");
            Require(!plain.TryGetProperty("xp3Protection", out _) && project.Assets.All(a => a.Name != "scene.psb"), "将明文误报为受保护或导出了坏条目。");
        });
    }

    internal static ProjectSession MakePreviewProject(string root,string name,bool secondModel=false)
    {
        string input=Create(root,name+"-input");
        byte[] fixture=AffineFixture();
        byte[] archive=secondModel?Xp3Tests.MakeOrdinary(("portraits/pose.psb",fixture,false),("portraits/second.psb",fixture,false)):
            Xp3Tests.Make("portraits/pose.psb",fixture);
        File.WriteAllBytes(Path.Combine(input,"models.xp3"),archive);
        var game=new GameScanner().Scan(input).Candidates.Single(candidate=>candidate.EngineId=="kirikiri");
        return new ExtractionService().Extract(game,Path.Combine(root,name+"-output"));
    }

    internal static byte[] AffineFixture()
    {
        using var fixture=new MemoryStream(Convert.FromBase64String(AffineModel));
        using var zip=new ZLibStream(fixture,CompressionMode.Decompress);
        using var psb=new MemoryStream();
        zip.CopyTo(psb);
        return Wrap(psb.ToArray());
    }

    private static string Create(string root, string name)
    {
        string directory = Path.Combine(root, name);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static JsonDocument Metadata(ResourceSlice[] slices) =>
        JsonDocument.Parse(slices.Single(slice => slice.Decoder == PsbResources.ModelMetadataTag).Decoded!);

    private static byte[] Wrap(byte[] psb)
    {
        // A standard independent LZ4 frame with an uncompressed 64 KiB block.
        if (psb.Length > 65536) throw new InvalidDataException("Test PSB too large for one block.");
        var frame = new byte[psb.Length + 15];
        new byte[] { 4, 34, 77, 24, 0x60, 0x40, 0x82 }.CopyTo(frame, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(7), 0x80000000u | (uint)psb.Length);
        psb.CopyTo(frame, 11);
        return frame;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
