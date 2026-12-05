namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? ClassicRasterCandidate(ReadOnlySpan<byte> h,string ext,long size)
    {
        if(h.StartsWith("BM2A"u8))return "BM2";
        if(h.StartsWith("NG3\0"u8))return "NG3";
        if(h.StartsWith("amp_"u8) && U(h,4)==1 && I(h,6)>=54)return "ZBM/BLUEGALE";
        if(h.StartsWith("CBF"u8) && h[3] is >=(byte)'0' and <=(byte)'3')return "CBF";
        if(h.StartsWith("GPS\0"u8) || h.StartsWith("GP2\0"u8))return "GPS";
        if(KaguyaPictureCandidate(h,ext,size) is {} kaguya)return kaguya;
        if(h.StartsWith("AP-0"u8))return "AP-0";
        if(h.StartsWith("AP-2"u8))return "AP-2";
        if(h.StartsWith("AP-3"u8))return "AP-3";
        if(h.StartsWith("AP"u8) && U(h,10) is 24 or 32 && I(h,2)>0 && I(h,6)>0 &&
            (long)I(h,2)*I(h,6)<=(size-12)/4 && size==12+4L*I(h,2)*I(h,6))return "AP";
        if((h.StartsWith("C24\0"u8) || h.StartsWith("C25\0"u8)) && I(h,4)==1 &&
            I(h,8)>=12 && I(h,8)<=size-16)return h[2]=='4'?"C24":"C25";
        if(h.StartsWith("ACD 1.00"u8))return "ACD";
        if(h.StartsWith("DDS "u8) && I(h,4)>=124 && size>128)return "DDS";
        if(h.StartsWith("TYP1"u8))return "CPB/TYP1";
        if(h.StartsWith("CPB\x1a"u8))return "CPB";
        if(h.Length>=32 && size>=100 && ext!=".img" && U(h,0)==0xb2bd && I(h,2)==~size &&
            I(h,6)==-1 && I(h,14)==~40 && U(h,26)==0xfffe)return "BBM";
        return LegacyBitmapCandidate(h,ext,size);
    }

    private static (byte[] Body,string Ext) ReadClassicRaster(byte[] b,string tag,CancellationToken token)
    {
        switch(tag)
        {
            case "BM2":return AaruBitmap(b,token);
            case "BBM":
                Need(b.Length>=100);
                Xor(b.AsSpan(0,100),[255],token);
                return (b,".bmp");
            case "ZBM/BLUEGALE":return (BlueGaleBitmap(b,token),".bmp");
            case "NG3":return BasilPaletteRaster(b,token);
            case "GPS":return (AbelGps(b,token),".bmp");
            case "CBF":return AbelCbf(b,token);
            case "AO/KAGUYA":case "APS":case "APS3":return KaguyaPicture(b,tag,token);
            case "AP":case "AP-0":case "AP-2":case "AP-3":return KaguyaRaster(b,tag,token);
            case "C24":case "C25":return FosterFrame(b,I(b,8),tag=="C25",token);
            case "ACD":return Fc01Mask(b,token);
            case "DDS":return DdsTexture(b,token);
            case "CPB/TYP1":case "CPB":return AzSysPlanes(b,tag,token);
            default:return RestoreLegacyBitmap(b,tag,token);
        }
    }

    private static (byte[] Body,string Ext) AaruBitmap(byte[] b,CancellationToken token)
    {
        Need(b.Length>=22);
        int depth=U(b,8),w=U(b,14),h=U(b,16),count=PixelCount(w,h);
        Need(depth is 8 or 24 && b.Length>=22+(depth==8?1024+2*count:4*count));
        byte[] pixels=new byte[4*count];
        int at=depth==8?1046:22;
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int alpha=b[at++];
            var output=pixels.AsSpan(4*i,4);
            if(depth==8)b.AsSpan(22+b[at++]*4,3).CopyTo(output);
            else{b.AsSpan(at,3).CopyTo(output);at+=3;}
            output[3]=(byte)alpha;
        }
        return Encode(w,h,pixels,token);
    }

    private static byte[] BlueGaleBitmap(byte[] b,CancellationToken token)
    {
        Need(b.Length>14 && U(b,4)==1);
        int size=I(b,6),start=I(b,10);
        Need(size is >=54 and <=MaxBytes && start>=14 && start<b.Length);
        byte[] output=new byte[size];
        ExpandBlueGale(b.AsSpan(start),output,0,token);
        if(output[0]==0xbd && output[1]==0xb2)Xor(output.AsSpan(0,Math.Min(100,size)),[255],token);
        return output;
    }

    private static void ExpandBlueGale(ReadOnlySpan<byte> source,Span<byte> output,int position,CancellationToken token)
    {
        var bit=new BurikoBits(source);
        _=bit.Take(1);
        int size=output.Length;
        while(position<size)
        {
            token.ThrowIfCancellationRequested();
            int n=bit.Take(8);
            if(n<128)
            {
                Need(n>0 && n<=size-position);
                for(int i=0;i<n;i++)output[position++]=(byte)bit.Take(8);
            }
            else
            {
                int distance=bit.Take(10);n&=127;
                Need(n>0 && n<=size-position && distance>0 && distance<=position);
                for(int i=0;i<n;i++)
                {
                    output[position]=output[position-distance];
                    position++;
                }
            }
        }
    }

    private static (byte[] Body,string Ext) BasilPaletteRaster(byte[] b,CancellationToken token)
    {
        int w=I(b,4),h=I(b,8),count=PixelCount(w,h);
        const int end=12+768;
        Need(b.Length>end);
        byte[] pixels=new byte[count*3];
        int pos=end,dst=0;
        while(dst<count)
        {
            if((dst&0xffff)==0)token.ThrowIfCancellationRequested();
            Need(pos<b.Length);
            int flag=b[pos];
            if(flag is 1 or 2)
            {
                Need(pos<=b.Length-1-flag);
                int color=12+b[pos+1]*3,n=flag==1?1:b[pos+2];
                Need(n>0 && n<=count-dst);
                for(int i=0;i<n;i++)b.AsSpan(color,3).CopyTo(pixels.AsSpan(3*dst++,3));
                pos+=1+flag;
            }
            else
            {
                Need(pos<=b.Length-3);
                b.AsSpan(pos,3).CopyTo(pixels.AsSpan(3*dst++,3));
                pos+=3;
            }
        }
        return Raster(w,h,pixels,3,true,false,token);
    }

    private static byte[] AbelGps(byte[] b,CancellationToken token)
    {
        Need(b.Length>=41);
        bool gp2=b.AsSpan().StartsWith("GP2\0"u8);
        bool classic=!gp2 && I(b,4)==unchecked((int)0xcccccccc);
        int start=classic?25:41,mode=classic?2:b[16],size=I(b,classic?9:17);
        if(gp2)size=~size;
        Need(mode is >=0 and <=3 && start<b.Length && size is >=54 and <=MaxBytes);
        var input=b.AsSpan(start);
        return mode switch
        {
            0 when input.Length==size=>input.ToArray(),
            1=>TripletRuns(input,size,true,token),
            2=>LegacyCompression.Lzss(input,token,size,budget:MaxBytes),
            3=>TripletRuns(LegacyCompression.Lzss(input,token,budget:MaxBytes),size,true,token),
            _=>throw new InvalidDataException("GPS 载荷长度与声明不一致")
        };
    }

    private static (byte[] Body,string Ext) AbelCbf(byte[] b,CancellationToken token)
    {
        Need(b.Length>=24 && I(b,16)==1 && I(b,12)==24);
        int w=I(b,4),h=I(b,8),size=3*PixelCount(w,h);
        int version=b[3]-'0';
        if(version==0)return Raster(w,h,b.AsSpan(24),3,false,false,token);
        if(version==2)return Raster(w,h,TripletRuns(b.AsSpan(24),size,false,token),3,false,false,token);
        if(version==3)
        {
            Need(b.Length>28);
            return Raster(w,h,TripletRuns(LegacyCompression.Lzss(b.AsSpan(28),token,budget:MaxBytes),
                size,false,token),3,false,false,token);
        }
        Need(version==1 && w%8==0 && h%8==0);
        var scan=LegacyCompression.Lzss(b.AsSpan(24),token,size,budget:MaxBytes);
        for(int i=3;i<scan.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            scan[i]+=scan[i-3];
        }
        Span<int> positions=stackalloc int[64];
        int index=0;
        for(int d=0;d<=14;d++)
        {
            int low=Math.Max(0,d-7),high=Math.Min(d,7);
            for(int i=low;i<=high;i++)
            {
                int x=(d&1)==0?i:high-(i-low);
                positions[index++]=((d-x)*w+x)*3;
            }
        }
        byte[] pixels=new byte[size];
        int src=0;
        for(int y=0;y<h;y+=8)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x+=8)
            {
                int p=(y*w+x)*3;
                foreach(int k in positions)
                {
                    scan.AsSpan(src,3).CopyTo(pixels.AsSpan(p+k,3));
                    src+=3;
                }
            }
        }
        return Raster(w,h,pixels,3,false,false,token);
    }

    private static byte[] TripletRuns(ReadOnlySpan<byte> data,int size,bool remainder,CancellationToken token)
    {
        byte[] output=new byte[size];
        int at=0,dst=0;
        while(dst<size)
        {
            if((dst&0xffff)==0)token.ThrowIfCancellationRequested();
            int take=Math.Min(3,size-dst);
            Need(at<=data.Length-take);
            if(remainder && take<3)
            {
                data.Slice(at,take).CopyTo(output.AsSpan(dst));
                break;
            }
            Need(take==3 && at<=data.Length-4);
            int n=data[at+3];
            if(remainder)n=Math.Max(1,n);
            if(!remainder)Need(n<=(size-dst)/3);
            int end=dst+Math.Min(n*3,size-dst);
            int c=0;
            while(dst<end)output[dst++]=data[at+(c++%3)];
            at+=4;
        }
        return output;
    }

    private static (byte[] Body,string Ext) KaguyaRaster(byte[] b,string tag,CancellationToken token)
    {
        int start=tag is "AP" or "AP-0"?12:24;
        Need(b.Length>=start);
        int width=I(b,tag=="AP"?2:tag=="AP-0"?4:12);
        int height=I(b,tag=="AP"?6:tag=="AP-0"?8:16);
        int count=PixelCount(width,height);
        int stride=tag switch {"AP-0"=>1,"AP-3"=>I(b,20)/8,_=>4};
        Need((tag!="AP-3" || I(b,20) is 8 or 24 or 32) && b.Length-start>=count*stride);
        var source=b.AsSpan(start,count*stride);
        return stride==1?Gray(width,height,source,true,token):
            Raster(width,height,source,stride,true,stride==4,token);
    }

    private static (byte[] Body,string Ext) FosterFrame(byte[] data,int offset,bool alpha,CancellationToken token)
    {
        using var input=new MemoryStream(data,false);
        return FosterFrame(input,offset,alpha,token);
    }

    internal static (byte[] Body,string Ext) FosterFrame(Stream source,long offset,bool alpha,CancellationToken token)
    {
        Need(offset>=12 && offset<=source.Length-16 && source.CanSeek);
        Span<byte> header=stackalloc byte[16];
        source.Position=offset;source.ReadExactly(header);
        int w=I(header,0),h=I(header,4),count=PixelCount(w,h),stride=alpha?4:3;
        long tableEnd=offset+16+4L*h;
        Need(tableEnd<=source.Length);
        byte[] table=new byte[4*h];
        source.ReadExactly(table);
        byte[] pixels=new byte[stride*count],color=alpha?new byte[3*w]:[];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            long at=(uint)I(table,4*y);
            Need(at>=12 && at<source.Length && (at<offset || at>=tableEnd));
            source.Position=at;
            int x=0;
            bool literal=false;
            while(x<w)
            {
                int length=ReadCode(),width=stride;
                if(alpha)
                {
                    literal=length>=128;
                    if(literal)
                    {
                        width=length>=240?4:3;
                        length-=width==4?240:128;
                    }
                }
                if(length==(alpha || literal?0:255))length=ReadCode()|(ReadCode()<<8);
                Need(length<=w-x);
                var output=pixels.AsSpan(stride*(y*w+x),stride*length);
                if(literal)
                {
                    if(width==stride)source.ReadExactly(output);
                    else
                    {
                        source.ReadExactly(color.AsSpan(0,3*length));
                        for(int i=0;i<length;i++)
                        {
                            color.AsSpan(3*i,3).CopyTo(output[(4*i)..]);
                            output[4*i+3]=255;
                        }
                    }
                }
                else if(!alpha)output.Fill(255);
                x+=length;
                if(!alpha)literal=!literal;
            }
        }
        return Raster(w,h,pixels,stride,false,alpha,token);
        int ReadCode()
        {
            int value=source.ReadByte();Need(value>=0);return value;
        }
    }

    internal static byte[] ArchiveGray(int w,int h,byte[] pixels,CancellationToken token)
    {
        int count=PixelCount(w,h);
        Need(pixels.Length>=count);
        return Gray(w,h,pixels.AsSpan(0,count),false,token).Body;
    }

    internal static byte[] ArchiveBgr555(byte[] pixels,CancellationToken token) =>
        Rgb16(640,480,pixels,true,token,false).Body;

    private static (byte[] Body,string Ext) Fc01Mask(byte[] b,CancellationToken token)
    {
        Need(b.Length>=28);
        int start=I(b,8),stored=I(b,12),size=I(b,16),w=I(b,20),h=I(b,24),count=PixelCount(w,h);
        Need(start>=28 && stored>0 && start<=b.Length-stored);
        byte[] unpacked=LegacyCompression.Lzss(b.AsSpan(start,stored),token,size,budget:MaxBytes,positionThenLength:true);
        var input=new BurikoBits(unpacked);
        byte[] values=new byte[count];
        for(int i=0;i<values.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            if(input.Take(1)==0)continue;
            if(input.Take(1)!=0){values[i]=255;continue;}
            int value=2;
            do{value=value*2+input.Take(1);}while(value<256);
            value&=255;
            values[i]=value==0?(byte)0:(byte)(unchecked((uint)((value+1)*0x28ccccd))>>24);
        }
        return Gray(w,h,values,false,token);
    }
}
