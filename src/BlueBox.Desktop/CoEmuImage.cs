using System.IO;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Desktop;

internal sealed class CoEmuImage
{
    internal const string Name = "BlueBox.CoEmu.exe";
    internal const int MaxImageBytes = 2 << 20;
    private static readonly string[] LicenseNames = ["LICENSE", "COPYING", "COPYING.LGPL2", "COPYING_GLIB",
        "COPYING.LIB", "QEMU-LICENSE", "AUTHORS.TXT", "CREDITS.TXT", "THIRD_PARTY_NOTICES.txt"];
    private readonly string directory;
    private readonly byte[] hash;

    internal CoEmuImage(string directory)
    {
        this.directory = CoWorkerImage.LocalPath(directory);
        hash = SHA256.HashData(ReadVerified());
    }

    internal byte[] OpenPinned()
    {
        byte[] image = ReadVerified();
        if (!hash.AsSpan().SequenceEqual(SHA256.HashData(image))) throw Invalid();
        return image;
    }

    private static InvalidDataException Invalid() => new("component-unavailable");

    private FileStream Open(string relative)
    {
        string path = CoWorkerImage.LocalPath(Path.Combine(directory, relative));
        var stream = File.OpenRead(path);
        try
        {
            CoEmuStep.CheckPath(stream, path);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private byte[] ReadFile(string name, int min, int max)
    {
        using var file = Open(name);
        if (file.Length < min || file.Length > max) throw Invalid();
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static bool IsSha256(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);

    private byte[] ReadVerified()
    {
        try
        {
            byte[] manifest = ReadFile("source.json", 2, 16384);
            using var doc = JsonDocument.Parse(manifest.AsMemory(manifest.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0),
                new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 4 });
            var receipt = doc.RootElement;
            if (receipt.EnumerateObject().Count() != 10 || receipt.GetProperty("fileName").GetString() != Name ||
                receipt.GetProperty("machine").GetString() != "x64" || receipt.GetProperty("license").GetString() != "GPL-2.0-only" ||
                receipt.GetProperty("unicornVersion").GetString() != "2.1.4" ||
                receipt.GetProperty("controlFlowGuard").ValueKind != JsonValueKind.False ||
                !IsSha256(receipt.GetProperty("binarySha256").GetString()) ||
                !IsSha256(receipt.GetProperty("unicornSourceSha256").GetString()) ||
                !IsSha256(receipt.GetProperty("unicornLibrarySha256").GetString())) throw Invalid();
            var dependencies = receipt.GetProperty("dependencies");
            if (dependencies.GetArrayLength() != 1 || dependencies[0].GetString() != "kernel32.dll") throw Invalid();

            byte[] image = ReadFile(Name, 4096, MaxImageBytes);
            if (receipt.GetProperty("bytes").GetInt64() != image.Length ||
                !Convert.ToHexString(SHA256.HashData(image)).Equals(receipt.GetProperty("binarySha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw Invalid();
            byte[]? license = null, copying = null;
            foreach (string name in LicenseNames)
            {
                using var file = Open(Path.Combine("licenses", name));
                if (file.Length == 0 || file.Length > MaxImageBytes) throw Invalid();
                if (name == "LICENSE") license = SHA256.HashData(file);
                if (name == "COPYING") copying = SHA256.HashData(file);
            }
            if (license == null || copying == null || !license.AsSpan().SequenceEqual(copying)) throw Invalid();
            CheckPe(image);
            return image;
        }
        catch (Exception e) when (e is JsonException or BadImageFormatException or InvalidOperationException or
            KeyNotFoundException or ArgumentException or FormatException or IOException or InvalidDataException or UnauthorizedAccessException or OverflowException)
        {
            throw Invalid();
        }
    }

    private static void CheckPe(byte[] image)
    {
        using var pe = new PEReader(new MemoryStream(image, writable: false));
        var headers = pe.PEHeaders;
        if (!headers.IsExe || headers.IsDll || headers.CoffHeader.Machine != Machine.Amd64 || headers.CorHeader != null ||
            headers.PEHeader is not { Magic: PEMagic.PE32Plus } optional ||
            optional.CorHeaderTableDirectory.Size != 0 || optional.CorHeaderTableDirectory.RelativeVirtualAddress != 0 ||
            optional.DelayImportTableDirectory.Size != 0 || optional.DelayImportTableDirectory.RelativeVirtualAddress != 0 ||
            ((ushort)optional.DllCharacteristics & 0x4000) != 0) throw Invalid();

        var imports = optional.ImportTableDirectory;
        if (imports.RelativeVirtualAddress <= 0 || imports.Size < 40) throw Invalid();
        var table = pe.GetSectionData(imports.RelativeVirtualAddress).GetReader(0, imports.Size);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (table.RemainingBytes >= 20)
        {
            uint fields = table.ReadUInt32() | table.ReadUInt32() | table.ReadUInt32();
            int rva = table.ReadInt32();
            fields |= table.ReadUInt32();
            if (rva == 0 && fields == 0 && found.SetEquals(["kernel32.dll"])) return;
            if (rva <= 0 || found.Count != 0) throw Invalid();
            var name = pe.GetSectionData(rva).GetReader();
            var text = new StringBuilder();
            while (true)
            {
                byte b = name.ReadByte();
                if (b == 0) break;
                if (b > 127 || text.Length >= 16) throw Invalid();
                text.Append((char)b);
            }
            if (!text.ToString().Equals("kernel32.dll", StringComparison.OrdinalIgnoreCase) || !found.Add(text.ToString()))
                throw Invalid();
        }
        throw Invalid();
    }
}
