using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    internal static (byte[] Body,string Ext) ReadFncMcg(byte[] data,CancellationToken token,out int x,out int y)
    {
        Need(data.Length>=64 && data.AsSpan().StartsWith("MCG "u8));
        var version=data.AsSpan(4,4);
        bool planar=version.SequenceEqual("2.00"u8);
        Need(planar || version.SequenceEqual("1.00"u8) || version.SequenceEqual("1.01"u8));
        int start=I(data,16),end=I(data,56),w=I(data,28),h=I(data,32),bits=I(data,36),channels=I(data,52);
        if(end==0)end=data.Length;
        int count=PixelCount(w,h);
        Need(start>=64 && end>start && end<=data.Length && bits is 8 or 16 or 24 && channels is >=0 and <=4);
        Need(!planar || bits==24);
        x=I(data,20);
        y=I(data,24);
        int extra=bits==8?1024:channels*4;
        Need(end-start>extra);
        var ancillary=data.AsSpan(start,extra);
        var packed=data.AsSpan(start+extra,end-start-extra);
        if(planar)
            return Raster(w,h,DecodeFncPlanes(packed,w,h,token),3,false,false,token);

        int pitch=(w*(bits/8)+3)&~3,size=pitch*h;
        bool use565=bits==16 && channels==3 && I(ancillary,4)==0x7e0;
        byte[] raw=DecodeFncClassic(packed,size,token);
        return bits switch {
            8=>FromPalette(w,h,raw,ancillary,pitch,token,false),
            16=>Rgb16(w,h,raw,false,token,use565,pitch),
            _=>Raster(w,h,raw,3,false,false,token,pitch),
        };
    }

    private static byte[] DecodeFncClassic(ReadOnlySpan<byte> packed,int expected,CancellationToken token)
    {
        int length=FncClassicLength(packed,expected,null,token);
        if(length>0)
            return LegacyCompression.Lzss(packed[..length],token,expected,positionThenLength:true);

        Need(packed.Length<=512*1024 && expected<=1024*1024);
        int match=0,consumed=0;
        for(var key=1;key<=255;key++)
        {
            int n=FncClassicLength(packed,expected,(byte)key,token);
            if(n==0)continue;
            if(match!=0)throw new InvalidDataException("MCG 的压缩长度符合多个参数，需核对同作方案");
            match=key;
            consumed=n;
        }
        if(match==0)throw new InvalidDataException("MCG 的压缩长度未能核对");
        byte[] body=packed[..consumed].ToArray();
        LegacyArchives.ApplyFncMask(body.AsSpan(0,packed.Length-1),(byte)match,token);
        return LegacyCompression.Lzss(body,token,expected,positionThenLength:true);
    }

    private static int FncClassicLength(ReadOnlySpan<byte> packed,int expected,byte? key,CancellationToken token)
    {
        if(LegacyArchives.FncLzShape(packed,expected,key,token,1))return packed.Length;
        return LegacyArchives.FncLzShape(packed[..^1],expected,key,token)?packed.Length-1:0;
    }

    private static byte[] DecodeFncPlanes(ReadOnlySpan<byte> source,int w,int h,CancellationToken token)
    {
        int count=w*h,limit=source.Length<=512*1024 && count<=256*1024?256:1;
        byte[][]? match=null;
        for(int key=0;key<limit;key++)
        {
            var planes=TryFncPlanes(source,count,(byte)key,token);
            if(planes==null)continue;
            if(match!=null)throw new InvalidDataException("MCG 三通道存在多个可用参数，需核对同作方案");
            match=planes;
        }
        if(match==null)throw new InvalidDataException("MCG 三通道压缩数据未能完整核对");
        byte[] raster=new byte[3*count];
        for(int i=0;i<count;i++)
        {
            raster[3*i]=match[1][i];
            raster[3*i+1]=match[0][i];
            raster[3*i+2]=match[2][i];
        }
        int pitch=3*w;
        for(int y=0;y<h-1;y++)
        {
            token.ThrowIfCancellationRequested();
            int row=y*pitch;
            for(int i=row;i<row+pitch-3;i++)
            {
                int a=raster[i],below=raster[i+pitch],right=raster[i+3];
                int dx=Math.Abs(right-a),dy=Math.Abs(below-a),diagonal=Math.Abs(right+below-2*a);
                int prediction=diagonal>=dx && dy>=dx?below:diagonal<dy?a:right;
                raster[i+pitch+3]=unchecked((byte)(raster[i+pitch+3]+prediction+128));
            }
        }
        for(int i=0;i<raster.Length;i+=3)
        {
            int db=unchecked((sbyte)(raster[i]-128)),dr=unchecked((sbyte)(raster[i+2]-128));
            int g=raster[i+1]-((db+dr)>>2);
            raster[i]=unchecked((byte)(g+db));
            raster[i+1]=unchecked((byte)g);
            raster[i+2]=unchecked((byte)(g+dr));
        }
        return raster;
    }

    private static byte[][]? TryFncPlanes(ReadOnlySpan<byte> source,int count,byte key,CancellationToken token)
    {
        try
        {
            int at=0;
            var channels=new byte[3][];
            for(int i=0;i<3;i++)
                channels[i]=LegacyArchives.ExpandFncRange(source,ref at,count,key,token);
            return at==source.Length?channels:null;
        }
        catch(InvalidDataException) { return null; }
    }

    internal static (byte[] Body,string Ext) ReadAlicePms(byte[] file,CancellationToken token,out int x,out int y)
    {
        Need(file.Length>=48 && I(file,0) is 0x014d50 or 0x024d50);
        int w=I(file,24),h=I(file,28),data=I(file,32),second=I(file,36);
        int count=PixelCount(w,h);
        Need(data>=48 && data<file.Length && (second==0 || second>=48 && second<file.Length && data!=second));
        x=I(file,16);
        y=I(file,20);
        int end=second>data?second:file.Length;
        var color=new PmsBytes(file.AsSpan(data,end-data));
        if(file[6]==8)
        {
            Need(second>=48 && second<=file.Length-768 && (second>=data || second+768<=data));
            byte[] palette=new byte[1024];
            for(int i=0;i<256;i++)
            {
                palette[i*4]=file[second+i*3+2];
                palette[i*4+1]=file[second+i*3+1];
                palette[i*4+2]=file[second+i*3];
            }
            var pixels=ReadPms8(ref color,w,count,token);
            return FromPalette(w,h,pixels,palette,w,token,false);
        }

        Need(file[6]==16);
        var rgb=ReadPms16(ref color,w,count,token);
        if(second==0)return Rgb16(w,h,MemoryMarshal.AsBytes(rgb.AsSpan()),false,token);
        int alphaEnd=second<data?data:file.Length;
        var alphaSource=new PmsBytes(file.AsSpan(second,alphaEnd-second));
        var alpha=ReadPms8(ref alphaSource,w,count,token);
        return Rgb16(w,h,MemoryMarshal.AsBytes(rgb.AsSpan()),false,token,alpha:alpha);
    }

    private static byte[] ReadPms8(ref PmsBytes input,int w,int length,CancellationToken token)
    {
        var pixels=new byte[length];
        for(int row=0;row<length;row+=w)
        {
            token.ThrowIfCancellationRequested();
            int end=row+w;
            for(int p=row;p<end;)
            {
                int code=input.Byte(),n=1;
                if(code<248) pixels[p]=(byte)code;
                else if(code<=251) pixels[p]=input.Byte();
                else
                {
                    n=input.Byte()+3;
                    if(code==252)n*=2;
                    else if(code==253)n++;
                    Need(n<=end-p);
                    var run=pixels.AsSpan(p,n);
                    if(code>=254)
                    {
                        int from=p-w*(256-code);
                        Need(from>=0);
                        pixels.AsSpan(from,n).CopyTo(run);
                    }
                    else
                    {
                        byte left=input.Byte(),right=code==252?input.Byte():left;
                        for(int i=0;i<n;i++)run[i]=(i&1)==0?left:right;
                    }
                }
                p+=n;
            }
        }
        return pixels;
    }

    private static ushort[] ReadPms16(ref PmsBytes input,int w,int length,CancellationToken token)
    {
        var pixels=new ushort[length];
        for(int row=0;row<length;row+=w)
        {
            token.ThrowIfCancellationRequested();
            int end=row+w;
            for(int p=row;p<end;)
            {
                int code=input.Byte(),n=1;
                if(code<248) pixels[p]=(ushort)(code|input.Byte()<<8);
                else if(code==248) pixels[p]=input.Word();
                else if(code is 250 or 251)
                {
                    int from=p-w+(code==250?1:-1);
                    Need(from>=0 && from<p);
                    pixels[p]=pixels[from];
                }
                else
                {
                    n=input.Byte()+1;
                    if(code==252)n=2*(n+1);
                    else if(code>=253)n+=code==253?2:1;
                    Need(n<=end-p);
                    if(code==249)
                    {
                        int upper=input.Byte();
                        int high=(upper&0xe0)<<8 | (upper&0x18)<<6 | (upper&7)<<2;
                        for(int i=0;i<n;i++)
                        {
                            int lower=input.Byte();
                            int low=(lower&0xc0)<<5 | (lower&0x3c)<<3 | lower&3;
                            pixels[p+i]=(ushort)(high|low);
                        }
                    }
                    else if(code>=254)
                    {
                        int from=p-w*(256-code);
                        Need(from>=0);
                        pixels.AsSpan(from,n).CopyTo(pixels.AsSpan(p,n));
                    }
                    else
                    {
                        ushort left=input.Word(),right=code==252?input.Word():left;
                        for(int i=0;i<n;i++)pixels[p+i]=(i&1)==0?left:right;
                    }
                }
                p+=n;
            }
        }
        return pixels;
    }

    private ref struct PmsBytes(ReadOnlySpan<byte> bytes)
    {
        private readonly ReadOnlySpan<byte> _bytes=bytes;
        private int _offset;

        internal byte Byte()
        {
            Need(_offset<_bytes.Length);
            return _bytes[_offset++];
        }

        internal ushort Word()
        {
            Need(_offset<=_bytes.Length-2);
            ushort value=BinaryPrimitives.ReadUInt16LittleEndian(_bytes[_offset..]);
            _offset+=2;
            return value;
        }
    }

    private static bool SoftpalPicHeader(ReadOnlySpan<byte> data,long length)
    {
        if(data.Length<10 || U(data,0) is not (1 or 3 or 4))return false;
        int w=U(data,2),h=U(data,4),cols=data[6],rows=data[7];
        return w>0 && h>0 && (w+7)/8==cols && (h+7)/8==rows && 8L+cols*rows<=length;
    }

    private static (byte[] Body,string Ext) ReadSoftpalPic(byte[] file,CancellationToken token)
    {
        Need(SoftpalPicHeader(file,file.Length));
        int depth=U(file,0),w=U(file,2),h=U(file,4),cols=file[6],rows=file[7];
        int at=8+rows*cols;
        var pixels=new byte[PixelCount(w,h)*depth];
        ReadOnlySpan<byte> channelOrder=depth==4?[3,0,1,2]:[0,1,2];
        Span<byte> block=stackalloc byte[64];
        Span<byte> start=stackalloc byte[4];
        for(int by=0;by<rows;by++)
        {
            token.ThrowIfCancellationRequested();
            int top=(rows-by)*8-1;
            for(int bx=0;bx<cols;bx++)
            {
                int flags=file[8+(rows-1-by)*cols+bx];
                if(flags==128 && depth!=4)continue;
                bool solid=depth==1 && flags==129;
                if(!solid)
                {
                    Need(depth!=1 || flags<=3);
                    Need(at<=file.Length-depth);
                    file.AsSpan(at,depth).CopyTo(start);
                    at+=depth;
                }
                for(int c=0;c<depth;c++)
                {
                    if(solid)block.Fill(255);
                    else
                    {
                        int mode=(flags>>(2*c))&3,n=16*(mode+1);
                        Need(at<=file.Length-n);
                        SoftpalDeltas(file.AsSpan(at,n),mode,block);
                        at+=n;
                        RestoreSoftpalBlock(block,start[c]);
                    }
                    int col=bx*8;
                    for(int y=0;y<8;y++)
                    {
                        int destY=top-y;
                        if(destY>=h)continue;
                        int dst=(destY*w+col)*depth+channelOrder[c];
                        for(int x=0;x<8 && col+x<w;x++)
                            pixels[dst+x*depth]=block[y*8+x];
                    }
                }
            }
        }
        Need(at==file.Length);
        return depth==1?Gray(w,h,pixels,false,token):Raster(w,h,pixels,depth,false,depth==4,token);
    }

    private static void SoftpalDeltas(ReadOnlySpan<byte> source,int mode,Span<byte> pixels)
    {
        if(mode==3)
        {
            source.CopyTo(pixels);
            return;
        }
        if(mode==2)
        {
            for(int i=0,p=0;i<source.Length;i+=3,p+=4)
            {
                int a=source[i],b=source[i+1],c=source[i+2];
                pixels[p]=unchecked((byte)SignedBits(a&63,6));
                pixels[p+1]=unchecked((byte)SignedBits(b&63,6));
                pixels[p+2]=unchecked((byte)SignedBits(c&63,6));
                pixels[p+3]=unchecked((byte)SignedBits((a>>6)<<4 | (b>>6)<<2 | c>>6,6));
            }
            return;
        }
        int bits=2*(mode+1),mask=(1<<bits)-1,at=0;
        foreach(byte b in source)
            for(int step=8-bits;step>=0;step-=bits)
                pixels[at++]=unchecked((byte)SignedBits((b>>step)&mask,bits));
    }

    private static void RestoreSoftpalBlock(Span<byte> block,byte start)
    {
        // Coordinates in each quadrant increase away from the image block center.
        ReadOnlySpan<byte> parent=[0,0,1,2, 0,0,5,6, 4,5,5,10, 8,9,10,5];
        for(int quadrant=0;quadrant<4;quadrant++)
        {
            int sx=(quadrant&1)==0?-1:1,sy=quadrant<2?-8:8;
            int origin=(sx<0?3:4)+(sy<0?24:32);
            block[origin]+=start;
            for(int i=1;i<16;i++)
            {
                int j=parent[i],dest=origin+(i%4)*sx+(i/4)*sy;
                int prev=origin+(j%4)*sx+(j/4)*sy;
                block[dest]+=block[prev];
            }
        }
    }
}
