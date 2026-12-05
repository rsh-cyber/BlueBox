using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? PlanarCandidate(ReadOnlySpan<byte> h,string ext,long size)
    {
        if(Hg2Image.IsImage(h))return "HG2";
        if(h.StartsWith("DTL_"u8))return "DTL/SOHFU";
        if(h.StartsWith("DTLC"u8) || h.StartsWith("DTLA"u8))return "DTLC/SOHFU";
        if(h.StartsWith("BPIC"u8))return "BPIC";
        if(h.StartsWith("MFG"u8) && h[3] is (byte)'_' or (byte)'A' or (byte)'C')return "Silky.MFG";
        if(h.StartsWith("REB2"u8))return "CFP/REB2";
        if(h.StartsWith("REB "u8) || I(h,0)==0x5242)return "CFP";
        if(h.StartsWith("RBP1"u8))return "RBP";
        if(h.StartsWith("RE0\0"u8) && ext==".red")return "RED";
        if(h.StartsWith("hiz\0"u8))return "HIZ";
        if(h.StartsWith("hip\0"u8))return "HIP";
        if(h.StartsWith("ZAW\0"u8))return "ZAW";
        if(h.StartsWith("FWGI"u8))return "FG/FWGI";
        if(h.StartsWith("II*\0"u8) || h.StartsWith("MM\0*"u8))return "TIFF";
        if(I(h,0)==unchecked((int)0xc4f7f61a))return "PNG/RC4";
        if(I(h,0)==0x40000 && ext==".pic")return "GsPIC";
        if(I(h,0) is 0x4d44 or 0x14d44 or 0x44d44 && I(h,4)==size)return "DBM";
        if(I(h,0)==0x01000000 && h.Length>=28)
        {
            bool matches=true;
            for(int j=0;j<8;j++)matches&=(h[20+j]^h[4+j])==PngImageHeader[j];
            if(matches)return "GAX";
        }
        if(ext==".1" && (h[0]&0x42)==0)
        {
            var (w,rows)=PisckissSize(h);
            if(w>0 && rows>0 && size==5+((3L*w+3)&~3L)*rows)return "BMP/PISCKISS";
        }
        if(ext==".bm_" && I(h,0) is 0 or 1 && size>0x424)return "BM_/ZONE";
        if(ext==".ies" && h.Length>=16 && I(h,12)==0 && I(h,8) is 8 or 32)
        {
            long pixels=(long)I(h,0)*I(h,4);
            if(pixels>0 && pixels<=MaxPixels && size==0x414+pixels*(I(h,8)/8))return "IES/RAW";
        }
        return ext==".pgd"?PgdDecoder.ClassicTag(h):EngineRasterCandidate(h,ext,size);
    }

    private static (byte[] Body,string Ext) PlanarPicture(byte[] data,string key,CancellationToken token)
    {
        switch(key)
        {
            case "DTL/SOHFU": case "DTLC/SOHFU": case "Silky.MFG": return StridedRaster(data,key,token);
            case "BPIC": return SoftpalPicture(data,token);
            case "CFP": case "CFP/REB2": return TailPicture(data,key=="CFP/REB2",token);
            case "IES/RAW":
                Need(data.Length>0x414);
                int width=I(data,0),height=I(data,4);
                return I(data,8)==32?Raster(width,height,data.AsSpan(0x414),4,false,true,token):
                    IndexedLeaf(width,height,data.AsSpan(0x14),token);
            case "BMP/PISCKISS":
                var (w,h)=PisckissSize(data);PixelCount(w,h);
                return Raster(w,h,data.AsSpan(5),3,true,false,token,(3*w+3)&~3);
            case "RBP": return DiceRaster(data,token);
            case "RED": return RedPixels(data,token);
            case "HIZ": case "HIP": return Ai5Planes(data,key=="HIP",token);
            case "DBM":
                Need(data.Length>=33);
                int dw=U(data,10),dh=U(data,12),expected=3*PixelCount(dw,dh);
                Need(I(data,29)==expected && I(data,25)>=9 && I(data,25)-9<=data.Length-33);
                return Raster(dw,dh,data[24]==0?data.AsSpan(33).ToArray():
                    LegacyCompression.Lzss(data.AsSpan(33),token,expected,budget:MaxBytes),3,true,false,token);
            case "GsPIC": return GsRaster(data,token);
            case "ZAW": return ZawRaster(data,token);
            case "BM_/ZONE": return ZoneBitmap(data,token);
            default: return StandardWrapper(data,key,token);
        }
    }

    private static int RowMap(ReadOnlySpan<byte> src,int start,int height)
    {
        for(int row=0;row<height;row++)
        {
            Need(start<=src.Length-4);
            int count=I(src,start);
            Need(count>=0 && count<=(src.Length-start-4)/8);
            start+=4+count*8;
        }
        return start;
    }

    private static (byte[] Body,string Ext) StridedRaster(byte[] data,string kind,CancellationToken token)
    {
        bool silky=kind=="Silky.MFG";
        int min=silky?20:24;
        Need(data.Length>=min);
        int w=I(data,8),h=I(data,12),pitch=I(data,silky?16:20);
        PixelCount(w,h);
        Need(pitch>0 && (long)pitch*h<=data.Length-min);
        int depth=silky?(int)(pitch*8L/w):I(data,16);
        if(silky)Need(I(data,4)==(long)pitch*h && depth is 24 or 32);
        if(kind=="DTLC/SOHFU")Need(depth is 24 or 32);
        if(kind=="DTLC/SOHFU" || silky && data[3]!='_')
            min=RowMap(data,min,h);
        var raw=data.AsSpan(min);
        if(depth is 24 or 32)return Raster(w,h,raw,depth/8,false,depth==32,token,pitch);
        Need(depth is 4 or 8 && pitch>=((long)w*depth+7)/8 && raw.Length==(long)pitch*h);
        var gray=new byte[w*h];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x++)
                gray[w*y+x]=depth==8?raw[y*pitch+x]:(byte)(((raw[y*pitch+x/2]>>(4*(1-(x&1))))&15)*17);
        }
        return Gray(w,h,gray,false,token);
    }

    private static (byte[] Body,string Ext) SoftpalPicture(byte[] data,CancellationToken token)
    {
        Need(data.Length>=16);
        int w=I(data,4),h=I(data,8),depth=I(data,12),count=PixelCount(w,h);
        Need(depth is 1 or 3 or 4 && data.Length==16L+count*depth);
        var raw=data.AsSpan(16);
        if(depth==1)return Gray(w,h,raw,false,token);
        for(int pos=0;pos<raw.Length;pos+=depth)
        {
            if(pos%65536<depth)token.ThrowIfCancellationRequested();
            (raw[pos],raw[pos+2])=(raw[pos+2],raw[pos]);
        }
        return Raster(w,h,raw,depth,false,depth==4,token);
    }

    private static (byte[] Body,string Ext) TailPicture(byte[] data,bool alpha,CancellationToken token)
    {
        Need(data.Length>=28);
        int w=I(data,20),h=I(data,24),count=PixelCount(w,h),stride=alpha?w:(w+1)&~1;
        int plane=stride*h,bytes=plane*(alpha?4:3);
        int at;
        if(alpha)
        {
            Need(I(data,16)>=54);
            at=(long)32+bytes>data.Length?28:checked(32+I(data,28));
        }
        else at=data.Length-bytes;
        Need(at>=28 && at<=data.Length-bytes);
        var source=data.AsSpan(at,bytes);
        var pixels=new byte[count*4];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x++)
            {
                int j=(h-y-1)*stride+x;
                int dst=4*(y*w+x);
                for(int component=0;component<3;component++)
                {
                    int p=component*plane;
                    if(alpha)pixels[dst+component]=source[p+j];
                    else
                    {
                        p+=j/2;
                        int a=source[p],b=source[p+plane/2];
                        pixels[dst+component]=(byte)((j&1)==0?((a<<4)|(b&15)):((a&240)|(b>>4)));
                    }
                }
                pixels[dst+3]=alpha?source[3*plane+j]:(byte)255;
            }
        }
        return Encode(w,h,pixels,token);
    }

    private static (int Width,int Height) PisckissSize(ReadOnlySpan<byte> data)
    {
        int w=0,h=0;
        for(int i=0;i<4;i++)
        {
            int p=data[i+1], shift=4*i;
            w|=((p>>(4*(i&1)))&15)<<shift;
            h|=((p>>(4*(1-(i&1))))&15)<<shift;
        }
        return (w,h);
    }

    private static (byte[] Body,string Ext) DiceRaster(byte[] data,CancellationToken token)
    {
        Need(data.Length>=20);
        int w=I(data,8),h=I(data,12),start=I(data,16),pixels=PixelCount(w,h);
        int depth=I(data,4)==1?3:4;
        Need(start>=20 && start<=data.Length-depth*pixels);
        var output=new byte[4*pixels];
        for(int i=0;i<pixels;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int p=start+depth*i,d=4*i;
            if(depth==3)
            {
                int word=U(data,p);
                output[d]=(byte)(word<<3);output[d+1]=(byte)((word>>3)&252);output[d+2]=(byte)((word>>8)&248);
            }
            else data.AsSpan(p,3).CopyTo(output.AsSpan(d));
            output[d+3]=(byte)(data[p+depth-1]*255/63);
        }
        return Encode(w,h,output,token);
    }

    private static (byte[] Body,string Ext) RedPixels(byte[] data,CancellationToken token)
    {
        var output=new byte[800*600*4];
        int dst=0,pos=4;
        while(dst<output.Length && pos<data.Length)
        {
            if((pos&0xfff)<6)token.ThrowIfCancellationRequested();
            Need(pos<=data.Length-4);
            int pixel=I(data,pos);pos+=4;
            if(pixel!=0)
            {
                BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(dst),pixel);
                dst+=4;
            }
            else
            {
                Need(pos<data.Length);
                int run=data[pos++];
                Need(run>0 && run<=(output.Length-dst)/4);
                dst+=4*run;
            }
        }
        Need(dst>0);
        return Encode(800,600,output,token);
    }

    private static (byte[] Body,string Ext) Ai5Planes(byte[] data,bool hip,CancellationToken token)
    {
        ReadOnlySpan<byte> src=data;
        if(hip)
        {
            Need(data.Length>=24);
            int first=I(data,12),at=16;
            if(first==0){first=I(data,16);at=20;}
            int end=I(data,at);if(end==0)end=data.Length;
            Need(first>=24 && end>first && end<=data.Length);
            src=src[first..end];
        }
        Need(src.Length>76 && src.StartsWith("hiz\0"u8) && I(src,4)==100 && I(src,16)!=0x375a8436);
        int w=I(src,8)^unchecked((int)0xaa5a5a5a),h=I(src,12)^unchecked((int)0xac9326af),count=PixelCount(w,h);
        Need((I(src,20)^0x19739d6a)==count*4);
        var planar=LegacyCompression.Lzss(src[76..],token,4*count,budget:MaxBytes);
        var pixels=new byte[planar.Length];
        for(int i=0;i<count;i++)
            for(int channel=0;channel<4;channel++)pixels[4*i+channel]=planar[i+channel*count];
        return Encode(w,h,pixels,token);
    }

    private static (byte[] Body,string Ext) GsRaster(byte[] data,CancellationToken token)
    {
        Need(data.Length>=32);
        int w=I(data,20),h=I(data,24),depth=I(data,28),count=PixelCount(w,h);
        int at=I(data,12),len=I(data,4);
        Need(at>=32 && len>0 && at<=data.Length-len && depth is 8 or 16 or 24 or 32);
        int size=count*depth/8+(depth==8?1024:0);
        var src=LegacyCompression.Lzss(data.AsSpan(at,len),token,size,budget:MaxBytes);
        if(depth==16)return Rgb16(w,h,src,false,token);
        if(depth==8)
        {
            var flipped=new byte[count];
            for(int y=0;y<h;y++)src.AsSpan(1024+y*w,w).CopyTo(flipped.AsSpan((h-y-1)*w));
            return FromPalette(w,h,flipped,src.AsSpan(0,1024),w,token);
        }
        bool alpha=false;
        if(depth==32 && at>=44 && I(data,32)!=0)
            for(int i=3;i<src.Length && !alpha;i+=4)alpha=src[i]!=0;
        return Raster(w,h,src,depth/8,false,alpha,token);
    }

    private static (byte[] Body,string Ext) ZawRaster(byte[] data,CancellationToken token)
    {
        Need(data.Length>64 && data[12]<=3);
        byte[] header=data[..64];
        uint crc=BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        header.AsSpan(4,4).Clear();
        Need(CatalogArchives.Crc32(header)==crc);
        int w=I(data,16),h=I(data,20),count=PixelCount(w,h);
        int depth=data[12] switch {0=>1,1=>3,2=>2,_=>4};
        byte[] src=LegacyCompression.Inflate(data.AsSpan(64),token,count*depth);
        if(depth==1)return Gray(w,h,src,false,token);
        var samples=new byte[4*count];
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int p=depth*i,d=4*i;
            if(depth==2)samples[d]=samples[d+1]=samples[d+2]=src[p];
            else {samples[d]=src[p+2];samples[d+1]=src[p+1];samples[d+2]=src[p];}
            samples[d+3]=depth==3?(byte)255:(byte)Math.Min(255,src[p+depth-1]*255/128);
        }
        return Encode(w,h,samples,token);
    }

    private static (byte[] Body,string Ext) ZoneBitmap(byte[] data,CancellationToken token)
    {
        Need(data.Length>0x424);
        int w=I(data,4),h=I(data,8),count=PixelCount(w,h);
        var table=data.AsSpan(24,1024);
        ReadOnlySpan<byte> raw=data.AsSpan(0x424);
        if(I(data,0)==0)return FromPalette(w,h,raw,table,w,token);
        var index=new byte[count];
        byte marker=data[0x418];
        int src=0,dst=0;
        while(dst<count)
        {
            if((dst&0xffff)==0)token.ThrowIfCancellationRequested();
            byte v=Take();
            if(v!=marker){index[dst++]=v;continue;}
            int run=Take();
            if(run==0){index[dst++]=marker;continue;}
            int n=0;
            while(run==1){n+=256;Need(n<=count-dst);run=Take();}
            n+=run;Need(n>0 && n<=count-dst);
            if(run!=0)Take();
            Array.Fill(index,Take(),dst,n);dst+=n;
        }
        var bottom=new byte[count];
        for(int y=0;y<h;y++)index.AsSpan(w*y,w).CopyTo(bottom.AsSpan(w*(h-y-1)));
        return FromPalette(w,h,bottom,table,w,token);

        byte Take(){Need(0x424+src<data.Length);return data[0x424+src++];}
    }
}
