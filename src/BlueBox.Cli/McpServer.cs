using System.Text.Json;
using System.Text.Unicode;
using BlueBox.Core;

namespace BlueBox.Cli;

internal sealed class McpServer(Stream input, Stream output, AgentCommands service)
{
    private const int MaxPendingRequests = 8;
    private const int MaxPendingWithCoTasks = 12;
    private const string LatestVersion = "2025-11-25";
    private enum Phase { New, Negotiated, Ready }

    private readonly McpFrames frames = new(input);
    private readonly McpFrameWriter writer = new(output);
    private readonly Dictionary<string, (CancellationTokenSource Cancellation, Task Work)> pending = new(StringComparer.Ordinal);
    // Core workflows may publish entire directory trees. Serialize calls within the session and
    // preserve Core's per-project cross-process transactions. Queued calls remain cancellable.
    private readonly SemaphoreSlim core = new(1);
    // A client is private to one MCP session. No broker discovery or IPC on normal paths.
    private readonly Lazy<CoTaskClient> coClient = new(() => new CoTaskClient(BlindRoundPaths.DefaultState));
    private Phase phase;

    internal async Task<int> RunAsync()
    {
        try
        {
            while (writer.IsAccepting && frames.Read() is {} frame && writer.IsAccepting)
            {
                if (frame.Error != null) await ErrorAsync(frame.LengthPrefixed, null, -32700, frame.Error);
                else await ProcessAsync(frame.Body!, frame.LengthPrefixed);
            }
        }
        catch (IOException) { /* A closed stdio pipe ends the session. */ }
        finally
        {
            Task[] outstanding;
            lock (pending)
            {
                foreach (var request in pending.Values) request.Cancellation.Cancel();
                outstanding = pending.Values.Select(request => request.Work).ToArray();
            }
            writer.Complete();
            await Task.WhenAll(outstanding);
            core.Dispose();
        }
        return 0;
    }

    private async ValueTask ProcessAsync(byte[] body, bool header)
    {
        JsonElement? id = null;
        bool notification = false;
        try
        {
            if (!Utf8.IsValid(body)) throw new McpError(-32700, "Invalid UTF-8.");
            using var doc = JsonDocument.Parse(body);
            var message = doc.RootElement;
            if (message.ValueKind != JsonValueKind.Object)
                throw new McpError(-32600, "Expected a JSON-RPC request object.");
            bool hasId = message.TryGetProperty("id", out var requestId);
            var methodValue = Get(message, "method");
            string? key = IdKey(requestId);
            if (hasId && key != null) id = requestId.Clone();
            if (Get(message, "jsonrpc") is not { ValueKind: JsonValueKind.String } version || version.GetString() != "2.0" ||
                methodValue.ValueKind != JsonValueKind.String || hasId && key == null || HasDuplicateFields(message))
                throw new McpError(-32600, "Invalid JSON-RPC request.");
            notification = !hasId;
            string method = methodValue.GetString()!;
            var parameters = Get(message, "params");
            if (notification)
            {
                Notify(method, parameters);
                return;
            }
            lock (pending)
                if (pending.ContainsKey(key!)) throw new McpError(-32600, "Request ID is already in use.");

            object result;
            switch (method)
            {
                case "initialize":
                    if (phase != Phase.New) throw new McpError(-32600, "Session already initialized.");
                    result = Initialize(parameters);
                    phase = Phase.Negotiated;
                    break;
                case "ping":
                    Validate(parameters);
                    result = new { };
                    break;
                case "tools/list":
                case "resources/list":
                    RequireReady();
                    Validate(parameters, "cursor");
                    if (Get(parameters, "cursor").ValueKind != JsonValueKind.Undefined)
                        throw McpError.Parameters("Unknown cursor; this catalog fits in one page.");
                    result = method == "tools/list" ? McpTools.List() : new { resources = AgentMcpCatalog.Resources };
                    break;
                case "tools/call":
                    RequireReady();
                    Validate(parameters, "name", "arguments");
                    var command = McpTools.Bind(RequiredString(parameters, "name"), Get(parameters, "arguments"), out var pairingCode);
                    var progressToken = Get(Get(parameters, "_meta"), "progressToken");
                    if (progressToken.ValueKind != JsonValueKind.Undefined && IdKey(progressToken) == null)
                        throw McpError.Parameters("progressToken must be a string or integer.");
                    var progress = progressToken.ValueKind == JsonValueKind.Undefined ? null :
                        new ToolProgress(writer, header, progressToken.Clone());
                    Start(key!, id!.Value, header, token =>
                    {
                        progress?.Begin(command.Name, token);
                        return McpTools.CallAsync(service, command, token, progress,
                            command.IsCoTask ? coClient.Value : null, pairingCode);
                    }, coTask: command.IsCoTask);
                    return;
                case "resources/read":
                    RequireReady();
                    Validate(parameters, "uri");
                    string uri = RequiredString(parameters, "uri");
                    var resource = AgentMcpCatalog.Resources.FirstOrDefault(item => item.Uri == uri)
                        ?? throw new McpError(-32002, "Unknown BlueBox resource URI.");
                    Start(key!, id!.Value, header, _ => Task.FromResult<object>(new
                    {
                        contents = new[] { new { uri, resource.MimeType, text = service.ReadMcpResource(uri) } }
                    }));
                    return;
                default:
                    throw new McpError(-32601, "Method not found.");
            }
            await ReplyAsync(header, id, result);
        }
        catch (JsonException)
        {
            if (!notification) await ErrorAsync(header, id, -32700, "Invalid JSON.");
        }
        catch (McpError e)
        {
            if (!notification) await ErrorAsync(header, id, e.Code, e.Message);
        }
        catch (InvalidOperationException)
        {
            if (!notification) await ErrorAsync(header, id, -32600, "Invalid JSON-RPC value.");
        }
    }

    private sealed class ToolProgress(McpFrameWriter writer, bool header, JsonElement progressToken) : IProgress<WorkProgress>
    {
        private readonly object gate = new();
        private CancellationToken cancellation;
        private long sequence, lastTick;
        private string lastStage = "";

        public void Begin(string command, CancellationToken token)
        {
            cancellation = token;
            Report(new WorkProgress { Stage = command, Message = "开始" });
        }

        public void Report(WorkProgress update)
        {
            lock (gate)
            {
                long now = Environment.TickCount64;
                if (cancellation.IsCancellationRequested ||
                    (lastStage == update.Stage && now - lastTick < 350 && update.Current != update.Total)) return;
                lastTick = now;
                lastStage = update.Stage;
                // Per-stage item counts may reset. Use a strictly increasing notification sequence for MCP.
                string detail = update.Message.Length > 512 ? update.Message[..512] : update.Message;
                string message = $"{update.Stage} · {update.Current}/{update.Total} · {detail}";
                writer.TryNotify(header, JsonSerializer.SerializeToUtf8Bytes(new
                {
                    jsonrpc = "2.0", method = "notifications/progress",
                    @params = new { progressToken, progress = ++sequence, message }
                }, DataJson.LineOptions), cancellation);
            }
        }
    }

    private object Initialize(JsonElement parameters)
    {
        Validate(parameters, "protocolVersion", "capabilities", "clientInfo");
        string requested = RequiredString(parameters, "protocolVersion");
        if (Get(parameters, "capabilities").ValueKind != JsonValueKind.Object ||
            Get(parameters, "clientInfo") is not { ValueKind: JsonValueKind.Object } client)
            throw McpError.Parameters("initialize requires capabilities and clientInfo objects.");
        _ = RequiredString(client, "name");
        _ = RequiredString(client, "version");
        string negotiated = requested switch
        {
            LatestVersion or "2025-06-18" or "2024-11-05" => requested,
            _ => LatestVersion
        };
        return new
        {
            protocolVersion = negotiated,
            serverInfo = new { name = AgentMcpCatalog.ServerName, version = new ProjectDocument().AppVersion },
            capabilities = new { tools = new { }, resources = new { } },
            instructions = "Read bluebox://skill/SKILL.md and inspect local inputs before extracting, ingesting, or applying a project patch."
        };
    }

    private void Notify(string method, JsonElement parameters)
    {
        switch (method)
        {
            case "notifications/initialized":
                Validate(parameters);
                if (phase == Phase.Negotiated) phase = Phase.Ready;
                break;
            case "notifications/cancelled":
                Validate(parameters, "requestId", "reason");
                if (Get(parameters, "reason").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.String)) return;
                if (IdKey(Get(parameters, "requestId")) is not {} target) return;
                lock (pending)
                    if (pending.TryGetValue(target, out var request)) request.Cancellation.Cancel();
                break;
        }
    }

    private static void Validate(JsonElement parameters, params string[] allowed)
    {
        if (parameters.ValueKind == JsonValueKind.Undefined) return;
        if (parameters.ValueKind != JsonValueKind.Object || HasDuplicateFields(parameters))
            throw McpError.Parameters("Expected an object with unique parameter names.");
        foreach (var field in parameters.EnumerateObject())
            if (field.NameEquals("_meta") ? field.Value.ValueKind != JsonValueKind.Object : !allowed.Contains(field.Name))
                throw McpError.Parameters("Unknown or invalid parameter: " + field.Name);
    }

    private static bool HasDuplicateFields(JsonElement element)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return element.EnumerateObject().Any(field => !seen.Add(field.Name));
    }

    private static string? IdKey(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.String => "s" + id.GetString(),
        JsonValueKind.Number when id.TryGetInt64(out long number) => FormattableString.Invariant($"n{number}"),
        _ => null
    };

    private static JsonElement Get(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static string RequiredString(JsonElement obj, string name) =>
        Get(obj, name) is { ValueKind: JsonValueKind.String } value && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()! : throw McpError.Parameters("Expected a nonempty string: " + name);

    private void RequireReady()
    {
        if (phase != Phase.Ready) throw new McpError(-32000, "Complete initialize and notifications/initialized first.");
    }

    private void Start(string key, JsonElement id, bool header, Func<CancellationToken, Task<object>> run, bool coTask = false)
    {
        lock (pending)
        {
            if (pending.Count >= (coTask ? MaxPendingWithCoTasks : MaxPendingRequests))
                throw new McpError(-32000, "Too many pending requests.");
            var cancellation = new CancellationTokenSource();
            var task = Task.Run(async () =>
            {
                try
                {
                    var token = cancellation.Token;
                    // The desktop schedules simulated calls. Status and cancel must not wait behind invoke.
                    if (!coTask) await core.WaitAsync(token);
                    object result;
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        result = await run(token);
                    }
                    finally { if (!coTask) core.Release(); }
                    await ReplyAsync(header, id, result, token);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (McpError e)
                {
                    await ErrorAsync(header, id, e.Code, e.Message, cancellation.Token);
                }
                catch (Exception e)
                {
                    await ErrorAsync(header, id, -32603, e.Message, cancellation.Token);
                }
                finally
                {
                    lock (pending)
                    {
                        pending.Remove(key);
                        cancellation.Dispose();
                    }
                }
            });
            pending.Add(key, (cancellation, task));
        }
    }

    private async ValueTask ReplyAsync(bool header, JsonElement? id, object result, CancellationToken token = default)
    {
        if (!await TryWriteAsync(header, new { jsonrpc = "2.0", id, result }, token))
            await ErrorAsync(header, id, -32603, "Result exceeds 16 MiB.", token);
    }

    private async ValueTask ErrorAsync(bool header, JsonElement? id, int code, string message, CancellationToken token = default)
    {
        if (message.Length > 2048) message = message[..2048];
        if (!await TryWriteAsync(header, new { jsonrpc = "2.0", id, error = new { code, message } }, token))
            await TryWriteAsync(header, new { jsonrpc = "2.0", id = (string?)null,
                error = new { code = -32600, message = "Request ID exceeds the response budget." } }, token);
    }

    private async ValueTask<bool> TryWriteAsync(bool header, object message, CancellationToken token)
    {
        if (token.IsCancellationRequested || !writer.IsAccepting) return true;
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(message, DataJson.LineOptions);
        if (json.Length > McpFrames.MaxMessageBytes) return false;
        await writer.EnqueueAsync(header, json, token);
        return true;
    }
}
