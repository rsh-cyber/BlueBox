using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using static Task029CliTests;

internal static class Task048McpTests
{
    private const int ExitTimeoutMilliseconds = 7_000;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(15);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    // A single reply exceeds the capacity of the redirected stdout pipe even after a prefix is read.
    private static readonly string LargeId = new('x', 1024 * 1024);

    internal static void Run(string root, Action<string, Action> test)
    {
        string work = Path.Combine(root, "task048-mcp");
        test("TASK-048 MCP exits at EOF during a blocked JSON-line response", () =>
            RunChild(work, process =>
            {
                Send(process, new { jsonrpc = "2.0", id = LargeId, method = "ping" });
                ReadReplyPrefix(process, (byte)'{');
                process.StandardInput.Close();
            }));

        test("TASK-048 MCP releases Core and exits at EOF during a blocked Content-Length response", () =>
        {
            string staged = Path.Combine(work, "staged");
            string project = Path.Combine(work, "project");
            Directory.CreateDirectory(staged);
            File.WriteAllText(Path.Combine(staged, "witness.txt"), "Core request behind a blocked MCP response");
            bool committedBeforeEof = false;
            RunChild(work, process =>
            {
                Send(process, new
                {
                    jsonrpc = "2.0", id = 1, method = "initialize", @params = new
                    {
                        protocolVersion = "2025-11-25", capabilities = new { },
                        clientInfo = new { name = "BlueBox.Tests", version = "1.0" }
                    }
                });
                string initialized = process.StandardOutput.ReadLineAsync().WaitAsync(IoTimeout).GetAwaiter().GetResult()
                    ?? throw new EndOfStreamException("MCP did not acknowledge initialization.");
                using var initialReply = JsonDocument.Parse(initialized);
                Require(initialReply.RootElement.TryGetProperty("result", out _), "MCP initialization failed.");
                Send(process, new { jsonrpc = "2.0", method = "notifications/initialized" });

                Send(process, new
                {
                    jsonrpc = "2.0", id = LargeId, method = "resources/read",
                    @params = new { uri = "bluebox://capabilities" }
                }, contentLength: true);
                ReadReplyPrefix(process, (byte)'C');

                Send(process, new
                {
                    jsonrpc = "2.0", id = 2, method = "tools/call", @params = new
                    {
                        name = "bluebox_ingest", arguments = new { stagedDir = staged, output = project }
                    }
                });
                committedBeforeEof = SpinWait.SpinUntil(() => File.Exists(Path.Combine(project, "bluebox.project.json")),
                    IoTimeout);
                process.StandardInput.Close();
            });
            Require(committedBeforeEof, "The blocked Content-Length response prevented the next Core call from committing.");
        });

        test("TASK-048 MCP drains ordered replies in both formats when the client reads after EOF", () =>
            RunChild(work, process =>
            {
                Send(process, new { jsonrpc = "2.0", id = 1, method = "ping" }, contentLength: true);
                Send(process, new { jsonrpc = "2.0", id = 2, method = "ping" }, terminateLine: false);
                process.StandardInput.Close();

                string replies = process.StandardOutput.ReadToEndAsync().WaitAsync(IoTimeout).GetAwaiter().GetResult();
                const string prefix = "Content-Length: ";
                int separator = replies.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                Require(replies.StartsWith(prefix, StringComparison.Ordinal) && separator > prefix.Length,
                    "MCP lost the Content-Length response at EOF.");
                int firstLength = int.Parse(replies.AsSpan(prefix.Length, separator - prefix.Length),
                    System.Globalization.CultureInfo.InvariantCulture);
                // Ping responses contain only ASCII, so the byte count is also the character count here.
                int bodyStart = separator + 4;
                using var first = JsonDocument.Parse(replies.Substring(bodyStart, firstLength));
                Require(replies.EndsWith('\n'), "MCP lost the final JSON-line response at EOF.");
                using var second = JsonDocument.Parse(replies[(bodyStart + firstLength)..^1]);
                Require(first.RootElement.GetProperty("id").GetInt32() == 1 &&
                    second.RootElement.GetProperty("id").GetInt32() == 2, "MCP changed the order of pipelined ping replies.");
            }));
    }

    private static void RunChild(string work, Action<Process> exercise)
    {
        Directory.CreateDirectory(work);
        var start = new ProcessStartInfo(Locate())
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8
        };
        if (Environment.ProcessPath is { } host &&
            Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.Environment["DOTNET_ROOT"] = Path.GetDirectoryName(host);
        start.ArgumentList.Add("--mcp");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("MCP process did not start.");
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            exercise(process);
            Require(process.WaitForExit(ExitTimeoutMilliseconds), "MCP did not exit within seven seconds of stdin EOF.");
            Require(process.ExitCode == 0, $"MCP exited with {process.ExitCode}. {stderr.WaitAsync(IoTimeout).GetAwaiter().GetResult()}");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(ExitTimeoutMilliseconds);
            }
        }
    }

    private static void Send(Process process, object message, bool contentLength = false, bool terminateLine = true)
    {
        string json = JsonSerializer.Serialize(message);
        string frame = contentLength ? $"Content-Length: {Utf8.GetByteCount(json)}\r\n\r\n{json}" :
            terminateLine ? json + '\n' : json;
        Stream input = process.StandardInput.BaseStream;
        input.WriteAsync(Utf8.GetBytes(frame).AsMemory()).AsTask().WaitAsync(IoTimeout).GetAwaiter().GetResult();
        input.FlushAsync().WaitAsync(IoTimeout).GetAwaiter().GetResult();
    }

    private static void ReadReplyPrefix(Process process, byte expected)
    {
        var prefix = new byte[1];
        int count = process.StandardOutput.BaseStream.ReadAsync(prefix.AsMemory()).AsTask().WaitAsync(IoTimeout)
            .GetAwaiter().GetResult();
        Require(count == 1 && prefix[0] == expected, "MCP did not start writing the expected response frame.");
    }
}
