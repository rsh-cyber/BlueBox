using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;

namespace BlueBox.Core;

internal sealed class LocalEngineSeal : IDisposable
{
    private const string Prefix = "dpapi-hmac-sha256:";
    private const int KeyLength = 32;
    private static readonly byte[] SealEntropy = "BlueBox.LocalEngineSeal.v1"u8.ToArray();
    private readonly byte[] key;
    private readonly byte[] historyKey;

    private LocalEngineSeal(byte[] key)
    {
        this.key = key;
        // An archived record must be restored by BlueBox before its seal can authorize activation.
        historyKey = HMACSHA256.HashData(key, "BlueBox.LocalEngineSeal.History.v1"u8);
    }

    internal static LocalEngineSeal? Open(string path)
    {
        if (!File.Exists(path)) return null;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("本机引擎签章需要 Windows DPAPI。");
        using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > 4096) throw new InvalidDataException("本机引擎确认密钥文件长度无效。");
        byte[] protectedKey = new byte[(int)input.Length];
        input.ReadExactly(protectedKey);
        byte[] key = ProtectedData.Unprotect(protectedKey, SealEntropy, DataProtectionScope.CurrentUser);
        if (key.Length == KeyLength) return new(key);
        CryptographicOperations.ZeroMemory(key);
        throw new InvalidDataException("本机引擎确认密钥长度无效。");
    }

    internal static LocalEngineSeal Create(string directory, string path, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("本机引擎签章需要 Windows DPAPI。");
        byte[] key = RandomNumberGenerator.GetBytes(KeyLength);
        try
        {
            byte[] protectedKey = ProtectedData.Protect(key, SealEntropy, DataProtectionScope.CurrentUser);
            using var writes = SafeFiles.ProtectProjectWrites(directory);
            SafeFiles.WriteReplacement(path, output =>
            {
                token.ThrowIfCancellationRequested();
                output.Write(protectedKey);
                ((FileStream)output).Flush(flushToDisk: true);
            });
            return new(key);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    internal string Sign(JsonElement record, bool history) =>
        Prefix + Convert.ToHexStringLower(Compute(record, history));

    internal bool Verify(JsonElement record, string seal, bool history)
    {
        if (!seal.StartsWith(Prefix, StringComparison.Ordinal) || seal.Length != Prefix.Length + KeyLength * 2)
            return false;
        Span<byte> actual = stackalloc byte[KeyLength];
        return Convert.FromHexString(seal.AsSpan(Prefix.Length), actual, out _, out int written) == OperationStatus.Done &&
            written == KeyLength && CryptographicOperations.FixedTimeEquals(Compute(record, history), actual);
    }

    private byte[] Compute(JsonElement record, bool history)
    {
        var bytes = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(bytes))
            WriteCanonical(writer, record, skipSeal: true);
        return HMACSHA256.HashData(history ? historyKey : key, bytes.WrittenSpan);
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value, bool skipSeal = false)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
                {
                    if (skipSeal && property.NameEquals("confirmSeal")) continue;
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(historyKey);
    }
}
