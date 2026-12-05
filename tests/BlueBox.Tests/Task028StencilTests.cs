using System.IO;
using BlueBox.Core;
using Bounds = BlueBox.Core.PsbStencilRenderer.Bounds;
using Owner = BlueBox.Core.PsbStencilRenderer.Owner;
using Phase = BlueBox.Core.PsbStencilRenderer.Phase;

internal static class Task028StencilTests
{
    internal static void Run(string root, Action<string, Action> test)
    {
        test("E-mote L2+ 内侧模板在片段 Alpha 大于阈值时写入", () =>
        {
            var renderer = MaskRenderer([(1, new(Phase.Inner, null, [10]))],
                (10, [0, 0.002, 0.003, 0.004, 0.5, 1]));
            AssertMask(renderer, 1, 0, false, false, false, true, true, true, false);
        });
        test("E-mote L2+ 外侧模板在源几何外保留片段", () =>
        {
            var renderer = MaskRenderer([(1, new(Phase.Outer, null, [10]))], (10, [0, 0.5, 1]));
            AssertMask(renderer, 1, -1, true, true, false, false, true);
        });
        test("E-mote L2+ 复合模板组重叠的源只写入一次", () =>
        {
            var renderer = MaskRenderer([(1, new(Phase.Inner, null, [10, 11]))],
                (10, [1, 1, 0, 0]), (11, [0, 1, 1, 0]));
            AssertMask(renderer, 1, 0, true, true, true, false);
        });
        test("E-mote L2+ 祖先内侧模板取交集后应用复合外侧模板", () =>
        {
            var renderer = MaskRenderer([
                (1, new(Phase.Inner, null, [10, 11])),
                (2, new(Phase.Inner, 1, [12])),
                (3, new(Phase.Outer, 2, [13, 14]))],
                (10, [1, 0, 1, 0, 0, 0]), (11, [0, 1, 1, 1, 0, 0]),
                (12, [0, 1, 1, 1, 1, 0]), (13, [0, 0, 1, 0, 1, 0]), (14, [0, 0, 1, 0, 0, 1]));
            AssertMask(renderer, 3, -1, false, false, true, false, true, false, false, false);
        });
        test("E-mote L2+ 不相交的内侧模板在各处裁掉片段", () =>
        {
            var renderer = new PsbStencilRenderer(
                new Dictionary<int, Owner> { [1] = new(Phase.Inner, null, [10]), [2] = new(Phase.Inner, 1, [11]) },
                new Dictionary<int, Bounds> { [10] = new(0, 0, 1, 1), [11] = new(4, 0, 5, 1) },
                (id, visit) => visit(id == 10 ? 0 : 4, 0, 1), default);
            AssertMask(renderer, 2, -1, false, false, false, false, false, false, false);
        });
        test("E-mote L2+ 已解析但没有可见源的复合组遵循模板相位", () =>
        {
            var renderer = MaskRenderer([(1, new(Phase.Inner, null, [])), (2, new(Phase.Outer, null, []))]);
            AssertMask(renderer, 1, -1, false, false, false);
            AssertMask(renderer, 2, -1, true, true, true);
        });
        test("E-mote L2+ 不同图层作用域使用自己的模板", () =>
        {
            var renderer = MaskRenderer([(1, new(Phase.Inner, null, [10])), (2, new(Phase.Outer, null, [10]))],
                (10, [0, 1]));
            AssertMask(renderer, 1, 0, false, true);
            AssertMask(renderer, 2, 0, true, false);
            AssertMask(renderer, 1, 0, false, true);
            if (renderer.MaskFor(null) != null) throw new Exception("无模板祖先的图层应直接绘制。");
        });
        test("E-mote L2+ 复合模板按变形后的源几何裁切并保留绘制层透明度", () =>
        {
            var mesh = PsbMeshRasterizer.Prepare(9, 2, (u, v) => (u, v + u * (9 - u) / 8));
            var image = new PgdRaster { Width = 9, Height = 2, Bgra = new byte[9 * 2 * 4] };
            for (int i = 3; i < image.Bgra.Length; i += 4) image.Bgra[i] = 128;
            var bounds = mesh.Bounds;
            var renderer = new PsbStencilRenderer(
                new Dictionary<int, Owner> { [1] = new(Phase.Inner, null, [10]) },
                new Dictionary<int, Bounds> { [10] = new(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom) },
                (_, visit) => PsbMeshRasterizer.Rasterize(mesh, (x, y, u, v) =>
                    visit(x, y, PsbMeshRasterizer.Sample(image, 0, 0, 9, 2, u, v, 0.5).Alpha)), default);
            var mask = renderer.MaskFor(1) ?? throw new Exception("图层缺少模板缓冲。");
            if (!mask.Contains(0, 1) || mask.Contains(4, 2) || !mask.Contains(4, 3) || !mask.Contains(4, 4))
                throw new Exception("模板像素应随源网格弯曲。");
            var canvas = new ushort[8];
            PsbMeshRasterizer.Pixel color = new(0, 0, 0.5, 0.5);
            PsbMeshRasterizer.SourceOver(canvas, 0, color, mask.Contains(4, 3) ? 1 : 0);
            PsbMeshRasterizer.SourceOver(canvas, 4, color, mask.Contains(4, 2) ? 1 : 0);
            if (canvas[3] != 32768 || canvas[7] != 0)
                throw new Exception("模板通过的绘制层透明度应保持为 0.5，裁掉的像素应保持透明。");
        });
        test("E-mote L2+ 模板引用缺少已解析源几何时回退", () =>
        {
            var renderer = MaskRenderer([(1, new(Phase.Inner, null, [10, 11]))], (10, [1]));
            AssertRejected(() => renderer.MaskFor(1), "缺少");
        });
        test("E-mote L2+ 未知模板相位回退", () =>
        {
            var renderer = MaskRenderer([(1, new((Phase)3, null, [10]))], (10, [1]));
            AssertRejected(() => renderer.MaskFor(1), "相位");
        });
        test("E-mote L2+ 模板祖先循环回退", () =>
        {
            var renderer = MaskRenderer([(1, new(Phase.Inner, 2, [10])), (2, new(Phase.Outer, 1, [10]))], (10, [1]));
            AssertRejected(() => renderer.MaskFor(1), "循环");
        });
        test("E-mote L2+ 模板缓冲在分配前执行尺寸预算检查", () =>
        {
            var renderer = new PsbStencilRenderer(
                new Dictionary<int, Owner> { [1] = new(Phase.Inner, null, [10]) },
                new Dictionary<int, Bounds> { [10] = new(int.MinValue, int.MinValue, int.MaxValue, int.MaxValue) },
                (_, _) => throw new Exception("超预算时应在采样之前停止。"), default);
            AssertRejected(() => renderer.MaskFor(1), "预算");
        });
        test("E-mote L2+ 稀疏模板按候选像素迭代计入预算", () =>
        {
            int rasterized=0;
            var renderer=new PsbStencilRenderer(
                new Dictionary<int,Owner>{[1]=new(Phase.Inner,null,[10]),[2]=new(Phase.Inner,3,[10]),[3]=new(Phase.Inner,null,[11])},
                new Dictionary<int,Bounds>{[10]=new(0,0,4096,4096),[11]=new(0,0,1,1)},
                (_,visit)=>{rasterized++;visit(0,0,1);},default);
            if(renderer.MaskFor(1)?.Contains(0,0)!=true)throw new Exception("首个模板未生成。");
            AssertRejected(()=>renderer.MaskFor(2),"预算");
            if(rasterized!=1)throw new Exception("模板候选采样量超过预算仍开始二次光栅化。");
        });
        test("E-mote L2+ 模板生成响应取消", () =>
        {
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var renderer = new PsbStencilRenderer(
                new Dictionary<int, Owner> { [1] = new(Phase.Inner, null, [10]) },
                new Dictionary<int, Bounds> { [10] = new(0, 0, 1, 1) },
                (_, _) => throw new Exception("取消后不得开始采样。"), cancelled.Token);
            try { renderer.MaskFor(1); }
            catch (OperationCanceledException) { return; }
            throw new Exception("模板生成未响应取消。");
        });
        test("E-mote L2+ 内侧模板写入层仍按绘制顺序着色", () =>
        {
            var target = Layer(0, Content("src/parts/ink", depth: 1));
            var writer = Layer(0, Content("src/parts/shape"));
            writer["stencilType"] = 1L;
            writer["children"] = new object?[] { target };
            AssertPortrait(Compose(writer), 1, [0, 0, 255, 255, 255, 0, 0, 255]);
        });
        test("E-mote L2+ 外侧模板只裁剪所属绘制层", () =>
        {
            var target = Layer(0, Content("src/parts/ink", depth: 1));
            var writer = Layer(0, Content("src/parts/shape"));
            writer["stencilType"] = 2L;
            writer["children"] = new object?[] { target };
            AssertPortrait(Compose(writer), 0, [0, 0, 255, 255, 255, 0, 0, 255, 255, 0, 0, 255]);
        });
        test("E-mote L2+ 复合模板引用的透明源按纹理裁切嵌套动作", () =>
        {
            var source = Content("src/parts/shape", depth: -1);
            source["opa"] = 0L;
            source["mask"] = 0x400L;
            var writer = Layer(0, source);
            writer["label"] = "shape-reference";
            var nested = Layer(3, Content("motion/body/ink"));
            var owner = Composite(nested, "shape-reference");
            AssertPortrait(Compose(writer, owner), 1, [0, 0, 255, 255]);
        });
        test("E-mote L2+ 普通零不透明度模板源保持透明", () =>
        {
            var source=Content("src/parts/shape",depth:-1);
            source["opa"]=0L;
            source["mask"]=0x400L;
            var writer=Layer(0,source);
            writer["label"]="shape";
            var owner=Composite(Layer(0,Content("src/parts/ink",depth:1)),"shape");
            if(Compose(writer,owner).Raster!=null)throw new Exception("普通模板不得复活不透明度为零的源。");
            owner["children"]=new object?[]{Layer(3,Content("motion/body/ink"))};
            source["mask"]=0x401L;
            if(Compose(writer,owner).Raster!=null)throw new Exception("未命中只写透明度的裁切帧不得作为隐藏裁切框。");
        });
        test("E-mote L2+ 缺失已使用的复合模板源时回退", () =>
        {
            var result = Compose(Composite(Layer(0, Content("src/parts/ink", depth: 1)), "missing-label"));
            if (result.Raster != null || result.SkipReason?.Contains("missing-label", StringComparison.Ordinal) != true)
                throw new Exception("合成必须报告缺失的复合模板图层标签。");
        });
        test("E-mote L2+ 模板引用去除填充空格，按原样匹配源图层标签", () =>
        {
            var source = Layer(0, Content("src/parts/shape", depth: -1));
            source["label"] = " shape ";
            var reader = Layer(0, Content("src/parts/ink", depth: 1));
            var mask = Composite(reader, " shape ");
            var missing = Compose(source, mask);
            if (missing.Raster != null || missing.SkipReason?.Contains("「shape」", StringComparison.Ordinal) != true)
                throw new Exception("清理引用填充时不得重命名源图层。");
            source["label"] = "shape";
            if (Compose(source, mask).Raster == null)
                throw new Exception("填充空格的引用未命中原样源标签。");
        });
        test("E-mote L2+ 无关键帧的结构型复合组仍裁切并验证模板类型", () =>
        {
            var source=Layer(0,Content("src/parts/shape",depth:-1));
            source["label"]="shape";
            var owner=Composite(Layer(0,Content("src/parts/ink",depth:1)),"shape");
            owner.Remove("frameList");
            AssertPortrait(Compose(source,owner),1,[0,0,255,255,255,0,0,255]);
            owner["stencilType"]=7L;
            if(Compose(source,owner).Raster!=null)
                throw new Exception("无帧结构组的未知模板模式不得漏过。");
        });
    }

    private static Dictionary<string, object?> Content(string src, long depth = 0) =>
        new() { ["src"] = src, ["coord"] = new object?[] { 0L, 0L, depth } };

    private static Dictionary<string, object?> Layer(long type, Dictionary<string, object?> content) => new()
    {
        ["type"] = type,
        ["frameList"] = new Dictionary<string, object?>[] { new() { ["type"] = 2L, ["time"] = 0L, ["content"] = content } }
    };

    private static Dictionary<string, object?> Composite(Dictionary<string, object?> child, string source)
    {
        var owner = Layer(12, Content("layout"));
        owner["stencilType"] = 5L;
        owner["stencilCompositeMaskLayerList"] = new object?[] { source };
        owner["children"] = new object?[] { child };
        return owner;
    }

    private static PsbPortraitResult Compose(params Dictionary<string, object?>[] layers)
    {
        var motions = new Dictionary<string, object?>
        {
            ["base"] = new Dictionary<string, object?> { ["layer"] = layers },
            ["ink"] = new Dictionary<string, object?> { ["layer"] = new object?[] { Layer(0, Content("src/parts/ink")) } }
        };
        var root = new Dictionary<string, object?>
        {
            ["id"] = "motion", ["spec"] = "krkr",
            ["metadata"] = new Dictionary<string, object?>
            {
                ["base"] = new Dictionary<string, object?> { ["chara"] = "body", ["motion"] = "base" }
            },
            ["object"] = new Dictionary<string, object?>
            {
                ["body"] = new Dictionary<string, object?> { ["motion"] = motions }
            },
            ["source"] = new Dictionary<string, object?>
            {
                ["parts"] = new Dictionary<string, object?>
                {
                    ["icon"] = new Dictionary<string, object?> { ["shape"] = Icon(3), ["ink"] = Icon(2) }
                }
            }
        };
        return PsbPortraitComposer.Compose(root, reference => reference.Icon switch
        {
            "shape" => new() { Width = 3, Height = 1, Bgra = [0, 0, 0, 0, 255, 0, 0, 255, 255, 0, 0, 255] },
            "ink" => new() { Width = 2, Height = 1, Bgra = [0, 0, 255, 255, 0, 0, 255, 255] },
            _ => null
        });
    }

    private static Dictionary<string, object?> Icon(long width) => new() { ["width"] = width, ["height"] = 1L, ["pixel"] = true };

    private static void AssertPortrait(PsbPortraitResult result, int left, byte[] expected)
    {
        var image = result.Raster ?? throw new Exception($"模板立绘合成失败。{result.SkipReason}");
        if (image.OffsetX != left || image.OffsetY != 0 || image.Width != expected.Length / 4 || image.Height != 1 ||
            !image.Bgra.SequenceEqual(expected))
            throw new Exception("立绘模板的原点或像素与预期不符。");
    }

    private static PsbStencilRenderer MaskRenderer((int Id, Owner Owner)[] owners, params (int Id, double[] Alpha)[] sources)
    {
        var pixels = sources.ToDictionary(source => source.Id, source => source.Alpha);
        return new(owners.ToDictionary(owner => owner.Id, owner => owner.Owner),
            pixels.ToDictionary(source => source.Key, source => new Bounds(0, 0, source.Value.Length, 1)),
            (id, visit) =>
            {
                var alpha = pixels[id];
                for (int x = 0; x < alpha.Length; x++) visit(x, 0, alpha[x]);
            }, default);
    }

    private static void AssertMask(PsbStencilRenderer renderer, int ownerId, int start, params bool[] expected)
    {
        var mask = renderer.MaskFor(ownerId) ?? throw new Exception("图层缺少模板缓冲。");
        for (int i = 0; i < expected.Length; i++)
            if (mask.Contains(start + i, 0) != expected[i])
                throw new Exception($"模板在 {start + i},0 的预期可见性为 {expected[i]}。");
    }

    private static void AssertRejected(Action action, string reason)
    {
        try { action(); }
        catch (InvalidDataException error) when (error.Message.Contains(reason, StringComparison.Ordinal)) { return; }
        throw new Exception($"预期模板因“{reason}”而回退。");
    }
}
