using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? EarlyStillCandidate(ReadOnlySpan<byte> s,string ext,long length)
    {
        if(s.Length<16)return null;
        int marker=I(s,0);
        if(marker==0x29f6cba4 && S5iObject(s,out _)>=0)return "S5I";
        if(s.StartsWith("YKG000\0\0"u8) && length>=64)return "YKG";
        if(s.StartsWith("LZSS"u8))return "LZS";
        if(s.StartsWith("DAR:8"u8) && s[5]<=1 && length>0x418)return "DAR";
        if(marker is 0x14000a or 0x32000a && U(s,4) is 100 or 230 && U(s,6)==32)return "GEM";
        if((marker==0x773562 || ext==".b5" && s.StartsWith("b5"u8)) && U(s,4)*1L*U(s,6) is >0 and <=MaxPixels)return "B5";
        if(marker==0x4f44 && length>780 && U(s,4)*1L*U(s,6) is >0 and <=MaxPixels)return "VRS/DO";
        if(marker==0x504759 && s[6] is 1 or 2 && I(s,8)>=12 && I(s,8)<=length-8)return "YGP";
        if(ext==".ggs" && U(s,0)<32768 && U(s,2)<32768 && U(s,4)*1L*U(s,6) is >0 and <=MaxPixels)return "GGS";
        if(ext==".bpe" && marker is >=54 and <=MaxBytes)return "BPE";
        if(ext==".hhp" && length>768)return "HHP";
        int bits=U(s,4);
        long pixels=1L*U(s,0)*U(s,2);
        if(ext is ".bgi" or "._bg" or ".bg" or "" && bits is 8 or 24 or 32 &&
            U(s,0)<32768 && U(s,2)<32768 && U(s,6)<=1 && I(s,8)==0 && I(s,12)==0 &&
            pixels is >0 and <=MaxPixels && 16+pixels*(bits/8)==length)
            return "BGI";
        return null;
    }

    private static (byte[] Body,string Ext) ReadEarlyStill(byte[] data,string tag,CancellationToken token)
    {
        return tag switch
        {
            "S5I"=>ReadS5i(data,token),
            "BGI"=>ReadBgiRaster(data,token),
            "B5"=>ReadCsWareB5(data,token),
            "VRS/DO"=>ReadDoVrs(data,token),
            "GGS"=>ReadDoGgs(data,token),
            "YGP"=>ReadIkuraYgp(data,token),
            "HHP"=>ReadMaybeHhp(data,token),
            "DAR"=>ReadUranDar(data,token),
            "GEM"=>ReadWingGem(data,token),
            "BPE"=>(ReadQsoftBpe(data,token),".bmp"),
            "LZS"=>(ReadLzsBitmap(data,token),".bmp"),
            "YKG"=>ReadYukaYkg(data),
            _=>throw new InvalidDataException("缺少图像读取器")
        };
    }

    private static int S5iObject(ReadOnlySpan<byte> b,out bool versioned)
    {
        int schema=U(b,4);
        versioned=schema is >=0x10 and <=0x3fff;
        int at=versioned?(schema==0x10?6:8):4;
        return b.Length>=at+30 && U(b,at)==0xffff && U(b,at+4)==4 && b[(at+6)..].StartsWith("CS5i"u8)?at+10:-1;
    }

    private static (byte[] Body,string Ext) ReadS5i(byte[] b,CancellationToken token)
    {
        int item=S5iObject(b,out bool versioned);
        Need(item>=0);
        int w=U(b,item+8),h=U(b,item+10),count=4*PixelCount(w,h),start=item+20;
        if(versioned)
        {
            Need(b.Length>=start+4 && I(b,start)==count);
            start+=4;
        }
        Need(start<=b.Length-count);
        return Raster(w,h,b.AsSpan(start,count),4,false,true,token);
    }

    private static (byte[] Body,string Ext) ReadBgiRaster(byte[] b,CancellationToken token)
    {
        int w=U(b,0),h=U(b,2),depth=U(b,4)/8,count=PixelCount(w,h);
        Need(depth is 1 or 3 or 4 && b.Length==16+count*depth);
        var pixels=b.AsSpan(16).ToArray();
        if(U(b,6)!=0)
        {
            int read=16;
            for(int channel=0;channel<depth;channel++)
            {
                byte value=0;
                for(int y=0;y<h;y++)
                {
                    token.ThrowIfCancellationRequested();
                    bool reverse=(y&1)!=0;
                    int p=(y*w+(reverse?w-1:0))*depth+channel,step=reverse?-depth:depth;
                    for(int x=0;x<w;x++,p+=step)
                        pixels[p]=value=unchecked((byte)(value+b[read++]));
                }
            }
        }
        return depth==1?Gray(w,h,pixels,false,token):Raster(w,h,pixels,depth,false,depth==4,token);
    }

    private static (byte[] Body,string Ext) ReadCsWareB5(byte[] b,CancellationToken token)
    {
        int w=U(b,4),h=U(b,6),count=PixelCount(w,h),p=8,dst=0;
        var words=new ushort[count];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int end=(y+1)*w;
            while(dst<end)
            {
                Need(p<=b.Length-2);
                int word=U(b,p);
                p+=2;
                if((word&0x8000)!=0)
                {
                    int c=word&0x7fff;
                    words[dst++]=(ushort)(b[2]=='w'?c:((c&31)<<10)|(c&992)|(c>>10));
                    continue;
                }
                int n=word&255,s=word>>8;
                int distance=s<8?-s-1:-((s-8)/15+1)*w+6-(s-8)%15;
                Need(n>0 && n<=end-dst && distance<0 && dst+distance>=0);
                while(n-->0)
                {
                    words[dst]=words[dst+distance];
                    dst++;
                }
            }
        }
        byte[] raw=new byte[count*2];
        for(int i=0;i<count;i++)BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(2*i),words[i]);
        return Rgb16(w,h,raw,false,token,false);
    }

    private static (byte[] Body,string Ext) ReadDoVrs(byte[] b,CancellationToken token)
    {
        int w=U(b,4),h=U(b,6),count=PixelCount(w,h);
        Need(b.Length>780);
        var indices=ReadIndexedCommands(b,780,count,count,token);
        return IndexedColors(w,h,indices,ReadStillPalette(b.AsSpan(12,768),256,3,true),token);
    }

    private static byte[] ReadIndexedCommands(byte[] b,int read,int count,int row,CancellationToken token)
    {
        byte[] indices=new byte[count];
        int dst=0;
        while(dst<count)
        {
            token.ThrowIfCancellationRequested();
            Need(read<b.Length);
            int command=b[read++],run,distance;
            if(command<128)
            {
                run=command&63;
                if(run==0){Need(read<b.Length);run=64+b[read++];}
                distance=command<64?0:1;
                if(distance!=0)run++;
            }
            else
            {
                Need(read<b.Length);
                distance=1+((command&15)*256+b[read++]);
                run=(command>>4)&7;
                if(run==0){Need(read<b.Length);run=8+b[read++];}
                run+=2;
            }
            Need(run<=row-dst%row);
            if(distance==0)
            {
                Need(run<=b.Length-read);
                b.AsSpan(read,run).CopyTo(indices.AsSpan(dst));
                read+=run;
            }
            else
            {
                Need(distance<=dst);
                for(int i=0;i<run;i++)indices[dst+i]=indices[dst+i-distance];
            }
            dst+=run;
        }
        return indices;
    }

    private static (byte[] Body,string Ext) ReadDoGgs(byte[] b,CancellationToken token)
    {
        int w=U(b,4),h=U(b,6),read=8;
        byte[] pixels=new byte[3*PixelCount(w,h)];
        for(int lane=0;lane<3;lane++)
        {
            int dst=lane;
            while(dst<pixels.Length)
            {
                token.ThrowIfCancellationRequested();
                Need(read<b.Length);
                int code=b[read++];
                if(code is 3 or 4)
                {
                    int extra=code-2;
                    Need(extra<=b.Length-read);
                    int advance=extra==1?b[read]:U(b,read);
                    Need(advance>0 && advance<=pixels.Length+2-dst);
                    read+=extra;dst+=advance;
                    continue;
                }
                int run=code-4,distance=0,value=-1;
                if(code<=2)
                {
                    int extra=code==2?3:2;
                    Need(extra<=b.Length-read);
                    run=b[read++];
                    if(code==0)value=b[read++];
                    else
                    {
                        distance=code==1?b[read]:U(b,read);
                        read+=extra-1;
                        Need(distance>0 && distance<=dst);
                    }
                }
                Need(run>0 && run<=(pixels.Length+2-dst)/3);
                if(code>=5)Need(run<=b.Length-read);
                while(run-->0)
                {
                    pixels[dst]=code>=5?b[read++]:code==0?(byte)value:pixels[dst-distance];
                    dst+=3;
                }
            }
        }
        return Raster(w,h,pixels,3,false,false,token);
    }

    private static (byte[] Body,string Ext) ReadIkuraYgp(byte[] b,CancellationToken token)
    {
        int head=I(b,8);
        Need(head>=12 && head<=b.Length-8);
        int w=U(b,head+4),h=U(b,head+6),count=4*PixelCount(w,h),read=head+8;
        if((b[7]&1)==0)
        {
            Need(count<=b.Length-read);
            return Raster(w,h,b.AsSpan(read,count),4,false,true,token);
        }
        int length=I(b,head);
        Need(length>0 && length<=b.Length-read);
        int end=read+length,dst=0;
        var pixels=new byte[count];
        while(read<end)
        {
            token.ThrowIfCancellationRequested();
            int command=b[read++],kind=command>>5;
            if(kind>=6)continue;
            int run=4*(1+(command&(kind>=4?31:63)));
            Need(run<=count-dst);
            if(kind<2)
            {
                Need(run<=end-read);
                b.AsSpan(read,run).CopyTo(pixels.AsSpan(dst));
                read+=run;
            }
            else
            {
                int unit=Math.Max(0,kind-3);
                Need(unit<=end-read);
                int distance=4*(unit==0?1:unit==1?b[read]:U(b,read));
                read+=unit;
                Need(distance>0 && distance<=dst);
                for(int i=0;i<run;i++)pixels[dst+i]=pixels[dst+i-distance];
            }
            dst+=run;
        }
        Need(dst==count);
        return Encode(w,h,pixels,token);
    }

    private static (byte[] Body,string Ext) ReadMaybeHhp(byte[] b,CancellationToken token)
    {
        const int width=640,height=400;
        Need(b.Length>768);
        var indices=new byte[width*height];
        var bits=new BurikoBits(b.AsSpan(768));
        ReadOnlySpan<byte> lengths=[4,6,8,20];
        ReadOnlySpan<int> moves=[0,0,1,-1,2,-2];
        int first=-1;
        while(true)
        {
            token.ThrowIfCancellationRequested();
            int advance=bits.Take(lengths[bits.Take(2)]);
            if(advance==0)break;
            Need(advance<indices.Length-first);
            first+=advance;
            byte color=(byte)bits.Take(8);
            indices[first]=color;
            int pos=first;
            int direction;
            while((direction=bits.Take(3))!=0)
            {
                if(direction==6){pos+=width*bits.Take(lengths[bits.Take(2)]);Need(pos<indices.Length);continue;}
                Need(direction<=5);
                pos+=width+moves[direction];
                Need(pos<indices.Length);
                indices[pos]=color;
            }
        }
        byte carry=0;
        for(int i=0;i<indices.Length;i++)
        {
            if(indices[i]==0)indices[i]=carry;
            else if(indices[i]==carry)indices[i]=carry=0;
            else carry=indices[i];
        }
        byte[] flipped=new byte[indices.Length];
        for(int y=0;y<height;y++)indices.AsSpan((height-y-1)*width,width).CopyTo(flipped.AsSpan(y*width));
        Span<byte> colors=stackalloc byte[1024];
        for(int i=0;i<256;i++)
        {
            colors[4*i]=b[3*i+2];colors[4*i+1]=b[3*i+1];
            colors[4*i+2]=b[3*i];colors[4*i+3]=255;
        }
        return IndexedColors(width,height,flipped,colors,token);
    }

    private static (byte[] Body,string Ext) ReadUranDar(byte[] b,CancellationToken token)
    {
        bool extended=b[5]!=0;
        int head=extended?0x40e:0x40c;
        int size=extended?U(b,0x40c):8;
        Need(size>=8 && head<=b.Length-size && U(b,6)>0);
        int w=U(b,head),h=U(b,head+2),pitch=U(b,head+4),depth=1;
        if(size>=16)
        {
            int channels=b[head+14];
            if(channels>0 && channels+18<=size)
            {
                int bits=b[head+14+channels];
                Need(bits is 8 or 24);
                depth=bits/8;
            }
        }
        int start=head+size,count=PixelCount(w,h),row=w*depth;
        Need(pitch>=4 && start+(long)pitch*h<=b.Length);
        var pixels=new byte[count*depth];
        for(int i=0;i<h;i++)
        {
            token.ThrowIfCancellationRequested();
            int p=start+i*pitch,n=U(b,p+2),x=U(b,p);
            if(n==0)continue;
            Need(n<=pitch-4 && x<=row-n);
            b.AsSpan(p+4,n).CopyTo(pixels.AsSpan((h-i-1)*row+x));
        }
        if(depth==3)return Raster(w,h,pixels,3,false,false,token);
        Span<byte> colors=stackalloc byte[1024];
        b.AsSpan(12,1024).CopyTo(colors);
        for(int i=3;i<colors.Length;i+=4)colors[i]=255;
        return IndexedColors(w,h,pixels,colors,token);
    }

    private static (byte[] Body,string Ext) ReadWingGem(byte[] b,CancellationToken token)
    {
        int w=U(b,10),h=U(b,8),count=PixelCount(w,h),row=w*4;
        var pixels=LegacyCompression.Lzss(b.AsSpan(16),token,count*4,budget:MaxBytes);
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x++)
            {
                int p=y*row+x*4;
                if(y>0 && x>0 && U(b,4)==100)
                    for(int c=0;c<3;c++)
                    {
                        int i=p+c;
                        pixels[i]=unchecked((byte)(pixels[i]+pixels[i-4]+pixels[i-row]-pixels[i-row-4]));
                    }
                pixels[p+3]=U(b,2)==50?(byte)(255^pixels[p+3]):(byte)255;
            }
        }
        return Encode(w,h,pixels,token);
    }

    private static (byte[] Body,string Ext) ReadYukaYkg(byte[] b)
    {
        Need(b.Length>=64);
        int start=I(b,40),count=I(b,44);
        if(start==0)start=I(b,8);
        Need(start>=48 && start<=b.Length-4);
        if(count==0)count=b.Length-start;
        Need(count>=4 && count<=b.Length-start);
        byte[] image=b.AsSpan(start,count).ToArray();
        if(image.AsSpan().StartsWith("BM"u8))return (image,".bmp");
        if(image[0]==0x89 && image.AsSpan(1).StartsWith("GNP"u8))"PNG"u8.CopyTo(image.AsSpan(1));
        Need(image[0]==0x89 && image.AsSpan(1).StartsWith("PNG\r\n"u8));
        return (image,".png");
    }
}
