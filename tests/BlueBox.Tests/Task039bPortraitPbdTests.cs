using System.Diagnostics;
using System.IO;
using BlueBox.Core;

// Both portrait checks reopen the same native project. Explicit but unusable input is a failure, never a skip.
internal static class AtriPortraitFixture
{
    private const string LegacyProject = @"D:\gal解包\06_测试软件输出\ATRI -My Dear Moments- v1.3_20261203_153110";
    private static string? ConfiguredProject => Environment.GetEnvironmentVariable("BLUEBOX_TEST_ATRI_PROJECT");
    private static string? ConfiguredArchive => Environment.GetEnvironmentVariable("BLUEBOX_TEST_ATRI_FGIMAGE");
    private static readonly Dictionary<(string Root, string Archive), string> Extracted = [];
    internal static bool Available => ConfiguredProject != null || ConfiguredArchive != null || Directory.Exists(LegacyProject);

    internal static string ProjectDirectory(string root)
    {
        if (ConfiguredProject is { } folder)
        {
            if (!Path.IsPathFullyQualified(folder) || !File.Exists(Path.Combine(folder, "bluebox.project.json")))
                throw new InvalidDataException("BLUEBOX_TEST_ATRI_PROJECT 须指向已有项目的绝对目录。");
            return Path.GetFullPath(folder);
        }
        if (ConfiguredArchive is not { } archive) return LegacyProject;
        if (!Path.IsPathFullyQualified(archive) || !File.Exists(archive) ||
            !Path.GetFileName(archive).Equals("fgimage.xp3", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("BLUEBOX_TEST_ATRI_FGIMAGE 须指向已有 fgimage.xp3 的绝对路径。");

        archive = Path.GetFullPath(archive);
        string source = Path.GetDirectoryName(archive)!;
        if (SafeFiles.Within(root, source)) throw new InvalidDataException("实包验收的临时目录不得位于游戏目录中。");
        string project;
        lock (Extracted)
        {
            if (!Extracted.TryGetValue((root, archive), out string? existing))
            {
                // Feed only the explicitly selected archive to the normal reader. Do not stage other game files.
                var probe = Xp3Archive.Inspect(archive, 0);
                if (probe.ContentEntries <= 0 || probe.RejectedEntries != 0)
                    throw new InvalidDataException($"ATRI 立绘目录无法完整读取。{probe.Warning}");
                var game = new GameCandidate
                {
                    Root = source, Title = "ATRI", EngineId = "kirikiri", Engine = "Kirikiri / XP3",
                    Packages = [archive], EstimatedEntries = probe.ContentEntries, CanExtract = true,
                    PackageCoverage = [new() { Source = Path.GetFileName(archive), Format = "XP3", DirectoryReadable = true,
                        DirectoryEntries = probe.DirectoryEntries, ContentEntries = probe.ContentEntries }]
                };
                project = Path.Combine(root, "atri-portrait-fixture", Guid.NewGuid().ToString("N"));
                var result = new ExtractionService().Extract(game, project, enableSemantic: false);
                if (result.Assets.Count != probe.ContentEntries || result.Assets.Any(asset => asset.Error.Length > 0))
                    throw new InvalidDataException($"ATRI 立绘资源未完整导出，实际 {result.Assets.Count}/{probe.ContentEntries} 项。");
                Extracted.Add((root, archive), project);
                Console.WriteLine($"ATRI REAL fgimage.xp3 entries={probe.ContentEntries} assets={result.Assets.Count}");
            }
            else project = existing;
        }
        return project;
    }
}

internal static class Task039bPortraitPbdTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Directory.CreateDirectory(Path.Combine(root, "task039b-portraits", Guid.NewGuid().ToString("N"))).FullName;

        test("TASK-039B PBD Dict 画布与嵌套分组保留负坐标、图层 ID 和 PSD 叠放顺序", () =>
        {
            string path = Path.Combine(work, "portrait.pbd");
            var group = new Dictionary<string, object?>
            {
                ["layer_type"] = 2L, ["layer_id"] = 10L, ["name"] = "表情",
                ["children"] = new List<object?> {
                    Row(2, "目", -3, 9, 128), Row(3, "口", 1, 12, 255)
                }
            };
            var basis = Row(1, "素体", 2, 0, 255);
            var rootObject = new Dictionary<string, object?>
            {
                ["canvas"] = new Dictionary<string, object?> { ["width"] = 50L, ["height"] = 60L },
                ["layers"] = new List<object?> { group, basis }
            };
            File.WriteAllBytes(path, Task039bPbdCodecTests.EncodeNs0(rootObject));
            foreach (var suffix in new[] { 1, 2, 3 })
                File.WriteAllBytes(Path.Combine(work, $"portrait_{suffix}.png"),
                    PgdPng.Encode(new() { Width = 1, Height = 1, Bgra = [0, 0, 255, 255] }));

            var set = KirikiriStandParser.Parse(path, KirikiriStandEncoding.ShiftJis);
            Require(set.CanvasWidth == 50 && set.CanvasHeight == 60 && set.Encoding == KirikiriStandEncoding.Auto,
                "PBD 画布元数据或二进制编码标记错误。");
            var eye = set.Layers.Single(layer => layer.LayerId == "2");
            Require(eye is { GroupId: "10", GroupName: "表情", GroupPath: "表情", Left: -3, Top: 9, Opacity: 128, ImagePath: not null },
                "PBD 继承分组、图层 ID、负偏移或透明度读取错误。");
            var order = KirikiriStandPresets.OrderBottomToTop(set, set.Layers).Select(layer => layer.LayerId);
            Require(order.SequenceEqual(["1", "3", "2"]), "PBD 的 PSD 前后顺序颠倒。");

            File.WriteAllBytes(path, Task039bPbdCodecTests.EncodeNs0(new List<object?> { group, basis, basis }));
            try { KirikiriStandParser.Parse(path); }
            catch (InvalidDataException error) when (error.Message.Contains("重复的图层 ID", StringComparison.Ordinal)) { return; }
            throw new InvalidDataException("重复 PBD 图层 ID 未被拒绝。");
        });

        test("TASK-039B 带画布首行的 PSD JSON 保留从前景到背景的源顺序证据", () =>
        {
            string path = Path.Combine(work, "psd.json");
            File.WriteAllText(path, """
                [
                    {"width":100,"height":120},
                    {"layer_type":0,"layer_id":5,"name":"眼睛","left":-1,"top":2,"opacity":255},
                    {"layer_type":0,"layer_id":2,"name":"底图","left":0,"top":0,"opacity":255}
                ]
                """);
            var set = KirikiriStandParser.Parse(path);
            Require(set.CanvasWidth == 100 && set.CanvasHeight == 120 && set.Layers[0].Name == "眼睛",
                "PSD JSON 未保留画布及表内原始条目顺序。");
            Require(KirikiriStandPresets.OrderBottomToTop(set, set.Layers).Select(layer => layer.Name).SequenceEqual(["底图", "眼睛"]),
                "带画布首行的 PSD JSON 没有反转到正确的绘制顺序。");
        });

        if (!AtriPortraitFixture.Available)
        {
            Console.WriteLine("SKIP TASK-039B ATRI 请配置 BLUEBOX_TEST_ATRI_PROJECT 或 BLUEBOX_TEST_ATRI_FGIMAGE。");
            return;
        }

        test("TASK-039B ATRI 原项目发现 45 组以上立绘并识别凜々花和アトリ", () =>
        {
            string fixture = AtriPortraitFixture.ProjectDirectory(root);
            Require(!SafeFiles.Within(work, fixture), "真实样本输出须使用独立临时目录。");
            var watch = Stopwatch.StartNew();
            var project = ProjectRepository.Open(fixture);
            long openMilliseconds = watch.ElapsedMilliseconds;
            watch.Restart();
            var sets = KirikiriStandParser.DiscoverInProject(project);
            long discoverMilliseconds = watch.ElapsedMilliseconds;
            Require(sets.Count >= 45, $"ATRI 仅发现 {sets.Count} 组有图层的坐标表。");
            var ririka = Render("trir01", "凜々花", 3397, 4795);
            var atri = Render("tatr01_l", "アトリ", 2681, 3804);
            DataJson.Save(Path.Combine(work, "atri-verification.json"), new { sets = sets.Count,
                setsWithPresets = sets.Count(set => set.StandInfo is { } info && (info.Dresses.Count > 0 || info.Faces.Count > 0)),
                openMilliseconds, discoverMilliseconds, portraits = new[] { ririka, atri } });

            object Render(string stem, string character, int width, int height)
            {
                var set = sets.Single(value => value.CharacterName == stem);
                Require(set.DisplayName == character + " · " + stem && set.CharacterDisplayName == character,
                    $"{stem} 角色显示名没有关联。");
                Require(set.CanvasWidth == width && set.CanvasHeight == height, $"{stem} 原画布元数据不符。");
                if (set.StandInfo is not { Dresses.Count: > 0, Faces.Count: > 0 } presets)
                    throw new InvalidDataException($"{stem} 的服装及表情预设不完整。");
                var layers = KirikiriStandPresets.BuildDefaultLayers(set);
                var ids = layers.Select(layer => layer.LayerId).ToHashSet(StringComparer.Ordinal);
                Require(layers.Count >= 3 && presets.Dresses[0].LayerIds.Concat(presets.Faces[0].LayerIds).All(ids.Contains),
                    $"{stem} 的默认栈没有组合首个服装与表情。");
                Require(layers.Select(layer => layer.ZOrder).SequenceEqual(layers.Select(layer => layer.ZOrder).Order()),
                    $"{stem} 的默认栈没有遵循 PSD 从底到顶的顺序。");
                var input = layers.Select(layer => new PortraitStackLayer(layer.LayerId, layer.Name,
                    layer.ImagePath ?? throw new InvalidDataException("预设引用了缺失图层。"),
                    layer.Left, layer.Top, layer.Opacity, layer.AssetId, layer.LayerId)).ToArray();
                byte[] png = MultiLayerPortraitComposer.RenderPng(input);
                var raster = WrappedPictures.DecodePngPixels(png, CancellationToken.None);
                int nonTransparent = 0;
                for (int alpha = 3; alpha < raster.Bgra.Length; alpha += 4)
                    if (raster.Bgra[alpha] > 0) nonTransparent++;
                Require(raster.Width > 0 && raster.Height > 0 && nonTransparent > 0, $"{stem} 合成结果是空图。");
                string output = Path.Combine(work, stem + ".png");
                File.WriteAllBytes(output, png);
                return new { set.CharacterName, set.CharacterDisplayName, set.CanvasWidth, set.CanvasHeight,
                    layerCount = set.Layers.Count, matchedLayers = set.Layers.Count(layer => layer.ImagePath != null),
                    dresses = presets.Dresses.Count, faces = presets.Faces.Count, defaultIds = layers.Select(layer => layer.LayerId).ToArray(),
                    width = raster.Width, height = raster.Height, nonTransparent, sha256 = SafeFiles.HashFile(output) };
            }
        });
    }

    private static Dictionary<string, object?> Row(long id, string name, long left, long top, long opacity) => new()
    {
        ["layer_type"] = 0L, ["layer_id"] = id, ["name"] = name,
        ["left"] = left, ["top"] = top, ["width"] = 1L, ["height"] = 1L,
        ["opacity"] = opacity, ["visible"] = 1L
    };

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidDataException(message);
    }
}
