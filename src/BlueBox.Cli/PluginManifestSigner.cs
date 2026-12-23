using System.Security.Cryptography;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Cli;

internal static class PluginManifestSigner
{
    internal const string CatalogArgument = "--sign-plugin-catalog";
    internal const string PackageArgument = "--sign-plugin-package";
    private const int MaxCatalogBytes = 512 * 1024;

    internal static int RunCatalog(string[] args)
    {
        if (args.Length != 4)
        {
            Console.Error.WriteLine("Usage: --sign-plugin-catalog <unsigned-json> <private-key-file> <output-json>");
            return 1;
        }

        string failure = "Could not read the unsigned plugin catalog.";
        try
        {
            if (new FileInfo(args[1]).Length > MaxCatalogBytes)
                throw new InvalidDataException();
            var manifest = PluginCatalogManifest.Parse(File.ReadAllBytes(args[1]));

            failure = "Could not sign the plugin catalog. Check the catalog and the P-256 private key file.";
            var signed = manifest.Sign(File.ReadAllText(args[2]));

            failure = "Plugin catalog failed verification with the embedded public key.";
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(signed, DataJson.Options);
            if (json.Length > MaxCatalogBytes)
            {
                failure = "The signed plugin catalog exceeds 512 KiB.";
                throw new InvalidDataException();
            }
            var verified = PluginCatalogManifest.Parse(json);
            if (!verified.VerifySignature(AppUpdateService.PublicKeyPem))
                throw new CryptographicException();

            failure = "Could not create the signed plugin catalog.";
            string output = Path.GetFullPath(args[3]);
            using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(json);
            return 0;
        }
        catch (Exception error) when (error is IOException or ArgumentException or FormatException or
                                      CryptographicException or JsonException or UnauthorizedAccessException or
                                      InvalidDataException or InvalidOperationException)
        {
            Console.Error.WriteLine(failure);
            return 3;
        }
    }

    internal static int RunPackage(string[] args)
    {
        if (args.Length != 4)
        {
            Console.Error.WriteLine("Usage: --sign-plugin-package <unsigned-json> <private-key-file> <output-json>");
            return 1;
        }

        string failure = "Could not read the unsigned plugin package manifest.";
        try
        {
            if (new FileInfo(args[1]).Length > PluginPackageManifest.MaxManifestBytes)
                throw new InvalidDataException();
            var manifest = PluginPackageManifest.Parse(File.ReadAllBytes(args[1]));

            failure = "Could not sign the plugin package manifest. Check the manifest and the P-256 private key file.";
            var signed = manifest.Sign(File.ReadAllText(args[2]));

            failure = "Plugin package manifest failed verification with the embedded public key.";
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(signed, DataJson.Options);
            if (json.Length > PluginPackageManifest.MaxManifestBytes)
            {
                failure = "The signed plugin package manifest exceeds 256 KiB.";
                throw new InvalidDataException();
            }
            var verified = PluginPackageManifest.Parse(json);
            if (!verified.VerifySignature(AppUpdateService.PublicKeyPem))
                throw new CryptographicException();

            failure = "Could not create the signed plugin package manifest.";
            string output = Path.GetFullPath(args[3]);
            using var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            stream.Write(json);
            return 0;
        }
        catch (Exception error) when (error is IOException or ArgumentException or FormatException or
                                      CryptographicException or JsonException or UnauthorizedAccessException or
                                      InvalidDataException or InvalidOperationException)
        {
            Console.Error.WriteLine(failure);
            return 3;
        }
    }
}
