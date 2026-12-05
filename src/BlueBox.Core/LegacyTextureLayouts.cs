namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadFc01Clm(byte[] data,CancellationToken token)
    {
        Need(data.Length>64);
        int w=I(data,28),h=I(data,32),depth=I(data,36),length=I(data,40),at=I(data,16);
        int count=PixelCount(w,h),paletteBytes=depth==8?1024:0;
        Need(depth is 8 or 24 or 32 && length==count*(depth/8) && at>=64 && at<data.Length-paletteBytes);
        var unpacked=LegacyCompression.Lzss(data.AsSpan(at+paletteBytes),token,length,budget:MaxBytes,positionThenLength:true);
        return depth==8?FromPalette(w,h,unpacked,data.AsSpan(at,1024),w,token,false):
            Raster(w,h,unpacked,depth/8,false,false,token);
    }

    internal static string? CbmPalettePath(string folder,string name)
    {
        string stem=Path.GetFileNameWithoutExtension(name);
        string exact=Path.Combine(folder,stem+".pal");
        if(File.Exists(exact))return exact;
        if(stem.Length>3)
        {
            stem=stem[..3];
            string shortName=Path.Combine(folder,stem+".pal");
            if(File.Exists(shortName))return shortName;
        }
        foreach(string suffix in new[]{"_2.pal","_1.pal"})
        {
            string candidate=Path.Combine(folder,stem+suffix);
            if(File.Exists(candidate))return candidate;
        }
        return null;
    }

    internal static (byte[] Body,string Ext) ReadKeroCbm(byte[] data,string? folder,string name,CancellationToken token)
    {
        Need(data.Length>=16);
        int w=I(data,4),h=I(data,8),count=PixelCount(w,h),declared=I(data,12);
        Need(declared==data.Length-16 && count<=declared);
        var indexes=data.AsSpan(16,count);
        if(folder==null || CbmPalettePath(folder,name) is not {} path)return Gray(w,h,indexes,false,token);
        Span<byte> source=stackalloc byte[768];
        try
        {
            using var input=File.OpenRead(path);
            input.ReadExactly(source);
        }
        catch(IOException)
        {
            return Gray(w,h,indexes,false,token);
        }
        Span<byte> palette=stackalloc byte[1024];
        for(int i=0;i<256;i++)source.Slice(3*i,3).CopyTo(palette.Slice(4*i,3));
        return FromPalette(w,h,indexes,palette,w,token,false);
    }

    private static (byte[] Body,string Ext) ReadFc01Til(byte[] data,CancellationToken token)
    {
        Need(data.Length>=20);
        int w=I(data,4),h=I(data,8),tw=I(data,12),th=I(data,16),pitch=4*w;
        var pixels=new byte[4*PixelCount(w,h)];
        Need(tw>0 && th>0 && tw<=w && th<=h);
        int cursor=20;
        for(int ty=0;ty<h/th;ty++)
            for(int tx=0;tx<w/tw;tx++)
                for(int row=0;row<th;row++)
                {
                    token.ThrowIfCancellationRequested();
                    Need(cursor<=data.Length-8);
                    int length=I(data,cursor);
                    Need(length>=8 && length<=data.Length-cursor);
                    if(I(data,cursor+4)!=0)
                    {
                        Need(length>=16);
                        int skip=I(data,cursor+8),count=I(data,cursor+12);
                        Need(skip>=0 && skip<=tw && count>=0 && count<=tw-skip && 4*count<=length-16);
                        int dest=pitch*(ty*th+row)+4*(tx*tw+skip);
                        data.AsSpan(cursor+16,4*count).CopyTo(pixels.AsSpan(dest,4*count));
                    }
                    cursor+=length;
                }
        return Encode(w,h,pixels,token);
    }

    private static (byte[] Body,string Ext) ReadVioletGra(byte[] data,CancellationToken token)
    {
        Need(data.Length>=20);
        int w=I(data,4),h=I(data,8),type=I(data,0),at=type==1?24:20;
        Need(data.Length>=at);
        int depth=type==1?I(data,12):type==0x73616d?8:24,pitch=checked((w*(depth/8)+3)&~3);
        PixelCount(w,h);
        Need(depth is 8 or 24 or 32);
        int stored=I(data,at-8),length=I(data,at-4);
        Need(stored>0 && stored<=data.Length-at && length==(long)pitch*h);
        var decoded=LegacyCompression.Lzss(data.AsSpan(at,stored),token,length,budget:MaxBytes);
        if(depth!=8)return Raster(w,h,decoded,depth/8,true,depth==32,token,pitch);
        byte[] gray=new byte[w*h];
        for(int y=0;y<h;y++)decoded.AsSpan(y*pitch,w).CopyTo(gray.AsSpan(y*w,w));
        return Gray(w,h,gray,true,token);
    }

    private static (byte[] Body,string Ext) ReadTanukiAmap(byte[] data,CancellationToken token)
    {
        Need(data.Length>20);
        int w=U(data,4),h=U(data,6),length=PixelCount(w,h);
        Need(length==I(data,16));
        return Gray(w,h,ReadInvertedDictionary(data.AsSpan(20),length,false,token),false,token);
    }

    private static (byte[] Body,string Ext) ReadTinkerbellTb1(byte[] data,CancellationToken token)
    {
        Need(data.Length>24 && U(data,16)==24);
        int w=U(data,12),h=U(data,14),length=3*PixelCount(w,h);
        return Raster(w,h,ReadInvertedDictionary(data.AsSpan(24),length,true,token),3,true,false,token);
    }

    private static byte[] ReadInvertedDictionary(ReadOnlySpan<byte> data,int length,bool tinkerbell,CancellationToken token)
    {
        var output=new byte[length];
        byte[] ring=new byte[4096];
        int head=0xfee,read=0,outAt=0;
        while(outAt<length)
        {
            token.ThrowIfCancellationRequested();
            Need(read<data.Length);
            int flags=data[read++]^(tinkerbell?255:0);
            for(int bit=0;bit<8 && outAt<length;bit++)
            {
                Need(read<data.Length);
                if((flags&(1<<(tinkerbell?7-bit:bit)))!=0)
                {
                    Write((byte)(data[read++]^(tinkerbell?255:0)));
                    continue;
                }
                Need(read<=data.Length-2);
                int word=U(data,read);
                read+=2;
                int offset,count;
                if(tinkerbell)
                {
                    word^=65535;
                    offset=word>>4;
                    count=Math.Min(3+(word&15),length-outAt);
                }
                else
                {
                    offset=(word&255)|((word>>4)&3840);
                    count=3+((~word>>8)&15);
                    Need(count<=length-outAt);
                }
                for(int i=0;i<count;i++)Write(ring[offset++&4095]);
            }
        }
        return output;

        void Write(byte value)
        {
            output[outAt++]=value;
            ring[head++&4095]=value;
        }
    }

    private static (byte[] Body,string Ext) ReadEaglsGr(byte[] data,CancellationToken token)
    {
        var header=LegacyCompression.Lzss(data,token,54,budget:MaxBytes,stopAtExpected:true);
        Need(header.AsSpan().StartsWith("BM"u8));
        if(U(header,28)!=32)
        {
            int length=I(header,2);
            byte[] image=length is >=54 and <=MaxBytes
                ? LegacyCompression.Lzss(data,token,length,budget:MaxBytes,stopAtExpected:true)
                : LegacyCompression.Lzss(data,token,budget:MaxBytes);
            return (image,".bmp");
        }
        int w=I(header,18),h=I(header,22),count=PixelCount(w,h);
        Need(I(header,14)==40 && I(header,10)==54 && I(header,30)==0 && 54L+4*count<=MaxBytes);
        var bmp=LegacyCompression.Lzss(data,token,54+4*count,budget:MaxBytes,stopAtExpected:true);
        return Raster(w,h,bmp.AsSpan(54,4*count),4,true,true,token);
    }
}
