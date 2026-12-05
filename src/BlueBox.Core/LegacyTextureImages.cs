namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? TextureCandidate(ReadOnlySpan<byte> data,string ext,long length)
    {
        if(data.StartsWith("GPC0"u8))return "GTX";
        if(data.StartsWith("$SYG"u8))return "SYG";
        if(data.StartsWith("BIZ2"u8))return "BIZ/2";
        if(data.StartsWith("NGP "u8))return "NGP";
        if(data.StartsWith("WBI-V1.00\0"u8))return "WBI";
        if(data.StartsWith("CLM 1.00"u8))return "CLM";
        if(data.StartsWith("CBM\0"u8))return "CBM";
        if(data.StartsWith("LEAF64K"u8))return "TB1";
        if(data.StartsWith("TIL0"u8))return "TIL";
        if(data.StartsWith("AMAP"u8))return "AMAP";
        if(data.StartsWith("gra\0"u8) || data.StartsWith("mas\0"u8) ||
            ext is ".gra" or ".mas" && data.Length>=24 && I(data,0)==1 && I(data,12) is 8 or 24 or 32 &&
            I(data,16)==length-24)return "GRA";
        if(ext==".mtg" && data.Length>=16)
        {
            int w=I(data,0),h=I(data,4),size=I(data,8),alpha=I(data,12);
            if(w>0 && h>0 && (long)w*h<=MaxPixels && alpha is 0 or 1 &&
                size>=3L*w*h && 16L+size+(long)w*h*alpha<=length)return "MTG";
        }
        if(ext==".tim" && length>1024)return "TIM/SLG";
        if(ext==".gr" && (data[0]&3)==3 && data[1..].StartsWith("BM"u8))return "GR";
        return null;
    }

    private static (byte[] Body,string Ext) ReadLegacyTexture(byte[] data,string tag,CancellationToken token)
    {
        switch(tag)
        {
            case "MTG": return ReadAsuraMtg(data,token);
            case "SYG": return ReadRisaSyg(data,token);
            case "GTX":
                Need(data.Length>=144 && (U(data,12)&0x3000)==0x2000 && U(data,0x54)==1);
                return Raster(U(data,0x50),U(data,0x52),data.AsSpan(144),4,false,true,token);
            case "TIM/SLG": return ReadSlgTim(data,token);
            case "BIZ/2": return ReadAdvizBiz2(data,token);
            case "NGP": return ReadNagsNgp(data,token);
            case "WBI": return ReadTobeWbi(data,token);
            case "CLM": return ReadFc01Clm(data,token);
            case "CBM": return ReadKeroCbm(data,null,"",token);
            case "TIL": return ReadFc01Til(data,token);
            case "GRA": return ReadVioletGra(data,token);
            case "AMAP": return ReadTanukiAmap(data,token);
            case "TB1": return ReadTinkerbellTb1(data,token);
            case "GR": return ReadEaglsGr(data,token);
            default: throw new InvalidDataException("未登记的图像布局");
        }
    }

    private static (byte[] Body,string Ext) ReadAsuraMtg(byte[] data,CancellationToken token)
    {
        int w=I(data,0),h=I(data,4),length=I(data,8),alpha=I(data,12);
        int count=PixelCount(w,h);
        Need(alpha is 0 or 1 && length>=3*count && 16L+length+count*alpha<=data.Length);
        var plane=data.AsSpan(16,3*count);
        return alpha==0?Raster(w,h,plane,3,false,false,token):
            JoinColorPlanes(w,h,plane,data.AsSpan(16+length,count),1,false,token);
    }

    private static (byte[] Body,string Ext) ReadRisaSyg(byte[] data,CancellationToken token)
    {
        Need(data.Length>=32);
        int w=I(data,16),h=I(data,20),offset=I(data,28),count=PixelCount(w,h);
        Need(32L+3*count<=data.Length);
        var plane=data.AsSpan(32,3*count);
        if(offset==0)return Raster(w,h,plane,3,false,false,token);
        Need(offset>=3*count && 32L+offset+count<=data.Length);
        return JoinColorPlanes(w,h,plane,data.AsSpan(32+offset,count),1,false,token);
    }

    private static (byte[] Body,string Ext) JoinColorPlanes(int w,int h,ReadOnlySpan<byte> bgr,
        ReadOnlySpan<byte> alpha,int alphaStep,bool flip,CancellationToken token)
    {
        int count=PixelCount(w,h);
        Need(bgr.Length==3*count && alpha.Length==alphaStep*count);
        var pixels=new byte[4*count];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int src=(flip?h-y-1:y)*w,dst=y*w;
            for(int x=0;x<w;x++,src++,dst++)
            {
                bgr.Slice(3*src,3).CopyTo(pixels.AsSpan(4*dst,3));
                pixels[4*dst+3]=alpha[alphaStep*src];
            }
        }
        return Encode(w,h,pixels,token);
    }

    private static (byte[] Body,string Ext) ReadSlgTim(byte[] data,CancellationToken token)
    {
        Need(data.Length>1024);
        uint state=(uint)(data[18]|data[42]<<8|data[98]<<16|data[118]<<24);
        for(int i=512;i<1024;i++)data[i]=unchecked((byte)(data[i]-TimByte(ref state)));
        Need(data.AsSpan(0x2de).StartsWith("TIM Data Ver 1.00\0"u8));
        int w=I(data,0x248),h=I(data,0x29c),pitch=I(data,0x2ba);
        PixelCount(w,h);
        Need(pitch>=3*w && (long)pitch*h<=data.Length-1024);
        Span<byte> keys=stackalloc byte[4096];
        for(int i=0;i<keys.Length;i++)keys[i]=TimByte(ref state);
        int count=pitch*h;
        var body=data.AsSpan(1024,count);
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            body[i]=unchecked((byte)(body[i]-keys[i&4095]));
        }
        return Raster(w,h,body,3,true,false,token,pitch);

        static byte TimByte(ref uint value)
        {
            value=unchecked(214013*value+2531011);
            return (byte)(value>>16);
        }
    }

    private static (byte[] Body,string Ext) ReadAdvizBiz2(byte[] data,CancellationToken token)
    {
        int w=U(data,4),h=U(data,6),length=3*PixelCount(w,h);
        var decoded=LegacyCompression.Lzss(data.AsSpan(8),token,budget:2*length);
        Need(decoded.Length>=length);
        return decoded.Length==2*length?
            JoinColorPlanes(w,h,decoded.AsSpan(0,length),decoded.AsSpan(length),3,true,token):
            Raster(w,h,decoded.AsSpan(0,length),3,true,false,token);
    }

    private static (byte[] Body,string Ext) ReadNagsNgp(byte[] data,CancellationToken token)
    {
        const int start=260;
        Need(data.Length>start);
        int stored=I(data,18),w=I(data,22),h=I(data,26),channels=U(data,30),length=I(data,256);
        Need(channels is 1 or 3 or 4 && stored>0 && stored<=data.Length-start && length==channels*PixelCount(w,h));
        byte[] raw=LegacyCompression.Inflate(data.AsSpan(start,stored),token,length);
        return channels==1?Gray(w,h,raw,false,token):Raster(w,h,raw,channels,false,channels==4,token);
    }

    private static (byte[] Body,string Ext) ReadTobeWbi(byte[] data,CancellationToken token)
    {
        Need(data.Length>32);
        int w=U(data,14),h=U(data,16),count=PixelCount(w,h),read=32;
        byte marker=data[28];
        byte[] pixels=new byte[3*count];
        bool escaped=false;
        for(int dst=0;dst<count;)
        {
            token.ThrowIfCancellationRequested();
            Need(read<=data.Length-(escaped?4:3));
            byte b=data[read++];
            if(escaped)read++;
            byte g=data[read++],r=data[read++];
            escaped=false;
            int n=1;
            if(read<data.Length && data[read]==marker)
            {
                Need(read<data.Length-1);
                if(data[read+1]==0)escaped=true;
                else { n=data[read+1];read+=2; }
            }
            Need(n<=count-dst);
            for(int end=dst+n;dst<end;dst++)
            {
                int pos=3*dst;
                pixels[pos]=b;pixels[pos+1]=g;pixels[pos+2]=r;
            }
        }
        return Raster(w,h,pixels,3,true,false,token);
    }
}
