using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? LayeredStillCandidate(ReadOnlySpan<byte> b,string ext,long length)
    {
        if(b.Length<16)return null;
        int stamp=I(b,0);
        if(stamp==0x1a585247)return "GRX";
        if(stamp==0x1a58474d && I(b,4)==1 && I(b,8)>=12 && I(b,8)<=length-16)return "MGX/IMAGE";
        if(stamp==0x1a584753 && I(b,4)>8 && I(b,4)<=length-16)return "SGX";
        if(stamp==0x20424647 && length>=64)return "GFB";
        if(stamp==0x285047 && length>42)return "GPC/UCOM";
        if(stamp==0x5352 && U(b,4)>0 && U(b,6)>0 && I(b,8)>0)return "RSG";
        if(stamp==0x424f474d && I(b,4)==5)return "MGO";
        if(stamp==0x422f474e && length>32)return "NGC";
        if(b.StartsWith("MuMRL"u8) && length>24)return "MRL";
        if(b.StartsWith("ARGBSaveData1\0"u8) && b.Length>=25 && b[16]==3)return "ARGB";
        if(ext is ".cgd" or ".crgb" && (stamp==length || stamp==length-16) &&
            I(b,4)>0 && I(b,8)>0 && I(b,4)*1L*I(b,8)<=MaxPixels)return "CGD";
        if(ext==".xmg" && length>780 && DecodeXmgByte(b[2],2)==0 && DecodeXmgByte(b[3],3)==0)return "XMG";
        return null;
    }

    private static (byte[] Body,string Ext) ReadLayeredStill(byte[] b,string tag,CancellationToken token) => tag switch
    {
        "GRX"=>ReadGrx(b,0,token),
        "MGX/IMAGE"=>ReadGrx(b,I(b,8),token),
        "SGX"=>ReadGrx(b,I(b,4),token),
        "GFB"=>ReadGfb(b,token),
        "GPC/UCOM"=>ReadUcomGpc(b,token),
        "CGD"=>ReadGameSystemCgd(b,token),
        "RSG"=>ReadRSystemRsg(b,token),
        "MGO"=>(ReadMelodyBitmap(b,token),".bmp"),
        "NGC"=>ReadBrownieNgc(b,token),
        "MRL"=>ReadArtelMrl(b,token),
        "XMG"=>ReadZyxXmg(b,token),
        "ARGB"=>ReadQlieArgb(b,token),
        _=>throw new InvalidDataException("图像布局缺少实现")
    };

    private static (byte[] Body,string Ext) ReadGrx(byte[] b,int offset,CancellationToken token)
    {
        Need(offset>=0 && offset<=b.Length-16 && I(b,offset)==0x1a585247);
        var s=b.AsSpan(offset);
        bool compressed=s[4]!=0;
        int depth=U(s,6),w=U(s,8),h=U(s,10);
        PixelCount(w,h);
        Need(depth is 8 or 15 or 16 or 24 or 32);
        int paletteBytes=(depth+7)/8,step=depth==24?4:paletteBytes;
        int aligned=(w+3)&~3,row=aligned*step;
        int alphaAt=I(s,12);
        bool hasAlpha=s[5]!=0 && alphaAt>0;
        int colorEnd=hasAlpha?alphaAt:s.Length-16;
        Need(colorEnd>0 && colorEnd<=s.Length-16);
        byte[] color=new byte[row*h];
        if(compressed)ReadGrxRuns(s.Slice(16,colorEnd),color,w,h,paletteBytes,step,token);
        else
        {
            Need(color.Length<=colorEnd);
            s.Slice(16,color.Length).CopyTo(color);
        }
        if(!hasAlpha || depth is 8 or 15)
        {
            if(depth==8)return Gray(w,h,StripRasterPadding(color,w,h,row,token),false,token);
            if(depth<=16)return Rgb16(w,h,color,false,token,depth==16,row);
            return Raster(w,h,color,4,false,false,token,row);
        }
        byte[] alpha=new byte[aligned*h];
        ReadGrxRuns(s[(16+alphaAt)..],alpha,w,h,1,1,token);
        byte[] result=new byte[w*h*4];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x++)
            {
                int dst=4*(y*w+x),src=y*row+x*step;
                if(depth==16)
                {
                    int v=U(color,src);
                    result[dst]=(byte)((v&31)*255/31);
                    result[dst+1]=(byte)(((v>>5)&63)*255/63);
                    result[dst+2]=(byte)((v>>11)*255/31);
                }
                else color.AsSpan(src,3).CopyTo(result.AsSpan(dst,3));
                result[dst+3]=alpha[y*aligned+x];
            }
        }
        return Encode(w,h,result,token);
    }

    private static void ReadGrxRuns(ReadOnlySpan<byte> data,Span<byte> pixels,int w,int h,int sourceSize,int step,CancellationToken token)
    {
        int pitch=(w*step+3)&~3,read=0;
        ReadOnlySpan<int> dy=[0,-1,-1,-1,0,-2,-2,-2,0,-4,-4,-4,-2,-2,-4,-4];
        ReadOnlySpan<int> dx=[0,0,-1,1,-2,0,-2,2,-4,0,-4,4,-4,4,-2,2];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int pos=y*pitch,limit=pos+w*step;
            while(pos<limit)
            {
                Need(read<data.Length);
                int flags=data[read++],kind=flags>>4,count=1+(flags&3);
                if((flags&4)!=0)
                {
                    Need(read<data.Length);
                    count+=4*data[read++];
                }
                int expanded=count*step;
                Need(expanded<=limit-pos);
                bool sequence=(flags&8)!=0;
                if(kind==0)
                {
                    int size=sourceSize*(sequence?count:1);
                    Need(size<=data.Length-read);
                    for(int i=0;i<count;i++)
                        data.Slice(read+(sequence?i*sourceSize:0),sourceSize).CopyTo(pixels.Slice(pos+i*step,sourceSize));
                    read+=size;
                }
                else
                {
                    int back=dy[kind]*pitch+dx[kind]*step;
                    Need(back<0 && pos+back>=0);
                    if(sequence)
                        for(int i=0;i<expanded;i++)pixels[pos+i]=pixels[pos+i+back];
                    else
                        for(int i=0;i<count;i++)pixels.Slice(pos+back,sourceSize).CopyTo(pixels.Slice(pos+i*step,sourceSize));
                }
                pos+=expanded;
            }
        }
    }

    private static (byte[] Body,string Ext) ReadGfb(byte[] b,CancellationToken token)
    {
        Need(b.Length>=64);
        int w=I(b,28),h=I(b,32),depth=U(b,38);
        PixelCount(w,h);
        int start=I(b,20),unpacked=I(b,16),packed=I(b,12);
        Need(depth is 8 or 16 or 24 or 32 && start>=64 && start<=b.Length &&
            unpacked is >0 and <=MaxBytes && unpacked%h==0 && unpacked/h>=w*(depth/8));
        byte[] pixels;
        if(packed!=0)
        {
            Need(packed>0 && packed<=b.Length-start);
            pixels=LegacyCompression.Lzss(b.AsSpan(start,packed),token,unpacked,budget:MaxBytes);
        }
        else
        {
            Need(unpacked<=b.Length-start);
            pixels=b.AsSpan(start,unpacked).ToArray();
        }
        int pitch=unpacked/h;
        if(depth==16)return Rgb16(w,h,pixels,true,token,true,pitch);
        if(depth>=24)
        {
            bool alpha=false;
            if(depth==32)for(int i=3;i<pixels.Length;i+=4)alpha|=pixels[i]!=0;
            return Raster(w,h,pixels,depth/8,true,alpha,token,pitch);
        }
        var plane=StripRasterPadding(pixels,w,h,pitch,token,true);
        if(start==64)return Gray(w,h,plane,false,token);
        int n=Math.Min(1024,start-64),size=n/256;
        Need(size is 3 or 4);
        return IndexedColors(w,h,plane,ReadStillPalette(b.AsSpan(64,n),256,size),token);
    }

    private static (byte[] Body,string Ext) ReadUcomGpc(byte[] b,CancellationToken token)
    {
        Need(b.Length>42);
        int w=I(b,6),h=I(b,10),bits=U(b,16),count=PixelCount(w,h);
        Need(bits is 8 or 24 or 32);
        int size=bits/8,gap=((w*size+3)&~3)-w*size,read=42;
        byte[]? palette=null;
        if(size==1)
        {
            int colors=I(b,34);
            if(colors==0)colors=256;
            Need(colors is >0 and <=256 && 4*colors<=b.Length-read);
            palette=ReadStillPalette(b.AsSpan(read,4*colors),colors,4);
            read+=4*colors;
        }
        byte[] pixels=new byte[count*size];
        for(int y=h-1;y>=0;y--)
        {
            token.ThrowIfCancellationRequested();
            int row=y*w*size,at=row;
            while(at<row+w*size)
            {
                Need(read<b.Length);
                int command=b[read++],n=1+(command>>1),span=n*size;
                bool repeat=(command&1)!=0;
                int stored=repeat?size:span;
                Need(span<=row+w*size-at && stored<=b.Length-read);
                if(repeat)
                    for(int i=0;i<n;i++)b.AsSpan(read,size).CopyTo(pixels.AsSpan(at+i*size,size));
                else b.AsSpan(read,span).CopyTo(pixels.AsSpan(at,span));
                at+=span;
                read+=stored;
            }
            Need(gap<=b.Length-read);
            read+=gap;
        }
        return palette!=null?IndexedColors(w,h,pixels,palette,token):Raster(w,h,pixels,size,false,size==4,token);
    }

    private static (byte[] Body,string Ext) ReadQlieArgb(byte[] b,CancellationToken token)
    {
        int imageSize=I(b,17),maskSize=I(b,21);
        Need(imageSize>0 && maskSize>=33 && 25L+imageSize+maskSize<=b.Length);
        var image=b.AsSpan(25,imageSize);
        var mask=b.AsSpan(25+imageSize,maskSize);
        var (w,h)=HgJpeg.Dimensions(image);
        int count=PixelCount(w,h);
        Need(TrialExtractor.WholeMedia(mask.ToArray())==".png" && BinaryPrimitives.ReadInt32BigEndian(mask[16..])==w &&
            BinaryPrimitives.ReadInt32BigEndian(mask[20..])==h && mask[24]==8 && mask[25]==0);
        byte[] pixels=HgJpeg.Decode(image,w,h),alpha=HgJpeg.Decode(mask,w,h);
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            pixels[4*i+3]=alpha[4*i];
        }
        return Encode(w,h,pixels,token);
    }

    private static byte[] StripRasterPadding(ReadOnlySpan<byte> pixels,int width,int height,int stride,CancellationToken token,bool flip=false)
    {
        var result=new byte[width*height];
        for(int y=0;y<height;y++)
        {
            token.ThrowIfCancellationRequested();
            pixels.Slice((flip?height-y-1:y)*stride,width).CopyTo(result.AsSpan(y*width));
        }
        return result;
    }

    private static byte[] ReadStillPalette(ReadOnlySpan<byte> data,int count,int step,bool brg=false,bool rgb=false)
    {
        var colors=new byte[count*4];
        for(int i=0;i<count;i++)
        {
            colors[4*i]=data[step*i+(rgb?2:0)];
            colors[4*i+1]=data[step*i+(brg?2:1)];
            colors[4*i+2]=data[step*i+(rgb?0:brg?1:2)];
            colors[4*i+3]=255;
        }
        return colors;
    }
}
