using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private sealed record SasSection(string Name,long Offset,int Length);

    private static List<SasSection> SasSections(DirectoryReader reader,bool patched=false)
    {
        Check(reader.Length>=12 && At(reader.Read(0,4),patched?"SEP5"u8:"SEC5"u8));
        long at=8;
        var sections=new List<SasSection>();
        while(at<reader.Length)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var key=reader.Read(at,4);
            if(At(key,"ENDS"u8))break;
            Check(key.All(c=>c is >=65 and <=90 or >=48 and <=57));
            int size=checked((int)reader.Dword(at+4));
            Check(at+8<=reader.Length-size && sections.Count<4096);
            sections.Add(new(System.Text.Encoding.ASCII.GetString(key),at+8,size));
            at+=8L+size;
        }
        Check(sections.Count>0);
        return sections;
    }

    private static void ReadSasSec5(DirectoryReader reader)
    {
        foreach(var item in SasSections(reader))
            reader.Add(item.Name,item.Offset,item.Length,item.Name=="CODE"?Storage.SasCode:Storage.Plain,
                role:item.Name is "CODE" or "RESR" or "RES2"?"script":"");
    }

    private static byte[] RestoreSasCode(byte[] data,CancellationToken token)
    {
        byte state=0;
        for(int i=0;i<data.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            int step=data[i]+18;
            data[i]^=state;
            state=unchecked((byte)(state+step));
        }
        return data;
    }

    private static Dictionary<int,string> SasEntryNames(DirectoryReader r,string type)
    {
        string folder=Path.GetDirectoryName(r.PathName)!;
        string? parent=Path.GetDirectoryName(folder);
        string[] locations=parent!=null && (SafeFiles.Within(parent,r.Root) || ScanInventory.Same(parent,r.Root))?
            [folder,parent]:[folder];
        var found=new Dictionary<int,string>();
        var conflicted=new HashSet<int>();
        foreach(string d in locations)
        foreach(string path in Directory.EnumerateFiles(d,"*.sec5").Take(16))
        {
            r.Cancellation.ThrowIfCancellationRequested();
            if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)continue;
            try
            {
                using var file=File.OpenRead(path);
                var sec=new DirectoryReader(file,r.Cancellation);
                foreach(var part in SasSections(sec))
                {
                    if(part.Name is not ("RESR" or "RES2") || part.Length==0)continue;
                    var input=sec.Read(part.Offset,part.Length);
                    var mapping=ReadSasLabels(input,part.Name=="RES2",r.FileName,type,r.Cancellation);
                    foreach(var (slot,name) in mapping)
                    {
                        if(conflicted.Contains(slot))continue;
                        if(found.TryGetValue(slot,out string? old) && !old.Equals(name,StringComparison.Ordinal))
                        {
                            found.Remove(slot);
                            conflicted.Add(slot);
                        }
                        else found[slot]=name;
                    }
                }
            }
            catch(Exception e) when(e is IOException or InvalidDataException or OverflowException or System.Text.DecoderFallbackException){}
        }
        return found;
    }

    private static List<(int Slot,string Name)> ReadSasLabels(byte[] data,bool newTable,string archive,string type,CancellationToken token)
    {
        var cursor=new SasCursor(data);
        ReadOnlySpan<byte> strings=default;
        if(newTable)
            strings=cursor.Bytes(OutputLength(cursor.Dword()));
        int count=Count(cursor.Dword());
        var map=new List<(int,string)>();
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            string name=newTable?cursor.StringRef(strings):cursor.Text();
            _=newTable?cursor.StringRef(strings):cursor.Text();
            string archiveType=newTable?cursor.StringRef(strings):cursor.Text();
            string? path=null;
            int index=-1;
            if(newTable)
            {
                int fields=cursor.Number();
                Check(fields is >=0 and <=64);
                for(int j=0;j<fields;j++)
                {
                    string parameter=cursor.StringRef(strings);
                    if(parameter=="path")path=cursor.StringRef(strings);
                    else if(parameter=="arc-index")index=cursor.Number();
                    else if(parameter=="arc-path" && type=="file-gar")name=cursor.StringRef(strings);
                    else cursor.Ignore();
                }
            }
            else
            {
                int size=checked((int)cursor.Dword());
                var record=new SasCursor(cursor.Bytes(size));
                if(archiveType==type)
                {
                    path=record.Text();
                    index=unchecked((int)record.Dword());
                }
            }
            if(archiveType==type && index>=0 && string.Equals(Path.GetFileName(path),archive,StringComparison.OrdinalIgnoreCase))
                map.Add((index,CatalogArchives.SafeName(type=="file-gar"?name.TrimStart('\\','/'):name)));
        }
        return map;
    }

    private ref struct SasCursor(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data=data;
        private int _at;
        internal int Remaining=>_data.Length-_at;
        internal ReadOnlySpan<byte> Bytes(int size)
        {
            Check(size>=0 && size<=Remaining);
            var result=_data.Slice(_at,size);
            _at+=size;
            return result;
        }
        internal int Byte()=>Bytes(1)[0];
        internal int Word()=>U16(Bytes(2));
        internal uint Dword()=>U32(Bytes(4));
        internal string Text()
        {
            int n=_data[_at..].IndexOf((byte)0);
            Check(n>=0 && n<=4096);
            string result=Japanese.GetString(Bytes(n));
            _=Byte();
            return result;
        }
        internal string StringRef(scoped ReadOnlySpan<byte> strings)
        {
            int kind=Byte();
            Check((kind&248)==144);
            int pos=SignedField(kind);
            Check(pos>=0 && pos<=strings.Length-4);
            int size=checked((int)U32(strings[pos..]));
            Check(size<=4096 && size<=strings.Length-pos-4);
            return Japanese.GetString(strings.Slice(pos+4,size));
        }
        internal int Number()
        {
            int marker=Byte();
            if(marker<32)return (marker&15)-(marker&16);
            Check((marker&248)==128);
            return SignedField(marker);
        }
        internal void Ignore()
        {
            int marker=Byte();
            if(marker>=32)_=SignedField(marker);
        }
        private int SignedField(int marker)
        {
            int length=(marker&7)+1;
            Check(length<=4);
            int result=0;
            for(int i=0;i<length;i++)result|=Byte()<<(8*i);
            int shift=32-length*8;
            return (result<<shift)>>shift;
        }
    }

    private static void ReadSasIar(DirectoryReader reader)
    {
        int version=reader.Word(4);
        int count=Count(reader.Dword(28)),width=version<3?4:8;
        Check(version is >=1 and <=4 && reader.Dword(24)<=count);
        var table=reader.Read(32,width*count);
        long baseOffset=32+width*count;
        int fixedHeader=version==1?48:version<4?64:72;
        var names=SasEntryNames(reader,"file-iar");
        for(int i=0;i<count;i++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            long start=SasIarOffset(table,width,i),end=i+1==count?reader.Length:SasIarOffset(table,width,i+1);
            Check(start>=baseOffset && end>=start && end<=reader.Length);
            string name=names.GetValueOrDefault(i)??$"{reader.Stem}#{i:D5}";
            int kind=end-start<fixedHeader?0:reader.Word(start);
            var storage=kind==0 || (kind&0x1800)!=0?Storage.Unsupported:Storage.SasIarFrame;
            reader.Add(name,start,end-start,storage,bits:fixedHeader);
        }
    }

    private static long SasIarOffset(ReadOnlySpan<byte> data,int width,int row)=>
        width==4?U32(data[(width*row)..]):BinaryPrimitives.ReadInt64LittleEndian(data[(width*row)..]);

    private static byte[] RestoreSasIar(byte[] source,int header,CancellationToken token)
    {
        var data=source.AsSpan();
        Check(header>=48 && source.Length>=header);
        int depth=(U16(data)&62) switch {2=>8,28=>24,60=>32,_=>0};
        int count=OutputLength(U32(data[8..])),colors=checked((int)U32(data[12..]));
        int w=checked((int)U32(data[32..])),h=checked((int)U32(data[36..])),stride=checked((int)U32(data[40..]));
        Check(depth!=0 && w>0 && h>0 && (long)w*h<=16*1024*1024 && stride>=(long)w*(depth/8) &&
            (long)stride*h==count && colors is 0 or 768 or 1024 && colors<=source.Length-header);
        var pixels=data[(header+colors)..];
        byte[] result=new byte[40+colors+count];
        "IAR\0SAS5"u8.CopyTo(result);
        data[32..40].CopyTo(result.AsSpan(8));
        data[24..32].CopyTo(result.AsSpan(16));
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(24),depth);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(28),stride);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(32),colors);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(36),count);
        data.Slice(header,colors).CopyTo(result.AsSpan(40));
        var dest=result.AsSpan(40+colors);
        if(data[3]!=0)ExpandSasIar(pixels,dest,token);
        else
        {
            Check(pixels.Length>=count);
            pixels[..count].CopyTo(dest);
        }
        return result;
    }

    private ref struct SasBits(ReadOnlySpan<byte> data)
    {
        private SasCursor _bytes=new(data);
        private int _code=1;
        internal int Byte()=>_bytes.Byte();
        internal int Bit()
        {
            if(_code==1)_code=0x10000|_bytes.Word();
            int result=_code&1;
            _code>>=1;
            return result;
        }
        internal int Number(int n)
        {
            int value=0;
            for(int i=0;i<n;i++)value=(value<<1)|Bit();
            return value;
        }
    }

    private static void ExpandSasIar(ReadOnlySpan<byte> source,Span<byte> output,CancellationToken token)
    {
        var bits=new SasBits(source);
        int at=0;
        while(at<output.Length)
        {
            token.ThrowIfCancellationRequested();
            if(bits.Bit()==1)
            {
                output[at++]=(byte)bits.Byte();
                continue;
            }
            int distance,count;
            if(bits.Bit()==0)
            {
                bool large=bits.Bit()!=0;
                distance=large?256+(bits.Number(3)<<8)+bits.Byte():1+bits.Byte();
                Check(large || distance!=256);
                count=2;
            }
            else
            {
                int upper=bits.Bit(),offset=1;
                if(bits.Bit()==0)
                {
                    offset=513;
                    if(bits.Bit()==0)
                    {
                        upper=(upper<<1)|bits.Bit();
                        offset=1025;
                        if(bits.Bit()==0)
                        {
                            upper=(upper<<1)|bits.Bit();
                            offset=2049;
                            if(bits.Bit()==0)
                            {
                                offset=4097;
                                upper=(upper<<1)|bits.Bit();
                            }
                        }
                    }
                }
                distance=offset+(upper<<8)+bits.Byte();
                int code=0;
                while(code<6 && bits.Bit()==0)code++;
                count=code switch {<=3=>code+3,4=>7+bits.Bit(),5=>17+bits.Byte(),_=>9+bits.Number(3)};
            }
            Check(distance>0 && distance<=at && count<=output.Length-at);
            for(int i=0;i<count;i++,at++)output[at]=output[at-distance];
        }
    }

    private static bool MaikaMk2Stamp(ReadOnlySpan<byte> data)=>data.Length>=6 && data[4]==48 && data[5]==0 &&
        U32(data) is 0x2e324b4d or 0x2e324c42 or 0x2e314c53 or 0x2e32534c or 0x2e325241 or 0x2e32504d;

    private static void ReadMaikaMk2(DirectoryReader r)
    {
        var header=r.Read(0,22);
        Check(MaikaMk2Stamp(header));
        int count=Count(U32(header.AsSpan(18))),indexSize=OutputLength(U32(header.AsSpan(10)));
        long data=U16(header.AsSpan(8)),at=U32(header.AsSpan(14));
        Check(at>data && data>=22);
        var table=r.Read(at,indexSize);
        bool special=At(header,"AR2."u8);
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for(int block=0;block<512 && r.Rows.Count<count;block++)
        {
            int group=6*block;
            Check(group<=table.Length-6);
            var descriptor=table.AsSpan(group,6);
            int start=checked((int)U32(descriptor)),n=U16(descriptor[4..]);
            Check(start<=table.Length-4 && n<=count-r.Rows.Count);
            if(n==0 && U32(table.AsSpan(start))==uint.MaxValue)break;
            for(int i=0;i<n;i++)
            {
                r.Cancellation.ThrowIfCancellationRequested();
                Check(start<=table.Length-9);
                long pos=data+U32(table.AsSpan(start)),size=U32(table.AsSpan(start+4));
                int chars=table[start+8];
                start+=9;
                Check(chars!=0 && chars<=table.Length-start && pos<=at-size);
                var name=CString(table.AsSpan(start,chars));
                Check(names.Add(name));
                int stamp=size>=10?r.Word(pos):0;
                bool compressed=stamp is 0x3143 or 0x3144 or 0x3145 or 0x3146;
                var storage=!compressed?Storage.Plain:Storage.MaikaMk2Payload;
                r.Add(name,pos,size,storage,key:(byte)(special?1:0));
                start+=chars;
            }
        }
        Check(r.Rows.Count==count);
    }

    private static byte[] RestoreMaikaMk2(byte[] data,Entry row,CancellationToken token)
    {
        int count=OutputLength(U32(data.AsSpan(2))),prefix=row.Key==0?14:15;
        Check(data.Length>=10 && count>=prefix && count<=data.Length-10);
        var compressed=data.AsSpan(10,count);
        if(U16(data)==0x3145)
        {
            int p=row.Key==0?11:13,q=row.Key==0?12:14;
            (compressed[7],compressed[p])=(compressed[p],compressed[7]);
            (compressed[9],compressed[q])=(compressed[q],compressed[9]);
        }
        var result=LegacyCompression.Lzss(compressed,token);
        bool v1=At(result,"BPR01"u8),v2=At(result,"BPR02"u8);
        if(!v1 && !v2)return result;
        var body=new SasCursor(result.AsSpan(5));
        using var output=new MemoryStream();
        while(body.Remaining>0)
        {
            token.ThrowIfCancellationRequested();
            int command=body.Byte();
            if(command==255)break;
            int n=OutputLength(body.Dword());
            Check(output.Length+n<=LegacyCompression.MaxOutput);
            if(command==(v1?1:3))
            {
                byte value=(byte)body.Byte();
                for(int i=0;i<n;i++)
                {
                    if((i&65535)==0)token.ThrowIfCancellationRequested();
                    output.WriteByte(value);
                }
            }
            else output.Write(body.Bytes(n));
        }
        return output.ToArray();
    }

    private static void ReadStrikesIndex(DirectoryReader reader)
    {
        Check(reader.Length>144);
        long trailer=reader.Length-104;
        int seed=BinaryPrimitives.ReadInt32BigEndian(reader.Read(trailer,4));
        var footer=reader.Read(trailer+4,100);
        RestoreStrikesFooter(footer,seed);
        uint endMark=(uint)(footer[1]|footer[2]<<8|footer[0]<<16|footer[3]<<24);
        Check((endMark^0xdefd32d3)==Big32(footer.AsSpan(24)));
        long index=Big32(footer.AsSpan(28));
        Check(index>=0 && index+4<=trailer);
        int outputSize=OutputLength(Big32(reader.Read(index,4)));
        long first=index+4;
        uint marker=Big32(reader.Read(first+32,4));
        int stored=OutputLength(marker&0x7fffffff);
        Check(first+4<=trailer-stored);
        var directory=RestoreStrikesChunk(reader.Read(first,stored+4),32);
        if((marker&0x80000000)!=0)
            directory=LegacyCompression.Lzss(directory,reader.Cancellation,outputSize);
        else Check(directory.Length==outputSize);

        var input=new SasCursor(directory);
        int folders=0;
        while(input.Remaining>0)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            _=input.Bytes(12);
            int count=Count(Big32(input.Bytes(4)));
            Check(count<=input.Remaining/56 && folders<65536);
            for(int i=0;i<count;i++)
            {
                string name=CString(input.Bytes(40));
                long offset=Big32(input.Bytes(4)),size=Big32(input.Bytes(4));
                bool encrypted=input.Dword()!=0;
                uint plain=input.Dword();
                Check(offset<=index-size && size>0);
                bool packed=size!=plain;
                var mode=encrypted || packed?Storage.StrikesPayload:Storage.Plain;
                int expanded=packed?OutputLength(plain):0;
                reader.Add($"{folders:X4}/{name}",offset,size,mode,expanded,key:encrypted?(byte)1:(byte)0);
            }
            folders++;
        }
    }

    private static void RestoreStrikesFooter(byte[] data,int seed)
    {
        Span<int> values=stackalloc int[56];
        values[55]=seed;
        int next=1;
        const int modulus=1000000000;
        for(int i=1;i<55;i++)
        {
            int j=21*i%55;
            values[j]=next;
            next=unchecked(seed-next);
            if(next<0)next+=modulus;
            seed=values[j];
        }
        for(int i=0;i<4;i++)
            for(int j=1;j<=55;j++)
            {
                int offset=j<=24?j+31:j-24;
                int n=unchecked(values[j]-values[offset]);
                values[j]=n<0?n+modulus:n;
            }
        for(int i=0;i<25;i++)
        {
            uint x=Big32(data.AsSpan(4*i))^unchecked((uint)values[i+1]);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4*i),x);
        }
    }

    private static uint Big32(ReadOnlySpan<byte> bytes)=>BinaryPrimitives.ReadUInt32BigEndian(bytes);

    private static byte[] RestoreStrikesChunk(byte[] wire,int removedAt)
    {
        Check(removedAt>=0 && removedAt<=wire.Length-4);
        var result=new byte[wire.Length-4];
        wire.AsSpan(0,removedAt).CopyTo(result);
        wire.AsSpan(removedAt+4).CopyTo(result.AsSpan(removedAt));
        return result;
    }

    private static byte[] RestoreStrikesEntry(byte[] body,Entry entry,CancellationToken token)
    {
        for(int at=Math.Min(32,(body.Length-4)&~3);at>0;at-=4)
        {
            if(Big32(body.AsSpan(at))+4L!=body.Length)continue;
            body=RestoreStrikesChunk(body,at);
            break;
        }
        if(entry.Key!=0)
        {
            int count=Math.Min(16,body.Length);
            uint mask=body.Length>=16?0xc53a9a6cu:0x6c9a3ac5u;
            for(int i=0;i<count;i++)body[i]^=(byte)(mask>>(8*(i&3)));
        }
        return entry.Expanded==0?body:LegacyCompression.Lzss(body,token,entry.Expanded);
    }
}
