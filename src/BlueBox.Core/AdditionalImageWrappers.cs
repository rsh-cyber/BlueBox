namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadAlphaSfg(byte[] data,CancellationToken token)
    {
        int mode=U(data,0),w=U(data,2),h=U(data,4),size=PixelCount(w,h);
        Need(mode is 1 or 4 && data.Length==8+mode*size+(mode==1?1024:0));
        if(mode==4)return Raster(w,h,data.AsSpan(8),4,false,true,token);
        var color=data.AsSpan(8,1024);
        var indexes=data.AsSpan(1032);
        byte[] pixels=new byte[size*4];
        for(int i=0;i<size;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            color.Slice(4*indexes[i],4).CopyTo(pixels.AsSpan(4*i));
        }
        return Encode(w,h,pixels,token);
    }

    private static (byte[] Body,string Ext) ReadKogadoLpg(byte[] data,CancellationToken token)
    {
        Need(data.Length>=1052 && I(data,0)==1);
        int depth=I(data,4),w=I(data,16),h=I(data,20),size=PixelCount(w,h);
        Need(depth is 24 or 32);
        var palette=data.AsSpan(28,1024);
        var body=data.AsSpan(1052);
        if(depth==24)
        {
            Need(body.Length>=size);
            return FromPalette(w,h,body[..size],palette,w,token);
        }
        Need(body.Length>=2*size);
        byte[] pixels=new byte[4*size];
        for(int i=0;i<size;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            palette.Slice(4*body[2*i],3).CopyTo(pixels.AsSpan(4*i));
            pixels[4*i+3]=body[2*i+1];
        }
        return Raster(w,h,pixels,4,true,true,token);
    }

    private static (byte[] Body,string Ext) ReadPrimeThp(byte[] data,CancellationToken token)
    {
        Need(data.Length>772);
        int width=U(data,0),size=PixelCount(width,width),stride=(width+3)&~3;
        Need(width<=0x4000);
        Span<byte> palette=stackalloc byte[1024];
        for(int i=0;i<256;i++)data.AsSpan(4+3*i,3).CopyTo(palette.Slice(4*i,3));
        byte[] pixels=new byte[checked(stride*width)];
        int pos=772;
        for(int at=0;at<size;)
        {
            token.ThrowIfCancellationRequested();
            Need(pos<data.Length);
            byte value=data[pos++];
            int count=1;
            if(pos<data.Length && data[pos]==value)
            {
                Need(pos<data.Length-1);
                count=1+data[pos+1];
                pos+=2;
            }
            Need(count<=pixels.Length-at);
            pixels.AsSpan(at,count).Fill(value);
            at+=count;
        }
        return FromPalette(width,width,pixels,palette,stride,token);
    }

    internal static string? LsgPalettePath(string directory,string file)
    {
        var same=Path.Combine(directory,Path.GetFileNameWithoutExtension(file)+".pal");
        if(File.Exists(same))return same;
        var common=Path.Combine(directory,"base.pal");
        return File.Exists(common)?common:null;
    }

    internal static (byte[] Body,string Ext) ReadKogadoLsg(byte[] data,string? directory,string file,CancellationToken token)
    {
        Need(data.Length>=20);
        int size=I(data,4),bpp=I(data,8),w=I(data,12),h=I(data,16),pixels=PixelCount(w,h);
        Need(bpp is 8 or 24 && size>=pixels*(bpp/8) && size<=data.Length-20);
        var raw=data.AsSpan(20,pixels*(bpp/8));
        if(bpp==24)return Raster(w,h,raw,3,false,false,token);
        if(directory==null || LsgPalettePath(directory,file) is not {} path)return Gray(w,h,raw,false,token);
        var descriptor=new FileInfo(path);
        Need((descriptor.Attributes&FileAttributes.ReparsePoint)==0 && descriptor.Length is >=768 and <=772);
        byte[] colors=File.ReadAllBytes(path);
        Span<byte> palette=stackalloc byte[1024];
        for(int i=0;i<256;i++)
        {
            palette[4*i]=colors[3*i+2];
            palette[4*i+1]=colors[3*i+1];
            palette[4*i+2]=colors[3*i];
        }
        return FromPalette(w,h,raw,palette,w,token,false);
    }

    private static (byte[] Body,string Ext) ReadCompressedDds(byte[] data,CancellationToken token)
    {
        Need(data.Length>14);
        byte[] inner=LegacyCompression.Lzss(data.AsSpan(14),token,fill:32,ringStart:0xff0);
        Need(inner.Length>4+128 && inner.AsSpan(4).StartsWith("DDS "u8));
        return DdsTexture(inner[4..],token);
    }

    private static (byte[] Body,string Ext) ReadCompressedXtx(byte[] data,CancellationToken token)
    {
        long length=(uint)I(data,0);
        Need(length is >32 and <=0x5000000);
        return ReadXtx(LegacyCompression.Lzss(data.AsSpan(4),token,(int)length),token);
    }

    private static (byte[] Body,string Ext) ReadIceBitmap(byte[] data,CancellationToken token)
    {
        byte[] image=LegacyCompression.Tpw(data,token);
        Need(LegacyCompression.TpwBitmap(image));
        return (image,".bmp");
    }

    private sealed record UranBitmap(int Offset,int Stored,int Width,int Height);

    private static UranBitmap? UranBitmapAt(ReadOnlySpan<byte> data,long length)
    {
        if(data.Length<18)return null;
        int stored=I(data,0),nameBytes=U(data,8),position=16+nameBytes;
        if(stored<=1 || nameBytes is <5 or >256 || position+9>data.Length)return null;
        var name=data.Slice(10,nameBytes);
        int end=name.IndexOf((byte)0);
        if(end>=0)name=name[..end];
        if(name.Length<5 || name[^4]!='.' || (name[^3]|32)!='b' || (name[^2]|32)!='m' || (name[^1]|32)!='p')return null;
        int header=U(data,position-2),w=I(data,position+1),h=I(data,position+5);
        int offset=position+header;
        if(header is <9 or >64 || length-offset-stored is not (0 or 4) || w<=0 || h<=0 || (long)w*h>MaxPixels)return null;
        return new(offset,stored,w,h);
    }

    private static (byte[] Body,string Ext) ReadUranBitmap(byte[] data,CancellationToken token)
    {
        var header=UranBitmapAt(data,data.Length);
        Need(header!=null && header.Offset<data.Length);
        int mode=data[header!.Offset]-10;
        Need(mode is 1 or 2);
        if(data.Length-header.Offset-header.Stored==4)Need(I(data,data.Length-4)==0);
        byte[] payload=data.AsSpan(header.Offset+1,header.Stored-1).ToArray();
        for(int i=0;i<payload.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            payload[i]=unchecked((byte)(payload[i]-10));
        }
        byte[] image=mode==2?LegacyCompression.Inflate(payload,token):payload;
        Need(LegacyCompression.TpwBitmap(image) && I(image,18)==header.Width &&
            Math.Abs((long)I(image,22))==header.Height);
        return (image,".bmp");
    }
}
