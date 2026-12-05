using BlueBox.Core;

internal static class Task027PsbComposerTests
{
    private static readonly byte[] Red = [0, 0, 255, 255];
    private static readonly byte[] Blue = [255, 0, 0, 255];
    private static readonly byte[] Green = [0, 255, 0, 255];
    private static readonly byte[] Clear = [0, 0, 0, 0];

    internal static void Run(string root, Action<string, Action> test)
    {
        test("E-mote L2 使用完整的元数据默认动作，忽略其他动作", () =>
        {
            var model = Model(Motion(Sprite("a")));
            At(At(At(model, "object"), "body"), "motion").Add("0-different", Motion(Sprite("lost")));
            var result = PsbPortraitComposer.Compose(model, key => key == new PsbTextureReference("p","a") ? Texture(1, Red) : null);
            AssertImage(result, 1, 1, Red);
            if (result.ObjectName != "body" || result.MotionName != "pose" || result.VisibleLayers != 1)
                throw new Exception("默认姿态及已解析部件未反映在合成结果中。");
        });
        test("E-mote L2 未指定且不唯一的默认动作回退", () =>
        {
            var model = Model(Motion(Sprite("a")));
            model.Remove("metadata");
            At(At(At(model, "object"), "body"), "motion").Add("second", Motion(Sprite("a")));
            AssertSkip(model, "默认动作");
        });
        test("E-mote L2 嵌套动作按图层参数索引使用归零时刻", () =>
        {
            var layer = Layer(0, Frame(Content("p", "a"), 0), Frame(Content("p", "b"), 30), Frame(Content("p", "c"), 60));
            layer["parameterize"] = 0;
            var nested = Motion(layer);
            nested["parameter"] = L(D(("id", "slider"), ("enabled", 1), ("rangeBegin", -30), ("rangeEnd", 30), ("division", 60)));
            var model = Model(Motion(Layer(3, Frame(D(("src", "motion/body/nested"))))));
            At(At(At(model, "object"), "body"), "motion")["nested"] = nested;
            AssertImage(Compose(model), 1, 1, Blue);
        });
        test("E-mote L2 现代嵌套引用按真实替换关系绘制", () =>
        {
            var nested = Layer(3, Frame(D(("src", "body"), ("icon", "nested"))));
            nested["children"] = L(Sprite("lost"));
            var model = Model(Motion(nested), platform: "win");
            At(At(At(model, "object"), "body"), "motion")["nested"] = Motion(Sprite("b"));
            AssertImage(Compose(model), 1, 1, Blue);
        });
        test("E-mote L2 带偏移的循环动作缺少时长时回退", () =>
        {
            var layer=Layer(0,Frame(Content("p","a")),Frame(Content("p","b"),10));
            var nested=Motion(layer);
            nested.Remove("lastTime");
            nested["loopTime"]=0;
            var parent=Layer(3,Frame(D(("src","motion/body/nested"),("timeOffset",12))));
            var model=Model(Motion(parent));
            At(At(At(model,"object"),"body"),"motion")["nested"]=nested;
            AssertSkip(model,"缺少可验证的结束时间");
            nested.Remove("loopTime");
            AssertSkip(model,"缺少可验证的结束时间");
            nested["loopTime"]=0;
            nested["lastTime"]=10;
            AssertImage(Compose(model),1,1,Red);
        });
        test("E-mote L2 透明的外部动作同样替换内联子层", () =>
        {
            var nested=Layer(3,Frame(D(("src","motion/body/nested"),("opa",0))));
            var child=Sprite("b",x:1);
            child["inheritMask"]=0;
            nested["children"]=L(child);
            var model=Model(Motion(nested,Sprite("a")));
            At(At(At(model,"object"),"body"),"motion")["nested"]=Motion(Sprite("c"));
            AssertImage(Compose(model),1,1,Red);
            nested["inheritMask"]=0x400000;
            AssertImage(Compose(model),1,1,Red);
        });
        test("E-mote L2 子层坐标继承父层旋转、缩放及不透明度", () =>
        {
            var node = Content(x: 2, y: 1, z: 1);
            node["angle"] = 90;
            node["zoom"] = 2.0;
            node["opa"] = 128;
            var parent = Layer(2, Frame(node));
            parent["children"] = L(Sprite("b", 1, 0, 1));
            AssertImage(Compose(Model(Motion(Sprite("a"), parent))), 2, 5,
                Red, Clear, Clear, Clear, Clear, Clear,
                [255, 0, 0, 128], [255, 0, 0, 128], [255, 0, 0, 128], [255, 0, 0, 128]);
        });
        test("E-mote L2 inheritMask 分别继承角度及独立不透明度", () =>
        {
            var node = Content(x: 2, y: 1, z: 1);
            node["angle"] = 90;
            node["zx"] = 2.0;
            node["zy"] = 2.0;
            node["opa"] = 32;
            var child = Sprite("b", 1);
            child["inheritMask"] = 0x10;
            var parent = Layer(2, Frame(node));
            parent["children"] = L(child);
            AssertImage(Compose(Model(Motion(Sprite("a"), parent))), 2, 4,
                Red, Clear, Clear, Clear, Clear, Clear, Clear, Blue);
        });
        test("E-mote L2 无帧结构层透传当前父层的线性变换", () =>
        {
            var parentContent = Content(x: 3);
            parentContent["zx"] = 2;
            var parent = Layer(2, Frame(parentContent));
            parent["children"] = L(D(("type", 2), ("children", L(Sprite("b", 1, z: 1)))));
            AssertImage(Compose(Model(Motion(Sprite("a"), parent))), 7, 1,
                Red, Clear, Clear, Clear, Clear, Blue, Blue);
        });
        test("E-mote L2 应用源图原点和帧原点，裁掉透明边缘", () =>
        {
            var model = Model(Motion(Sprite("a", 0, 0, 0), Sprite("b", 4, 0, 1)));
            var icons = At(At(At(model, "source"), "p"), "icon");
            At(icons, "b")["width"] = 3;
            At(icons, "b")["originX"] = 2;
            Active(SpriteAt(model, 1))["ox"] = 1;
            AssertImage(PsbPortraitComposer.Compose(model, key => key.ExportName switch
            {
                "p#a" => Texture(1, Red),
                "p#b" => Texture(3, Clear, Blue, Clear),
                _ => null
            }), 3, 1, Red, Clear, Blue);
        });
        test("E-mote L2 读取图集子矩形，缩放时不采样邻接图集像素", () =>
        {
            var layer = Sprite("a");
            var model = Model(Motion(layer), platform: "common");
            var p = At(At(model, "source"), "p");
            p["texture"] = D(("width", 2), ("height", 2), ("pixel", true));
            p["icon"] = D(("a", D(("left", 1), ("top", 1), ("width", 1), ("height", 1), ("originX", 0), ("originY", 0))));
            Active(layer)["zx"] = 2;
            AssertImage(PsbPortraitComposer.Compose(model, key => key == new PsbTextureReference("p") ? Texture(2, Red, Red, Red, Blue) : null),
                2, 1, Blue, Blue);
        });
        test("E-mote L2 按真实 Z 顺序绘制并执行直通 Alpha source-over", () =>
        {
            var model = Model(Motion(Sprite("b", z: 5), Sprite("a", z: 0)));
            AssertImage(PsbPortraitComposer.Compose(model, key => key == new PsbTextureReference("p","a") ? Texture(1, [0, 0, 255, 128]) :
                Texture(1, [255, 0, 0, 128])), 1, 1, [170, 0, 85, 192]);
        });
        test("E-mote L2 同深度图层采用当前 priority 顺序", () =>
        {
            var motion = Motion(Sprite("b"), Sprite("a"));
            motion["priority"] = L(D(("time", 0), ("type", 1), ("content", L(0, 1))));
            AssertImage(Compose(Model(motion)), 1, 1, Blue);
        });
        test("E-mote L2 同深度遮挡缺少绘制顺序依据时回退", () =>
            AssertSkip(Model(Motion(Sprite("b"), Sprite("a"))), "绘制顺序"));
        test("E-mote L2 跳过初始无内容和之后出现的部件", () =>
        {
            var later = Layer(0, Frame(null, type: 0), Frame(Content("p", "lost"), 1));
            AssertImage(Compose(Model(Motion(later, Sprite("a")))), 1, 1, Red);
        });
        test("E-mote L2 区分字段位掩码和真实模板遮罩", () =>
        {
            var sprite = Sprite("a");
            Active(sprite)["mask"] = 0x20003;
            Active(sprite)["bm"] = 0;
            AssertImage(Compose(Model(Motion(sprite))), 1, 1, Red);
            sprite["stencilType"] = 4;
            AssertSkip(Model(Motion(sprite)), "遮罩");
        });
        test("E-mote L2 相同时间戳按帧列表选择最后记录", () =>
        {
            var layer = Layer(0, Frame(Content("p", "a")), Frame(Content("p", "b")));
            AssertImage(Compose(Model(Motion(layer))), 1, 1, Blue);
        });
        test("E-mote L2 下一个保持帧使类型 3 当前帧沿用其值", () =>
        {
            var layer = Layer(0, Frame(Content("p", "a"), type: 3), Frame(null, time: 60, type: 0));
            layer["parameterize"] = D(("id", "slider"), ("enabled", 1), ("rangeBegin", -30), ("rangeEnd", 30), ("division", 60));
            AssertImage(Compose(Model(Motion(layer))), 1, 1, Red);
        });
        test("E-mote L2 可见网格变形会拒绝整张姿态", () =>
        {
            var sprite = Sprite("b", z: 1);
            sprite["meshTransform"] = 1;
            Active(sprite)["mesh"] = D(("bp", L(0, 1)));
            AssertSkip(Model(Motion(Sprite("a"), sprite)), "网格");
        });
        test("E-mote L2 不支持的混合模式回退", () =>
        {
            var sprite = Sprite("a");
            Active(sprite)["bm"] = 0x01;
            AssertSkip(Model(Motion(sprite)), "混合");
        });
        test("E-mote L2 缺失引用会拒绝整张姿态", () =>
            AssertSkip(Model(Motion(Sprite("a"), Sprite("lost", z: 1))), "部件"));
        test("E-mote L2 拒绝超出声明图集边界的图标", () =>
        {
            var model = Model(Motion(Sprite("a")), platform: "common");
            var p = At(At(model, "source"), "p");
            p["texture"] = D(("width", 1), ("height", 1), ("pixel", true));
            p["icon"] = D(("a", D(("left", 1), ("top", 0), ("width", 1), ("height", 1), ("originX", 0), ("originY", 0))));
            AssertSkip(model, "裁切", _ => Texture(1, Red));
        });
        test("E-mote L2 全透明 BGRA 内容回退", () =>
            AssertSkip(Model(Motion(Sprite("a"))), "透明", _ => Texture(1, [0, 0, 255, 0])));
        test("E-mote L2 输出包围框尺寸受限", () =>
            AssertSkip(Model(Motion(Sprite("a"), Sprite("b", 20000, z: 1))), "画布"));
        test("E-mote L2 不合法的连续帧时间不能冒充默认姿态", () =>
        {
            var layer = Layer(0, Frame(Content("p", "a"), 2), Frame(Content("p", "b"), 0));
            AssertSkip(Model(Motion(layer)), "帧时间");
        });
        test("E-mote L2 递归动作引用循环回退", () =>
            AssertSkip(Model(Motion(Layer(3, Frame(D(("src", "motion/body/pose")))))), "循环"));
        test("E-mote L2 保留取消信号", () =>
        {
            try { PsbPortraitComposer.Compose(Model(Motion(Sprite("a"))), _ => Texture(1, Red), new(true)); }
            catch (OperationCanceledException) { return; }
            throw new Exception("合成没有响应取消信号。");
        });
        test("E-mote L2 禁止用导出同名的图集替代内嵌部件", () =>
        {
            var model=Model(Motion(Sprite("a")));
            var result=PsbPortraitComposer.Compose(model, key=>key==new PsbTextureReference("p#a")?Texture(1,Green):null);
            if(result.Raster!=null || result.SkipReason?.Contains("无法取得被引用的部件纹理",StringComparison.Ordinal)!=true)
                throw new Exception("将导出同名但无关的图集误当作内嵌部件。");
        });
    }

    private static PsbPortraitResult Compose(Dictionary<string, object?> model) =>
        PsbPortraitComposer.Compose(model, key=>DefaultTexture(key.ExportName));

    private static PgdRaster? DefaultTexture(string key) => key switch
    {
        "p#a" => Texture(1, Red), "p#b" => Texture(1, Blue), "p#c" => Texture(1, Green), _ => null
    };

    private static void AssertSkip(Dictionary<string, object?> model, string issue, Func<string, PgdRaster?>? texture = null)
    {
        var result = PsbPortraitComposer.Compose(model, key=>(texture ?? DefaultTexture)(key.ExportName));
        if (result.Raster != null || result.SkipReason?.Contains(issue, StringComparison.Ordinal) != true)
            throw new Exception($"预期回退原因包含 {issue}，结果为 {result.SkipReason ?? "生成了预览"}。");
    }

    private static void AssertImage(PsbPortraitResult result, int width, int height, params byte[][] pixels)
    {
        if (result.Raster is not { } image)
            throw new Exception("未生成姿态预览。" + result.SkipReason);
        if (image.Width != width || image.Height != height)
            throw new Exception($"合成尺寸 {image.Width}×{image.Height}，预期 {width}×{height}。");
        if (!image.Bgra.AsSpan().SequenceEqual(pixels.SelectMany(pixel => pixel).ToArray()))
            throw new Exception("BGRA 像素不符。" + Convert.ToHexString(image.Bgra));
    }

    private static PgdRaster Texture(int width, params byte[][] pixels) => new()
    {
        Width = width, Height = pixels.Length / width, Bgra = pixels.SelectMany(pixel => pixel).ToArray()
    };

    private static Dictionary<string, object?> Model(Dictionary<string, object?> motion, string platform = "krkr") => D(
        ("id", "motion"), ("spec", platform), ("metadata", D(("base", D(("chara", "body"), ("motion", "pose"))))),
        ("object", D(("body", D(("motion", D(("pose", motion))))))),
        ("source", D(("p", D(("icon", D(("a", Icon()), ("b", Icon()), ("c", Icon()))))))));

    private static Dictionary<string, object?> Motion(params object?[] layers) => D(("layer", layers));

    private static Dictionary<string, object?> Sprite(string icon, double x = 0, double y = 0, double z = 0) =>
        Layer(0, Frame(Content("p", icon, x, y, z)));

    private static Dictionary<string, object?> Layer(int type, params object?[] frames) =>
        D(("type", type), ("inheritMask", 0x7fc), ("frameList", frames));

    private static Dictionary<string, object?> Frame(Dictionary<string, object?>? content, double time = 0, int type = 2)
    {
        var frame = D(("time", time), ("type", type));
        if (content != null) frame.Add("content", content);
        return frame;
    }

    private static Dictionary<string, object?> Content(string? group = null, string? icon = null, double x = 0, double y = 0, double z = 0)
    {
        var content = D(("coord", L(x, y, z)));
        if (group != null) content.Add("src", $"src/{group}/{icon}");
        return content;
    }

    private static Dictionary<string, object?> Icon() => D(("width", 1), ("height", 1), ("originX", 0), ("originY", 0), ("pixel", true));

    private static Dictionary<string, object?> At(Dictionary<string, object?> parent, string key) =>
        (Dictionary<string, object?>)parent[key]!;

    private static Dictionary<string, object?> SpriteAt(Dictionary<string, object?> model, int index) =>
        (Dictionary<string, object?>)((object?[])At(At(At(At(model, "object"), "body"), "motion"), "pose")["layer"]!)[index]!;

    private static Dictionary<string, object?> Active(Dictionary<string, object?> sprite) =>
        At((Dictionary<string, object?>)((object?[])sprite["frameList"]!)[0]!, "content");

    private static Dictionary<string, object?> D(params (string Name, object? Value)[] values) =>
        values.ToDictionary(field => field.Name, field => field.Value, StringComparer.Ordinal);

    private static object?[] L(params object?[] values) => values;
}
