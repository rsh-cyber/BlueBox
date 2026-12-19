using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadNamedContainer(DirectoryReader r,string tag)
    {
        switch(tag)
        {
            case "CPK": CriDirectory(r);break;
            case "MAJIRO": Majiro(r);break;
            case "FJSYS": FjsysDirectory(r);break;
            case "PAK/IPAC": IpacDirectory(r);break;
            case "PAC/HED": DigitalWorksDirectory(r);break;
            case "IGA": IgaDirectory(r);break;
            case "ARC/WillV2": WillDirectory2(r);break;
            case "ARC/Will": WillDirectory(r);break;
            case "TLZ": OtemotoDirectory(r);break;
            case "ARC0": MixwillDirectory(r);break;
            case "XFL": LiarDirectory(r,0,r.Length,"",0);break;
            case "PKWV": CrowdWaves(r);break;
            case "PAK/NITRO+": NitroPak(r);break;
            default:ReadStudioContainer(r,tag);break;
        }
    }

    private static void Majiro(DirectoryReader r)
    {
        var stamp=r.Read(0,16);
        int version=stamp[10]-'0';
        Check(version is >=1 and <=3 && At(stamp.AsSpan(11),".000\0"u8));
        int count=Count(r.Dword(16)),width=4*(version+1),hash=version==3?8:4;
        long names=r.Dword(20),start=r.Dword(24);
        Check(names==28L+width*(count+(version==1?1:0)) && start>names && start<r.Length);
        byte[] list=r.Read(names,checked((int)(start-names)));
        int at=0;
        for(int i=0;i<count;i++)
        {
            var name=list.AsSpan(at);
            int length=name.IndexOf((byte)0);Check(length is >0 and <=240);
            long p=28L+i*width+hash;
            long pos=r.Dword(p),size=version==1?r.Dword(p+width)-pos:r.Dword(p+4);
            Check(pos>=start && size>=0);
            r.Add(CString(name[..length]),pos,size);
            at+=length+1;
        }
        Check(list.AsSpan(at).IndexOfAnyExcept((byte)0)<0);
    }

    private static void FjsysDirectory(DirectoryReader r)
    {
        int count=Count(r.Dword(16)),length=checked((int)r.Dword(12));
        long start=84+16L*count;
        byte[] names=r.Read(start,length);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(84+16L*i,16);
            int nameAt=checked((int)U32(row));
            Check(nameAt<names.Length);
            string name=CString(names.AsSpan(nameAt,Math.Min(1024,names.Length-nameAt)),true);
            long offset=BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(8)),size=U32(row.AsSpan(4));
            Check(offset>=start+length && offset<=r.Length-size);
            bool locked=Path.GetExtension(name).Equals(".msd",StringComparison.OrdinalIgnoreCase) &&
                (size<15 || !At(r.Read(offset,15),"MSCENARIO FILE "u8));
            r.Add(name,offset,size,locked?Storage.Unsupported:Storage.Plain);
        }
    }

    private static void IpacDirectory(DirectoryReader r)
    {
        int count=Count(r.Word(4));
        for(int i=0;i<count;i++)
        {
            var row=r.Read(8+44L*i,44);
            long pos=U32(row.AsSpan(36)),size=U32(row.AsSpan(40));
            Check(pos>=8+44L*count && pos<=r.Length-size);
            string name=CString(row.AsSpan(0,32));
            if(size>8 && At(r.Read(pos,4),"IEL1"u8))
                r.Add(name,pos+8,size-8,Storage.Lzss,checked((int)r.Dword(pos+4)));
            else r.Add(name,pos,size);
        }
    }

    private static void DigitalWorksDirectory(DirectoryReader r)
    {
        using var input=r.OpenCompanion(Path.ChangeExtension(r.PathName,".hed"));
        var table=new DirectoryReader(input,r.Cancellation);
        Check(At(table.Read(0,8),"PPAC-HED"u8));
        int count=Whole(table.Length-16,32);
        for(int i=0;i<count;i++)
        {
            var row=table.Read(16+32L*i,32);
            long pos=16+U32(row.AsSpan(16)),n=U32(row.AsSpan(20));
            Check(pos<=r.Length-n);
            var codec=n>8 && At(r.Read(pos,4),"LZS\0"u8)?Storage.DigitalLz:Storage.Plain;
            r.Add(CString(row.AsSpan(0,16)),pos,n,codec);
        }
    }

    private static byte[] RestoreDigital(byte[] input,CancellationToken token)
    {
        int count=checked((int)U32(input.AsSpan(4)));
        var data=LegacyCompression.Lzss(input.AsSpan(8),token,count==0?null:count);
        if(data.Length>8 && At(data,"LZS\0"u8))
            return LegacyCompression.Lzss(data.AsSpan(8),token,checked((int)U32(data.AsSpan(4))));
        return data;
    }

    private static void IgaDirectory(DirectoryReader r)
    {
        Check(r.Length>16);
        var input=r.Read(16,(int)Math.Min(32*1024*1024L,r.Length-16));
        int p=0,end=checked((int)IgaNumber(input,ref p)+p);
        Check(end>p && end<=input.Length);
        var table=new List<(uint Name,uint Offset,uint Size)>();
        while(p<end)
        {
            Check(table.Count<200000);
            var section=input.AsSpan(0,end);
            table.Add((IgaNumber(section,ref p),IgaNumber(section,ref p),IgaNumber(section,ref p)));
        }
        int names=checked((int)IgaNumber(input,ref p));
        Check(names>0 && names<=input.Length-p && table[0].Name==0);
        int start=p,baseOffset=16+start+names;
        for(int i=0;i<table.Count;i++)
        {
            var row=table[i];uint next=i+1==table.Count?(uint)names:table[i+1].Name;
            Check(row.Name<next && next<=names && next-row.Name<=2048);
            int at=start+(int)row.Name,stop=start+(int)next;
            using var name=new MemoryStream();
            while(at<stop)
            {
                uint value=IgaNumber(input.AsSpan(0,stop),ref at);
                Check(value is >0 and <=255);name.WriteByte((byte)value);
            }
            string nameValue=CString(name.ToArray());
            byte mask=Path.GetExtension(nameValue).Equals(".s",StringComparison.OrdinalIgnoreCase)?(byte)255:(byte)0;
            r.Add(nameValue,baseOffset+(long)row.Offset,row.Size,Storage.IgaXor,key:mask);
        }
    }

    private static uint IgaNumber(ReadOnlySpan<byte> data,ref int at)
    {
        uint value=0;
        for(int i=0;i<5;i++)
        {
            Check(at<data.Length && value<=0x1ffffff);
            uint b=data[at++];
            value=(value<<7)|b;
            if((b&1)!=0)return value>>1;
        }
        throw new InvalidDataException("IGA 变长整数未结束");
    }

    private static void WillDirectory2(DirectoryReader r)
    {
        int count=Count(r.Dword(0)),size=checked((int)r.Dword(4));
        byte[] bytes=r.Read(8,size);
        long first=8+size;
        int at=0;
        bool models=r.FileName.Contains("Model",StringComparison.Ordinal);
        for(int i=0;i<count;i++)
        {
            Check(at<=bytes.Length-10);
            long length=U32(bytes.AsSpan(at)),pos=first+U32(bytes.AsSpan(at+4));at+=8;
            int end=at;
            while(end<=bytes.Length-2 && U16(bytes.AsSpan(end))!=0)end+=2;
            Check(end<=bytes.Length-2 && end>at && end-at<=1024);
            string name=Unicode.GetString(bytes,at,end-at).TrimStart('\\','/');at=end+2;
            var ext=Path.GetExtension(name).ToLowerInvariant();
            Storage codec=ext==".psp"?Storage.WillPsp:!models && ext is ".ws2" or ".json"?Storage.RotateTwo:Storage.Plain;
            r.Add(name,pos,length,codec);
        }
        Check(bytes.AsSpan(at).IndexOfAnyExcept((byte)0)<0);
    }

    private static void WillDirectory(DirectoryReader r)
    {
        int count=Count(r.Dword(0));Check(count<=255);
        var groups=new (string Ext,int Count,long Start)[count];
        long first=4+12L*count;
        for(int i=0;i<count;i++)
        {
            var row=r.Read(4+12L*i,12);
            string extension=CString(row.AsSpan(0,4)).ToLowerInvariant();
            Check(extension.All(char.IsAsciiLetterOrDigit));
            int n=Count(U32(row.AsSpan(4)));
            long offset=U32(row.AsSpan(8));
            Check(offset>=first && offset<r.Length);
            groups[i]=(extension,n,offset);
        }
        foreach(int width in new[]{9,13})
        {
            try
            {
                long data=groups.Max(g=>g.Start+(width+8L)*g.Count);
                Check(data<r.Length);
                foreach(var g in groups)
                for(int i=0;i<g.Count;i++)
                {
                    var row=r.Read(g.Start+(width+8L)*i,width+8);
                    string name=Path.ChangeExtension(CString(row.AsSpan(0,width)).ToLowerInvariant(),g.Ext);
                    long pos=U32(row.AsSpan(width+4));
                    Check(pos>=data);
                    r.Add(name,pos,U32(row.AsSpan(width)),g.Ext is "scr" or "wsc"?Storage.RotateTwo:Storage.Plain);
                }
                return;
            }
            catch(Exception ex) when(ex is InvalidDataException or System.Text.DecoderFallbackException)
            { r.Rows.Clear(); }
        }
        Check(false);
    }

    private static byte[] RestoreWillPsp(byte[] data,CancellationToken token)
    {
        Check(data.Length>=5);
        int size=checked((int)U32(data));
        Check(size is >0 and <=LegacyCompression.MaxOutput);
        byte[] raw=new byte[size],dictionary=new byte[4096];
        int cursor=4,dst=0,dictionaryPos=1;
        while(dst<size)
        {
            token.ThrowIfCancellationRequested();
            Check(cursor<data.Length);
            int flags=data[cursor++];
            for(int bit=0;bit<8 && dst<size;bit++)
            {
                Check(cursor<data.Length);
                if((flags&(1<<bit))!=0)
                {
                    byte v=data[cursor++];
                    raw[dst++]=v;dictionary[dictionaryPos++&4095]=v;
                }
                else
                {
                    Check(cursor<=data.Length-2);
                    int hi=data[cursor++],lo=data[cursor++],src=hi*16+(lo>>4),run=2+(lo&15);
                    Check(run<=size-dst);
                    for(int i=0;i<run;i++)
                    {
                        byte v=dictionary[src++&4095];
                        raw[dst++]=v;dictionary[dictionaryPos++&4095]=v;
                    }
                }
            }
        }
        return raw;
    }

    private static void OtemotoDirectory(DirectoryReader r)
    {
        int count=Count(r.Dword(12));long at=r.Dword(4);
        Check(at>=16 && at<r.Length);
        for(int i=0;i<count;i++)
        {
            var desc=r.Read(at,16);
            int raw=checked((int)U32(desc));
            long len=U32(desc.AsSpan(4)),pos=U32(desc.AsSpan(8));
            int n=checked((int)U32(desc.AsSpan(12)));
            Check(n is >0 and <=256 && pos>=16);
            string name=CString(r.Read(at+16,n));
            r.Add(name,pos,len,raw==len?Storage.Plain:Storage.Lzss,raw);
            at+=16+n;
        }
    }

    private static void MixwillDirectory(DirectoryReader r)
    {
        int count=Count(r.Dword(0x10004));long end=0x10008+264L*count;
        for(int i=0;i<count;i++)
        {
            var row=r.Read(0x10008+264L*i,264);
            int n=0;
            for(;n<256;n++){row[n]^=(byte)n;if(row[n]==0)break;}
            Check(n>0);
            string name=CString(row.AsSpan(0,n));
            long pos=U32(row.AsSpan(260));Check(pos>=end);
            r.Add(name,pos,U32(row.AsSpan(256)),Storage.MixwillXor,
                expanded:Path.GetExtension(name).Equals(".txt",StringComparison.OrdinalIgnoreCase)?0:256);
        }
    }

    private static void LiarDirectory(DirectoryReader r,long start,long end,string parent,int depth)
    {
        Check(depth<16 && start<=end-12);
        int count=Count(r.Dword(start+8));
        long limit=start+12+r.Dword(start+4);
        Check(limit>=start+12+40L*count && limit<end);
        for(int i=0;i<count;i++)
        {
            var row=r.Read(start+12+40L*i,40);
            string n=parent+CString(row.AsSpan(0,32));
            long pos=limit+U32(row.AsSpan(32)),size=U32(row.AsSpan(36));
            Check(pos<=end-size);
            if(size>=12 && Path.GetExtension(n).Equals(".xfl",StringComparison.OrdinalIgnoreCase) &&
                r.Dword(pos)==0x0001424c)
                LiarDirectory(r,pos,pos+size,n+"/",depth+1);
            else r.Add(n,pos,size);
        }
    }

    private static void CrowdWaves(DirectoryReader r)
    {
        int n=Count(r.Word(4)),count=Count(r.Word(6));Check(n<=256);
        long table=8+n*20L,baseOffset=table+count*24L;
        Check(baseOffset<r.Length);
        var formats=new (int Channels,int Rate,int Bits)[n];
        for(int i=0;i<n;i++)
        {
            var row=r.Read(8+20L*i,20);
            int channels=U16(row.AsSpan(2)),rate=checked((int)U32(row.AsSpan(4))),bits=U16(row.AsSpan(12));
            Check(U16(row)==1 && channels is 1 or 2 && bits is 8 or 16 or 24 or 32 &&
                  U16(row.AsSpan(14))==channels*bits/8 && U32(row.AsSpan(8))==(long)rate*channels*bits/8);
            formats[i]=(channels,rate,bits);
        }
        for(int i=0;i<count;i++)
        {
            var row=r.Read(table+24L*i,24);
            int id=U16(row);Check(id<n);
            string name=CString(row.AsSpan(2,10))+".wav";
            long offset=BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(16));
            Check(offset>=0 && offset<=r.Length-baseOffset);
            var (channels,rate,bits)=formats[id];
            r.Add(name,baseOffset+offset,U32(row.AsSpan(12)),Storage.Pcm,rate,channels:channels,bits:bits);
        }
    }

    private static void NitroPak(DirectoryReader r)
    {
        const int indexStart=276;
        uint version=r.Dword(0);Check(version is 2 or 3);
        bool v3=version==3;
        uint key=0;
        if(v3)
        {
            byte[] name=r.Read(4,256);
            int n=name.AsSpan().IndexOf((byte)0);Check(n is >0 and <=16 && r.Dword(260)==100);
            foreach(byte b in name.AsSpan(0,n))Check(b is >=32 and <128);
            key=NitroKey(name.AsSpan(0,n));
        }
        int count=Count(v3?r.Dword(268)^key:r.Dword(4));
        int raw=checked((int)(v3?r.Dword(264)^key:r.Dword(8)));
        int packed=checked((int)(v3?r.Dword(272)^100:r.Dword(12)));
        Check(raw>0 && packed>0 && indexStart+packed<r.Length);
        byte[] index=LegacyCompression.Inflate(r.Read(indexStart,packed),r.Cancellation,raw);
        int at=0;
        for(int i=0;i<count;i++)
        {
            Check(at<=index.Length-4);
            int n=checked((int)U32(index.AsSpan(at)));at+=4;
            Check(n is >0 and <=1024 && n<=index.Length-at-20);
            var name=index.AsSpan(at,n);at+=n;
            uint mask=v3?NitroKey(name):0;
            var e=index.AsSpan(at,20);at+=20;
            long pos=indexStart+packed+(long)(U32(e)^mask);
            int expanded=checked((int)(U32(e[4..])^mask));
            bool compressed=(U32(e[12..])^mask)!=0;
            long size=compressed?U32(e[16..])^mask:v3?expanded:U32(e[8..]);
            Storage codec=compressed?Storage.Zlib:v3?Storage.NitroPrefix:Storage.Plain;
            r.Add(CString(name),pos,size,codec,expanded,mask:codec==Storage.NitroPrefix?
                [(byte)mask,(byte)(mask>>8),(byte)(mask>>16),(byte)(mask>>24)]:null);
        }
        Check(at==index.Length);
    }

    private static uint NitroKey(ReadOnlySpan<byte> name)
    {
        int key=0;
        foreach(byte b in name)key=unchecked(key*137+(sbyte)b);
        return unchecked((uint)key);
    }

    private static byte[] RestorePositionXor(byte[] bytes,Entry e,CancellationToken token)
    {
        int count=e.Method switch {Storage.MixwillXor when e.Expanded!=0=>Math.Min(bytes.Length,e.Expanded),
             Storage.NitroPrefix=>Math.Min(16,bytes.Length),_=>bytes.Length};
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            bytes[i]=e.Method switch
            {
                Storage.RotateTwo=>(byte)((bytes[i]>>2)|(bytes[i]<<6)),
                Storage.MixwillXor=>(byte)(bytes[i]^i),
                Storage.NitroPrefix=>(byte)(bytes[i]^e.Buffer![i&3]),
                _=>(byte)(bytes[i]^((i+2)^e.Key))
            };
        }
        return bytes;
    }
}
