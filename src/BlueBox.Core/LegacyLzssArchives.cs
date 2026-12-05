using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadLzssArchive(DirectoryReader reader,string key)
    {
        switch(key)
        {
            case "ARC/~ARCHIVE": CarriereScenarios(reader);break;
            case "ARC/arcx": PinpaiArchive(reader);break;
            case "DAT/SAKURA": ReadAcmprsArchive(reader,sakura:true);break;
            case "BIN/MUGI": MugiArchive(reader);break;
            case "DAT/NekoSDK": NekoSdkArchive(reader);break;
            case "CDT": NejiiCdt(reader);break;
            case "IFL": SilkyIfl(reader);break;
            case "DL1": CsWareDl1(reader);break;
            case "BIN/ARC1": AlternaArchive(reader);break;
            case "TTD/MORNING":
            case "TTD/MELONPAN": TtdDirectory(reader,key=="TTD/MORNING");break;
            default: ReadTextArchive(reader,key);break;
        }
    }

    private static void CarriereScenarios(DirectoryReader reader)
    {
        int stored=checked((int)reader.Dword(8));
        Check(stored>=12 && stored<=LegacyCompression.MaxOutput && 8L+stored<=reader.Length);
        long dataStart=8L+stored;
        var table=RestoreCarriereLayer(reader.Read(8,stored,LegacyCompression.MaxOutput),reader.Cancellation);
        Check(table.Length>=4);
        int count=Count(U32(table));
        Check(4+268L*count<=table.Length);
        for(int i=0;i<count;i++)
        {
            Span<byte> row=table.AsSpan(4+268*i,268);
            long offset=dataStart+U32(row[260..]);
            long length=U32(row[264..]);
            Check(length>=12);
            reader.Add(CString(row[..260]),offset,length,Storage.CarriereLayer);
        }
    }

    private static void PinpaiArchive(DirectoryReader reader)
    {
        int count=Count(reader.Dword(4));
        long end=16+32L*count;
        Check(end<reader.Length);
        bool stored=reader.Stem.Equals("wav",StringComparison.OrdinalIgnoreCase);
        for(long at=16;at<end;at+=32)
        {
            byte[] row=reader.Read(at,32);
            long offset=U32(row.AsSpan(20)),length=U32(row.AsSpan(16));
            Check(offset>=end && offset<=reader.Length-length);
            string name=CString(row.AsSpan(0,16));
            if(stored)reader.Add(name,offset,length);
            else
            {
                Check(length>4);
                reader.Add(name,offset+4,length-4,Storage.Lzss,OutputLength(reader.Dword(offset)));
            }
        }
    }

    private static void ReadAcmprsArchive(DirectoryReader reader,bool sakura)
    {
        int count=Count(reader.Dword(0));
        long end=32+272L*count;
        bool sakuraLayout=reader.Dword(4)!=0;
        Check(end<reader.Length && (sakura || !sakuraLayout));
        for(long at=32;at<end;at+=272)
        {
            byte[] row=reader.Read(at,272);
            string name=CString(row.AsSpan(0,256));
            bool alias=name.EndsWith(".pr3",StringComparison.OrdinalIgnoreCase);
            long offset=U32(row.AsSpan(260)),length=U32(row.AsSpan(256));
            Check(offset>=end && offset<=reader.Length-length && (sakura || length>0));
            if(length>=36 && At(reader.Read(offset,8),"ACMPRS03"u8))
            {
                long packed=reader.Dword(offset+20);
                Check(packed>0 && packed<=length-36);
                sakuraLayout|=alias;
                reader.Add(sakura && alias?name[..^4]:name,offset+36,packed,Storage.Lzss);
            }
            else reader.Add(sakura && alias?name[..^4]:name,offset,length);
        }
        // The Youkai reader covers the shared layout when the Sakura markers are absent.
        Check(sakura==sakuraLayout);
    }

    private static void MugiArchive(DirectoryReader reader)
    {
        const int floor=0xc000;
        Check(reader.Length>floor && reader.Length<=uint.MaxValue && reader.Dword(0x8000)==floor);
        var starts=new List<long>();
        for(int i=0;i<0x800;i++)
        {
            long next=reader.Dword(0x8000+4*i);
            Check(next>=floor && next<=reader.Length && (starts.Count==0 || next>=starts[^1]));
            if(next==reader.Length)break;
            starts.Add(next);
        }
        Check(starts.Count is >=2 and <0x800 && reader.Dword(0x8000+4*starts.Count)==reader.Length);
        // The last non-EOF offset marks the beginning of the archive trailer.
        for(int i=0;i<starts.Count-1;i++)
        {
            long size=starts[i+1]-starts[i];
            uint declared=reader.Dword(0xa000+4*i);
            bool packed=size!=declared;
            reader.Add(CString(reader.Read(16*i,16)),starts[i],size,
                packed?Storage.Lzss:Storage.Plain,packed?OutputLength(declared):0);
        }
    }

    private static void NekoSdkArchive(DirectoryReader reader)
    {
        const uint mask=0xcacaca;
        const int width=140;
        long floor=reader.Dword(136)^mask;
        int count=Count(floor%width==0?floor/width-1:0);
        Check(floor<reader.Length);
        for(int i=0;i<count;i++)
        {
            byte[] row=reader.Read(i*width,width);
            long offset=U32(row.AsSpan(136))^mask,length=U32(row.AsSpan(132))^mask;
            uint declared=U32(row.AsSpan(128))^mask;
            Check(offset>=floor);
            reader.Add(CString(row.AsSpan(0,128)),offset,length,declared==0?Storage.Plain:Storage.Lzss,
                declared==0?0:OutputLength(declared));
        }
    }

    private static void NejiiCdt(DirectoryReader reader)
    {
        long tail=reader.Length-12;
        Check(tail>0 && At(reader.Read(tail,4),"RK1\0"u8));
        int count=Count(reader.Dword(tail+4));
        long directory=reader.Dword(tail+8),end=directory+32L*count;
        Check(end<=tail);
        for(long row=directory;row<end;row+=32)
        {
            byte[] h=reader.Read(row,32);
            long offset=U32(h.AsSpan(28)),length=U32(h.AsSpan(16));
            bool packed=U32(h.AsSpan(24))!=0;
            uint declared=U32(h.AsSpan(20));
            Check(offset<=tail-length && (offset>=end || offset+length<=directory));
            reader.Add(CString(h.AsSpan(0,16)),offset,length,packed?Storage.Lzss:Storage.Plain,
                packed && declared!=0?OutputLength(declared):0);
        }
    }

    private static void SilkyIfl(DirectoryReader reader)
    {
        long floor=reader.Dword(4);
        int count=Count(reader.Dword(8));
        long end=12+24L*count;
        Check(floor>=end && floor<reader.Length);
        for(long row=12;row<end;row+=24)
        {
            byte[] h=reader.Read(row,24);
            string name=CString(h.AsSpan(0,16));
            long offset=U32(h.AsSpan(16)),length=U32(h.AsSpan(20));
            Check(offset>=floor && offset<=reader.Length-length);
            if(length>12 && !name.EndsWith(".grd",StringComparison.OrdinalIgnoreCase) &&
                At(reader.Read(offset,8),"CMP_"u8))
                reader.Add(name,offset+12,length-12,Storage.LacSpaceLzss,OutputLength(reader.Dword(offset+4)));
            else reader.Add(name,offset,length);
        }
    }

    private static void CsWareDl1(DirectoryReader reader)
    {
        int count=Count(reader.Word(8));
        Check(count<=short.MaxValue);
        long index=reader.Dword(10),at=16,end=index+16L*count;
        Check(index>=at && end<=reader.Length);
        for(long row=index;row<end;row+=16)
        {
            byte[] h=reader.Read(row,16);
            string name=CString(h.AsSpan(0,12));
            long length=U32(h.AsSpan(12));
            Check(at<=index-length);
            if(length>=2 && At(reader.Read(at,2),"LZ"u8))
            {
                Check(length>10);
                reader.Add(name,at+10,length-10,Storage.Lzss,OutputLength(reader.Dword(at+6)));
            }
            else reader.Add(name,at,length);
            at+=length;
        }
    }

    private static void AlternaArchive(DirectoryReader reader)
    {
        byte[] index=Sidecar(reader,reader.Stem+".lst");
        Check(index.Length>=16 && At(index,"ARC1.00"u8));
        int count=Count(U32(index.AsSpan(8)));
        Check(16+48L*count<=index.Length);
        for(int i=0;i<count;i++)
        {
            Span<byte> row=index.AsSpan(16+48*i,48);
            Span<byte> nameBytes=row[16..];
            for(int j=0;j<nameBytes.Length && nameBytes[j]!=0;j++)nameBytes[j]^=128;
            string name=CString(nameBytes);
            long offset=U32(row[12..]),length=U32(row[8..]);
            Check(offset<=reader.Length-length);
            bool packed=U32(row)!=0 && length>=4 && At(reader.Read(offset,4),"LZSS"u8);
            if(packed)
            {
                Check(length>8);
                uint declared=U32(row[4..]);
                reader.Add(name,offset+8,length-8,Storage.MorningLzss,declared==0?0:OutputLength(declared));
            }
            else reader.Add(name,offset,length);
        }
    }

    private static void TtdDirectory(DirectoryReader reader,bool morning)
    {
        int count=Count(reader.Dword(morning?12:4));
        long start=morning?20:12;
        int width=morning?44:checked((int)(reader.Dword(16)-start)/count);
        Check(width is >=20 and <=1036);
        long end=start+width*(long)count;
        Check(end<reader.Length && (morning || end==reader.Dword(16)));
        uint mask=morning?reader.Dword(4):0;
        for(long pos=start;pos<end;pos+=width)
        {
            byte[] row=reader.Read(pos,width);
            if(mask!=0)
            {
                for(int i=0;i<row.Length;i+=4)
                {
                    var field=row.AsSpan(i,4);
                    BinaryPrimitives.WriteUInt32LittleEndian(field,U32(field)^mask);
                }
            }
            long offset=U32(row.AsSpan(4)),length=U32(row);
            Check(offset>=end && offset<=reader.Length-length);
            string name=CString(row.AsSpan(12));
            if(length>8 && At(reader.Read(offset,4),"DSFF"u8))
            {
                int expanded=morning?0:OutputLength(reader.Dword(offset+4));
                reader.Add(name,offset+8,length-8,Storage.MorningLzss,expanded);
            }
            else reader.Add(name,offset,length);
        }
    }

    private static int OutputLength(uint length)
    {
        Check(length is >0 and <=LegacyCompression.MaxOutput);
        return checked((int)length);
    }

    private static byte[] RestoreCarriereLayer(byte[] layer,CancellationToken token)
    {
        Check(layer.Length>=12 && U32(layer)==layer.Length);
        uint flags=U32(layer.AsSpan(4));
        uint length=U32(layer.AsSpan(8));
        Check((flags&~3u)==0);
        var data=layer.AsSpan(12);
        if((flags&1)!=0)
            for(int i=0;i<data.Length;i++)
            {
                if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                data[i]^=255;
            }
        if((flags&2)!=0)return LegacyCompression.Lzss(data,token,OutputLength(length));
        Check(length==data.Length);
        return data.ToArray();
    }
}
