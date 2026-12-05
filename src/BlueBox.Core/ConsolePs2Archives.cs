using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const string KidSectorArchive = "DAT/KID & MAGES PS2 DAT RAW";
    private const string ScxaArchive = "ARC/SCXA Pia Carrot e Youkoso 4 Xbox360";

    internal static bool IsConsolePs2Archive(string tag) => tag is "PAC/LZS-TIM2" or KidSectorArchive or "KLZ/KID PS2" or "DAT/LNK" or ScxaArchive;

    internal static string? ConsolePs2PayloadAlias(string tag) => tag switch
    {
        "PAC/LZS-TIM2" => "TIM2/PS2 compressed",
        "KLZ/KID PS2" => "KLZ/KID PS2 compressed TIM2",
        _ => null
    };

    private static bool ConsolePs2Candidate(ReadOnlySpan<byte> header, ScanFile file, string tag) => tag switch
    {
        KidSectorArchive => file.Length >= 0x8400 && 0x8000L + 2048L * U32(header) + 1024L * U32(header[4..]) <= file.Length,
        "KLZ/KID PS2" => header.Length >= 8 && U32Be(header) is >= 64 and <= 0x5000000,
        _ => true
    };

    private static void ReadConsolePs2Archive(DirectoryReader reader, string tag)
    {
        switch (tag)
        {
            case "PAC/LZS-TIM2": ReadPacLzsTim2(reader); break;
            case KidSectorArchive: ReadKidSectorArchive(reader); break;
            case "KLZ/KID PS2": ReadKidKlzArchive(reader); break;
            case "DAT/LNK": ReadKidLnk(reader); break;
            case ScxaArchive: ReadScxa(reader); break;
            default: throw new InvalidDataException("未支持的主机封包目录");
        }
    }

    private static void ReadPacLzsTim2(DirectoryReader reader)
    {
        var header = reader.Read(0, 13);
        Check((header[8] & 15) == 15 && header.AsSpan(9).SequenceEqual("TIM2"u8));
        var data = RestoreDigital(reader.Read(0, checked((int)reader.Length), LegacyCompression.MaxOutput), reader.Cancellation);
        Check(data.Length >= 64 && data.AsSpan().StartsWith("TIM2"u8));
        reader.Memory(reader.FileName, data);
    }

    private static void ReadKidSectorArchive(DirectoryReader reader)
    {
        const int headerSize = 0x8000, recordSize = 8, sectorSize = 2048, sizeUnit = 1024;
        var directory = reader.Read(0, headerSize);
        var regions = new List<(long Position, long Length)>();
        for (int i = 0; i < headerSize / recordSize; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * recordSize, recordSize);
            long position = headerSize + (long)sectorSize * U32(row), length = (long)sizeUnit * U32(row[4..]);
            Check(position <= reader.Length && length <= reader.Length - position);
            if (length == 0) continue;
            reader.Add(reader.Stem + i.ToString("D5", CultureInfo.InvariantCulture), position, length);
            regions.Add((position, length));
        }

        long previousEnd = headerSize;
        foreach (var entry in regions.Distinct().OrderBy(row => row.Position))
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(entry.Position >= previousEnd);
            previousEnd = entry.Position + entry.Length;
        }
        Check(regions.Count > 0 && reader.Length - previousEnd < sectorSize);
    }

    private static void ReadKidKlzArchive(DirectoryReader reader)
    {
        Check(U32Be(reader.Read(0, 4)) is >= 64 and <= 0x5000000);
        var packed = reader.Read(0, checked((int)reader.Length), LegacyCompression.MaxOutput);
        var data = LegacyPictures.ExpandKidKlz(packed, reader.Cancellation);
        int cursor = 0;
        while (cursor <= data.Length - 16)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var entry = data.AsSpan(cursor);
            if (!entry.StartsWith("TIM2"u8))
            {
                cursor += 16;
                continue;
            }
            Check(entry.Length >= 64);
            long length = 16 + (long)U32(entry[16..]);
            Check(length >= 64 && length <= entry.Length);
            string name = reader.Stem + "_" + reader.Rows.Count.ToString("D2", CultureInfo.InvariantCulture) + ".tm2";
            reader.Memory(name, entry[..(int)length].ToArray());
            cursor += (int)length;
        }
        // A single TIM2 is handled by the existing direct image reader.
        Check(reader.Rows.Count >= 2);
    }

    private static void ReadScxa(DirectoryReader reader)
    {
        const int headerSize = 12;
        int count = Count(reader.Dword(8));
        long payloadStart = reader.Dword(4);
        var pointers = reader.Read(headerSize, 4 * count);
        long nameBase = headerSize + pointers.Length;
        Check(payloadStart >= nameBase && payloadStart <= reader.Length);
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            long headerAt = nameBase + U32(pointers.AsSpan(4 * i));
            Check(headerAt <= payloadStart - 9);
            var entry = reader.Read(headerAt, 8);
            long nameAt = headerAt + 8;
            var rawName = reader.Read(nameAt, (int)Math.Min(1025, payloadStart - nameAt));
            string name = CString(rawName, true, Encoding.ASCII);
            reader.Add(name, payloadStart + U32(entry), U32(entry.AsSpan(4)));
        }
    }

    private static void ReadKidLnk(DirectoryReader reader)
    {
        const int headerSize = 16, recordSize = 32;
        int count = Count(reader.Dword(4));
        var directory = reader.Read(headerSize, recordSize * count);
        long payloadStart = headerSize + directory.Length;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * recordSize, recordSize);
            uint flags = U32(row[4..]);
            long offset = payloadStart + U32(row), length = flags >> 1;
            Check(offset <= reader.Length && length <= reader.Length - offset);
            var prefix = reader.Read(offset, (int)Math.Min(4, length)).AsSpan();
            bool codec = prefix.StartsWith("CPS\0"u8) || (flags & 1) != 0 && prefix.StartsWith("lnd\0"u8);
            reader.Add(CString(row[8..]), offset, length, codec ? Storage.KidLnk : Storage.Plain);
        }
    }

    private static byte[] RestoreKidLnk(byte[] data, CancellationToken token)
    {
        if (data.AsSpan().StartsWith("lnd\0"u8))
        {
            Check(data.Length >= 16);
            data = ReadKidLnd(data.AsSpan(16), OutputLength(U32(data.AsSpan(8))), token);
        }
        return data.AsSpan().StartsWith("CPS\0"u8) ? RestoreKidCps(data, token) : data;
    }

    private static byte[] RestoreKidCps(byte[] data, CancellationToken token)
    {
        Check(data.Length >= 24 && data.Length % 4 == 0 && U32(data.AsSpan(4)) == data.Length);
        int method = U16(data.AsSpan(10)), size = OutputLength(U32(data.AsSpan(12)));
        uint keyAt = unchecked(U32(data.AsSpan(data.Length - 4)) - 0x07534682u);
        Check(keyAt % 4 == 0 && keyAt < data.Length - 4);
        if (keyAt != 0)
        {
            uint key = unchecked(U32(data.AsSpan((int)keyAt)) + keyAt + 0x03786425u);
            for (int i = 16; i < data.Length - 4; i += 4)
            {
                if ((i & 0xffff) == 16) token.ThrowIfCancellationRequested();
                if (i != keyAt)
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i), unchecked(U32(data.AsSpan(i)) - key - (uint)data.Length));
                key = unchecked(1103515245u * key + 39686);
            }
        }
        var body = data.AsSpan(20, data.Length - 24);
        if ((method & 1) != 0) return ReadKidLnd(body, size, token);
        Check((method & 2) == 0 && size <= body.Length);
        return body[..size].ToArray();
    }

    private static byte[] ReadKidLnd(ReadOnlySpan<byte> data, int size, CancellationToken token)
    {
        byte[] output = new byte[size];
        int cursor = 0, written = 0;
        while (written < size)
        {
            token.ThrowIfCancellationRequested();
            Check(cursor < data.Length);
            int command = data[cursor++];
            switch (command >> 6)
            {
                case 0:
                {
                    int count = Math.Min((command & 31) + 1 + KidLndExtra(data, ref cursor, command), size - written);
                    Check(count <= data.Length - cursor);
                    data.Slice(cursor, count).CopyTo(output.AsSpan(written));
                    cursor += count;
                    written += count;
                    break;
                }
                case 1:
                {
                    int length = Math.Min((command & 63) + 2, size - written);
                    Check(cursor < data.Length);
                    int repeats = data[cursor++];
                    Check(length <= data.Length - cursor);
                    data.Slice(cursor, length).CopyTo(output.AsSpan(written));
                    cursor += length;
                    written += length;
                    CopyPast(length, repeats * length);
                    break;
                }
                case 2:
                    Check(cursor < data.Length);
                    CopyPast(((command & 3) << 8) + data[cursor++] + 1, ((command >> 2) & 15) + 2);
                    break;
                case 3:
                {
                    int count = Math.Min((command & 31) + 2 + KidLndExtra(data, ref cursor, command), size - written);
                    Check(cursor < data.Length);
                    output.AsSpan(written, count).Fill(data[cursor++]);
                    written += count;
                    break;
                }
            }
        }
        return output;

        void CopyPast(int distance, int count)
        {
            Check(distance <= written);
            int stop = written + Math.Min(count, size - written);
            for (; written < stop; written++) output[written] = output[written - distance];
        }
    }

    private static int KidLndExtra(ReadOnlySpan<byte> data, ref int cursor, int command)
    {
        if ((command & 32) == 0) return 0;
        Check(cursor < data.Length);
        return data[cursor++] << 5;
    }
}
