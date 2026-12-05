namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? EngineRasterCandidate(ReadOnlySpan<byte> data,string ext,long size)
    {
        if(data.StartsWith("AJP\0"u8))return "AJP";
        if(data.StartsWith("QNT\0"u8))return "QNT";
        if(data.StartsWith("ESUR"u8))return "SUR";
        if(data.StartsWith("EBTN"u8))return "BTN/SUR";
        if(data.StartsWith("MWP\x10"u8) || data.StartsWith("TEYL"u8))return "MWP";
        if(data.StartsWith("ZEUS"u8))return "IGF";
        if(data.StartsWith("ANTI"u8))return "ANT";
        if(data.StartsWith("FAZEX_GRAPHIC_FILE"u8))return "FGP";
        if(data.StartsWith("RBM\0"u8))return "RBM";
        if(data.StartsWith("yga\0"u8) || data.StartsWith("epf\0"u8))return "YGA";
        if(ext is ".tmx" or ".tx" && data.StartsWith("TX"u8))return "TX";
        if(ext==".gp1" && I(data,0)>0 && I(data,4)>0 && (long)I(data,0)*I(data,4)<=MaxPixels)return "GP1";
        if(ext is ".g16" or ".g24" or ".g32" or ".gp8" or ".msk" &&
            U(data,0)<=2048 && U(data,2)<=2048 && U(data,4) is >0 and <=4096 && U(data,6) is >0 and <=4096)
            return ext switch {".msk"=>"MSK/AI5",".gp8" when size>0x408 && U(data,0)<=768 && U(data,2)<=768=>"GP8",
                ".gp8"=>null,_=>"G24"};
        if(data.Length>=40 && I(data,0) is 8 or 24 or 32 && I(data,4)==0 && I(data,8)==1 && size>0x428)
            return "GRP/HERB";
        if(data.Length>=16 && ext==".ypf" && I(data,0) is 1 or 3)
        {
            int w=I(data,4),h=I(data,8);
            if(w>0 && h>0 && (long)w*h<=MaxPixels && size==16+(long)w*h*(data[0]==1?3:4))return "YPF/NABE";
        }
        return null;
    }

    private static (byte[] Body,string Ext) RestoreEngineRaster(byte[] data,string tag,CancellationToken token)
    {
        switch(tag)
        {
            case "AJP":return AliceJpeg(data,token);
            case "QNT":return AliceQuantized(data,token);
            case "GP8":case "MSK/AI5":
                return Ai5Raster(data,tag,"",token);
            case "TX":return DigitalTexture(data,token);
            case "SUR":case "BTN/SUR":
                Need(data.Length>=32);
                int at=tag=="SUR"?0:checked(48+4*I(data,4));
                Need(at>=0 && at<=data.Length-32 && data.AsSpan(at).StartsWith("ESUR"u8));
                int width=I(data,at+8),height=I(data,at+12);
                return Encode(width,height,SurPixels(data.AsSpan(at+32),4*PixelCount(width,height),token),token);
            case "MWP":return Raster(I(data,4),I(data,8),data.AsSpan(12),4,false,true,token);
            case "IGF":return SilkyIgf(data,token);
            case "ANT":return EgoAlpha(data,token);
            case "FGP":return FazePlanes(data,token);
            case "GRP/HERB":return HerbPixels(data,token);
            case "GP1":return MermaidPlanes(data,token);
            case "RBM":return MutationRaster(data,token);
            case "YPF/NABE":
                int w=I(data,4),h=I(data,8),cells=PixelCount(w,h);
                var rgb=data.AsSpan(16,3*cells);
                if(data[0]==1)return Raster(w,h,rgb,3,false,false,token);
                var output=new byte[4*cells];
                for(int i=0;i<cells;i++)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    rgb.Slice(3*i,3).CopyTo(output.AsSpan(4*i));
                    output[4*i+3]=data[16+3*cells+i];
                }
                return Encode(w,h,output,token);
            case "YGA":
                Need(data.Length>=24);
                int yw=I(data,4),yh=I(data,8),raw=I(data,16),flags=I(data,12);
                Need(raw==4*PixelCount(yw,yh) && flags is 0 or 1);
                return Raster(yw,yh,flags==0?data.AsSpan(24).ToArray():
                    LegacyCompression.Lzss(data.AsSpan(24),token,raw,budget:MaxBytes),4,false,true,token);
            default:return ReadClassicRaster(data,tag,token);
        }
    }

    private static (byte[] Body,string Ext) Ai5Raster(byte[] data,string tag,string ext,CancellationToken token)
    {
        int w=U(data,4),h=U(data,6);PixelCount(w,h);
        int palette=tag=="GP8"?1024:0;
        int depth=tag!="G24"?1:ext==".g16"?2:ext==".g32"?4:3;
        int pitch=depth==1?w:(w*depth+3)&~3;
        Need(data.Length>8+palette);
        var raw=LegacyCompression.Lzss(data.AsSpan(8+palette),token,pitch*h,budget:MaxBytes);
        if(tag=="GP8")return FromPalette(w,h,raw,data.AsSpan(8,1024),pitch,token);
        if(depth==1)return Gray(w,h,raw,true,token);
        if(depth==2)return Rgb16(w,h,raw,true,token,false,pitch);
        return Raster(w,h,raw,depth,true,depth==4,token,pitch);
    }

    private static (byte[] Body,string Ext) DigitalTexture(byte[] data,CancellationToken token)
    {
        Need(data.Length>=16);
        const int block=256;
        int w=U(data,2)*block,h=U(data,4)*block,depth=data[6],count=PixelCount(w,h);
        Need(depth is 1 or 3 or 4);
        int extra=depth==1?1024:0;
        Need(data.Length==16L+count*depth+extra);
        int source=16;
        var linear=new byte[count*depth];
        for(int by=0;by<h;by+=block)
        for(int bx=0;bx<w;bx+=block)
        {
            token.ThrowIfCancellationRequested();
            for(int row=0;row<block;row++)
            {
                int bytes=block*depth;
                data.AsSpan(source,bytes).CopyTo(linear.AsSpan(((by+row)*w+bx)*depth));
                source+=bytes;
            }
        }
        if(depth>1)return Raster(w,h,linear,depth,false,depth==4,token);
        var output=new byte[4*count];
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            data.AsSpan(source+4*linear[i],4).CopyTo(output.AsSpan(4*i));
        }
        return Encode(w,h,output,token);
    }

    private static byte[] SurPixels(ReadOnlySpan<byte> data,int unpacked,CancellationToken token)
    {
        byte[] buffer=new byte[4096],output=new byte[unpacked];
        int src=0,dst=0,ring=4078;
        while(dst<unpacked)
        {
            token.ThrowIfCancellationRequested();
            Need(src<data.Length);
            int flags=data[src++];
            for(int bit=0;bit<8 && dst<unpacked;bit++)
            {
                Need(src<data.Length);
                byte a=data[src++];
                if((flags&(1<<bit))!=0){Write(a);continue;}
                Need(src<data.Length);
                int b=data[src++],pos=a*16+(b>>4),run=Math.Min(3+(b&15),unpacked-dst);
                for(int i=0;i<run;i++)Write(buffer[(pos+i)&4095]);
            }
        }
        return output;
        void Write(byte b){buffer[ring++&4095]=b;output[dst++]=b;}
    }

    private static (byte[] Body,string Ext) SilkyIgf(byte[] data,CancellationToken token)
    {
        Need(data.Length>=20);
        int w=I(data,4),h=I(data,8),flags=I(data,16),depth=(flags&255)/8,
            count=PixelCount(w,h);
        if((flags&255)==0)depth=4;
        Need(depth is 1 or 3 or 4);
        var raw=data.AsSpan(20);
        var pixels=flags<0?LegacyCompression.Lzss(raw,token,count*depth,fill:32,budget:MaxBytes):raw.ToArray();
        Need(I(data,12)==pixels.Length);
        return depth==1?Gray(w,h,pixels,true,token):Raster(w,h,pixels,depth,true,depth==4,token);
    }

    private static (byte[] Body,string Ext) EgoAlpha(byte[] data,CancellationToken token)
    {
        Need(data.Length>=24);
        int w=I(data,12),h=I(data,16),size=4*PixelCount(w,h);
        byte[] result=new byte[size];
        int dst=0,src=24;
        for(int y=0;y<h && dst<size;y++)
        {
            token.ThrowIfCancellationRequested();
            while(dst<size)
            {
                Need(src<data.Length);
                byte a=data[src++];
                if(a==0)
                {
                    Need(src<data.Length);
                    byte run=data[src++];if(run==0)break;
                    Need(4*run<=size-dst);dst+=4*run;
                }
                else
                {
                    Need(src<=data.Length-3);
                    data.AsSpan(src,3).CopyTo(result.AsSpan(dst));
                    result[dst+3]=a;
                    src+=3;dst+=4;
                }
            }
        }
        return Encode(w,h,result,token);
    }

    private static (byte[] Body,string Ext) FazePlanes(byte[] data,CancellationToken token)
    {
        Need(data.Length>27);
        int w=I(data,19),h=I(data,23),length=PixelCount(w,h);
        var raw=LegacyCompression.Lzss(data.AsSpan(27),token,length*4,budget:MaxBytes);
        var pixels=new byte[4*length];
        for(int i=0;i<length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            for(int c=0;c<3;c++)pixels[4*i+c]=raw[i+c*length];
            pixels[4*i+3]=(byte)(255-raw[3*length+i]);
        }
        return Raster(w,h,pixels,4,true,true,token);
    }

    private static (byte[] Body,string Ext) HerbPixels(byte[] data,CancellationToken token)
    {
        Need(data.Length>0x428);
        int w=I(data,32),h=I(data,36),pitch=I(data,12);
        PixelCount(w,h);
        int type=data[0],depth=type==8?1:type==24?2:3;
        Need(pitch>=w*depth && (long)pitch*h<=MaxBytes);
        var raw=LegacyCompression.Inflate(data.AsSpan(0x428),token,pitch*h);
        if(depth==3)return Raster(w,h,raw,3,false,false,token,pitch);
        if(depth==2)return Rgb16(w,h,raw,false,token,false,pitch);
        var output=new byte[w*h*4];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x++)
            {
                int palette=40+4*raw[y*pitch+x],dst=(y*w+x)*4;
                output[dst]=data[palette+2];output[dst+1]=data[palette+1];
                output[dst+2]=data[palette];output[dst+3]=255;
            }
        }
        return Encode(w,h,output,token);
    }

    private static (byte[] Body,string Ext) MermaidPlanes(byte[] data,CancellationToken token)
    {
        int w=I(data,0),h=I(data,4),count=PixelCount(w,h),src=8;
        var result=new byte[4*count];
        for(int layer=0;layer<3;layer++)
        for(int j=0;j<count;)
        {
            token.ThrowIfCancellationRequested();
            Need(src<data.Length);
            int command=data[src++],run=command<=50?command:command-50;
            Need(run>0 && run<=count-j);
            if(command<=50)
            {
                Need(src<=data.Length-run);
                for(int i=0;i<run;i++)result[4*(j++)+layer]=data[src++];
            }
            else
            {
                Need(src<data.Length);byte v=data[src++];
                for(int i=0;i<run;i++)result[4*(j++)+layer]=v;
            }
        }
        for(int i=3;i<result.Length;i+=4)result[i]=255;
        return Encode(w,h,result,token);
    }

    private static (byte[] Body,string Ext) MutationRaster(byte[] data,CancellationToken token)
    {
        int w=U(data,6),h=U(data,8),size=3*PixelCount(w,h),src=10,dst=0;
        byte[] raw=new byte[size];
        while(dst<size)
        {
            token.ThrowIfCancellationRequested();
            Need(src<data.Length);
            int flags=data[src++];
            for(int bit=128;bit>0 && dst<size;bit>>=1)
            {
                if((flags&bit)==0)
                {
                    Need(src<=data.Length-3);
                    data.AsSpan(src,3).CopyTo(raw.AsSpan(dst));src+=3;dst+=3;
                }
                else
                {
                    Need(src<=data.Length-2);
                    int word=U(data,src),back=3*(1+(word>>4)),count=3*(1+(word&15));
                    src+=2;
                    Need(back<=dst && count<=size-dst);
                    for(int i=0;i<count;i++,dst++)raw[dst]=raw[dst-back];
                }
            }
        }
        return Raster(w,h,raw,3,true,false,token);
    }
}
