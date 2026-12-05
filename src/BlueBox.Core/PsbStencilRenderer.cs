namespace BlueBox.Core;

// CPU counterpart of the stencil pass in xmoezzz/eluna's eluna_player/src/main.rs.
// Each color item samples the mask built from its DrawFrameInfo ancestor chain.
internal sealed class PsbStencilRenderer(
    IReadOnlyDictionary<int, PsbStencilRenderer.Owner> owners,
    IReadOnlyDictionary<int, PsbStencilRenderer.Bounds> sourceBounds,
    Action<int, Action<int, int, double>> rasterizeAlpha, CancellationToken token,
    Func<int,long>? rasterWork=null)
{
    private const int MaxMaskPixels = 32_000_000, MaxMaskSamples = 32_000_000;
    private const int MaxSourceReferences = 65_536, MaxChainLength = 254;
    private const double FragmentAlphaThreshold = 0.003;

    private readonly Dictionary<int, Mask> masks = [];
    private int maskPixels, maskSamples, candidateSamples, sourceReferences;

    internal enum Phase { Inner = 1, Outer = 2 }

    internal sealed record Owner(Phase Phase, int? ParentId, IReadOnlyList<int> SourceIds);

    internal readonly record struct Bounds(int Left, int Top, int Right, int Bottom)
    {
        internal bool HasArea => Left < Right && Top < Bottom;
        internal bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
        internal Bounds Union(Bounds other) => new(Math.Min(Left, other.Left), Math.Min(Top, other.Top),
            Math.Max(Right, other.Right), Math.Max(Bottom, other.Bottom));
        internal Bounds Intersect(Bounds other) => new(Math.Max(Left, other.Left), Math.Max(Top, other.Top),
            Math.Min(Right, other.Right), Math.Min(Bottom, other.Bottom));
    }

    internal sealed class Mask(Bounds bounds, byte[] stencil, byte initial, byte expected)
    {
        internal bool Contains(int x, int y) => bounds.Contains(x, y)
            ? stencil[(y - bounds.Top) * (bounds.Right - bounds.Left) + x - bounds.Left] == expected
            : initial == expected;
    }

    internal Mask? MaskFor(int? nearestOwnerId)
    {
        token.ThrowIfCancellationRequested();
        if (nearestOwnerId is not int id) return null;
        if (!masks.TryGetValue(id, out var mask))
        {
            mask = BuildMask(id);
            masks.Add(id, mask);
        }
        return mask;
    }

    private Mask BuildMask(int ownerId)
    {
        var chain = new List<Owner>();
        var seen = new HashSet<int>();
        Bounds? inner = null, outer = null;
        int innerCount = 0;
        bool hasOuter = false;
        for (int? cursor = ownerId; cursor is int id;)
        {
            token.ThrowIfCancellationRequested();
            if (!seen.Add(id)) throw new InvalidDataException("模板祖先引用存在循环。");
            if (chain.Count == MaxChainLength) throw new InvalidDataException("模板祖先深度超过预算。");
            if (!owners.TryGetValue(id, out var owner)) throw new InvalidDataException("缺少模板祖先图层。");
            chain.Add(owner);
            cursor = owner.ParentId;

            Bounds? group = null;
            foreach (int source in owner.SourceIds)
            {
                if (++sourceReferences > MaxSourceReferences) throw new InvalidDataException("模板源引用数量超过预算。");
                if (!sourceBounds.TryGetValue(source, out var bounds) || !bounds.HasArea)
                    throw new InvalidDataException("模板引用缺少有效的源图层几何。");
                group = group?.Union(bounds) ?? bounds;
            }

            switch (owner.Phase)
            {
                case Phase.Inner:
                    innerCount++;
                    var innerGroup = group.GetValueOrDefault();
                    inner = inner?.Intersect(innerGroup) ?? innerGroup;
                    break;
                case Phase.Outer:
                    hasOuter = true;
                    if (group is { } region) outer = outer?.Union(region) ?? region;
                    break;
                default:
                    throw new InvalidDataException("模板相位未获静态验证。");
            }
        }

        byte initial = hasOuter ? (byte)1 : (byte)0;
        byte expected = (byte)(initial + innerCount);
        // A retained pixel in a forward mask must lie inside every inner group's bounds.
        // With only outer masks, all pixels outside the union pass the stencil test.
        var maskBounds = inner ?? outer ?? default;
        if (!maskBounds.HasArea) return new(default, [], initial, expected);

        long width = (long)maskBounds.Right - maskBounds.Left;
        long height = (long)maskBounds.Bottom - maskBounds.Top;
        if (height > (MaxMaskPixels - maskPixels) / width)
            throw new InvalidDataException("模板缓冲像素超过预算。");
        int area = (int)(width * height);
        var stencil = new byte[area];
        maskPixels += area;
        if (initial != 0) Array.Fill(stencil, initial);

        byte reference = initial;
        foreach (var owner in chain)
        {
            if (owner.Phase != Phase.Inner) continue;
            WriteGroup(owner, maskBounds, stencil, reference, (byte)(reference + 1));
            reference++;
        }
        foreach (var owner in chain)
            if (owner.Phase == Phase.Outer)
                WriteGroup(owner, maskBounds, stencil, expected, (byte)(expected - 1));

        return new(maskBounds, stencil, initial, expected);
    }

    private void WriteGroup(Owner owner, Bounds maskBounds, byte[] stencil, byte reference, byte writeValue)
    {
        int width = maskBounds.Right - maskBounds.Left;
        void WriteSample(int x, int y, double alpha)
        {
            if (++maskSamples > MaxMaskSamples) throw new InvalidDataException("模板采样数量超过预算。");
            if ((maskSamples & 4095) == 0) token.ThrowIfCancellationRequested();
            if (!(alpha > FragmentAlphaThreshold) || !maskBounds.Contains(x, y)) return;
            int index = (y - maskBounds.Top) * width + x - maskBounds.Left;
            // EQUAL + INCR forms a union across this group's overlapping sources.
            if (stencil[index] == reference) stencil[index] = writeValue;
        }

        foreach (int source in owner.SourceIds)
        {
            token.ThrowIfCancellationRequested();
            var bounds=sourceBounds[source];
            if(!bounds.Intersect(maskBounds).HasArea)continue;
            long widthLong=(long)bounds.Right-bounds.Left;
            long heightLong=(long)bounds.Bottom-bounds.Top;
            long budget=rasterWork?.Invoke(source)??
                (heightLong<=MaxMaskSamples/widthLong?widthLong*heightLong:MaxMaskSamples+1L);
            if(budget<0 || budget>MaxMaskSamples-candidateSamples)
                throw new InvalidDataException("模板候选采样数量超过预算。");
            candidateSamples+=(int)budget;
            rasterizeAlpha(source, WriteSample);
        }
    }
}
