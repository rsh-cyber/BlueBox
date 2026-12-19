// Format reference: GARbro2 v2.0.0, ZeroNovel.ArchFormat, PlanTech.PacOpener and Tad.TadOpener (MIT).
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly UTF8Encoding StrictArchiveUtf8 = new(false, true);

    private static void ReadZeroNovelArch(DirectoryReader reader)
    {
        const int headerSize = 64, rowSize = 0x124;
        byte[] header = reader.Read(0, headerSize);
        Check(At(header, "ARCH"u8));
        int count = Count(U32(header.AsSpan(8)));
        long offset = U32(header.AsSpan(12)), end = offset + (long)count * rowSize;
        Check(offset >= headerSize && end <= reader.Length);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            byte[] row = reader.Read(offset + (long)i * rowSize, rowSize);
            string name = CatalogArchives.SafeName(CString(row.AsSpan(0, 0x104), encoding: StrictArchiveUtf8));
            long member = U32(row.AsSpan(0x104)), unpacked = U32(row.AsSpan(0x108));
            bool packed = row[0x120] == 1;
            long size = packed ? U32(row.AsSpan(0x10c)) : unpacked;
            Check(names.Add(name) && member >= headerSize && (member + size <= offset || member >= end) &&
                (!packed || size is > 0 and <= LegacyCompression.MaxOutput && unpacked is > 0 and <= LegacyCompression.MaxOutput));
            reader.Add(name, member, size, packed ? Storage.Zlib : Storage.Plain, expanded: packed ? (int)unpacked : 0);
        }
    }

    private static void ReadPlanTechPac(DirectoryReader reader)
    {
        var header = reader.Read(0, (int)Math.Min(reader.Length, 96));
        Check(header.Length >= 14 && U32(header) == 0 && At(header.AsSpan(8), "BM"u8));
        long size = U32(header.AsSpan(4));
        Check(size >= 14 && size == U32(header.AsSpan(10)) && size <= reader.Length - 8);
        Check(size == reader.Length - 8 || LegacyPictures.PlanTechPacHeader(header, reader.Length));
        reader.Add(reader.Stem + ".BMP", 8, size, role: "image");
    }

    private static bool TadHeader(ReadOnlySpan<byte> header)
    {
        int space = header.IndexOf((byte)' ');
        return space is >= 1 and <= 10 && space + 1 < header.Length && header[space + 1] == 'q' &&
            header[..space].IndexOfAnyExceptInRange((byte)'0', (byte)'9') < 0;
    }

    private static void ReadTad(DirectoryReader reader)
    {
        const int maxEntries = 9999;
        byte[] header = reader.Read(0, (int)Math.Min(reader.Length, (maxEntries + 1) * 12));
        int at = 0;
        uint count = Field();
        Check(count is > 0 and <= maxEntries);
        var sizes = new uint[count];
        long total = 0;
        for (int i = 0; i < sizes.Length; i++)
        {
            sizes[i] = Field();
            total += sizes[i];
        }
        Check(at + total == reader.Length);
        long offset = at;
        for (int i = 0; i < sizes.Length; i++)
        {
            uint size = sizes[i];
            var signature = reader.Read(offset, (int)Math.Min(size, 4));
            string extension = signature.Length == 4 && signature[0] == 0x89 && At(signature.AsSpan(1), "PNG"u8) ? ".png" :
                signature.Length == 4 && signature[0] == 0xff && signature[1] == 0xd8 && signature[2] == 0xff ? ".jpg" :
                At(signature, "BM"u8) ? ".bmp" : ".dat";
            reader.Add(FormattableString.Invariant($"{i:D4}{extension}"), offset, size, role: "image");
            offset += size;
        }

        uint Field()
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int start = at;
            long value = 0;
            while (at < header.Length && header[at] is >= (byte)'0' and <= (byte)'9')
            {
                Check(at - start < 10);
                value = 10 * value + header[at++] - '0';
            }
            Check(at > start && at <= header.Length - 2 && header[at] == ' ' && header[at + 1] == 'q' && value <= uint.MaxValue);
            at += 2;
            return (uint)value;
        }
    }
}
