namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) DecodeIaf(byte[] b,CancellationToken token)
    {
        Need(b.Length>=38);
        int packed=I(b,1),start=5,tail=20;
        if(5L+packed+20!=b.Length)
        {
            tail=12;
            if(5L+packed+12!=b.Length)
            {
                start=4;packed=I(b,0);
                if(4L+packed+12!=b.Length)
                {
                    start=12;packed=b.Length-12;tail=0;
                }
            }
        }
        int header=tail>0?b.Length-tail:0;
        Need(packed>0 && start+(long)packed==b.Length-tail && I(b,header) is >=-4096 and <=4096 &&
             I(b,header+4) is >=-4096 and <=4096);
        uint code=unchecked((uint)I(b,header+(tail==20?16:8)));
        int size=checked((int)(code&0x3fffffff));
        Need(size is >=54 and <=MaxBytes);
        var payload=b.AsSpan(start,packed);
        byte[] plain=(code>>30) switch
        {
            0=>LegacyCompression.Lzss(payload,token,size,budget:MaxBytes),
            1 when packed>=size=>payload[..size].ToArray(),
            2=>IafRuns(payload,size,token),
            _=>throw new InvalidDataException("IAF 压缩模式或长度无效")
        };
        Need(plain[1]=='M' && plain[0] is (byte)'B' or (byte)'C');
        bool planes=plain[0]=='C';
        plain[0]=(byte)'B';
        int bmpSize=I(plain,2),w=I(plain,18),h=I(plain,22),depth=U(plain,28),startPixels=I(plain,10);
        int count=PixelCount(w,h);
        Need(bmpSize is >=54 && bmpSize<=plain.Length && startPixels>=54 && startPixels<=bmpSize &&
             depth is 1 or 4 or 8 or 16 or 24 or 32);
        if(planes && depth>8)
        {
            int channels=depth/8;
            Need((w*channels&3)==0 && (long)startPixels+count*channels<=bmpSize);
            byte[] copy=plain.AsSpan(startPixels,count*channels).ToArray();
            for(int x=0;x<count;x++)
            {
                if((x&0xffff)==0)token.ThrowIfCancellationRequested();
                for(int lane=0;lane<channels;lane++)plain[startPixels+channels*x+lane]=copy[lane*count+x];
            }
        }

        if(depth>=24 && plain.Length>=bmpSize+54 && plain.AsSpan(bmpSize).StartsWith("BM"u8) &&
           U(plain,bmpSize+28)==8 && I(plain,bmpSize+18)==w && I(plain,bmpSize+22)==h)
            return IafCombinedMask(plain,bmpSize,w,h,depth,startPixels,token);

        Need(depth!=16);
        return (plain[..bmpSize],".bmp");
    }

    private static byte[] IafRuns(ReadOnlySpan<byte> b,int size,CancellationToken token)
    {
        bool pairs=b.StartsWith("\u0042\u0001\u004d\u0001"u8);
        var output=new byte[size];
        int at=0;
        for(int to=0;to<size;)
        {
            if((to&0xfff)==0)token.ThrowIfCancellationRequested();
            int first=RasterByte(b,ref at),second=RasterByte(b,ref at);
            int n=pairs?second:first;
            if(!pairs && first==0)
            {
                n=second;
                Need(n>0 && n<=size-to && n<=b.Length-at);
                b.Slice(at,n).CopyTo(output.AsSpan(to));at+=n;
            }
            else
            {
                Need(n>0 && n<=size-to);
                output.AsSpan(to,n).Fill((byte)(pairs?first:second));
            }
            to+=n;
        }
        return output;
    }

    private static (byte[] Body,string Ext) IafCombinedMask(byte[] b,int mask,int w,int h,int bits,int colorStart,CancellationToken token)
    {
        int colors=checked(mask+14+I(b,mask+14)),alpha=checked(mask+I(b,mask+10));
        Need(colors>=mask+54 && colors<=alpha && alpha<=b.Length && (alpha-colors)%4==0 &&
             (alpha-colors)/4<=256);
        int colorPitch=(w*bits/8+3)&~3,maskPitch=(w+3)&~3,depth=bits/8;
        Need((long)colorStart+colorPitch*(long)h<=mask && (long)alpha+maskPitch*(long)h<=b.Length);
        Span<byte> mapping=stackalloc byte[256];
        for(int i=0;i<mapping.Length;i++)mapping[i]=(byte)i;
        for(int i=0;colors+4*i<alpha;i++)
        {
            int off=colors+4*i;
            mapping[i]=(byte)((b[off]+b[off+1]+b[off+2])/3);
        }
        byte[] pixels=new byte[4*w*h];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int sources=colorStart+colorPitch*(h-y-1),masks=alpha+maskPitch*(h-y-1);
            for(int x=0;x<w;x++)
            {
                int at=4*(y*w+x);
                b.AsSpan(sources+x*depth,3).CopyTo(pixels.AsSpan(at));
                pixels[at+3]=(byte)(255-mapping[b[masks+x]]);
            }
        }
        return Encode(w,h,pixels,token);
    }
}
