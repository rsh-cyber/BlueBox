using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;

namespace BlueBox.Core;

public sealed class OpenAiCompatibleTranslator : ITextTranslator
{
    private const string ChatPath = "/chat/completions";
    private const string EventStreamType = "text/event-stream";
    private readonly TranslationSettings settings;
    private readonly HttpClient client;
    private readonly Uri completionUri;
    private readonly Uri modelsUri;
    private readonly AuthenticationHeaderValue? authorization;
    internal Func<TimeSpan, CancellationToken, Task>? RequestDelayAsync { get; init; }

    public OpenAiCompatibleTranslator(TranslationSettings settings, string apiKey = "", HttpMessageHandler? handler = null)
    {
        this.settings = settings;
        var baseUri = NormalizeBaseUri(settings.BaseUrl).AbsoluteUri.TrimEnd('/');
        completionUri = new(baseUri + ChatPath);
        modelsUri = new(baseUri + "/models");
        var key = apiKey.Trim();
        if (key.Any(character => character is < '!' or > '~'))
            throw new ArgumentException("API Key 含有不支持的字符。", nameof(apiKey));
        if (key.Length > 0)
            authorization = new("Bearer", key);
        client = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    public static Uri NormalizeBaseUri(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw new ArgumentException("请输入 HTTP 或 HTTPS 的翻译接口地址，地址中不能包含账户信息、查询参数或片段。",
                nameof(baseUrl));
        }
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(ChatPath, StringComparison.OrdinalIgnoreCase))
            path = path[..^ChatPath.Length];
        else if (path.Length == 0)
            path = "/v1";
        return new UriBuilder(uri) { Path = path }.Uri;
    }

    public Task<string> TranslateAsync(TranslationRequest request, Action<string>? onDelta, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(settings.Model))
            throw new TranslationProviderException("请在翻译设置中填写模型名称。");
        if (string.IsNullOrWhiteSpace(request.Original))
            throw new TranslationProviderException("当前条目没有可翻译的原文。");
        var payload = new
        {
            model = settings.Model.Trim(),
            messages = TextTranslationEngine.CreatePrompt(settings, request),
            stream = settings.Stream,
            temperature = double.IsFinite(settings.Temperature) ? Math.Clamp(settings.Temperature, 0, 1.5) : 0.2,
        };
        return SendAsync(HttpMethod.Post, completionUri, () => JsonContent.Create(payload),
            (response, token) => ReadTranslationAsync(response, onDelta, token), cancellationToken);
    }

    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, modelsUri, null, ReadModelsAsync, cancellationToken);

    public async Task TestConnectionAsync(CancellationToken cancellationToken)
    {
        await ListModelsAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => client.Dispose();

    private async Task<TResult> SendAsync<TResult>(HttpMethod method, Uri uri, Func<HttpContent>? createContent,
        Func<HttpResponseMessage, CancellationToken, Task<TResult>> read, CancellationToken cancellationToken)
    {
        using var timeout = new TranslationHttpRetry(settings.TimeoutSeconds, cancellationToken, 250, RequestDelayAsync);
        var token = timeout.Token;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                using var request = new HttpRequestMessage(method, uri);
                request.Headers.Authorization = authorization;
                request.Headers.Accept.Add(new("application/json"));
                if (method == HttpMethod.Post && settings.Stream)
                    request.Headers.Accept.Add(new(EventStreamType));
                request.Content = createContent?.Invoke();
                using var response = await timeout.SendAttemptAsync(client, request, attempt).ConfigureAwait(false);
                if (response == null) continue;
                if (!response.IsSuccessStatusCode) throw StatusError(response.StatusCode);
                return await read(response, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TranslationProviderException("翻译接口请求超时。");
        }
        catch (OperationCanceledException)
        {
            throw new TranslationProviderException("翻译接口请求已中断。");
        }
        catch (HttpRequestException)
        {
            throw new TranslationProviderException("无法与翻译接口通信，请检查接口地址和服务状态。");
        }
        catch (IOException)
        {
            throw new TranslationProviderException("读取翻译接口响应时连接中断。");
        }
        catch (JsonException)
        {
            throw InvalidResponse();
        }
    }

    private async Task<string> ReadTranslationAsync(HttpResponseMessage response, Action<string>? onDelta, CancellationToken token)
    {
        using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var isJson = string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            mediaType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true;
        if (string.Equals(mediaType, EventStreamType, StringComparison.OrdinalIgnoreCase) || (settings.Stream && !isJson))
            return await ReadEventStreamAsync(body, onDelta, token).ConfigureAwait(false);

        using var json = await JsonDocument.ParseAsync(body, cancellationToken: token).ConfigureAwait(false);
        var choice = FirstChoice(json.RootElement);
        if (choice.ValueKind == JsonValueKind.Undefined || !choice.TryGetProperty("message", out var message) ||
            message.ValueKind != JsonValueKind.Object)
        {
            throw InvalidResponse();
        }
        HasFinished(choice);
        var filter = new TranslationReasoningFilter();
        filter.Append(ReadString(message, "content"));
        return Complete(filter, token);
    }

    private static async Task<string> ReadEventStreamAsync(Stream body, Action<string>? onDelta, CancellationToken token)
    {
        var filter = new TranslationReasoningFilter(onDelta);
        await foreach (var item in SseParser.Create(body).EnumerateAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (string.Equals(item.EventType, "error", StringComparison.OrdinalIgnoreCase))
                throw new TranslationProviderException("翻译接口返回了错误事件。");
            var data = item.Data.Trim();
            if (data.Length == 0) continue;
            if (data == "[DONE]") return Complete(filter, token);
            using var json = JsonDocument.Parse(data);
            var choice = FirstChoice(json.RootElement);
            if (choice.ValueKind == JsonValueKind.Undefined) continue;
            var finished = HasFinished(choice);
            if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
            {
                // Reasoning text is never added to the translation. A nonempty separate channel
                // distinguishes an upcoming content field from an otherwise ambiguous prefill.
                var separateReasoning = !string.IsNullOrWhiteSpace(ReadString(delta, "reasoning_content"));
                filter.Append(ReadString(delta, "content"), separateReasoning);
            }
            if (finished) return Complete(filter, token);
        }
        token.ThrowIfCancellationRequested();
        throw new TranslationProviderException("流式翻译在结束前中断，请重试。");
    }

    private static string Complete(TranslationReasoningFilter filter, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var translation = filter.Complete();
        if (translation.Length == 0)
            throw new TranslationProviderException("翻译接口未返回可用的译文。");
        return translation;
    }

    private static JsonElement FirstChoice(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        if (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
            throw new TranslationProviderException("翻译接口返回了错误响应。");
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array)
            throw InvalidResponse();
        foreach (var choice in choices.EnumerateArray())
        {
            if (choice.ValueKind != JsonValueKind.Object) throw InvalidResponse();
            if (!choice.TryGetProperty("index", out var index) ||
                (index.ValueKind == JsonValueKind.Number && index.TryGetInt32(out var number) && number == 0))
            {
                return choice;
            }
        }
        return default;
    }

    private static bool HasFinished(JsonElement choice) => ReadString(choice, "finish_reason") switch
    {
        null or "" => false,
        "stop" => true,
        "length" => throw new TranslationProviderException("译文因模型输出长度限制而未完成。"),
        _ => throw new TranslationProviderException("翻译接口未完成当前句的译文。"),
    };

    private static string? ReadString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static async Task<IReadOnlyList<string>> ReadModelsAsync(HttpResponseMessage response, CancellationToken token)
    {
        using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: token).ConfigureAwait(false);
        if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array)
        {
            throw InvalidResponse();
        }
        var models = new List<string>();
        var encountered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var model = ReadString(item, "id");
            if (!string.IsNullOrWhiteSpace(model) && encountered.Add(model))
                models.Add(model);
        }
        return models;
    }

    private static TranslationProviderException StatusError(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            new($"翻译接口返回 HTTP {(int)status}，请检查 API Key 和访问权限。"),
        HttpStatusCode.NotFound => new("翻译接口返回 HTTP 404，请检查接口地址和模型名称。"),
        HttpStatusCode.TooManyRequests => new("翻译接口返回 HTTP 429，当前请求过多，请稍后重试。"),
        _ => new($"翻译接口返回 HTTP {(int)status}。"),
    };

    private static TranslationProviderException InvalidResponse() => new("翻译接口返回了无法识别的响应。");
}

public sealed class TranslationProviderException : InvalidOperationException
{
    internal TranslationProviderException(string message) : base(message) { }
}
