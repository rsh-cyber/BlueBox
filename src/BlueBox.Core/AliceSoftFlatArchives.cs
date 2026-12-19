using System.Text;

namespace BlueBox.Core;

// Format layout follows GARbro2 FlatOpener (MIT). See Licenses/garbro2.txt.
internal static partial class LegacyArchives
{
    private static void ReadFlatArchive(DirectoryReader reader)
    {
        var sections = new Dictionary<string, (long Start, long End)>(StringComparer.Ordinal);
        long position = 0;
        while (position < reader.Length)
        {
            var header = reader.Read(position, 8);
            string marker = Encoding.ASCII.GetString(header, 0, 4);
            long start = position + 8, end = start + U32(header.AsSpan(4));
            Check(end <= reader.Length && marker is "ELNA" or "FLAT" or "TMNL" or "MTLC" or "LIBL" or "TALT");
            Check(sections.TryAdd(marker, (start, end)));
            position = end;
        }
        Check(sections.ContainsKey("FLAT") && sections.ContainsKey("MTLC") && sections.ContainsKey("LIBL"));
        var library = sections["LIBL"];
        position = library.Start;
        int count = ReadCount(library.End);
        for (int i = 0; i < count; i++)
        {
            SkipAligned(ReadWord(library.End), library.End);
            uint type = ReadWord(library.End);
            long length = ReadWord(library.End), start = position;
            Check(length > 0);
            SkipAligned(length, library.End);
            AddLibraryEntry(i, type, start, length);
        }
        Check(position == library.End);

        if (sections.TryGetValue("TALT", out var alternative))
        {
            position = alternative.Start;
            int images = ReadCount(alternative.End);
            for (int i = 0; i < images; i++)
            {
                long length = ReadWord(alternative.End), start = position;
                Check(length >= 4 && length <= alternative.End - start && At(reader.Read(start, 4), "AJP"u8));
                SkipAligned(length, alternative.End);
                int aliases = ReadCount(alternative.End);
                for (int j = 0; j < aliases; j++)
                {
                    SkipAligned(ReadWord(alternative.End), alternative.End);
                    Check(position <= alternative.End - 16);
                    position += 16;
                }
                reader.Add($"TALT_{count + i:D3}.ajp", start, length, role: "image");
            }
            Check(position == alternative.End);
        }

        uint ReadWord(long end)
        {
            Check(position <= end - 4);
            uint value = reader.Dword(position);
            position += 4;
            return value;
        }

        int ReadCount(long end)
        {
            uint value = ReadWord(end);
            Check(value <= 1000);
            return (int)value;
        }

        void SkipAligned(long length, long end)
        {
            position = (position + length + 3) & ~3L;
            Check(position <= end);
        }

        void AddLibraryEntry(int index, uint type, long start, long length)
        {
            var prefix = reader.Read(start, (int)Math.Min(12, length));
            if (type == 5 && prefix.Length >= 6 && prefix[4] == 0x78 &&
                ((prefix[4] << 8) | prefix[5]) % 31 == 0)
            {
                int expanded = OutputLength(U32(prefix));
                Check(expanded > 0);
                reader.Add($"LIBL_{index:D3}.dat", start + 4, length - 4, Storage.Zlib, expanded);
                return;
            }

            string? image = FlatImageSuffix(prefix);
            if (type == 2 && image == null && prefix.Length >= 8 && FlatImageSuffix(prefix.AsSpan(4)) is { } padded)
            {
                image = padded;
                start += 4;
                length -= 4;
            }
            string extension = type == 2 ? image ?? ".img" : ".dat";
            reader.Add($"LIBL_{index:D3}{extension}", start, length, role: type == 2 ? "image" : "");
        }
    }

    private static string? FlatImageSuffix(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith("AJP"u8)) return ".ajp";
        if (header.StartsWith("QNT"u8)) return ".qnt";
        if (header.StartsWith("PMS"u8)) return ".pms";
        return header.Length >= 4 && header[0] == 0x89 && header[1..].StartsWith("PNG"u8) ? ".png" : null;
    }
}
