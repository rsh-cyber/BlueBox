using System.Diagnostics;
using System.IO;
using BlueBox.Core;

internal static class Task040BatchPortraitTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task040-batch", Guid.NewGuid().ToString("N"));
        test("TASK-040 自由槽位以图层原点和不透明面积生成 2 × 3 张唯一 PNG", () =>
        {
            string source = Directory.CreateDirectory(Path.Combine(work, "free-source")).FullName;
            byte[][] bodyColors = [[80, 0, 200, 255], [12, 200, 40, 255]];
            byte[][] faceColors = [[0, 90, 255, 255], [225, 200, 20, 255], [240, 40, 70, 255]];
            var bodies = bodyColors.Select((bgra, index) => Option(source, "body" + (index + 1), -2, -1, 2, 2, bgra)).ToArray();
            var faces = faceColors.Select((bgra, index) => Option(source, "face" + (index + 1), -1, 0, 1, 1, bgra)).ToArray();
            var slots = BatchPortraitComposer.BuildFreeSlots([new("表情", faces), new("素体", bodies)]);
            var plan = BatchPortraitComposer.PlanJobs("跨引擎", slots);
            Require(plan is { ExceedsLimit: false, TotalCombinations: 6, Jobs.Count: 6 }, "自由组合数不符。");
            Require(plan.Jobs.All(job => job.Layers[0].Name.StartsWith("face", StringComparison.Ordinal)),
                "测试必须从表情先于素体的槽位顺序开始。");
            string output = Path.Combine(work, "free-output");
            var result = BatchPortraitComposer.ExecuteAsync(plan, output, autoSortByOpaqueWeight: true).GetAwaiter().GetResult();
            Require(result is { Total: 6, Succeeded: 6, Failed: 0, Skipped: 0, Cancelled: false }, "自由批量未完整输出。");
            var colors = new HashSet<string>(StringComparer.Ordinal);
            var fingerprints = new HashSet<string>(StringComparer.Ordinal);
            foreach (string file in result.OutputFiles)
            {
                var raster = WrappedPictures.DecodePngPixels(File.ReadAllBytes(file), CancellationToken.None);
                Require(raster is { Width: 2, Height: 2 }, "自由图层偏移未在联合画布中对齐。");
                Require(bodyColors.Any(bgra => Pixel(raster, 0, 0).SequenceEqual(bgra)),
                    "合成缺少底图像素。");
                Require(faceColors.Any(bgra => Pixel(raster, 1, 1).SequenceEqual(bgra)),
                    "不透明面积排序或表情位置错误。");
                colors.Add(Convert.ToHexString(Pixel(raster, 0, 0)) + Convert.ToHexString(Pixel(raster, 1, 1)));
                fingerprints.Add(SafeFiles.HashFile(file));
            }
            Require(colors.Count == 6 && fingerprints.Count == 6, "组合的像素或 PNG 重复。");
        });

        if (!AtriPortraitFixture.Available)
        {
            Console.WriteLine("SKIP TASK-040 ATRI 请配置 BLUEBOX_TEST_ATRI_PROJECT 或 BLUEBOX_TEST_ATRI_FGIMAGE。");
            return;
        }

        test("TASK-040 ATRI 只读以凜々花 2 套服装 × 3 个表情生成 6 张不同 PNG", () =>
        {
            string output = Path.Combine(work, "atri-output");
            string fixture = AtriPortraitFixture.ProjectDirectory(root);
            Require(!SafeFiles.Within(output, fixture), "真实样本输出须使用独立临时目录。");
            var project = ProjectRepository.Open(fixture);
            var set = KirikiriStandParser.DiscoverInProject(project).Single(item => item.CharacterName == "trir01");
            var info = set.StandInfo ?? throw new InvalidDataException("凜々花缺少服装和表情预设。");
            var dresses = info.Dresses.Take(2).ToArray();
            var faces = info.Faces.Take(3).ToArray();
            Require(dresses.Length == 2 && faces.Length == 3, "真实预设数量不足。");
            var plan = BatchPortraitComposer.PlanJobs(set.CharacterName, BatchPortraitComposer.BuildPresetSlots(set, dresses, faces));
            Require(plan is { TotalCombinations: 6, Jobs.Count: 6, ExceedsLimit: false }, "真实预设组合数量不符。");
            var watch = Stopwatch.StartNew();
            var result = BatchPortraitComposer.ExecuteAsync(plan, output,
                validateOutputDirectory: path => BatchPortraitComposer.ValidateProjectOutputDirectory(project, path)).GetAwaiter().GetResult();
            Require(result is { Total: 6, Succeeded: 6, Skipped: 0, Failed: 0, Cancelled: false, OutputFiles.Count: 6 },
                "ATRI 批量渲染未产生全部预期输出。 " + string.Join(" / ", result.Errors));
            long renderMilliseconds = watch.ElapsedMilliseconds;
            var proof = result.OutputFiles.Select((file, index) =>
            {
                Require(File.Exists(file) && SafeFiles.Within(file, output), "真实 PNG 未写入隔离目录。");
                var raster = WrappedPictures.DecodePngPixels(File.ReadAllBytes(file), CancellationToken.None);
                int visiblePixels = 0;
                for (int alpha = 3; alpha < raster.Bgra.Length; alpha += 4)
                    if (raster.Bgra[alpha] != 0) visiblePixels++;
                Require(visiblePixels > 0, "真实角色 PNG 全透明。");
                var job = plan.Jobs[index];
                return new
                {
                    file = Path.GetFileName(file), raster.Width, raster.Height, visiblePixels,
                    layers = job.Layers.Select(layer => layer.LayerId).ToArray(), sha256 = SafeFiles.HashFile(file)
                };
            }).ToArray();
            Require(proof.Select(file => file.sha256).Distinct(StringComparer.Ordinal).Count() == 6, "不同比例的预设输出重复。");
            DataJson.Save(Path.Combine(work, "atri-batch.json"), new
            {
                set.DisplayName, dresses = dresses.Select(preset => preset.Id), faces = faces.Select(preset => preset.Id),
                plan.TotalCombinations, result.Succeeded, renderMilliseconds, outputs = proof
            });
        });
    }

    private static BatchPortraitOption Option(string root, string name, int left, int top, int width, int height, byte[] pixel)
    {
        string file = Path.Combine(root, name + ".png");
        var bgra = new byte[width * height * 4];
        for (int offset = 0; offset < bgra.Length; offset += 4)
            pixel.CopyTo(bgra.AsSpan(offset, 4));
        File.WriteAllBytes(file, PgdPng.Encode(new() { Width = width, Height = height, Bgra = bgra }));
        return new(name, [new(name, name, file, left, top)]);
    }

    private static ReadOnlySpan<byte> Pixel(PgdRaster image, int x, int y) =>
        image.Bgra.AsSpan((y * image.Width + x) * 4, 4);

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidDataException(message);
    }
}
