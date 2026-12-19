using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

// ECMA-167 parts 3 and 4, with UDF partition maps (ECMA TR/112).
internal sealed class UdfDiscFileSystem
{
    private const int Block = DiscSectorReader.BlockSize;
    private const int MaxEntries = 200_000;
    private static readonly Encoding BigEndian = new UnicodeEncoding(true, false, true);
    private readonly DiscSectorReader reader;
    private readonly string root;
    private readonly CancellationToken token;
    private readonly List<Partition> maps = [];
    private readonly HashSet<long> directories = [];
    private readonly List<DiscFile> files = [];
    private int remainingEntries = MaxEntries;
    private int remainingExtents = 1_000_000;
    private int remainingTranslations = 16_777_216;
    private long metadataBudget = 128L * 1024 * 1024;

    private UdfDiscFileSystem(DiscSectorReader reader, string root, CancellationToken token)
    {
        this.reader = reader;
        this.root = root;
        this.token = token;
    }

    private static ushort U16(ReadOnlySpan<byte> data, int at) =>
        BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);

    private static uint U32(ReadOnlySpan<byte> data, int at) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);

    private static string Identifier(ReadOnlySpan<byte> data, int at) =>
        Encoding.ASCII.GetString(data.Slice(at + 1, 23)).TrimEnd('\0', ' ');

    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("UDF 描述符、分区映射或文件范围无效。");
    }

    // ECMA-167 3/7.2. The 16-byte tag is checksummed separately from the descriptor body.
    private static bool ValidTag(ReadOnlySpan<byte> data)
    {
        int length = U16(data, 10);
        if (length > data.Length - 16 || U16(data, 2) is not (2 or 3)) return false;
        int sum = 0;
        for (int i = 0; i < 16; i++)
            if (i != 4) sum += data[i];
        if ((byte)sum != data[4]) return false;
        ushort crc = 0;
        foreach (byte value in data.Slice(16, length))
        {
            // CRC-16/CCITT, polynomial 0x1021 and initial value zero.
            int x = (crc >> 8) ^ value;
            x ^= x >> 4;
            crc = (ushort)((crc << 8) ^ (x << 12) ^ (x << 5) ^ x);
        }
        return crc == U16(data, 8);
    }

    private byte[] Sector(long number)
    {
        token.ThrowIfCancellationRequested();
        Require(number >= 0 && number < reader.SectorCount);
        byte[] bytes = new byte[Block];
        reader.ReadSector(number, bytes, token);
        return bytes;
    }

    internal static DiscDirectory? Read(DiscSectorReader reader, string pathRoot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long last = reader.SectorCount - 1;
        InvalidDataException? failure = null;
        var tried = new HashSet<(uint, uint)>();
        foreach (long location in new long[] { 256, last - 256, last })
        {
            if (location < 0 || location > last) continue;
            var anchor = new byte[Block];
            try { reader.ReadSector(location, anchor, token); }
            catch (InvalidDataException)
            {
                // A missing raw sector is not evidence of a UDF anchor.
                continue;
            }
            if (U16(anchor, 0) != 2) continue;
            if (!ValidTag(anchor))
            {
                failure = new InvalidDataException("UDF 锚点校验失败。");
                continue;
            }
            foreach (int offset in new[] { 16, 24 })
            {
                uint bytes = U32(anchor, offset);
                uint start = U32(anchor, offset + 4);
                if (bytes == 0 || !tried.Add((start, bytes))) continue;
                try
                {
                    var volume = new UdfDiscFileSystem(reader, pathRoot, token);
                    return volume.ReadVolume(start, bytes);
                }
                catch (InvalidDataException ex) { failure = ex; }
            }
            failure ??= new InvalidDataException("UDF 锚点缺少卷描述符序列。");
        }
        if (failure != null) throw failure;
        // NSR02/03 may follow an ISO 9660 descriptor set on a bridge volume.
        Span<byte> signature = stackalloc byte[5];
        for (long sector = 16; sector <= Math.Min(47, last); sector++)
        {
            try { reader.ReadExactly(sector * Block + 1, signature, token); }
            catch (InvalidDataException) { continue; }
            if (signature.SequenceEqual("NSR02"u8) || signature.SequenceEqual("NSR03"u8))
                throw new InvalidDataException("UDF 锚点缺失。");
            if (signature.SequenceEqual("TEA01"u8)) break;
        }
        return null;
    }

    private DiscDirectory ReadVolume(uint start, uint bytes)
    {
        Require(bytes is >= Block and <= 4096 * Block && bytes % Block == 0);
        Require((long)start + bytes / Block <= reader.SectorCount);
        var partitions = new Dictionary<int, (uint Sequence, Partition Partition)>();
        byte[]? primary = null;
        byte[]? logical = null;
        for (long at = start; at < (long)start + bytes / Block; at++)
        {
            var descriptor = Sector(at);
            int tag = U16(descriptor, 0);
            if (tag is 1 or 5 or 6 or 8) Require(ValidTag(descriptor));
            if (tag == 8) break;
            uint sequence = U32(descriptor, 16);
            if (tag == 1 && (primary == null || sequence >= U32(primary, 16))) primary = descriptor;
            if (tag == 5)
            {
                int number = U16(descriptor, 22);
                long origin = U32(descriptor, 188);
                long length = U32(descriptor, 192);
                Require(origin < reader.SectorCount && length > 0);
                if (!partitions.TryGetValue(number, out var previous) || sequence >= previous.Sequence)
                    partitions[number] = (sequence, new Partition(origin, length));
            }
            if (tag == 6 && (logical == null || sequence >= U32(logical, 16))) logical = descriptor;
        }
        if (logical == null || U32(logical, 212) != Block)
            throw new InvalidDataException("UDF 逻辑卷缺失或块大小不受支持。");

        var mapBytes = U32(logical, 264);
        var count = U32(logical, 268);
        Require(mapBytes <= Block - 440 && count is > 0 and <= 64);
        var table = logical.AsSpan(440, (int)mapBytes);
        var special = new List<(int Index, byte[] Map)>();
        for (int i = 0; i < count; i++)
        {
            Require(table.Length >= 2 && table[1] <= table.Length);
            bool physical = table[0] == 1;
            Require(physical ? table[1] == 6 : table[0] == 2 && table[1] == 64);
            if (primary != null && U16(primary, 56) != 0)
                Require(U16(table, physical ? 2 : 36) == U16(primary, 56));
            int number = U16(table, physical ? 4 : 38);
            Require(partitions.TryGetValue(number, out var item));
            maps.Add(item.Partition);
            if (!physical) special.Add((i, table[..64].ToArray()));
            table = table[table[1]..];
        }
        Require(table.IsEmpty);
        // Metadata and VAT file ICBs live on the underlying physical or sparable partition.
        foreach (var (index, map) in special)
            if (Identifier(map, 4) == "*UDF Sparable Partition")
                maps[index] = ReadSparingTable(map, maps[index]);
        foreach (var (index, map) in special)
        {
            string kind = Identifier(map, 4);
            if (kind == "*UDF Sparable Partition") continue;
            var physical = maps.FirstOrDefault(p => p.Start == maps[index].Start && p.Spares != null) ?? maps[index];
            maps[index] = kind switch
            {
                "*UDF Virtual Partition" => ReadVat(physical),
                "*UDF Metadata Partition" => ReadMetadata(map, physical),
                _ => throw new InvalidDataException("不支持的 UDF 分区映射。")
            };
        }

        var fsd = Sector(DescriptorSector(logical, 248));
        Require(U16(fsd, 0) == 256 && ValidTag(fsd));
        Visit(fsd, 400, "", 0);
        return new DiscDirectory("UDF", files);
    }

    // Translate logical blocks in runs. Physical file data stays as offsets, even for large DVDs.
    private sealed record Partition(long Start, long Count)
    {
        internal Dictionary<long, long>? Spares { get; init; }
        internal int Packet { get; init; }
        internal ReadOnlyMemory<byte> Vat { get; init; }
        internal Partition? Backing { get; init; }
        internal SortedList<long, DiscExtent>? Metadata { get; init; }

        internal (long Sector, long Blocks) Resolve(long block)
        {
            Require(block >= 0 && block < Count);
            if (Backing != null)
            {
                uint mapped = U32(Vat.Span, (int)block * 4);
                Require(mapped != uint.MaxValue);
                return (Backing.Resolve(mapped).Sector, 1);
            }
            if (Metadata != null)
            {
                int low = 0, high = Metadata.Count;
                while (low + 1 < high)
                {
                    int mid = (low + high) / 2;
                    if (Metadata.Keys[mid] <= block) low = mid;
                    else high = mid;
                }
                var run = Metadata.Values[low];
                long delta = block - Metadata.Keys[low];
                Require(!run.Zero && delta < run.Length / Block);
                return (run.Offset / Block + delta, run.Length / Block - delta);
            }
            if (Spares != null)
            {
                long first = block - block % Packet;
                long mapped = Spares.GetValueOrDefault(first, Start + first);
                return (mapped + block - first, Math.Min(Count - block, Packet - block % Packet));
            }
            return (Start + block, Count - block);
        }
    }

    private Partition ReadSparingTable(byte[] map, Partition physical)
    {
        int packet = U16(map, 40);
        uint size = U32(map, 44);
        Require(packet > 0 && map[42] is > 0 and <= 4 && size is >= 56 and <= 1024 * 1024);
        uint sequence = 0;
        Dictionary<long, long>? best = null;
        byte[] table = new byte[size];
        for (int i = 0; i < map[42]; i++)
        {
            long offset = (long)U32(map, 48 + 4 * i) * Block;
            if (offset > reader.Length - size) continue;
            reader.ReadExactly(offset, table, token);
            if (U16(table, 0) != 0 || Identifier(table, 16) != "*UDF Sparing Table" || !ValidTag(table)) continue;
            int count = U16(table, 48);
            if (56 + count * 8 > size || U32(table, 52) < sequence) continue;
            var replacements = new Dictionary<long, long>();
            for (int n = 0; n < count; n++)
            {
                long original = U32(table, 56 + n * 8);
                long replacement = U32(table, 60 + n * 8);
                if (original >= 0xFFFFFFF0) continue;
                Require(original % packet == 0 && original < physical.Count && replacement + packet <= reader.SectorCount);
                Require(replacements.TryAdd(original, replacement));
            }
            best = replacements;
            sequence = U32(table, 52);
        }
        Require(best != null);
        return physical with { Packet = packet, Spares = best };
    }

    private Partition ReadMetadata(byte[] map, Partition physical)
    {
        foreach (int at in new[] { 40, 44 })
        {
            uint location = U32(map, at);
            if (location == uint.MaxValue) continue;
            try
            {
                var entry = Sector(physical.Resolve(location).Sector);
                Require(entry[27] is 250 or 251 && ValidTag(entry));
                var file = ReadEntry(entry, physical, "");
                Require(file.Length > 0 && file.InlineData == null);
                var runs = new SortedList<long, DiscExtent>();
                long blocks = 0;
                foreach (var run in file.Extents)
                {
                    Require(run.Length % Block == 0);
                    runs.Add(blocks, run);
                    blocks += run.Length / Block;
                }
                return new Partition(physical.Start, blocks) { Metadata = runs };
            }
            catch (InvalidDataException) when (at == 40) { /* Try the metadata mirror. */ }
        }
        throw new InvalidDataException("UDF 元数据分区文件缺失。");
    }

    private Partition ReadVat(Partition physical)
    {
        long last = Math.Min(physical.Start + physical.Count, reader.SectorCount) - 1;
        for (long sector = last; sector >= Math.Max(physical.Start, last - 256); sector--)
        {
            var entry = Sector(sector);
            if (U16(entry, 0) is not (261 or 266) || entry[27] is not (0 or 248) || !ValidTag(entry)) continue;
            var data = Materialize(ReadEntry(entry, physical, ""));
            int first = 0, end = data.Length;
            if (entry[27] == 248)
            {
                Require(end >= 152);
                first = U16(data, 0);
                Require(first >= 152);
            }
            else
            {
                Require(end >= 36 && Identifier(data, end - 36) == "*UDF Virtual Alloc Tbl");
                end -= 36;
            }
            Require(end > first && (end - first) % 4 == 0);
            return new Partition(physical.Start, (end - first) / 4)
            {
                Backing = physical,
                Vat = data.AsMemory(first, end - first)
            };
        }
        throw new InvalidDataException("UDF 虚拟分区缺少 VAT。");
    }

    private Partition Map(ReadOnlySpan<byte> descriptor, int at)
    {
        int index = U16(descriptor, at + 8);
        Require(index < maps.Count);
        return maps[index];
    }

    private long DescriptorSector(ReadOnlySpan<byte> data, int at)
    {
        long bytes = U32(data, at);
        Require(bytes is >= Block and < 0x40000000);
        var partition = Map(data, at);
        long block = U32(data, at + 4);
        Require(block + (bytes + Block - 1) / Block <= partition.Count);
        return partition.Resolve(block).Sector;
    }

    private void Visit(ReadOnlySpan<byte> parent, int at, string path, int depth)
    {
        Require(depth <= 64);
        long sector = DescriptorSector(parent, at);
        var entry = Sector(sector);
        Require(U16(entry, 0) is 261 or 266 && ValidTag(entry));
        // Do not follow symbolic links, device files or other non-regular ICBs.
        if (entry[27] == 5 && depth > 0)
        {
            files.Add(ReadEntry(entry, Map(parent, at), path));
            return;
        }
        if (entry[27] != 4 && depth > 0) return;
        Require(entry[27] == 4 && directories.Add(sector));
        var data = Materialize(ReadEntry(entry, Map(parent, at), path));
        for (int pos = 0; pos < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            var fid = data.AsSpan(pos);
            Require(fid.Length >= 38 && U16(fid, 0) == 257 && --remainingEntries >= 0);
            int nameStart = 38 + U16(fid, 36);
            int length = (nameStart + fid[19] + 3) & ~3;
            Require(length <= Block && length <= fid.Length && ValidTag(fid[..length]));
            pos += length;
            if ((fid[18] & 12) != 0) continue; // Deleted entries and parent links.
            string leaf = DecodeName(fid.Slice(nameStart, fid[19]));
            string child = path.Length == 0 ? leaf : path + "/" + leaf;
            Require(child.Length <= 4096 && (metadataBudget -= child.Length * 2) >= 0);
            SafeFiles.Child(root, child);
            Visit(fid, 20, child, depth + 1);
        }
    }

    private static string DecodeName(ReadOnlySpan<byte> bytes)
    {
        Require(bytes.Length > 1);
        try
        {
            string name = bytes[0] switch
            {
                8 => Encoding.Latin1.GetString(bytes[1..]),
                16 => BigEndian.GetString(bytes[1..]),
                _ => throw new InvalidDataException("UDF 文件名不是 OSTA CS0 编码。")
            };
            Require(name.AsSpan().IndexOfAny('/', '\\', '\0') < 0);
            return name;
        }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("UDF 文件名损坏。", ex); }
    }

    private byte[] Materialize(DiscFile file)
    {
        if (file.InlineData != null) return file.InlineData;
        Require(file.Length <= 64L * 1024 * 1024 && (metadataBudget -= file.Length) >= 0);
        byte[] data = new byte[file.Length];
        int position = 0;
        foreach (var extent in file.Extents)
        {
            if (!extent.Zero) reader.ReadExactly(extent.Offset, data.AsSpan(position, (int)extent.Length), token);
            position += (int)extent.Length;
        }
        return data;
    }

    private DiscFile ReadEntry(byte[] entry, Partition partition, string path)
    {
        int tag = U16(entry, 0);
        Require(tag is 261 or 266);
        int header = tag == 261 ? 176 : 216;
        long length = BinaryPrimitives.ReadInt64LittleEndian(entry.AsSpan(56));
        int mode = U16(entry, 34) & 7;
        uint attributes = U32(entry, header - 8);
        uint size = U32(entry, header - 4);
        Require(length >= 0 && attributes <= Block - header && size <= Block - header - attributes);
        ReadOnlySpan<byte> ads = entry.AsSpan(header + (int)attributes, (int)size);
        if (mode == 3)
        {
            Require(length <= size && (metadataBudget -= length) >= 0);
            return new DiscFile(path, length, [], ads[..(int)length].ToArray());
        }
        Require(mode is 0 or 1);
        int stride = mode == 0 ? 8 : 16;
        var extents = new List<DiscExtent>();
        long remaining = length;
        HashSet<long>? continuations = null;
        while (!ads.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            Require(ads.Length >= stride && --remainingExtents >= 0);
            uint raw = U32(ads, 0);
            int kind = (int)(raw >> 30);
            int bytes = (int)(raw & 0x3fffffff);
            long block = U32(ads, 4);
            var target = mode == 0 ? partition : Map(ads, 0);
            ads = ads[stride..];
            if (kind == 3)
            {
                Require(ads.IsEmpty && bytes is >= 24 and <= Block);
                long sector = target.Resolve(block).Sector;
                continuations ??= [];
                Require(continuations.Count < 4096 && continuations.Add(sector));
                var next = Sector(sector);
                uint count = U32(next, 20);
                Require(U16(next, 0) == 258 && count <= bytes - 24 && ValidTag(next));
                ads = next.AsSpan(24, (int)count);
                continue;
            }
            if (bytes == 0) continue;
            if (kind != 2) Require(block + ((long)bytes + Block - 1) / Block <= target.Count);
            long used = Math.Min(bytes, remaining);
            if (kind == 0)
            {
                Require(remaining > 0 && bytes - used < Block);
                AddRecorded(extents, target, block, bytes, used);
            }
            else if (used > 0) extents.Add(new DiscExtent(0, used, true));
            remaining -= used;
        }
        Require(remaining == 0);
        return new DiscFile(path, length, extents);
    }

    private void AddRecorded(List<DiscExtent> extents, Partition partition, long block, int bytes, long used)
    {
        while (bytes > 0)
        {
            token.ThrowIfCancellationRequested();
            Require(--remainingTranslations >= 0);
            var (sector, blocks) = partition.Resolve(block);
            long offset = sector * Block;
            int chunk = (int)Math.Min(bytes, blocks * Block);
            Require(chunk > 0 && offset <= reader.Length - chunk);
            long length = Math.Min(chunk, used);
            if (length > 0)
            {
                if (extents.Count > 0 && extents[^1] is { Zero: false } last && last.Offset + last.Length == offset)
                    extents[^1] = last with { Length = last.Length + length };
                else
                {
                    Require(--remainingExtents >= 0);
                    extents.Add(new DiscExtent(offset, length));
                }
            }
            used -= length;
            bytes -= chunk;
            block += blocks;
        }
    }
}
