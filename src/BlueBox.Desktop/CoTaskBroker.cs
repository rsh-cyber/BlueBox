using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using BlueBox.Core;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Desktop;

internal sealed class CoTaskBroker : IDisposable
{
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);
    [DllImport("kernel32.dll")]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    private readonly CoTaskPolicy policy;
    private readonly string discovery;
    private readonly CoEndpoint endpoint;
    private readonly byte[] key = RandomNumberGenerator.GetBytes(16);
    private readonly CancellationTokenSource shutdown = new();
    private readonly SemaphoreSlim connections = new(24);
    private readonly Task listener;
    private readonly object gate = new();
    private (int Pid, string Id)? client;
    public string PairingCode => Convert.ToHexString(key);
    public bool IsPaired { get { lock (gate) return client != null; } }

    public CoTaskBroker(string stateRoot, CoTaskPolicy policy)
    {
        this.policy = policy;
        discovery = CoTaskWire.Discovery(stateRoot);
        endpoint = new(CoTaskWire.Prefix(stateRoot) + Guid.NewGuid().ToString("N"), Environment.ProcessId);
        Directory.CreateDirectory(Path.GetDirectoryName(discovery)!);
        var pipe = Open(PipeOptions.FirstPipeInstance);
        string temporary = discovery + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(endpoint, CoTaskWire.Json));
            File.Move(temporary, discovery, true);
            listener = Task.Run(() => ListenAsync(pipe));
        }
        catch
        {
            pipe.Dispose();
            File.Delete(temporary);
            throw;
        }
    }

    private NamedPipeServerStream Open(PipeOptions options = PipeOptions.None) => new(endpoint.PipeName,
        PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous | options);

    private async Task ListenAsync(NamedPipeServerStream pipe)
    {
        try
        {
            while (true)
            {
                await pipe.WaitForConnectionAsync(shutdown.Token);
                var connected = pipe;
                pipe = Open();
                if (connections.Wait(0)) _ = ServeAsync(connected);
                else connected.Dispose();
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (IOException) { policy.Stop(); }
        finally { pipe.Dispose(); }
    }

    private bool Authenticate(NamedPipeServerStream pipe, byte[] challenge, CoEnvelope<CoRequest> message)
    {
        if (message.Body is not { Command: { } command, ClientSessionId: { Length: 32 } id } request ||
            !id.All(char.IsAsciiHexDigit) || message.Proof is not { Length: 32 } ||
            !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid) || pid != request.ProcessId ||
            !GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint session) ||
            !ProcessIdToSessionId((uint)Environment.ProcessId, out uint current) || session != current ||
            !CryptographicOperations.FixedTimeEquals(message.Proof, CoTaskWire.Sign(key, endpoint, challenge, request)))
            return false;
        lock (gate)
        {
            if (shutdown.IsCancellationRequested) return false;
            if (client == null && command.ValidExtractionOptions() &&
                command is { Action: "request", CallId: null, ToolId: null, PackageId: null, Limit: null, EmuRequest: null }
                && (command.TaskId == null || command.TaskId == policy.TaskId))
                client = (request.ProcessId, id);
            return client == (request.ProcessId, id);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        try
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            byte[] challenge = RandomNumberGenerator.GetBytes(32);
            await pipe.WriteAsync(challenge, timeout.Token);
            var message = await CoTaskWire.ReadAsync<CoEnvelope<CoRequest>>(pipe, CoTaskWire.RequestBytes, timeout.Token);
            bool valid = Authenticate(pipe, challenge, message);
            timeout.CancelAfter(Timeout.Infinite);
            CoTaskReply reply = valid ? await policy.HandleAsync(message.Body.Command) : new(false, "session-denied");
            reply = CoTaskWire.BoundHistory(reply);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var response = new CoEnvelope<CoTaskReply>(reply, CoTaskWire.Sign(key, endpoint, challenge, reply));
            await CoTaskWire.WriteAsync(pipe, response, CoTaskWire.ReplyBytes, timeout.Token);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException or JsonException) { }
        finally
        {
            pipe.Dispose();
            connections.Release();
        }
    }

    public void Dispose()
    {
        if (shutdown.IsCancellationRequested) return;
        policy.Stop();
        shutdown.Cancel();
        listener.GetAwaiter().GetResult();
        try
        {
            if (File.ReadAllText(discovery) == JsonSerializer.Serialize(endpoint, CoTaskWire.Json)) File.Delete(discovery);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
