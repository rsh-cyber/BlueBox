using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? MoreCandidate(ReadOnlySpan<byte> h,string ext,long size)
    {
        if(h.StartsWith("gpd\0"u8))return "GPD/ANKH";
        if(h.StartsWith("msk\0"u8))return "MSK/ANKH";
        if(h.StartsWith("GPD "u8))return "GPD";
        if(h.StartsWith("OPF "u8))return "OPF";
        if(h.StartsWith("BPD\0"u8))return "BPD";
        if(h.StartsWith("FB\x18\0"u8))return "FB";
        if(h.StartsWith("PCG0"u8))return "PCG";
        if(h.StartsWith("NBMP"u8) && I(h,4)==40)return "NBMP";
        if(h.StartsWith("GR2_"u8))return "GR2";
        if(h.StartsWith("*Pola"u8))return "GR2/Pola";
        if(ext==".htf" && I(h,0) is >=54 and <=16*1024*1024)return "HTF";
        if(h[0]==3 && I(h,1)==size-9 && I(h,5) is >=54 and <=MaxBytes)return "GDF/BMP";
        if(h.StartsWith("MA-CBF"u8))return "CBF/MA";
        if(h.StartsWith("g24a"u8))return "G24A";
        if(h.StartsWith("g2408"u8) && h[5] is (byte)'a' or (byte)'b')return "G2408A";
        if(h.StartsWith("RMT "u8))return "RMT";
        if(h.StartsWith("PGX\0"u8))return "PGX";
        if(h.StartsWith("CGKG"u8))return "KG";
        if(h.StartsWith("GT\x10"u8))return "GT/ApplePie";
        if(h.StartsWith("LUVLLATIO"u8))return "GR1/LUVL";
        if(h.StartsWith("cgd\0"u8))return "CGD/CARRIERE";
        if(I(h,0)==unchecked((int)0xee2fa397))return "GRA/KURUMI";
        if(h.StartsWith("HBM\0"u8))return "HBM";
        if(h.StartsWith("Rmsk"u8))return "RMSK/SILKY'S";
        int w=I(h,0),height=I(h,4);
        if(w>0 && height>0 && (long)w*height<=MaxPixels)
        {
            if(ext==".alp" && size==8L+(long)w*height)return "ALP/GAMESYSTEM";
            if(ext==".texb" && size==8L+4L*w*height)return "TEXB";
        }
        return EmbeddedCandidate(h,ext,size)??PlanarCandidate(h,ext,size);
    }

    private static (byte[] Body,string Ext) RestoreAdditional(byte[] b,string tag,CancellationToken token)
    {
        switch(tag)
        {
            case "GPD/ANKH": case "MSK/ANKH":
                Need(b.Length>=16);
                int w=I(b,4),h=I(b,8),offset=I(b,12)==0?16:12;
                int bytes=PixelCount(w,h),depth=tag=="GPD/ANKH"?3:1;
                byte[] raw=LegacyCompression.Lzss(b.AsSpan(offset),token,bytes*depth,budget:MaxBytes);
                return depth==1?Gray(w,h,raw,true,token):Raster(w,h,raw,depth,true,false,token);
            case "GPD": return AntiqueGpd(b,token);
            case "OPF":
                Need(b.Length>=32);
                int opfBits=I(b,12),start=I(b,20),length=I(b,24);
                Need(opfBits is 24 or 32 && start>=32 && length>0 && start<=b.Length-length);
                return Raster(I(b,4),I(b,8),b.AsSpan(start,length),opfBits/8,false,opfBits==32,token,I(b,16));
            case "BPD": return Raster(U(b,4),U(b,6),b.AsSpan(8),4,false,true,token);
            case "FB": return Akatombo(b,token);
            case "PCG": case "CGD/CARRIERE":
                Need(b.Length>=20);
                return Raster(I(b,12),I(b,16),b.AsSpan(20),4,false,true,token);
            case "NBMP": return NativeBitmap(b,token);
            case "GR2":
                int width=U(b,4),height=U(b,6),format=U(b,12);
                Need(b.Length>=16 && format is 2 or 3 or 4);
                int stride=(width*format+3)&~3;
                return format==2?Rgb16(width,height,b.AsSpan(16),false,token,false,stride):
                    Raster(width,height,b.AsSpan(16),format,false,format==4,token,stride);
            case "HTF": return (HuffmanBitmap(b,token),".bmp");
            case "GDF/BMP": return (MinkBitmap(b,token),".bmp");
            case "ALP/GAMESYSTEM": return Gray(I(b,0),I(b,4),b.AsSpan(8),true,token);
            case "TEXB": return Raster(I(b,0),I(b,4),b.AsSpan(8),4,true,true,token);
            case "CBF/MA":
                Need(b.Length>=36);
                return Rgb16(I(b,16),I(b,20),b.AsSpan(36),true,token,false);
            case "G24A": case "G2408A": return Sceplay(b,tag=="G24A",token);
            case "RMT": return Ai5Rmt(b,token);
            case "PGX": return Glib2Pgx(b,token);
            case "KG": return InterheartKg(b,token);
            case "GT/ApplePie": return ApplePieGt(b,token);
            case "GR1/LUVL":
                Need(b.Length>=36);
                int gw=I(b,28),gh=I(b,32);
                byte[] colors=LegacyCompression.Lzss(b.AsSpan(36),token,2*PixelCount(gw,gh),budget:MaxBytes);
                return Rgb16(gw,gh,colors,true,token,false);
            case "GRA/KURUMI": return KurumiGra(b,token);
            case "HBM": return RitsHbm(b,token);
            case "RMSK/SILKY'S": return SilkyMask(b,token);
            default: return EmbeddedPicture(b,tag,token);
        }
    }

    private static int PixelCount(int width,int height)
    {
        Need(width>0 && height>0 && (long)width*height<=MaxPixels);
        return width*height;
    }

    private static (byte[] Body,string Ext) Gray(int w,int h,ReadOnlySpan<byte> plane,bool flip,CancellationToken token)
    {
        int count=PixelCount(w,h);
        Need(plane.Length==count);
        var pixels=new byte[count*4];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int src=(flip?h-y-1:y)*w;
            for(int x=0,dst=4*y*w;x<w;x++,dst+=4)
            {
                byte v=plane[src+x];
                pixels[dst]=v;pixels[dst+1]=v;pixels[dst+2]=v;pixels[dst+3]=255;
            }
        }
        return Encode(w,h,pixels,token);
    }

    private static (byte[] Body,string Ext) FromPalette(int w,int h,ReadOnlySpan<byte> indices,ReadOnlySpan<byte> palette,int stride,CancellationToken token,bool bottomUp=true)
    {
        var output=new byte[4*PixelCount(w,h)];
        Need(palette.Length>=4 && palette.Length%4==0 && stride>=w && indices.Length==(long)stride*h);
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int src=(bottomUp?h-y-1:y)*stride;
            for(int x=0,dst=4*y*w;x<w;x++,dst+=4)
            {
                int color=4*indices[src+x];
                Need(color<=palette.Length-4);
                palette.Slice(color,3).CopyTo(output.AsSpan(dst));
                output[dst+3]=255;
            }
        }
        return Encode(w,h,output,token);
    }

    private static (byte[] Body,string Ext) AntiqueGpd(byte[] b,CancellationToken token)
    {
        Need(b.Length>=28);
        int w=I(b,8),h=I(b,12),colors=I(b,16),bits=I(b,20);
        Need(bits is 8 or 24 or 32 && (bits!=8 || colors is >0 and <=256));
        int start=24+(bits==8?4*colors:0);
        Need(start<=b.Length-4);
        int size=PixelCount(w,h)*(bits/8),marker=I(b,start);
        var raw=b.AsSpan(start+4);
        byte[] data=marker==-1?raw.ToArray():LegacyCompression.Lzss(raw,token,size,budget:MaxBytes);
        Need(data.Length==size);
        return bits==8?FromPalette(w,h,data,b.AsSpan(24,4*colors),w,token):
            Raster(w,h,data,bits/8,true,false,token);
    }

    private static (byte[] Body,string Ext) NativeBitmap(byte[] b,CancellationToken token)
    {
        Need(b.Length>=44);
        int w=I(b,8),h=I(b,12),bits=U(b,18);
        Need(bits is 8 or 24 or 32);
        PixelCount(w,h);
        int stride=(w*bits/8+3)&~3;
        if(bits==8)
        {
            Need(b.Length>=1068);
            return FromPalette(w,h,b.AsSpan(1068),b.AsSpan(44,1024),stride,token);
        }
        return Raster(w,h,b.AsSpan(44),bits/8,true,false,token,stride);
    }

    private static (byte[] Body,string Ext) InterheartKg(byte[] b,CancellationToken token)
    {
        int w=U(b,4),h=U(b,6),baseOffset=12+4*h;
        Need(I(b,8)>0 && baseOffset<=b.Length);
        byte[] output=new byte[4*PixelCount(w,h)];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            long off=baseOffset+(long)I(b,12+y*4);
            Need(off>=baseOffset && off<=b.Length-2);
            int at=(int)off, x=0;
            while(x<w)
            {
                Need(at<=b.Length-2);
                byte alpha=b[at++];
                int count=b[at++];
                if(count==0) count=256;
                Need(count<=w-x && (alpha==0 || at<=b.Length-3*count));
                if(alpha!=0)
                {
                    for(int i=0,dst=4*(y*w+x);i<count;i++,dst+=4)
                    {
                        output[dst+2]=b[at++];output[dst+1]=b[at++];output[dst]=b[at++];output[dst+3]=alpha;
                    }
                }
                x+=count;
            }
        }
        return Encode(w,h,output,token);
    }

    private static (byte[] Body,string Ext) ApplePieGt(byte[] b,CancellationToken token)
    {
        int w=U(b,4),h=U(b,6),at=I(b,8),length=PixelCount(w,h),flags=b[3];
        Need(at>=16 && at<b.Length);
        if((flags&8)==0)
            return (flags&3)==1?Gray(w,h,b.AsSpan(at),false,token):Raster(w,h,b.AsSpan(at),3,false,false,token);

        byte[] rgba=new byte[length*4];
        for(int written=0;written<length;)
        {
            token.ThrowIfCancellationRequested();
            Need(at<=b.Length-8);
            int zeros=I(b,at),count=I(b,at+4);
            at+=8;
            Need(zeros>=0 && zeros<=length-written && count>=0 && count<=length-written-zeros &&
                (count|zeros)>0 && 4L*count<=b.Length-at);
            written+=zeros;
            b.AsSpan(at,4*count).CopyTo(rgba.AsSpan(4*written));
            at+=4*count;
            written+=count;
        }
        return Encode(w,h,rgba,token);
    }

    private static (byte[] Body,string Ext) Ai5Rmt(byte[] b,CancellationToken token)
    {
        Need(b.Length>=20);
        int w=I(b,12),h=I(b,16),count=PixelCount(w,h),line=4*w;
        byte[] pixels=LegacyCompression.Lzss(b.AsSpan(20),token,count*4,budget:MaxBytes);
        for(int j=4;j<line;j++)pixels[j]+=pixels[j-4];
        for(int j=line;j<pixels.Length;j++)
        {
            if((j&0xffff)==0)token.ThrowIfCancellationRequested();
            pixels[j]+=pixels[j-line];
        }
        return Raster(w,h,pixels,4,true,true,token);
    }

    private static (byte[] Body,string Ext) KurumiGra(byte[] b,CancellationToken token)
    {
        Need(b.Length>=20);
        int state=34567;
        for(int i=0;i<b.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            b[i]=unchecked((byte)(b[i]-(state>>8)));state=unchecked(5*state-1);
        }
        int w=U(b,16),h=U(b,18);
        Need(I(b,0)==16 && b.Length-20==2*PixelCount(w,h));
        for(int i=20;i<b.Length;i+=2)
        {
            int low=b[i],high=b[i+1];
            b[i]=(byte)((high>>2)&31 | low&224);
            b[i+1]=(byte)(((low&31)<<2) | (high&3));
        }
        return Rgb16(w,h,b.AsSpan(20),false,token,false);
    }

    private static (byte[] Body,string Ext) RitsHbm(byte[] b,CancellationToken token)
    {
        Need(b.Length>=16);
        int w=I(b,4),h=I(b,8);
        PixelCount(w,h);
        int stride=(2*w+3)&~3;
        bool zipped=(b[12]&16)!=0, flipped=(b[12]&32)!=0;
        Need(!zipped || b.Length>20);
        byte[] pixels=zipped?LegacyCompression.Inflate(b.AsSpan(20),token,checked(stride*h)):b[16..];
        return Rgb16(w,h,pixels,flipped,token,false,stride);
    }
}
