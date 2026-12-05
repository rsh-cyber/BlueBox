using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) DdsTexture(byte[] data,CancellationToken token)
    {
        Need(data.Length>=128 && I(data,4)>=124 && I(data,76)==32);
        int w=I(data,16),h=I(data,12),count=PixelCount(w,h);
        int start=checked(4+I(data,4));
        Need(start<=data.Length);
        int flags=I(data,80);
        byte[] pixels=new byte[count*4];
        if((flags&4)!=0)
        {
            int mode=I(data,84) switch {0x31545844=>1,0x33545844=>3,0x35545844=>5,_=>0};
            Need(mode!=0);
            DdsBlocks(data.AsSpan(start),w,h,mode,pixels,token);
        }
        else
        {
            int bits=I(data,88),unit=(bits+7)/8;
            Need(bits is 8 or 16 or 24 or 32 && (flags&0x40)!=0);
            uint red=(uint)I(data,92),green=(uint)I(data,96),blue=(uint)I(data,100),alpha=(uint)I(data,104);
            if((flags&1)==0)alpha=0;
            uint mask=red|green|blue|alpha;
            Need(red!=0 && green!=0 && blue!=0 && (blue&green)==0 && ((blue|green)&red)==0 &&
                ((red|blue|green)&alpha)==0 && (bits==32 || mask<(1u<<bits)));
            int tight=w*unit,pitch=(I(data,8)&8)!=0?I(data,20):tight;
            Need(pitch>=tight && (long)pitch*h<=data.Length-start);
            for(int y=0;y<h;y++)
            {
                token.ThrowIfCancellationRequested();
                var row=data.AsSpan(start+y*pitch,tight);
                for(int x=0;x<w;x++)
                {
                    uint word=0;
                    for(int b=0;b<unit;b++)word|=(uint)row[x*unit+b]<<(b*8);
                    int i=4*(y*w+x);
                    pixels[i]=(byte)(((ulong)(word&blue)*255)/blue);
                    pixels[i+1]=(byte)(((ulong)(word&green)*255)/green);
                    pixels[i+2]=(byte)(((ulong)(word&red)*255)/red);
                    pixels[i+3]=alpha==0?(byte)255:(byte)(((ulong)(word&alpha)*255)/alpha);
                }
            }
        }
        return Encode(w,h,pixels,token);
    }

    internal static void DdsBlocks(ReadOnlySpan<byte> data,int w,int h,int mode,byte[] pixels,CancellationToken token)
    {
        int size=mode==1?8:16;
        Need((long)((w+3)/4)*((h+3)/4)*size<=data.Length);
        Span<byte> colors=stackalloc byte[16];
        Span<byte> alpha=stackalloc byte[8];
        for(int y=0,at=0;y<h;y+=4)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x+=4,at+=size)
            {
                var block=data.Slice(at,size);
                var colorData=block[(size-8)..];
                int c0=U(colorData,0),c1=U(colorData,2);
                Color565(c0,colors,mode==5);Color565(c1,colors[4..],mode==5);
                bool punchThrough=mode==1 && c0<=c1;
                for(int i=0;i<4;i++)
                {
                    int a=colors[i],b=colors[4+i];
                    colors[8+i]=(byte)(punchThrough?(a+b)/2:(2*a+b)/3);
                    colors[12+i]=punchThrough?(byte)0:(byte)((a+2*b)/3);
                }
                uint selection=(uint)I(colorData,4);
                ulong alphaBits=mode==1?0:BinaryPrimitives.ReadUInt64LittleEndian(block);
                if(mode==5)
                {
                    alpha[0]=block[0];alpha[1]=block[1];
                    int steps=alpha[0]>alpha[1]?7:5;
                    for(int a=1;a<steps;a++)
                        alpha[a+1]=(byte)(((steps-a)*alpha[0]+a*alpha[1])/steps);
                    if(steps==5){alpha[6]=0;alpha[7]=255;}
                    alphaBits>>=16;
                }
                for(int dy=0;dy<4 && y+dy<h;dy++)
                for(int dx=0;dx<4 && x+dx<w;dx++)
                {
                    int i=4*dy+dx,slot=(int)((selection>>(2*i))&3)*4;
                    var output=pixels.AsSpan(4*((y+dy)*w+x+dx),4);
                    colors.Slice(slot,4).CopyTo(output);
                    if(mode==3)output[3]=(byte)(((alphaBits>>(4*i))&15)*17);
                    else if(mode==5)output[3]=alpha[(int)((alphaBits>>(3*i))&7)];
                }
            }
        }
    }

    private static void Color565(int value,Span<byte> color,bool rounded)
    {
        int b=value&31,g=(value>>5)&63,r=value>>11;
        color[0]=(byte)(rounded?Scale(b,32):(b<<3)|(b>>2));
        color[1]=(byte)(rounded?Scale(g,64):(g<<2)|(g>>4));
        color[2]=(byte)(rounded?Scale(r,32):(r<<3)|(r>>2));
        color[3]=255;
        static int Scale(int value,int levels)
        {
            int biased=255*value+levels/2;
            return (biased+biased/levels)/levels;
        }
    }

    private static (byte[] Body,string Ext) AzSysPlanes(byte[] data,string tag,CancellationToken token)
    {
        bool typ=tag=="CPB/TYP1";
        Need(data.Length>=(typ?14:32));
        int depth=typ?data[4]:data[5],version=typ?0:U(data,6);
        Need((typ && depth==8 || depth is 24 or 32) && version<=1);
        int shape=typ?6:version==0?8:12;
        int w=U(data,shape),h=U(data,shape+2),n=PixelCount(w,h);

        if(typ)
        {
            int packed=I(data,10),paletteBytes=depth==8?1024:0;
            if(packed>0 && 14L+packed+paletteBytes==data.Length)
            {
                byte[] raw=LegacyCompression.Inflate(data.AsSpan(14+paletteBytes),token,depth==8?n:4*n);
                return depth==8?AzIndexed(w,h,raw,data.AsSpan(14,paletteBytes),token):
                    Raster(w,h,raw,4,false,depth==32,token);
            }
            if(depth==8)
            {
                paletteBytes=data[5]!=0?1024:0;
                Need(data.Length>34+paletteBytes);
                byte[] indexes=LegacyCompression.Inflate(data.AsSpan(34+paletteBytes),token,n);
                return paletteBytes==0?Gray(w,h,indexes,false,token):
                    AzIndexed(w,h,indexes,data.AsSpan(30,paletteBytes),token);
            }
        }
        int position=typ?30:32,lengthAt=typ?14:16;
        Need(data.Length>=position);
        ReadOnlySpan<int> order=typ?[3,2,1,0]:version==1?[0,3,1,2]:[0,1,2,3];
        ReadOnlySpan<int> components=typ || version==1?[3,0,1,2]:[2,1,0,3];
        byte[] channels=new byte[4*n];
        bool segmented=!typ && version==0 && data[4]==3;
        for(int i=0;i<4;i++)
        {
            token.ThrowIfCancellationRequested();
            int length=I(data,lengthAt+4*order[i]);
            if(length==0)continue;
            Need(length>=5 && position<=data.Length-length);
            byte[] plane=segmented?AzSegments(data.AsSpan(position,length),n,token):
                LegacyCompression.Inflate(data.AsSpan(position+4,length-4),token,n);
            int output=components[i];
            for(int p=0;p<plane.Length;p++)
            {
                if((p&0xffff)==0)token.ThrowIfCancellationRequested();
                channels[4*p+output]=plane[p];
            }
            position+=length;
        }
        Need(position==data.Length);
        return Raster(w,h,channels,4,false,depth==32,token);
    }

    private static (byte[] Body,string Ext) AzIndexed(int w,int h,byte[] data,ReadOnlySpan<byte> palette,CancellationToken token)
    {
        byte[] pixels=new byte[data.Length*4];
        for(int i=0;i<data.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            palette.Slice(4*data[i],3).CopyTo(pixels.AsSpan(4*i));
            pixels[4*i+3]=255;
        }
        return Encode(w,h,pixels,token);
    }

    private static byte[] AzSegments(ReadOnlySpan<byte> data,int limit,CancellationToken token)
    {
        Need(data.Length>=20);
        int copy=checked(20+I(data,4)),literal=checked(copy+I(data,8)),total=I(data,16);
        Need(copy>=20 && literal>=copy && literal<=data.Length && total>=0 && total<=limit);
        int cEnd=literal,bEnd=copy,at=20,bit=128,dst=0;
        byte[] output=new byte[total];
        while(dst<total)
        {
            token.ThrowIfCancellationRequested();
            Need(at<bEnd);
            if((data[at]&bit)!=0)
            {
                Need(copy<=cEnd-2);
                int entry=U(data,copy);copy+=2;
                int len=3+(entry>>13),distance=(entry&8191)+1;
                Need(distance<=dst && len<=total-dst);
                for(int i=0;i<len;i++)
                {
                    output[dst]=output[dst-distance];
                    dst++;
                }
            }
            else
            {
                Need(literal<data.Length);
                int len=data[literal++]+1;
                Need(len<=total-dst && literal<=data.Length-len);
                data.Slice(literal,len).CopyTo(output.AsSpan(dst));
                literal+=len;dst+=len;
            }
            bit>>=1;
            if(bit==0){at++;bit=128;}
        }
        return output;
    }
}
