using System.Buffers.Binary;
using System.Globalization;
using PsbList = System.Collections.Generic.IReadOnlyList<object?>;
using PsbMap = System.Collections.Generic.IReadOnlyDictionary<string, object?>;

namespace BlueBox.Core;

internal static class PsbMeshTransform
{
    private const int SyncPosition = 1, SyncAngle = 2, SyncScale = 4, SyncShape = 8;
    private const double MaxCoordinate = 1_048_576, MaxControl = 64, MinimumSize = 1e-6;
    private const int MaxCombinators = 64, MaxCombinatorFrames = 256;
    internal const int MaxResourceLength = MaxCombinatorFrames * 32 * sizeof(double);

    // Eluna emote.rs recovers sub_10387C50 (patch evaluation), sub_1038B340
    // (control-point displacement addition), and sub_10353CF0 (ancestor order).
    internal static Layer Resolve(PsbMap fields, PsbMap? content, string? parameterKey = null,
        Func<string, double?>? variableValue = null, Func<object, ReadOnlyMemory<byte>?>? combinatorResource = null)
    {
        int transform = Integer(Get(fields, "meshTransform"), 0, 0, 1);
        int mask = Integer(Get(fields, "meshSyncChildMask"), 0, 0, 15);
        int coordinate = Integer(Get(fields, "coordinate"), 0, 0, 1);
        bool combine = Get(fields, "meshCombine") is bool value ? value : Integer(Get(fields, "meshCombine"), 0, 0, 1) != 0;
        var (divisionX, divisionY) = ReadDivision(Get(fields, "meshDivision"));
        Domain? blank = ReadBlank(content);

        Patch? frame = null;
        if (Get(content, "mesh") is { } valueMesh)
        {
            if (valueMesh is not PsbMap mesh || Get(mesh, "cc") != null || !mesh.TryGetValue("bp", out var controls))
                throw Bad("内容需要未获验证的网格坐标。");
            CheckKeys(mesh, "bp", "cc");
            frame = ReadPatch(controls);
        }
        if (content != null && content.TryGetValue("mbp", out var inline))
        {
            var compact = ReadPatch(inline);
            if (frame != null && !frame.HasSameControls(compact))
                throw Bad("网格控制点字段相互冲突。");
            frame ??= compact;
        }

        Patch? self = null, descendants = null;
        if (Get(fields, "meshCombinator") is { } valueCombinator)
        {
            if (valueCombinator is not PsbMap combinator || Get(combinator, "combinatorList") is not PsbList entries || entries.Count > MaxCombinators)
                throw Bad("网格组合列表无效或超过预算。");
            CheckKeys(combinator, "combinatorList");
            if (entries.Count != 0)
            {
                if (parameterKey == null && Get(fields, "parameterize") is { } parameter)
                    parameterKey = parameter is PsbMap p && Get(p, "id") is string id && id.Length != 0
                        ? id : throw Bad("网格组合的参数索引未解析。");
                for (int index = 0; index < entries.Count; index++)
                {
                    if (entries[index] is not PsbMap entry || Get(entry, "variable") is not PsbMap variable ||
                        Get(variable, "key") is not string { Length: > 0 } key)
                        throw Bad("网格组合的变量或记录无效。");
                    bool absolute = index == 0 && (parameterKey is null or "param" || parameterKey == key);
                    var patch = ReadCombinator(entry, variable, key, absolute, variableValue, combinatorResource);
                    if (absolute) self = patch;
                    else descendants = Patch.Add(descendants, patch);
                }
            }
        }

        Patch? direct = Patch.Add(self, frame);
        Patch? child = (mask & SyncShape) == 0 ? null : Patch.Add(direct, descendants);
        if (transform == 0 && (mask != 0 || direct is { IsIdentity: false } || descendants != null))
            throw Bad("网格内容与变形类型冲突。");
        return new(direct, child, blank, transform, mask, combine, coordinate, divisionX, divisionY);
    }

    internal readonly record struct Layer(Patch? Direct, Patch? Child, Domain? Blank, int Transform, int Mask,
        bool Combine, int Coordinate, int DivisionX, int DivisionY)
    {
        internal bool NeedsDomain => Transform == 1 && (Child != null || (Mask & 7) != 0 && Direct is { IsIdentity: false });

        internal Sync? GetSync(Domain? textureDomain = null)
        {
            if (Transform != 1 || (Mask & 7) == 0 || Direct is not { IsIdentity: false } patch) return null;
            return new(patch, RequireDomain(Blank ?? textureDomain), Mask, Coordinate);
        }
    }

    internal readonly record struct Domain(double Left, double Top, double Width, double Height)
    {
        internal static Domain AtOrigin(double width, double height, double originX, double originY) =>
            RequireDomain(new Domain(-originX, -originY, width, height));

        internal (double X, double Y) Warp(Patch patch, double x, double y)
        {
            if (patch.IsIdentity) return (x, y);
            var (u, v) = patch.Sample((x - Left) / Width, (y - Top) / Height);
            return (Left + u * Width, Top + v * Height);
        }
    }

    internal readonly record struct Resource(long Offset, int Length);

    internal static Domain Untrimmed(Domain cropped, PsbMap? clip)
    {
        if (clip == null) return cropped;
        CheckKeys(clip, "left", "top", "right", "bottom");
        var (width, left) = UntrimmedAxis(cropped.Width, Number(Get(clip, "left") ?? 0), Number(Get(clip, "right") ?? 1));
        var (height, top) = UntrimmedAxis(cropped.Height, Number(Get(clip, "top") ?? 0), Number(Get(clip, "bottom") ?? 1));
        return RequireDomain(new Domain(cropped.Left - left, cropped.Top - top, width, height));
    }

    private static (double Length, double Offset) UntrimmedAxis(double cropped, double start, double end)
    {
        if (cropped <= 0 || Math.Truncate(cropped) != cropped || start < 0 || end > 1 || end <= start)
            throw Bad("网格纹理裁剪的归一化边界无效。");

        // One single-precision ULP covers the serialized normalized endpoints.
        // Use the interval to detect ambiguity before choosing an integer size.
        const double tolerance = 1d / (1 << 24);
        double minSpan = Math.Max(0, end - tolerance) - Math.Min(1, start + tolerance);
        double maxSpan = Math.Min(1, end + tolerance) - Math.Max(0, start - tolerance);
        double size = Math.Ceiling(cropped / maxSpan);
        if (minSpan <= 0 || size != Math.Floor(cropped / minSpan) || size > MaxCoordinate)
            throw Bad("网格纹理裁剪无法唯一还原到原始像素尺寸。");
        double offset = Math.Round(start * size);
        if (offset + cropped > size || Math.Abs(offset / size - start) > tolerance ||
            Math.Abs((offset + cropped) / size - end) > tolerance)
            throw Bad("网格纹理裁剪的边缘与原始像素尺寸不符。");
        return (size, offset);
    }

    internal readonly record struct Affine(double A, double B, double C, double D, double X, double Y)
    {
        internal (double X, double Y) Apply(double x, double y) => (A * x + B * y + X, C * x + D * y + Y);

        internal Affine Inverse()
        {
            double det = A * D - B * C;
            if (!Bounded(A) || !Bounded(B) || !Bounded(C) || !Bounded(D) || !Bounded(X) || !Bounded(Y) ||
                !double.IsFinite(det) || Math.Abs(det) < 1e-12)
                throw Bad("网格驱动层仿射矩阵不可逆或越界。");
            return new(D / det, -B / det, -C / det, A / det, (B * Y - D * X) / det, (C * X - A * Y) / det);
        }
    }

    internal readonly struct Chain
    {
        private readonly Driver? head;
        private readonly bool canCombineWithHead;

        private Chain(Driver? head, bool canCombineWithHead)
        {
            this.head = head;
            this.canCombineWithHead = canCombineWithHead;
        }

        internal bool HasWarp => head?.HasWarp ?? false;
        internal int DivisionX => head?.DivisionX ?? 1;
        internal int DivisionY => head?.DivisionY ?? 1;

        internal Chain Advance(Layer current, Affine affine, Domain? textureDomain = null)
        {
            if (current.Transform != 1 || current.Child is not { } patch)
                return new(head, canCombineWithHead && current.Combine);

            int divisionX = current.DivisionX, divisionY = current.DivisionY;
            var parent = head;
            // The nearest eligible patch already represents every ancestor that it folded.
            // An ordinary structural layer blocks folding across it, while retaining those warps.
            if (current.Combine && canCombineWithHead && head != null)
            {
                patch = Patch.Add(patch, head.Patch)!;
                divisionX = Math.Max(divisionX, head.OwnDivisionX);
                divisionY = Math.Max(divisionY, head.OwnDivisionY);
                parent = head.Parent;
            }
            if (current.Coordinate != 0 && !patch.IsIdentity)
                throw Bad("三维坐标平面的形状网格未获静态验证。");
            var domain = RequireDomain(current.Blank ?? textureDomain);
            var inverse = patch.IsIdentity ? default : affine.Inverse();
            return new(new Driver(patch, domain, affine, inverse, divisionX, divisionY, parent), true);
        }

        internal (double X, double Y) Map(double x, double y)
        {
            for (var driver = head; driver != null && driver.HasWarp; driver = driver.Parent)
            {
                if (driver.Patch.IsIdentity) continue;
                var local = driver.Inverse.Apply(x, y);
                var warped = driver.Domain.Warp(driver.Patch, local.X, local.Y);
                (x, y) = driver.Affine.Apply(warped.X, warped.Y);
                if (!Bounded(x) || !Bounded(y)) throw Bad("祖先网格映射坐标越界。");
            }
            return (x, y);
        }
    }

    private sealed record Driver(Patch Patch, Domain Domain, Affine Affine, Affine Inverse,
        int OwnDivisionX, int OwnDivisionY, Driver? Parent)
    {
        internal bool HasWarp { get; } = !Patch.IsIdentity || Parent?.HasWarp == true;
        internal int DivisionX { get; } = Math.Max(OwnDivisionX, Parent?.DivisionX ?? 1);
        internal int DivisionY { get; } = Math.Max(OwnDivisionY, Parent?.DivisionY ?? 1);
    }

    internal static (double X, double Y) MapSprite(double x, double y, Domain source, Affine affine, Patch? patch, Chain chain,
        Domain? untrimmed = null)
    {
        double localX = source.Left + x, localY = source.Top + y;
        if (patch is { IsIdentity: false })
            (localX, localY) = (untrimmed ?? source).Warp(patch, localX, localY);
        var world = affine.Apply(localX, localY);
        return chain.Map(world.X, world.Y);
    }

    internal readonly record struct Sync(Patch Patch, Domain Domain, int Mask, int Coordinate)
    {
        internal (double X, double Y, double Z, double Angle, double ScaleX, double ScaleY) Apply(
            double x, double y, double z, double angle, double scaleX, double scaleY, long inheritance)
        {
            double v = Coordinate == 0 ? y : z;
            bool affectAngle = (Mask & SyncAngle) != 0 && (inheritance & 0x10) != 0;
            bool affectScale = (Mask & SyncScale) != 0 && (inheritance & 0x60) != 0;
            if (affectAngle || affectScale)
            {
                const double step = 0.0001;
                var xm = Domain.Warp(Patch, x - step, v);
                var xp = Domain.Warp(Patch, x + step, v);
                var ym = Domain.Warp(Patch, x, v - step);
                var yp = Domain.Warp(Patch, x, v + step);
                if (affectAngle)
                    angle += (Math.Atan2(xp.Y - xm.Y, xp.X - xm.X) + Math.Atan2(ym.X - yp.X, yp.Y - ym.Y)) * 90 / Math.PI;
                if (affectScale)
                {
                    // The native calculation measures the two triangles of the sampled diamond.
                    double twiceArea = TriangleDoubleArea(xm, xp, ym) + TriangleDoubleArea(xm, xp, yp);
                    double scale = Math.Sqrt(twiceArea) / (2 * step);
                    if ((inheritance & 0x20) != 0) scaleX *= scale;
                    if ((inheritance & 0x40) != 0) scaleY *= scale;
                }
            }
            if ((Mask & SyncPosition) != 0)
            {
                (x, v) = Domain.Warp(Patch, x, v);
                if (Coordinate == 0) y = v;
                else z = v;
            }
            if (!Bounded(x) || !Bounded(y) || !Bounded(z) || !Bounded(angle) || !Bounded(scaleX) || !Bounded(scaleY))
                throw Bad("网格子层联动的坐标或变换越界。");
            return (x, y, z, angle, scaleX, scaleY);
        }

        private static double TriangleDoubleArea((double X, double Y) a, (double X, double Y) b, (double X, double Y) c) =>
            Math.Abs((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X));
    }

    internal sealed class Patch
    {
        internal static readonly Patch Identity = new(null);
        private readonly double[]? offsets;
        internal bool IsIdentity => offsets == null;

        private Patch(double[]? offsets) => this.offsets = offsets;

        internal static Patch Create(double[] offsets)
        {
            bool identity = true;
            foreach (double value in offsets)
            {
                if (!double.IsFinite(value) || Math.Abs(value) > MaxControl + 1) throw Bad("网格控制点无效或越界。");
                identity &= value == 0;
            }
            return identity ? Identity : new(offsets);
        }

        internal bool HasSameControls(Patch other) => offsets.AsSpan().SequenceEqual(other.offsets);

        internal (double X, double Y) Sample(double u, double v)
        {
            if (!double.IsFinite(u) || !double.IsFinite(v)) throw Bad("网格参数坐标无效。");
            if (offsets == null) return (u, v);
            Span<double> horizontal = stackalloc double[4], vertical = stackalloc double[4];
            Weights(u, horizontal);
            Weights(v, vertical);
            double x = u, y = v;
            for (int row = 0; row < 4; row++)
            {
                for (int column = 0; column < 4; column++)
                {
                    int index = (row * 4 + column) * 2;
                    double weight = vertical[row] * horizontal[column];
                    x += weight * offsets[index];
                    y += weight * offsets[index + 1];
                }
            }
            if (!double.IsFinite(x) || !double.IsFinite(y)) throw Bad("贝塞尔网格变形坐标越界。");
            return (x, y);
        }

        internal static Patch? Add(Patch? first, Patch? second)
        {
            if (first?.offsets == null) return second ?? first;
            if (second?.offsets == null) return first;
            var combined = new double[32];
            for (int i = 0; i < combined.Length; i++) combined[i] = first.offsets[i] + second.offsets[i];
            return Create(combined);
        }

        internal static Patch Interpolate(Patch first, Patch second, double fraction)
        {
            if (fraction == 0 || first.HasSameControls(second)) return first;
            var points = new double[32];
            for (int i = 0; i < points.Length; i++)
            {
                double start = first.offsets?[i] ?? 0, end = second.offsets?[i] ?? 0;
                points[i] = start + (end - start) * fraction;
            }
            return Create(points);
        }

        private static void Weights(double t, Span<double> basis)
        {
            double s = 1 - t;
            basis[0] = s * s * s;
            basis[1] = 3 * s * s * t;
            basis[2] = 3 * s * t * t;
            basis[3] = t * t * t;
        }
    }

    private static Patch ReadPatch(object? data)
    {
        if (data == null) return Patch.Identity;
        if (data is not PsbList points || points.Count != 32) throw Bad("贝塞尔网格需要 32 个控制点分量。");
        var offsets = new double[32];
        for (int i = 0; i < offsets.Length; i++) offsets[i] = Displacement(i, Number(points[i]), absolute: true);
        return Patch.Create(offsets);
    }

    private static Patch ReadCombinator(PsbMap entry, PsbMap variable, string key, bool absolute,
        Func<string, double?>? variableValue, Func<object, ReadOnlyMemory<byte>?>? combinatorResource)
    {
        CheckKeys(entry, "variable", "neutralIndex", "rawMeshList");
        CheckKeys(variable, "key", "meshCount", "rangeBegin", "rangeEnd");
        int count = Integer(Get(variable, "meshCount"), 0, 1, MaxCombinatorFrames);
        int neutral = Integer(Get(entry, "neutralIndex"), -1, -1, count - 1);
        double begin = Number(Get(variable, "rangeBegin") ?? 0), end = Number(Get(variable, "rangeEnd") ?? 1);
        if (end < begin || count > 1 && end == begin) throw Bad("网格组合变量的范围无效。");
        double value = Number(variableValue?.Invoke(key) ?? (begin <= 0 && end >= 0 ? 0 :
            throw Bad("网格组合变量的归零值未获静态验证。")));
        if (Get(entry, "rawMeshList") is not { } raw) throw Bad("网格组合缺少控制点资源。");
        ReadOnlyMemory<byte>? memory = raw switch
        {
            byte[] bytes => bytes,
            ReadOnlyMemory<byte> bytes => bytes,
            _ => combinatorResource?.Invoke(raw)
        };
        if (memory is not { } data || data.Length != count * 32 * sizeof(float) && data.Length != count * 32 * sizeof(double))
            throw Bad("网格组合资源缺失或长度不符。");
        int stride = data.Length / (count * 32);
        double position = count == 1 ? 0 : Math.Clamp((value - begin) / (end - begin), 0, 1) * (count - 1);
        int first = (int)position, second = (int)Math.Ceiling(position);
        return Patch.Interpolate(ReadRawPatch(data.Span, first, neutral, stride, absolute),
            ReadRawPatch(data.Span, second, neutral, stride, absolute), position - first);
    }

    private static Patch ReadRawPatch(ReadOnlySpan<byte> data, int index, int neutral, int stride, bool absolute)
    {
        if (index == neutral) return Patch.Identity;
        var offsets = new double[32];
        int start = index * offsets.Length * stride;
        for (int i = 0; i < offsets.Length; i++)
        {
            var cell = data.Slice(start + i * stride, stride);
            double value = stride == sizeof(float) ? BinaryPrimitives.ReadSingleLittleEndian(cell) : BinaryPrimitives.ReadDoubleLittleEndian(cell);
            offsets[i] = Displacement(i, value, absolute);
        }
        return Patch.Create(offsets);
    }

    private static double Displacement(int index, double value, bool absolute)
    {
        if (!double.IsFinite(value) || Math.Abs(value) > MaxControl) throw Bad("贝塞尔网格控制点无效或越界。");
        if (!absolute) return value;
        double origin = (index % 2 == 0 ? index / 2 % 4 : index / 8) / 3d;
        // Neutral grids are written with either single or double precision.
        return value == (double)(float)origin ? 0 : value - origin;
    }

    private static Domain? ReadBlank(PsbMap? content)
    {
        if (Get(content, "src") is not string source) return null;
        string? encoded = source == "blank" ? Get(content, "icon") as string :
            source.StartsWith("blank/", StringComparison.Ordinal) ? source[6..] : null;
        if (encoded == null)
        {
            if (source == "blank") throw Bad("透明网格部件缺少边界。");
            return null;
        }
        if (Get(content, "icon") is { } icon && !Equals(icon, encoded)) throw Bad("透明网格部件的边界相互冲突。");
        if (encoded.Length > 128) throw Bad("透明网格部件的边界长度越界。");
        var components = encoded.Split(':');
        if (components.Length != 4) throw Bad("透明网格部件的边界格式无效。");
        Span<double> dimensions = stackalloc double[4];
        for (int i = 0; i < components.Length; i++)
            if (!double.TryParse(components[i], NumberStyles.Float, CultureInfo.InvariantCulture, out dimensions[i]) || !Bounded(dimensions[i]))
                throw Bad("透明网格部件的边界无效。");
        return Domain.AtOrigin(dimensions[0], dimensions[1], dimensions[2] + Number(Get(content, "ox") ?? 0),
            dimensions[3] + Number(Get(content, "oy") ?? 0));
    }

    private static Domain RequireDomain(Domain? domain)
    {
        if (domain is not { } box || !Bounded(box.Left) || !Bounded(box.Top) || !Bounded(box.Width) || !Bounded(box.Height) ||
            box.Width < MinimumSize || box.Height < MinimumSize || !Bounded(box.Left + box.Width) || !Bounded(box.Top + box.Height))
            throw Bad("网格驱动缺少有效的部件定义域。");
        return box;
    }

    private static (int X, int Y) ReadDivision(object? value)
    {
        if (value is PsbList list)
        {
            if (list.Count != 2 || list[0] == null || list[1] == null) throw Bad("网格分割需要两个轴向整数。");
            return (Integer(list[0], 0, 1, 256), Integer(list[1], 0, 1, 256));
        }
        if (value is PsbMap axes)
        {
            CheckKeys(axes, "x", "y", "width", "height", "divisionX", "divisionY");
            int x = ReadAxis(axes, 0, "x", "width", "divisionX");
            return (x, ReadAxis(axes, x, "y", "height", "divisionY"));
        }
        int n = Integer(value, 1, 1, 256);
        return (n, n);
    }

    private static int ReadAxis(PsbMap axes, int fallback, params string[] keys)
    {
        int? result = null;
        foreach (string name in keys)
        {
            if (Get(axes, name) is not { } value) continue;
            int axis = Integer(value, 0, 1, 256);
            if (result.HasValue && result.Value != axis) throw Bad("网格分割的轴向字段相互冲突。");
            result = axis;
        }
        if (result == null && fallback == 0) throw Bad("网格分割缺少横向密度。");
        return result ?? fallback;
    }

    private static void CheckKeys(PsbMap map, params string[] known)
    {
        foreach (string key in map.Keys)
            if (!known.Contains(key, StringComparer.Ordinal)) throw Bad("出现未获验证的网格字段 " + key + "。");
    }

    private static object? Get(PsbMap? fields, string name) => fields != null && fields.TryGetValue(name, out var value) ? value : null;

    private static int Integer(object? value, int fallback, int minimum, int maximum)
    {
        double number = value == null ? fallback : Number(value);
        if (number < minimum || number > maximum || Math.Truncate(number) != number) throw Bad("网格字段的整数值无效或越界。");
        return (int)number;
    }

    private static double Number(object? value)
    {
        double number = value switch
        {
            long l => l, int i => i, uint u => u, short s => s, byte b => b, float f => f, double d => d,
            _ => double.NaN
        };
        return Bounded(number) ? number : throw Bad("网格字段的数值无效或越界。");
    }

    private static bool Bounded(double value) => double.IsFinite(value) && Math.Abs(value) <= MaxCoordinate;
    private static InvalidDataException Bad(string message) => new(message);
}
