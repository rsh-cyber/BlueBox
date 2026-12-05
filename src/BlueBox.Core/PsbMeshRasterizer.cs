namespace BlueBox.Core;

internal static class PsbMeshRasterizer
{
    private const int InitialDivisions = 4, MaxDivisions = 64, MaxSide = 8192;
    private const long MaxPixels = 8_388_608, MaxSamples = 32_000_000;
    private const double MaxWorld = 1_048_576, MinDeterminant = 1e-12;
    private const double MaxScreenError = 1.0 / 16, MaxTexelError = 0.25;

    internal readonly record struct Bounds(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
        internal long Area => (long)Width * Height;
    }

    internal readonly record struct Point(double X, double Y);
    internal readonly record struct AffineInverse(double X, double Y, double A, double B, double C, double D)
    {
        internal (double U, double V) Apply(double x, double y)
        {
            x -= X;
            y -= Y;
            return (A * x + B * y, C * x + D * y);
        }
    }

    internal sealed class Geometry(int width, int height, Bounds bounds, long samples,
        AffineInverse inverse, Point[]? points = null, int divisions = 0, int orientation = 1)
    {
        internal int Width { get; } = width;
        internal int Height { get; } = height;
        internal Bounds Bounds { get; } = bounds;
        internal long SampleBudget { get; } = samples;
        internal int TriangleCount => Divisions * Divisions * 2;
        internal bool IsAffine => Divisions == 0;
        internal AffineInverse Inverse { get; } = inverse;
        internal ReadOnlySpan<Point> Points => points;
        internal int Divisions { get; } = divisions;
        internal int Orientation { get; } = orientation;
    }

    // U and V are image-local edge coordinates. The first texel center is (0.5, 0.5).
    internal static Geometry Prepare(int width, int height, Func<double, double, (double X, double Y)> map,
        CancellationToken token = default,int minimumDivisions=1)
    {
        if (width is < 1 or > 32768 || height is < 1 or > 32768)
            throw new InvalidDataException("变形网格的源纹理尺寸无效。");

        var coarse = ReadGrid(width, height, InitialDivisions, map, null, token);
        if (TryAffine(coarse, width, height, map, token, out var inverse))
        {
            var bounds = CheckedBounds(coarse);
            return new(width, height, bounds, bounds.Area, inverse);
        }
        if(minimumDivisions>MaxDivisions)
            throw new InvalidDataException("声明的网格细分超过预算。");

        // A shared uniform grid removes T-junctions. Test the next finer grid
        // against the current triangulation in both screen and texture space.
        int orientation = Winding(coarse, InitialDivisions, width, height, token);
        string failure = "变形网格超过细分精度预算。";
        for (int divisions = InitialDivisions; divisions <= MaxDivisions; divisions *= 2)
        {
            var fine = ReadGrid(width, height, divisions * 2, map, coarse, token);
            int fineOrientation = Winding(fine, divisions * 2, width, height, token);
            if (orientation == 0 || orientation != fineOrientation)
                failure = "变形网格出现折叠或退化三角形。";
            else if (!FitsFinerGrid(coarse, fine, divisions, width, height, map, token))
                failure = "变形网格超过细分精度预算。";
            else if (!SimpleBoundary(coarse, divisions, token) || !SimpleBoundary(fine, divisions * 2, token))
                failure = "变形网格边界自交。";
            else if(divisions>=minimumDivisions)
            {
                var bounds = CheckedBounds(coarse);
                long samples = CountSamples(coarse, divisions, token);
                return new(width, height, bounds, samples, default, coarse, divisions, orientation);
            }
            coarse = fine;
            orientation = fineOrientation;
        }

        throw new InvalidDataException(failure);
    }

    private static Point[] ReadGrid(int width, int height, int divisions,
        Func<double, double, (double X, double Y)> map, Point[]? previous, CancellationToken token)
    {
        int stride = divisions + 1, oldStride = divisions / 2 + 1;
        var points = new Point[stride * stride];
        for (int y = 0; y <= divisions; y++)
        {
            token.ThrowIfCancellationRequested();
            double v = (double)height * y / divisions;
            for (int x = 0; x <= divisions; x++)
            {
                int target = y * stride + x;
                if (previous != null && ((x | y) & 1) == 0)
                {
                    points[target] = previous[y / 2 * oldStride + x / 2];
                    continue;
                }
                points[target] = MapPoint(map, (double)width * x / divisions, v);
            }
        }
        token.ThrowIfCancellationRequested();
        return points;
    }

    private static Point MapPoint(Func<double, double, (double X, double Y)> map, double u, double v)
    {
        var (x, y) = map(u, v);
        if (!double.IsFinite(x) || !double.IsFinite(y) || Math.Abs(x) > MaxWorld || Math.Abs(y) > MaxWorld)
            throw new InvalidDataException("变形网格超出画布坐标预算。");
        return new(x, y);
    }

    private static bool TryAffine(Point[] grid, int width, int height,
        Func<double, double, (double X, double Y)> map, CancellationToken token, out AffineInverse inverse)
    {
        int stride = InitialDivisions + 1;
        var origin = grid[0];
        var right = grid[InitialDivisions];
        var bottom = grid[InitialDivisions * stride];
        double ax = right.X - origin.X, ay = right.Y - origin.Y;
        double bx = bottom.X - origin.X, by = bottom.Y - origin.Y;
        inverse = default;
        // Quarter probes distinguish cubic deformation with zero displacement at the corners and midpoint.
        for (int y = 0; y <= InitialDivisions; y++)
        for (int x = 0; x <= InitialDivisions; x++)
        {
            double u = (double)x / InitialDivisions, v = (double)y / InitialDivisions;
            if (!Matches(grid[y * stride + x], u, v))
                return false;
        }
        // A composed warp can agree with an affine map at every dyadic vertex.
        // Probe the two triangle interiors in each cell before using the fast path.
        for (int y = 0; y < InitialDivisions; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < InitialDivisions; x++)
            {
                double u0 = (x + 1.0 / 3) / InitialDivisions, u1 = (x + 2.0 / 3) / InitialDivisions;
                double v0 = (y + 1.0 / 3) / InitialDivisions, v1 = (y + 2.0 / 3) / InitialDivisions;
                if (!Matches(MapPoint(map, u1 * width, v0 * height), u1, v0) ||
                    !Matches(MapPoint(map, u0 * width, v1 * height), u0, v1))
                    return false;
            }
        }
        token.ThrowIfCancellationRequested();

        double a = ax / width, b = bx / height, c = ay / width, d = by / height;
        double determinant = a * d - b * c;
        if (Math.Abs(determinant) < MinDeterminant)
            throw new InvalidDataException("变形网格的仿射变换退化。");
        inverse = new(origin.X, origin.Y, d / determinant, -b / determinant, -c / determinant, a / determinant);
        return true;

        bool Matches(Point point, double u, double v) =>
            MatchesAffineComponent(point.X, origin.X, ax * u, bx * v) &&
            MatchesAffineComponent(point.Y, origin.Y, ay * u, by * v);
    }

    private static bool MatchesAffineComponent(double actual, double origin, double first, double second)
    {
        const double Roundoff = 8 * 2.220446049250313e-16;
        double scale = Math.Max(1, Math.Abs(origin) + Math.Abs(first) + Math.Abs(second));
        return Math.Abs(actual - (origin + first + second)) <= scale * Roundoff;
    }

    private static int Winding(Point[] grid, int divisions, int width, int height, CancellationToken token)
    {
        int stride = divisions + 1;
        double minArea = MinDeterminant * ((double)width * height / (divisions * divisions));
        int orientation = Math.Sign(Cross(grid[0], grid[1], grid[stride + 1]));
        if (orientation == 0) return 0;
        for (int y = 0; y < divisions; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < divisions; x++)
            {
                int at = y * stride + x;
                var a = grid[at];
                var d = grid[at + stride + 1];
                if (orientation * Cross(a, grid[at + 1], d) < minArea ||
                    orientation * Cross(a, d, grid[at + stride]) < minArea)
                    return 0;
            }
        }
        return orientation;
    }

    private static bool FitsFinerGrid(Point[] coarse, Point[] fine, int divisions,
        int width, int height, Func<double, double, (double X, double Y)> map, CancellationToken token)
    {
        int stride = divisions + 1, fineStride = 2 * divisions + 1;
        double du = (double)width / divisions, dv = (double)height / divisions;
        for (int y = 0; y < divisions; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < divisions; x++)
            {
                int at = y * stride + x, midpoint = (2 * y + 1) * fineStride + 2 * x + 1;
                var a = coarse[at];
                var b = coarse[at + 1];
                var c = coarse[at + stride];
                var d = coarse[at + stride + 1];
                var upper = TriangleInverse(a, b, d, du, 0, du, dv);
                var lower = TriangleInverse(a, d, c, du, dv, 0, dv);
                if (!FitsMidpoint(a, b, fine[midpoint - fineStride], upper) ||
                    !FitsMidpoint(b, d, fine[midpoint + 1], upper) ||
                    !FitsMidpoint(a, d, fine[midpoint], upper) ||
                    !FitsMidpoint(a, d, fine[midpoint], lower) ||
                    !FitsMidpoint(a, c, fine[midpoint - 1], lower) ||
                    !FitsMidpoint(c, d, fine[midpoint + fineStride], lower) ||
                    !FitsCentroid(a, b, d, MapPoint(map, (x + 2.0 / 3) * du, (y + 1.0 / 3) * dv), upper) ||
                    !FitsCentroid(a, d, c, MapPoint(map, (x + 1.0 / 3) * du, (y + 2.0 / 3) * dv), lower))
                    return false;
            }
        }
        token.ThrowIfCancellationRequested();
        return true;
    }

    private static AffineInverse TriangleInverse(Point origin, Point first, Point second,
        double firstU, double firstV, double secondU, double secondV)
    {
        double x1 = first.X - origin.X, y1 = first.Y - origin.Y;
        double x2 = second.X - origin.X, y2 = second.Y - origin.Y;
        double area = x1 * y2 - x2 * y1;
        return new(0, 0, (firstU * y2 - secondU * y1) / area, (secondU * x1 - firstU * x2) / area,
            (firstV * y2 - secondV * y1) / area, (secondV * x1 - firstV * x2) / area);
    }

    private static bool FitsMidpoint(Point start, Point end, Point actual, AffineInverse inverse) =>
        FitsDeviation(actual.X - (start.X + end.X) * 0.5, actual.Y - (start.Y + end.Y) * 0.5, inverse);

    private static bool FitsCentroid(Point a, Point b, Point c, Point actual, AffineInverse inverse) =>
        FitsDeviation(actual.X - (a.X + b.X + c.X) / 3, actual.Y - (a.Y + b.Y + c.Y) / 3, inverse);

    private static bool FitsDeviation(double dx, double dy, AffineInverse inverse)
    {
        if (dx * dx + dy * dy > MaxScreenError * MaxScreenError) return false;
        var (du, dv) = inverse.Apply(dx, dy);
        return Math.Abs(du) <= MaxTexelError && Math.Abs(dv) <= MaxTexelError;
    }

    // Consistent triangle winding with a simple perimeter also excludes global
    // overlaps in the tessellation. An orientation reversal of the whole sheet is valid.
    private static bool SimpleBoundary(Point[] grid, int divisions, CancellationToken token)
    {
        int stride = divisions + 1;
        Span<Point> edges = stackalloc Point[4 * divisions];
        for (int i = 0; i < divisions; i++)
        {
            edges[i] = grid[i];
            edges[divisions + i] = grid[i * stride + divisions];
            edges[2 * divisions + i] = grid[divisions * stride + divisions - i];
            edges[3 * divisions + i] = grid[(divisions - i) * stride];
        }

        for (int i = 0; i < edges.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var a = edges[i];
            var b = edges[(i + 1) % edges.Length];
            var previous = edges[(i + edges.Length - 1) % edges.Length];
            if (Cross(a, b, previous) == 0 &&
                (b.X - a.X) * (previous.X - a.X) + (b.Y - a.Y) * (previous.Y - a.Y) > 0)
                return false;
            int last = i == 0 ? edges.Length - 1 : edges.Length;
            for (int j = i + 2; j < last; j++)
                if (Intersects(a, b, edges[j], edges[(j + 1) % edges.Length]))
                    return false;
        }
        return true;
    }

    private static bool Intersects(Point a, Point b, Point c, Point d)
    {
        if (Math.Max(a.X, b.X) < Math.Min(c.X, d.X) || Math.Max(c.X, d.X) < Math.Min(a.X, b.X) ||
            Math.Max(a.Y, b.Y) < Math.Min(c.Y, d.Y) || Math.Max(c.Y, d.Y) < Math.Min(a.Y, b.Y))
            return false;
        return !SameSide(Cross(a, b, c), Cross(a, b, d)) && !SameSide(Cross(c, d, a), Cross(c, d, b));
    }

    private static bool SameSide(double first, double second) =>
        (first > 0 && second > 0) || (first < 0 && second < 0);

    private static double Cross(Point a, Point b, Point c) =>
        (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static Bounds CheckedBounds(Point[] points)
    {
        double left = points[0].X, right = left, top = points[0].Y, bottom = top;
        foreach (var point in points)
        {
            left = Math.Min(left, point.X);
            right = Math.Max(right, point.X);
            top = Math.Min(top, point.Y);
            bottom = Math.Max(bottom, point.Y);
        }
        var bounds = new Bounds((int)Math.Floor(left), (int)Math.Floor(top),
            (int)Math.Ceiling(right), (int)Math.Ceiling(bottom));
        if (bounds.Width is < 1 or > MaxSide || bounds.Height is < 1 or > MaxSide || bounds.Area > MaxPixels)
            throw new InvalidDataException("变形网格的画布尺寸超过预算或无效。");
        return bounds;
    }

    private static Bounds SampleBounds(Point a, Point b, Point c) => new(
        (int)Math.Ceiling(Math.Min(a.X, Math.Min(b.X, c.X)) - 0.5),
        (int)Math.Ceiling(Math.Min(a.Y, Math.Min(b.Y, c.Y)) - 0.5),
        (int)Math.Floor(Math.Max(a.X, Math.Max(b.X, c.X)) - 0.5) + 1,
        (int)Math.Floor(Math.Max(a.Y, Math.Max(b.Y, c.Y)) - 0.5) + 1);

    private static long CountSamples(Point[] grid, int divisions, CancellationToken token)
    {
        int stride = divisions + 1;
        long samples = 0;
        for (int y = 0; y < divisions; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < divisions; x++)
            {
                int at = y * stride + x;
                var a = grid[at];
                var d = grid[at + stride + 1];
                samples += SampleBounds(a, grid[at + 1], d).Area + SampleBounds(a, d, grid[at + stride]).Area;
                if (samples > MaxSamples) throw new InvalidDataException("变形网格的部件采样数量超过预算。");
            }
        }
        return samples;
    }

    internal static void Rasterize(Geometry geometry, Action<int, int, double, double> visit,
        CancellationToken token = default)
    {
        if (geometry.IsAffine)
        {
            var bounds = geometry.Bounds;
            for (int y = bounds.Top; y < bounds.Bottom; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = bounds.Left; x < bounds.Right; x++)
                {
                    var (u, v) = geometry.Inverse.Apply(x + 0.5, y + 0.5);
                    if (u >= 0 && u < geometry.Width && v >= 0 && v < geometry.Height)
                        visit(x, y, u, v);
                }
            }
        }
        else
        {
            int divisions = geometry.Divisions, stride = divisions + 1;
            double du = (double)geometry.Width / divisions, dv = (double)geometry.Height / divisions;
            var grid = geometry.Points;
            bool reverse = geometry.Orientation < 0;
            for (int y = 0; y < divisions; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < divisions; x++)
                {
                    int at = y * stride + x;
                    var a = new Vertex(grid[at], x * du, y * dv);
                    var b = new Vertex(grid[at + 1], (x + 1) * du, y * dv);
                    var c = new Vertex(grid[at + stride], x * du, (y + 1) * dv);
                    var d = new Vertex(grid[at + stride + 1], (x + 1) * du, (y + 1) * dv);
                    DrawTriangle(a, reverse ? d : b, reverse ? b : d, reverse, visit, token);
                    DrawTriangle(a, reverse ? c : d, reverse ? d : c, reverse, visit, token);
                }
            }
        }
        token.ThrowIfCancellationRequested();
    }

    private readonly record struct Vertex(Point Position, double U, double V);

    private readonly struct Edge
    {
        private readonly double x, y, dx, dy;
        private readonly int direction;
        private readonly bool topLeft;

        internal Edge(Vertex from,Vertex to,bool reverse)
        {
            // Use texture-space winding for equal-edge ties. This retains the affine
            // half-open perimeter after reflection while assigning shared edges exactly once.
            var first=reverse?to:from;
            var second=reverse?from:to;
            topLeft=second.V<first.V || (second.V==first.V && second.U>first.U);
            var (start,end)=(from.Position,to.Position);
            direction = start.X < end.X || (start.X == end.X && start.Y < end.Y) ? 1 : -1;
            // Evaluate a shared edge in one canonical direction. Its neighbor
            // receives the exact negation even when the edge rounds near zero.
            if (direction < 0) (start, end) = (end, start);
            x = start.X;
            y = start.Y;
            dx = end.X - x;
            dy = end.Y - y;
        }

        internal double Evaluate(double px, double py) => direction * (dx * (py - y) - dy * (px - x));
        internal bool Covers(double value) => value > 0 || (value == 0 && topLeft);
    }

    private static void DrawTriangle(Vertex a, Vertex b, Vertex c, bool reverse,Action<int, int, double, double> visit,
        CancellationToken token)
    {
        var bounds = SampleBounds(a.Position, b.Position, c.Position);
        if (bounds.Area == 0) return;
        var ea = new Edge(b,c,reverse);
        var eb = new Edge(c,a,reverse);
        var ec = new Edge(a,b,reverse);
        double inverseArea = 1 / Cross(a.Position, b.Position, c.Position);
        for (int y = bounds.Top; y < bounds.Bottom; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = bounds.Left; x < bounds.Right; x++)
            {
                if (!ea.Covers(ea.Evaluate(x + 0.5, y + 0.5))) continue;
                double wb = eb.Evaluate(x + 0.5, y + 0.5);
                if (!eb.Covers(wb)) continue;
                double wc = ec.Evaluate(x + 0.5, y + 0.5);
                if (!ec.Covers(wc)) continue;
                wb *= inverseArea;
                wc *= inverseArea;
                visit(x, y, a.U + (b.U - a.U) * wb + (c.U - a.U) * wc,
                    a.V + (b.V - a.V) * wb + (c.V - a.V) * wc);
            }
        }
    }

    // Alpha is normalized and the premultiplied color channels use the 16-bit canvas scale.
    internal readonly record struct Pixel(double Blue, double Green, double Red, double Alpha);

    internal static Pixel Sample(PgdRaster image, int left, int top, int width, int height,
        double u, double v, double opacity)
    {
        double x = Math.Clamp(u - 0.5, 0, width - 1);
        double y = Math.Clamp(v - 0.5, 0, height - 1);
        int x0 = (int)x, y0 = (int)y;
        int x1 = Math.Min(x0 + 1, width - 1), y1 = Math.Min(y0 + 1, height - 1);
        int stride = image.Width * 4, origin = (top * image.Width + left) * 4;
        int p00 = origin + y0 * stride + x0 * 4, p10 = origin + y0 * stride + x1 * 4;
        int p01 = origin + y1 * stride + x0 * 4, p11 = origin + y1 * stride + x1 * 4;
        byte[] src = image.Bgra;
        double fx = x - x0, fy = y - y0;
        double a00 = src[p00 + 3] * (1 - fx) * (1 - fy);
        double a10 = src[p10 + 3] * fx * (1 - fy);
        double a01 = src[p01 + 3] * (1 - fx) * fy;
        double a11 = src[p11 + 3] * fx * fy;
        double alpha = (a00 + a10 + a01 + a11) * opacity / 255;
        if (alpha <= 0) return default;
        double factor = opacity * ushort.MaxValue / (255 * 255);
        double Channel(int c) => (src[p00 + c] * a00 + src[p10 + c] * a10 +
            src[p01 + c] * a01 + src[p11 + c] * a11) * factor;
        return new(Channel(0), Channel(1), Channel(2), alpha);
    }

    internal static bool SourceOver(ushort[] canvas, int offset, Pixel source, double coverage = 1)
    {
        double alpha = source.Alpha * coverage;
        if (alpha <= 0) return false;
        double retain = 1 - alpha;
        canvas[offset] = Quantize(source.Blue * coverage + canvas[offset] * retain);
        canvas[offset + 1] = Quantize(source.Green * coverage + canvas[offset + 1] * retain);
        canvas[offset + 2] = Quantize(source.Red * coverage + canvas[offset + 2] * retain);
        canvas[offset + 3] = Quantize(alpha * ushort.MaxValue + canvas[offset + 3] * retain);
        return canvas[offset + 3] >= 129;
    }

    private static ushort Quantize(double value) => (ushort)Math.Min(ushort.MaxValue, (int)(value + 0.5));
}
