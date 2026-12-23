using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using BlueBox.Core;
using Microsoft.Win32.SafeHandles;

namespace BlueBox.Cli;

internal sealed class CoTaskClient(string stateRoot)
{
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    private readonly string sessionId = Guid.NewGuid().ToString("N");
    private sealed record Session(CoEndpoint Endpoint, byte[] Key);
    private volatile Session? session;

    private CoEndpoint? Discover()
    {
        using var file = new FileStream(CoTaskWire.Discovery(stateRoot), FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        if (file.Length > 1024) return null;
        var endpoint = JsonSerializer.Deserialize<CoEndpoint>(file, CoTaskWire.Json);
        string prefix = CoTaskWire.Prefix(stateRoot);
        if (endpoint is not { ProcessId: > 0, PipeName: { } name } || !name.StartsWith(prefix, StringComparison.Ordinal)
            || name.Length != prefix.Length + 32 || !name[prefix.Length..].All(char.IsAsciiHexDigit)) return null;
        return endpoint;
    }

    public async Task<CoTaskReply> SendAsync(CoTaskCommand command, string? pairingCode = null,
        CancellationToken cancellationToken = default)
    {
        var request = new CoRequest(Environment.ProcessId, sessionId, command);
        if (!command.ValidExtractionOptions() || !CoTaskWire.FitsRequest(request))
            return new(false, "invalid-request");
        try
        {
            var endpoint = Discover();
            if (endpoint == null) return new(false, "desktop-offline");
            var current = session;
            byte[] key;
            if (command.Action == "request" && pairingCode is { Length: 32 } && pairingCode.All(char.IsAsciiHexDigit))
                key = Convert.FromHexString(pairingCode);
            else if (pairingCode == null && current?.Endpoint == endpoint) key = current.Key;
            else return new(false, "session-denied");

            using var pipe = new NamedPipeClientStream(".", endpoint.PipeName, PipeDirection.InOut,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await pipe.ConnectAsync(1000, timeout.Token).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException)
            {
                return new(false, "pipe-access-denied");
            }
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid != endpoint.ProcessId)
                return new(false, "session-denied");
            byte[] challenge = new byte[32];
            await pipe.ReadExactlyAsync(challenge, timeout.Token).ConfigureAwait(false);
            var message = new CoEnvelope<CoRequest>(request, CoTaskWire.Sign(key, endpoint, challenge, request));
            if (JsonSerializer.SerializeToUtf8Bytes(message, CoTaskWire.Json).Length > CoTaskWire.RequestBytes)
                return new(false, "invalid-request");
            await CoTaskWire.WriteAsync(pipe, message, CoTaskWire.RequestBytes, timeout.Token).ConfigureAwait(false);
            timeout.CancelAfter(TimeSpan.FromMinutes(CoTaskPolicy.MaxGrantMinutes + 5));
            var response = await CoTaskWire.ReadAsync<CoEnvelope<CoTaskReply>>(pipe, CoTaskWire.ReplyBytes, timeout.Token)
                .ConfigureAwait(false);
            if (response.Body == null || !CryptographicOperations.FixedTimeEquals(response.Proof,
                CoTaskWire.Sign(key, endpoint, challenge, response.Body))) return new(false, "session-denied");
            if (command.Action == "request" && response.Body.Task != null) session = new(endpoint, key);
            return response.Body;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return new(false, "desktop-offline"); }
        catch (Exception e) when (e is IOException or JsonException or TimeoutException or UnauthorizedAccessException
            or InvalidDataException) { return new(false, "desktop-offline"); }
    }
}
