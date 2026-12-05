using System.Security.Cryptography;

namespace BlueBox.Core;

public sealed class PgdImageSet
{
    private const int MaxInputBytes = 256 * 1024 * 1024;
    private const long MaxRetainedInputBytes = 2L * MaxInputBytes;
    private readonly long _maxRetainedInputBytes;
    private readonly ProjectSession _project;
    private readonly CancellationToken _token;
    private readonly Dictionary<string, List<AssetRecord>> _names;
    private readonly Dictionary<string, (PgdRaster Raster, LinkedListNode<string> Node)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _order = new();
    private readonly HashSet<string> _decoding = new(StringComparer.OrdinalIgnoreCase);
    private long _cacheBytes;
    private long _retainedInputBytes;
    public Dictionary<string, string> Dependencies { get; } = new(StringComparer.OrdinalIgnoreCase);
    public PgdImageSet(ProjectSession project, CancellationToken token = default)
        : this(project, token, MaxRetainedInputBytes) { }

    internal PgdImageSet(ProjectSession project, CancellationToken token, long maxRetainedInputBytes)
    {
        _project = project;
        _token = token;
        _maxRetainedInputBytes = maxRetainedInputBytes;
        _names = project.Assets.Where(a => a.Name.EndsWith(".pgd", StringComparison.OrdinalIgnoreCase))
            .GroupBy(a => Path.GetFileName(a.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
    }
    public AssetRecord ResolveBase(AssetRecord source, string name)
    {
        if (!_names.TryGetValue(name, out var matches)) throw new InvalidDataException("缺少 PGD3 基底：" + name);
        var local = matches.Where(a => a.Package.Equals(source.Package, StringComparison.OrdinalIgnoreCase)).ToList();
        if (local.Count > 0) matches = local;
        if (matches.Count > 1 && matches.Select(a => a.Sha256).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
            throw new InvalidDataException("PGD3 基底有多个不同版本，不能自动选用：" + name);
        return matches[0];
    }
    public PgdRaster Decode(AssetRecord asset)
    {
        _token.ThrowIfCancellationRequested();
        if (_cache.TryGetValue(asset.Id, out var cached))
        { _order.Remove(cached.Node); _order.AddFirst(cached.Node); return cached.Raster; }
        if (_decoding.Count >= 32 || !_decoding.Add(asset.Id)) throw new InvalidDataException("PGD3 基底依赖存在循环或超过层级限制。");
        long retained = 0;
        try
        {
            if (!SafeFiles.Within(asset.RawPath, _project.Root) || !File.Exists(asset.RawPath) ||
                (File.GetAttributes(asset.RawPath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("PGD 来源不在当前项目内。");
            using var input = File.OpenRead(asset.RawPath);
            long length = input.Length;
            if (length > MaxInputBytes) throw new InvalidDataException("PGD 文件超过读取上限。");
            if (length > _maxRetainedInputBytes - _retainedInputBytes)
                throw new InvalidDataException("PGD3 基底依赖累计大小超出解码上限。");
            retained = length;
            _retainedInputBytes += retained;
            byte[] file = new byte[(int)length];
            input.ReadExactly(file);
            if (asset.Sha256.Length == 0 || !Convert.ToHexString(SHA256.HashData(file)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("PGD 原文件已变化，请保留修改并新建项目：" + asset.Name);
            var raster = PgdDecoder.Decode(file, name => {
                var basis = ResolveBase(asset, name); Dependencies[asset.Id] = basis.Id;
                return Decode(basis);
            }, _token);
            const long capacity = 64L * 1024 * 1024;
            if (raster.Bgra.Length <= capacity)
            {
                while (_cacheBytes + raster.Bgra.Length > capacity && _order.Last is { } tail)
                {
                    _cacheBytes -= _cache[tail.Value].Raster.Bgra.Length; _cache.Remove(tail.Value); _order.RemoveLast();
                }
                var node = _order.AddFirst(asset.Id); _cache.Add(asset.Id, (raster, node)); _cacheBytes += raster.Bgra.Length;
            }
            return raster;
        }
        finally
        {
            _retainedInputBytes -= retained;
            _decoding.Remove(asset.Id);
        }
    }
}
