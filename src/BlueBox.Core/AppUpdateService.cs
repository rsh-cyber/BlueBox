using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace BlueBox.Core;

public sealed class AppUpdateService : IDisposable
{
    public const string DefaultManifestUrl = "https://github.com/rsh-cyber/BlueBox/releases/latest/download/latest.json";
    public const string DefaultReleasePageUrl = "https://github.com/rsh-cyber/BlueBox/releases/latest";
    public const string PublicKeyPem = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEgdXBiPVQE9fp8GWGaYB22d/FNuK4
        lKumU9YojhX3iVZSiOilkazdhzUzu3q09CdVvagMQTEknqRV/BbUJG0ZVA==
        -----END PUBLIC KEY-----
        """;

    private const int ManifestLimit = 512 * 1024;
    private const int TransferBufferSize = 128 * 1024;
    private const long DiskReserve = 64L * 1024 * 1024;
    private const int MaxRedirects = 8;
    private const int MaxRangesPerSource = 32;
    private static readonly string[] DomesticMirrorPrefixes = ["https://gh-proxy.com/", "https://ghproxy.vip/"];
    private readonly HttpClient _client;
    private readonly string _publicKeyPem;
    private readonly AppSemanticVersion _current;
    private readonly TimeSpan _manifestTimeout;
    private readonly TimeSpan _stallTimeout;
    private readonly Func<string, long?> _readAvailableFreeSpace;

    public static string CurrentVersion { get; } = ReadAssemblyVersion();

    public AppUpdateService()
        : this(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        }, PublicKeyPem) { }

    internal AppUpdateService(HttpMessageHandler handler, string publicKeyPem, string? currentVersion = null,
        TimeSpan? manifestTimeout = null, TimeSpan? stallTimeout = null, Func<string, long?>? readAvailableFreeSpace = null)
    {
        _publicKeyPem = publicKeyPem;
        _current = AppSemanticVersion.Parse(currentVersion ?? CurrentVersion);
        _manifestTimeout = manifestTimeout ?? TimeSpan.FromSeconds(15);
        _stallTimeout = stallTimeout ?? TimeSpan.FromSeconds(30);
        _readAvailableFreeSpace = readAvailableFreeSpace ?? ReadAvailableFreeSpace;
        _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd($"BlueBox/{CurrentVersion}");
        _client.DefaultRequestHeaders.AcceptEncoding.ParseAdd("identity");
    }

    public static string NormalizeMirrorPrefix(string? prefix)
    {
        string value = prefix?.Trim() ?? "";
        if (value.Length == 0)
            return "";
        if (!AppUpdateManifest.TryGetHttpsUri(value, out var uri) || value.Contains('?') || value.Contains('#'))
            throw new ArgumentException("镜像前缀必须为 HTTPS 地址，且不能包含凭据、查询参数或片段。", nameof(prefix));
        return uri.AbsoluteUri.TrimEnd('/') + "/";
    }

    public async Task<AppUpdateCheckResult> CheckForUpdatesAsync(bool preferDomesticMirror = true, string? mirrorPrefix = null,
        bool allowPrerelease = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var failures = new List<string>();
        AppUpdateCheckResult? fallback = null;
        AppSemanticVersion? fallbackVersion = null;
        foreach (var source in GetSources(DefaultManifestUrl, preferDomesticMirror, mirrorPrefix))
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_manifestTimeout);
            AppUpdateManifest manifest;
            try
            {
                using var response = await SendHttpsAsync(source.Url, 0, timeout.Token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new InvalidDataException($"HTTP {(int)response.StatusCode}。");
                manifest = AppUpdateManifest.Parse(await ReadManifestAsync(response.Content, timeout.Token).ConfigureAwait(false));
                if (!manifest.VerifySignature(_publicKeyPem))
                    throw new InvalidDataException("更新清单签名校验失败。");
            }
            catch (Exception error) when (IsSourceError(error) || error is JsonException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string reason = error is JsonException ? "响应不是有效的更新清单 JSON。" : DescribeSourceError(error);
                failures.Add($"{source.Name}：{reason}");
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var version = AppSemanticVersion.Parse(manifest.Version);
            AppUpdateCheckResult candidate;
            if (version.CompareTo(_current) <= 0)
                candidate = Result(AppUpdateCheckStatus.UpToDate, manifest, null, source.Name, "当前已是最新可用版本。");
            else if (version.IsPrerelease && !_current.IsPrerelease && !allowPrerelease)
                candidate = Result(AppUpdateCheckStatus.PrereleaseIgnored, manifest, null, source.Name, "当前未启用预发布更新。");
            else if (SelectPackage(manifest, out _) is { } selected)
                return WithDiagnostics(Result(AppUpdateCheckStatus.UpdateAvailable, manifest, selected, source.Name, $"发现新版本 {manifest.Version}。"));
            else
                candidate = Result(AppUpdateCheckStatus.Failed, manifest, null, source.Name, "发布清单未提供兼容的更新包。");

            // The official source comes last and breaks equal-version ties.
            if (version.CompareTo(fallbackVersion) >= 0)
            {
                fallback = candidate;
                fallbackVersion = version;
            }
        }
        return WithDiagnostics(fallback ?? Result(AppUpdateCheckStatus.Failed, null, null, null, "所有更新源均未返回可以验证的清单。"));

        AppUpdateCheckResult WithDiagnostics(AppUpdateCheckResult result) => failures.Count == 0
            ? result
            : result with { Message = result.Message + " " + string.Join(" ", failures) };
    }

    public async Task<string> DownloadPackageAsync(AppUpdateCheckResult update, string targetRoot, bool preferDomesticMirror = true,
        string? mirrorPrefix = null, IProgress<AppUpdateProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        cancellationToken.ThrowIfCancellationRequested();
        if (update is not { Status: AppUpdateCheckStatus.UpdateAvailable, Manifest: { } manifest, SelectedPackage: { } package } ||
            !manifest.VerifySignature(_publicKeyPem) || AppSemanticVersion.Parse(manifest.Version).CompareTo(_current) <= 0 ||
            package != SelectPackage(manifest, out string kind))
            throw new InvalidDataException("更新包与当前版本或经过签名校验的更新清单不一致。");

        IReadOnlyList<UpdateSource> sources = GetSources(package.Url, preferDomesticMirror, mirrorPrefix);
        string root = AgentPaths.Input(targetRoot, directory: true);
        string updatesDirectory = AgentPaths.Output(Path.Combine(root, "Data", "updates"), directory: true);
        Directory.CreateDirectory(updatesDirectory);
        string lockPath = AgentPaths.Output(Path.Combine(updatesDirectory, "update.lock"), directory: false);
        using var updateLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        PortableUpdateApplier.RejectConflictingUpdate(updatesDirectory, Environment.ProcessId);
        string stagingDirectory = AgentPaths.Output(Path.Combine(updatesDirectory, "staging"), directory: true);
        Directory.CreateDirectory(stagingDirectory);
        string finalPath = AgentPaths.Output(Path.Combine(stagingDirectory, $"{manifest.Version}-{kind}.zip"), directory: false);
        string partPath = AgentPaths.Output(finalPath + ".part", directory: false);
        var partial = new DownloadPart(partPath);
        File.Delete(AgentPaths.Output(partial.CopyPath, directory: false));

        if (File.Exists(finalPath))
        {
            if (await VerifyFileAsync(finalPath, package, cancellationToken).ConfigureAwait(false))
                return finalPath;
            File.Delete(finalPath);
        }

        if (PartialLength(partPath) >= package.Size)
        {
            if (await VerifyFileAsync(partPath, package, cancellationToken).ConfigureAwait(false))
                return PromotePart(partPath, finalPath, package.Size, progress, cancellationToken);
            File.Delete(partPath);
        }

        var failures = new List<string>();
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long initialOffset = PartialLength(partPath);
            if (initialOffset == package.Size)
            {
                if (await VerifyFileAsync(partPath, package, cancellationToken).ConfigureAwait(false))
                    return PromotePart(partPath, finalPath, package.Size, progress, cancellationToken);
                File.Delete(partPath);
                initialOffset = 0;
            }
            try
            {
                await TransferFromSourceAsync(source, partial, initialOffset, package.Size, progress, cancellationToken).ConfigureAwait(false);
                progress?.Report(new("正在校验更新包的 SHA-256…", package.Size, package.Size));
                if (!await VerifyFileAsync(partPath, package, cancellationToken).ConfigureAwait(false))
                {
                    File.Delete(partPath);
                    // A resumed transfer can have a bad prefix from a prior source. If the last source
                    // supplied only the remainder, give it one independent attempt from byte zero.
                    if (initialOffset == 0 || source != sources[^1])
                        throw new InvalidDataException("更新包的大小或 SHA-256 校验失败。");

                    await TransferFromSourceAsync(source, partial, 0, package.Size, progress, cancellationToken).ConfigureAwait(false);
                    if (!await VerifyFileAsync(partPath, package, cancellationToken).ConfigureAwait(false))
                    {
                        File.Delete(partPath);
                        throw new InvalidDataException("更新包的大小或 SHA-256 校验失败。");
                    }
                }
                return PromotePart(partPath, finalPath, package.Size, progress, cancellationToken);
            }
            catch (Exception error) when (IsSourceError(error) && error is not InsufficientDiskSpaceException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                failures.Add($"{source.Name}：{DescribeSourceError(error)}");
            }
        }
        throw new IOException("所有更新包下载源均失败。" + string.Join(" ", failures));
    }

    public void Dispose() => _client.Dispose();

    private static IReadOnlyList<UpdateSource> GetSources(string officialUrl, bool preferDomesticMirror, string? mirrorPrefix)
    {
        var sources = new List<UpdateSource>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string custom = NormalizeMirrorPrefix(mirrorPrefix);
        if (custom.Length > 0)
            Add($"自定义镜像（{new Uri(custom).Host}）", custom);
        if (preferDomesticMirror)
        {
            foreach (string prefix in DomesticMirrorPrefixes)
                Add(new Uri(prefix).Host, prefix);
        }
        Add("GitHub 官方直连", "");
        return sources;

        void Add(string name, string prefix)
        {
            var url = new Uri(prefix + officialUrl, UriKind.Absolute);
            if (seen.Add(url.AbsoluteUri))
                sources.Add(new(name, url));
        }
    }

    private AppUpdateCheckResult Result(AppUpdateCheckStatus status, AppUpdateManifest? manifest, AppUpdatePackage? package,
        string? sourceName, string message) => new(status, _current.ToString(), manifest, package, sourceName, message);

    private AppUpdatePackage? SelectPackage(AppUpdateManifest manifest, out string kind)
    {
        if (manifest.PatchPackage is { } patch &&
            (string.IsNullOrEmpty(manifest.MinSupportedVersion) || _current.CompareTo(AppSemanticVersion.Parse(manifest.MinSupportedVersion)) >= 0))
        {
            kind = "patch";
            return patch;
        }
        kind = "full";
        return manifest.FullPackage;
    }

    private async Task<HttpResponseMessage> SendHttpsAsync(Uri url, long rangeStart, CancellationToken cancellationToken)
    {
        for (int redirects = 0; ; redirects++)
        {
            if (!AppUpdateManifest.TryGetHttpsUri(url.OriginalString, out _))
                throw new InvalidDataException("更新源必须为不含凭据的 HTTPS 地址。");
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (rangeStart > 0)
                request.Headers.Range = new RangeHeaderValue(rangeStart, null);
            HttpResponseMessage response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return response;

            using (response)
            {
                if (redirects >= MaxRedirects)
                    throw new InvalidDataException("更新源返回过多重定向。");
                if (response.Headers.Location is not { } location || location.OriginalString.Contains('\\') ||
                    !Uri.TryCreate(url, location, out var next) || !AppUpdateManifest.TryGetHttpsUri(next.OriginalString, out var safeNext))
                    throw new InvalidDataException("更新源重定向地址必须为不含凭据的 HTTPS 地址。");
                url = safeNext;
            }
        }
    }

    private static async Task<byte[]> ReadManifestAsync(HttpContent content, CancellationToken cancellationToken)
    {
        RequireIdentityEncoding(content);
        if (content.Headers.ContentLength > ManifestLimit)
            throw new InvalidDataException("更新清单超过 512 KiB 限制。");

        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var payload = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        while (true)
        {
            int count = (int)Math.Min(buffer.Length, ManifestLimit - payload.Length + 1);
            int read = await input.ReadAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return payload.ToArray();
            if (read > ManifestLimit - payload.Length)
                throw new InvalidDataException("更新清单超过 512 KiB 限制。");
            payload.Write(buffer, 0, read);
        }
    }

    private async Task TransferFromSourceAsync(UpdateSource source, DownloadPart part, long initialOffset, long size,
        IProgress<AppUpdateProgress>? progress, CancellationToken cancellationToken)
    {
        long offset = initialOffset;
        for (int segments = 0; segments < MaxRangesPerSource; segments++)
        {
            CheckDiskSpace(part.Path, size - PartialLength(part.Path));
            string stage = $"正在从 {source.Name} 下载更新…";
            progress?.Report(new(stage, offset, size));
            using var response = await WithIdleTimeoutAsync(token => new ValueTask<HttpResponseMessage>(SendHttpsAsync(source.Url, offset, token)),
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && offset > 0)
            {
                // Preserve the existing partial until a replacement full response is accepted.
                offset = 0;
                continue;
            }
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
                throw new InvalidDataException($"HTTP {(int)response.StatusCode}。");

            RequireIdentityEncoding(response.Content);
            long end = GetResponseEnd(response, offset, size);
            if (response.StatusCode == HttpStatusCode.OK)
                offset = 0;
            await WriteSegmentAsync(response.Content, part, offset, end, size, stage, progress, cancellationToken).ConfigureAwait(false);
            if (end == size)
                return;
            offset = end;
        }
        throw new InvalidDataException("更新源将更新包拆分成过多的分片。");
    }

    private static long GetResponseEnd(HttpResponseMessage response, long offset, long size)
    {
        long? contentLength = response.Content.Headers.ContentLength;
        var range = response.Content.Headers.ContentRange;
        if (response.StatusCode == HttpStatusCode.OK)
        {
            if (range is not null || contentLength is long length && length != size)
                throw new InvalidDataException("响应的完整更新包长度与清单不一致。");
            return size;
        }
        if (offset <= 0 || range is not { From: long start, To: long end, Length: long total } ||
            !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || start != offset || end < start || end >= size ||
            total != size || contentLength is long declaredLength && declaredLength != end - start + 1)
            throw new InvalidDataException("响应的 Content-Range 与更新包续传范围不一致。");
        return end + 1;
    }

    private async Task WriteSegmentAsync(HttpContent content, DownloadPart part, long offset, long end, long size, string stage,
        IProgress<AppUpdateProgress>? progress, CancellationToken cancellationToken)
    {
        await using var input = await WithIdleTimeoutAsync(token => new ValueTask<Stream>(content.ReadAsStreamAsync(token)), cancellationToken)
            .ConfigureAwait(false);
        AgentPaths.Output(part.Path, directory: false);
        if (offset == 0 && File.Exists(part.Path))
        {
            File.Delete(part.Path);
            CheckDiskSpace(part.Path, size);
        }
        else if (offset > 0 && !part.Owned)
        {
            CheckDiskSpace(part.Path, offset);
            await CopyPartialAsync(part, offset, cancellationToken).ConfigureAwait(false);
            CheckDiskSpace(part.Path, size - offset);
        }

        await using var output = new FileStream(part.Path, offset == 0 ? FileMode.CreateNew : FileMode.Open, FileAccess.Write,
            FileShare.None, TransferBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        part.Owned = true;
        if (output.Length != offset)
            throw new IOException("更新包的暂存文件在续传期间发生变化。");
        output.Position = offset;
        long position = offset;
        byte[] buffer = new byte[TransferBufferSize];
        var sinceReport = Stopwatch.StartNew();
        while (true)
        {
            int wanted = end - position >= buffer.Length ? buffer.Length : (int)(end - position) + 1;
            int read = await WithIdleTimeoutAsync(token => input.ReadAsync(buffer.AsMemory(0, wanted), token), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            if (read > end - position)
            {
                output.SetLength(offset);
                throw new InvalidDataException("下载响应超过已声明的字节范围。");
            }
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            position += read;
            if (sinceReport.ElapsedMilliseconds >= 150)
            {
                progress?.Report(new(stage, position, size));
                sinceReport.Restart();
            }
        }
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        if (position != end)
            throw new IOException($"更新源在 {position}/{end} 字节处提前断开。");
        progress?.Report(new(stage, position, size));
    }

    private static async Task CopyPartialAsync(DownloadPart part, long offset, CancellationToken cancellationToken)
    {
        // Copy a prefix left by a prior invocation before opening it for write. Replacing its
        // directory entry leaves any other hard link to the old file intact.
        AgentPaths.Output(part.CopyPath, directory: false);
        bool ownsCopy = false;
        try
        {
            await using (var source = new FileStream(part.Path, FileMode.Open, FileAccess.Read, FileShare.Read, TransferBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (source.Length != offset)
                    throw new IOException("更新包的暂存文件在续传期间发生变化。");
                await using var copy = new FileStream(part.CopyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    TransferBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                ownsCopy = true;
                await source.CopyToAsync(copy, TransferBufferSize, cancellationToken).ConfigureAwait(false);
                if (copy.Length != offset)
                    throw new IOException("更新包的暂存文件在复制期间发生变化。");
                await copy.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            AgentPaths.Output(part.CopyPath, directory: false);
            AgentPaths.Output(part.Path, directory: false);
            File.Move(part.CopyPath, part.Path, overwrite: true);
            ownsCopy = false;
            part.Owned = true;
        }
        finally
        {
            if (ownsCopy)
                File.Delete(AgentPaths.Output(part.CopyPath, directory: false));
        }
    }

    private static void RequireIdentityEncoding(HttpContent content)
    {
        if (content.Headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("更新源返回了不支持的内容编码。");
    }

    private async ValueTask<T> WithIdleTimeoutAsync<T>(Func<CancellationToken, ValueTask<T>> operation, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_stallTimeout);
        return await operation(timeout.Token).ConfigureAwait(false);
    }

    private void CheckDiskSpace(string path, long remainingBytes)
    {
        if (_readAvailableFreeSpace(path) is long available && available < (decimal)remainingBytes + DiskReserve)
            throw new InsufficientDiskSpaceException("更新暂存目录的磁盘空间不足，下载需要预留 64 MiB。");
    }

    private static long? ReadAvailableFreeSpace(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(path)!).AvailableFreeSpace; }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static long PartialLength(string partPath)
    {
        AgentPaths.Output(partPath, directory: false);
        return File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
    }

    private static async Task<bool> VerifyFileAsync(string path, AppUpdatePackage package, CancellationToken cancellationToken)
    {
        AgentPaths.Output(path, directory: false);
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, TransferBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return file.Length == package.Size && CryptographicOperations.FixedTimeEquals(
            await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false), Convert.FromHexString(package.Sha256));
    }

    private static string PromotePart(string partPath, string finalPath, long size, IProgress<AppUpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AgentPaths.Output(partPath, directory: false);
        AgentPaths.Output(finalPath, directory: false);
        File.Move(partPath, finalPath);
        progress?.Report(new("更新包下载完成并已校验。", size, size));
        return finalPath;
    }

    private static bool IsSourceError(Exception error) =>
        error is HttpRequestException or IOException or InvalidDataException or OperationCanceledException;

    private static string DescribeSourceError(Exception error) => error switch
    {
        OperationCanceledException => "请求超时。",
        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}。",
        HttpRequestException => "HTTPS 请求失败。",
        _ => error.Message,
    };

    private static string ReadAssemblyVersion()
    {
        Assembly assembly = typeof(AppUpdateService).Assembly;
        string? informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (informational is not null)
        {
            string candidate = informational.Split('+', 2)[0];
            if (AppSemanticVersion.TryParse(candidate, out _))
                return candidate;
        }
        Version? version = assembly.GetName().Version;
        return version is null ? "0.0.0" : string.Create(CultureInfo.InvariantCulture, $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}");
    }

    private sealed record UpdateSource(string Name, Uri Url);
    private sealed class DownloadPart(string path)
    {
        public string Path { get; } = path;
        public string CopyPath { get; } = path + ".rebuild";
        public bool Owned { get; set; }
    }
    private sealed class InsufficientDiskSpaceException(string message) : IOException(message);
}
