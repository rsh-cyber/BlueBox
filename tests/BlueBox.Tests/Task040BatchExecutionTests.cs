using System.Diagnostics;
using System.IO;
using BlueBox.Core;

internal static class Task040BatchExecutionTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task040-execution", Guid.NewGuid().ToString("N"));

        test("TASK-040 批量 PNG 保留联合画布与逐像素透明度", () =>
        {
            string home = Folder(work, "blend");
            var body = Layer(home, "body", 3, 2, [200, 0, 0, 255], -2, 1);
            var red = Layer(home, "red", 2, 2, [0, 0, 200, 128], 0, 0, 128);
            var green = Layer(home, "green", 2, 2, [0, 160, 0, 255]);
            string output = Path.Combine(home, "output");
            var result = Execute(Plan([body, red], [body, green]), output);
            Check(result is { Total: 2, Succeeded: 2, Failed: 0, Skipped: 0, Cancelled: false } &&
                result.Errors.Count == 0 && result.OutputFiles.Count == 2, "批量生成结果不完整。");
            var pixels = MultiLayerPortraitComposer.ReadPng(result.OutputFiles[0], default);
            Check(pixels is { Width: 4, Height: 3 }, "负坐标与不同图层尺寸的联合画布有误。");
            Check(Pixel(pixels, 0, 0).SequenceEqual(new byte[] { 0, 0, 0, 0 }) &&
                Pixel(pixels, 2, 1).SequenceEqual(new byte[] { 150, 0, 50, 255 }) &&
                Pixel(pixels, 3, 0).SequenceEqual(new byte[] { 0, 0, 200, 64 }), "预乘换算、混合顺序或透明区有误。");
            Check(File.ReadAllBytes(result.OutputFiles[0]).SequenceEqual(MultiLayerPortraitComposer.RenderPng([body, red])) &&
                SafeFiles.HashFile(result.OutputFiles[0]) != SafeFiles.HashFile(result.OutputFiles[1]), "批量输出与单图像素不一致，或两组输入生成了相同图片。");
        });

        test("TASK-040 批量按不透明面积把面部放在素体之上", () =>
        {
            string home = Folder(work, "sort");
            var body = Layer(home, "body", 2, 2, [255, 0, 0, 255]);
            var face = Layer(home, "face", 1, 1, [0, 0, 255, 255]);
            var result = Execute(Plan([face, body]), Path.Combine(home, "output"), sort: true);
            var pixels = MultiLayerPortraitComposer.ReadPng(result.OutputFiles.Single(), default);
            Check(Pixel(pixels, 0, 0).SequenceEqual(new byte[] { 0, 0, 255, 255 }) &&
                Pixel(pixels, 1, 1).SequenceEqual(new byte[] { 255, 0, 0, 255 }), "素体盖住了面积更小的面部。");
        });

        test("TASK-040 图层解码失败后继续下一组合", () =>
        {
            string home = Folder(work, "decode-error");
            var valid = Layer(home, "valid", 1, 1, [0, 0, 63, 255]);
            string damaged = Path.Combine(home, "damaged.png");
            File.WriteAllBytes(damaged, [137, 80, 78, 71, 13, 10, 26, 10]);
            string output = Path.Combine(home, "output");
            var reported = new List<string>();
            var result = Execute(Plan([valid with { ImagePath = damaged }], [valid]), output,
                progress: new InlineProgress(value => reported.Add(value.Message)));
            Check(result is { Succeeded: 1, Failed: 1, Cancelled: false } && result.Errors.Count == 1 &&
                result.Errors[0].Contains("job_1.png", StringComparison.Ordinal) &&
                Directory.EnumerateFiles(output).Single() == result.OutputFiles.Single() &&
                Path.GetFileName(result.OutputFiles.Single()) == "job_2.png", "解码失败没有按组合隔离。");
            Check(reported.SequenceEqual(new[] { "", "job_2.png" }), "进度把失败任务当成了已写入文件。");
        });

        test("TASK-040 备用渲染器返回非 PNG 时保留下一组合", () =>
        {
            string home = Folder(work, "invalid-output");
            string output = Path.Combine(home, "output");
            var picture = Layer(home, "body", 1, 1, [40, 0, 0, 255]);
            int attempt = 0;
            var result = Execute(Plan([picture], [picture]), output, render: (layers, token) =>
                ++attempt == 1 ? "GIF89a"u8.ToArray() : MultiLayerPortraitComposer.RenderPng(layers, token));
            Check(result is { Failed: 1, Succeeded: 1 } &&
                Path.GetFileName(result.OutputFiles.Single()) == "job_2.png" && Directory.EnumerateFiles(output).Count() == 1,
                "保存了非 PNG 内容，或渲染失败后没有继续下一组合。");
        });

        test("TASK-040 渲染中取消保留已完整写入的 PNG", () =>
        {
            string home = Folder(work, "cancel");
            var picture = Layer(home, "body", 1, 1, [255, 0, 0, 255]);
            string output = Path.Combine(home, "output");
            using var cancel = new CancellationTokenSource();
            int renderCount = 0;
            var completed = new List<int>();
            var result = Execute(Plan([picture], [picture], [picture]), output,
                render: (layers, token) =>
                {
                    var png = MultiLayerPortraitComposer.RenderPng(layers, token);
                    if (++renderCount == 2) cancel.Cancel();
                    return png;
                }, progress: new InlineProgress(value => completed.Add(value.Current)), token: cancel.Token);
            Check(result is { Total: 3, Succeeded: 1, Failed: 0, Skipped: 2, Cancelled: true } &&
                renderCount == 2 && completed.Contains(1) && !completed.Contains(2), "取消没有及时停止后续生成。");
            string saved = Directory.EnumerateFiles(output).Single();
            Check(saved == result.OutputFiles.Single() && MultiLayerPortraitComposer.ReadPng(saved, default).Width == 1,
                "取消后缺少已完成 PNG，或留下临时文件。");
        });

        test("TASK-040 启动前取消不创建输出目录", () =>
        {
            string home = Folder(work, "pre-cancel");
            var picture = Layer(home, "body", 1, 1, [40, 0, 0, 255]);
            string output = Path.Combine(home, "output");
            var result = Execute(Plan([picture]), output, token: new CancellationToken(true));
            Check(result is { Total: 1, Succeeded: 0, Skipped: 1, Failed: 0, Cancelled: true } &&
                result.OutputFiles.Count == 0 && !Directory.Exists(output), "启动前取消后仍创建了目录或记录了失败。");
        });

        test("TASK-040 执行前拒绝超过硬上限的计划", () =>
        {
            string home = Folder(work, "plan-limit");
            string output = Path.Combine(home, "output");
            var picture = Layer(home, "body", 1, 1, [40, 0, 0, 255]);
            var plan = Plan([picture]) with { TotalCombinations = 2001, MaxCombinations = 2001 };
            Throws<ArgumentException>(() => Execute(plan, output), "执行接受了超出组合硬上限的手动计划。");
            Check(!Directory.Exists(output), "拒绝计划时创建了输出目录。");
        });

        test("TASK-040 源目录和只读导入目录拒绝批量输出", () =>
        {
            string home = Folder(work, "scope");
            string source = Folder(home, "source");
            string imported = Folder(home, "imported");
            string native = Folder(home, "native");
            var image = Layer(home, "body", 1, 1, [40, 0, 0, 255]);
            var plan = Plan([image]);
            var project = new ProjectSession { Root = native, Document = new() { SourceRoot = source } };
            Check(Execute(plan, Path.Combine(native, "合成立绘"), validate: Validate).Succeeded == 1, "原生项目的安全目录不能输出。");
            Throws<ArgumentException>(() => Execute(plan, source, validate: Validate), "允许直接写入源目录。");
            string forbidden = Path.Combine(source, ".", "output");
            Throws<ArgumentException>(() => Execute(plan, forbidden, validate: Validate), "允许写入源目录的子目录。");
            Check(!Directory.Exists(forbidden), "源目录下出现了批量产物目录。");
            project.Root = imported;
            project.Document.Imported = true;
            forbidden = Path.Combine(imported, "output");
            Throws<ArgumentException>(() => Execute(plan, imported, validate: Validate), "允许直接写入只读导入目录。");
            Throws<ArgumentException>(() => Execute(plan, forbidden, validate: Validate), "允许写入只读导入项目的子目录。");
            Check(!Directory.Exists(forbidden), "只读导入项目下出现了批量产物目录。");

            void Validate(string output) => BatchPortraitComposer.ValidateProjectOutputDirectory(project, output);
        });

        test("TASK-040 拒绝目标目录链接及其后代", () =>
        {
            string home = Folder(work, "link");
            string destination = Folder(home, "destination");
            string link = Path.Combine(home, "linked");
            var plan = Plan([Layer(home, "body", 1, 1, [30, 0, 0, 255])]);
            CreateDirectoryLink(link, destination);
            try
            {
                Throws<ArgumentException>(() => Execute(plan, link), "接受了目标目录链接。");
                Throws<ArgumentException>(() => Execute(plan, Path.Combine(link, "output")), "经目录链接创建了目标子目录。");
                Check(!Directory.EnumerateFileSystemEntries(destination).Any(), "通过目录链接写入了 PNG 或目录。");
            }
            finally { Directory.Delete(link); }
        });

        test("TASK-040 冲突检查保护后续组合的输入并保留已有文件", () =>
        {
            string home = Folder(work, "collisions");
            var face = Layer(home, "face", 1, 1, [0, 0, 200, 255]);
            var body = Layer(home, "body_2", 1, 1, [200, 0, 0, 255]);
            body = body with { ImagePath = Path.Combine(home, ".", Path.GetFileName(body.ImagePath)) };
            string unrelated = Path.Combine(home, "body.png");
            File.WriteAllText(unrelated, "保留原文件");
            string originalBody = SafeFiles.HashFile(body.ImagePath);
            var plan = new BatchPortraitPlan(3, [new(1, "body_2.png", [face]), new(2, "body.png", [face]),
                new(3, "last.png", [body])], false, 3);
            var result = Execute(plan, home);
            Check(result is { Succeeded: 2, Failed: 1 } && result.Errors[0].Contains("body_2.png", StringComparison.Ordinal) &&
                result.OutputFiles.Select(Path.GetFileName).SequenceEqual(new[] { "body_3.png", "last.png" }),
                "输入路径没有拒绝，或重名后缀与输入图层冲突。");
            Check(File.ReadAllText(unrelated) == "保留原文件" && SafeFiles.HashFile(body.ImagePath) == originalBody &&
                Directory.EnumerateFiles(home, "*.tmp").Count() == 0, "输入、其他已有文件或临时文件的状态错误。");
        });

        test("TASK-040 并发批量写入同名目标时分配独立文件", () =>
        {
            string home = Folder(work, "concurrent");
            var picture = Layer(home, "body", 1, 1, [1, 2, 3, 255]);
            string output = Folder(home, "output");
            var plan = Plan([picture]);
            var results = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => BatchPortraitComposer.ExecuteAsync(plan, output)))
                .GetAwaiter().GetResult();
            Check(results.All(result => result is { Succeeded: 1, Failed: 0 }) && results.SelectMany(result => result.OutputFiles)
                .Select(file => Path.GetFileName(file)).Order(StringComparer.Ordinal)
                    .SequenceEqual(new[] { "job_1.png", "job_1_2.png", "job_1_3.png", "job_1_4.png" }) &&
                Directory.EnumerateFiles(output).Count() == 4, "并发执行产生了覆盖、失败或临时文件。");
        });

        test("TASK-040 排序和多组合共享备用解码缓存", () =>
        {
            string home = Folder(work, "fallback");
            string custom = Path.Combine(home, "body.other");
            File.WriteAllBytes(custom, new byte[16]);
            var body = new PortraitStackLayer("body", "body", custom, 0, 0);
            var face = Layer(home, "face", 1, 1, [0, 0, 200, 255]);
            int decodes = 0;
            using var cache = new BatchPortraitRenderCache((_, _) =>
            {
                decodes++;
                return new() { Width = 2, Height = 1, Bgra = [190, 0, 0, 255, 220, 0, 0, 255] };
            });
            var plan = Plan([face, body], [face with { Left = 1 }, body]);
            var result = Execute(plan, Path.Combine(home, "output"), render: cache.RenderPng, sort: true, weight: cache.OpaqueWeight);
            Check(result is { Succeeded: 2, Failed: 0 } && decodes == 1 &&
                Pixel(MultiLayerPortraitComposer.ReadPng(result.OutputFiles[1], default), 1, 0)
                    .SequenceEqual(new byte[] { 0, 0, 200, 255 }), "不透明面积和两次写入没有复用备用解码图像。");
        });

        test("TASK-040 缓存释放较早使用的解码图层", () =>
        {
            string home = Folder(work, "cache-limit");
            var layers = Enumerable.Range(0, 129).Select(index =>
            {
                string path = Path.Combine(home, $"body_{index}.other");
                File.WriteAllBytes(path, new byte[16]);
                return new PortraitStackLayer(path, path, path, 0, 0);
            }).ToArray();
            var decoded = new List<string>();
            using var cache = new BatchPortraitRenderCache((path, _) =>
            {
                decoded.Add(path);
                return new() { Width = 1, Height = 1, Bgra = [50, 0, 0, 255] };
            });
            foreach (var layer in layers) Check(cache.OpaqueWeight(layer, default) == 255, "不透明面积有误。");
            cache.RenderPng([layers[^1]], default);
            cache.RenderPng([layers[0]], default);
            Check(decoded.Count == 130 && decoded[^1] == layers[0].ImagePath, "未释放最久不用的图层，或释放了仍在重复使用的图层。");
        });
    }

    private static BatchPortraitPlan Plan(params PortraitStackLayer[][] jobs) => new(jobs.Length,
        jobs.Select((layers, index) => new BatchPortraitJob(index + 1, $"job_{index + 1}.png", layers)).ToArray(), false, jobs.Length);

    private static BatchPortraitResult Execute(BatchPortraitPlan plan, string output,
        Func<IReadOnlyList<PortraitStackLayer>, CancellationToken, byte[]>? render = null, bool sort = false,
        Func<PortraitStackLayer, CancellationToken, long>? weight = null, Action<string>? validate = null,
        IProgress<WorkProgress>? progress = null, CancellationToken token = default) =>
        BatchPortraitComposer.ExecuteAsync(plan, output, render, sort, weight, validate, progress, token).GetAwaiter().GetResult();

    private static PortraitStackLayer Layer(string home, string name, int width, int height, byte[] color,
        int left = 0, int top = 0, int opacity = 255)
    {
        var data = new byte[width * height * 4];
        for (int offset = 0; offset < data.Length; offset += 4) color.CopyTo(data, offset);
        string path = Path.Combine(home, name + ".png");
        File.WriteAllBytes(path, PgdPng.Encode(new() { Width = width, Height = height, Bgra = data }));
        return new(name, name, path, left, top, opacity);
    }

    private static ReadOnlySpan<byte> Pixel(PgdRaster image, int x, int y) => image.Bgra.AsSpan((y * image.Width + x) * 4, 4);

    private static string Folder(string root, string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;

    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-Command",
            "$ErrorActionPreference = 'Stop'; New-Item -ItemType Junction -Path $env:BLUEBOX_BATCH_TEST_LINK -Target $env:BLUEBOX_BATCH_TEST_TARGET | Out-Null" })
            start.ArgumentList.Add(argument);
        start.Environment["BLUEBOX_BATCH_TEST_LINK"] = link;
        start.Environment["BLUEBOX_BATCH_TEST_TARGET"] = target;
        using var process = Process.Start(start) ?? throw new IOException("无法启动目录链接测试。");
        if (!process.WaitForExit(10_000) || process.ExitCode != 0) throw new IOException("无法创建测试目录链接。");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private static void Throws<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidDataException(message);
    }

    private sealed class InlineProgress(Action<WorkProgress> report) : IProgress<WorkProgress>
    {
        public void Report(WorkProgress value) => report(value);
    }
}
