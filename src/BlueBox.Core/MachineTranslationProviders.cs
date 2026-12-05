using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BlueBox.Core;

internal static class MachineTranslationHttp
{
    internal static Uri ValidateHttpUri(string baseUrl, string defaultPath = "")
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw new ArgumentException("请输入 HTTP 或 HTTPS 的翻译接口地址，地址中不能包含账户信息、查询参数或片段。",
                nameof(baseUrl));
        }

        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.Length == 0 && defaultPath.Length > 0) path = defaultPath;
        return new UriBuilder(uri) { Path = path }.Uri;
    }

    internal static string ValidateCredential(string value, string missingMessage, string invalidMessage, string paramName)
    {
        string trimmed = (value ?? "").Trim();
        if (trimmed.Length == 0) throw new TranslationProviderException(missingMessage);
        if (trimmed.Any(ch => ch is < '!' or > '~')) throw new ArgumentException(invalidMessage, paramName);
        return trimmed;
    }

    internal static HttpClient CreateClient(HttpMessageHandler? handler) =>
        new(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

    internal static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}

public sealed class DeepLTranslator : ITextTranslator
{
    private readonly TranslationSettings _settings;
    private readonly HttpClient _client;
    private readonly Uri _translateUri;
    private readonly Uri _usageUri;
    private readonly AuthenticationHeaderValue _authorization;
    internal Func<TimeSpan, CancellationToken, Task>? RequestDelayAsync { get; init; }

    public DeepLTranslator(TranslationSettings settings, string apiKey, HttpMessageHandler? handler = null)
    {
        _settings = settings;
        var baseUri = NormalizeBaseUri(settings.BaseUrl).AbsoluteUri.TrimEnd('/');
        _translateUri = new(baseUri + "/translate");
        _usageUri = new(baseUri + "/usage");
        string key = MachineTranslationHttp.ValidateCredential(apiKey,
            "请在翻译设置中填写 DeepL Auth Key。", "DeepL Auth Key 含有不支持的字符。", nameof(apiKey));
        _authorization = new("DeepL-Auth-Key", key);
        _client = MachineTranslationHttp.CreateClient(handler);
    }

    public static Uri NormalizeBaseUri(string baseUrl)
    {
        var uri = MachineTranslationHttp.ValidateHttpUri(baseUrl, "/v2");
        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/translate", StringComparison.OrdinalIgnoreCase)) path = path[..^"/translate".Length];
        else if (path.EndsWith("/usage", StringComparison.OrdinalIgnoreCase)) path = path[..^"/usage".Length];
        if (path.Length == 0) path = "/v2";
        return new UriBuilder(uri) { Path = path }.Uri;
    }

    public async Task<string> TranslateAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.Original))
            throw new TranslationProviderException("当前条目没有可翻译的原文。");

        var glossary = request.Glossary ?? _settings.GlobalGlossary;
        var protectedText = _settings.GlossaryPlaceholderProtection
            ? GlossaryPlaceholderProtector.Protect(request.Original, glossary, xmlMode: true)
            : new GlossaryPlaceholderProtector.ProtectedText(request.Original, [], false, "");

        string targetLang = MapTargetLanguage(_settings.TargetLanguage);
        object payload = protectedText.HasReplacements
            ? new
            {
                text = new[] { protectedText.MaskedText },
                target_lang = targetLang,
                tag_handling = "xml",
                ignore_tags = new[] { "x" }
            }
            : new
            {
                text = new[] { request.Original },
                target_lang = targetLang
            };

        string raw = await SendAsync(HttpMethod.Post, _translateUri, () => JsonContent.Create(payload), ReadTranslationAsync, cancellationToken)
            .ConfigureAwait(false);
        string restored = protectedText.Restore(raw).Trim();
        if (restored.Length == 0) throw new TranslationProviderException("DeepL 未返回可用的译文。");
        onDelta?.Invoke(restored);
        return restored;
    }

    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public async Task TestConnectionAsync(CancellationToken cancellationToken)
    {
        await SendAsync(HttpMethod.Get, _usageUri, null, ReadUsageAsync, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _client.Dispose();

    private async Task<T> SendAsync<T>(HttpMethod method, Uri uri, Func<HttpContent>? createContent,
        Func<HttpResponseMessage, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {
        using var timeout = new TranslationHttpRetry(_settings.TimeoutSeconds, cancellationToken, delayAsync: RequestDelayAsync);
        var token = timeout.Token;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                using var req = new HttpRequestMessage(method, uri);
                req.Headers.Authorization = _authorization;
                req.Headers.Accept.Add(new("application/json"));
                req.Content = createContent?.Invoke();
                using var response = await timeout.SendAttemptAsync(_client, req, attempt).ConfigureAwait(false);
                if (response == null) continue;
                if (!response.IsSuccessStatusCode) throw MapStatusError(response.StatusCode);
                return await read(response, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TranslationProviderException("DeepL 请求超时。");
        }
        catch (OperationCanceledException)
        {
            throw new TranslationProviderException("DeepL 请求已中断。");
        }
        catch (HttpRequestException)
        {
            throw new TranslationProviderException("无法连接 DeepL 接口，请检查网络和接口地址。");
        }
        catch (IOException)
        {
            throw new TranslationProviderException("读取 DeepL 响应时连接中断。");
        }
        catch (JsonException)
        {
            throw new TranslationProviderException("DeepL 返回了无法识别的响应。");
        }
    }

    private static async Task<string> ReadTranslationAsync(HttpResponseMessage response, CancellationToken token)
    {
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("translations", out var translations) ||
            translations.ValueKind != JsonValueKind.Array)
            throw new TranslationProviderException("DeepL 返回了无法识别的响应。");

        foreach (var item in translations.EnumerateArray())
        {
            string? text = MachineTranslationHttp.ReadString(item, "text");
            if (text != null) return text;
        }
        throw new TranslationProviderException("DeepL 未返回可用的译文。");
    }

    private static async Task<bool> ReadUsageAsync(HttpResponseMessage response, CancellationToken token)
    {
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
        if (json.RootElement.ValueKind != JsonValueKind.Object ||
            !json.RootElement.TryGetProperty("character_count", out _))
            throw new TranslationProviderException("DeepL 返回了无法识别的配额响应。");
        return true;
    }

    private static string MapTargetLanguage(string language) => language switch
    {
        "zh-Hant" => "ZH-HANT",
        "en" => "EN-US",
        "ja" => "JA",
        _ => "ZH-HANS",
    };

    private static TranslationProviderException MapStatusError(HttpStatusCode status) => (int)status switch
    {
        401 or 403 => new($"DeepL 返回 HTTP {(int)status}，请检查 Auth Key 与接口（Free / Pro）是否匹配。"),
        404 => new("DeepL 返回 HTTP 404，请检查接口地址。"),
        429 => new("DeepL 返回 HTTP 429，请求过于频繁，请稍后重试。"),
        456 => new("DeepL 返回 HTTP 456，当前账号字符配额已用尽。"),
        _ => new($"DeepL 接口返回 HTTP {(int)status}。"),
    };
}

public sealed class BaiduTranslator : ITextTranslator
{
    private readonly TranslationSettings _settings;
    private readonly HttpClient _client;
    private readonly Uri _endpointUri;
    private readonly string _appId;
    private readonly string _secretKey;
    private readonly Func<string> _saltProvider;

    public BaiduTranslator(TranslationSettings settings, string secretKey, HttpMessageHandler? handler = null, Func<string>? saltProvider = null)
    {
        _settings = settings;
        _endpointUri = NormalizeBaseUri(settings.BaseUrl);
        _appId = MachineTranslationHttp.ValidateCredential(settings.AppId,
            "请在翻译设置中填写百度翻译 AppID。", "百度翻译 AppID 含有不支持的字符。", nameof(settings));
        _secretKey = MachineTranslationHttp.ValidateCredential(secretKey,
            "请在翻译设置中填写百度翻译密钥 (Secret Key)。", "百度翻译密钥含有不支持的字符。", nameof(secretKey));
        _client = MachineTranslationHttp.CreateClient(handler);
        _saltProvider = saltProvider ?? (() => RandomNumberGenerator.GetInt32(100000, 999999999).ToString(CultureInfo.InvariantCulture));
    }

    public static Uri NormalizeBaseUri(string baseUrl) =>
        MachineTranslationHttp.ValidateHttpUri(baseUrl, "/api/trans/vip/translate");

    public async Task<string> TranslateAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.Original))
            throw new TranslationProviderException("当前条目没有可翻译的原文。");

        var glossary = request.Glossary ?? _settings.GlobalGlossary;
        var protectedText = _settings.GlossaryPlaceholderProtection
            ? GlossaryPlaceholderProtector.Protect(request.Original, glossary, xmlMode: false)
            : new GlossaryPlaceholderProtector.ProtectedText(request.Original, [], false, "");

        string raw = await SendTranslateAsync(protectedText.MaskedText, MapTargetLanguage(_settings.TargetLanguage), cancellationToken)
            .ConfigureAwait(false);
        string restored = protectedText.Restore(raw).Trim();
        if (restored.Length == 0) throw new TranslationProviderException("百度翻译未返回可用的译文。");
        onDelta?.Invoke(restored);
        return restored;
    }

    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public async Task TestConnectionAsync(CancellationToken cancellationToken)
    {
        await SendTranslateAsync("Hello", MapTargetLanguage(_settings.TargetLanguage), cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _client.Dispose();

    internal static string ComputeSign(string appId, string query, string salt, string secretKey)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(appId + query + salt + secretKey);
        return Convert.ToHexStringLower(MD5.HashData(bytes));
    }

    private async Task<string> SendTranslateAsync(string query, string targetLang, CancellationToken cancellationToken)
    {
        using var timeout = new TranslationHttpRetry(_settings.TimeoutSeconds, cancellationToken);
        var token = timeout.Token;

        try
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                string salt = _saltProvider();
                string sign = ComputeSign(_appId, query, salt, _secretKey);
                TimeSpan retryDelay;
                using (var req = new HttpRequestMessage(HttpMethod.Post, _endpointUri))
                {
                    req.Headers.Accept.Add(new("application/json"));
                    req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                    {
                        ["q"] = query,
                        ["from"] = "auto",
                        ["to"] = targetLang,
                        ["appid"] = _appId,
                        ["salt"] = salt,
                        ["sign"] = sign,
                    });
                    using var response = await timeout.SendAttemptAsync(_client, req, attempt).ConfigureAwait(false);
                    if (response == null) continue;
                    if (!response.IsSuccessStatusCode)
                        throw new TranslationProviderException($"百度翻译接口返回 HTTP {(int)response.StatusCode}。");

                    using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
                    if (json.RootElement.ValueKind != JsonValueKind.Object)
                        throw new TranslationProviderException("百度翻译返回了无法识别的响应。");

                    string? errorCode = ReadErrorCode(json.RootElement);
                    if (!string.IsNullOrEmpty(errorCode) && errorCode != "52000")
                    {
                        if (errorCode == "54003" && TranslationHttpRetry.CanRetry(attempt))
                            retryDelay = TimeSpan.FromMilliseconds(400 * (attempt + 1));
                        else
                            throw MapBaiduError(errorCode);
                    }
                    else
                    {
                        if (!json.RootElement.TryGetProperty("trans_result", out var results) ||
                            results.ValueKind != JsonValueKind.Array)
                            throw new TranslationProviderException("百度翻译返回了无法识别的响应。");

                        var lines = new List<string>();
                        foreach (var item in results.EnumerateArray())
                        {
                            string? dst = MachineTranslationHttp.ReadString(item, "dst");
                            if (dst != null) lines.Add(dst);
                        }
                        if (lines.Count == 0) throw new TranslationProviderException("百度翻译未返回可用的译文。");
                        return string.Join("\n", lines);
                    }
                }
                await timeout.WaitAsync(retryDelay).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TranslationProviderException("百度翻译请求超时。");
        }
        catch (OperationCanceledException)
        {
            throw new TranslationProviderException("百度翻译请求已中断。");
        }
        catch (HttpRequestException)
        {
            throw new TranslationProviderException("无法连接百度翻译接口，请检查网络和接口地址。");
        }
        catch (IOException)
        {
            throw new TranslationProviderException("读取百度翻译响应时连接中断。");
        }
        catch (JsonException)
        {
            throw new TranslationProviderException("百度翻译返回了无法识别的响应。");
        }
    }

    private static string? ReadErrorCode(JsonElement root)
    {
        if (!root.TryGetProperty("error_code", out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            _ => null
        };
    }

    private static string MapTargetLanguage(string language) => language switch
    {
        "zh-Hant" => "cht",
        "en" => "en",
        "ja" => "jp",
        _ => "zh",
    };

    private static TranslationProviderException MapBaiduError(string code) => code switch
    {
        "52003" or "54001" => new($"百度翻译鉴权失败（错误码 {code}），请检查 AppID 与密钥。"),
        "54003" => new("百度翻译请求频率受限（54003），请适当增大请求间隔后重试。"),
        "54004" => new("百度翻译账户余额不足（54004）。"),
        "54005" => new("百度翻译长文本请求过于频繁（54005），请稍后重试。"),
        "58000" => new("百度翻译客户端 IP 未在白名单内（58000）。"),
        _ => new($"百度翻译返回错误码 {code}。"),
    };
}

public sealed class TencentTranslator : ITextTranslator
{
    private const string ServiceName = "tmt";
    private const string ActionName = "TextTranslate";
    private const string ApiVersion = "2018-03-21";
    private readonly TranslationSettings _settings;
    private readonly HttpClient _client;
    private readonly Uri _endpointUri;
    private readonly string _secretId;
    private readonly string _secretKey;
    private readonly string _region;
    private readonly Func<DateTimeOffset> _clock;

    public TencentTranslator(TranslationSettings settings, string secretKey, HttpMessageHandler? handler = null, Func<DateTimeOffset>? clock = null)
    {
        _settings = settings;
        _endpointUri = NormalizeBaseUri(settings.BaseUrl);
        _secretId = MachineTranslationHttp.ValidateCredential(settings.AppId,
            "请在翻译设置中填写腾讯翻译 SecretId。", "腾讯翻译 SecretId 含有不支持的字符。", nameof(settings));
        _secretKey = MachineTranslationHttp.ValidateCredential(secretKey,
            "请在翻译设置中填写腾讯翻译 SecretKey。", "腾讯翻译 SecretKey 含有不支持的字符。", nameof(secretKey));
        _region = string.IsNullOrWhiteSpace(settings.Region) ? "ap-guangzhou" : settings.Region.Trim();
        if (_region.Any(ch => ch is < '!' or > '~'))
            throw new ArgumentException("腾讯翻译地域 Region 含有不支持的字符。", nameof(settings));
        _client = MachineTranslationHttp.CreateClient(handler);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public static Uri NormalizeBaseUri(string baseUrl) =>
        MachineTranslationHttp.ValidateHttpUri(baseUrl, "/");

    public async Task<string> TranslateAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.Original))
            throw new TranslationProviderException("当前条目没有可翻译的原文。");

        var glossary = request.Glossary ?? _settings.GlobalGlossary;
        var protectedText = _settings.GlossaryPlaceholderProtection
            ? GlossaryPlaceholderProtector.Protect(request.Original, glossary, xmlMode: false)
            : new GlossaryPlaceholderProtector.ProtectedText(request.Original, [], false, "");

        string raw = await SendTranslateAsync(protectedText.MaskedText, MapTargetLanguage(_settings.TargetLanguage), cancellationToken)
            .ConfigureAwait(false);
        string restored = protectedText.Restore(raw).Trim();
        if (restored.Length == 0) throw new TranslationProviderException("腾讯翻译未返回可用的译文。");
        onDelta?.Invoke(restored);
        return restored;
    }

    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public async Task TestConnectionAsync(CancellationToken cancellationToken)
    {
        await SendTranslateAsync("Hello", MapTargetLanguage(_settings.TargetLanguage), cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _client.Dispose();

    internal static string BuildTc3Authorization(Uri endpoint, string secretId, string secretKey, byte[] payloadUtf8, DateTimeOffset utcNow)
    {
        long timestamp = utcNow.ToUnixTimeSeconds();
        string date = utcNow.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string host = endpoint.IsDefaultPort ? endpoint.Host.ToLowerInvariant() : $"{endpoint.Host.ToLowerInvariant()}:{endpoint.Port}";
        string canonicalUri = string.IsNullOrEmpty(endpoint.AbsolutePath) ? "/" : endpoint.AbsolutePath;
        string hashedPayload = Convert.ToHexStringLower(SHA256.HashData(payloadUtf8));
        string canonicalHeaders = $"content-type:application/json; charset=utf-8\nhost:{host}\nx-tc-action:{ActionName.ToLowerInvariant()}\n";
        const string signedHeaders = "content-type;host;x-tc-action";
        string canonicalRequest = $"POST\n{canonicalUri}\n\n{canonicalHeaders}\n{signedHeaders}\n{hashedPayload}";
        string hashedCanonicalRequest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest)));
        string credentialScope = $"{date}/{ServiceName}/tc3_request";
        string stringToSign = $"TC3-HMAC-SHA256\n{timestamp}\n{credentialScope}\n{hashedCanonicalRequest}";

        byte[] secretDate = HmacSha256(Encoding.UTF8.GetBytes("TC3" + secretKey), date);
        byte[] secretService = HmacSha256(secretDate, ServiceName);
        byte[] secretSigning = HmacSha256(secretService, "tc3_request");
        string signature = Convert.ToHexStringLower(HmacSha256(secretSigning, stringToSign));

        return $"TC3-HMAC-SHA256 Credential={secretId}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";
    }

    private static byte[] HmacSha256(byte[] key, string data)
    {
        using var hmac = new HMACSHA256(key);
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
    }

    private async Task<string> SendTranslateAsync(string sourceText, string targetLang, CancellationToken cancellationToken)
    {
        using var timeout = new TranslationHttpRetry(_settings.TimeoutSeconds, cancellationToken);
        var token = timeout.Token;

        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            SourceText = sourceText,
            Source = "auto",
            Target = targetLang,
            ProjectId = 0
        });

        try
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                DateTimeOffset now = _clock().ToUniversalTime();
                string authorization = BuildTc3Authorization(_endpointUri, _secretId, _secretKey, payloadBytes, now);
                TimeSpan retryDelay;
                using (var req = new HttpRequestMessage(HttpMethod.Post, _endpointUri))
                {
                    req.Headers.TryAddWithoutValidation("Authorization", authorization);
                    req.Headers.TryAddWithoutValidation("X-TC-Action", ActionName);
                    req.Headers.TryAddWithoutValidation("X-TC-Version", ApiVersion);
                    req.Headers.TryAddWithoutValidation("X-TC-Timestamp", now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
                    req.Headers.TryAddWithoutValidation("X-TC-Region", _region);
                    req.Headers.Accept.Add(new("application/json"));
                    req.Content = new ByteArrayContent(payloadBytes);
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

                    using var response = await timeout.SendAttemptAsync(_client, req, attempt).ConfigureAwait(false);
                    if (response == null) continue;
                    if (!response.IsSuccessStatusCode)
                        throw new TranslationProviderException($"腾讯翻译接口返回 HTTP {(int)response.StatusCode}。");

                    using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                    using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
                    if (json.RootElement.ValueKind != JsonValueKind.Object ||
                        !json.RootElement.TryGetProperty("Response", out var resp) ||
                        resp.ValueKind != JsonValueKind.Object)
                        throw new TranslationProviderException("腾讯翻译返回了无法识别的响应。");

                    if (resp.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.Object)
                    {
                        string code = MachineTranslationHttp.ReadString(error, "Code") ?? "UnknownError";
                        if (code.Contains("RequestLimitExceeded", StringComparison.OrdinalIgnoreCase) && TranslationHttpRetry.CanRetry(attempt))
                            retryDelay = TimeSpan.FromMilliseconds(400 * (attempt + 1));
                        else
                            throw MapTencentError(code);
                    }
                    else
                    {
                        string? targetText = MachineTranslationHttp.ReadString(resp, "TargetText");
                        if (targetText == null) throw new TranslationProviderException("腾讯翻译未返回可用的译文。");
                        return targetText;
                    }
                }
                await timeout.WaitAsync(retryDelay).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TranslationProviderException("腾讯翻译请求超时。");
        }
        catch (OperationCanceledException)
        {
            throw new TranslationProviderException("腾讯翻译请求已中断。");
        }
        catch (HttpRequestException)
        {
            throw new TranslationProviderException("无法连接腾讯翻译接口，请检查网络和接口地址。");
        }
        catch (IOException)
        {
            throw new TranslationProviderException("读取腾讯翻译响应时连接中断。");
        }
        catch (JsonException)
        {
            throw new TranslationProviderException("腾讯翻译返回了无法识别的响应。");
        }
    }

    private static string MapTargetLanguage(string language) => language switch
    {
        "zh-Hant" => "zh-TW",
        "en" => "en",
        "ja" => "ja",
        _ => "zh",
    };

    private static TranslationProviderException MapTencentError(string code)
    {
        if (code.StartsWith("AuthFailure", StringComparison.OrdinalIgnoreCase))
            return new($"腾讯翻译鉴权失败（{code}），请检查 SecretId、SecretKey 与系统时间。");
        if (code.Contains("RequestLimitExceeded", StringComparison.OrdinalIgnoreCase))
            return new("腾讯翻译请求频率受限，请适当增大请求间隔后重试。");
        if (code.Contains("NoFreeAmount", StringComparison.OrdinalIgnoreCase) || code.Contains("ResourceInsufficient", StringComparison.OrdinalIgnoreCase))
            return new($"腾讯翻译配额不足（{code}）。");
        return new($"腾讯翻译返回错误（{code}）。");
    }
}

public sealed class MyMemoryTranslator : ITextTranslator
{
    private const int MaxChunkUtf8Bytes = 450;
    private readonly TranslationSettings _settings;
    private readonly HttpClient _client;
    private readonly Uri _endpointUri;
    private readonly string _email;
    internal Func<TimeSpan, CancellationToken, Task>? RequestDelayAsync { get; init; }

    public MyMemoryTranslator(TranslationSettings settings, HttpMessageHandler? handler = null)
    {
        _settings = settings;
        _endpointUri = NormalizeBaseUri(settings.BaseUrl);
        _email = (settings.AppId ?? "").Trim();
        if (_email.Length > 0 && (_email.Any(ch => ch is <= ' ' or > '~') || !_email.Contains('@', StringComparison.Ordinal)))
            throw new ArgumentException("MyMemory 可选联系邮箱格式无效，请留空或输入有效邮箱。", nameof(settings));
        _client = MachineTranslationHttp.CreateClient(handler);
    }

    public static Uri NormalizeBaseUri(string baseUrl) =>
        MachineTranslationHttp.ValidateHttpUri(baseUrl, "/get");

    public async Task<string> TranslateAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.Original))
            throw new TranslationProviderException("当前条目没有可翻译的原文。");

        var glossary = request.Glossary ?? _settings.GlobalGlossary;
        var protectedText = _settings.GlossaryPlaceholderProtection
            ? GlossaryPlaceholderProtector.Protect(request.Original, glossary, xmlMode: false)
            : new GlossaryPlaceholderProtector.ProtectedText(request.Original, [], false, "");

        string targetLang = MapTargetLanguage(_settings.TargetLanguage);
        string sourceLang = InferSourceLanguage(request.Original, _settings.TargetLanguage);
        if (string.Equals(sourceLang, targetLang, StringComparison.OrdinalIgnoreCase))
            sourceLang = "autodetect";

        var lines = protectedText.MaskedText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var translatedLines = new List<string>(lines.Length);
        var requestInterval = TimeSpan.FromMilliseconds(Math.Clamp(_settings.RequestIntervalMs, 0, 10000));
        var wait = RequestDelayAsync ?? Task.Delay;
        bool sentChunk = false;
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                translatedLines.Add(line);
                continue;
            }
            var parts = new List<string>();
            foreach (string chunk in SplitUtf8Chunks(line, MaxChunkUtf8Bytes))
            {
                if (sentChunk && requestInterval > TimeSpan.Zero)
                    await wait(requestInterval, cancellationToken).ConfigureAwait(false);
                parts.Add(await TranslateChunkAsync(chunk, sourceLang, targetLang, cancellationToken).ConfigureAwait(false));
                sentChunk = true;
            }
            translatedLines.Add(string.Concat(parts));
        }

        string raw = string.Join("\n", translatedLines);
        string restored = protectedText.Restore(raw).Trim();
        if (restored.Length == 0) throw new TranslationProviderException("MyMemory 未返回可用的译文。");
        onDelta?.Invoke(restored);
        return restored;
    }

    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public async Task TestConnectionAsync(CancellationToken cancellationToken)
    {
        string targetLang = MapTargetLanguage(_settings.TargetLanguage);
        bool targetIsEnglish = string.Equals(targetLang, "en", StringComparison.OrdinalIgnoreCase);
        string probe = targetIsEnglish ? "おはよう" : "Hello";
        string sourceLang = targetIsEnglish ? "ja" : "en";
        await TranslateChunkAsync(probe, sourceLang, targetLang, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _client.Dispose();

    internal static string InferSourceLanguage(string original, string targetLanguage)
    {
        bool hasKana = false;
        bool hasHan = false;
        bool hasLatin = false;
        foreach (char ch in original)
        {
            if (ch is (>= '\u3040' and <= '\u30FF') or (>= '\u31F0' and <= '\u31FF') or (>= '\uFF66' and <= '\uFF9F'))
                hasKana = true;
            else if (ch is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF'))
                hasHan = true;
            else if (ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
                hasLatin = true;
        }

        if (hasKana) return "ja";
        if (targetLanguage is "zh-Hans" or "zh-Hant")
        {
            if (hasHan) return "ja";
            if (hasLatin) return "en";
            return "autodetect";
        }
        if (targetLanguage == "en")
        {
            if (hasHan) return "zh-CN";
            return "autodetect";
        }
        if (targetLanguage == "ja")
        {
            if (hasHan) return "zh-CN";
            if (hasLatin) return "en";
            return "autodetect";
        }
        return "autodetect";
    }

    internal static IReadOnlyList<string> SplitUtf8Chunks(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return [text];
        var chunks = new List<string>();
        int start = 0;
        while (start < text.Length)
        {
            int end = start;
            int bytes = 0;
            int lastBreak = -1;
            while (end < text.Length)
            {
                int charLen = char.IsHighSurrogate(text[end]) && end + 1 < text.Length && char.IsLowSurrogate(text[end + 1]) ? 2 : 1;
                int charBytes = Encoding.UTF8.GetByteCount(text.AsSpan(end, charLen));
                if (bytes + charBytes > maxBytes && end > start) break;
                bytes += charBytes;
                end += charLen;
                char prev = text[end - 1];
                if (prev is '。' or '！' or '？' or '!' or '?' or '，' or ',' or '、' or ' ' or '\t')
                    lastBreak = end;
            }

            if (end < text.Length)
            {
                if (lastBreak > start)
                {
                    end = lastBreak;
                }
                else
                {
                    // Avoid splitting an ASCII placeholder token (e.g. BBTRM0X) mid-token.
                    int safe = end;
                    while (safe > start && char.IsAsciiLetterOrDigit(text[safe]) && char.IsAsciiLetterOrDigit(text[safe - 1]))
                        safe--;
                    if (safe > start) end = safe;
                }
            }

            chunks.Add(text[start..end]);
            start = end;
        }
        return chunks;
    }

    private async Task<string> TranslateChunkAsync(string text, string sourceLang, string targetLang, CancellationToken cancellationToken)
    {
        using var timeout = new TranslationHttpRetry(_settings.TimeoutSeconds, cancellationToken, delayAsync: RequestDelayAsync);
        var token = timeout.Token;

        var query = new StringBuilder(_endpointUri.AbsoluteUri);
        query.Append("?q=").Append(Uri.EscapeDataString(text));
        query.Append("&langpair=").Append(Uri.EscapeDataString(sourceLang + "|" + targetLang));
        if (_email.Length > 0) query.Append("&de=").Append(Uri.EscapeDataString(_email));
        var requestUri = new Uri(query.ToString());

        try
        {
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                using var req = new HttpRequestMessage(HttpMethod.Get, requestUri);
                req.Headers.Accept.Add(new("application/json"));
                // A bare 429 normally means the daily character quota has been exhausted.
                using var response = await timeout.SendAttemptAsync(_client, req, attempt, retryRateLimitWithoutHeader: false)
                    .ConfigureAwait(false);
                if (response == null) continue;
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    throw QuotaError();
                if (response.StatusCode == HttpStatusCode.Forbidden)
                    throw new TranslationProviderException("MyMemory 拒绝请求（HTTP 403），请检查可选联系邮箱或稍后重试。");
                if (!response.IsSuccessStatusCode)
                    throw new TranslationProviderException($"MyMemory 接口返回 HTTP {(int)response.StatusCode}。");

                using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new TranslationProviderException("MyMemory 返回了无法识别的响应。");

                if (root.TryGetProperty("quotaFinished", out var quota) && quota.ValueKind == JsonValueKind.True)
                    throw QuotaError();

                int status = ReadStatusCode(root);
                if (status == 429) throw QuotaError();
                if (status == 403)
                    throw new TranslationProviderException("MyMemory 拒绝请求（403），请检查可选联系邮箱或稍后重试。");
                if (status != 0 && status != 200)
                    throw new TranslationProviderException($"MyMemory 返回状态码 {status}，请检查语言设置或稍后重试。");

                if (!root.TryGetProperty("responseData", out var data) || data.ValueKind != JsonValueKind.Object)
                    throw new TranslationProviderException("MyMemory 返回了无法识别的响应。");
                string? translated = MachineTranslationHttp.ReadString(data, "translatedText");
                if (string.IsNullOrWhiteSpace(translated))
                    throw new TranslationProviderException("MyMemory 未返回可用的译文。");
                return WebUtility.HtmlDecode(translated);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TranslationProviderException("MyMemory 请求超时。");
        }
        catch (OperationCanceledException)
        {
            throw new TranslationProviderException("MyMemory 请求已中断。");
        }
        catch (HttpRequestException)
        {
            throw new TranslationProviderException("无法连接 MyMemory 接口，请检查网络连接和接口地址。");
        }
        catch (IOException)
        {
            throw new TranslationProviderException("读取 MyMemory 响应时连接中断。");
        }
        catch (JsonException)
        {
            throw new TranslationProviderException("MyMemory 返回了无法识别的响应。");
        }
    }

    private static int ReadStatusCode(JsonElement root)
    {
        if (!root.TryGetProperty("responseStatus", out var prop)) return 200;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int num)) return num;
        if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), CultureInfo.InvariantCulture, out int parsed)) return parsed;
        return 0;
    }

    private static string MapTargetLanguage(string language) => language switch
    {
        "zh-Hant" => "zh-TW",
        "en" => "en",
        "ja" => "ja",
        _ => "zh-CN",
    };

    private static TranslationProviderException QuotaError() =>
        new("MyMemory 今日免费额度已用完。可在翻译设置填写可选联系邮箱提升至每日 50,000 字符，或次日再试。");
}

public sealed class LibreTranslateTranslator : ITextTranslator
{
    private readonly TranslationSettings _settings;
    private readonly HttpClient _client;
    private readonly Uri _translateUri;
    private readonly Uri _languagesUri;
    private readonly string _apiKey;

    public LibreTranslateTranslator(TranslationSettings settings, string apiKey = "", HttpMessageHandler? handler = null)
    {
        _settings = settings;
        string baseUri = NormalizeBaseUri(settings.BaseUrl).AbsoluteUri.TrimEnd('/');
        _translateUri = new(baseUri + "/translate");
        _languagesUri = new(baseUri + "/languages");
        _apiKey = (apiKey ?? "").Trim();
        if (_apiKey.Any(ch => ch is < '!' or > '~'))
            throw new ArgumentException("LibreTranslate API Key 含有不支持的字符。", nameof(apiKey));
        _client = MachineTranslationHttp.CreateClient(handler);
    }

    public static Uri NormalizeBaseUri(string baseUrl)
    {
        var uri = MachineTranslationHttp.ValidateHttpUri(baseUrl, "");
        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/translate", StringComparison.OrdinalIgnoreCase)) path = path[..^"/translate".Length];
        else if (path.EndsWith("/languages", StringComparison.OrdinalIgnoreCase)) path = path[..^"/languages".Length];
        return new UriBuilder(uri) { Path = path }.Uri;
    }

    public async Task<string> TranslateAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.Original))
            throw new TranslationProviderException("当前条目没有可翻译的原文。");

        var glossary = request.Glossary ?? _settings.GlobalGlossary;
        var protectedText = _settings.GlossaryPlaceholderProtection
            ? GlossaryPlaceholderProtector.Protect(request.Original, glossary, xmlMode: false)
            : new GlossaryPlaceholderProtector.ProtectedText(request.Original, [], false, "");

        string targetLang = MapTargetLanguage(_settings.TargetLanguage);
        string raw = await SendTranslateAsync(protectedText.MaskedText, targetLang, cancellationToken)
            .ConfigureAwait(false);
        string restored = protectedText.Restore(raw).Trim();
        if (restored.Length == 0) throw new TranslationProviderException("LibreTranslate 未返回可用的译文。");
        onDelta?.Invoke(restored);
        return restored;
    }

    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public async Task TestConnectionAsync(CancellationToken cancellationToken)
    {
        using var timeout = new TranslationHttpRetry(_settings.TimeoutSeconds, cancellationToken);
        var token = timeout.Token;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, _languagesUri);
                req.Headers.Accept.Add(new("application/json"));
                using var response = await timeout.SendAttemptAsync(_client, req, attempt).ConfigureAwait(false);
                if (response == null) continue;
                if (!response.IsSuccessStatusCode)
                    throw MapStatusError(response.StatusCode);
                using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
                if (json.RootElement.ValueKind != JsonValueKind.Array)
                    throw new TranslationProviderException("LibreTranslate 返回了无法识别的语言列表响应。");
                return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TranslationProviderException("LibreTranslate 连接超时。");
        }
        catch (OperationCanceledException)
        {
            throw new TranslationProviderException("LibreTranslate 请求已中断。");
        }
        catch (HttpRequestException)
        {
            throw new TranslationProviderException("无法连接 LibreTranslate 接口，请检查节点地址和服务状态。");
        }
        catch (IOException)
        {
            throw new TranslationProviderException("读取 LibreTranslate 响应时连接中断。");
        }
        catch (JsonException)
        {
            throw new TranslationProviderException("LibreTranslate 返回了无法识别的响应。");
        }
    }

    public void Dispose() => _client.Dispose();

    private async Task<string> SendTranslateAsync(string text, string targetLang, CancellationToken cancellationToken)
    {
        using var timeout = new TranslationHttpRetry(_settings.TimeoutSeconds, cancellationToken);
        var token = timeout.Token;

        try
        {
            string activeTarget = targetLang;
            int attempt = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var payload = new Dictionary<string, object>
                {
                    ["q"] = text,
                    ["source"] = "auto",
                    ["target"] = activeTarget,
                    ["format"] = "text",
                };
                if (_apiKey.Length > 0) payload["api_key"] = _apiKey;

                using var req = new HttpRequestMessage(HttpMethod.Post, _translateUri);
                req.Headers.Accept.Add(new("application/json"));
                req.Content = JsonContent.Create(payload);
                using var response = await timeout.SendAttemptAsync(_client, req, attempt).ConfigureAwait(false);
                if (response == null)
                {
                    attempt++;
                    continue;
                }
                if (response.StatusCode == HttpStatusCode.BadRequest && activeTarget == "zt")
                {
                    activeTarget = "zh";
                    continue;
                }
                if (!response.IsSuccessStatusCode) throw MapStatusError(response.StatusCode);
                using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
                string? translated = MachineTranslationHttp.ReadString(json.RootElement, "translatedText");
                if (string.IsNullOrWhiteSpace(translated))
                    throw new TranslationProviderException("LibreTranslate 未返回可用的译文。");
                return translated;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TranslationProviderException("LibreTranslate 请求超时。");
        }
        catch (OperationCanceledException)
        {
            throw new TranslationProviderException("LibreTranslate 请求已中断。");
        }
        catch (HttpRequestException)
        {
            throw new TranslationProviderException("无法连接 LibreTranslate 接口，请检查节点地址和服务状态。");
        }
        catch (IOException)
        {
            throw new TranslationProviderException("读取 LibreTranslate 响应时连接中断。");
        }
        catch (JsonException)
        {
            throw new TranslationProviderException("LibreTranslate 返回了无法识别的响应。");
        }
    }

    private static string MapTargetLanguage(string language) => language switch
    {
        "zh-Hant" => "zt",
        "en" => "en",
        "ja" => "ja",
        _ => "zh",
    };

    private static TranslationProviderException MapStatusError(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            new($"LibreTranslate 返回 HTTP {(int)status}，该节点可能需要填写 API Key 或更换免密节点。"),
        HttpStatusCode.TooManyRequests => new("LibreTranslate 返回 HTTP 429，请求过于频繁，请适当增大请求间隔。"),
        _ => new($"LibreTranslate 接口返回 HTTP {(int)status}。"),
    };
}
