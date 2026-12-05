using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadValkyriaMal(byte[] data,CancellationToken token)
    {
        int w=U(data,10),h=U(data,12),size=PixelCount(w,h);
        byte[] pixels=new byte[size+15];
        int at=14,pos=0;
        while(pos<size)
        {
            token.ThrowIfCancellationRequested();
            int run=ReadWord();
            bool literal=(run&0x8000)!=0;
            run&=0x7fff;
            Need(run<=pixels.Length-pos && at<data.Length);
            if(literal)
            {
                Need(run<=data.Length-at);
                data.AsSpan(at,run).CopyTo(pixels.AsSpan(pos));
                at+=run;
            }
            else pixels.AsSpan(pos,run).Fill(data[at++]);
            pos+=run;
        }
        return Gray(w,h,pixels.AsSpan(0,size),false,token);

        int ReadWord()
        {
            Need(at<=data.Length-2);
            int value=U(data,at);at+=2;
            return value;
        }
    }

    private static (byte[] Body,string Ext) ReadWm2(byte[] data,CancellationToken token)
    {
        int w=I(data,4),h=I(data,8),size=PixelCount(w,h);
        int start=checked(12+16*h);
        Need(start<=data.Length);
        byte[] pixels=new byte[size];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            var entry=data.AsSpan(12+16*y,16);
            if(I(entry,0)==0)continue;
            int x=I(entry,4),count=I(entry,8),offset=I(entry,12);
            Need(x>=0 && count>=0 && x<=w-count && offset>=0 && offset<=data.Length-start-count);
            data.AsSpan(start+offset,count).CopyTo(pixels.AsSpan(y*w+x));
        }
        return Gray(w,h,pixels,false,token);
    }

    private static (byte[] Body,string Ext) ReadMeguAlp(byte[] data,CancellationToken token)
    {
        Need(data.Length>=21 && data[4]==0);
        int w=I(data,5),h=I(data,9),size=PixelCount(w,h);
        Need(I(data,17)==size);
        byte[] pixels=new byte[size];
        int pos=21;
        for(int at=0;at<size;)
        {
            token.ThrowIfCancellationRequested();
            Need(pos<data.Length);
            byte ctrl=data[pos++];
            byte value=unchecked((byte)((ctrl&127)*255/64));
            int count=1;
            if((ctrl&128)!=0)
            {
                Need(pos<=data.Length-2);
                count=U(data,pos);
                pos+=2;
            }
            Need(count<=size-at);
            pixels.AsSpan(at,count).Fill(value);
            at+=count;
        }
        return Gray(w,h,pixels,false,token);
    }

    private static (byte[] Body,string Ext) ReadHdlHot(byte[] data,CancellationToken token)
    {
        Need(data.Length>=32 && (data[7]&0x21)==0x21);
        int w=U(data,12),h=U(data,14),size=PixelCount(w,h);
        byte[] pixels=new byte[2*size];
        int pos=32;
        for(int at=0;at<size;)
        {
            token.ThrowIfCancellationRequested();
            Need(pos<=data.Length-2);
            int code=U(data,pos);pos+=2;
            int count=1;
            if((code&0x8000)!=0)
            {
                Need(pos<data.Length);
                count=data[pos++];
                code&=0x7fff;
            }
            Need(count<=size-at);
            for(int i=0;i<count;i++,at++)
                BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(2*at),(ushort)code);
        }
        return Rgb16(w,h,pixels,false,token,false);
    }

    private static (byte[] Body,string Ext) ReadHarvestUnh(byte[] data,CancellationToken token)
    {
        Need(data.Length>=68 && I(data,4)==1);
        int w=I(data,16),h=I(data,20),size=PixelCount(w,h);
        byte[] pixels=new byte[2*size];
        ushort[] window=new ushort[4096];
        for(int src=68,produced=0;produced<size;)
        {
            token.ThrowIfCancellationRequested();
            Need(src<data.Length);
            int flags=data[src++];
            for(int bit=0;bit<8 && produced<size;bit++)
            {
                Need(src<=data.Length-2);
                int word=U(data,src);src+=2;
                bool linked=(flags&(1<<bit))!=0;
                int count=linked?2+(word&15):1;
                int from=word>>4;
                Need(count<=size-produced);
                for(int n=0;n<count;n++,produced++)
                {
                    ushort value=linked?window[from++&4095]:(ushort)word;
                    window[produced&4095]=value;
                    BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(2*produced),value);
                }
            }
        }
        return Rgb16(w,h,pixels,false,token);
    }

    private static (byte[] Body,string Ext) ReadHillIma(byte[] data,CancellationToken token)
    {
        Need(data.Length>=16 && I(data,0)==0);
        int w=I(data,8),h=I(data,12),size=PixelCount(w,h),raw=I(data,4);
        int alpha=checked(8+raw);
        Need(raw>=8+3L*size && alpha<=data.Length-size);
        byte[] pixels=new byte[size*4];
        for(int i=0;i<size;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            data.AsSpan(16+3*i,3).CopyTo(pixels.AsSpan(4*i));
            pixels[4*i+3]=unchecked((byte)~data[alpha+i]);
        }
        return Raster(w,h,pixels,4,true,true,token);
    }
}
