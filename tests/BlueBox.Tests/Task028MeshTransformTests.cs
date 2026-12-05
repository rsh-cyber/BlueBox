using System.Buffers.Binary;
using System.IO;
using BlueBox.Core;
using Mesh = BlueBox.Core.PsbMeshTransform;

internal static class Task028MeshTransformTests
{
    private static readonly Mesh.Affine Identity = new(1, 0, 0, 1, 0, 0);

    internal static void Run(string root, Action<string, Action> test)
    {
        test("E-mote 网格按行读取贝塞尔控制点并计算曲面内部", () =>
        {
            var controls = Controls((x, y) => (x, y));
            controls[12] = 5d / 3;
            var patch = Mesh.Resolve(Layer(), Content(controls)).Direct!;
            Equal((0.5 + 9d / 64, 0.5), patch.Sample(0.5, 0.5));
            Equal((0.25 + 81d / 4096, 0.75), patch.Sample(0.25, 0.75));
            Equal((0.25, 0), patch.Sample(0.25, 0));
            Equal((1, 1), patch.Sample(1, 1));
        });
        test("E-mote 空控制点与单精度恒等网格保留仿射坐标", () =>
        {
            var domain = Mesh.Domain.AtOrigin(10, 20, 3, 7);
            var affine = new Mesh.Affine(0, -2, 3, 0, 9, 8);
            var identity = Controls((x, y) => ((float)x, (float)y));
            foreach (var controls in new object?[] { null, identity })
            {
                var patch = Mesh.Resolve(Layer(), Content(controls)).Direct!;
                if (!patch.IsIdentity) throw new Exception("恒等网格进入了非线性光栅化。");
                Equal((19, 0.5), Mesh.MapSprite(0.5, 2, domain, affine, patch, default));
            }
        });
        test("E-mote 两种透明网格引用使用宽高与非居中原点", () =>
        {
            var first = Mesh.Resolve(Layer(), Map(("src", "blank/24:12:3:8"), ("ox", 2), ("oy", -1)));
            var second = Mesh.Resolve(Layer(), Map(("src", "blank"), ("icon", "24:12:3:8"), ("ox", 2), ("oy", -1)));
            var wanted = new Mesh.Domain(-5, -7, 24, 12);
            if (first.Blank != wanted || second.Blank != wanted) throw new Exception("透明域的宽高或原点错误。");
        });
        test("E-mote 裁剪纹理在原始未裁剪的网格域求值", () =>
        {
            var cropped = Mesh.Domain.AtOrigin(281, 370, 141, 185);
            var clip = Map(("left", 14f / 310), ("right", 295f / 310), ("top", 18f / 406), ("bottom", 388f / 406));
            var untrimmed = Mesh.Untrimmed(cropped, clip);
            if (untrimmed != new Mesh.Domain(-155, -203, 310, 406)) throw new Exception("原始网格域未按整数像素还原。");
            var patch = Mesh.Resolve(Layer(), Content(Controls((x, y) => (2 * x, y)))).Direct!;
            Equal((-127, -185), Mesh.MapSprite(0, 0, cropped, Identity, patch, default, untrimmed));
        });
        test("E-mote 无法唯一还原到整数像素的纹理裁剪回退", () =>
        {
            Reject(() => Mesh.Untrimmed(Mesh.Domain.AtOrigin(8, 8, 0, 0), Map(("left", 0.21), ("right", 0.89))));
            Reject(() => Mesh.Untrimmed(Mesh.Domain.AtOrigin(1, 1, 0, 0), Map(("left", 0.5), ("right", 0.50001))));
            Reject(() => Mesh.Untrimmed(Mesh.Domain.AtOrigin(4, 4, 0, 0), Map(("top", 0.7), ("bottom", 0.2))));
        });
        test("E-mote 只有网格联动形状位会变形后代顶点", () =>
        {
            var content = DriverContent((x, y) => (x + 0.25, y));
            var noShape = default(Mesh.Chain).Advance(Mesh.Resolve(Layer(mask: 1), content), Identity);
            var shape = default(Mesh.Chain).Advance(Mesh.Resolve(Layer(mask: 8), content), Identity);
            Equal((3, 7), noShape.Map(3, 7));
            Equal((8, 7), shape.Map(3, 7));
        });
        test("E-mote 网格域先用驱动层逆仿射从世界坐标定位", () =>
        {
            var mesh = Mesh.Resolve(Layer(mask: 8), DriverContent((x, y) => (x + 0.25, y)));
            var chain = default(Mesh.Chain).Advance(mesh, new(0, -2, 3, 0, 10, 20));
            Equal((6, 47), chain.Map(6, 32));
        });
        test("E-mote 多层网格按最近祖先到最远祖先求值", () =>
        {
            var scale = Mesh.Resolve(Layer(mask: 8), DriverContent((x, y) => (2 * x, y)));
            var move = Mesh.Resolve(Layer(mask: 8), DriverContent((x, y) => (x + 0.25, y)));
            var chain = default(Mesh.Chain).Advance(scale, Identity).Advance(move, Identity);
            Equal((20, 7), chain.Map(5, 7));
        });
        test("E-mote meshCombine 对同组归一化控制点叠加位移", () =>
        {
            var scale = Mesh.Resolve(Layer(mask: 8), DriverContent((x, y) => (2 * x, y)));
            var move = Mesh.Resolve(Layer(mask: 8, combine: true), DriverContent((x, y) => (x + 0.25, y)));
            var chain = default(Mesh.Chain).Advance(scale, Identity).Advance(move, Identity);
            Equal((15, 7), chain.Map(5, 7));
        });
        test("E-mote 非合并结构层结束网格折叠但保留祖先变形", () =>
        {
            var scale = Mesh.Resolve(Layer(mask: 8), DriverContent((x, y) => (2 * x, y)));
            var move = Mesh.Resolve(Layer(mask: 8, combine: true), DriverContent((x, y) => (x + 0.25, y)));
            var chain = default(Mesh.Chain).Advance(scale, Identity);
            var stops = chain.Advance(Mesh.Resolve(Map(), null), Identity).Advance(move, Identity);
            var passes = chain.Advance(Mesh.Resolve(Map(("meshCombine", 1)), null), Identity).Advance(move, Identity);
            Equal((20, 7), stops.Map(5, 7));
            Equal((15, 7), passes.Map(5, 7));
        });
        test("E-mote 直接网格变形先于部件仿射与祖先网格", () =>
        {
            var domain = Mesh.Domain.AtOrigin(8, 10, 3, 4);
            var affine = new Mesh.Affine(0, -2, 3, 0, 10, 20);
            var patch = Mesh.Resolve(Layer(), Content(Controls((x, y) => (x + 0.5, y)))).Direct!;
            var mesh = Mesh.Resolve(Layer(mask: 8), DriverContent((x, y) => (2 * x, y)));
            var chain = default(Mesh.Chain).Advance(mesh, Identity);
            Equal((28, 26), Mesh.MapSprite(1, 2, domain, affine, patch, chain));
        });
        test("E-mote 子层位置与缩放联动使用驱动域和继承掩码", () =>
        {
            var fields = Layer(mask: 7);
            fields["coordinate"] = 1;
            var sync = Mesh.Resolve(fields, DriverContent((x, y) => (2 * x + 0.25, y))).GetSync()!.Value;
            var result = sync.Apply(3, 4, 5, 17, 2, 3, 0x20);
            Equal((11, 4), (result.X, result.Y));
            Equal((5, 17), (result.Z, result.Angle));
            Equal((2 * Math.Sqrt(2), 3), (result.ScaleX, result.ScaleY));
        });
        test("E-mote 网格采样延续域外坐标的贝塞尔公式", () =>
        {
            var controls = Controls((x, y) => (x, y));
            controls[6] = 2d;
            var patch = Mesh.Resolve(Layer(), Content(controls)).Direct!;
            Equal((4.875, 0), patch.Sample(1.5, 0));
        });
        test("E-mote 原始网格组合区分自身控制点与后代位移", () =>
        {
            var fields = Layer(mask: 8);
            fields["meshCombinator"] = Map(("combinatorList", new object?[]
            {
                Combinator("base", Raw((x,y) => (x,y), (x,y) => (x+0.5,y)), 0),
                Combinator("shift", Raw((_,_) => (0,0), (_,_) => (0.25,0)), 0)
            }));
            var mesh = Mesh.Resolve(fields, Map(("src", "blank/20:20:0:0")), "base", _ => 0.5);
            Equal((0.75, 0.5), mesh.Direct!.Sample(0.5, 0.5));
            Equal((17.5, 10), default(Mesh.Chain).Advance(mesh, Identity).Map(10, 10));
        });
        test("E-mote 网格组合以已验证的资源和归零变量求值", () =>
        {
            var fields = Layer();
            var reference = new Mesh.Resource(100, 512);
            var entry = Combinator("slider", Raw((x, y) => (x, y), (x, y) => (x + 0.5, y)), 0);
            byte[] bytes = (byte[])entry["rawMeshList"]!;
            entry["rawMeshList"] = reference;
            ((Dictionary<string, object?>)entry["variable"]!)["rangeBegin"] = 1;
            ((Dictionary<string, object?>)entry["variable"]!)["rangeEnd"] = 3;
            fields["meshCombinator"] = Map(("combinatorList", new object?[] { entry }));
            ReadOnlyMemory<byte>? Read(object item) => Equals(item, reference) ? bytes : null;
            Reject(() => Mesh.Resolve(fields, null, "slider", combinatorResource: Read));
            Reject(() => Mesh.Resolve(fields, null, "slider", _ => 2));
            var mesh = Mesh.Resolve(fields, null, "slider", _ => 2, Read);
            Equal((0.75, 0.5), mesh.Direct!.Sample(0.5, 0.5));
        });
        test("E-mote 网格分割保留独立的横纵密度", () =>
        {
            var fields = Layer(mask: 8);
            fields["meshDivision"] = new object?[] { 12, 8 };
            var mesh = Mesh.Resolve(fields, DriverContent((x, y) => (x + 0.25, y)));
            var chain = default(Mesh.Chain).Advance(mesh, Identity);
            if (mesh.DivisionX != 12 || mesh.DivisionY != 8 || chain.DivisionX != 12 || chain.DivisionY != 8)
                throw new Exception("细分密度未随活动网格传递。");
        });
        test("E-mote 不可验证的网格字段明确失败", () =>
        {
            Reject(() => Mesh.Resolve(Layer(), Content(new object?[] { 0, 1 })));
            Reject(() => Mesh.Resolve(Layer(), Content(Controls((x, y) => (double.NaN, y)))));
            Reject(() => Mesh.Resolve(Layer(), Map(("mesh", Map(("bp", null), ("cc", 1))))));
            Reject(() => Mesh.Resolve(Layer(), Map(("mesh", Map(("bp", null))), ("mbp", Controls((x,y) => (x+1,y))))));
            Reject(() => Mesh.Resolve(Map(("meshTransform", 2)), null));
            Reject(() => Mesh.Resolve(Layer(mask: 16), null));
            Reject(() => Mesh.Resolve(Layer(), Map(("src", "blank/0:20:0:0"))));
            Reject(() => Mesh.Resolve(Layer(), Map(("src", "blank/20:20:0:0"), ("icon", "20:21:0:0"))));
        });
        test("E-mote 独立 mbp 控制点使用相同坐标", () =>
        {
            var layer = Mesh.Resolve(Layer(), Map(("mbp", Controls((x, y) => (x, y - 0.25)))));
            Equal((0.5, 0.3), layer.Direct!.Sample(0.5, 0.55));
        });
    }

    private static Dictionary<string, object?> Layer(int mask = 0, bool combine = false) =>
        Map(("meshTransform", 1), ("meshSyncChildMask", mask), ("meshCombine", combine));

    private static Dictionary<string, object?> Map(params (string Key, object? Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Key, pair => pair.Value);

    private static Dictionary<string, object?> Content(object? controls) =>
        Map(("mesh", Map(("bp", controls), ("cc", null))));

    private static Dictionary<string, object?> DriverContent(Func<double, double, (double X, double Y)> map)
    {
        var content = Content(Controls(map));
        content["src"] = "blank/20:20:0:0";
        return content;
    }

    private static object?[] Controls(Func<double, double, (double X, double Y)> map)
    {
        var controls = new object?[32];
        for (int i = 0; i < 16; i++)
        {
            var point = map(i % 4 / 3d, i / 4 / 3d);
            controls[2 * i] = point.X;
            controls[2 * i + 1] = point.Y;
        }
        return controls;
    }

    private static byte[] Raw(params Func<double, double, (double X, double Y)>[] keyframes)
    {
        var result = new byte[sizeof(double) * 32 * keyframes.Length];
        int offset = 0;
        foreach (var keyframe in keyframes)
            foreach (double value in Controls(keyframe).Cast<double>())
            {
                BinaryPrimitives.WriteDoubleLittleEndian(result.AsSpan(offset), value);
                offset += sizeof(double);
            }
        return result;
    }

    private static Dictionary<string, object?> Combinator(string key, byte[] raw, int neutral) =>
        Map(("variable", Map(("key", key), ("meshCount", 2), ("rangeBegin", 0), ("rangeEnd", 1))),
            ("neutralIndex", neutral), ("rawMeshList", raw));

    private static void Equal((double X, double Y) want, (double X, double Y) actual)
    {
        if (!double.IsFinite(actual.X) || !double.IsFinite(actual.Y) ||
            Math.Abs(want.X - actual.X) > 1e-8 || Math.Abs(want.Y - actual.Y) > 1e-8)
            throw new Exception($"预期 {want}，得到 {actual}。");
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("无法验证的网格数据被接受。");
    }
}
