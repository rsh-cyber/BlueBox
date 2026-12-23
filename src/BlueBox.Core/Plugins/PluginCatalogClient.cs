using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace BlueBox.Core;

public enum PluginCatalogFetchStatus
{
    Available,
    NotPublished,
    SignatureInvalid,
    Failed
}

public sealed record PluginCatalogFetchResult(
    PluginCatalogFetchStatus Status,
    PluginCatalogManifest? Catalog,
    string? SourceName,
    string Message,
    IReadOnlyList<string> Diagnostics);

public sealed record PluginTransferProgress(string Stage, long CompletedBytes, long? TotalBytes);

public sealed class PluginCatalogClient : IDisposable
{
    public const string DefaultCatalogUrl = "https://github.com/rsh-cyber/BlueBox-Plugins/releases/latest/download/plugins.json";
    private const int CatalogLimit = 512 * 1024;
    private const int TransferBufferSize = 128 * 1024;
    private const long DiskReserve = 64L * 1024 * 1024;
    private const int MaxRedirects = 8;
    private static readonly string[] DomesticMirrorPrefixes = ["https://gh-proxy.com/", "https://ghproxy.vip/"];

    private readonly HttpClient _client;
    private readonly string _publicKeyPem;
    private readonly string _catalogUrl;
    private readonly TimeSpan _catalogTimeout;
    private readonly TimeSpan _stallTimeout;
    private readonly Func<string, long?> _readAvailableFreeSpace;

    public PluginCatalogClient()
        : this(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
        }, AppUpdateService.PublicKeyPem, DefaultCatalogUrl)
    { }

    internal PluginCatalogClient(
        HttpMessageHandler handler,
        string publicKeyPem,
        string? catalogUrl = null,
        TimeSpan? catalogTimeout = null,
        TimeSpan? stallTimeout = null,
        Func<string, long?>? readAvailableFreeSpace = null)
    {
        _publicKeyPem = publicKeyPem;
        _catalogUrl = catalogUrl ?? DefaultCatalogUrl;
        _catalogTimeout = catalogTimeout ?? TimeSpan.FromSeconds(15);
        _stallTimeout = stallTimeout ?? TimeSpan.FromSeconds(30);
        _readAvailableFreeSpace = readAvailableFreeSpace ?? ReadAvailableFreeSpace;
        _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd($"BlueBox/{AppUpdateService.CurrentVersion}");
        _client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
    }

    public async Task<PluginCatalogFetchResult> FetchCatalogAsync(
        bool preferDomesticMirror = true, string? mirrorPrefix = null, CancellationToken cancellationToken = default)
    {
        if (BlindRoundPaths.Current != null)
            return new(PluginCatalogFetchStatus.Failed, null, null, "当前为盲测模式，已禁用插件市场联网拉取。", []);

        cancellationToken.ThrowIfCancellationRequested();
        var diagnostics = new List<string>();
        bool sawNotFoundOfficial = false;
        bool sawSignatureError = false;

        foreach (var source in GetSources(_catalogUrl, preferDomesticMirror, mirrorPrefix))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_catalogTimeout);
            try
            {
                using var response = await SendHttpsAsync(source.Url, timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    diagnostics.Add($"{source.Name}：目录尚未发布（HTTP 404）。");
                    if (source.IsOfficial) sawNotFoundOfficial = true;
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new InvalidDataException($"HTTP {(int)response.StatusCode}。");

                byte[] payload = await ReadBoundedBytesAsync(response.Content, CatalogLimit, timeout.Token).ConfigureAwait(false);
                var catalog = PluginCatalogManifest.Parse(payload);
                if (!catalog.VerifySignature(_publicKeyPem))
                {
                    sawSignatureError = true;
                    diagnostics.Add($"{source.Name}：插件目录签名校验失败。");
                    continue;
                }
                string message = catalog.Plugins.Count == 0
                    ? "当前暂无可用插件。"
                    : $"已刷新插件目录，共 {catalog.Plugins.Count} 个官方扩展。";
                return new(PluginCatalogFetchStatus.Available, catalog, source.Name, message, diagnostics);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidDataException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                string reason = error is OperationCanceledException ? "请求超时。" : error.Message;
                diagnostics.Add($"{source.Name}：{reason}");
            }
        }

        if (sawSignatureError)
            return new(PluginCatalogFetchStatus.SignatureInvalid, null, null, "插件目录签名校验失败，已拒绝加载。", diagnostics);
        if (sawNotFoundOfficial)
            return new(PluginCatalogFetchStatus.NotPublished, null, "官方源", "官方插件目录暂未发布，当前暂无插件。", diagnostics);
        return new(PluginCatalogFetchStatus.Failed, null, null, "无法获取官方插件目录，请检查网络或使用本地导入。", diagnostics);
    }

    public async Task<string> DownloadPackageAsync(
        PluginCatalogEntry entry,
        string destinationDirectory,
        bool preferDomesticMirror = true,
        string? mirrorPrefix = null,
        IProgress<PluginTransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (BlindRoundPaths.Current != null)
            throw new InvalidOperationException("当前为盲测模式，已禁用插件市场联网下载。");

        ArgumentNullException.ThrowIfNull(entry);
        PluginMetadataValidator.ValidateCatalogEntry(entry);
        Directory.CreateDirectory(destinationDirectory);

        long? available = _readAvailableFreeSpace(destinationDirectory);
        if (available is not null && available.Value < entry.Package.Bytes + DiskReserve)
            throw new IOException("目标磁盘可用空间不足，无法下载该插件包。");

        string targetPath = Path.Combine(destinationDirectory, $".download-{Guid.NewGuid():N}.zip");
        var failures = new List<string>();
        bool succeeded = false;
        try
        {
            foreach (var source in GetSources(entry.Package.Url, preferDomesticMirror, mirrorPrefix))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (File.Exists(targetPath)) File.Delete(targetPath);
                    using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    headerTimeout.CancelAfter(_stallTimeout);
                    using var response = await SendHttpsAsync(source.Url, headerTimeout.Token).ConfigureAwait(false);
                    if (response.StatusCode != HttpStatusCode.OK)
                        throw new InvalidDataException($"HTTP {(int)response.StatusCode}。");
                    if (response.Content.Headers.ContentLength is long contentLength && contentLength != entry.Package.Bytes)
                        throw new InvalidDataException("服务器返回的文件大小与目录声明不一致。");

                    using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    using var file = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        TransferBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                    byte[] buffer = new byte[TransferBufferSize];
                    long downloaded = 0;
                    var watch = Stopwatch.StartNew();
                    progress?.Report(new("正在下载插件包…", 0, entry.Package.Bytes));

                    while (true)
                    {
                        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        stall.CancelAfter(_stallTimeout);
                        int read = await stream.ReadAsync(buffer.AsMemory(), stall.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        if (downloaded > entry.Package.Bytes - read)
                            throw new InvalidDataException("下载的插件包大小超过目录声明。");
                        await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        hash.AppendData(buffer, 0, read);
                        downloaded += read;
                        if (watch.ElapsedMilliseconds >= 150)
                        {
                            progress?.Report(new("正在下载插件包…", downloaded, entry.Package.Bytes));
                            watch.Restart();
                        }
                    }
                    if (downloaded != entry.Package.Bytes)
                        throw new InvalidDataException("插件包下载不完整。");
                    file.Flush(flushToDisk: true);
                    byte[] actualHash = hash.GetHashAndReset();
                    if (!CryptographicOperations.FixedTimeEquals(actualHash, Convert.FromHexString(entry.Package.Sha256)))
                        throw new InvalidDataException("插件包 SHA-256 校验失败。");

                    progress?.Report(new("插件包校验通过", downloaded, entry.Package.Bytes));
                    succeeded = true;
                    return targetPath;
                }
                catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    TryDeleteQuietly(targetPath);
                    failures.Add($"{source.Name}：{error.Message}");
                }
            }

            throw new IOException("所有下载源均失败：" + string.Join("；", failures));
        }
        finally
        {
            if (!succeeded) TryDeleteQuietly(targetPath);
        }
    }

    private async Task<HttpResponseMessage> SendHttpsAsync(string url, CancellationToken cancellationToken)
    {
        if (!AppUpdateManifest.TryGetHttpsUri(url, out var current))
            throw new InvalidDataException("下载地址必须是有效 HTTPS 地址。");

        for (int redirect = 0; redirect <= MaxRedirects; redirect++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.AcceptEncoding.Clear();
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and <= 399 && response.Headers.Location is { } location)
            {
                Uri next = location.IsAbsoluteUri ? location : new Uri(current, location);
                response.Dispose();
                if (!AppUpdateManifest.TryGetHttpsUri(next.AbsoluteUri, out var validatedNext))
                    throw new InvalidDataException("拒绝重定向到非 HTTPS 或不安全的地址。");
                current = validatedNext;
                continue;
            }
            return response;
        }
        throw new InvalidDataException("下载重定向次数超过上限。");
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long declared && declared > limit)
            throw new InvalidDataException("插件目录体积超过 512 KiB 上限。");
        using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (output.Length + read > limit)
                throw new InvalidDataException("插件目录体积超过 512 KiB 上限。");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static IReadOnlyList<(string Name, string Url, bool IsOfficial)> GetSources(
        string officialUrl, bool preferDomesticMirror, string? mirrorPrefix)
    {
        var list = new List<(string Name, string Url, bool IsOfficial)>();
        string custom = AppUpdateService.NormalizeMirrorPrefix(mirrorPrefix);
        if (custom.Length > 0)
            list.Add(("自定义镜像", custom + officialUrl, false));
        if (preferDomesticMirror)
        {
            for (int i = 0; i < DomesticMirrorPrefixes.Length; i++)
                list.Add(($"国内镜像 {i + 1}", DomesticMirrorPrefixes[i] + officialUrl, false));
        }
        list.Add(("官方源", officialUrl, true));
        return list;
    }

    private static long? ReadAvailableFreeSpace(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    public void Dispose() => _client.Dispose();
}
