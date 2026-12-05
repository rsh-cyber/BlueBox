using System.IO;
using BlueBox.Core;

internal static class Task028RasterizerTests
{
    internal static void Run(Action<string, Action> test)
    {
        test("TASK-028 raster uses affine texel centers and half-open coverage", () =>
        {
            var mesh = PsbMeshRasterizer.Prepare(2, 2, (u, v) => (u + 0.5, v + 0.5));
            Check(mesh.IsAffine, "An affine mapping should take the affine path.");
            var pixels = Pixels(mesh);
            Check(pixels.Count == 4, "The far edges must exclude their pixel centers.");
            Check(pixels[(0, 0)] == (0, 0) && pixels[(1, 1)] == (1, 1),
                "The inverse transform must sample from the requested pixel centers.");
        });
        test("TASK-028 raster preserves reflected affine edges", () =>
        {
            var mesh = PsbMeshRasterizer.Prepare(2, 1, (u, v) => (3.5 - u, v));
            var pixels = Pixels(mesh);
            Check(pixels.Count == 2 && pixels[(2, 0)] == (1, 0.5) && pixels[(3, 0)] == (0, 0.5),
                "The reflected affine mapping must use the same half-open local interval.");
        });
        test("TASK-028 raster keeps reflected half-pixel coverage when only the interior warps", () =>
        {
            var flat=PsbMeshRasterizer.Prepare(3,2,(u,v)=>(3.5-u,v+0.5));
            var curved=PsbMeshRasterizer.Prepare(3,2,
                (u,v)=>(3.5-u+0.08*u*(3-u)*v*(2-v),v+0.5));
            Check(!curved.IsAffine && Pixels(flat).Keys.ToHashSet().SetEquals(Pixels(curved).Keys),
                "Changing only the mesh interior must not move or duplicate a boundary pixel.");
        });
        test("TASK-028 raster covers the curved strip without cracking vertical grid edges", () =>
        {
            var mesh = PsbMeshRasterizer.Prepare(9, 2, (u, v) => (u, v + u * (9 - u) / 8));
            var pixels = Pixels(mesh);
            Check(!mesh.IsAffine && pixels.Count == 18, "Every column of the curved strip must cover two centers.");
            Check(pixels.ContainsKey((0, 1)) && pixels.ContainsKey((8, 1)) &&
                  pixels.ContainsKey((4, 3)) && pixels.ContainsKey((4, 4)) &&
                  !pixels.ContainsKey((4, 2)), "The middle of the strip must bow down.");
            Near(pixels[(4, 3)].U, 4.5);
            Near(pixels[(4, 3)].V, 0.96875);
        });
        test("TASK-028 raster visits every shared diagonal center once", () =>
        {
            var mesh = PsbMeshRasterizer.Prepare(8, 8, (u, v) =>
            {
                double offset = u * (8 - u) / 16;
                return (u + offset, v + offset);
            });
            var pixels = Pixels(mesh);
            for (int i = 0; i < 8; i++)
            {
                var (u, v) = pixels[(i, i)];
                Near(u, v);
                Check(u >= 0 && u < 8, "A diagonal sample must remain inside the image.");
            }
        });
        test("TASK-028 raster accepts an orientation-reversing curved strip", () =>
        {
            var positive = Pixels(PsbMeshRasterizer.Prepare(9, 2,
                (u, v) => (u, v + u * (9 - u) / 8)));
            var negative = Pixels(PsbMeshRasterizer.Prepare(9, 2,
                (u, v) => (9 - u, v + u * (9 - u) / 8)));
            Check(negative.Count == positive.Count, "Reflecting a mesh changed its pixel coverage.");
            foreach (var (xy, uv) in positive)
            {
                var reflected = negative[(8 - xy.X, xy.Y)];
                Near(reflected.U, uv.U);
                Near(reflected.V, uv.V);
            }
        });
        test("TASK-028 raster detects a cubic with matching corners and midpoints", () =>
        {
            var mesh = PsbMeshRasterizer.Prepare(8, 2,
                (u, v) => (u, v + u * (8 - u) * (u - 4) / 8));
            var pixels = Pixels(mesh);
            Check(pixels.ContainsKey((2, -3)) && pixels.ContainsKey((5, 3)) &&
                  !pixels.ContainsKey((2, 1)) && !pixels.ContainsKey((5, 1)),
                "Cubic lobes between corners and midpoints must be retained.");
        });
        test("TASK-028 raster probes interiors of a composed curve with matching dyadic nodes", () =>
        {
            var mesh = PsbMeshRasterizer.Prepare(8, 2, (u, v) => (u, v + 2 * Math.Sin(Math.PI * u)));
            var pixels = Pixels(mesh);
            Check(pixels.Count == 16 && pixels.ContainsKey((0, 2)) && pixels.ContainsKey((1, -2)) &&
                  !pixels.ContainsKey((0, 0)) && !pixels.ContainsKey((1, 0)),
                "Matching dyadic grid nodes do not prove that the mapped interior is affine.");
        });
        test("TASK-028 raster maps barycentric UVs over a warped quadrilateral", () =>
        {
            var mesh = PsbMeshRasterizer.Prepare(4, 5, (u, v) => (u * (1 + v / 10), v));
            var uv = Pixels(mesh)[(2, 2)];
            Near(uv.U, 2);
            Near(uv.V, 2.5);
        });
        test("TASK-028 raster honors a bounded authored subdivision floor", () =>
        {
            static (double X,double Y) Curve(double u,double v)=>(u,v+u*(8-u)/100);
            var mesh=PsbMeshRasterizer.Prepare(8,2,Curve,minimumDivisions:16);
            Check(mesh.Divisions>=16 && Pixels(mesh).Count==16,"Authored density or strip coverage was lost.");
            Throws<InvalidDataException>(()=>PsbMeshRasterizer.Prepare(8,2,Curve,minimumDivisions:65));
        });
        test("TASK-028 raster rejects a folded mesh", () =>
            Throws<InvalidDataException>(() => PsbMeshRasterizer.Prepare(8, 4,
                (u, v) => ((u - 4) * (u - 4) / 2, v))));
        test("TASK-028 raster rejects a collapsed mesh", () =>
            Throws<InvalidDataException>(() => PsbMeshRasterizer.Prepare(8, 4, (u, _) => (u, 0))));
        test("TASK-028 raster rejects a globally overlapping mesh", () =>
        {
            Throws<InvalidDataException>(() => PsbMeshRasterizer.Prepare(8, 2, (u, v) =>
            {
                double angle = u * 5 * Math.PI / 16;
                return ((5 + v) * Math.Cos(angle), (5 + v) * Math.Sin(angle));
            }));
        });
        test("TASK-028 raster rejects nonfinite interior vertices", () =>
            Throws<InvalidDataException>(() => PsbMeshRasterizer.Prepare(8, 8,
                (u, v) => u == 2 && v == 2 ? (double.NaN, v) : (u, v))));
        test("TASK-028 raster rejects unbounded coordinates", () =>
            Throws<InvalidDataException>(() => PsbMeshRasterizer.Prepare(2, 2, (u, v) => (1_048_576 + u, v))));
        test("TASK-028 raster rejects a transform exceeding the pixel budget", () =>
            Throws<InvalidDataException>(() => PsbMeshRasterizer.Prepare(2, 2, (u, v) => (u * 3000, v * 3000))));
        test("TASK-028 raster rejects curvature exceeding the tessellation budget", () =>
        {
            int points = 0;
            Throws<InvalidDataException>(() => PsbMeshRasterizer.Prepare(8, 2, (u, v) =>
            {
                points++;
                return (u, v + 128 * u * (8 - u));
            }));
            Check(points < 30_000, "The rejected mesh must have a bounded number of mapping calls.");
        });
        test("TASK-028 raster stops mapping on cancellation", () =>
        {
            using var source = new CancellationTokenSource();
            int points = 0;
            Throws<OperationCanceledException>(() => PsbMeshRasterizer.Prepare(8, 8, (u, v) =>
            {
                if (++points == 12) source.Cancel();
                return (u, v);
            }, source.Token));
        });
        test("TASK-028 raster stops emitting samples on cancellation", () =>
        {
            using var source = new CancellationTokenSource();
            var mesh = PsbMeshRasterizer.Prepare(9, 2, (u, v) => (u, v + u * (9 - u) / 8));
            Throws<OperationCanceledException>(() =>
                PsbMeshRasterizer.Rasterize(mesh, (_, _, _, _) => source.Cancel(), source.Token));
        });
        test("TASK-028 raster samples only texels in the atlas crop", () =>
        {
            var image = new PgdRaster
            {
                Width = 4, Height = 1,
                Bgra = [100, 200, 40, 255, 255, 0, 0, 0, 0, 0, 255, 128, 0, 255, 0, 255]
            };
            var pixels = new ushort[12];
            ReadOnlySpan<double> coordinates = [0.01, 1, 1.99];
            for (int x = 0; x < coordinates.Length; x++)
            {
                var pixel = PsbMeshRasterizer.Sample(image, 1, 0, 2, 1, coordinates[x], 0.5, 1);
                PsbMeshRasterizer.SourceOver(pixels, x * 4, pixel);
            }
            Check(pixels.AsSpan().SequenceEqual((ushort[])[0, 0, 0, 0, 0, 0, 16448, 16448, 0, 0, 32896, 32896]),
                "Crop boundaries and transparent chroma must preserve pure premultiplied red.");
        });
        test("TASK-028 raster samples a four-texel premultiplied blend", () =>
        {
            var image = new PgdRaster
            {
                Width = 2, Height = 2,
                Bgra = [255, 0, 0, 0, 255, 0, 0, 128, 0, 255, 0, 255, 0, 0, 255, 64]
            };
            var pixel = PsbMeshRasterizer.Sample(image, 0, 0, 2, 2, 1, 1, 1);
            var pixels = new ushort[4];
            PsbMeshRasterizer.SourceOver(pixels, 0, pixel);
            Check(pixels.AsSpan().SequenceEqual((ushort[])[8224, 16384, 4112, 28720]),
                "Each alpha-weighted channel must contribute one quarter of the source value.");
        });
        test("TASK-028 raster source-over applies stencil coverage before 16-bit rounding", () =>
        {
            var red = new PgdRaster { Width = 1, Height = 1, Bgra = [0, 0, 255, 128] };
            var blue = new PgdRaster { Width = 1, Height = 1, Bgra = [255, 0, 0, 128] };
            var pixels = new ushort[4];
            var back = PsbMeshRasterizer.Sample(red, 0, 0, 1, 1, 0.5, 0.5, 1);
            var front = PsbMeshRasterizer.Sample(blue, 0, 0, 1, 1, 0.5, 0.5, 1);
            Check(PsbMeshRasterizer.SourceOver(pixels, 0, back), "The first layer must become visible.");
            Check(PsbMeshRasterizer.SourceOver(pixels, 0, front, 0.5), "The composite must remain visible.");
            Check(pixels.AsSpan().SequenceEqual((ushort[])[16448, 0, 24640, 41088]),
                "The partially covered foreground must retain the correct premultiplied background.");
        });
    }

    private static Dictionary<(int X, int Y), (double U, double V)> Pixels(PsbMeshRasterizer.Geometry mesh)
    {
        var pixels = new Dictionary<(int, int), (double, double)>();
        PsbMeshRasterizer.Rasterize(mesh, (x, y, u, v) =>
            Check(pixels.TryAdd((x, y), (u, v)), $"Pixel ({x}, {y}) was emitted twice."));
        return pixels;
    }

    private static void Near(double actual, double expected) =>
        Check(Math.Abs(actual - expected) <= 1e-8, $"Expected {expected}, got {actual}.");

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }
}
