using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Core.Workflows;

internal static class Task039CoreCompositionTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        root = Path.Combine(root, "task039-core", Guid.NewGuid().ToString("N"));

        test("TASK-039 多于两层时保留联合画布、负坐标、超出底图的像素和透明留白", () =>
        {
            var dir = Path.Combine(root, "task039-union");
            Directory.CreateDirectory(dir);
            PortraitStackLayer[] layers =
            [
                new("body", "身体", WritePng(dir, "body", 2, 2, [0,0,255,255, 0,0,255,255, 0,0,255,255, 0,0,255,255]), 0, 0),
                new("left", "左侧", WritePng(dir, "left", 1, 1, [255,0,0,255]), -2, 1),
                new("face", "面部", WritePng(dir, "face", 2, 1, [0,255,0,255, 0,255,0,255]), 1, -1),
                new("hidden", "透明", WritePng(dir, "hidden", 1, 1, [255,255,255,255]), 3, 2, 0)
            ];
            var bounds = MultiLayerPortraitComposer.GetCanvas([(0, 0, 2, 2), (-2, 1, 1, 1), (1, -1, 2, 1), (3, 2, 1, 1)]);
            Require(bounds == new PortraitCanvas(-2, -1, 6, 4), "联合画布原点或尺寸不符。");
            var result = Read(MultiLayerPortraitComposer.RenderPng(layers));
            Require(result is { Width: 6, Height: 4 }, "PNG 尺寸不符。");
            Require(PixelIs(result, 0, 2, [255,0,0,255]) && PixelIs(result, 2, 1, [0,0,255,255]) &&
                PixelIs(result, 4, 0, [0,255,0,255]), "有图层被裁切或偏移不符。");
            Require(PixelIs(result, 1, 0, [0,0,0,0]) && PixelIs(result, 5, 3, [0,0,0,0]), "留白或零不透明度没有保持透明。");
        });

        test("TASK-039 单层不透明度先量化有效 Alpha，再准确执行 source-over", () =>
        {
            var dir = Path.Combine(root, "task039-blend");
            Directory.CreateDirectory(dir);
            string body = WritePng(dir, "body", 2, 1, [0,0,255,255, 255,0,0,128]);
            string face = WritePng(dir, "face", 2, 1, [255,0,0,255, 0,0,255,128]);
            var result = Read(MultiLayerPortraitComposer.RenderPng([new("base", "身体", body, 0, 0), new("face", "脸", face, 0, 0, 128)]));
            Require(PixelIs(result, 0, 0, [128,0,127,255]), "不透明底图的半透明像素混合不精确。");
            Require(PixelIs(result, 1, 0, [153,0,102,160]), "未按有效 Alpha 混合两张半透明图层。");
        });

        test("TASK-039 无头多层配方可重开并生成混用 PNG、BMP、JPEG 和 WebP 的图层", () =>
        {
            var project = MakeProject(root, "task039-mixed");
            string bmp = Path.Combine(project.Root, "loose.bmp");
            byte[] bitmap = new byte[58];
            "BM"u8.CopyTo(bitmap);
            BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(2), bitmap.Length);
            BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(10), 54);
            BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(14), 40);
            BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(18), 1);
            BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(22), 1);
            BinaryPrimitives.WriteInt16LittleEndian(bitmap.AsSpan(26), 1);
            BinaryPrimitives.WriteInt16LittleEndian(bitmap.AsSpan(28), 24);
            bitmap[54] = 119;
            File.WriteAllBytes(bmp, bitmap);
            string jpg = Path.Combine(project.Root, "loose.jpg");
            File.WriteAllBytes(jpg, Convert.FromBase64String(
                "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAAAP/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AP//Z"));
            string webp = Path.Combine(project.Root, "loose.webp");
            File.WriteAllBytes(webp, Convert.FromBase64String(
                "UklGRjwAAABXRUJQVlA4IDAAAADQAQCdASoEAAQAAQAcJaACdLoB+AADsAD+7ylH/nYNiXa8c//voB70A96Af4IAAAA="));
            PortraitStackLayer[] layers =
            [
                Layer(project.Assets[0], "body", 0, 0),
                new("bmp", "位图", bmp, -1, 0),
                new("jpg", "照片", jpg, 1, 0),
                new("webp", "纹理", webp, 2, 0)
            ];
            var recipe = ProjectCompositionService.CreateMultiRecipe(project, layers, "混合图层");
            var output = ProjectCompositionService.SaveMultiRecipe(project, recipe);
            var image = Read(File.ReadAllBytes(output.Path));
            Require(image.Width == 7 && image.Height == 4 && PixelIs(image, 0, 0, [119,0,0,255]), "混合图像的尺寸或 BMP 像素错误。");
            project.Document = DataJson.Load<ProjectDocument>(project.ProjectFile);
            var rebuilt = ProjectCompositionService.Run(project, requested: true);
            Require(rebuilt.Generated == 1 && rebuilt.Failed == 0 && output.Sha256 == SafeFiles.HashFile(output.Path), "无头配方重开没有重现相同 PNG。");
        });

        test("TASK-039 图层权重按 Alpha 求和且相同权重稳定排序", () =>
        {
            byte[] pngPixels = [45,23,0,255, 0,0,0,127, 255,255,255,0];
            var raster = new PgdRaster { Width = 3, Height = 1, Bgra = pngPixels };
            var weight = MultiLayerPortraitComposer.ComputeOpaqueWeight(raster);
            Require(weight == 382 && MultiLayerPortraitComposer.ComputeOpaqueWeight(pngPixels) == weight, "Alpha 权重错误。");
            PortraitStackLayer[] layers = [new("tie1", "A", "", 0, 0), new("empty", "B", "", 0, 0),
                new("body", "C", "", 0, 0, 0), new("tie2", "D", "", 0, 0)];
            var sorted = MultiLayerPortraitComposer.AutoSortLayers(layers, layer => layer.Key switch
            {
                "empty" => 0,
                "body" => weight + 1,
                _ => weight
            });
            Require(sorted.Select(layer => layer.Key).SequenceEqual(["body", "tie1", "tie2", "empty"]), "权重降序、平局稳定性或排序对图层当前不透明度的独立性不符。");
        });

        test("TASK-039 联合边界验证在内存分配前拒绝越界、无效尺寸和不透明度", () =>
        {
            Require(MultiLayerPortraitComposer.GetCanvas([(-32768, 0, 1, 1), (32768, 0, 1, 1)]).Width == 65537,
                "合法的正负坐标边界没有纳入联合画布。");
            Throws<InvalidDataException>(() => MultiLayerPortraitComposer.GetCanvas([(int.MinValue, 0, 1, 1)]));
            Throws<InvalidDataException>(() => MultiLayerPortraitComposer.GetCanvas([(0, 32769, 1, 1)]));
            Throws<InvalidDataException>(() => MultiLayerPortraitComposer.GetCanvas([(0, 0, 8000, 4001)]));
            Throws<InvalidDataException>(() => MultiLayerPortraitComposer.GetCanvas([(0, 0, 0, 1)]));
            Throws<InvalidDataException>(() => MultiLayerPortraitComposer.GetCanvas([]));
            Throws<InvalidDataException>(() => MultiLayerPortraitComposer.RenderPng([new("a", "A", "", 0, 0, 256)]));
            Throws<OperationCanceledException>(() => MultiLayerPortraitComposer.RenderPng([], new CancellationToken(true)));
        });

        test("TASK-039 立绘文件建议名保留角色和顺序图层标识并生成安全 PNG 叶名", () =>
        {
            string name = MultiLayerPortraitComposer.BuildSuggestedFileName("凛", [new("body", "身体", "", 0, 0, LayerId: "8"), new("face", "笑脸", "", 0, 0)]);
            Require(name == "凛_8_笑脸.png", "建议文件名丢失角色、图层 ID 或图层名。");
            string unsafeName = MultiLayerPortraitComposer.BuildSuggestedFileName("../A:角色", [new("a", "a|b", "", 0, 0, LayerId: "衣/装")]);
            Require(Path.GetFileName(unsafeName) == unsafeName && !unsafeName.Contains(':') && unsafeName.EndsWith(".png", StringComparison.Ordinal), "建议文件名仍是路径或包含非法符号。");
            _ = SafeFiles.Child(root, MultiLayerPortraitComposer.BuildSuggestedFileName("CON", []));
        });

        test("TASK-039 多层配方保存与重开支持重复素材、项目内散图及旧版 alpha 共存", () =>
        {
            var project = MakeProject(root, "task039-recipes");
            string loose = WritePng(project.Root, "loose", 1, 1, [0,255,0,255]);
            var old = ProjectCompositionService.CreateRecipe(project, project.Assets[0], project.Assets[1], 0, 0, "旧版");
            project.Document.CompositionRecipes.Add(old);
            PortraitStackLayer[] layers = [Layer(project.Assets[0], "base", -1, 0), Layer(project.Assets[1], "face", 1, 0, 128),
                Layer(project.Assets[1], "repeat", 1, 1), new("loose", "项目散图", loose, 0, -1, LayerId: "9")];
            var recipe = ProjectCompositionService.CreateMultiRecipe(project, layers, "新立绘");
            var saved = ProjectCompositionService.SaveMultiRecipe(project, recipe);
            Require(saved.RecipeId == recipe.Id && File.Exists(saved.Path) &&
                SafeFiles.Within(saved.Path, Path.Combine(project.Root, "合成立绘")), "多层保存没有写本项目合成立绘。");
            Require(project.Document.CompositionOutputs.Count == 1, "保存单个多层配方时生成了旧配方。");

            using var manifest = JsonDocument.Parse(File.ReadAllText(project.ProjectFile));
            var savedRecipes = manifest.RootElement.GetProperty("compositionRecipes");
            Require(!savedRecipes[0].TryGetProperty("layers", out _) && savedRecipes[1].GetProperty("layers").GetArrayLength() == 4,
                "旧 alpha 形状被改变，或新配方图层未序列化。");
            Require(savedRecipes[1].GetProperty("layers")[3].GetProperty("relativePath").GetString() == "loose.png", "散图没有记录可重开的相对路径。");
            project.Document = DataJson.Load<ProjectDocument>(project.ProjectFile);
            var resolved = ProjectCompositionService.ResolveMulti(project, project.Document.CompositionRecipes[1]);
            Require(resolved.Count == 4 && resolved[0].Left == -1 && resolved[1].Opacity == 128 && resolved[2].AssetId == resolved[1].AssetId &&
                resolved[3].LayerId == "9" && resolved[3].ImagePath == loose, "新配方重开丢失顺序、坐标、透明度或原图绑定。");
            var legacy = ProjectCompositionService.Resolve(project, project.Document.CompositionRecipes[0]);
            Require(legacy.Background == project.Assets[0] && legacy.Overlay == project.Assets[1], "旧双层配方解析发生变化。");
            var rerun = ProjectCompositionService.Run(project, requested: true);
            Require(rerun.Generated == 2 && rerun.Failed == 0 && project.Document.CompositionOutputs.Count == 2 &&
                project.Document.CompositionOutputs.Single(o => o.RecipeId == recipe.Id).Sha256 == saved.Sha256, "重跑没有同时保留两个配方和原先输出。");
        });

        test("TASK-039 多层配方拒绝跨项目、错误素材路径、相对路径逃逸和已改变的源文件", () =>
        {
            var project = MakeProject(root, "task039-safe");
            var foreign = MakeProject(root, "task039-foreign");
            var valid = Layer(project.Assets[0], "base", 0, 0);
            var recipe = ProjectCompositionService.CreateMultiRecipe(project, [valid], "安全");
            Throws<InvalidDataException>(() => ProjectCompositionService.CreateMultiRecipe(project, [valid with { ImagePath = project.Assets[1].PreviewPath }], "错配"));
            Throws<InvalidDataException>(() => ProjectCompositionService.CreateMultiRecipe(project, [valid with { ImagePath = foreign.Assets[0].PreviewPath, AssetId = null }], "越界"));
            Throws<InvalidDataException>(() => ProjectCompositionService.ResolveMulti(foreign, recipe));
            string loose = WritePng(project.Root, "loose", 1, 1, [0,255,0,255]);
            var pathRecipe = ProjectCompositionService.CreateMultiRecipe(project, [valid with { ImagePath = loose, AssetId = null }], "散图");
            pathRecipe.Layers![0].RelativePath = Path.Combine("..", "task039-foreign", "body.png");
            Throws<InvalidDataException>(() => ProjectCompositionService.ResolveMulti(project, pathRecipe));

            var sha = recipe.Layers![0].Sha256;
            Require(sha == SafeFiles.HashFile(valid.ImagePath), "配方没有记录实际预览文件的 SHA-256。");
            WritePng(project.Root, "body", 1, 1, [2,4,8,255]);
            Throws<IOException>(() => ProjectCompositionService.ResolveMulti(project, recipe));
            Require(ProjectCompositionService.ResolveMulti(project, recipe, checkHashes: false).Count == 1, "关闭哈希校验时图层仍无法解析。");
            project.Document.Imported = true;
            Throws<InvalidOperationException>(() => ProjectCompositionService.CreateMultiRecipe(project, [valid], "只读"));
            Throws<InvalidOperationException>(() => ProjectCompositionService.SaveMultiRecipe(project, recipe));
            Throws<InvalidOperationException>(() => ProjectCompositionService.Run(project, requested: true));
        });

        test("TASK-039 多层保存遇到渲染或清单写入失败会撤回自己的输出", () =>
        {
            var project = MakeProject(root, "task039-save-rollback");
            var recipe = ProjectCompositionService.CreateMultiRecipe(project, [Layer(project.Assets[0], "base", 0, 0)], "回退");
            string previous = SafeFiles.HashFile(project.ProjectFile);
            Throws<IOException>(() => ProjectCompositionService.SaveMultiRecipe(project, recipe, (_, _) => throw new IOException("测试渲染失败")));
            using (File.Open(project.ProjectFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                Throws<UnauthorizedAccessException>(() => ProjectCompositionService.SaveMultiRecipe(project, recipe));
            var outputDir = Path.Combine(project.Root, "合成立绘");
            Require(project.Document.CompositionRecipes.Count == 0 && project.Document.CompositionOutputs.Count == 0 &&
                previous == SafeFiles.HashFile(project.ProjectFile) && (!Directory.Exists(outputDir) || !Directory.EnumerateFiles(outputDir).Any()),
                "失败后留下配方、清单修改、输出图像或临时文件。");
            var saved = ProjectCompositionService.SaveMultiRecipe(project, recipe);
            Require(File.Exists(saved.Path) && DataJson.Load<ProjectDocument>(project.ProjectFile).CompositionRecipes.Single().Id == recipe.Id,
                "清单解除占用后无法重试保存。");
        });
    }

    private static ProjectSession MakeProject(string root, string name)
    {
        var dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        string body = WritePng(dir, "body", 2, 1, [0,0,255,255, 0,0,255,255]);
        string face = WritePng(dir, "face", 1, 1, [255,0,0,255]);
        var project = new ProjectSession { Root = dir, Document = new ProjectDocument { Title = name },
            Assets = [Image("body", body), Image("face", face)] };
        DataJson.Save(project.ProjectFile, project.Document);
        return project;
    }

    private static AssetRecord Image(string id, string path) => new()
    {
        Id = id, Name = Path.GetFileName(path), Kind = "image", RawPath = path, PreviewPath = path
    };

    private static PortraitStackLayer Layer(AssetRecord asset, string key, int x, int y, int opacity = 255) =>
        new(key, asset.Name, asset.PreviewPath, x, y, opacity, asset.Id);

    private static string WritePng(string dir, string name, int width, int height, byte[] pixels)
    {
        string path = Path.Combine(dir, name + ".png");
        File.WriteAllBytes(path, PgdPng.Encode(new PgdRaster { Width = width, Height = height, Bgra = pixels }));
        return path;
    }

    private static PgdRaster Read(byte[] png) => WrappedPictures.DecodePngPixels(png, default);

    private static bool PixelIs(PgdRaster image, int x, int y, ReadOnlySpan<byte> expected) =>
        image.Bgra.AsSpan((y * image.Width + x) * 4, 4).SequenceEqual(expected);

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("缺少预期的 " + typeof(T).Name + "。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
