using System.Buffers.Binary;
using System.Globalization;
using System.Reflection.PortableExecutable;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    internal static bool IsWindowsResourceArchive(string tag) => tag is "EXE" or "EXE/NE";

    private static bool WindowsResourceCandidate(ScanFile file, ReadOnlySpan<byte> header, string tag)
    {
        if (header.Length < 64) return false;
        var signature = tag == "EXE" ? "PE\0\0"u8 : "NE"u8;
        uint offset = U32(header[60..]);
        if (offset < 64 || offset > file.Length - signature.Length) return false;
        if (offset <= header.Length - signature.Length)
            return header.Slice((int)offset, signature.Length).SequenceEqual(signature);
        try
        {
            using var input = File.OpenRead(file.Path);
            input.Position = offset;
            Span<byte> bytes = stackalloc byte[4];
            input.ReadExactly(bytes[..signature.Length]);
            return bytes[..signature.Length].SequenceEqual(signature);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void ReadPeResources(DirectoryReader reader)
    {
        using var file = File.OpenRead(reader.PathName);
        using var pe = new PEReader(file);
        PEHeaders headers;
        try { headers = pe.PEHeaders; }
        catch (BadImageFormatException e) { throw new InvalidDataException("无效的 Windows PE 文件头。", e); }
        var tableInfo = headers.PEHeader?.ResourceTableDirectory
            ?? throw new InvalidDataException("PE 文件没有资源目录。");
        Check(tableInfo.Size >= 16);
        long tableAt = MapPeResource(headers, tableInfo.RelativeVirtualAddress, tableInfo.Size);
        var table = reader.Read(tableAt, tableInfo.Size).AsSpan();
        var types = PeResourceRows(table, 0);
        for (int i = 0; i < types.Length; i += 8)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            uint identifier = U32(types[i..]), records = U32(types[(i + 4)..]);
            bool named = (identifier & 0x80000000) != 0;
            string? type = named ? PeResourceName(table, identifier) : identifier switch
            {
                2 => "RT_BITMAP",
                10 => "RT_RCDATA",
                _ => null,
            };
            if (type == null) continue;
            string suffix = type switch
            {
                "PNG" => ".PNG", "WAVE" => ".WAV", "MIDS" => ".MID",
                "SCR" => ".BIN", "RT_BITMAP" => ".BMP", "RT_RCDATA" => ".BIN",
                _ => "",
            };
            var names = PeResourceRows(table, PeResourceDirectoryOffset(records));
            for (int j = 0; j < names.Length; j += 8)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                uint key = U32(names[j..]);
                string name = PeResourceName(table, key);
                var languages = PeResourceRows(table, PeResourceDirectoryOffset(U32(names[(j + 4)..])));
                int language = PreferredPeResourceLanguage(languages);
                uint data = U32(languages[(language + 4)..]);
                Check(data <= table.Length - 16L);
                var leaf = table[(int)data..];
                int address = checked((int)U32(leaf));
                int length = checked((int)U32(leaf[4..]));
                long offset = MapPeResource(headers, address, length);
                reader.Add(type + "/" + name + suffix, offset, length, role: identifier == 2 ? "dib" : "");
            }
        }
    }

    private static int PeResourceDirectoryOffset(uint value)
    {
        Check((value & 0x80000000) != 0);
        return (int)(value & int.MaxValue);
    }

    private static ReadOnlySpan<byte> PeResourceRows(ReadOnlySpan<byte> table, int offset)
    {
        Check(offset >= 0 && offset <= table.Length - 16);
        int count = U16(table[(offset + 12)..]) + U16(table[(offset + 14)..]);
        int start = offset + 16;
        Check(count <= (table.Length - start) / 8);
        return table.Slice(start, count * 8);
    }

    private static string PeResourceName(ReadOnlySpan<byte> table, uint identifier)
    {
        if ((identifier & 0x80000000) == 0)
        {
            Check(identifier <= ushort.MaxValue);
            return identifier.ToString("D5", CultureInfo.InvariantCulture);
        }
        int at = (int)(identifier & int.MaxValue);
        Check(at <= table.Length - 2);
        int length = 2 * U16(table[at..]);
        Check(length is > 0 and <= 480 && length <= table.Length - at - 2);
        return Unicode.GetString(table.Slice(at + 2, length));
    }

    private static int PreferredPeResourceLanguage(ReadOnlySpan<byte> choices)
    {
        Check(choices.Length >= 8);
        int desired = CultureInfo.CurrentUICulture.LCID;
        int neutral = -1, fallback = -1;
        for (int i = 0; i < choices.Length; i += 8)
        {
            uint language = U32(choices[i..]);
            if (language == desired) return i;
            if (language == 0) neutral = i;
            else if (language == 0x0409) fallback = i;
        }
        return neutral >= 0 ? neutral : Math.Max(fallback, 0);
    }

    private static long MapPeResource(PEHeaders headers, int address, int length)
    {
        Check(address >= 0 && length >= 0);
        foreach (var section in headers.SectionHeaders)
        {
            long diff = (long)address - section.VirtualAddress;
            if (section.PointerToRawData >= 0 && diff >= 0 && diff < section.SizeOfRawData &&
                length <= section.SizeOfRawData - diff)
                return section.PointerToRawData + diff;
        }
        throw new InvalidDataException("PE 资源位置不在文件的节中。");
    }

    private static void ReadNeResources(DirectoryReader reader)
    {
        long ne = reader.Dword(60);
        Check(ne >= 64 && reader.Read(ne, 2).AsSpan().SequenceEqual("NE"u8));
        int start = reader.Word(ne + 36), names = reader.Word(ne + 38);
        Check(start >= 40 && names >= start + 4);
        var source = new SasCursor(reader.Read(ne + start, names - start));
        int shift = source.Word();
        Check(shift <= 24);
        while (true)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int typeCode = source.Word();
            if (typeCode == 0) break;
            int count = source.Word();
            _ = source.Dword();
            int type = typeCode & 0x7fff;
            string? name = (typeCode & 0x8000) == 0 ? null : type switch
            {
                1 => "RT_CURSOR", 2 => "RT_BITMAP", 3 => "RT_ICON", 4 => "RT_MENU",
                5 => "RT_DIALOG", 6 => "RT_STRING", 10 => "RT_DATA", 11 => "RT_MESSAGETABLE",
                _ => null,
            };
            name ??= "#" + type.ToString(CultureInfo.InvariantCulture);
            Check(count <= source.Remaining / 12);
            for (int i = 0; i < count; i++)
            {
                var item = source.Bytes(12);
                if (typeCode == 0x8010) continue;
                long position = (long)U16(item) << shift, length = (long)U16(item[2..]) << shift;
                int id = U16(item[6..]) & 0x7fff;
                Check(position >= ne + names);
                reader.Add(name + "/" + id.ToString("D5", CultureInfo.InvariantCulture), position, length);
            }
        }
    }

    private static IEnumerable<ResourceSlice> ReadPeResourceMembers(DirectoryReader reader, CancellationToken token)
    {
        for (int i = 0; i < reader.Rows.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var entry = reader.Rows[i];
            byte[]? png = null;
            int width = 0, height = 0;
            if (entry.Role == "dib")
            {
                try
                {
                    var bmp = WrapDib(reader.Read(entry.Offset, checked((int)entry.Length), LegacyCompression.MaxOutput));
                    width = BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(18));
                    height = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(bmp.AsSpan(22)));
                    Check(width > 0 && height > 0 && (long)width * height <= 16 * 1024 * 1024);
                    png = PgdPng.Encode(new() { Width = width, Height = height, Bgra = HgJpeg.Decode(bmp, width, height) }, token);
                }
                catch (Exception e) when (e is IOException or InvalidDataException or OverflowException)
                {
                    width = height = 0;
                }
            }
            yield return new(reader.PathName, entry.Name, entry.Offset, entry.Length, Decoder: "EXE")
            {
                ArchiveIndex = i, OriginalName = entry.Name, W = width, H = height, PreviewPng = png
            };
        }
    }
}
