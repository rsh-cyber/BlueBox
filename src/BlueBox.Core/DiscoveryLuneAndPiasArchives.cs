using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const uint PiasTextSignature = 0x03184767;

    internal static bool IsDiscoveryLunePiasArchive(string tag) => tag is
        "DAT/DISCOVERY" or "MPK/KURUMI" or "PACK/LUNE" or "DAT/PIAS" or "DAT/PIAS/ENC";

    private static bool DiscoveryLunePiasCandidate(ReadOnlySpan<byte> header, ScanFile file, string tag) => tag switch
    {
        "DAT/DISCOVERY" => DiscoveryRecordSize(file.Name) != 0 && file.Length > DiscoveryRecordSize(file.Name) + 4L,
        "MPK/KURUMI" => header[2] <= 1 && file.Length >= 21,
        "PACK/LUNE" => U32(header) >= 16 && (U32(header) & 7) == 0 && U32(header) < file.Length && U32(header) <= 1600000,
        "DAT/PIAS" or "DAT/PIAS/ENC" => PiasResourceKind(file.Name, tag == "DAT/PIAS/ENC") >= 0 &&
            (PiasTextPath(file.Path) is not { } sidecar || File.Exists(sidecar)),
        _ => true
    };

    private static void ReadDiscoveryLunePiasArchive(DirectoryReader reader, string tag)
    {
        switch (tag)
        {
            case "DAT/DISCOVERY": ReadDiscoveryDat(reader); break;
            case "MPK/KURUMI": ReadKurumiMpk(reader); break;
            case "PACK/LUNE": ReadLunePack(reader); break;
            case "DAT/PIAS": ReadPiasDat(reader, false); break;
            case "DAT/PIAS/ENC": ReadPiasDat(reader, true); break;
            default: throw new InvalidDataException("未支持的旧式资源封包目录");
        }
    }

    private static int DiscoveryRecordSize(string fileName) =>
        fileName.StartsWith("BData", StringComparison.OrdinalIgnoreCase) ? 0x3c :
        fileName.StartsWith("EData", StringComparison.OrdinalIgnoreCase) ? 0x2c :
        fileName.StartsWith("VData", StringComparison.OrdinalIgnoreCase) ? 0x20 : 0;

    private static void ReadDiscoveryDat(DirectoryReader reader)
    {
        int recordSize = DiscoveryRecordSize(reader.FileName);
        Check(recordSize != 0);
        int count = Count(reader.Dword(reader.Length - 4));
        long indexAt = reader.Length - 4 - recordSize * (long)count;
        Check(indexAt > 0);
        byte[] directory = reader.Read(indexAt, recordSize * count);
        Span<byte> row = stackalloc byte[recordSize];
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var encoded = directory.AsSpan(i * recordSize, recordSize);
            if (recordSize == 0x20)
            {
                for (int j = 0; j < recordSize; j++) row[j] = (byte)(encoded[j] ^ 0xde);
            }
            else
            {
                for (int j = 0; j < recordSize; j += 4)
                    BinaryPrimitives.WriteUInt32LittleEndian(encoded[j..], BitOperations.RotateLeft(U32(encoded[j..]), 13));
                for (int j = 0; j < recordSize; j++) row[j] = (byte)(encoded[(j + recordSize - 7) % recordSize] ^ 0xd6);
            }
            int nameAt = recordSize == 0x20 ? 0x10 : recordSize == 0x3c ? 0x18 : 0x1c;
            int nameSize = row[0];
            Check(nameSize > 0 && nameSize <= row.Length - nameAt);
            string name = Japanese.GetString(row.Slice(nameAt, nameSize));
            if (recordSize == 0x2c)
            {
                long bodyOffset = U32(row[12..]), headOffset = U32(row[24..]);
                long bodySize = U32(row[4..]), headSize = U32(row[16..]);
                Check(bodyOffset <= indexAt && bodySize <= indexAt - bodyOffset && headOffset <= indexAt && headSize <= indexAt - headOffset);
                int headPlain = OutputLength(U32(row[20..])), bodyPlain = OutputLength(U32(row[8..]));
                Check(headPlain + (long)bodyPlain <= LegacyCompression.MaxOutput && headSize > 0 && bodySize > 0);
                reader.Add(name, headOffset, headSize + bodySize, Storage.DiscoverySplit, headPlain, bits: bodyPlain,
                    regions: [new(reader.PathName, headOffset, headSize), new(reader.PathName, bodyOffset, bodySize)]);
            }
            else
            {
                long position = U32(row[12..]), size = U32(row[(recordSize == 0x20 ? 8 : 4)..]);
                Check(position <= indexAt && size <= indexAt - position);
                reader.Add(name, position, size);
            }
        }
    }

    private static byte[] RestoreDiscoverySplit(DirectoryReader reader, Entry entry, CancellationToken token)
    {
        var head = entry.Regions![0];
        var body = entry.Regions[1];
        byte[] front = LegacyCompression.Lzss(reader.Read(head.Offset, checked((int)head.Length), LegacyCompression.MaxOutput), token, entry.Expanded);
        byte[] back = LegacyCompression.Lzss(reader.Read(body.Offset, checked((int)body.Length), LegacyCompression.MaxOutput), token, entry.Bits);
        return PrefixedImage(back, front);
    }

    private static void ReadLunePack(DirectoryReader reader)
    {
        long payload = reader.Dword(0);
        int count = Whole(payload, 8);
        Check(count > 1 && payload < reader.Length);
        var directory = reader.Read(0, 8 * count);
        string extension = Path.GetExtension(reader.FileName);
        string stem = reader.Stem == "pack" ? extension.TrimStart('.') : reader.Stem;
        bool bgm = extension.Equals(".bgm", StringComparison.OrdinalIgnoreCase);
        bool pcm = bgm || extension.Equals(".wda", StringComparison.OrdinalIgnoreCase);
        byte[]? audio = pcm ? ArchivePcmHeader(1, bgm ? 44100 : 22050, 16) : null;
        long lastEnd = 0;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * 8, 8);
            long offset = U32(row), length = U32(row[4..]);
            Check(offset >= payload && offset <= reader.Length && length <= reader.Length - offset);
            if (length == 0) continue;
            Check(!pcm || (length & 1) == 0);
            reader.Add(AssetOrdinal(stem, i, 5), offset, length, pcm ? Storage.WaveWithFormat : Storage.Plain, mask: audio);
            lastEnd = offset + length;
        }
        Check(lastEnd == reader.Length);
    }

    private static byte[] ArchivePcmHeader(int channels, int rate, int bits)
    {
        int align = channels * bits / 8;
        var header = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(header, 1);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(2), (ushort)channels);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), rate);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), rate * align);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), (ushort)align);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), (ushort)bits);
        return header;
    }

    private static int PiasResourceKind(string fileName, bool encrypted) => fileName.ToLowerInvariant() switch
    {
        "graph.dat" => 1,
        "sound.dat" => 2,
        "voice.dat" or "music.dat" when !encrypted => 0,
        _ => -1
    };

    private static string? PiasTextPath(string archive) => PiasResourceKind(Path.GetFileName(archive), false) > 0
        ? Path.Combine(Path.GetDirectoryName(archive)!, "text.dat") : null;

    private sealed record PiasRecord(long Offset, long Size, byte[]? Seed);

    private static void ReadPiasDat(DirectoryReader reader, bool encrypted)
    {
        int kind = PiasResourceKind(reader.FileName, encrypted);
        Check(kind >= 0);
        var named = kind == 0 ? [] : ReadPiasNames(reader, kind, encrypted);
        bool image = kind == 1;
        bool encryptedImage = image && encrypted;
        int entryHeader = image ? 8 : 4;
        var ordered = new List<PiasRecord>();
        var byOffset = new Dictionary<long, PiasRecord>();
        long cursor = 0;
        while (cursor < reader.Length)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(ordered.Count < 200000);
            uint size = reader.Dword(cursor);
            byte[]? seed = null;
            if (encryptedImage)
            {
                seed = reader.Read(cursor, 4);
                var header = reader.Read(cursor + 4, 4);
                DecodePiasMask(header, size, false, reader.Cancellation);
                size = U32(header) & 0xfffff;
            }
            else if (size == uint.MaxValue)
            {
                cursor += 4;
                continue;
            }
            long bytes = size + (long)entryHeader, occupied = bytes + (encryptedImage ? 4 : 0);
            Check(occupied <= reader.Length - cursor);
            var entry = new PiasRecord(cursor, bytes, seed);
            ordered.Add(entry);
            byOffset.Add(cursor, entry);
            cursor += occupied;
        }

        var indexed = new HashSet<long>();
        for (int i = 0; i < named.Length; i++)
        {
            if (!byOffset.TryGetValue(named[i], out var entry)) throw new InvalidDataException("PIAS 索引指向无效条目");
            string name = encryptedImage ? entry.Offset.ToString("D8", CultureInfo.InvariantCulture) : i.ToString("D4", CultureInfo.InvariantCulture);
            Add(name, entry);
            indexed.Add(entry.Offset);
        }
        foreach (var entry in ordered)
        {
            if (!indexed.Contains(entry.Offset))
                Add(entry.Offset.ToString("D8", CultureInfo.InvariantCulture) + (encryptedImage ? "_" : ""), entry);
        }

        void Add(string name, PiasRecord entry)
        {
            if (encryptedImage)
                reader.Add(name, entry.Offset + 4, entry.Size, Storage.PiasGraph, mask: entry.Seed);
            else if (image)
                reader.Add(name, entry.Offset, entry.Size);
            else
            {
                int channels = kind == 2 ? 2 : 1, bits = encrypted ? 16 : 8;
                long size = entry.Size - 4;
                Check(size % (channels * bits / 8) == 0);
                reader.Add(name, entry.Offset + 4, size, Storage.WaveWithFormat, mask: ArchivePcmHeader(channels, 22050, bits));
            }
        }
    }

    private static uint[] ReadPiasNames(DirectoryReader reader, int kind, bool encrypted)
    {
        string index = PiasTextPath(reader.PathName)!;
        ProjectOrganizer.CheckPath(reader.Root, index);
        using var file = File.OpenRead(index);
        Check(file.Length is > 0 and <= 16 * 1024 * 1024);
        byte[] bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        bool encryptedIndex = bytes.Length >= 4 && U32(bytes) == PiasTextSignature;
        Check(encrypted == encryptedIndex);
        int cursor = 0;
        if (encryptedIndex)
        {
            cursor = 4;
            DecodePiasMask(bytes.AsSpan(4), PiasTextSignature, true, reader.Cancellation);
        }
        while (cursor < bytes.Length)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            Check(bytes[cursor++] == 0x68);
            int type = ReadPiasNumber(bytes, ref cursor), count = ReadPiasNumber(bytes, ref cursor);
            Check(count <= 200000 && count <= (bytes.Length - cursor) / 4);
            if (type == kind)
            {
                var offsets = new uint[count];
                for (int i = 0; i < count; i++) offsets[i] = U32(bytes.AsSpan(cursor + 4 * i));
                return offsets;
            }
            cursor += 4 * count;
        }
        return [];
    }

    private static int ReadPiasNumber(ReadOnlySpan<byte> data, ref int at)
    {
        Check(at < data.Length);
        int first = data[at++], total = first & 63, extra = first >> 6;
        Check(extra <= data.Length - at);
        for (int i = 0; i < extra; i++) total = total << 8 | data[at++];
        return total;
    }

    private static byte[] RestorePiasGraph(byte[] data, Entry entry, CancellationToken token)
    {
        DecodePiasMask(data, U32(entry.Buffer!), false, token);
        return data;
    }

    private static void DecodePiasMask(Span<byte> data, uint seed, bool script, CancellationToken token)
    {
        uint add = script ? 0x0f43u : 0x0d22u, multiplier = script ? 0x356bu : 0x0849u;
        for (int i = 0; i < data.Length; i++)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            uint mixed = unchecked(seed * multiplier + add);
            uint high = (mixed >> 22 ^ mixed >> 10 ^ mixed) & 1;
            seed = mixed >> 1 | high << 31;
            data[i] ^= (byte)seed;
        }
    }
}
