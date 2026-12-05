namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void FormatImagePackDirectory(DirectoryReader reader,string tag)
    {
        switch(tag)
        {
            case "FA2": FosterFa2(reader);break;
            case "EP1": EbisuFrames(reader);break;
            case "LB5": JupiterIndex(reader);break;
            case "BG/Xuse":case "H/Xuse": XusePictures(reader,tag=="H/Xuse");break;
            case "CHR/AIRYU": AiryuPictures(reader);break;
            case "ABM/FRAMES": LilimFrames(reader);break;
            default: ReadSupplementalPack(reader,tag);break;
        }
    }

    private static void FosterFa2(DirectoryReader reader)
    {
        int count=Count(reader.Dword(12));
        long directory=reader.Dword(8);
        bool packed=(reader.Byte(4)&1)!=0;
        Check(directory>=16 && directory<reader.Length);
        byte[] index=packed?RestoreFa2(reader.Read(directory,checked((int)(reader.Length-directory)),LegacyCompression.MaxOutput),
            32*count,reader.Cancellation):reader.Read(directory,32*count);
        long offset=16;
        for(int i=0;i<count;i++)
        {
            var h=index.AsSpan(32*i,32);
            string name=CString(h[..15]);
            long size=U32(h[28..]);
            bool compressed=(h[15]&2)!=0;
            Check(offset<=directory-size);
            uint expanded=U32(h[24..]);
            reader.Add(name,offset,size,compressed?Storage.Fa2Lz:Storage.Plain,compressed?OutputLength(expanded):0);
            offset+=(size+15)&~15L;
        }
    }

    private static byte[] RestoreFa2(byte[] data,int length,CancellationToken token)
    {
        var output=new byte[length];
        uint flags=0;
        int remaining=0,at=0,write=0;
        while(write<length)
        {
            token.ThrowIfCancellationRequested();
            if(Bit()!=0)
            {
                output[write++]=(byte)Next();
                continue;
            }
            int distance,count;
            if(Bit()!=0)
            {
                distance=Bit()!=0?0x100+(Next()<<3)+Bits(3):Next();
                if(distance>=0x8ff)break;
                count=2;
            }
            else
            {
                bool large=Bit()==0;
                int extra=1;
                if(large)
                    while(extra<4 && Bit()==0)extra++;
                distance=((Next()+(large?0x100:0))<<extra)+Bits(extra);
                int mode=0;
                while(mode<5 && Bit()==0)mode++;
                count=mode switch {0=>3,1=>4,2=>5+Bit(),3=>7+Bits(2),4=>11+Bits(4),_=>27+Next()};
            }
            distance++;
            Check(distance<=write && count<=length-write);
            for(int i=0;i<count;i++,write++)output[write]=output[write-distance];
        }
        return output;

        int Bit()
        {
            if(remaining==0)
            {
                Check(at<=data.Length-4);
                flags=U32(data.AsSpan(at));
                at+=4;
                remaining=32;
            }
            int value=(int)(flags>>31);
            flags<<=1;
            remaining--;
            return value;
        }

        int Bits(int count)
        {
            int value=0;
            for(int i=0;i<count;i++)value=(value<<1)|Bit();
            return value;
        }

        int Next()
        {
            Check(at<data.Length);
            return data[at++];
        }
    }

    private static void EbisuFrames(DirectoryReader reader)
    {
        for(long at=8;at<reader.Length;)
        {
            byte[] header=reader.Read(at,48);
            var frame=new FrameGeometry(0,0,Signed(U32(header.AsSpan(32))),Signed(U32(header.AsSpan(36))),4);
            _=frame.ByteCount;
            string name=CString(header.AsSpan(0,32));
            int packed=U32(header.AsSpan(40)) is >=4 and <=7?1:0;
            long size=U32(header.AsSpan(44));
            Check(size>0 && (packed!=0 || size>=frame.ByteCount));
            reader.Add(name,at+48,size,Storage.EbisuImage,key:(byte)packed,frame:frame);
            at+=48+size;
        }
    }

    private static byte[] RestoreEbisu(byte[] bytes,Entry entry,CancellationToken token)
    {
        var frame=entry.Frame!;
        byte[] pixels=entry.Key==0?bytes.AsSpan(0,frame.ByteCount).ToArray():
            LegacyCompression.Lzss(bytes,token,frame.ByteCount,ringStart:0xff0);
        return PgdPng.Encode(new(){Width=frame.Width,Height=frame.Height,Bgra=pixels},token);
    }

    private static void JupiterIndex(DirectoryReader reader)
    {
        var index=Sidecar(reader,reader.Stem+".idx");
        Check(index.Length>=4);
        int count=Count(U32(index));
        Check(4+24L*count<=index.Length);
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(4+24*i,24);
            long offset=U32(row),length=U32(row[4..]);
            string name=CString(row[9..]);
            Check(offset<=reader.Length-length);
            bool unknown=length>=18 && reader.Dword(offset)==0x88888888 && reader.Word(offset+16)==0x4d42;
            reader.Add(name,offset,length,unknown?Storage.Unsupported:Storage.Plain);
        }
    }

    private static (int Width,int Height,int Bytes) XuseSize(string leaf,bool character)
    {
        if(character)
            return leaf.StartsWith('H') || leaf.StartsWith('h')?
                (leaf.EndsWith("W",StringComparison.OrdinalIgnoreCase)?(320,480,0x2a700):(280,480,0x25480)):default;
        if(leaf.StartsWith("sbg",StringComparison.OrdinalIgnoreCase))return (640,960,0x96400);
        if(leaf.StartsWith("bg00",StringComparison.OrdinalIgnoreCase))return (640,480,0x4b400);
        return default;
    }

    private static bool IsSizedXuseResource(string name,long length,bool character)
    {
        if(Path.GetExtension(name).Length>0)return false;
        var shape=XuseSize(name,character);
        return shape.Bytes>0 && length>=shape.Bytes && length%shape.Bytes==0;
    }

    private static void XusePictures(DirectoryReader reader,bool character)
    {
        var shape=XuseSize(reader.FileName,character);
        Check(shape.Bytes>0 && Path.GetExtension(reader.FileName).Length==0);
        int count=Whole(reader.Length,shape.Bytes);
        var frame=new FrameGeometry(0,0,shape.Width,shape.Height,4);
        for(int i=0;i<count;i++)
            reader.Add(AssetOrdinal(reader.FileName,i,4),i*(long)shape.Bytes,shape.Bytes,Storage.XuseBitmap,
                key:character?(byte)1:(byte)0,frame:frame);
    }

    private static (int Width,int Height) AiryuSize(long length)
    {
        if(length>=0x96000 && length%0x96000==0)return (640,480);
        if(length>=0x4b000 && length%0x4b000==0)return (320,480);
        if(length>=0x19000 && length%0x19000==0)return (200,256);
        return default;
    }

    private static void AiryuPictures(DirectoryReader reader)
    {
        var (width,height)=AiryuSize(reader.Length);
        Check(width>0);
        int size=width*height*2,count=Whole(reader.Length,size);
        var frame=new FrameGeometry(0,0,width,height,4);
        for(int n=0;n<count;n++)
            reader.Add(n.ToString("D5",System.Globalization.CultureInfo.InvariantCulture),n*(long)size,
                size,Storage.AiryuBitmap,frame:frame);
    }

    private static void LilimFrames(DirectoryReader reader)
    {
        var header=reader.Read(0,70);
        Check(U16(header.AsSpan(28))==1);
        int count=Count(U16(header.AsSpan(58)));
        Check(count is >=2 and <=short.MaxValue);
        int width=Signed(U32(header.AsSpan(18))),height=Signed(U32(header.AsSpan(22)));
        var frame=new FrameGeometry(0,0,width,height,3);
        int raster=frame.ByteCount;
        long floor=66+4L*count,offset=U32(header.AsSpan(66));
        Check(offset>=floor && offset<=reader.Length-raster);
        for(int i=0;i<count;i++)
        {
            long end=i+1==count?reader.Length:reader.Dword(70+4L*i);
            Check(offset<end && end<=reader.Length && (i!=0 || raster<=end-offset));
            reader.Add(AssetOrdinal(reader.Stem,i,4),offset,end-offset,Storage.LilimFrame,frame:frame);
            offset=end;
        }
    }

    private static byte[] RestoreLilimFrame(DirectoryReader reader,Entry entry,FrameSequence frames,CancellationToken token)
    {
        var f=entry.Frame!;
        long baseline=reader.Dword(66);
        var initial=frames.Previous??=reader.Read(baseline,f.ByteCount,LegacyCompression.MaxOutput);
        var data=entry.Offset==baseline?initial:LegacyPictures.LilimDelta(
            reader.Read(entry.Offset,checked((int)entry.Length),LegacyCompression.MaxOutput),initial,token);
        return LegacyPictures.PackedBgrPng(f.Width,f.Height,data,token);
    }
}
