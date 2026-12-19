namespace BlueBox.Core;

// Format layout follows GARbro2 HipArchiveOpener (MIT). See Licenses/garbro2.txt.
internal static partial class LegacyArchives
{
    private static void ReadHipArchive(DirectoryReader reader)
    {
        var header = reader.Read(0, 24);
        Check(At(header, "hip\0"u8));
        long first = U32(header.AsSpan(12)), second = U32(header.AsSpan(16));
        Check(first != 0 || second != 0);
        Check((first == 0 || first >= 24 && first <= reader.Length - 4) &&
            (second == 0 || second >= 24 && second <= reader.Length - 4) &&
            (first == 0 || second == 0 || second >= first + 4));

        if (first != 0) Add(first, second == 0 ? reader.Length : second);
        if (second != 0) Add(second, reader.Length);

        void Add(long start, long end)
        {
            var magic = reader.Read(start, 4);
            string suffix = At(magic, "hiz\0"u8) ? ".hiz" : At(magic, "anm\0"u8) ? ".anm" :
                At(magic, "hip\0"u8) ? ".hip" : ".dat";
            reader.Add($"{reader.Stem}_{reader.Rows.Count:D2}{suffix}", start, end - start,
                role: suffix == ".hiz" ? "image" : "");
        }
    }
}
