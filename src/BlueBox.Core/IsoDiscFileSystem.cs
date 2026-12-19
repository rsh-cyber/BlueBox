using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class IsoDiscFileSystem
{
    private const int SectorBytes = 2048;
    private const int FirstDescriptor = 16;
    private const int MaxDescriptors = 256;
    private const int MaxDepth = 64;
    private const int MaxRecords = 200_000;
    private static readonly UnicodeEncoding JolietEncoding = new(true, false, true);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // ECMA-119 sections 9–10 and Annex C define the ISO and Joliet on-disc structures.
    internal static DiscDirectory? Read(DiscSectorReader sectors, string pathRoot, CancellationToken token)
    {
        if (sectors.SectorCount <= FirstDescriptor) return null;
        Span<byte> buffer = stackalloc byte[SectorBytes];
        VolumeDescriptor? primary = null;
        VolumeDescriptor? joliet = null;
        long limit = Math.Min(sectors.SectorCount, FirstDescriptor + MaxDescriptors);
        for (long lba = FirstDescriptor; lba < limit; lba++)
        {
            try { sectors.ReadSector(lba, buffer, token); }
            catch (InvalidDataException) when (lba == FirstDescriptor) { return null; }
            if (!buffer[1..6].SequenceEqual("CD001"u8))
            {
                if (lba == FirstDescriptor) return null;
                throw new InvalidDataException("ISO 9660 卷描述符序列被截断。");
            }

            switch (buffer[0])
            {
                case 1:
                    primary ??= ReadDescriptor(buffer, 0);
                    break;
                case 2:
                    int level = JolietLevel(buffer[88..91]);
                    if (level > (joliet?.JolietLevel ?? 0)) joliet = ReadDescriptor(buffer, level);
                    break;
                case 255:
                    if (buffer[6] != 1 || primary == null)
                        throw new InvalidDataException("ISO 9660 缺少有效的主卷描述符。");
                    return new Reader(sectors, joliet ?? primary, pathRoot, token).Read();
            }
        }

        throw new InvalidDataException("ISO 9660 缺少卷描述符终止符。");
    }

    private static int JolietLevel(ReadOnlySpan<byte> escape) => escape switch
    {
        [0x25, 0x2F, 0x40] => 1,
        [0x25, 0x2F, 0x43] => 2,
        [0x25, 0x2F, 0x45] => 3,
        _ => 0
    };

    private static VolumeDescriptor ReadDescriptor(ReadOnlySpan<byte> descriptor, int joliet)
    {
        int blockBytes = Both16(descriptor[128..]);
        int volumeCount = Both16(descriptor[120..]);
        int volumeNumber = Both16(descriptor[124..]);
        if (descriptor[6] != 1 || descriptor[881] != 1 || blockBytes is not (512 or 1024 or 2048) ||
            volumeNumber < 1 || volumeNumber > volumeCount)
            throw new InvalidDataException("ISO 9660 卷描述符参数无效。");
        var root = descriptor[156..190];
        if (root[0] != root.Length || root[32] != 1 || root[33] != 0)
            throw new InvalidDataException("ISO 9660 卷描述符缺少根目录记录。");
        var record = ReadRecord(root, volumeNumber);
        if (!record.IsDirectory || record.MoreExtents || record.Bytes < 34)
            throw new InvalidDataException("ISO 9660 根目录记录无效。");
        long volumeBytes = (long)Both32(descriptor[80..]) * blockBytes;
        if (volumeBytes < (FirstDescriptor + 1L) * SectorBytes)
            throw new InvalidDataException("ISO 9660 卷大小无效。");
        return new VolumeDescriptor(volumeBytes, blockBytes, volumeNumber, joliet, record);
    }

    private static Record ReadRecord(ReadOnlySpan<byte> record, int volumeNumber)
    {
        int nameBytes = record[32];
        int systemUse = 33 + nameBytes + (nameBytes % 2 == 0 ? 1 : 0);
        if (nameBytes == 0 || systemUse > record.Length || Both16(record[28..]) != volumeNumber)
            throw new InvalidDataException("ISO 9660 目录记录的标识符或卷序号无效。");
        if (record[26] != 0 || record[27] != 0)
            throw new InvalidDataException("ISO 9660 交错文件区段不受支持。");
        return new Record(Both32(record[2..]), record[1], Both32(record[10..]), record[25], nameBytes, systemUse);
    }

    private static int Both16(ReadOnlySpan<byte> value)
    {
        int little = BinaryPrimitives.ReadUInt16LittleEndian(value);
        if (little != BinaryPrimitives.ReadUInt16BigEndian(value[2..]))
            throw new InvalidDataException("ISO 9660 双字节序字段不一致。");
        return little;
    }

    private static uint Both32(ReadOnlySpan<byte> value)
    {
        uint little = BinaryPrimitives.ReadUInt32LittleEndian(value);
        if (little != BinaryPrimitives.ReadUInt32BigEndian(value[4..]))
            throw new InvalidDataException("ISO 9660 双字节序字段不一致。");
        return little;
    }

    private sealed class Reader(DiscSectorReader sectors, VolumeDescriptor volume, string pathRoot, CancellationToken token)
    {
        private readonly List<DiscFile> files = [];
        private readonly HashSet<long> visited = [];
        private long volumeBase;
        private int records;
        private int metadataSectors;
        private long nameUnits = 64 * 1024 * 1024;
        private int suspSkip = -1;

        internal DiscDirectory Read()
        {
            // Later sessions can store disc-relative LBAs. Only select that interpretation when the root's
            // self-record confirms the recorded location and the mapped volume fits in the track.
            if (!MatchesRoot(0))
            {
                long absoluteBase = checked(sectors.Track.StartLba * SectorBytes);
                if (absoluteBase <= 0 || !MatchesRoot(absoluteBase))
                    throw new InvalidDataException("ISO 9660 根目录或卷范围超出数据轨道。");
                volumeBase = absoluteBase;
            }

            Walk(volume.Root, "", 0);
            return new DiscDirectory(volume.JolietLevel == 0 ? "ISO9660" : "Joliet", files);
        }

        private bool MatchesRoot(long proposedBase)
        {
            long offset = DataOffset(volume.Root) - proposedBase;
            long volumeLength = volume.Bytes - proposedBase;
            long rootLength = volume.Root.Bytes;
            if (volumeLength > sectors.Length || offset < 0 || offset % SectorBytes != 0 || offset > volumeLength - rootLength)
                return false;
            Span<byte> head = stackalloc byte[34];
            sectors.ReadExactly(offset, head, token);
            return head[0] >= 34 && head[32] == 1 && head[33] == 0 && (head[25] & 2) != 0 &&
                BinaryPrimitives.ReadUInt32LittleEndian(head[2..]) == volume.Root.Lba &&
                BinaryPrimitives.ReadUInt32LittleEndian(head[10..]) == volume.Root.Bytes;
        }

        private void Walk(Record directory, string prefix, int depth)
        {
            long offset = Extent(directory).Offset;
            if (offset % SectorBytes != 0 || depth >= MaxDepth || !visited.Add(offset))
                throw new InvalidDataException("ISO 9660 目录位置无效、重复或超过嵌套上限。");

            Span<byte> block = stackalloc byte[SectorBytes];
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PendingFile? pending = null;
            for (long position = 0; position < directory.Bytes; position += SectorBytes)
            {
                token.ThrowIfCancellationRequested();
                CountMetadataSectors(1);
                int length = (int)Math.Min(SectorBytes, directory.Bytes - position);
                sectors.ReadExactly(offset + position, block[..length], token);
                for (int at = 0; at < length;)
                {
                    int size = block[at];
                    if (size == 0) break;
                    if (size < 34 || size > length - at || ++records > MaxRecords)
                        throw new InvalidDataException("ISO 9660 目录记录被截断或总数超过上限。");
                    var entry = block.Slice(at, size);
                    at += size;
                    var item = ReadRecord(entry, volume.Number);
                    var identifier = entry.Slice(33, item.NameBytes);
                    var systemUse = entry[item.SystemUse..];
                    if (identifier is [0] or [1])
                    {
                        if (depth == 0 && volume.JolietLevel == 0 && position == 0 && at == size && identifier[0] == 0)
                            suspSkip = SuspSkip(systemUse);
                        if (pending != null) throw new InvalidDataException("ISO 9660 多区段文件记录不连续。");
                        continue;
                    }

                    if (item.IsAssociated)
                    {
                        if (pending != null) throw new InvalidDataException("ISO 9660 多区段文件记录不连续。");
                        continue;
                    }

                    if (pending != null)
                    {
                        if (item.IsDirectory || !identifier.SequenceEqual(pending.Identifier))
                            throw new InvalidDataException("ISO 9660 多区段文件的标识符不一致。");
                        AppendExtent(pending, item);
                        if (!item.MoreExtents)
                        {
                            files.Add(new DiscFile(pending.Name, pending.Length, pending.Extents));
                            pending = null;
                        }
                        continue;
                    }

                    var rock = suspSkip >= 0 && systemUse.Length > suspSkip
                        ? ReadRockRidge(systemUse[suspSkip..]) : default;
                    if (rock.Hidden) continue;
                    bool isDirectory = item.IsDirectory || rock.Child.HasValue;
                    string name = DecodeName(identifier, rock.Name, isDirectory);
                    if (name.Contains('/') || name.Contains('\\'))
                        throw new InvalidDataException("ISO 9660 文件标识符必须为单个路径组件。");
                    string path = prefix.Length == 0 ? name : prefix + "/" + name;
                    if (path.Length > 4096 || (nameUnits -= path.Length) < 0)
                        throw new InvalidDataException("ISO 9660 目录名称超过读取预算。");
                    _ = SafeFiles.Child(pathRoot, path);
                    if (!names.Add(name)) throw new InvalidDataException("ISO 9660 目录中存在重复名称。");

                    if (isDirectory)
                    {
                        var child = rock.Child is uint lba ? LinkedDirectory(lba) : item;
                        if (item.MoreExtents || child.Bytes < 34)
                            throw new InvalidDataException("ISO 9660 子目录范围无效。");
                        Walk(child, path, depth + 1);
                    }
                    else if (item.MoreExtents)
                    {
                        pending = new PendingFile(identifier.ToArray(), path);
                        AppendExtent(pending, item);
                    }
                    else
                    {
                        var extent = Extent(item);
                        files.Add(new DiscFile(path, item.Bytes, extent.Length == 0 ? [] : [extent]));
                    }
                }
            }

            if (pending != null) throw new InvalidDataException("ISO 9660 多区段文件缺少最后一个区段。");
        }

        private Record LinkedDirectory(uint lba)
        {
            long offset = LogicalOffset(lba, 0, 34);
            Span<byte> head = stackalloc byte[34];
            sectors.ReadExactly(offset, head, token);
            if (head[0] < head.Length || head[32] != 1 || head[33] != 0)
                throw new InvalidDataException("Rock Ridge 重定位目录缺少自引用记录。");
            var record = ReadRecord(head, volume.Number);
            if (!record.IsDirectory || record.MoreExtents || DataOffset(record) - volumeBase != offset)
                throw new InvalidDataException("Rock Ridge 重定位目录记录无效。");
            return record;
        }

        private void AppendExtent(PendingFile file, Record record)
        {
            // A section can use fewer bytes than its allocation. Join the recorded bytes, excluding its padding.
            var extent = Extent(record);
            if (extent.Length != 0) file.Extents.Add(extent);
            file.Length = checked(file.Length + record.Bytes);
        }

        private void CountMetadataSectors(int count)
        {
            metadataSectors += count;
            if (metadataSectors > MaxRecords) throw new InvalidDataException("ISO 9660 目录与续接扇区数超过上限。");
        }

        private long DataOffset(Record record) => ((long)record.Lba + record.AttributesBlocks) * volume.BlockBytes;

        private DiscExtent Extent(Record record)
        {
            // Empty entries can omit an allocated block entirely.
            if (record.Bytes == 0 && record.Lba == 0 && record.AttributesBlocks == 0) return new DiscExtent(0, 0);
            return new DiscExtent(LogicalOffset(record.Lba, (long)record.AttributesBlocks * volume.BlockBytes, record.Bytes), record.Bytes);
        }

        private long LogicalOffset(uint lba, long displacement, long length)
        {
            long offset = (long)lba * volume.BlockBytes + displacement;
            if (offset < volumeBase || offset > volume.Bytes || length > volume.Bytes - offset)
                throw new InvalidDataException("ISO 9660 区段超出当前卷的数据轨道。");
            return offset - volumeBase;
        }

        private string DecodeName(ReadOnlySpan<byte> identifier, byte[]? rock, bool directory)
        {
            try
            {
                if (rock != null)
                {
                    try { return Utf8.GetString(rock); }
                    catch (DecoderFallbackException) { return DataJson.Japanese.GetString(rock); }
                }

                string name = volume.JolietLevel > 0
                    ? JolietEncoding.GetString(identifier) : DataJson.Japanese.GetString(identifier);
                if (!directory && name.EndsWith(";1", StringComparison.Ordinal))
                {
                    name = name[..^2];
                    if (name.EndsWith('.')) name = name[..^1];
                }
                return name;
            }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("ISO 9660 文件标识符编码无效。", ex); }
        }

        // IEEE P1281/P1282 SUSP and Rock Ridge. XA volumes keep 14 bytes ahead of their SUSP fields.
        private static int SuspSkip(ReadOnlySpan<byte> use)
        {
            if (use is not [0x53, 0x50, 7, 1, 0xBE, 0xEF, ..] && use.Length >= 14) use = use[14..];
            return use is [0x53, 0x50, 7, 1, 0xBE, 0xEF, var skip, ..] ? skip : -1;
        }

        private RockRidge ReadRockRidge(ReadOnlySpan<byte> use)
        {
            bool nameContinues = false;
            bool hasName = false;
            bool hidden = false;
            uint? child = null;
            Span<byte> name = stackalloc byte[255];
            int nameBytes = 0;
            int continuationCount = 0;
            HashSet<long>? usedContinuations = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                long nextOffset = -1;
                int nextLength = 0;
                while (use.Length >= 4 && use[0] != 0)
                {
                    int length = use[2];
                    if (length < 4 || length > use.Length) throw new InvalidDataException("Rock Ridge 系统使用记录被截断。");
                    var field = use[..length];
                    use = use[length..];
                    if (field[3] != 1) continue;
                    var signature = field[..2];
                    if (signature.SequenceEqual("ST"u8)) break;
                    if (signature.SequenceEqual("NM"u8))
                    {
                        if (length <= 5 || (field[4] & ~1) != 0 || (hasName && !nameContinues) || length - 5 > name.Length - nameBytes)
                            throw new InvalidDataException("Rock Ridge 替代名称无效。");
                        field[5..].CopyTo(name[nameBytes..]);
                        nameBytes += length - 5;
                        hasName = true;
                        nameContinues = (field[4] & 1) != 0;
                    }
                    else if (signature.SequenceEqual("CE"u8))
                    {
                        if (length != 28 || nextOffset >= 0) throw new InvalidDataException("Rock Ridge 续接记录无效。");
                        uint displacement = Both32(field[12..]);
                        uint bytes = Both32(field[20..]);
                        if (displacement >= volume.BlockBytes || bytes is 0 or > 65_536)
                            throw new InvalidDataException("Rock Ridge 续接区段超出上限。");
                        nextLength = (int)bytes;
                        nextOffset = LogicalOffset(Both32(field[4..]), displacement, nextLength);
                    }
                    else if (signature.SequenceEqual("CL"u8))
                    {
                        if (length != 12 || child.HasValue) throw new InvalidDataException("Rock Ridge 目录链接无效。");
                        child = Both32(field[4..]);
                    }
                    else if (signature.SequenceEqual("RE"u8) || signature.SequenceEqual("SL"u8))
                    {
                        hidden = true;
                    }
                }

                if (nextOffset < 0) break;
                usedContinuations ??= [];
                if (++continuationCount > 8 || !usedContinuations.Add(nextOffset))
                    throw new InvalidDataException("Rock Ridge 续接区段存在循环或超过上限。");
                CountMetadataSectors((int)((nextOffset % SectorBytes + nextLength + SectorBytes - 1) / SectorBytes));
                byte[] continuation = new byte[nextLength];
                sectors.ReadExactly(nextOffset, continuation, token);
                use = continuation;
            }

            if (nameContinues) throw new InvalidDataException("Rock Ridge 替代名称被截断。");
            return new RockRidge(hasName ? name[..nameBytes].ToArray() : null, child, hidden);
        }
    }

    private sealed record VolumeDescriptor(long Bytes, int BlockBytes, int Number, int JolietLevel, Record Root);

    private readonly record struct Record(uint Lba, int AttributesBlocks, uint Bytes, byte Flags, int NameBytes, int SystemUse)
    {
        internal bool IsDirectory => (Flags & 2) != 0;
        internal bool IsAssociated => (Flags & 4) != 0;
        internal bool MoreExtents => (Flags & 0x80) != 0;
    }

    private readonly record struct RockRidge(byte[]? Name, uint? Child, bool Hidden);

    private sealed record PendingFile(byte[] Identifier, string Name)
    {
        internal List<DiscExtent> Extents { get; } = [];
        internal long Length;
    }
}
