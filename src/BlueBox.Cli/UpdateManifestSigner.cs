using System.Security.Cryptography;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Cli;

internal static class UpdateManifestSigner
{
    internal const string Argument = "--sign-update-manifest";
    private const int MaxManifestBytes = 512 * 1024;

    internal static int Run(string[] args)
    {
        if (args.Length != 4)
        {
            Console.Error.WriteLine("Usage: --sign-update-manifest <unsigned-json> <private-key-file> <output-json>");
            return 1;
        }

        string failure = "Could not read the unsigned release manifest.";
        try
        {
            if (new FileInfo(args[1]).Length > MaxManifestBytes)
                throw new InvalidDataException();
            var manifest = AppUpdateManifest.Parse(File.ReadAllBytes(args[1]));

            failure = "Could not sign the release manifest. Check the manifest and the P-256 private key file.";
            var signed = manifest.Sign(File.ReadAllText(args[2]));

            failure = "Release manifest failed verification with the embedded public key.";
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(signed, DataJson.Options);
            if (json.Length > MaxManifestBytes)
            {
                failure = "The signed release manifest exceeds 512 KiB.";
                throw new InvalidDataException();
            }
            var verified = AppUpdateManifest.Parse(json);
            if (!verified.VerifySignature(AppUpdateService.PublicKeyPem))
                throw new CryptographicException();

            failure = "A ZIP is missing or its exact byte length or SHA-256 does not match the release manifest.";
            string output = Path.GetFullPath(args[3]);
            string directory = Path.GetDirectoryName(output)!;
            if (verified.PatchPackage is not { } patch)
                throw new InvalidDataException();
            VerifyPackage(patch, directory);
            if (verified.FullPackage is { } full)
                VerifyPackage(full, directory);

            failure = "Could not create the signed release manifest.";
            using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(json);
            return 0;
        }
        catch (Exception error) when (error is IOException or ArgumentException or FormatException or
                                      CryptographicException or JsonException or UnauthorizedAccessException or
                                      InvalidDataException or InvalidOperationException)
        {
            // The diagnostics must never include PEM input or exception text.
            Console.Error.WriteLine(failure);
            return 3;
        }
    }

    private static void VerifyPackage(AppUpdatePackage package, string directory)
    {
        if (string.IsNullOrEmpty(package.FileName) || Path.GetFileName(package.FileName) != package.FileName ||
            !package.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        using var archive = File.OpenRead(Path.Combine(directory, package.FileName));
        if (archive.Length != package.Size ||
            !Convert.ToHexString(SHA256.HashData(archive)).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }
}
