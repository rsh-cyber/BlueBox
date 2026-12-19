using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using static Task029CliTests;

internal sealed class Task031McpClient : IDisposable
{
    private const int TimeoutMilliseconds = 60_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Process process;
    private readonly Stream input, output;
    private readonly Task<string> stderr;
    private readonly byte[] readBuffer = new byte[8192];
    private int readOffset, readLength, nextId;
    private bool ended;

    internal static readonly string[] ToolNames =
    [
        "bluebox_capabilities", "bluebox_db_query", "bluebox_rules_export", "bluebox_inspect", "bluebox_kirikiri_inspect", "bluebox_probe", "bluebox_scan",
        "bluebox_extract", "bluebox_decode", "bluebox_diagnose", "bluebox_organize", "bluebox_ingest",
        "bluebox_patch", "bluebox_voice_align", "bluebox_rollback", "bluebox_workspace", "bluebox_local_engine_list", "bluebox_local_engine_preflight", "bluebox_local_engine_dry_run", "bluebox_local_engine_propose",
        "bluebox_local_engine_withdraw", "bluebox_issue_proposal_prepare", "bluebox_issue_proposal_submit",
        "bluebox_issue_proposal_list", "bluebox_issue_proposal_show", "bluebox_issue_proposal_revise",
        "bluebox_tool_search", "bluebox_tool_list", "bluebox_tool_get", "bluebox_tool_manage", "bluebox_compatibility_search",
        "bluebox_co_request", "bluebox_co_invoke", "bluebox_co_status", "bluebox_co_cancel", "bluebox_co_result", "bluebox_co_finish"
    ];

    internal static readonly string[] ResourceUris =
    [
        "bluebox://skill/SKILL.md", "bluebox://skill/references/organize_rules.md",
        "bluebox://skill/references/project_schema.md", "bluebox://skill/examples/workflows.md",
        "bluebox://capabilities", "bluebox://rules/effective", "bluebox://workspace"
    ];

    internal Task031McpClient(string work, bool quiet = false, string? executable = null, string[]? prefix = null)
    {
        Directory.CreateDirectory(work);
        string path = executable ?? Locate();
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8, WorkingDirectory = work,
        };
        if (Environment.ProcessPath is { } host &&
            Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(host);
        foreach (string value in prefix ?? []) start.ArgumentList.Add(value);
        start.ArgumentList.Add("--mcp");
        if (quiet) start.ArgumentList.Add("--quiet");
        process = Process.Start(start) ?? throw new InvalidOperationException("MCP process did not start.");
        input = process.StandardInput.BaseStream;
        output = process.StandardOutput.BaseStream;
        stderr = process.StandardError.ReadToEndAsync();
    }

    internal JsonElement Initialize(string version = "2025-11-25", bool contentLength = false)
    {
        var reply = Request("initialize", new
        {
            protocolVersion = version, capabilities = new { },
            clientInfo = new { name = "BlueBox.Tests", version = "1.0" }
        }, contentLength);
        var result = reply.GetProperty("result");
        Require(result.GetProperty("serverInfo").GetProperty("name").GetString() == "bluebox" &&
            result.GetProperty("serverInfo").GetProperty("version").GetString() == AppUpdateService.CurrentVersion &&
            result.GetProperty("capabilities").TryGetProperty("tools", out _) &&
            result.GetProperty("capabilities").TryGetProperty("resources", out _) &&
            result.GetProperty("instructions").GetString()?.Length > 0, "Invalid MCP initialization result.");
        Notify("notifications/initialized", null, contentLength);
        return result;
    }

    internal JsonElement Request(string method, object? arguments = null, bool contentLength = false)
    {
        int id = SendRequest(method, arguments, contentLength);
        var reply = Receive(contentLength);
        Require(reply.GetProperty("id").GetInt32() == id, "Invalid, stray or out-of-order MCP response.");
        return reply;
    }

    internal int SendRequest(string method, object? arguments = null, bool contentLength = false)
    {
        int id = ++nextId;
        var rpc = new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (arguments != null) rpc["params"] = arguments;
        Frame(rpc, contentLength);
        return id;
    }

    internal void Notify(string method, object? arguments = null, bool contentLength = false)
    {
        var rpc = new Dictionary<string, object> { ["jsonrpc"] = "2.0", ["method"] = method };
        if (arguments != null) rpc["params"] = arguments;
        Frame(rpc, contentLength);
    }

    internal JsonElement Call(string name, object? arguments = null, int exitCode = 0, bool contentLength = false)
    {
        var rpc = Request("tools/call", new { name, arguments = arguments ?? new { } }, contentLength);
        if (!rpc.TryGetProperty("result", out var result))
            throw new InvalidDataException($"MCP tool {name} failed before Core dispatch: {rpc}");
        var envelope = result.GetProperty("structuredContent");
        var entries = result.GetProperty("content").EnumerateArray();
        var entry = entries.Single();
        using var text = JsonDocument.Parse(entry.GetProperty("text").GetString()!);
        Require(entry.GetProperty("type").GetString() == "text" && JsonElement.DeepEquals(envelope, text.RootElement),
            "Structured and text MCP tool envelopes differ.");
        bool ok = exitCode is 0 or 2;
        Require(envelope.GetProperty("schemaVersion").GetInt32() == 1 &&
            envelope.GetProperty("exitCode").GetInt32() == exitCode &&
            envelope.GetProperty("ok").GetBoolean() == ok &&
            result.GetProperty("isError").GetBoolean() == !ok &&
            envelope.GetProperty("warnings").ValueKind == JsonValueKind.Array, $"Unexpected {name} envelope: {envelope}");
        return envelope;
    }

    internal void SendRaw(byte[] bytes)
    {
        using var timeout = new CancellationTokenSource(TimeoutMilliseconds);
        input.WriteAsync(bytes, timeout.Token).AsTask().WaitAsync(timeout.Token).GetAwaiter().GetResult();
        input.Flush();
    }

    private void Frame(object rpc, bool contentLength)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(rpc, DataJson.LineOptions);
        if (contentLength)
        {
            SendRaw(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
            SendRaw(body);
        }
        else
        {
            Array.Resize(ref body, body.Length + 1);
            body[^1] = (byte)'\n';
            SendRaw(body);
        }
    }

    internal JsonElement Receive(bool contentLength = false, bool allowProgress = false)
    {
        using var timeout = new CancellationTokenSource(TimeoutMilliseconds);
        return ReceiveAsync(contentLength, timeout.Token, allowProgress).WaitAsync(timeout.Token).GetAwaiter().GetResult();
    }

    private async Task<JsonElement> ReceiveAsync(bool contentLength, CancellationToken token, bool allowProgress)
    {
        string line = Utf8.GetString(await ReadLineAsync(token).ConfigureAwait(false));
        byte[] payload;
        if (contentLength)
        {
            const string prefix = "Content-Length: ";
            Require(line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase), $"Unexpected frame header: {line}");
            int length = int.Parse(line.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture);
            Require(length is > 0 and <= 16 * 1024 * 1024, "Unbounded MCP response.");
            Require((await ReadLineAsync(token).ConfigureAwait(false)).Length == 0, "Frame header separator is missing.");
            payload = new byte[length];
            for (int offset = 0; offset < payload.Length;)
            {
                if (readOffset == readLength && !await FillAsync(token).ConfigureAwait(false))
                    throw new EndOfStreamException("MCP response ended inside a frame.");
                int available = Math.Min(payload.Length - offset, readLength - readOffset);
                readBuffer.AsSpan(readOffset, available).CopyTo(payload.AsSpan(offset));
                readOffset += available;
                offset += available;
            }
        }
        else
        {
            Require(line.StartsWith('{'), $"Non-RPC output or UTF-8 BOM: {line[..Math.Min(line.Length, 80)]}");
            payload = Utf8.GetBytes(line);
        }
        using var response = JsonDocument.Parse(payload);
        var root = response.RootElement;
        if (allowProgress && !root.TryGetProperty("id", out _) && root.GetProperty("jsonrpc").GetString() == "2.0" &&
            root.GetProperty("method").GetString() == "notifications/progress" && root.GetProperty("params").ValueKind == JsonValueKind.Object)
            return root.Clone();
        Require(root.GetProperty("jsonrpc").GetString() == "2.0" && root.TryGetProperty("id", out _) &&
            root.TryGetProperty("result", out _) != root.TryGetProperty("error", out _), "Invalid JSON-RPC envelope.");
        return root.Clone();
    }

    private async Task<byte[]> ReadLineAsync(CancellationToken token)
    {
        using var line = new MemoryStream();
        while (readOffset < readLength || await FillAsync(token).ConfigureAwait(false))
        {
            int newline = Array.IndexOf(readBuffer, (byte)'\n', readOffset, readLength - readOffset);
            int end = newline >= 0 ? newline : readLength;
            line.Write(readBuffer, readOffset, end - readOffset);
            Require(line.Length <= 16 * 1024 * 1024 + 1, "Unbounded MCP stdout.");
            readOffset = end;
            if (newline < 0) continue;
            readOffset++;
            if (line.Length > 0 && line.GetBuffer()[line.Length - 1] == '\r') line.SetLength(line.Length - 1);
            return line.ToArray();
        }
        string details = stderr.IsCompletedSuccessfully ? stderr.Result : "";
        throw new EndOfStreamException($"MCP stdout closed or had an incomplete line. {details}");
    }

    private async Task<bool> FillAsync(CancellationToken token)
    {
        readLength = await output.ReadAsync(readBuffer, token).ConfigureAwait(false);
        readOffset = 0;
        return readLength != 0;
    }

    internal void End()
    {
        process.StandardInput.Close();
        ended = true;
        if (!process.WaitForExit(TimeoutMilliseconds)) throw new TimeoutException("MCP did not exit at stdin EOF.");
        Require(process.ExitCode == 0 && readOffset == readLength && output.ReadByte() == -1,
            $"MCP exited with code {process.ExitCode} or wrote a stray message. {stderr.GetAwaiter().GetResult()}");
    }

    public void Dispose()
    {
        if (!ended)
        {
            try { process.StandardInput.Close(); }
            catch (IOException) { }
        }
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5_000);
        }
        process.Dispose();
    }
}
