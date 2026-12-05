namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) Sceplay(byte[] b,bool trueColor,CancellationToken token)
    {
        int start=trueColor?44:48;
        Need(b.Length>=start+8);
        int w=I(b,trueColor?8:12),h=I(b,trueColor?12:16),length=PixelCount(w,h)*(trueColor?3:1);
        Need(I(b,start+4)==length);
        var data=b.AsSpan(start+8);
        byte[] pixels=I(b,start) switch
        {
            0x656c=>LegacyCompression.Lzss(data,token,length,budget:MaxBytes),
            0x6572=>SceRle(data,length,token),
            _=>throw new InvalidDataException("Sceplayer 图像压缩方式未知")
        };
        if(trueColor)
        {
            for(int i=3;i<pixels.Length;i++)pixels[i]+=pixels[i-3];
            return Raster(w,h,pixels,3,true,false,token);
        }
        if(b[5]=='a')
            for(int i=pixels.Length-2;i>=0;i--)pixels[i]+=pixels[i+1];
        return Gray(w,h,pixels,true,token);
    }

    private static byte[] SceRle(ReadOnlySpan<byte> source,int length,CancellationToken token)
    {
        byte[] result=new byte[length];
        int input=0;
        for(int pos=0;pos<length;)
        {
            if((pos&0xffff)==0)token.ThrowIfCancellationRequested();
            Need(input<source.Length);
            byte value=source[input++];
            int count=1;
            if(value==240)
            {
                Need(input<source.Length);
                count=Math.Max(1,(int)source[input++]);
                if(count>2){Need(input<source.Length);value=source[input++];}
            }
            Need(count<=length-pos);
            result.AsSpan(pos,count).Fill(value);
            pos+=count;
        }
        return result;
    }

    private static byte[] MinkBitmap(byte[] b,CancellationToken token)
    {
        Need(b.Length>=12 && b[9] is >0 and <=24 && b[10] is >0 and <=24);
        byte[] data=new byte[I(b,5)];
        var bits=new BurikoBits(b.AsSpan(11));
        int at=0;
        while(at<data.Length)
        {
            if((at&0xffff)==0)token.ThrowIfCancellationRequested();
            if(bits.Take(1)!=0){data[at++]=(byte)bits.Take(8);continue;}
            int offset=bits.Take(b[9]),count=Math.Min(data.Length-at,1+bits.Take(b[10]));
            Need(offset<at);
            for(int i=0;i<count;i++)data[at++]=data[offset++];
        }
        return data;
    }

    private static byte[] HuffmanBitmap(byte[] bytes,CancellationToken token)
    {
        int size=I(bytes,0);
        Need(size is >0 and <=16*1024*1024);
        return LegacyCompression.Huffman(bytes.AsSpan(4),size,token);
    }

    private static (byte[] Body,string Ext) Akatombo(byte[] b,CancellationToken token)
    {
        int w=U(b,4),h=U(b,6),count=PixelCount(w,h);
        byte[] pixels=new byte[count*3];
        var bits=new BurikoBits(b.AsSpan(8));
        for(int i=0;i<count;i++)
        {
            if(i%w==0)token.ThrowIfCancellationRequested();
            int from=-1, dst=i*3;
            if(bits.Take(1)==0)
            {
                int vertical=bits.Take(1),a=bits.Take(1);
                from=vertical!=0 ? i+a-w : i-1-w*a;
            }
            if(from>=0)
            {
                Need(from<i);
                pixels.AsSpan(from*3,3).CopyTo(pixels.AsSpan(dst,3));
            }
            for(int c=0;c<3;c++)
            {
                int length=1;
                while(bits.Take(1)!=0){length++;Need(length<=16);}
                int value=(1<<length)|bits.Take(length);
                pixels[dst+c]+=unchecked((byte)(-(value&1)^((value>>1)-1)));
            }
        }
        return Raster(w,h,pixels,3,true,false,token);
    }

    private static (byte[] Body,string Ext) Glib2Pgx(byte[] b,CancellationToken token)
    {
        Need(b.Length>=32);
        int w=I(b,8),h=I(b,12),size=4*PixelCount(w,h);
        bool alpha=(U(b,16)&1)!=0;
        int pos=32;
        if((U(b,18)&0x1000)!=0)
        {
            Need(pos<=b.Length-16);
            Span<byte> sizeField=[b[pos+12],b[pos+9],b[pos+14],b[pos+11]];
            int metadata=I(sizeField,0);
            Need(metadata is >0 and <=16*1024*1024);
            pos+=16;
            GlibLzss(b,ref pos,metadata,token);
        }
        byte[] raw=GlibLzss(b,ref pos,size,token);
        return Raster(w,h,raw,4,false,alpha,token);
    }

    private static byte[] GlibLzss(byte[] source,ref int offset,int length,CancellationToken token)
    {
        byte[] ring=new byte[4096],output=new byte[length];
        int pos=offset, at=0, dict=0xfee;
        while(at<length)
        {
            token.ThrowIfCancellationRequested();
            int flags=Read();
            for(int mask=1;mask<=128 && at<length;mask<<=1)
            {
                if((flags&mask)!=0){Emit((byte)Read());continue;}
                int low=Read(),high=Read();
                int from=low+((high&0xf0)<<4),size=Math.Min(18-(high&15),length-at);
                for(int k=0;k<size;k++)Emit(ring[(from+k)&4095]);
            }
        }
        offset=pos;
        return output;
        int Read(){Need(pos<source.Length);return source[pos++];}
        void Emit(byte value){ring[dict++&4095]=value;output[at++]=value;}
    }

    private static readonly int[] ShortMaskSteps=[-1,-2,-4,-6,-8,-12,-16,-20];
    private static readonly int[] LongMaskSteps=[-20,-16,-12,-8,-6,-4,-2,-1,0,1,2,4,6,8,12,16];

    private static (byte[] Body,string Ext) SilkyMask(byte[] b,CancellationToken token)
    {
        int w=U(b,8),h=U(b,10),size=PixelCount(w,h);
        bool vertical=(b[12]&1)!=0;
        var output=new byte[size];
        var bits=new BurikoBits(b.AsSpan(14));
        int length=vertical?h:w,lines=vertical?w:h,step=vertical?-w:1;
        for(int i=0;i<lines;i++)
        {
            token.ThrowIfCancellationRequested();
            int pos=vertical?w*(h-1)+i:w*(h-1-i);
            for(int remaining=length;remaining>0;)
            {
                if(bits.Take(1)!=0)
                {
                    output[pos]=(byte)bits.Take(8);
                    pos+=step;remaining--;
                    continue;
                }
                int source;
                if(bits.Take(1)!=0)
                {
                    bool sharingLine=bits.Take(1)==0;
                    int delta=sharingLine?ShortMaskSteps[bits.Take(3)]:LongMaskSteps[bits.Take(4)];
                    source=vertical?pos-(sharingLine?0:1)-w*delta:pos+(sharingLine?0:w)+delta;
                }
                else
                {
                    int sections=bits.Take(1)!=0?2+bits.Take(1):4+bits.Take(2);
                    int delta=LongMaskSteps[bits.Take(4)];
                    source=vertical?pos-sections-w*delta:pos+sections*w+delta;
                }
                int count=Run(ref bits);
                Need(count<=remaining && (uint)source<(uint)size && (uint)(source+(count-1)*step)<(uint)size);
                remaining-=count;
                for(int n=0;n<count;n++)
                {
                    output[pos]=output[source];
                    pos+=step;source+=step;
                }
            }
        }
        return Gray(w,h,output,true,token);

        static int Run(ref BurikoBits bits)
        {
            if(bits.Take(1)!=0)return 2+bits.Take(1);
            if(bits.Take(1)!=0)return 4+bits.Take(2);
            if(bits.Take(1)!=0)return 8+bits.Take(3);
            if(bits.Take(1)!=0)return 16+bits.Take(6);
            if(bits.Take(1)!=0)return 80+bits.Take(8);
            return 336+bits.Take(10);
        }
    }
}
