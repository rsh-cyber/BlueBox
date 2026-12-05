namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadIllusionPp(DirectoryReader reader)
    {
        const int directoryOffset = 17;
        const int recordSize = 0x120;
        const int nameSize = 0x104;

        // Each header field and the entire directory start at the first mask byte.
        Span<byte> header = reader.Read(0, directoryOffset);
        Check(header.StartsWith("[PPVER]\0"u8));
        var version = header.Slice(8, 4);
        var method = header.Slice(12, 1);
        var countBytes = header.Slice(13, 4);
        UnmaskIllusionPp(version);
        UnmaskIllusionPp(method);
        UnmaskIllusionPp(countBytes);
        Check(unchecked((int)U32(version)) >= 0x6c && method[0] is 0 or 2);

        int count = Count(U32(countBytes));
        byte[] directory = reader.Read(directoryOffset, count * recordSize, 200000 * recordSize);
        UnmaskIllusionPp(directory);
        for (int i = 0; i < count; i++)
        {
            var record = directory.AsSpan(i * recordSize, recordSize);
            long size = U32(record[nameSize..]);
            long offset = U32(record[(nameSize + 4)..]);
            Check(offset < reader.Length);
            reader.Add(CString(record[..nameSize]), offset, size);
        }
    }

    private static void UnmaskIllusionPp(Span<byte> data)
    {
        Span<byte> key = stackalloc byte[] { 0xfa, 0x49, 0x7b, 0x1c, 0xf9, 0x4d, 0x83, 0x0a };
        ReadOnlySpan<byte> increment = [0x3a, 0xe3, 0x87, 0xc2, 0xbd, 0x1e, 0xa6, 0xfe];
        for (int i = 0; i < data.Length; i++)
        {
            int slot = i & 7;
            key[slot] = unchecked((byte)(key[slot] + increment[slot]));
            data[i] ^= key[slot];
        }
    }
}

