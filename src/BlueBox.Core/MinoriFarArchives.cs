namespace BlueBox.Core;

// Format layout follows GARbro2 FarOpener (MIT). See Licenses/garbro2.txt.
internal static partial class LegacyArchives
{
    private static void ReadMinoriFar(DirectoryReader reader)
    {
        const int sectorSize = 2048;
        var header = reader.Read(0, 16);
        Check(At(header, "FaV2"u8));
        int count = Count((long)U32(header.AsSpan(4)) - 2);
        long directoryEnd = 16 + 8L * count;
        Check(directoryEnd <= reader.Length);

        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = reader.Read(16 + 8L * i, 8);
            long offset = U32(row) * (long)sectorSize;
            long size = U32(row.AsSpan(4)) * (long)sectorSize;
            if (size == 0) continue;
            Check(offset >= directoryEnd && offset <= reader.Length - size);

            if (At(reader.Read(offset, 4), "LZSS"u8))
            {
                long length = reader.Dword(offset + 8);
                Check(length > 0 && length <= size - 12);
                offset += 12;
                size = length;
            }
            reader.Add($"{reader.Stem}{i:D5}.bip", offset, size);
        }
    }
}
