using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace BlueBox.Core;

internal static class YpfArchive
{
    private const int HeaderSize = 32;
    internal const int MpegPackProbeSize = HeaderSize;
    private const int NameHeaderSize = 5;
    private const int StandardTailSize = 18;
    private const int CompressionLimit = 128 * 1024 * 1024;
    private const int IndexLimit = 32 * 1024 * 1024;
    private const uint Multiplier = 0x5bd1e995;
    private enum Checksum { Adler32, Crc32, Murmur2 }
    private readonly record struct Layout(int OffsetBytes, int ExtraBytes = 0)
    {
        internal int TailSize => StandardTailSize + OffsetBytes - sizeof(uint) + ExtraBytes;
    }
    private readonly record struct NameStart(byte Key, Checksum Algorithm, int Length);
    private readonly record struct IndexError(int VerifiedNames, string Message);
    private sealed record Entry(string Name, long Offset, uint Stored, uint Original, bool Packed, uint Checksum);
    private sealed record DirectoryData(bool Movie, Checksum StoredHash, List<Entry> Entries, List<string> Warnings);

    // A few distributions place an MPEG-1/2 program stream in a file named .ypf.
    internal static bool IsMpegPack(ReadOnlySpan<byte> data)
    {
        if (data.Length < MpegPackProbeSize || !data[..4].SequenceEqual(new byte[] {0, 0, 1, 0xba})) return false;
        int next;
        if ((data[4] & 0xf1) == 0x21 && (data[6]&1)!=0 && (data[8]&1)!=0 && (data[11]&1)!=0) next=12;
        else if ((data[4]&0xc4)==0x44 && (data[6]&4)!=0 && (data[8]&4)!=0 && (data[9]&1)!=0 && (data[12]&3)==3)
            next=14+(data[13]&7);
        else return false;
        return data.Length >= next+4 && data[next]==0 && data[next+1]==0 && data[next+2]==1 && data[next+3]>=0xbb;
    }

    internal static (int Count, string Warning) Probe(string path, CancellationToken token)
    {
        try {
            using var input=File.OpenRead(path);
            var directory=ReadDirectory(input,path,token);
            return (directory.Movie ? 1 : directory.Entries.Count, string.Join("；",directory.Warnings.Take(3)));
        } catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException) {
            return (0,e.Message);
        }
    }

    internal static IEnumerable<ResourceSlice> Read(string path,List<string> warnings,CancellationToken token)
    {
        using var input=File.OpenRead(path);
        DirectoryData? directory=null;
        try { directory=ReadDirectory(input,path,token); }
        catch (Exception e) when(e is InvalidDataException or IOException or ArgumentException) {
            warnings.Add(Path.GetFileName(path)+"："+e.Message);
        }
        if(directory==null)yield break;
        warnings.AddRange(directory.Warnings.Select(w=>Path.GetFileName(path)+"："+w));
        if(directory.Movie) {
            yield return new(path,Path.ChangeExtension(Path.GetFileName(path),".mpg"),0,input.Length);
            yield break;
        }
        foreach(var entry in directory.Entries.OrderBy(e=>e.Offset)){
            token.ThrowIfCancellationRequested();
            ResourceSlice? slice=null;
            try {
                input.Position=entry.Offset;
                byte[]? output=null;
                if(entry.Packed){
                    byte[] packed=new byte[(int)entry.Stored];
                    input.ReadExactly(packed);
                    if(Digest(packed,directory.StoredHash)!=entry.Checksum)throw new InvalidDataException("存储数据校验不符。");
                    if(packed.Length<6)throw new InvalidDataException("zlib 数据不完整。");
                    using var decoder=new ZLibStream(new MemoryStream(packed),CompressionMode.Decompress);
                    output=new byte[(int)entry.Original];
                    for(int at=0;at<output.Length;at+=65536){
                        token.ThrowIfCancellationRequested();
                        decoder.ReadExactly(output.AsSpan(at,Math.Min(65536,output.Length-at)));
                    }
                    if(decoder.ReadByte()!=-1 || Adler(output)!=BinaryPrimitives.ReadUInt32BigEndian(packed.AsSpan(packed.Length-4)))
                        throw new InvalidDataException("zlib 输出长度或 Adler-32 校验不符。");
                } else if (StoredDigest(input,entry.Stored,directory.StoredHash,token)!=entry.Checksum)
                    throw new InvalidDataException("存储数据校验不符。");
                slice=new(path,entry.Name,entry.Offset,entry.Stored,output);
            } catch (Exception e) when (e is IOException or InvalidDataException) {
                warnings.Add(Path.GetFileName(path)+"/"+entry.Name+"："+e.Message);
            }
            if(slice!=null)yield return slice;
        }
    }

    private static DirectoryData ReadDirectory(Stream input,string path,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        byte[] header=new byte[HeaderSize];input.ReadExactly(header);
        if(!header.AsSpan(0,4).SequenceEqual("YPF\0"u8)){
            if(Path.GetExtension(path).Equals(".ypf",StringComparison.OrdinalIgnoreCase)&&IsMpegPack(header))
                return new(true,Checksum.Adler32,[],[]);
            throw new InvalidDataException("文件头与 YPF、MPEG-PS 均不匹配。");
        }
        uint version = U32(header, 4), count = U32(header, 8), headerSize = U32(header, 12);
        if (version is < 200 or >= 1000)
            throw new InvalidDataException($"YPF 0x{version:X} 超出已知 0.x 目录版本范围。");
        if (count is 0 or > 200000) throw new InvalidDataException("YPF 条目数异常。");

        // Public YPF uses 18/22 byte tails and two conventions for the declared directory size.
        // The GARbro v222 layout adds eight bytes after its 32-bit offset. A version only orders candidates.
        // https://github.com/shimamura-sakura/yuri/blob/main/yuri.md#ypf-archive
        // https://github.com/morkt/GARbro/blob/master/ArcFormats/YuRis/ArcYPF.cs
        int rows = (int)count;
        const int smallestEntry = NameHeaderSize + StandardTailSize + 1;
        long[] sizes = version < 300 ? [headerSize, headerSize - (long)HeaderSize] : [headerSize - (long)HeaderSize, headerSize];
        int[] limits = sizes.Where(size => size >= rows * smallestEntry && size <= IndexLimit && size <= input.Length - HeaderSize)
            .Select(size => (int)size).ToArray();
        if (limits.Length == 0) throw new InvalidDataException("YPF 索引边界异常或目录被截断。");
        byte[] index = new byte[limits.Max()];
        input.ReadExactly(index);
        int firstRoom = Math.Min(255, index.Length - rows * smallestEntry + 1);
        var starts = FindNameStarts(index.AsSpan(NameHeaderSize, firstRoom), U32(index, 0), token);
        Layout[] layouts = version switch
        {
            0xde => [new(4, 8), new(4), new(8)],
            >= 477 => [new(8), new(4)],
            _ => [new(4), new(8)],
        };
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        DirectoryData? directory = null;
        var best = new IndexError(0, "首项名称的 XOR、长度码表或校验值无法核验。");
        foreach (int limit in limits)
        foreach (var layout in layouts)
        foreach (var start in starts)
        {
            if (start.Length > NameRoom(limit, rows, layout)) continue;
            var (candidate, error) = ReadIndex(index.AsSpan(0, limit), rows, input.Length, folder, layout, start, token);
            if (candidate is null)
            {
                if (error.VerifiedNames > best.VerifiedNames) best = error;
                continue;
            }
            if (directory != null) throw new InvalidDataException($"YPF 0x{version:X} 存在多个可成立的目录解释。");
            directory = candidate;
        }
        return directory ?? throw new InvalidDataException($"YPF 0x{version:X}：{best.Message}");
    }

    private static int NameRoom(int remaining, int entries, Layout layout) =>
        Math.Min(255, remaining - entries * (NameHeaderSize + layout.TailSize + 1) + 1);

    private static List<NameStart> FindNameStarts(ReadOnlySpan<byte> encoded, uint expected, CancellationToken token)
    {
        var starts = new List<NameStart>();
        Span<byte> decoded = stackalloc byte[255];
        // A key is a candidate only when it yields a name matching an on-disk checksum. The
        // complete index must confirm the same key and hash algorithm, regardless of extensions.
        for (int key = 255; key >= 0; key--)
        {
            token.ThrowIfCancellationRequested();
            DecodeName(encoded, decoded, (byte)key);
            uint crc = 0, a = 1, b = 0;
            for (int length = 1; length <= encoded.Length; length++)
            {
                ReadOnlySpan<byte> last = decoded.Slice(length - 1, 1);
                crc = CatalogArchives.Crc32(last, crc);
                a += last[0];
                b += a;
                if (crc == expected) starts.Add(new((byte)key, Checksum.Crc32, length));
                if ((b % 65521 << 16 | a) == expected) starts.Add(new((byte)key, Checksum.Adler32, length));
                if (Hash(decoded[..length]) == expected) starts.Add(new((byte)key, Checksum.Murmur2, length));
            }
        }
        return starts;
    }

    private static (DirectoryData? Directory, IndexError Error) ReadIndex(ReadOnlySpan<byte> index, int count, long fileLength,
        string folder, Layout layout, NameStart start, CancellationToken token)
    {
        var entries = new List<Entry>(count);
        var warnings = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lengths = new byte[256];
        var usedLengths = new bool[256];
        Span<byte> decoded = stackalloc byte[255];
        int dataStart = HeaderSize + index.Length;
        int at = 0;
        for (int item = 0; item < count; item++)
        {
            token.ThrowIfCancellationRequested();
            int room = NameRoom(index.Length - at, count - item, layout);
            if (room < 1) return (null, new(item, $"第 {item + 1} 项目录被截断。"));
            uint nameHash = U32(index, at);
            byte code = index[at + 4];
            int established = lengths[code];
            int length = item == 0 ? start.Length : established;
            if (length > room) return (null, new(item, $"第 {item + 1} 项名称越出索引。"));
            DecodeName(index.Slice(at + NameHeaderSize, length == 0 ? room : length), decoded, start.Key);
            if (length == 0) length = VerifiedNameLength(decoded[..room], start.Algorithm, nameHash);
            if (length == -1) return (null, new(item, $"第 {item + 1} 项名称边界不唯一。"));
            if (length == 0 || Digest(decoded[..length], start.Algorithm) != nameHash)
                return (null, new(item, $"第 {item + 1} 项名称校验或长度码表不符。"));
            if (established == 0)
            {
                if (usedLengths[length]) return (null, new(item + 1, $"第 {item + 1} 项名称长度码表非一一映射。"));
                lengths[code] = (byte)length;
                usedLengths[length] = true;
            }

            string name;
            try
            {
                name = DataJson.Japanese.GetString(decoded[..length]).Replace('\\', '/');
                SafeFiles.Child(folder, name);
            }
            catch (DecoderFallbackException)
            {
                return (null, new(item + 1, $"第 {item + 1} 项名称不是有效 CP932。"));
            }
            catch (Exception error) when (error is InvalidDataException or ArgumentException)
            {
                return (null, new(item + 1, $"第 {item + 1} 项相对路径异常：{error.Message}"));
            }
            if (!names.Add(name)) return (null, new(item + 1, "YPF 存在重复相对路径：" + name));
            if (directories.Contains(name)) return (null, new(item + 1, "YPF 文件路径与目录冲突：" + name));
            for (int slash = name.IndexOf('/'); slash >= 0; slash = name.IndexOf('/', slash + 1))
            {
                string parent = name[..slash];
                if (names.Contains(parent)) return (null, new(item + 1, "YPF 文件路径与目录冲突：" + parent));
                directories.Add(parent);
            }

            var tail = index.Slice(at + NameHeaderSize + length, layout.TailSize);
            byte packed = tail[1];
            uint original = U32(tail, 2), stored = U32(tail, 6), checksum = U32(tail, layout.TailSize - sizeof(uint));
            ulong offset = layout.OffsetBytes == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(tail[10..]) : U32(tail, 10);
            at += NameHeaderSize + length + layout.TailSize;
            if (offset < (ulong)dataStart || offset > (ulong)fileLength || stored > (ulong)fileLength - offset)
                return (null, new(item + 1, $"第 {item + 1} 项数据越出封包。"));
            if (packed > 1 || (packed == 0 && original != stored) || (packed == 1 && (original > CompressionLimit || stored > CompressionLimit)))
                warnings.Add(name + "：存储方式或展开长度不受支持。");
            else entries.Add(new(name, (long)offset, stored, original, packed == 1, checksum));
        }
        if (at != index.Length) return (null, new(count, "YPF 索引结束位置与表头不符。"));
        Checksum storedHash = start.Algorithm == Checksum.Murmur2 ? Checksum.Murmur2 : Checksum.Adler32;
        return (new(false, storedHash, entries, warnings), default);
    }

    private static void DecodeName(ReadOnlySpan<byte> source, Span<byte> destination, byte key)
    {
        for (int index = 0; index < source.Length; index++) destination[index] = (byte)(source[index] ^ key);
    }

    private static int VerifiedNameLength(ReadOnlySpan<byte> decoded, Checksum algorithm, uint expected)
    {
        int match = 0;
        for (int length = 1; length <= decoded.Length; length++)
        {
            if (Digest(decoded[..length], algorithm) != expected) continue;
            if (match != 0) return -1;
            match = length;
        }
        return match;
    }

    private static uint Digest(ReadOnlySpan<byte> bytes, Checksum algorithm) => algorithm switch
    {
        Checksum.Crc32 => CatalogArchives.Crc32(bytes, 0),
        Checksum.Murmur2 => Hash(bytes),
        _ => Adler(bytes),
    };

    private static uint U32(ReadOnlySpan<byte> data,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
    private static uint Mix(uint hash,uint word)
    {
        word=unchecked(word*Multiplier);
        word^=word>>24;
        return unchecked(hash*Multiplier) ^ unchecked(word*Multiplier);
    }
    private static uint Tail(uint hash,ReadOnlySpan<byte> tail)
    {
        for(int i=0;i<tail.Length;i++)hash^=(uint)tail[i]<<(8*i);
        if(tail.Length!=0)hash=unchecked(hash*Multiplier);
        hash^=hash>>13;hash=unchecked(hash*Multiplier);
        return hash^(hash>>15);
    }
    internal static uint Hash(ReadOnlySpan<byte> bytes)
    {
        uint hash=(uint)bytes.Length;
        while(bytes.Length>=4){hash=Mix(hash,BinaryPrimitives.ReadUInt32LittleEndian(bytes));bytes=bytes[4..];}
        return Tail(hash,bytes);
    }
    private static uint StoredDigest(Stream stream,uint size,Checksum algorithm,CancellationToken token)
    {
        uint hash=algorithm==Checksum.Murmur2 ? size : 1;
        var buffer=System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try {
            while(size>0){
                token.ThrowIfCancellationRequested();
                int n=(int)Math.Min(65536U,size);stream.ReadExactly(buffer.AsSpan(0,n));size-=(uint)n;
                if (algorithm != Checksum.Murmur2)
                {
                    hash=Adler(buffer.AsSpan(0,n),hash);
                    continue;
                }
                int at=0;
                for(;at<=n-4;at+=4)hash=Mix(hash,U32(buffer,at));
                if(size==0)return Tail(hash,buffer.AsSpan(at,n-at));
            }
            return algorithm==Checksum.Murmur2 ? Tail(hash,[]) : hash;
        }finally{System.Buffers.ArrayPool<byte>.Shared.Return(buffer);}
    }
    private static uint Adler(ReadOnlySpan<byte> data,uint initial=1)
    {
        uint a=initial&0xffff,b=initial>>16;
        while(!data.IsEmpty){
            int n=Math.Min(5552,data.Length);
            foreach(byte item in data[..n]){a+=item;b+=a;}
            data=data[n..];a%=65521;b%=65521;
        }
        return b<<16|a;
    }
}
