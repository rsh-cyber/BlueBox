using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace BlueBox.Core;

public sealed record LocalDownloadProgress(
    long DownloadedBytes,
    long TotalBytes,
    double BytesPerSecond,
    string SourceName,
    string Stage);

public sealed class LocalModelDownloader : IDisposable
{
    private const int BufferSize = 128 * 1024;
    private const long DiskSpaceReserve = 64L * 1024 * 1024;
    private readonly HttpClient _client;
    private readonly TimeSpan _stallTimeout;
    private readonly TimeSpan _firstRetryDelay;
    private readonly int _maxConsecutiveFailuresPerSource;
    private readonly int _maxReconnectsPerSource;
    private readonly Func<string, long?> _readAvailableFreeSpace;

    public LocalModelDownloader(HttpMessageHandler? handler = null)
        : this(handler, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1)) { }

    internal LocalModelDownloader(HttpMessageHandler? handler, TimeSpan stallTimeout, TimeSpan firstRetryDelay,
        int maxConsecutiveFailuresPerSource = 6, int maxReconnectsPerSource = 32,
        Func<string, long?>? readAvailableFreeSpace = null)
    {
        _stallTimeout = stallTimeout;
        _firstRetryDelay = firstRetryDelay;
        _maxConsecutiveFailuresPerSource = maxConsecutiveFailuresPerSource;
        _maxReconnectsPerSource = maxReconnectsPerSource;
        _readAvailableFreeSpace = readAvailableFreeSpace ?? ReadAvailableFreeSpace;
        _client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(15),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd($"BlueBox/{AppUpdateService.CurrentVersion}");
    }

    public async Task<string> DownloadAsync(
        LocalTranslationCatalog catalog,
        LocalModelEntry entry,
        bool preferDomesticMirror,
        Action<LocalDownloadProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(entry);
        if (!entry.IsBuiltIn || entry.Sources.Count == 0)
            throw new InvalidOperationException("自定义本地模型无需下载。");
        cancellationToken.ThrowIfCancellationRequested();

        string finalPath = catalog.GetModelFilePath(entry);
        if (catalog.IsDownloaded(entry))
        {
            if (string.IsNullOrWhiteSpace(entry.ExpectedSha256) || await VerifySha256Async(finalPath, entry.ExpectedSha256, cancellationToken).ConfigureAwait(false))
                return finalPath;
            File.Delete(finalPath);
        }

        Directory.CreateDirectory(catalog.ModelsDirectory);
        string partPath = catalog.GetPartialFilePath(entry);

        var orderedSources = OrderSources(entry.Sources, preferDomesticMirror);
        Exception? lastError = null;
        foreach (var source in orderedSources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await DownloadFromSourceAsync(source, catalog.ModelsDirectory, partPath, entry.ExpectedBytes, onProgress, cancellationToken).ConfigureAwait(false);
                lastError = null;
                break;
            }
            catch (Exception error) when (error is not InsufficientDiskSpaceException &&
                error is HttpRequestException or IOException or TimeoutException or OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lastError = error;
                if (error is MirrorRejectedException)
                    onProgress?.Invoke(new(catalog.GetPartialBytes(entry), entry.ExpectedBytes, 0, source.Name,
                        $"已跳过 {source.Name}：{error.Message}"));
            }
        }

        if (lastError != null)
            throw new IOException($"所有下载源均失败（已保留断点续传进度）：{lastError.Message}", lastError);

        if (!LocalTranslationCatalog.HasGgufMagic(partPath))
        {
            TryDelete(partPath);
            throw new InvalidDataException("下载的文件不是有效的 GGUF 模型（已清理临时文件），请更换下载源重试。");
        }

        if (!string.IsNullOrWhiteSpace(entry.ExpectedSha256))
        {
            long finalLen = new FileInfo(partPath).Length;
            onProgress?.Invoke(new(finalLen, finalLen, 0, "本地校验", "正在校验 SHA-256 完整性…"));
            bool valid = await VerifySha256Async(partPath, entry.ExpectedSha256, cancellationToken).ConfigureAwait(false);
            if (!valid)
            {
                TryDelete(partPath);
                throw new InvalidDataException("模型文件 SHA-256 校验未通过（已清理损坏的临时文件），请重新下载。");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        File.Move(partPath, finalPath, overwrite: true);
        long completedBytes = new FileInfo(finalPath).Length;
        onProgress?.Invoke(new(completedBytes, completedBytes, 0, "完成", "下载并校验完成。"));
        return finalPath;
    }

    public void Dispose() => _client.Dispose();

    private static IReadOnlyList<LocalModelSource> OrderSources(IReadOnlyList<LocalModelSource> sources, bool preferDomesticMirror) =>
        preferDomesticMirror
            ? sources.OrderByDescending(s => s.IsDomesticMirror).ToArray()
            : sources.OrderBy(s => s.IsDomesticMirror).ToArray();

    private async Task DownloadFromSourceAsync(
        LocalModelSource source,
        string modelsDirectory,
        string partPath,
        long expectedBytes,
        Action<LocalDownloadProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        int consecutiveFailures = 0;
        long? rejectedRangeOffset = null;
        for (int reconnects = 0; ; reconnects++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long existingBytes = LocalTranslationCatalog.GetPartialBytes(partPath);
            if (expectedBytes > 0 && existingBytes == expectedBytes)
                return;

            if (expectedBytes > 0)
                CheckDiskSpace(modelsDirectory, expectedBytes - existingBytes);
            long preservedBytes = expectedBytes > 0 && existingBytes > expectedBytes ? 0 : existingBytes;
            long requestedOffset = rejectedRangeOffset == preservedBytes ? 0 : preservedBytes;

            using var request = new HttpRequestMessage(HttpMethod.Get, source.Url);
            if (requestedOffset > 0)
                request.Headers.Range = new RangeHeaderValue(requestedOffset, null);

            onProgress?.Invoke(new(preservedBytes, expectedBytes, 0, source.Name,
                requestedOffset > 0 ? $"正在从 {source.Name} 断点续传…" : $"正在连接 {source.Name}…"));

            try
            {
                using var response = await WithIdleTimeoutAsync(token => new ValueTask<HttpResponseMessage>(
                    _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)), cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && requestedOffset > 0)
                {
                    CheckRangeTotal(response.Content.Headers.ContentRange?.Length, expectedBytes);
                    rejectedRangeOffset = requestedOffset;
                    throw new IOException("下载源无法接受当前断点，将重新请求完整文件。");
                }
                response.EnsureSuccessStatusCode();
                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
                    throw new MirrorRejectedException($"下载源返回 HTTP {(int)response.StatusCode}，无法接收模型文件。");
                await ReceiveResponseAsync(response, source, modelsDirectory, partPath, existingBytes, preservedBytes, requestedOffset,
                    expectedBytes, onProgress, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception error) when (IsTransient(error))
            {
                cancellationToken.ThrowIfCancellationRequested();
                long bytesAfter = LocalTranslationCatalog.GetPartialBytes(partPath);
                consecutiveFailures = bytesAfter > existingBytes ? 0 : consecutiveFailures + 1;
                if (consecutiveFailures > _maxConsecutiveFailuresPerSource || reconnects >= _maxReconnectsPerSource)
                    throw;

                onProgress?.Invoke(new(bytesAfter, expectedBytes, 0, source.Name,
                    $"正在从 {source.Name} 重试断点续传（第 {reconnects + 1} 次）… {error.Message}"));
                double delayMs = Math.Min(10_000, _firstRetryDelay.TotalMilliseconds * Math.Pow(2, Math.Max(0, consecutiveFailures - 1)));
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ReceiveResponseAsync(HttpResponseMessage response, LocalModelSource source, string modelsDirectory, string partPath,
        long existingBytes, long preservedBytes, long requestedOffset, long expectedBytes,
        Action<LocalDownloadProgress>? onProgress, CancellationToken cancellationToken)
    {
        bool partial = response.StatusCode == HttpStatusCode.PartialContent;
        long downloaded = partial ? requestedOffset : 0;
        long? responseEnd = response.Content.Headers.ContentLength;
        long totalBytes = expectedBytes > 0 ? expectedBytes : responseEnd.GetValueOrDefault();
        if (partial)
        {
            if (response.Content.Headers.ContentRange is not { HasRange: true, From: long from, To: long to } range ||
                !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) || from != requestedOffset)
                throw new IOException($"下载源返回的 Content-Range 起点与请求的 {requestedOffset} 字节不符。");

            CheckRangeTotal(range.Length, expectedBytes);
            totalBytes = expectedBytes > 0 ? expectedBytes : range.Length.GetValueOrDefault();
            if (totalBytes <= 0 || to >= totalBytes || (responseEnd is long length && length != to - from + 1))
                throw new MirrorRejectedException("下载源返回的 Content-Range 长度无效。");
            responseEnd = to + 1;
        }
        else if (expectedBytes > 0 && responseEnd is long length && length != expectedBytes)
        {
            throw new MirrorRejectedException($"下载源声明的长度为 {length} 字节，目录要求 {expectedBytes} 字节。");
        }

        if (expectedBytes <= 0)
            CheckDiskSpace(modelsDirectory, totalBytes - preservedBytes);

        await using var input = await WithIdleTimeoutAsync(token => new ValueTask<Stream>(response.Content.ReadAsStreamAsync(token)),
            cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(partPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.Read, BufferSize, useAsync: true);
        if (output.Length != existingBytes)
            throw new IOException("断点文件在连接期间发生变化，将按当前长度重新连接。");
        if (preservedBytes != existingBytes)
            output.SetLength(preservedBytes);
        output.Position = downloaded;

        byte[] buffer = new byte[BufferSize];
        byte[] prefixBuffer = downloaded < preservedBytes ? new byte[BufferSize] : [];
        Func<CancellationToken, ValueTask<int>> readChunk = token => input.ReadAsync(buffer.AsMemory(), token);
        long limit = responseEnd ?? (totalBytes > 0 ? totalBytes : long.MaxValue);
        var sw = Stopwatch.StartNew();
        long windowBytes = 0;
        long lastReportMs = 0;

        while (true)
        {
            int read = await WithIdleTimeoutAsync(readChunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (read > limit - downloaded)
            {
                // Keep only the prefix that preceded this rejected response.
                if (downloaded > preservedBytes)
                    output.SetLength(preservedBytes);
                throw new MirrorRejectedException("下载源返回的数据超过声明的字节范围。");
            }

            int prefixCount = (int)Math.Min(read, Math.Max(0, preservedBytes - downloaded));
            if (prefixCount > 0)
            {
                await output.ReadExactlyAsync(prefixBuffer.AsMemory(0, prefixCount), cancellationToken).ConfigureAwait(false);
                if (!buffer.AsSpan(0, prefixCount).SequenceEqual(prefixBuffer.AsSpan(0, prefixCount)))
                    throw new MirrorRejectedException($"下载源返回的文件前缀与已有分片不一致（从 {downloaded} 字节处核对），已保留原断点。");
            }
            int written = read - prefixCount;
            if (written > 0)
                await output.WriteAsync(buffer.AsMemory(prefixCount, written), cancellationToken).ConfigureAwait(false);
            downloaded += read;
            windowBytes += written;

            long nowMs = sw.ElapsedMilliseconds;
            if (nowMs - lastReportMs >= 200)
            {
                double elapsedSec = Math.Max(0.05, (nowMs - lastReportMs) / 1000.0);
                double speed = windowBytes / elapsedSec;
                string stage = downloaded < preservedBytes
                    ? $"正在核对 {source.Name} 返回的断点前缀…"
                    : $"正在从 {source.Name} 下载…";
                onProgress?.Invoke(new(Math.Max(downloaded, preservedBytes), totalBytes, speed, source.Name, stage));
                windowBytes = 0;
                lastReportMs = nowMs;
            }
        }
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        long requiredBytes = Math.Max(totalBytes, preservedBytes);
        if (downloaded < requiredBytes)
            throw new IOException($"连接在 {downloaded}/{requiredBytes} 字节处提前中断。");
        onProgress?.Invoke(new(downloaded, totalBytes, 0, source.Name, $"已从 {source.Name} 接收完成。"));
    }

    private async ValueTask<T> WithIdleTimeoutAsync<T>(Func<CancellationToken, ValueTask<T>> operation, CancellationToken cancellationToken)
    {
        using var idleTimeout = new CancellationTokenSource(_stallTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, idleTimeout.Token);
        try { return await operation(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && idleTimeout.IsCancellationRequested)
        {
            throw new IOException("下载连接超时无响应，正在自动重试…", error);
        }
    }

    private static bool IsTransient(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } status } => (int)status >= 500 || status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests,
        MirrorRejectedException or InsufficientDiskSpaceException => false,
        HttpRequestException or IOException or TimeoutException or OperationCanceledException => true,
        _ => false,
    };

    private static void CheckRangeTotal(long? declaredTotal, long expectedBytes)
    {
        if (declaredTotal is long total && expectedBytes > 0 && total != expectedBytes)
            throw new MirrorRejectedException($"下载源的 Content-Range 总长度为 {total} 字节，目录要求 {expectedBytes} 字节。");
    }

    private void CheckDiskSpace(string modelsDirectory, long remainingBytes)
    {
        if (remainingBytes <= 0 || _readAvailableFreeSpace(modelsDirectory) is not long available)
            return;

        decimal required = (decimal)remainingBytes + DiskSpaceReserve;
        if (available < required)
            throw new InsufficientDiskSpaceException($"模型目录磁盘空间不足：需要 {required:N0} 字节（含 64 MiB 预留），可用 {available:N0} 字节。");
    }

    private static long? ReadAvailableFreeSpace(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(path);
            return root is null ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception error) when (error is ArgumentException or IOException)
        {
            return null;
        }
    }

    private sealed class MirrorRejectedException(string message) : IOException(message);
    private sealed class InsufficientDiskSpaceException(string message) : IOException(message);

    internal static async Task<bool> VerifySha256Async(string filePath, string expectedSha256, CancellationToken cancellationToken)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, useAsync: true);
        byte[] buffer = new byte[256 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            sha.AppendData(buffer, 0, read);
        string actual = Convert.ToHexStringLower(sha.GetHashAndReset());
        return string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
