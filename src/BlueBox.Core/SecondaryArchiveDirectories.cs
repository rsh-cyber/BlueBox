using System.IO.Compression;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadSecondaryDirectory(DirectoryReader reader,string key)
    {
        switch(key)
        {
            case "BIN/?": IndexedMiscBin(reader);break;
            case "PAK/HCSYSTEM": HcDirectory(reader);break;
            case "DAT/YOX": YoxDirectory(reader);break;
            case "DAT/PITA": ButterflyDirectory(reader);break;
            case "PK/UME": UmeFooter(reader);break;
            case "DAT/ARCH": AngelBankDirectory(reader);break;
            case "IMP": BlackRainbowGallery(reader);break;
            case "SKA/SOHFU": SohfuDirectory(reader);break;
            case "NOR": SophiaDirectory(reader);break;
            case "ARF": LoggDirectory(reader);break;
            case "X/RARE": RareSideDirectory(reader);break;
            default: ReadResourceBundle(reader,key);break;
        }
    }

    private static void IndexedMiscBin(DirectoryReader reader)
    {
        int count=Count(reader.Dword(0));
        long start=4+8L*count;
        Check(start<reader.Length && reader.Dword(4)==start);
        bool messages=reader.Stem.Equals("msg",StringComparison.OrdinalIgnoreCase);
        for(int i=0;i<count;i++)
        {
            long field=4+8L*i,at=reader.Dword(field),size=reader.Dword(field+4);
            string name=AssetOrdinal(reader.Stem,i,5);
            Check(at>=start && at<=reader.Length-4);
            if(messages)
            {
                int packed=OutputLength(reader.Dword(at));
                reader.Add(name,at+4,packed,Storage.Lzss,OutputLength((uint)size));
                continue;
            }
            Check(size>=8 && at<=reader.Length-size);
            long skip=reader.Dword(at+4);
            if(skip>size || size>=12 && skip+8<=size &&
               At(reader.Read(at,4),"RIFF"u8) && At(reader.Read(at+8,4),"WAVE"u8))
            {
                reader.Add(name,at,size);
                continue;
            }
            Check(size>=12 && skip>=12);
            uint length=reader.Dword(at+8);
            long kind=length>>30;
            length&=0x3fffffff;
            if(kind!=0)
            {
                Check(length<=size-skip);
                reader.Add(reader.Auto(name,at+skip,length),at+skip,length);
            }
            else
            {
                Check(skip<=size-4);
                int stored=OutputLength(reader.Dword(at+skip));
                Check(stored<=size-skip-4);
                long data=at+skip+4;
                if(stored>=5 && (reader.Byte(data)&15)==15)
                    name=reader.Auto(name,data+1,Math.Min(8,stored-1));
                reader.Add(name,data,stored,Storage.Lzss,OutputLength(length));
            }
        }
    }

    private static void HcDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(4)),flag=reader.Byte(8);
        Check(flag<=1);
        const int table=12;
        int width=CheckFirst(44)?44:CheckFirst(76)?76:0;
        Check(width>0);
        long end=table+(long)width*count;
        var fields=reader.Read(table,width*count);
        if(flag!=0)
            for(int i=0;i<fields.Length;i++)
            {
                if((i&0xffff)==0)reader.Cancellation.ThrowIfCancellationRequested();
                fields[i]=(byte)((fields[i]>>4)|(fields[i]<<4));
            }
        for(int at=0;at<fields.Length;at+=width)
        {
            var row=fields.AsSpan(at,width);
            int label=width-12;
            string name=width==44?CString(row[..label]):CStringUtf16(row[..label]);
            uint expanded=U32(row[label..]),stored=U32(row[(label+4)..]),offset=U32(row[(label+8)..]);
            Check(offset>=end);
            reader.Add(name,offset,stored==0?expanded:stored,stored==0?Storage.Plain:Storage.Lzss,
                stored==0?0:OutputLength(expanded));
        }

        bool CheckFirst(int record)
        {
            long data=table+(long)record*count;
            if(data>=reader.Length)return false;
            uint offset=reader.Dword(table+record-4);
            if(flag!=0)offset=((offset&0x0f0f0f0f)<<4)|((offset&0xf0f0f0f0)>>4);
            return offset==data;
        }
    }

    private static void YoxDirectory(DirectoryReader reader)
    {
        long index=reader.Dword(8);
        int count=Count(reader.Dword(12));
        Check(index>=16 && index<=reader.Length-8L*count);
        var entries=TryRows(8)??TryRows(16);
        Check(entries!=null);
        for(int i=0;i<count;i++)
        {
            var (offset,stored)=entries![i];
            string name=FormattableString.Invariant($"{i:D5}");
            if(stored>=16 && At(reader.Read(offset,4),"YOX\0"u8))
            {
                if((reader.Dword(offset+4)&2)==0)
                {
                    reader.Add(name,offset,stored);
                    continue;
                }
                int length=OutputLength(reader.Dword(offset+8));
                Check(stored>16);
                name=DecodedMediaName(name,ZlibLead(reader,offset+16,stored-16));
                reader.Add(name,offset+16,stored-16,Storage.Zlib,length);
            }
            else reader.Add(reader.Auto(name,offset,stored),offset,stored);
        }

        (long Offset,long Length)[]? TryRows(int width)
        {
            if(index>reader.Length-(long)width*count)return null;
            var rows=new (long,long)[count];
            long end=index+(long)width*count;
            for(int i=0;i<count;i++)
            {
                long at=index+(long)i*width,off=reader.Dword(at),size=reader.Dword(at+4);
                if(size<=0 || off<16 || off>reader.Length-size || off<end && off+size>index)return null;
                rows[i]=(off,size);
            }
            return rows;
        }
    }

    private static byte[] ZlibLead(DirectoryReader reader,long at,long stored)
    {
        try
        {
            using var input=new MemoryStream(reader.Read(at,(int)Math.Min(stored,4096)),false);
            using var z=new ZLibStream(input,CompressionMode.Decompress);
            byte[] h=new byte[12];
            int n=z.ReadAtLeast(h,h.Length,false);
            return h.AsSpan(0,n).ToArray();
        }
        catch(InvalidDataException)
        {
            return [];
        }
    }

    private static void ButterflyDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(4));
        long end=16+4L*(count+1),pos=reader.Dword(16);
        Check(pos>=end);
        for(int i=0;i<count;i++)
        {
            long next=reader.Dword(20+4L*i);
            Check(next>pos+4 && next<=reader.Length);
            int length=OutputLength(reader.Dword(pos));
            reader.Add(FormattableString.Invariant($"{i:D5}.bmp"),pos+4,next-pos-4,Storage.ButterflyRle,length);
            pos=next;
        }
    }

    private static void UmeFooter(DirectoryReader reader)
    {
        long end=reader.Length-4,first=end-reader.Dword(end);
        Check(first>=4 && first<end);
        for(long cursor=first;cursor<end;)
        {
            int length=reader.Byte(cursor++);
            if(length==0)break;
            Check(cursor<=end-length-14);
            string name=CString(reader.Read(cursor,length));
            Check(name.Length>=length/2+1);
            cursor+=length+6;
            long size=reader.Dword(cursor),offset=reader.Dword(cursor+4);
            cursor+=8;
            Check(offset<=first-size);
            string ext=Path.GetExtension(name).ToLowerInvariant();
            uint raw=ext is ".scr" or ".tbl" && size>=4?reader.Dword(offset):0;
            if(raw is >0 and <0x80000000)
                reader.Add(name,offset+4,size-4,Storage.UmeScriptLz,OutputLength(raw));
            else reader.Add(name,offset,size);
        }
    }

    private static void AngelBankDirectory(DirectoryReader reader)
    {
        Check(reader.Length<=uint.MaxValue);
        int count=Count((short)reader.Word(0));
        long at=2+4L*count,first=reader.Length;
        var sections=new SortedDictionary<int,long>();
        while(at<=first-6)
        {
            long offset=reader.Dword(at);
            int index=reader.Word(at+4);
            Check(index<count && offset>=at+6 && offset<=reader.Length && sections.TryAdd(index,offset));
            first=Math.Min(first,offset);
            at+=6;
        }
        Check(sections.Count>0 && sections.First().Key==0 && at<=first);
        var table=sections.ToArray();
        for(int s=0;s<table.Length;s++)
        {
            long data=table[s].Value;
            int end=s==table.Length-1?count:table[s+1].Key;
            for(int i=table[s].Key;i<end;i++)
            {
                long size=reader.Dword(2+4L*i);
                if(size==0)continue;
                Check(data>=first && data<=reader.Length-size);
                string name=FormattableString.Invariant($"{s}-{i:D6}");
                bool script=table.Length==3 && s==1 && size>4;
                reader.Add(name,data,size,script?Storage.ArchangelScript:Storage.Plain);
                data+=size;
            }
            if(s+1<table.Length)Check(data<=table[s+1].Value);
        }
    }

    private static void BlackRainbowGallery(DirectoryReader reader)
    {
        uint key=reader.Dword(0) switch {0x3d66=>0xce032adbu,0x59e8=>0xd36050ecu,_=>0};
        Check(key!=0);
        byte[] mask=BitConverter.GetBytes(key);
        long old=reader.Dword(4),baseAt=0x404;
        Check(old<=reader.Length-baseAt);
        for(int i=0;i<255;i++)
        {
            long next=reader.Dword(8+4*i),length=next-old,offset=baseAt+old;
            Check(next>=old && next<=reader.Length-baseAt);
            old=next;
            if(length<=16)continue;
            var h=reader.Read(offset,16);
            int w=Signed(U32(h)),height=Signed(U32(h.AsSpan(4)));
            uint packed=U32(h.AsSpan(8)),alpha=U32(h.AsSpan(12));
            Check(packed>0 && packed<=length-16);
            var frame=new FrameGeometry(0,0,w,height,4,alpha==0?0:1);
            _=frame.ByteCount;
            reader.Add(AssetOrdinal(reader.Stem,i,3),offset+16,packed,Storage.ImpFrame,mask:mask,frame:frame);
        }
    }

    private static void SohfuDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(4));
        long end=8+24L*count;
        Check(end<reader.Length);
        for(long at=8;at<end;at+=24)
        {
            var row=reader.Read(at,24);
            var label=row.AsSpan(0,16);
            int split=label.IndexOf((byte)0);
            string name=CString(label);
            if(split>=0 && split+1<label.Length && label[split+1]!=0)
                name=Path.ChangeExtension(name,CString(label[(split+1)..]));
            long pos=U32(row.AsSpan(16)),size=U32(row.AsSpan(20));
            Check(pos>=end && pos<=reader.Length-size);
            if(size>=12 && At(reader.Read(pos,4),"LS8B"u8))
                reader.Add(name,pos+12,size-12,Storage.SohfuLz,OutputLength(reader.Dword(pos+4)));
            else reader.Add(name,pos,size);
        }
    }

    private static void SophiaDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(0));
        Check(At(reader.Read(4,9),"NRCOMB01\0"u8));
        long p=16,first=reader.Length;
        for(int i=0;i<count;i++)
        {
            long pos=reader.Dword(p),stored=reader.Dword(p+4);
            Check(pos>=p+9 && pos<=reader.Length-stored);
            first=Math.Min(first,pos);
            string name=reader.CString(p+8,first);
            p+=8+Japanese.GetByteCount(name)+1;
            Check(p<=first);
            if(stored>=44 && At(reader.Read(pos,6),"NCMB01"u8))
            {
                uint codec=reader.Dword(pos+40),length=reader.Dword(pos+36);
                if(codec is 0x1f4 or 0x67)
                {
                    Check(length<=stored-44);
                    reader.Add(name,pos+44,length);
                }
                else
                {
                    uint bytes=reader.Dword(pos+16);
                    Check(bytes>0 && bytes<=stored-44);
                    reader.Add(name,pos+44,bytes,Storage.SophiaHuffman,OutputLength(length));
                }
            }
            else reader.Add(name,pos,stored);
        }
    }

    private static void LoggDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(0));
        long index=4,first=reader.Dword(4);
        Check(4+9L*count<=first && first<reader.Length);
        var items=new List<(string? Name,long Offset,uint Raw)>(count);
        for(int i=0;i<count;i++)
        {
            var h=reader.Read(index,9);
            long at=U32(h);
            int length=h[8];
            Check(at>=first && at<reader.Length && index+9+length<=first &&
                (i==0 || at>=items[^1].Offset));
            string? name=length==0?null:CString(reader.Read(index+9,length));
            items.Add((name,at,U32(h.AsSpan(4))));
            index+=9+length;
        }
        for(int i=0;i<count;i++)
        {
            var item=items[i];
            if(item.Name==null)continue;
            long next=i==count-1?reader.Length:items[i+1].Offset,size=next-item.Offset;
            Check(size>0);
            bool packed=size!=item.Raw;
            reader.Add(item.Name,item.Offset,size,packed?Storage.LoggLz:Storage.Plain,packed?OutputLength(item.Raw):0);
        }
    }

    private static void RareSideDirectory(DirectoryReader reader)
    {
        const int count=715,table=0x3a9a0;
        byte[] exe=Sidecar(reader,"seisen.exe");
        Check(exe.Length>=table+12*count && At(exe,"MZ"u8));
        for(int i=0;i<count;i++)
        {
            var row=exe.AsSpan(table+12*i,12);
            uint offset=U32(row),size=U32(row[4..]);
            Check(size>0);
            reader.Add(FormattableString.Invariant($"PP#{i:D5}.BMP"),offset,size,Storage.RareLz,OutputLength(U32(row[8..])));
        }
    }
}
