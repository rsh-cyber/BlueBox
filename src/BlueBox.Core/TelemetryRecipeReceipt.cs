using System.Security.Cryptography;

namespace BlueBox.Core;

internal static class TelemetryRecipeReceipt
{
    private const int MaxProtectedBytes = 1024;
    internal const int MaxReceiptLength = 4 * ((MaxProtectedBytes + 2) / 3);
    private static readonly byte[] Entropy = "BlueBox.Telemetry.LocalRecipeReceipt.v1"u8.ToArray();

    internal static string Create(ReadOnlySpan<byte> json)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidDataException("Recipe authorization requires Windows DPAPI.");
        try
        {
            byte[] protectedDigest = ProtectedData.Protect(SHA256.HashData(json), Entropy, DataProtectionScope.CurrentUser);
            if (protectedDigest.Length > MaxProtectedBytes) throw new InvalidDataException("Recipe authorization is invalid.");
            return Convert.ToBase64String(protectedDigest);
        }
        catch (CryptographicException)
        {
            throw new InvalidDataException("Recipe authorization could not be generated.");
        }
    }

    internal static bool Matches(string? receipt, ReadOnlySpan<byte> json)
    {
        if (!OperatingSystem.IsWindows() || receipt is not { Length: > 0 and <= MaxReceiptLength }) return false;
        Span<byte> buffer = stackalloc byte[MaxProtectedBytes];
        if (!Convert.TryFromBase64Chars(receipt, buffer, out int written) || written == 0) return false;
        try
        {
            byte[] actual = ProtectedData.Unprotect(buffer[..written], DataProtectionScope.CurrentUser, Entropy);
            return CryptographicOperations.FixedTimeEquals(actual, SHA256.HashData(json));
        }
        catch (CryptographicException) { return false; }
    }
}
