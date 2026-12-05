using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void VariantDirectory(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case "AOS": AosLinked(r);return;
            case "AOSv2": AosFixed(r);return;
            case "FGA": Fga(r);return;
            case "BIN/Dogenzaka/2": Dogenzaka(r);return;
            case "MGPK0": MangaGamerZero(r);return;
            case "ARC/Xuse": XuseArc(r);return;
            case "060/POG": Pog(r);return;
            case "A98": ActiveSoft(r);return;
            case "AVC": Avc(r);return;
            default:IndexedDirectory(r,tag);return;
        }
    }

    private static void AosLinked(DirectoryReader r)
    {
        long first=r.Dword(16);
        Check(first>=32 && first%32==0 && first<=r.Length-16);
        byte[] terminal=r.Read(first,16);
        Check(terminal.All(x=>x==0) || terminal.All(x=>x==255));
        string? last=null;
        for(long pos=0;pos<=r.Length-32;)
        {
            var row=r.Read(pos,32);
            if(row[0]==0)break;
            if(row.AsSpan(0,16).IndexOfAnyExcept((byte)255)<0)
            {
                pos+=32+U32(row.AsSpan(16));
                continue;
            }
            string name=CString(row.AsSpan(0,16));
            Check(name!=last);
            long offset=pos+32+U32(row.AsSpan(16)),size=U32(row.AsSpan(20));
            AddLilim(r,name,offset,size,name.EndsWith(".scr",StringComparison.OrdinalIgnoreCase));
            last=name;pos+=32;
        }
    }

    private static void AosFixed(DirectoryReader r)
    {
        Check(r.Dword(0)==0);
        long start=r.Dword(4);
        int count=Whole(r.Dword(8),40);
        Check(start>=273+count*40L && start<r.Length);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(273+40L*i,40);
            string name=CString(row.AsSpan(0,32));
            bool image=name.EndsWith(".cmp",StringComparison.OrdinalIgnoreCase);
            if(image)name=Path.ChangeExtension(name,".abm");
            AddLilim(r,name,start+U32(row.AsSpan(32)),U32(row.AsSpan(36)),image||name.EndsWith(".scr",StringComparison.OrdinalIgnoreCase));
        }
    }

    private static void Fga(DirectoryReader r)
    {
        long tableAt=0;
        var table=r.Read(tableAt,792);
        for(int pos=0;pos<=table.Length-24;)
        {
            var row=table.AsSpan(pos,24);
            if(row[0]==0)break;
            if(row[0]==255)
            {
                long next=U32(row[12..]);
                Check(next>tableAt);
                tableAt=next;table=r.Read(tableAt,792);pos=0;continue;
            }
            string name=CString(row[..12]);
            AddLilim(r,name,U32(row[12..]),U32(row[16..]),name.EndsWith(".scr",StringComparison.OrdinalIgnoreCase));
            pos+=24;
        }
    }

    private static void AddLilim(DirectoryReader r,string name,long at,long size,bool packed)
    {
        if(!packed){r.Add(name,at,size);return;}
        Check(size>4);
        r.Add(name,at+4,size-4,Storage.Huffman,checked((int)r.Dword(at)));
    }

    private static void Dogenzaka(DirectoryReader r)
    {
        int count=Count(r.Dword(0)-1L);
        long start=8+4L*count,at=start;
        Check(r.Dword(4)==0 && start<r.Length);
        for(int i=0;i<count;i++)
        {
            long end=start+r.Dword(8+4L*i),size=end-at;
            Check(size>0);
            r.Add(r.Auto($"{r.Stem}#{i:D4}",at,size),at,size);at=end;
        }
        Check(at==r.Length);
    }

    private static void MangaGamerZero(DirectoryReader r)
    {
        Check(r.Dword(4)==0);
        int count=Count(r.Dword(8));
        long end=12+48L*count;
        for(int i=0;i<count;i++)
        {
            var bytes=r.Read(12+48L*i,48);
            string name=CString(bytes.AsSpan(0,32),encoding:Utf8);
            long offset=U32(bytes.AsSpan(32)),size=U32(bytes.AsSpan(44));
            Check(offset>=end);
            string ext=Path.GetExtension(name).ToLowerInvariant();
            bool undecoded=ext==".txt" || ext==".png" && (size<8 || !At(r.Read(offset,8),[137,80,78,71,13,10,26,10]));
            r.Add(name,offset,size,undecoded?Storage.Unsupported:Storage.Plain);
        }
    }

    private static void XuseArc(DirectoryReader r)
    {
        Check(r.Word(10)==0x1001 && (r.Dword(12)&15)==0 && At(r.Read(22,4),"DFNM"u8) && At(r.Read(36,4),"NDIX"u8));
        int count=Count(r.Dword(16));
        long table=BinaryPrimitives.ReadInt64LittleEndian(r.Read(26,8));
        long names=44+16L*count;
        Check(table>=names+4 && At(r.Read(names,4),"CTIF"u8) && At(r.Read(table,4),"CADR"u8));
        for(int i=0;i<count;i++)
        {
            long nameAt=r.Dword(42+i*8L),entry=BinaryPrimitives.ReadInt64LittleEndian(r.Read(table+6+i*12L,8));
            Check(r.Word(nameAt)==0x1001 && At(r.Read(entry,4),"DATA"u8));
            int length=r.Word(nameAt+6);
            byte[] text=r.Read(nameAt+10,length,1024);
            for(int j=0;j<text.Length;j++)text[j]^=0x56;
            r.Add(Japanese.GetString(text),entry+30,r.Dword(entry+24));
        }
    }

    private static void Pog(DirectoryReader r)
    {
        int count=Count(r.Dword(8));
        long names=r.Dword(4),start=r.Dword(16);
        Check(start>=20+4L*count && names>=start && names<=r.Length-4);
        string?[] indexed=new string[count];
        for(long pos=names+4;pos<r.Length;)
        {
            long size=r.Dword(pos);
            int slot=checked((int)r.Dword(pos+4));
            Check(size>4 && size<=1028 && slot<count && indexed[slot]==null && size<=r.Length-pos-4);
            indexed[slot]=CString(r.Read(pos+8,(int)size-4));
            pos+=size+4;
        }
        for(int i=0;i<count;i++)
        {
            long end=r.Dword(20+4L*i);
            Check(indexed[i]!=null && end<=names);
            r.Add(indexed[i]!,start,end-start);
            start=end;
        }
    }

    private static void ActiveSoft(DirectoryReader r)
    {
        int n=r.Word(0);
        if(n==0x4000)
        {
            int count=Count(r.Word(2));
            long names=4L+count*8L;
            for(int i=0;i<count;i++)
            {
                long offset=r.Dword(8+8L*i);
                if(i==count-1 && offset==r.Length)break;
                byte[] row=r.Read(names+i*16L,16);
                r.Add(Name(row),offset,U32(row.AsSpan(12)));
            }
            return;
        }
        int entries=Count(n-1);
        long end=2+16L*n;
        for(int i=0;i<entries;i++)
        {
            long pos=2+i*16L;
            var row=r.Read(pos,16);
            long offset=U32(row.AsSpan(12)),next=r.Dword(pos+28);
            Check(offset>=end);
            r.Add(Name(row),offset,next-offset);
        }

        static string Name(byte[] row)
        {
            string first=CString(row.AsSpan(0,8)).TrimEnd();
            return row[8]==0?first:first+"."+CString(row.AsSpan(8,4)).TrimEnd();
        }
    }

    private static readonly (int Key,int Header)[] AvcLayouts=[(8,16),(12,21),(17,70),(53,81)];

    private static bool PossibleAvc(ReadOnlySpan<byte> h)
    {
        foreach(var (probe,at) in AvcLayouts)
        {
            if(h.Length<at+8)continue;
            if(AvcKey(h,probe,at)!=null)return true;
        }
        return false;
    }

    private static byte[]? AvcKey(ReadOnlySpan<byte> h,int check,int at)
    {
        byte[] key=new byte[8];
        for(int i=0;i<key.Length;i++)
        {
            key[i]=(byte)(h[at+i]^"ARCHIVE\0"u8[i]);
            if((h[check+i]^key[i]) is <32 or >126)return null;
        }
        return key;
    }

    private static byte[] MaskArchiveBytes(byte[] data,byte[] key,int first,CancellationToken token)
    {
        for(int i=0;i<data.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            data[i]^=key[(first+i)%key.Length];
        }
        return data;
    }

    private static void Avc(DirectoryReader r)
    {
        byte[] probe=r.Read(0,128);
        foreach(var (test,baseOffset) in AvcLayouts)
        {
            var key=AvcKey(probe,test,baseOffset);
            if(key==null)continue;
            byte[] fields=MaskArchiveBytes(probe.AsSpan(baseOffset+16,20).ToArray(),key,0,r.Cancellation);
            if(U32(fields.AsSpan(4))!=276)continue;
            long table=U32(fields);
            int count;
            try{count=Count(U32(fields.AsSpan(16)));}
            catch(InvalidDataException){continue;}
            long pos=baseOffset+table,end=pos+276L*count;
            if(table<36 || end>r.Length)continue;
            try
            {
                for(int i=0;i<count;i++)
                {
                    long relative=table+276L*i;
                    byte[] entry=MaskArchiveBytes(r.Read(baseOffset+relative,276),key,(int)(relative&7),r.Cancellation);
                    Check(entry[0]==0);
                    if(entry[1]==0)continue;
                    string name=CString(entry.AsSpan(1,256));
                    long offset=baseOffset+U32(entry.AsSpan(264)),size=U32(entry.AsSpan(268));
                    Check(offset>=end);
                    r.Add(name,offset,size,Storage.RepeatingMask,key:(byte)((offset-baseOffset)&7),mask:key);
                }
                Check(r.Rows.Count>0);
                return;
            }
            catch(Exception e) when(e is InvalidDataException or System.Text.DecoderFallbackException){r.Rows.Clear();}
        }
        throw new InvalidDataException("AVC 的头、目录和条目偏移未通过验证");
    }
}
