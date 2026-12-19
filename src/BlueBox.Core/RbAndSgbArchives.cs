// Format reference: GARbro2 v2.0.0, GameRes.Formats.RbPack and GameRes.Formats.SgbPack (MIT).
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly byte[] RbZipKey = Convert.FromHexString("00080E09143C42464809149A30A954E1");
    private static readonly byte[] SgbZipKey = Convert.FromHexString("4809149A30A954E100080E09143C4246");
    private static readonly byte[] PakMemberKey = Convert.FromHexString("000E081E183712004887460B9C68A84B");
    private static readonly byte[] RbZipHeader = Convert.FromHexString("504B030414000000");
    private static readonly byte[] SgbZipHeader = Convert.FromHexString("504B030420000000");
    private static readonly Encoding PakZipEncoding = Encoding.GetEncoding(437);
    private const int PakZipPrefixSize = 8;
    private const int MaxPakZipDirectory = 16 * 1024 * 1024;
    private const int RbSupplementalZlib = 1;

    private static void ReadRbPack(DirectoryReader reader)
    {
        byte[] header = reader.Read(0, 16);
        Check(At(header, "BKNPAK"u8));
        long supplemental = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(8));
        Check(supplemental >= 0 && supplemental <= reader.Length - 20);
        supplemental += 16;

        long cursor = 16;
        int nameLength = reader.Byte(cursor++);
        if (nameLength == 1) nameLength = reader.Byte(cursor++);
        cursor += nameLength;
        var fields = reader.Read(cursor, 5);
        uint version = U32(fields);
        int digestLength = fields[4];
        Check(digestLength == 16);
        byte[] digest = reader.Read(cursor + 5, digestLength);
        Check(VerifyRbPackDigest(version, 0x9dd, digest) || VerifyRbPackDigest(version, 0x1484, digest));
        cursor += 5 + digestLength;

        long zipLength = BinaryPrimitives.ReadInt64LittleEndian(reader.Read(cursor, 8));
        cursor += 8;
        Check(zipLength >= PakZipPrefixSize && zipLength - PakZipPrefixSize <= supplemental - cursor);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (zipLength != PakZipPrefixSize)
            ReadPakZipDirectory(reader, cursor, zipLength, rbPack: true, names);

        uint count = reader.Dword(supplemental);
        Check(count <= 200000 - reader.Rows.Count && count * 18L <= reader.Length - supplemental - 4);
        cursor = supplemental + 4;
        var extra = new List<(string Name, int Stored, int Expanded)>((int)count);
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            int size = ReadRbPackStringLength(reader, ref cursor);
            byte[] nameBytes = reader.Read(cursor, size);
            SubtractPakKey(nameBytes, PakMemberKey, cursor, reader.Cancellation);
            string name = CatalogArchives.SafeName(StrictArchiveUtf8.GetString(nameBytes));
            Check(names.Add(name));
            cursor += size;
            byte[] lengths = reader.Read(cursor, 16);
            long stored = BinaryPrimitives.ReadInt64LittleEndian(lengths);
            long expanded = BinaryPrimitives.ReadInt64LittleEndian(lengths.AsSpan(8));
            Check(stored is >= 0 and <= LegacyCompression.MaxOutput && expanded is >= 0 and <= LegacyCompression.MaxOutput &&
                (stored == expanded || stored > 0 && expanded > 0));
            extra.Add((name, (int)stored, (int)expanded));
            cursor += 16;
        }
        foreach (var item in extra)
        {
            reader.Add(item.Name, cursor, item.Stored, Storage.RbPackMember,
                expanded: item.Expanded, channels: -1, bits: item.Stored == item.Expanded ? 0 : RbSupplementalZlib);
            cursor += item.Stored;
        }
        Check(reader.Rows.Count > 0);
    }

    private static bool VerifyRbPackDigest(uint version, uint delta, ReadOnlySpan<byte> digest)
    {
        Span<byte> input = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(input, unchecked(version + delta));
        Span<byte> hash = stackalloc byte[16];
        MD5.HashData(input, hash);
        return digest.SequenceEqual(hash);
    }

    private static int ReadRbPackStringLength(DirectoryReader reader, ref long cursor)
    {
        uint value = 0;
        for (int shift = 0; shift < 35; shift += 7)
        {
            uint next = (uint)reader.Byte(cursor++);
            if (shift == 28) Check(next <= 7);
            value |= (next & 0x7f) << shift;
            if ((next & 0x80) != 0) continue;
            Check(value is > 0 and <= 1024);
            return (int)value;
        }
        throw new InvalidDataException("RBPACK 文件名长度编码无效。");
    }

    private static void ReadSgbPack(DirectoryReader reader)
    {
        Check(At(reader.Read(0, PakZipPrefixSize), "SGBDAT"u8));
        ReadPakZipDirectory(reader, PakZipPrefixSize, reader.Length, rbPack: false, new(StringComparer.OrdinalIgnoreCase));
        Check(reader.Rows.Count > 0);
    }

    private readonly record struct PakZipCentral(long Offset, int Size, int Count);

    private static void ReadPakZipDirectory(DirectoryReader reader, long storage, long length, bool rbPack, HashSet<string> names)
    {
        byte[] zipKey = rbPack ? RbZipKey : SgbZipKey;
        byte[] prefix = rbPack ? RbZipHeader : SgbZipHeader;
        var index = FindCentralDirectory();
        byte[] directory = ReadZip(index.Offset, index.Size);
        int cursor = 0;
        for (int i = 0; i < index.Count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(cursor <= directory.Length - 46);
            var header = directory.AsSpan(cursor, 46);
            Check(At(header, "PK\x01\x02"u8));
            int flags = U16(header[8..]), method = U16(header[10..]);
            int nameLength = U16(header[28..]), extraLength = U16(header[30..]), commentLength = U16(header[32..]);
            int end = cursor + 46 + nameLength + extraLength + commentLength;
            Check(end <= directory.Length && nameLength is > 0 and <= 4096 && (flags & 0x2041) == 0 &&
                (U32(header[38..]) >> 28) != 0xa && method is 0 or 8 or 12);
            var rawName = directory.AsSpan(cursor + 46, nameLength);
            var extra = directory.AsSpan(cursor + 46 + nameLength, extraLength);
            int disk = U16(header[34..]);
            Check(disk == 0 || disk == ushort.MaxValue);
            long packed = U32(header[20..]), unpacked = U32(header[24..]), localOffset = U32(header[42..]);
            ReadZip64Entry(extra, ref packed, ref unpacked, ref localOffset, disk);
            Check(packed is >= 0 and <= LegacyCompression.MaxOutput && unpacked is >= 0 and <= LegacyCompression.MaxOutput &&
                (method != 0 || packed == unpacked) && localOffset >= 0 && localOffset <= index.Offset - 30);
            string name = ((flags & 0x800) != 0 ? StrictArchiveUtf8 : PakZipEncoding).GetString(rawName);
            byte[] local = ReadZip(localOffset, 30);
            Check(At(local, "PK\x03\x04"u8) && U16(local.AsSpan(8)) == method &&
                U16(local.AsSpan(26)) == nameLength);
            long dataOffset = localOffset + 30 + nameLength + U16(local.AsSpan(28));
            Check(dataOffset <= index.Offset && packed <= index.Offset - dataOffset &&
                ReadZip(localOffset + 30, nameLength).AsSpan().SequenceEqual(rawName));
            cursor = end;
            if (name.EndsWith('/') || name.EndsWith('\\'))
            {
                Check(unpacked == 0 && CatalogArchives.SafeName(name[..^1]).Length > 0);
                continue;
            }
            name = CatalogArchives.SafeName(name);
            Check(names.Add(name));
            long physical = storage + dataOffset - PakZipPrefixSize;
            int phase = (int)((rbPack ? physical : dataOffset - PakZipPrefixSize) % zipKey.Length);
            bool primary = rbPack && IsRbPackPrimary(name);
            reader.Add(name, physical, packed, rbPack ? Storage.RbPackMember : Storage.SgbPackMember,
                expanded: (int)unpacked, key: primary ? (byte)1 : (byte)0, channels: phase, bits: method,
                mask: header.Slice(16, 4).ToArray());
        }
        Check(cursor == directory.Length);

        PakZipCentral FindCentralDirectory()
        {
            const int minEndSize = 22;
            Check(length >= minEndSize);
            int read = (int)Math.Min(length, minEndSize + ushort.MaxValue);
            long tailAt = length - read;
            var tail = ReadZip(tailAt, read).AsSpan();
            int end = tail.Length - minEndSize;
            for (; end >= 0; end--)
                if (At(tail[end..], "PK\x05\x06"u8) && U16(tail[(end + 20)..]) == tail.Length - end - minEndSize)
                    break;
            Check(end >= 0);
            var footer = tail[end..];
            Check(U32(footer[4..]) == 0 && U16(footer[8..]) == U16(footer[10..]));
            long count = U16(footer[10..]), size = U32(footer[12..]), offset = U32(footer[16..]);
            long directoryEnd = tailAt + end;
            if (count == ushort.MaxValue || size == uint.MaxValue || offset == uint.MaxValue)
            {
                long locatorAt = directoryEnd - 20;
                byte[] locator = ReadZip(locatorAt, 20);
                Check(At(locator, "PK\x06\x07"u8) && U32(locator.AsSpan(4)) == 0 && U32(locator.AsSpan(16)) == 1);
                directoryEnd = BinaryPrimitives.ReadInt64LittleEndian(locator.AsSpan(8));
                var extended = ReadZip(directoryEnd, 56).AsSpan();
                long recordSize = BinaryPrimitives.ReadInt64LittleEndian(extended[4..]);
                Check(At(extended, "PK\x06\x06"u8) && recordSize >= 44 &&
                    recordSize == locatorAt - directoryEnd - 12 &&
                    BinaryPrimitives.ReadInt64LittleEndian(extended[16..]) == 0 &&
                    BinaryPrimitives.ReadInt64LittleEndian(extended[24..]) == BinaryPrimitives.ReadInt64LittleEndian(extended[32..]));
                count = BinaryPrimitives.ReadInt64LittleEndian(extended[32..]);
                size = BinaryPrimitives.ReadInt64LittleEndian(extended[40..]);
                offset = BinaryPrimitives.ReadInt64LittleEndian(extended[48..]);
            }
            Check(count is >= 0 and <= 200000 && size >= count * 46 && size <= MaxPakZipDirectory &&
                offset >= 0 && offset <= directoryEnd && size == directoryEnd - offset);
            return new(offset, (int)size, (int)count);
        }

        byte[] ReadZip(long offset, int size)
        {
            Check(offset >= 0 && offset <= length && size >= 0 && size <= length - offset);
            int restored = (int)Math.Clamp(PakZipPrefixSize - offset, 0, size);
            long relative = Math.Max(0, offset - PakZipPrefixSize);
            byte[] data = reader.Read(storage + relative, size - restored, MaxPakZipDirectory);
            SubtractPakKey(data, zipKey, rbPack ? storage + relative : relative, reader.Cancellation);
            if (restored == 0) return data;
            byte[] full = new byte[size];
            prefix.AsSpan((int)offset, restored).CopyTo(full);
            data.CopyTo(full, restored);
            return full;
        }
    }

    private static void ReadZip64Entry(ReadOnlySpan<byte> extra, ref long packed, ref long unpacked, ref long offset, int disk)
    {
        if (packed != uint.MaxValue && unpacked != uint.MaxValue && offset != uint.MaxValue && disk == 0) return;
        while (extra.Length >= 4)
        {
            int kind = U16(extra), size = U16(extra[2..]);
            Check(size <= extra.Length - 4);
            if (kind == 1)
            {
                var data = extra.Slice(4, size);
                if (unpacked == uint.MaxValue) unpacked = Long(ref data);
                if (packed == uint.MaxValue) packed = Long(ref data);
                if (offset == uint.MaxValue) offset = Long(ref data);
                Check(disk == 0 || data.Length >= 4 && U32(data) == 0);
                return;
            }
            extra = extra[(4 + size)..];
        }
        throw new InvalidDataException("ZIP64 索引缺少展开的偏移或长度。");

        static long Long(ref ReadOnlySpan<byte> data)
        {
            Check(data.Length >= 8);
            long value = BinaryPrimitives.ReadInt64LittleEndian(data);
            data = data[8..];
            return value;
        }
    }

    private static bool IsRbPackPrimary(string name) => Path.GetExtension(name).ToLowerInvariant() is
        ".cg" or ".cgh" or ".dlp_d" or ".exe" or ".dll" or ".dlp" or ".webm";

    private static byte[] RestoreRbPackMember(DirectoryReader reader, Entry entry, CancellationToken token) =>
        RestorePakMember(reader, entry, RbZipKey, token);

    private static byte[] RestoreSgbPackMember(DirectoryReader reader, Entry entry, CancellationToken token) =>
        RestorePakMember(reader, entry, SgbZipKey, token);

    private static byte[] RestorePakMember(DirectoryReader reader, Entry entry, byte[] zipKey, CancellationToken token)
    {
        byte[] data = reader.Read(entry.Offset, (int)entry.Length, LegacyCompression.MaxOutput);
        if (entry.Channels >= 0) SubtractPakKey(data, zipKey, entry.Channels, token);
        data = entry.Bits switch
        {
            RbSupplementalZlib => LegacyCompression.Inflate(data, token, entry.Expanded),
            8 => SmallDeflate(data, entry.Expanded, token),
            12 => Bzip2Payload.Decode(data, token, entry.Expanded),
            _ => data
        };
        Check(data.Length == entry.Expanded &&
            (entry.Buffer == null || CatalogArchives.Crc32(data) == U32(entry.Buffer)));
        SubtractPakKey(data, entry.Key == 1 ? RbZipKey : PakMemberKey, 0, token);
        return data;
    }

    private static void SubtractPakKey(Span<byte> data, ReadOnlySpan<byte> key, long offset, CancellationToken token)
    {
        int phase = (int)(offset % key.Length);
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            data[i] = unchecked((byte)(data[i] - key[(i + phase) % key.Length]));
        }
    }
}
