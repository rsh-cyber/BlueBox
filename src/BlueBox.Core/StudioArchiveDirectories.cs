using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadStudioContainer(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case "ARC/DAF": CadathDaf(r);break;
            case "PAC/ADS": AdsDirectory(r);break;
            case "AAR": AliceAar(r);break;
            case "AMI": Amaterasu(r);break;
            case "PK/BANANA": BananaPack(r);break;
            case "PAK/CHERRY":case "PAK/CHERRY2": CherryPack(r,tag=="PAK/CHERRY2");break;
            case "FPK": InterheartPack(r);break;
            case "TPF": GigaTpf(r);break;
            case "AAP": Aquarium(r);break;
            default:ReadArchiveDirectoryExtensions(r,tag);break;
        }
    }

    private static void CadathDaf(DirectoryReader r)
    {
        int count=Count(r.Dword(4));long data=8+count*32L;
        for(int i=0;i<count;i++)
        {
            var row=r.Read(8+i*32L,32);
            string name=CString(row.AsSpan(8));
            long pos=U32(row),size=U32(row.AsSpan(4));
            Check(pos>=data && pos<=r.Length-size);
            var mode=size>16 && name.EndsWith(".snr",StringComparison.OrdinalIgnoreCase) &&
                At(r.Read(pos,4),"SNR\x1a"u8)?Storage.CadathScript:Storage.Plain;
            r.Add(name,pos,size,mode);
        }
    }

    private static byte[] RestoreCadath(byte[] data,CancellationToken token)
    {
        var segment=data.AsSpan(12);
        byte k=0x84;
        for(int i=0;i<segment.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            segment[i]-=k;
            k+=(byte)(0x99*(((i&15)+2)/3));
        }
        LegacyCompression.ApplyCadathWords(segment,token);
        return LegacyCompression.Inflate(segment[4..],token);
    }

    private static void AdsDirectory(DirectoryReader r)
    {
        int size=checked((int)r.Dword(0));Check(size>=272 && size<r.Length);
        byte[] index=r.Read(0,size);
        var visited=new HashSet<int>();
        Read(4,"",0);

        void Read(int start,string parent,int depth)
        {
            Check(depth<16 && start>=4 && start<=index.Length-8 && visited.Add(start));
            int groups=checked((int)U32(index.AsSpan(start))),count=checked((int)U32(index.AsSpan(start+4)));
            Check(groups<=512 && count<=200000);
            int cursor=start+8;
            if(depth==0){_ = ReadName(cursor);cursor+=260;}
            for(int i=0;i<count;i++)
            {
                string name=parent+ReadName(cursor);
                cursor+=260;Check(cursor<=index.Length-12);
                long len=U32(index.AsSpan(cursor)),offset=U32(index.AsSpan(cursor+4)),codec=U32(index.AsSpan(cursor+8));
                Check(offset>=size && offset<=r.Length-len && codec<=1);
                r.Add(name,offset,len,codec==1?Storage.AdsRle:Storage.Plain);
                cursor+=12;
            }
            for(int i=0;i<groups;i++)
            {
                Check(cursor<=index.Length-4);
                int at=checked((int)U32(index.AsSpan(cursor)));cursor+=4;
                string name=ReadName(cursor);cursor+=260;
                Read(at,parent+name+"/",depth+1);
            }
        }
        string ReadName(int at)
        {
            Check(at<=index.Length-260);
            var field=index.AsSpan(at,260);
            int length=field.IndexOf((byte)0);
            Check(length>0);
            byte[] name=new byte[length];
            for(int j=0;j<name.Length;j++)name[j]=(byte)(field[j]^255);
            return CString(name);
        }
    }

    private static byte[] RestoreAds(byte[] data,CancellationToken token)
    {
        using var output=new MemoryStream();
        ReadOnlySpan<byte> triplet=[0,0,0];
        for(int at=0;at<data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int mode=data[at++];
            if(mode==0)
            {
                int length=Math.Min(3,data.Length-at);
                triplet=data.AsSpan(at,length);
                output.Write(triplet);at+=length;
            }
            else
            {
                Check(at<=data.Length-4 && triplet.Length>0);
                int count=checked((int)U32(data.AsSpan(at)));at+=4;
                Check(count>0 && output.Length+((long)count-1)*triplet.Length<=LegacyCompression.MaxOutput);
                for(int i=1;i<count;i++)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    output.Write(triplet);
                }
            }
            Check(output.Length<=LegacyCompression.MaxOutput);
        }
        return output.ToArray();
    }

    private static void AliceAar(DirectoryReader r)
    {
        int count=Count(r.Dword(8));
        long at=12;
        long firstPayload=r.Length;
        for(int i=0;i<count;i++)
        {
            var row=r.Read(at,12);
            long offset=U32(row),size=U32(row.AsSpan(4));
            firstPayload=Math.Min(firstPayload,offset);
            string name=r.CString(at+12,firstPayload);
            at+=13+Japanese.GetByteCount(name);
            Check(at<=firstPayload && offset<=r.Length-size);
            if(size>16 && At(r.Read(offset,4),"ZLB\0"u8))
            {
                uint decoded=r.Dword(offset+8),packed=r.Dword(offset+12);
                Check(packed<=size-16);
                r.Add(name,offset+16,packed,Storage.Zlib,checked((int)decoded));
            }
            else r.Add(name,offset,size);
        }
    }

    private static void Amaterasu(DirectoryReader r)
    {
        int count=Count(r.Dword(4));long start=r.Dword(8);
        Check(16+count*16L<=start && start<r.Length);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(16+i*16L,16);
            long pos=U32(row.AsSpan(4)),decoded=U32(row.AsSpan(8)),packed=U32(row.AsSpan(12));
            Check(pos>=start && pos<=r.Length-4);
            uint type=r.Dword(pos);
            string extension=type==0x00524353?".scr":packed>0 || type==0x00505247?".grp":".dat";
            r.Add(U32(row).ToString("x8",System.Globalization.CultureInfo.InvariantCulture)+extension,
                pos,packed>0?packed:decoded,packed>0?Storage.Zlib:Storage.Plain,checked((int)decoded));
        }
    }

    private static void BananaPack(DirectoryReader r)
    {
        int count=Count(r.Dword(0));
        long at=4,first=r.Length;
        for(int i=0;i<count;i++)
        {
            int length=r.Byte(at++);
            Check(length>0 && at+length+8<=first);
            byte[] name=r.Read(at,length);
            for(int j=0;j<length;j++)
            {
                name[j]-=(byte)(length+1-j);
                Check(name[j] is >=32 and <253);
            }
            at+=length;
            var record=r.Read(at,8);
            long pos=BinaryPrimitives.ReadUInt32BigEndian(record),n=BinaryPrimitives.ReadUInt32BigEndian(record.AsSpan(4));
            at+=8;first=Math.Min(first,pos);
            Check(first>=at);
            string ntext=CString(name);
            r.Add(ntext,pos,n,ntext.EndsWith(".scr",StringComparison.OrdinalIgnoreCase)?Storage.Lzss:Storage.Plain);
        }
    }

    private static void CherryPack(DirectoryReader r,bool newer)
    {
        int count,baseOffset;
        byte[] index;
        bool mappedPayload=false;
        if(!newer)
        {
            count=Count(r.Dword(0));baseOffset=checked((int)r.Dword(4));
            Check(baseOffset==8+count*24 && baseOffset<r.Length);
            index=r.Read(8,count*24);
        }
        else
        {
            var stamp=r.Read(0,16);
            Check(At(stamp,"CHERRY PACK 2.0\0"u8) || At(stamp,"CHERRY PACK 3.0\0"u8));
            bool compressed=r.Dword(16)!=0;
            uint countField=r.Dword(20),baseField=r.Dword(24);
            bool Valid(uint n,uint start)=>n is >0 and <=200000 && start>28 && start<r.Length &&
                (compressed || stamp[12]!='2' || start==28+n*24);
            bool mappedIndex=!Valid(countField,baseField);
            if(mappedIndex){countField^=0xbc138744;baseField^=0x64e0ba23;}
            Check(Valid(countField,baseField));
            count=(int)countField;baseOffset=checked((int)baseField);
            if(compressed)
            {
                var bytes=r.Read(28,baseOffset-28);
                CherryPairs(bytes);
                index=LegacyCompression.Lzss(bytes,r.Cancellation,count*24);
                mappedPayload=mappedIndex;
            }
            else
            {
                Check(28+count*24<=baseOffset);
                index=r.Read(28,count*24);
            }
        }

        bool graphics=r.Stem.EndsWith("GRP",StringComparison.OrdinalIgnoreCase);
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(i*24,24);
            string name=CString(row[..16]);
            long pos=baseOffset+(long)U32(row[16..]),size=U32(row[20..]);
            Check(pos<=r.Length-size);
            if(graphics)name=Path.ChangeExtension(name,".grp");
            else if(!mappedPayload)name=r.Auto(name,pos,size);
            var method=mappedPayload && size>=24?Storage.CherryPrefix:
                size>=104 && At(r.Read(pos,13),"GsWIN SC File"u8)?Storage.CherryScript:Storage.Plain;
            r.Add(name,pos,size,method);
        }
    }

    private static void CherryPairs(Span<byte> data)
    {
        for(int i=0;i+1<data.Length;i+=2)
            (data[i],data[i+1])=((byte)(data[i+1]^204),(byte)(data[i]^51));
    }

    private static byte[] RestoreCherry(byte[] data,Storage mode,CancellationToken token)
    {
        if(mode==Storage.CherryPrefix)
        {
            CherryHeader(data);
            CherryPayload(data.AsSpan(24),token);
        }
        else
        {
            long at=104L+U32(data.AsSpan(92)),count=U32(data.AsSpan(96));
            if(at<=data.Length-count)
                for(int i=0;i<count;i++)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    data[(int)at+i]^=(byte)i;
                }
        }
        return data;
    }


    internal static void CherryHeader(Span<byte> data)
    {
        ReadOnlySpan<int> offsets=[0,4,16];
        ReadOnlySpan<uint> keys=[0xa53cc35a,0x35421005,0xcf42355d];
        for(int i=0;i<offsets.Length;i++)
        {
            var word=data.Slice(offsets[i],4);
            BinaryPrimitives.WriteUInt32LittleEndian(word,U32(word)^keys[i]);
        }
    }

    internal static void CherryPayload(Span<byte> data,CancellationToken token)
    {
        for(int i=0;i+1<data.Length;i+=2)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            (data[i],data[i+1])=((byte)(data[i+1]^204),(byte)(data[i]^51));
        }
    }

    private static readonly Encoding InterheartNameFallback = Encoding.GetEncoding(932,
        EncoderFallback.ExceptionFallback, new DecoderReplacementFallback("\uFFFD"));

    private static void InterheartPack(DirectoryReader r)
    {
        uint field = r.Dword(0);
        if ((field & 0x20000000) != 0)
            throw new InvalidDataException($"FPK 文件头 0x{field:X8} 含 0x20000000 扩展标志，目录结构待真实样本核验。");

        int count = Count(field & 0x7fffffff);
        bool encrypted = (field & 0x80000000) != 0;
        if (encrypted)
        {
            long footer = r.Length - 8;
            if (footer < 4) throw new InvalidDataException("FPK 加密目录缺少完整的尾部索引信息。");
            long start = r.Dword(r.Length - 4);
            int indexSize = count * 36;
            long end = start + indexSize;
            if (start < 4 || end > footer) throw new InvalidDataException("FPK 加密索引范围超出尾部边界。");

            byte[] mask = r.Read(footer, 4), index = r.Read(start, indexSize);
            for (int i = 0; i < index.Length; i++) index[i] ^= mask[i & 3];
            Parse(index, 36, 24, start, end, footer);
            return;
        }

        Entry[]? shortRows = null;
        InvalidDataException? shortError = null;
        try
        {
            if (!ParsePlain(16) || r.Rows[0].Offset < 4 + count * 32L) return;
            shortRows = r.Rows.ToArray();
        }
        catch (InvalidDataException error) { shortError = error; }

        r.Rows.Clear();
        try
        {
            // A recognized extension in a longer name distinguishes it from padding
            // when both directory layouts otherwise validate.
            if (ParsePlain(24) || shortRows == null) return;
        }
        catch (InvalidDataException error)
        {
            if (shortError != null)
                throw new InvalidDataException($"FPK 明文目录的两种文件名宽度均未通过验证（16 字节 {shortError.Message}；24 字节 {error.Message}）。");
        }
        r.Rows.Clear();
        r.Rows.AddRange(shortRows!);

        bool ParsePlain(int nameWidth)
        {
            int stride = nameWidth + 8;
            int size = stride * count;
            long end = 4 + size;
            if (end > r.Length) throw new InvalidDataException("索引表超出文件长度。");
            return Parse(r.Read(4, size), stride, nameWidth, 4, end, r.Length);
        }

        bool Parse(byte[] bytes, int stride, int nameLength, long indexStart, long indexEnd, long dataEnd)
        {
            bool widthEvidence = false;
            for (int i = 0; i < count; i++)
            {
                r.Cancellation.ThrowIfCancellationRequested();
                var row = bytes.AsSpan(i * stride, stride);
                var name = row.Slice(8, nameLength);
                long pos = U32(row), size = U32(row[4..]);
                if (encrypted && pos == 0 && size == 0 && name[0] == 0) continue;

                long end = pos + size;
                if (pos > r.Length - size || (!encrypted && pos < indexEnd) ||
                    (encrypted && size > 0 && (end > dataEnd || (pos < indexEnd && end > indexStart))))
                    throw new InvalidDataException($"FPK 第 {i + 1} 个条目的载荷范围超出边界或与索引重叠（偏移 {pos}，长度 {size}）。");

                string decoded = InterheartName(name);
                if (!encrypted && !widthEvidence && !name[..16].Contains((byte)0))
                    widthEvidence = nameLength == 16 || name[16] != 0 && FpkKnownExtension(decoded) &&
                        !FpkKnownExtension(InterheartNameFallback.GetString(name[..16]).TrimEnd(' ', '.'));

                var mode = size > 8 && At(r.Read(pos, 4), "ZLC2"u8) ? Storage.FpkZlc : Storage.Plain;
                r.Add(decoded, pos, size, mode);
            }
            return widthEvidence;
        }
    }

    private static bool FpkKnownExtension(string name) => Path.GetExtension(name).ToLowerInvariant() is
        ".bmp" or ".kg" or ".ogg" or ".scr" or ".spt" or ".txt" or ".dat" or ".png" or ".wav";

    private static string InterheartName(ReadOnlySpan<byte> encoded)
    {
        string name;
        try { name = CString(encoded); }
        catch (DecoderFallbackException) { name = CString(encoded, encoding: InterheartNameFallback); }

        if (name.EndsWith('/') || name.EndsWith('\\') || name.Any(char.IsControl))
            throw new InvalidDataException("FPK 条目名称包含非法路径字符。");
        string[] parts = name.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = parts[i].TrimEnd(' ', '.');
            if (parts[i].Length == 0) throw new InvalidDataException("FPK 条目名称包含空路径段或目录引用。");

            // Win32 also reserves device names with spaces before the extension.
            int dot = parts[i].IndexOf('.');
            string stem = (dot < 0 ? parts[i] : parts[i][..dot]).TrimEnd(' ');
            if (stem.ToUpperInvariant() is "CONIN$" or "CONOUT$" or "CLOCK$")
                throw new InvalidDataException("FPK 条目名称使用了系统保留名称。");
            if (dot > 0 && parts[i][dot - 1] == ' ')
                CatalogArchives.SafeName(stem);
        }
        return string.Join('/', parts);
    }

    private static byte[] RestoreFpk(byte[] bytes,CancellationToken token)
    {
        for(int depth=0;At(bytes,"ZLC2"u8);depth++)
        {
            Check(depth<8 && bytes.Length>8);
            int size=checked((int)U32(bytes.AsSpan(4)));
            Check(size is >0 and <=LegacyCompression.MaxOutput);
            byte[] next=new byte[size];
            int at=8,write=0;
            while(write<size)
            {
                token.ThrowIfCancellationRequested();
                Check(at<bytes.Length);int flags=bytes[at++];
                for(int bit=128;bit>0 && write<size;bit>>=1)
                {
                    Check(at<bytes.Length);
                    int b=bytes[at++];
                    if((flags&bit)==0){next[write++]=(byte)b;continue;}
                    Check(at<bytes.Length);int x=bytes[at++],back=b+((x&240)<<4);
                    if(back==0)back=4096;
                    int count=Math.Min(3+(x&15),size-write);Check(back<=write);
                    for(int i=0;i<count;i++,write++)next[write]=next[write-back];
                }
            }
            bytes=next;
        }
        return bytes;
    }

    private static void GigaTpf(DirectoryReader r)
    {
        int count=Count(r.Dword(12));long first=16+48L*(count+1);
        for(int i=0;i<count;i++)
        {
            long at=16+48L*i;
            byte[] row=r.Read(at,48);
            int mode=row[35],raw=checked((int)U32(row.AsSpan(44)));
            if(raw==0)continue;
            long pos=U32(row.AsSpan(36)),end=r.Dword(at+84);
            Check(pos>=first && end>=pos && end<=r.Length);
            int intermediate=checked((int)U32(row.AsSpan(40)));
            var method=mode switch { 0=>Storage.Plain,1=>Storage.Lzss,2=>Storage.GigaCompound,_=>Storage.Unsupported };
            r.Add(CString(row.AsSpan(0,32)),pos,end-pos,method,raw,
                mask:method==Storage.GigaCompound?BitConverter.GetBytes(intermediate):null);
        }
    }

    private static void Aquarium(DirectoryReader r)
    {
        long start=r.Dword(16);int count=Count(r.Dword(20));long payload=start+count*48L;
        Check(start>=24 && payload<r.Length);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(start+48L*i,48);
            long pos=payload+U32(row.AsSpan(16)),size=U32(row.AsSpan(24));
            int expanded=checked((int)U32(row.AsSpan(20)));
            r.Add(CString(row.AsSpan(0,16)),pos,size,expanded==0?Storage.Plain:Storage.AquariumLz,expanded);
        }
    }

    private static byte[] RestoreAquarium(byte[] bytes,int size,CancellationToken token)
    {
        Check(size is >0 and <=LegacyCompression.MaxOutput && bytes.Length>=8);
        int packed=checked((int)U32(bytes));Check(packed<=bytes.Length-8);
        return LegacyCompression.ExpandAquarium(bytes.AsSpan(8,packed),size,token);
    }
}
