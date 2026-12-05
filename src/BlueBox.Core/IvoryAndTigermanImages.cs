using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? AdditionalRasterCandidate(ReadOnlySpan<byte> h,string ext,long length)
    {
        if(h.StartsWith("fSG "u8) && h.Length>=44 &&
           (h[8..].StartsWith("cRGB"u8) || h[8..].StartsWith("cJPG"u8)))return "SG";
        if(h.StartsWith("MMD\u001a"u8) && h.Length>=24)return "MOE/MMD";
        if(ext is ".moe" or ".shw" && U(h,0) is >0 and <=800 && U(h,2) is >0 and <=600)
            return "MOE";
        if(IsZit(h))return "ZIT";
        if(ext is ".chr" or ".cls" or ".ev" && h.Length>=14 && I(h,0)>=12 && I(h,4)>=16 &&
            I(h,0)+(long)I(h,4)<=length && (I(h,0)>h.Length-4 || IsZit(h[I(h,0)..])))return "CHR/TIGERMAN";
        if(ext==".iaf" && length>=38 && length<=MaxBytes)return "IAF";
        return null;
    }

    internal static bool IsZit(ReadOnlySpan<byte> header)=>
        header.Length>=4 && header.StartsWith("ZT"u8) && U(header,2) is 0x1803 or 0x2084 or 0x8803;

    private static (byte[] Body,string Ext) RestoreAdditionalRaster(byte[] data,string tag,string extension,CancellationToken token)
    {
        switch(tag)
        {
            case "SG":return DecodeIvorySg(data,token);
            case "MOE":return DecodeMoe(data,extension==".shw",token);
            case "MOE/MMD":return DecodeMmd(data,token);
            case "ZIT":return DecodeZit(data,token);
            case "CHR/TIGERMAN":return DecodeZit(data.AsSpan(I(data,0),I(data,4)),token);
            case "IAF":return DecodeIaf(data,token);
            default:throw new InvalidDataException("图像读取器缺少载荷");
        }
    }

    private static (byte[] Body,string Ext) DecodeIvorySg(byte[] data,CancellationToken token)
    {
        Need(data.Length>=44);
        int start=checked(8+I(data,16)),length=I(data,20);
        Need(start>=44 && start<=data.Length-length && length>0);
        var payload=data.AsSpan(start,length);
        if(data.AsSpan(8).StartsWith("cJPG"u8))
        {
            var jpeg=payload.ToArray();
            LegacyArchives.IvoryTransform(jpeg,unchecked((uint)I(data,40)),token);
            var size=HgJpeg.Dimensions(jpeg);
            Need(size.Width==U(data,32) && size.Height==U(data,34));
            return (jpeg,".jpg");
        }

        int w=U(data,36),h=U(data,38),depth=U(data,42)/8,mode=U(data,24);
        int count=PixelCount(w,h);
        Need(depth is 3 or 4 && mode is <=3);
        if(mode==0)
        {
            Need(payload.Length>=count*depth);
            return Raster(w,h,payload[..(count*depth)],depth,false,depth==4,token);
        }

        if(mode==2)return PaletteSg(payload,w,h,depth==4,token);
        var raster=new byte[count*depth];
        int cursor=0;
        if(mode==1)
        {
            byte[] plane=new byte[w];
            for(int y=0;y<h;y++)
            {
                token.ThrowIfCancellationRequested();
                for(int channel=0;channel<depth;channel++)
                {
                    SgRow(payload,ref cursor,plane,1);
                    for(int i=0;i<w;i++)raster[(y*w+i)*depth+channel]=plane[i];
                }
            }
        }
        else
        {
            Need(payload.Length>h*4);
            for(int y=0;y<h;y++)
            {
                token.ThrowIfCancellationRequested();
                int row=I(payload,y*4);
                Need(row>=0 && row<payload.Length-h*4);
                cursor=h*4+row;
                SgRow(payload,ref cursor,raster.AsSpan(y*w*depth,w*depth),depth);
            }
        }
        return Raster(w,h,raster,depth,false,depth==4,token);
    }

    private static void SgRow(ReadOnlySpan<byte> data,ref int at,Span<byte> target,int depth)
    {
        for(int written=0;written<target.Length;)
        {
            int command=RasterByte(data,ref at),count=command&63;
            if((command&64)!=0)count=(count<<8)|RasterByte(data,ref at);
            int bytes=count*depth;
            Need(count>0 && bytes<=target.Length-written);
            if((command&128)!=0)
            {
                Need(at<=data.Length-depth);
                var pixel=data.Slice(at,depth);at+=depth;
                for(int n=0;n<count;n++)pixel.CopyTo(target.Slice(written+n*depth,depth));
            }
            else
            {
                Need(at<=data.Length-bytes);
                data.Slice(at,bytes).CopyTo(target[written..]);at+=bytes;
            }
            written+=bytes;
        }
    }

    private static (byte[] Body,string Ext) PaletteSg(ReadOnlySpan<byte> data,int w,int h,bool alpha,CancellationToken token)
    {
        int start=1024+4*h;
        Need(start<data.Length);
        var palette=data[..1024];
        var output=new byte[4*w*h];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int row=I(data,1024+4*y);
            Need(row>=0 && row<data.Length-start);
            int position=start+row;
            var bits=new ArchiveLittleBits(data[position..]);
            var target=output.AsSpan(y*w*4,w*4);
            for(int x=0;x<w;)
            {
                int command,count;
                if(alpha)
                {
                    command=bits.Take(2);
                    count=bits.Take((command&2)!=0?10:2);
                }
                else
                {
                    command=RasterByte(data,ref position);count=command>>2;
                    if((command&2)!=0)count|=RasterByte(data,ref position)<<6;
                }
                Need(count>0 && count<=w-x);
                bool run=(command&1)!=0;
                int opacity=255,ordinal=0;
                for(int n=0;n<count;n++)
                {
                    if(n==0 || !run)
                    {
                        if(alpha)
                        {
                            opacity=bits.Take(4);
                            if(opacity>0)opacity=(opacity<<4)|15;
                            ordinal=bits.Take(8);
                        }
                        else ordinal=RasterByte(data,ref position);
                    }
                    var pixel=target.Slice(4*x++,4);
                    palette.Slice(4*ordinal,3).CopyTo(pixel);pixel[3]=(byte)opacity;
                }
            }
        }
        return Encode(w,h,output,token);
    }

    private static int RasterByte(ReadOnlySpan<byte> b,ref int at)
    {
        Need((uint)at<(uint)b.Length);
        return b[at++];
    }

    private static (byte[] Body,string Ext) DecodeMoe(byte[] b,bool mask,CancellationToken token)
    {
        int width=U(b,0),height=U(b,2),count=PixelCount(width,height),depth=mask?1:3;
        byte[] pixels=new byte[count*depth];
        int source=4;
        for(int pixel=0;pixel<count;)
        {
            token.ThrowIfCancellationRequested();
            int command=RasterByte(b,ref source);
            bool literal=(command&128)!=0;
            int n=command&127,bytes=depth*n;
            Need(n>0 && n<=count-pixel);
            var dest=pixels.AsSpan(pixel*depth,bytes);
            if(literal)
            {
                Need(source<=b.Length-bytes);
                b.AsSpan(source,bytes).CopyTo(dest);source+=bytes;
            }
            else
            {
                Need(source<=b.Length-depth);
                for(int i=0;i<n;i++)b.AsSpan(source,depth).CopyTo(dest[(i*depth)..]);
                source+=depth;
            }
            pixel+=n;
        }
        if(!mask)return Raster(width,height,pixels,3,false,false,token);
        for(int i=0;i<pixels.Length;i++)
        {
            Need(pixels[i]<=16);
            pixels[i]=(byte)(pixels[i]*255/16);
        }
        return Gray(width,height,pixels,false,token);
    }

    private static (byte[] Body,string Ext) DecodeMmd(byte[] b,CancellationToken token)
    {
        int w=U(b,4),h=U(b,6),count=PixelCount(w,h);
        int flags=I(b,8),delta=I(b,12),literal=I(b,16),colors=I(b,20);
        int start=checked(24+delta),paletteStart=checked(start+literal);
        Need((w&3)==0 && flags>0 && flags<delta && (long)flags*8>=count/4 && literal>0 &&
             colors is >0 and <=256 && paletteStart+colors*3L<=b.Length);
        var bits=new BurikoBits(b.AsSpan(24,flags));
        int nextDelta=24+flags,literalAt=start,to=0;
        var line=new byte[w/4];
        byte[] pixels=new byte[count];
        ReadOnlySpan<byte> rows=[0,0,0,0,1,1,2,2,2,4,4,4,8,8,8,16];
        ReadOnlySpan<byte> columns=[0,2,4,8,0,2,0,2,4,0,2,4,0,2,4,0];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<line.Length;x++)
            {
                if(bits.Take(1)!=0)
                {
                    Need(nextDelta<start);
                    line[x]^=b[nextDelta++];
                }
                for(int half=0;half<2;half++)
                {
                    int code=half==0?line[x]>>4:line[x]&15;
                    if(code==0)
                    {
                        Need(literalAt<=paletteStart-2);
                        b.AsSpan(literalAt,2).CopyTo(pixels.AsSpan(to));literalAt+=2;
                    }
                    else
                    {
                        int copy=to-(w*rows[code]+columns[code]);
                        Need(copy>=0 && copy+2<=to);
                        pixels.AsSpan(copy,2).CopyTo(pixels.AsSpan(to));
                    }
                    to+=2;
                }
            }
        }
        byte[] palette=new byte[colors*4];
        for(int i=0;i<colors;i++)
        {
            palette[4*i]=b[paletteStart+3*i+2];
            palette[4*i+1]=b[paletteStart+3*i+1];
            palette[4*i+2]=b[paletteStart+3*i];palette[4*i+3]=255;
        }
        return FromPalette(w,h,pixels,palette,w,token,false);
    }

    private static (byte[] Body,string Ext) DecodeZit(ReadOnlySpan<byte> b,CancellationToken token)
    {
        Need(b.Length>=16 && IsZit(b));
        int w=U(b,8),h=U(b,10),count=PixelCount(w,h),format=U(b,2);
        if(format==0x2084)
        {
            Need(b.Length>=16+4*count);
            return Raster(w,h,b.Slice(16,4*count),4,false,true,token);
        }

        bool indexed=format==0x8803;
        int palette=indexed?U(b,4):0;
        Need(!indexed || palette is >0 and <=256);
        int start=16+3*palette;
        Need(b.Length>=start+count*(indexed?1L:3));
        byte[] pixels=new byte[count*4];
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int src=indexed?16+3*b[start+i]:start+3*i;
            Need(!indexed || src<start);
            var target=pixels.AsSpan(4*i,4);
            b.Slice(src,3).CopyTo(target);
            bool transparent=target[0]==0 && target[1]==255 && target[2]==0;
            target[3]=transparent?(byte)0:(byte)255;
            if(transparent && !indexed)target[0]=255;
        }
        return Encode(w,h,pixels,token);
    }
}
