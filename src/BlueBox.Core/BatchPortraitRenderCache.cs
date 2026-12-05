using static BlueBox.Core.MultiLayerPortraitComposer;

namespace BlueBox.Core;

/// <summary>Reuses decoded layers and their alpha weights within a sequential portrait batch.</summary>
/// <remarks>The optional fallback supplies straight BGRA pixels for formats the core decoder cannot read.</remarks>
public sealed class BatchPortraitRenderCache(Func<string, CancellationToken, PgdRaster>? fallback = null) : IDisposable
{
    private const int MaxImages = 128;
    private const int MaxRasterBytes = 128 * 1024 * 1024;
    private readonly Dictionary<string, LinkedListNode<CachedLayer>> _layers = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly LinkedList<CachedLayer> _recent = new();
    private long _rasterBytes;
    private bool _disposed;

    public byte[] RenderPng(IReadOnlyList<PortraitStackLayer> layers, CancellationToken token) =>
        MultiLayerPortraitComposer.RenderPng(layers, (path, ct) => GetLayer(path, ct).Header, ReadRaster, token);

    public long OpaqueWeight(PortraitStackLayer layer, CancellationToken token)
    {
        ValidateLayer(layer.Left, layer.Top, layer.Opacity);
        var image = GetLayer(layer.ImagePath, token);
        if (image.Weight is { } weight) return weight;
        var raster = GetRaster(image, token);
        weight = ComputeOpaqueWeight(raster.Bgra, token);
        image.Weight = weight;
        return weight;
    }

    private CachedLayer GetLayer(string path, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        token.ThrowIfCancellationRequested();
        var file = new FileInfo(AgentPaths.Input(path, directory: false));
        string fullPath = file.FullName;
        long length = file.Length;
        var modified = file.LastWriteTimeUtc;
        if (_layers.TryGetValue(fullPath, out var node))
        {
            if (node.Value.Length == length && node.Value.Modified == modified)
            {
                _recent.Remove(node);
                _recent.AddLast(node);
                return node.Value;
            }
            Remove(node);
        }

        CachedLayer cached;
        try { cached = new(fullPath, length, modified, ReadHeader(fullPath, token)); }
        catch (NotSupportedException) when (fallback != null)
        {
            var source = fallback(fullPath, token);
            cached = new(fullPath, length, modified, new(source.Width, source.Height, LayerFormat.Fallback));
            Remember(cached, source, token);
        }
        if (_layers.Count >= MaxImages) Remove(_recent.First!);
        _layers.Add(fullPath, _recent.AddLast(cached));
        return cached;
    }

    private PgdRaster ReadRaster(string path, LayerHeader expected, CancellationToken token)
    {
        var image = GetLayer(path, token);
        if (image.Header != expected) throw new IOException("合成图层尺寸或格式已变化，请重新加载图层。");
        return GetRaster(image, token);
    }

    private PgdRaster GetRaster(CachedLayer image, CancellationToken token)
    {
        if (image.Raster is { } raster) return raster;
        MakeRoom(RasterBytes(image.Header));
        try { raster = ReadLayer(image.Path, image.Header, token); }
        catch (NotSupportedException) when (fallback != null) { raster = fallback(image.Path, token); }
        Remember(image, raster, token);
        return raster;
    }

    private void Remember(CachedLayer image, PgdRaster raster, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long bytes = RasterBytes(image.Header);
        if (raster.Width != image.Header.Width || raster.Height != image.Header.Height || raster.Bgra.LongLength != bytes)
            throw new InvalidDataException("合成图层的尺寸与像素数据不符。");
        MakeRoom(bytes);
        image.Raster = raster;
        _rasterBytes += bytes;
    }

    private static long RasterBytes(LayerHeader header)
    {
        long pixels = (long)header.Width * header.Height;
        if (header.Width < 1 || header.Height < 1 || pixels > PgdDecoder.MaxPixels)
            throw new InvalidDataException("合成图层尺寸无效或超过 3200 万像素。");
        return pixels * 4;
    }

    private void MakeRoom(long bytes)
    {
        while (_rasterBytes + bytes > MaxRasterBytes) Remove(_recent.First!);
    }

    private void Remove(LinkedListNode<CachedLayer> node)
    {
        _layers.Remove(node.Value.Path);
        _recent.Remove(node);
        _rasterBytes -= node.Value.Raster?.Bgra.LongLength ?? 0;
    }

    public void Dispose()
    {
        _disposed = true;
        _layers.Clear();
        _recent.Clear();
        _rasterBytes = 0;
    }

    private sealed record CachedLayer(string Path, long Length, DateTime Modified, LayerHeader Header)
    {
        internal PgdRaster? Raster { get; set; }
        internal long? Weight { get; set; }
    }
}
