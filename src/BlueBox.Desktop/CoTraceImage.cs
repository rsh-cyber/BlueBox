using System.IO;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueBox.Core;

namespace BlueBox.Desktop;

internal sealed class CoTraceImage
{
    private readonly string directory;
    private readonly Dictionary<CoTraceArch, byte[]> hashes = [];

    internal CoTraceImage(string directory)
    {
        this.directory = CoWorkerImage.LocalPath(directory);
        foreach (var arch in Enum.GetValues<CoTraceArch>())
            hashes.Add(arch, SHA256.HashData(ReadVerified(arch)));
    }

    internal static string Name(CoTraceArch arch) => $"BlueBox.CoTrace.{arch.ToString().ToLowerInvariant()}.exe";

    internal byte[] OpenPinned(CoTraceArch arch)
    {
        byte[] bytes = ReadVerified(arch);
        if (!hashes[arch].AsSpan().SequenceEqual(SHA256.HashData(bytes))) throw Invalid();
        return bytes;
    }

    private static InvalidDataException Invalid() => new("invalid-trace-image");

    private byte[] ReadFile(string name, int min, int max)
    {
        using var file = File.OpenRead(CoWorkerImage.LocalPath(Path.Combine(directory, name)));
        if (file.Length < min || file.Length > max) throw Invalid();
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private byte[] ReadVerified(CoTraceArch arch)
    {
        try
        {
            byte[] manifest = ReadFile("source.json", 2, 16384);
            using var doc = JsonDocument.Parse(manifest.AsMemory(manifest.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0),
                new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 4 });
            string machine = arch.ToString().ToLowerInvariant();
            var entry = doc.RootElement.GetProperty(machine);
            if (doc.RootElement.EnumerateObject().Count() != 2 || entry.EnumerateObject().Count() != 5 ||
                entry.GetProperty("machine").GetString() != machine || entry.GetProperty("fileName").GetString() != Name(arch)) throw Invalid();
            var image = ReadFile(Name(arch), 4096, 2097152);
            if (entry.GetProperty("bytes").GetInt32() != image.Length ||
                !Convert.ToHexString(SHA256.HashData(image)).Equals(entry.GetProperty("binarySha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw Invalid();

            using var pe = new PEReader(new MemoryStream(image, writable: false));
            var h = pe.PEHeaders;
            bool x86 = arch == CoTraceArch.X86;
            if (!h.IsExe || h.IsDll || h.CorHeader != null || h.PEHeader is not { } header ||
                h.CoffHeader.Machine != (x86 ? Machine.I386 : Machine.Amd64) ||
                header.Magic != (x86 ? PEMagic.PE32 : PEMagic.PE32Plus) ||
                header.CorHeaderTableDirectory.Size != 0 || header.DelayImportTableDirectory.Size != 0 ||
                header.DelayImportTableDirectory.RelativeVirtualAddress != 0) throw Invalid();
            var actual = Imports(pe, header.ImportTableDirectory);
            var declared = entry.GetProperty("dependencies");
            if (actual.Count != declared.GetArrayLength() ||
                !actual.SetEquals(declared.EnumerateArray().Select(x => x.GetString() ?? throw Invalid()))) throw Invalid();
            return image;
        }
        catch (Exception e) when (e is JsonException or BadImageFormatException or InvalidOperationException
            or KeyNotFoundException or ArgumentException or FormatException or IOException) { throw Invalid(); }
    }

    private static HashSet<string> Imports(PEReader pe, DirectoryEntry imports)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (imports.RelativeVirtualAddress <= 0 || imports.Size < 40) throw Invalid();
        var table = pe.GetSectionData(imports.RelativeVirtualAddress).GetReader(0, imports.Size);
        while (table.RemainingBytes >= 20)
        {
            uint fields = table.ReadUInt32() | table.ReadUInt32() | table.ReadUInt32();
            int rva = table.ReadInt32();
            fields |= table.ReadUInt32();
            if (rva == 0 && fields == 0 && found.Contains("kernel32.dll")) return found;
            if (rva <= 0 || found.Count == 3) throw Invalid();
            var name = pe.GetSectionData(rva).GetReader();
            var text = new StringBuilder();
            while (true)
            {
                byte b = name.ReadByte();
                if (b == 0) break;
                if (b > 127 || text.Length >= 16) throw Invalid();
                text.Append((char)b);
            }
            string dll = text.ToString().ToLowerInvariant();
            if (dll is not ("kernel32.dll" or "advapi32.dll" or "user32.dll") || !found.Add(dll)) throw Invalid();
        }
        throw Invalid();
    }
}
