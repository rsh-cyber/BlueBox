using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadDacDgc(byte[] data,CancellationToken token)
    {
        Need(data.Length>=12 && data.AsSpan().StartsWith("DGC\0"u8));
        int w=U(data,8),h=U(data,10),count=PixelCount(w,h),flags=I(data,4);
        Need(w<=32767 && h<=32767);
        int channels=(flags&0x4000000)!=0?4:3;
        int maximum=(flags&0x2000000)!=0?flags&0xffffff:0;
        Need((flags&0x2000000)==0 || maximum>0);
        var bytes=new RasterFormatReader(data.AsSpan(12));
        var colors=new byte[count*channels];
        int y=0;
        while(y<h)
        {
            int last=h;
            ReadOnlySpan<byte> palette=default;
            if(maximum>0)
            {
                int n=1+(maximum>256?bytes.Word():bytes.Byte());
                Need(n<=maximum);
                palette=bytes.Take(3*n);
                if(maximum>256)last=bytes.Word();
                Need(last>y && last<=h);
            }
            for(;y<last;y++)
                ReadDgcLine(ref bytes,colors,w,y,channels,0,palette,token);
        }
        if(channels==4)
            for(y=0;y<h;y++)
                ReadDgcLine(ref bytes,colors,w,y,channels,3,default,token);
        Need(bytes.Remaining==0);
        return Raster(w,h,colors,channels,false,channels==4,token);
    }

    private static void ReadDgcLine(ref RasterFormatReader bytes,Span<byte> pixels,int w,int y,int pitch,
        int plane,ReadOnlySpan<byte> palette,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int step=plane==3?1:3,start=(w*y)*pitch+plane;
        int line=unchecked((short)bytes.Word());
        if(line<0)
        {
            Need(y+line>=0);
            for(int x=0,from=start+line*w*pitch,to=start;x<w;x++,from+=pitch,to+=pitch)
                pixels.Slice(from,step).CopyTo(pixels[to..]);
            return;
        }

        if(line==0)
        {
            bool wide=palette.Length>768;
            for(int x=0;x<w;x++)
                ReadDgcPixel(ref bytes,palette,wide,pixels.Slice(start+x*pitch,step));
            return;
        }

        var code=new RasterFormatReader(bytes.Take(line));
        int done=0;
        while(code.Remaining>0)
        {
            int count,distance=0;
            bool narrow=plane==3 || palette.Length is >0 and <=768;
            bool repeat=false,wide=false;
            if(narrow)
            {
                int n=code.Byte();
                if(n!=0)
                {
                    count=n;
                    repeat=true;
                }
                else
                {
                    int op=code.Byte();
                    if(op<128)count=op+2;
                    else
                    {
                        int back=unchecked((short)((op<<8)|code.Byte()));
                        count=(back&63)+4;
                        distance=back>>6;
                    }
                }
            }
            else
            {
                int command=unchecked((short)code.Word());
                if(command<0)
                {
                    count=(command&63)+(palette.IsEmpty?1:2);
                    distance=command>>6;
                }
                else
                {
                    count=command&8191;
                    repeat=(command&16384)!=0;
                    wide=(command&8192)==0;
                }
            }
            Need(count>0 && count<=w-done);
            int destination=start+done*pitch;
            if(distance!=0)
            {
                int prior=destination+distance*pitch;
                Need(prior>=0);
                for(int i=0;i<count;i++,destination+=pitch,prior+=pitch)
                    pixels.Slice(prior,step).CopyTo(pixels[destination..]);
            }
            else if(repeat)
            {
                ReadDgcPixel(ref code,palette,wide,pixels.Slice(destination,step));
                for(int i=1;i<count;i++)pixels.Slice(destination,step).CopyTo(pixels[(destination+i*pitch)..]);
            }
            else
            {
                for(int i=0;i<count;i++,destination+=pitch)
                    ReadDgcPixel(ref code,palette,wide,pixels.Slice(destination,step));
            }
            done+=count;
        }
        Need(done==w);
    }

    private static void ReadDgcPixel(ref RasterFormatReader input,ReadOnlySpan<byte> palette,bool wide,Span<byte> pixel)
    {
        if(palette.IsEmpty)input.Take(pixel.Length).CopyTo(pixel);
        else
        {
            int index=3*(wide?input.Word():input.Byte());
            Need(index<=palette.Length-3);
            palette.Slice(index,3).CopyTo(pixel);
        }
    }

    internal static (byte[] Body,string Ext) ReadBishopGsa(byte[] data,CancellationToken token,out int x,out int y)
    {
        Need(data.Length>216 && I(data,0)==0x4d428e8c);
        int type=I(data,192),w=I(data,196),h=I(data,200);
        _=PixelCount(w,h);
        x=I(data,204);
        y=I(data,208);
        Need(type is 3 or 4 or 131 or 132);
        int depth=(type&127)==3?3:4,pitch=(w*depth+3)&~3;
        Need(((w+1)&~1)*depth<=pitch);
        var raster=new byte[pitch*((h+1)&~1)];
        var input=new PdtLsb(data.AsSpan(216));
        if(depth==4)GsaPlane(ref input,raster,w,h,pitch,depth,3,token);
        for(int i=0;i<3;i++)GsaPlane(ref input,raster,w,h,pitch,depth,i,token);
        if((type&128)!=0)
            for(int row=0;row<h;row++)
            {
                token.ThrowIfCancellationRequested();
                for(int col=0,at=pitch*row;col<w;col++,at+=depth)
                {
                    raster[at]<<=3;
                    raster[at+1]<<=2;
                    raster[at+2]<<=2;
                }
            }
        return Raster(w,h,raster.AsSpan(0,pitch*h),depth,true,depth==4,token,pitch);
    }

    private static void GsaPlane(ref PdtLsb input,Span<byte> raster,int w,int h,int pitch,int depth,int plane,CancellationToken token)
    {
        for(int y=0;y<h;y+=2)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x+=2)
            {
                int op=GsaNumber(ref input,3);
                int stride=op==4?2*pitch:2*depth;
                int bits=op<=4?op:op+1;
                int adjustment=op switch {2=>-1,3=>-3,4=>-7,_=>0};
                Need(op>=5 || (op==4?y>=2:x>=2));
                int pos=y*pitch+x*depth+plane;
                for(int sy=0;sy<2;sy++)
                for(int sx=0;sx<2;sx++)
                {
                    int at=pos+sy*pitch+sx*depth;
                    int prior=op<5?raster[at-stride]:0;
                    raster[at]=unchecked((byte)(GsaNumber(ref input,bits)+prior+adjustment));
                }
            }
        }
    }

    private static int GsaNumber(ref PdtLsb input,int bits)
    {
        int val=0;
        for(int i=0;i<bits;i++)val|=input.Next()<<i;
        return val;
    }

    private static (byte[] Body,string Ext) ReadKtoolCgd(byte[] data,CancellationToken token)
    {
        Need(data.Length>=24 && data.AsSpan().StartsWith("ktool210"u8) && I(data,8)==1);
        int at=I(data,16)&int.MaxValue;
        Need(at>=24 && at<=data.Length-24);
        int size=I(data,at),mode=U(data,at+8),header=U(data,at+10),id=I(data,at+12);
        int w=U(data,at+16),h=U(data,at+18),depth=U(data,at+20);
        Need(header>=16 && id is 0x973768 or 0xb29ea4 && depth is 24 or 32 &&
            size==PixelCount(w,h)*(depth/8) && header<=data.Length-at-16);
        return ReadSpielRaster(data.AsSpan(at+16+header),w,h,depth,mode,token,rgb:depth==24);
    }

    private static (byte[] Body,string Ext) ReadLiddellBpa(byte[] data,CancellationToken token)
    {
        Need(data.Length>17 && data.AsSpan().StartsWith("-BPA-"u8));
        int w=U(data,6),h=U(data,8),colors=U(data,10),pal=U(data,12),start=U(data,14);
        _=PixelCount(w,h);
        int padded=(w+3)&~3,depth=pal==0?data[16]:1,pitch=padded*depth;
        Need(start>=17 && start<data.Length && depth is 1 or 3 or 4 && pitch==((w*depth+3)&~3));
        var palette=new byte[4*colors];
        if(depth==1)
        {
            Need(colors is >0 and <=256 && pal>=17 && pal<=start-3*colors);
            for(int i=0;i<colors;i++)
            {
                palette[4*i]=data[pal+3*i+2];
                palette[4*i+1]=data[pal+3*i+1];
                palette[4*i+2]=data[pal+3*i];
            }
        }

        var input=new RasterFormatReader(data.AsSpan(start));
        var raster=new byte[pitch*h];
        Span<byte> previous=stackalloc byte[6];
        previous.Clear();
        for(int c=0;c<depth;c++)
        {
            previous[0]=previous[4]=previous[5]=0;
            ReadBpaPlane(ref input,raster,previous,padded,h,depth,c,token);
            if(depth>1 && (c+1<depth || input.Remaining>0))input.Byte();
        }
        Need(input.Remaining==0);
        if(depth==1)return FromPalette(w,h,raster,palette,pitch,token,false);
        return Raster(w,h,raster,depth,false,depth==4,token,pitch);
    }

    private static void ReadBpaPlane(ref RasterFormatReader input,Span<byte> raster,scoped Span<byte> recent,int w,int h,int depth,int plane,CancellationToken token)
    {
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int remaining=w,at=(y*w)*depth+plane,op=0,words=0;
            while(remaining>0)
            {
                if(words==0){op=input.Byte();words=4;}
                int n=Math.Min(remaining,16),mode=op>>6;
                if(mode==0)
                {
                    for(int i=0;i<n;i++,at+=depth)raster[at]=input.Byte();
                }
                else if(mode==1)
                {
                    byte value=input.Byte();
                    n=input.Byte();
                    Need(n>0 && n<=remaining);
                    for(int i=0;i<n;i++,at+=depth)raster[at]=value;
                    int entry=recent[..5].IndexOf(value);
                    RememberBpa(recent,value,entry<0?5:entry);
                }
                else if(mode==2)
                {
                    int mask=input.Word();
                    byte value=input.Byte();
                    for(int i=0;i<n;i++,at+=depth)raster[at]=(mask&(0x8000>>i))!=0?value:input.Byte();
                    int entry=recent[..5].IndexOf(value);
                    RememberBpa(recent,value,entry<0?5:entry);
                }
                else
                {
                    int buffered=0,left=0;
                    for(int i=0;i<n;i++,at+=depth)
                    {
                        int entry=0;
                        byte value;
                        if(BpaBits(ref input,ref buffered,ref left,1)==0)value=recent[0];
                        else if(BpaBits(ref input,ref buffered,ref left,1)==0)
                        {
                            entry=1;
                            value=recent[entry];
                        }
                        else if(BpaBits(ref input,ref buffered,ref left,1)==0)
                        {
                            entry=2+BpaBits(ref input,ref buffered,ref left,2);
                            value=recent[entry];
                        }
                        else
                        {
                            entry=5;
                            value=(byte)BpaBits(ref input,ref buffered,ref left,8);
                        }
                        RememberBpa(recent,value,entry);
                        raster[at]=value;
                    }
                    input.Byte();
                }
                remaining-=n;
                words--;
                op=(op<<2)&255;
            }
        }
    }

    private static void RememberBpa(Span<byte> recent,byte value,int index)
    {
        for(int i=index;i>0;i--)recent[i]=recent[i-1];
        recent[0]=value;
    }

    private static int BpaBits(ref RasterFormatReader source,ref int held,ref int left,int count)
    {
        int value=0;
        for(int i=0;i<count;i++)
        {
            if(left==0){held=source.Byte();left=8;}
            value=value*2+((held>>--left)&1);
        }
        return value;
    }

    private ref struct RasterFormatReader(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _bytes=bytes;
        private int _offset;

        internal int Remaining=>_bytes.Length-_offset;
        internal ReadOnlySpan<byte> Take(int count)
        {
            Need(count>=0 && count<=Remaining);
            var value=_bytes.Slice(_offset,count);
            _offset+=count;
            return value;
        }
        internal byte Byte()=>Take(1)[0];
        internal int Word()=>BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    }
}
