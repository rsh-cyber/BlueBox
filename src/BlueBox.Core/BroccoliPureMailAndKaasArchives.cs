using System.Globalization;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    internal static bool IsBroccoliAnchorArchive(string tag) => tag is "P00" or "PAK/BROCCOLI" or "FPD" or "DAT/PUREMAIL" or "PD/KAAS";

    private static bool BroccoliAnchorCandidate(ReadOnlySpan<byte> header, ScanFile file, string tag) => tag switch
    {
        "P00" => file.Extension == ".pak" ? header.StartsWith("IPF "u8) && !File.Exists(Path.ChangeExtension(file.Path, ".p00")) :
            File.Exists(BroccoliIndex(file.Path)),
        "PAK/BROCCOLI" => file.Length > 72,
        "FPD" => header.Length >= 24 && U32Be(header[4..]) == 2,
        "DAT/PUREMAIL" => file.Length > 12 && file.Length <= uint.MaxValue,
        "PD/KAAS" => header[0] > 2 && header[0] + 24L < file.Length,
        _ => true
    };

    private static void ReadBroccoliAnchorArchive(DirectoryReader reader, string tag)
    {
        switch (tag)
        {
            case "P00": ReadBroccoliP00(reader); break;
            case "PAK/BROCCOLI": ReadBroccoliPak(reader); break;
            case "FPD": ReadAnchorFpd(reader); break;
            case "DAT/PUREMAIL": ReadPureMail(reader); break;
            case "PD/KAAS": ReadKaasPd(reader); break;
            default: throw new InvalidDataException("未支持的旧式封包目录");
        }
    }

    private static string BroccoliIndex(string path) => Path.ChangeExtension(path, ".pak");

    private static string BroccoliPart(string path, uint slot) =>
        Path.ChangeExtension(path, ".p" + slot.ToString("D2", CultureInfo.InvariantCulture));

    private static void ReadBroccoliP00(DirectoryReader reader)
    {
        string indexPath = BroccoliIndex(reader.PathName);
        ProjectOrganizer.CheckPath(reader.Root, indexPath);
        using var index = File.OpenRead(indexPath);
        Span<byte> header = stackalloc byte[8], prefix = stackalloc byte[2];
        index.ReadExactly(header);
        Check(header.StartsWith("IPF "u8));
        int count = Count(U32(header[4..]));
        const int recordSize = 12;
        Check(count * (long)recordSize <= index.Length - index.Position);
        var table = new byte[count * recordSize];
        index.ReadExactly(table);
        var volumes = new Dictionary<uint, (string Path, FileStream Stream)>();
        try
        {
            for (int i = 0; i < count; i++)
            {
                reader.Cancellation.ThrowIfCancellationRequested();
                var row = table.AsSpan(i * recordSize, recordSize);
                uint encoded = U32(row[4..]), part = encoded >> 28;
                long offset = encoded & 0x0fffffff, length = U32(row[8..]);
                if (!volumes.TryGetValue(part, out var source))
                {
                    string path = BroccoliPart(reader.PathName, part);
                    ProjectOrganizer.CheckPath(reader.Root, path);
                    source = (path, File.OpenRead(path));
                    volumes.Add(part, source);
                }
                Check(offset <= source.Stream.Length && length >= 2 && length <= source.Stream.Length - offset);
                source.Stream.Position = offset;
                source.Stream.ReadExactly(prefix);
                bool compressed = prefix.SequenceEqual("Z0"u8);
                if (compressed)
                {
                    Check(length > 10);
                    offset += 10;
                    length -= 10;
                }
                string name = U32(row).ToString("X8", CultureInfo.InvariantCulture);
                reader.Add(name, offset, length, compressed ? Storage.BroccoliDeflate : Storage.Plain,
                    regions: [new(source.Path, offset, length)]);
            }
        }
        finally
        {
            foreach (var source in volumes.Values) source.Stream.Dispose();
        }
    }

    private static byte[] RestoreBroccoliDeflate(Entry entry, CancellationToken token)
    {
        var region = entry.Regions![0];
        Check(region.Length is > 0 and <= LegacyCompression.MaxOutput);
        using var stream = File.OpenRead(region.Path);
        Check(region.Offset >= 0 && region.Offset <= stream.Length && region.Length <= stream.Length - region.Offset);
        stream.Position = region.Offset;
        var stored = new byte[(int)region.Length];
        stream.ReadExactly(stored);
        return SmallDeflate(stored, LegacyCompression.MaxOutput, token);
    }

    private static void ReadBroccoliPak(DirectoryReader reader)
    {
        var lead = reader.Read(0, (int)Math.Min(2048, reader.Length));
        int indexAt = lead.AsSpan().IndexOf("se_c11.wav"u8);
        Check(indexAt >= 8);
        int count = Count(U32(lead.AsSpan(indexAt - 8)));
        const int recordSize = 64;
        byte[] directory = reader.Read(indexAt, count * recordSize);
        long payloadAt = indexAt + directory.Length;
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * recordSize, recordSize);
            if (row.StartsWith("RIFF"u8) || row.StartsWith("OggS"u8)) break;
            uint size = U32(row[56..]);
            if (size == 0) continue;
            var raw = row[..48];
            int terminator = raw.IndexOf((byte)0);
            string name = Japanese.GetString(terminator >= 0 ? raw[..terminator] : raw);
            if (string.IsNullOrWhiteSpace(name)) continue;
            reader.Add(name, payloadAt + U32(row[48..]), size);
        }
    }

    private static void ReadPureMail(DirectoryReader reader)
    {
        const int footerSize = 12, recordSize = 80;
        const uint footerMask = 0xf0f0f0f0u;
        Check(reader.Length > footerSize && reader.Length <= uint.MaxValue);
        long footer = reader.Length - footerSize;
        byte[] tail = reader.Read(footer, footerSize);
        int expanded = OutputLength(U32(tail.AsSpan(4)) ^ footerMask);
        int count = Whole(expanded, recordSize);
        int stored = OutputLength(U32(tail) ^ footerMask);
        Check(stored < footer);
        long indexAt = footer - stored;
        byte[] directory = RestorePureMailLz(reader.Read(indexAt, stored, LegacyCompression.MaxOutput), expanded, reader.Cancellation);
        for (int i = 0; i < count; i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var row = directory.AsSpan(i * recordSize, recordSize);
            uint flags = U32(row), expandedSize = U32(row[76..]);
            long offset = U32(row[68..]), length = U32(row[72..]);
            Check(offset <= indexAt && length <= indexAt - offset);
            bool packed = (flags & 0xff0000) != 0;
            if (packed && (flags & 0x2000000) != 0)
            {
                Check(length >= 4);
                expandedSize = reader.Dword(offset);
                offset += 4;
                length -= 4;
            }
            reader.Add(CString(row.Slice(4, 64)), offset, length, packed ? Storage.PureMailLz : Storage.Plain,
                packed ? OutputLength(expandedSize) : 0);
        }
    }

    private static byte[] RestorePureMailLz(ReadOnlySpan<byte> stored, int length, CancellationToken token)
    {
        byte[] output = new byte[length], window = new byte[4096];
        int written = 0, cursor = 0, windowAt = 0xfee;
        while (written < length)
        {
            token.ThrowIfCancellationRequested();
            Check(cursor < stored.Length);
            int flags = stored[cursor++];
            for (int mask = 128; mask != 0 && written < length; mask >>= 1)
            {
                if ((flags & mask) == 0)
                {
                    Check(cursor < stored.Length);
                    Write(stored[cursor++]);
                    continue;
                }
                Check(cursor <= stored.Length - 2);
                int word = U16(stored[cursor..]);
                cursor += 2;
                int offset = word >> 4, count = Math.Min(3 + (word & 15), length - written);
                for (int i = 0; i < count; i++) Write(window[(offset + i) & 4095]);
            }
        }
        return output;

        void Write(byte value)
        {
            output[written++] = value;
            window[windowAt++ & 4095] = value;
        }
    }

    private static void ReadKaasPd(DirectoryReader reader)
    {
        int indexAt = reader.Byte(0), key = reader.Byte(1);
        Check(indexAt > 2);
        int count = Count(reader.Word(indexAt) & 0xfff);
        var index = reader.Read(indexAt + 16, 8 * count);
        long payloadAt = indexAt + 16 + index.Length;
        var rows = DecodeKaasPdRows(index, key, payloadAt, reader.Length, reader.Cancellation, true) ??
            DecodeKaasPdRows(index, key, payloadAt, reader.Length, reader.Cancellation, false);
        Check(rows != null);
        foreach (var (slot, offset, length) in rows!)
            reader.Add(AssetOrdinal(reader.Stem, slot, 4), offset, length, role: "image");
    }

    private static List<(int Slot, long Offset, long Length)>? DecodeKaasPdRows(ReadOnlySpan<byte> index, int key,
        long payloadAt, long fileSize, CancellationToken token, bool discovery)
    {
        var rows = new List<(int Slot, long Offset, long Length)>();
        Span<byte> row = stackalloc byte[8];
        for (int at = 0; at < index.Length; at += row.Length)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < row.Length; i++)
            {
                int k = at + 14 + i;
                int mask = discovery ? unchecked(k * 0x6b % (k / 2 + 1) + key * 0x3b * (k + 11) * k) :
                    unchecked(9 - (k & 7) * (k + 5) * key * 0x77);
                row[i] = unchecked((byte)(index[at + i] - mask));
            }
            long offset = U32(row), length = U32(row[4..]);
            if (offset < payloadAt || offset >= fileSize || length > fileSize - offset) return null;
            if (length > 0) rows.Add((at / row.Length, offset, length));
        }
        return rows.Count > 0 ? rows : null;
    }
}
