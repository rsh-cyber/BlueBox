using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Cli;

/// <summary>Message boundaries are measured on the raw UTF-8 stream, before decoding any JSON.</summary>
internal sealed class McpFrames(Stream input)
{
    internal const int MaxMessageBytes = 16 * 1024 * 1024;
    internal sealed record Frame(bool LengthPrefixed, byte[]? Body, string? Error = null);

    private readonly byte[] buffer = new byte[16 * 1024];
    private int start, end;
    private long skipBytes;
    private byte[]? nextLine;

    private bool HasBytes()
    {
        if (start < end) return true;
        start = 0;
        end = input.Read(buffer);
        return end != 0;
    }

    // Overlong lines are discarded up to LF to preserve the boundary of the next message.
    private byte[]? ReadLine(int limit, out bool oversized)
    {
        oversized = false;
        using var line = new MemoryStream();
        while (HasBytes())
        {
            int newline = Array.IndexOf(buffer, (byte)'\n', start, end - start);
            int count = (newline < 0 ? end : newline) - start;
            if (line.Length + count > limit) oversized = true;
            if (!oversized) line.Write(buffer, start, count);
            start += count;
            if (newline >= 0)
            {
                start++;
                if (line.Length != 0 && line.GetBuffer()[line.Length - 1] == '\r') line.SetLength(line.Length - 1);
                return line.ToArray();
            }
        }
        return line.Length == 0 && !oversized ? null : line.ToArray();
    }

    private static bool IsLength(byte[] line) => line.Length >= 14 &&
        Encoding.ASCII.GetString(line, 0, 14).Equals("Content-Length", StringComparison.OrdinalIgnoreCase);

    internal Frame? Read()
    {
        while (skipBytes > 0 && HasBytes())
        {
            int count = (int)Math.Min(skipBytes, end - start);
            start += count;
            skipBytes -= count;
        }
        bool over = false;
        byte[]? first = nextLine ?? ReadLine(MaxMessageBytes, out over);
        nextLine = null;
        if (first == null) return null;
        if (over) return new(false, null, "JSON line exceeds 16 MiB.");
        if (!IsLength(first)) return new(false, first);

        long length = 0;
        bool valid = first.Length is > 15 and <= 256 && first[14] == ':' &&
            long.TryParse(Encoding.ASCII.GetString(first.AsSpan(15)).Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out length);
        bool headersValid = valid;
        int headerBytes = first.Length;
        while (true)
        {
            var line = ReadLine(MaxMessageBytes, out over);
            if (line == null) return new(true, null, "Truncated frame headers.");
            if (line.Length == 0 && !over) break;
            // The separator was missing. Preserve a recognizable next message for recovery.
            if (!over && line[0] is (byte)'{' or (byte)'[')
            {
                nextLine = line;
                return new(true, null, "Missing frame header separator.");
            }
            if (over || line.Length > 8192 || IsLength(line) || !line.Contains((byte)':')) headersValid = false;
            headerBytes = (int)Math.Min(8193L, (long)headerBytes + line.Length + 2);
            if (headerBytes > 8192) headersValid = false;
        }
        if (!headersValid || length > MaxMessageBytes)
        {
            if (valid) skipBytes = length;
            return new(true, null, length > MaxMessageBytes ? "Content-Length exceeds 16 MiB." : "Invalid frame headers.");
        }

        byte[] body = new byte[(int)length];
        int offset = 0;
        while (offset < body.Length && HasBytes())
        {
            int count = Math.Min(body.Length - offset, end - start);
            Buffer.BlockCopy(buffer, start, body, offset, count);
            offset += count;
            start += count;
        }
        return offset == body.Length ? new(true, body) : new(true, null, "Truncated frame body.");
    }
}

internal sealed class McpFrameWriter
{
    private const int MaxQueuedResponses = 8;
    private const int WriteChunkBytes = 4096;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CancelRetryInterval = TimeSpan.FromMilliseconds(10);
    private const int CancelRetries = 25;
    private const uint ThreadTerminateAccess = 0x0001;

    private sealed record Response(bool LengthPrefixed, byte[] Json, CancellationToken Cancellation,
        TaskCompletionSource? Written);

    private readonly Channel<Response> responses = Channel.CreateBounded<Response>(new BoundedChannelOptions(MaxQueuedResponses)
    {
        SingleReader = true
    });
    private readonly Thread thread;
    private readonly object threadHandleGate = new();
    private SafeWaitHandle? threadHandle;
    private volatile bool accepting = true;
    private volatile bool aborting;
    private int writtenChunks;

    internal McpFrameWriter(Stream output)
    {
        // Windows anonymous pipe writes are synchronous. A dedicated thread keeps both stdin and
        // Core independent of stdout and lets shutdown cancel its native write without affecting other I/O.
        thread = new Thread(() => WriteResponses(output)) { IsBackground = true };
        thread.Start();
    }

    internal bool IsAccepting => accepting;

    // Progress is best effort. A slow client must never hold up Core or the cancellation reader.
    internal void TryNotify(bool header, byte[] json, CancellationToken token)
    {
        if (accepting && !token.IsCancellationRequested && json.Length <= McpFrames.MaxMessageBytes)
            responses.Writer.TryWrite(new Response(header, json, token, null));
    }

    internal async ValueTask EnqueueAsync(bool header, byte[] json, CancellationToken token)
    {
        if (token.IsCancellationRequested || !accepting) return;
        // Keep cancellable requests pending until their response is written or the client cancels them.
        var written = token.CanBeCanceled ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        var response = new Response(header, json, token, written);
        while (!responses.Writer.TryWrite(response))
        {
            // The stdin loop may be waiting for queue space when EOF arrives. Give a reading
            // client time to make progress, and close the session if stdout has stalled.
            int progress = Volatile.Read(ref writtenChunks);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(IdleTimeout);
            try
            {
                await responses.Writer.WriteAsync(response, deadline.Token);
                break;
            }
            catch (ChannelClosedException) { return; }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                if (token.IsCancellationRequested) return;
                if (Volatile.Read(ref writtenChunks) != progress) continue;
                StopAccepting();
                return;
            }
        }

        if (written != null)
        {
            try { await written.Task.WaitAsync(token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    internal void Complete()
    {
        StopAccepting();
        while (true)
        {
            int progress = Volatile.Read(ref writtenChunks);
            if (thread.Join(IdleTimeout)) return;
            if (Volatile.Read(ref writtenChunks) == progress) break;
        }
        aborting = true;

        // A cancellation can race with entry into WriteFile. Retry within a bounded interval.
        for (int attempt = 0; attempt < CancelRetries; attempt++)
        {
            lock (threadHandleGate)
            {
                if (threadHandle is { IsInvalid: false }) CancelSynchronousIo(threadHandle);
            }
            if (thread.Join(CancelRetryInterval)) return;
        }
    }

    private void StopAccepting()
    {
        accepting = false;
        responses.Writer.TryComplete();
    }

    private void WriteResponses(Stream output)
    {
        lock (threadHandleGate)
        {
            if (OperatingSystem.IsWindows()) threadHandle = OpenThread(ThreadTerminateAccess, false, GetCurrentThreadId());
        }
        try
        {
            while (!aborting && responses.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                if (!responses.Reader.TryRead(out var response)) continue;
                try
                {
                    if (!aborting && !response.Cancellation.IsCancellationRequested)
                        WriteFrame(output, response);
                }
                finally { response.Written?.TrySetResult(); }
            }
        }
        catch (IOException) { /* The client disconnected. */ }
        catch (OperationCanceledException) when (aborting) { /* Windows canceled the native write. */ }
        catch (ObjectDisposedException) when (aborting) { }
        finally
        {
            StopAccepting();
            while (responses.Reader.TryRead(out var response)) response.Written?.TrySetResult();
            lock (threadHandleGate)
            {
                threadHandle?.Dispose();
                threadHandle = null;
            }
        }
    }

    private void WriteFrame(Stream output, Response response)
    {
        byte[] json = response.Json;
        if (response.LengthPrefixed)
            output.Write(Encoding.ASCII.GetBytes(FormattableString.Invariant($"Content-Length: {json.Length}\r\n\r\n")));
        for (int offset = 0; offset < json.Length && !aborting; offset += WriteChunkBytes)
        {
            output.Write(json.AsSpan(offset, Math.Min(WriteChunkBytes, json.Length - offset)));
            Interlocked.Increment(ref writtenChunks);
        }
        if (aborting) return;
        if (!response.LengthPrefixed) output.WriteByte((byte)'\n');
        output.Flush();
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeWaitHandle OpenThread(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint threadId);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int CancelSynchronousIo(SafeWaitHandle threadHandle);
}
