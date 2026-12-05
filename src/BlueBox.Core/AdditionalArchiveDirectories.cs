using System.Buffers.Binary;
using System.IO.Compression;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadAdditionalDirectory(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case "ARK":ArkIndex(r);break;
            case "DNS":DarkNiteIndex(r);break;
            case "DET":DetIndex(r);break;
            case "BIN/ODIO":OdioIndex(r);break;
            case "DAT/YOUKAI/1":ReadAcmprsArchive(r,sakura:false);break;
            case "WAR/SAS5":case "WAR2/SAS5":SasVoiceIndex(r,tag=="WAR2/SAS5");break;
            case "SCN/ARCH":case "SERAPH/SCN":SeraphScriptIndex(r,tag=="SCN/ARCH");break;
            case "PD/3":FlyingShine3(r);break;
            case "WVB":XuseWvb(r);break;
            case "MBL/GRA":MarbleGalleries(r);break;
            case "GRP/MINK":MinkResources(r);break;
            case "WSM0":case "WSM2":TanakaSoundIndex(r,tag=="WSM2");break;
            case "GR2/PACK":PolarisPack(r);break;
            case "DAT/ARC2":CsWareArc2(r);break;
            case "AWF":SilkyAwf(r);break;
            case "DAT/AIR":AirData(r);break;
            case "CP3/FRAMES":Cp3FrameIndex(r);break;
            case "MBF":TanakaImageIndex(r);break;
            case "CAB":CabinetIndex(r);break;
            default:ReadProfiledContainer(r,tag);break;
        }
    }

    private static void ArkIndex(DirectoryReader r)
    {
        int count=Count(r.Dword(0));
        long minimum=4+268L*count;
        Check(minimum<r.Length && r.Dword(264)==minimum);
        for(long row=4;row<minimum;row+=268)
        {
            byte[] data=r.Read(row,268);
            for(int n=0;n<260;n++)data[n]^=255;
            long offset=U32(data.AsSpan(260)),size=U32(data.AsSpan(264));
            Check(offset>=minimum);
            r.Add(CString(data.AsSpan(0,260)),offset,size,Storage.Xor,key:255);
        }
    }

    private static void DarkNiteIndex(DirectoryReader r)
    {
        const int start=0x8000;
        Check(r.FileName.EndsWith("data.dns",StringComparison.OrdinalIgnoreCase) && r.Dword(8)==start);
        for(int row=0;row<start;row+=16)
        {
            byte[] entry=r.Read(row,16);
            if(entry[0]==0)break;
            uint offset=U32(entry.AsSpan(8)),size=U32(entry.AsSpan(12));
            Check(offset>=start);
            r.Add(Path.ChangeExtension(CString(entry.AsSpan(0,8)),".S"),offset,size,Storage.NegateBytes);
        }
    }

    private static string? DetTablePath(string path)
    {
        string atm=Path.ChangeExtension(path,".atm");
        if(File.Exists(atm))return atm;
        string at2=Path.ChangeExtension(path,".at2");
        return File.Exists(at2)?at2:null;
    }

    private static IEnumerable<string> DetCompanions(string path)
    {
        string names=Path.ChangeExtension(path,".nme");
        if(File.Exists(names))yield return names;
        if(DetTablePath(path) is {} table)yield return table;
    }

    private static void DetIndex(DirectoryReader r)
    {
        string tablePath=DetTablePath(r.PathName)??throw new InvalidDataException("缺少 .atm 或 .at2 目录");
        byte[] names=Sidecar(r,r.Stem+".nme"),table=Sidecar(r,Path.GetFileName(tablePath));
        if(Path.GetExtension(tablePath).Equals(".at2",StringComparison.OrdinalIgnoreCase)){Parse(20);return;}
        try{Parse(16);}
        catch(InvalidDataException){r.Rows.Clear();Parse(20);}

        void Parse(int width)
        {
            int count=Whole(table.Length,width);
            for(int i=0;i<count;i++)
            {
                var row=table.AsSpan(i*width,width);
                int offset=checked((int)U32(row));
                Check(offset>=0 && offset<names.Length && (offset==0 || names[offset-1]==0));
                int expanded=width==20?checked((int)U32(row[16..])):0;
                Check(expanded<=LegacyCompression.MaxOutput);
                r.Add(CString(names.AsSpan(offset),true),U32(row[4..]),U32(row[8..]),Storage.DetReferences,expanded);
            }
        }
    }

    private static void OdioIndex(DirectoryReader r)
    {
        Check(r.Dword(4)==0 && r.Dword(10)==0xccae01ff);
        long first=r.Dword(18);
        int count=Whole(first-18,6);
        long cursor=first;
        for(int i=0;i<count;i++)
        {
            long next=i+1<count?r.Dword(18+6L*(i+1)):r.Length;
            Check(next>cursor);
            long len=next-cursor;
            string name=$"{r.Stem}#{i:D4}.ogg";
            if(len>=44 && At(r.Read(cursor,4),"ONCE"u8))
                r.Add(name,cursor+44,len-44,Storage.SwapNibbles);
            else r.Add(name,cursor,len);
            cursor=next;
        }
    }

    private static void SasVoiceIndex(DirectoryReader r,bool marked)
    {
        var names=SasEntryNames(r,"file-war");
        if(marked)
        {
            int total=Count(r.Dword(12));
            long index=8L+r.Dword(4),data=index+4L*(total+1);
            Check(index>=16 && data<r.Length);
            long start=r.Dword(index);
            Check(start>=data);
            for(int i=0;i<total;i++)
            {
                long next=r.Dword(index+4L*(i+1));
                Check(start<next && next<=r.Length);
                int mode=r.Byte(start),skip=(mode&64)==0?1:13;
                Check(start+skip<next);
                string name=names.GetValueOrDefault(i)??$"{r.Stem}#{i:D5}";
                r.Add(name,start+skip,next-start-skip,(mode&15)==0?Storage.WarWave:Storage.Plain);
                start=next;
            }
            return;
        }

        int count=Count(r.Dword(8));
        long width=r.Dword(12),floor=16+width*count;
        Check(width>=24 && floor<r.Length);
        for(int i=0;i<count;i++)
        {
            long pos=16+width*i,offset=r.Dword(pos),length=r.Dword(pos+4);
            int format=r.Byte(pos+20);
            Check(offset>=floor);
            string name=names.GetValueOrDefault(i)??$"{r.Stem}#{i:D5}";
            if(format is 0 or 2)name=Path.ChangeExtension(name,format==0?".wav":".ogg");
            r.Add(name,offset,length,format==0?Storage.WarWave:Storage.Plain);
        }
    }

    private static void SeraphScriptIndex(DirectoryReader r,bool sequential)
    {
        int count=sequential?Whole(r.Dword(0),4):Count(r.Dword(0));
        long end=4+(sequential?count*4L:(count+1)*4L);
        long off=sequential?end:r.Dword(4);
        Check(off>=end && off<=r.Length);
        for(int i=0;i<count;i++)
        {
            long edge=sequential?off+r.Dword(4+4L*i):r.Dword(8+4L*i);
            Check(edge>=off && (!sequential || edge>off));
            r.Add($"{i:D5}",off,edge-off,sequential?Storage.ArchangelScript:Storage.SeraphScript);
            off=edge;
        }
        if(sequential)Check(off==r.Length);
    }

    private static void FlyingShine3(DirectoryReader r)
    {
        int slots=Count(r.Dword(0)),valid=Count(r.Dword(4));
        long minimum=24+284L*slots;
        Check(slots>=valid && minimum+r.Dword(12)==r.Length);
        for(long row=24;row<minimum;row+=284)
        {
            if(r.Byte(row)==0)continue;
            string name=CString(r.Read(row,260));
            string ext=Path.GetExtension(name).ToLowerInvariant();
            r.Add(name,minimum+r.Dword(row+268),r.Dword(row+264),
                ext is ".def" or ".dsf"?Storage.SwapNibbles:Storage.Plain);
        }
        Check(r.Rows.Count==valid);
    }

    private static void XuseWvb(DirectoryReader r)
    {
        long first=(long)r.Dword(4)-1;
        int count=Whole(first,8);
        Check(first<r.Length-32);
        for(int i=0;i<count;i++)
        {
            long start=r.Dword(4+i*8L);
            if(start==0)break;
            start--;
            long size=(long)r.Dword(i*8L)-8;
            Check(start>=first && size>=28 && start<=r.Length-size);
            long fmt=r.Dword(start);
            Check(fmt>=16 && fmt<=size-12 && At(r.Read(start+4+fmt,4),"data"u8));
            r.Add($"{r.Stem}#{i:D2}",start,size,Storage.PrefixRiff);
        }
    }

    private static void MarbleGalleries(DirectoryReader r)
    {
        int width=checked((int)r.Dword(0)),count=Count(r.Dword(4));
        long end=8+(width+8L)*count;
        Check(width is >=8 and <=64 && end<r.Length);
        for(long row=8;row<end;row+=width+8)
        {
            if(r.Byte(row)==0)break;
            string name=Path.ChangeExtension(CString(r.Read(row,width)).ToLowerInvariant(),".bmp");
            long offset=r.Dword(row+width),size=r.Dword(row+width+4);
            Check(offset>=end && size>0);
            r.Add(name,offset,size,r.Byte(offset)==0x78?Storage.Zlib:Storage.Plain);
        }
        Check(r.Rows.Count>=Math.Min(2,count));
    }

    private static void MinkResources(DirectoryReader r)
    {
        Check(Path.GetExtension(r.FileName).Length==0);
        int count=Count(r.Dword(0));
        long table=r.Dword(4),end=table+32L*count;
        Check(table>=8 && end<=r.Length);
        for(long row=table;row<end;row+=32)
        {
            var data=r.Read(row,32);
            string name=CString(data.AsSpan(0,24));
            long offset=U32(data.AsSpan(24)),length=U32(data.AsSpan(28));
            Check(offset>=8 && (offset+length<=table || offset>=end));
            bool code=name.EndsWith(".msc",StringComparison.OrdinalIgnoreCase) && length>=32 &&
                At(r.Read(offset,6),"MADSCR"u8);
            r.Add(name,offset,length,code?Storage.MinkScript:Storage.Plain);
        }
    }

    private static void TanakaSoundIndex(DirectoryReader r,bool modern)
    {
        long start=modern?64:0;
        int size=checked((int)r.Dword(4)),count=Count(r.Dword(modern?12:8));
        Check(size>0 && start+size<r.Length && size<=32*1024*1024);
        byte[] index=r.Read(start,size);
        if(!modern)
        {
            Check(16+4L*count<=size);
            for(int i=0;i<count;i++)
            {
                int row=checked((int)U32(index.AsSpan(16+4*i)));
                Check(row>=16+4*count && row<size);
                int bytes=index[row];
                Check(bytes>=2 && row+bytes+16L<=size);
                string name=CString(index.AsSpan(row+1,bytes-1))+".wav";
                var pair=index.AsSpan(row+bytes+8,8);
                long position=U32(pair),len=U32(pair[4..]);
                Check(position>=size && len>0 && len%4==0);
                r.Add(name,position,len,Storage.Pcm,expanded:44100,channels:2,bits:16);
            }
            return;
        }

        int table=checked((int)r.Dword(16)),streams=Count(r.Dword(20));
        bool third=r.Byte(3)=='3';
        Check(count<=size/4 && table>=count*4 && table+32L*streams<=size);
        var names=new string?[streams];
        for(int i=0;i<count;i++)
        {
            int row=checked((int)U32(index.AsSpan(4*i)));
            Check(row>=count*4 && row<=size-2);
            int length=index[row+1];
            Check(length>=3 && row+length<=size-4);
            string name=CString(index.AsSpan(row+2,length-2))+".wav";
            int ordinal=index[row+length+3];
            if(ordinal==0)ordinal=i;
            Check(ordinal<streams);
            names[ordinal]=name;
        }
        bool addOrdinal=names.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count()!=streams;
        for(int i=0;i<streams;i++)
        {
            var fields=index.AsSpan(table+32*i,12);
            long off=(long)U32(fields)-20,bytes=20L+U32(fields[8..])+(third?U32(fields[4..]):0);
            Check(off>=start+size && bytes>=44 && off<=r.Length-bytes && At(r.Read(off,4),"RIFF"u8));
            string leaf=addOrdinal?$"{i:D2}_{names[i]}":names[i]!;
            r.Add(leaf,off,bytes);
        }
    }

    private static void PolarisPack(DirectoryReader r)
    {
        int count=Count(r.Dword(4));
        long start=r.Dword(8),end=16+24L*count;
        Check(start>=end && start<r.Length);
        for(long row=16;row<end;row+=24)
        {
            string name=CString(r.Read(row,16));
            long length=r.Dword(row+16),offset=r.Dword(row+20);
            Check(offset>=start && length>0 && offset<=r.Length-length);
            bool packed=length>=4 && At(r.Read(offset,4),"LL5\0"u8);
            r.Add(name,offset,length,packed?Storage.PolarisRuns:Storage.Plain);
        }
    }

    private static void CsWareArc2(DirectoryReader r)
    {
        int count=Count(r.Dword(4));
        long index=r.Dword(8),end=index+32L*count;
        var names=new HashSet<string>(StringComparer.Ordinal);
        Check(index>=12 && end<=r.Length);
        for(long row=index;row<end;row+=32)
        {
            byte[] entry=r.Read(row,32);
            string name=CString(entry.AsSpan(0,16));
            if(!names.Add(name))continue;
            long offset=U32(entry.AsSpan(16)),length=U32(entry.AsSpan(20));
            uint a=U32(entry.AsSpan(24)),b=U32(entry.AsSpan(28));
            Check(offset>=12 && (offset+length<=index || offset>=end));
            if(length>=4)
            {
                uint marker=unchecked(r.Dword(offset)-a-b);
                string? ext=marker switch{0x474e5089=>".png",0x5367674f=>".ogg",0x46464952=>".wav",_=>null};
                if(ext!=null)name=Path.ChangeExtension(name,ext);
            }
            r.Add(name,offset,length,(a|b)==0?Storage.Plain:Storage.CsWareWords,mask:entry.AsSpan(24,8).ToArray());
        }
    }

    private static void SilkyAwf(DirectoryReader r)
    {
        int count=Count(r.Dword(0));
        long end=4+52L*count;
        Check(end<r.Length);
        bool voices=r.FileName.Equals("voice.awf",StringComparison.OrdinalIgnoreCase);
        for(long row=4;row<end;row+=52)
        {
            string name=CString(r.Read(row,32));
            long offset=r.Dword(row+32),size=r.Dword(row+36);
            Check(offset>=end);
            if(voices)name=Path.ChangeExtension(name,".mp3");
            bool pcm=!name.EndsWith(".mp3",StringComparison.OrdinalIgnoreCase);
            if(pcm)Check(size>0 && size%4==0);
            r.Add(name,offset,size,pcm?Storage.Pcm:Storage.Plain,expanded:22050,channels:2,bits:16);
        }
    }

    private static void AirData(DirectoryReader r)
    {
        long position=BinaryPrimitives.ReadUInt32BigEndian(r.Read(0,4));
        long length=r.Length-position;
        Check(position>=4 && length is >0 and <=0x100000);
        byte[] table=SmallDeflate(r.Read(position,(int)length),8*1024*1024,r.Cancellation);
        Check(At(table,"\u000a\u000b\u0001"u8));
        using var stream=new MemoryStream(table,false);
        using var reader=new BinaryReader(stream);
        stream.Position=3;
        while(stream.Position<stream.Length)
        {
            int name=reader.ReadByte();
            Check((name&1)!=0);
            if(name==1)break;
            byte[] title=reader.ReadBytes(name>>1);
            Check(title.Length==(name>>1) && reader.ReadByte()==9 && reader.ReadByte()==5 && reader.ReadByte()==1);
            Check(reader.ReadByte()==4);
            int offset=AirInteger(reader);
            Check(reader.ReadByte()==4);
            int size=AirInteger(reader);
            Check(offset>=4 && offset+(long)size<=position);
            r.Add(Utf8.GetString(title),offset,size,size>0?Storage.RawDeflate:Storage.Plain);
        }
    }

    private static int AirInteger(BinaryReader reader)
    {
        int value=0;
        for(int i=0;i<3;i++)
        {
            int next=reader.ReadByte();
            value=(value<<7)|(next&127);
            if((next&128)==0)return value;
        }
        return (value<<8)|reader.ReadByte();
    }

    private static byte[] SmallDeflate(byte[] data,int budget,CancellationToken token)
    {
        using var from=new MemoryStream(data,false);
        using var decoder=new DeflateStream(from,CompressionMode.Decompress);
        using var output=new MemoryStream();
        var buffer=new byte[64*1024];
        while(true)
        {
            token.ThrowIfCancellationRequested();
            int count=decoder.Read(buffer);
            if(count==0)return output.ToArray();
            Check(output.Length+count<=budget);
            output.Write(buffer,0,count);
        }
    }
}
