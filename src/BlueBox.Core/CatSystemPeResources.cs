using System.Reflection.PortableExecutable;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    internal sealed record CatSystemPeResource(int Language, byte[] Data);

    internal static (List<CatSystemPeResource> Codes, List<CatSystemPeResource> Keys) ReadCatSystemPeResources(string path, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
        var headers = pe.PEHeaders;
        var directory = headers.PEHeader?.ResourceTableDirectory;
        if (directory == null || directory.Value.Size == 0) return ([], []);
        Check(directory.Value.Size >= 16);
        long position = MapPeResource(headers, directory.Value.RelativeVirtualAddress, directory.Value.Size);
        var reader = new DirectoryReader(file, token);
        Check(position <= file.Length && directory.Value.Size <= file.Length - position);
        // The PE resource section can also carry large images. Read bounded metadata and seek to the small key blobs.
        var table = reader.Read(position, Math.Min(directory.Value.Size, 1024 * 1024));
        var codes = ReadCatSystemPeResource(reader, headers, table, "DATA", "V_CODE2", 256);
        if (codes.Count == 0) return (codes, []);
        return (codes, ReadCatSystemPeResource(reader, headers, table, "KEY", "KEY_CODE", 56));
    }

    private static List<CatSystemPeResource> ReadCatSystemPeResource(DirectoryReader reader, PEHeaders headers, ReadOnlySpan<byte> table,
        string type, string name, int maximum)
    {
        var types = PeResourceRows(table, 0);
        var result = new List<CatSystemPeResource>();
        var knownLanguages = new HashSet<int>();
        for (int i = 0; i < types.Length; i += 8)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            uint typeIdentifier = U32(types[i..]);
            if ((typeIdentifier & 0x80000000) == 0 || !PeResourceName(table, typeIdentifier).Equals(type, StringComparison.Ordinal))
                continue;
            var names = PeResourceRows(table, PeResourceDirectoryOffset(U32(types[(i + 4)..])));
            for (int j = 0; j < names.Length; j += 8)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                uint identifier = U32(names[j..]);
                if ((identifier & 0x80000000) == 0 || !PeResourceName(table, identifier).Equals(name, StringComparison.Ordinal))
                    continue;
                var languages = PeResourceRows(table, PeResourceDirectoryOffset(U32(names[(j + 4)..])));
                Check(languages.Length is >= 8 and <= 32 * 8);
                for (int k = 0; k < languages.Length; k += 8)
                {
                    uint language = U32(languages[k..]);
                    uint leaf = U32(languages[(k + 4)..]);
                    Check(language <= ushort.MaxValue && leaf <= table.Length - 16L && knownLanguages.Add((int)language));
                    int address = checked((int)U32(table[(int)leaf..]));
                    int length = checked((int)U32(table[((int)leaf + 4)..]));
                    Check(length > 0 && length <= maximum);
                    long offset = MapPeResource(headers, address, length);
                    result.Add(new((int)language, reader.Read(offset, length, maximum)));
                }
            }
        }
        return result;
    }
}
