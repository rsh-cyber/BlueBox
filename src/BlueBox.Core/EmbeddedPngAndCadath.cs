using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static readonly byte[] PngMagic=[137,80,78,71,13,10,26,10];
    private static readonly byte[] PngEnd=[0,0,0,0,73,69,78,68,174,66,96,130];

    private static string? ImagePlaneCandidate(ReadOnlySpan<byte> bytes,string extension)
    {
        if(bytes.StartsWith("CGF\x1a"u8) && bytes[4] is >=1 and <=3)return "CGF/CADATH";
        if(bytes.StartsWith("CWDP"u8) || bytes.StartsWith("AMNP"u8))return "CWP";
        if(extension==".bip" && I(bytes,0) is 5 or 10)return "BIP";
        return null;
    }

    private static (byte[] Body,string Ext) ReadCadathCgf(byte[] source,CancellationToken token)
    {
        Need(source.Length>=14 && source.AsSpan().StartsWith("CGF\x1a"u8));
        int method=source[4],depth=source[5]/8,width=U(source,6),height=U(source,8);
        Need(method is >=1 and <=3 && source[5] is 24 or 32);
        int pixels=PixelCount(width,height),p=10;
        byte[] output=new byte[pixels*4],plane=new byte[pixels];
        for(int channel=0;channel<depth;channel++)
        {
            token.ThrowIfCancellationRequested();
            Need(p<=source.Length-4);
            int length=I(source,p);
            p+=4;
            Need(length>=4 && length<=source.Length-p);
            var block=source.AsSpan(p,length);
            p+=length;
            if(method==2)UnpackCadathPlane(block,plane,token);
            else
            {
                if(method==1)LegacyCompression.ApplyCadathWords(block,token);
                plane=LegacyCompression.Inflate(block[4..],token,pixels);
                if(method==3)
                {
                    byte last=0;
                    for(int i=0;i<plane.Length;i++)
                    {
                        if((i&65535)==0)token.ThrowIfCancellationRequested();
                        last^=plane[i];
                        plane[i]=last;
                    }
                }
            }
            for(int i=0;i<plane.Length;i++)output[4*i+channel]=plane[i];
        }
        if(depth==3)
            for(int i=3;i<output.Length;i+=4)output[i]=255;
        return Encode(width,height,output,token);
    }

    private static void UnpackCadathPlane(ReadOnlySpan<byte> input,byte[] output,CancellationToken token)
    {
        int expected=I(input,0),p=4,written=0;
        Need(expected>=0 && expected<=output.Length);
        byte previous=0;
        while(written<expected)
        {
            token.ThrowIfCancellationRequested();
            Need(p<input.Length);
            byte value=input[p++];
            output[written++]=value;
            if(value==previous)
            {
                Need(p<input.Length);
                int count=input[p++];
                Need(count<=expected-written);
                output.AsSpan(written,count).Fill(value);
                written+=count;
            }
            previous=value;
        }
    }

    private static (byte[] Body,string Ext) ReadCrowdCwp(byte[] input,CancellationToken token)
    {
        Need(input.Length>=26 && input[^1]==0);
        byte[] png=new byte[checked(input.Length+27)];
        PngMagic.CopyTo(png,0);
        BinaryPrimitives.WriteUInt32BigEndian(png.AsSpan(8),13);
        "IHDR"u8.CopyTo(png.AsSpan(12));
        input.AsSpan(4,21).CopyTo(png.AsSpan(16));
        "IDAT"u8.CopyTo(png.AsSpan(37));
        input.AsSpan(25,input.Length-26).CopyTo(png.AsSpan(41));
        PngEnd.CopyTo(png,png.Length-PngEnd.Length);
        var raster=WrappedPictures.DecodePngPixels(png,token);
        for(int i=0;i<raster.Bgra.Length;i+=4)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            (raster.Bgra[i],raster.Bgra[i+2])=(raster.Bgra[i+2],raster.Bgra[i]);
            raster.Bgra[i+3]=255;
        }
        return (PgdPng.Encode(raster,token),".png");
    }

    private static (byte[] Body,string Ext) ReadBip(byte[] input,CancellationToken token)
    {
        Need(input.Length>=20 && I(input,0) is 5 or 10);
        int mainSize=4*I(input,0),index=I(input,4);
        Need(mainSize<=input.Length && index>=mainSize && index<=input.Length-12);
        long bodyAt=8L+(uint)I(input,mainSize-4);
        int tiles=U(input,index),width=U(input,index+8),height=U(input,index+10);
        Need(tiles is >0 and <=32767 && U(input,index+2)==0 && bodyAt<=input.Length &&
            index+12+28L*tiles<=bodyAt && width>0 && height>0);
        var layout=new (int X,int Y,int At)[tiles];
        for(int i=0;i<tiles;i++)
        {
            token.ThrowIfCancellationRequested();
            var row=input.AsSpan(index+12+28*i,28);
            int x=U(row,8),y=U(row,10),w=U(row,12),h=U(row,14);
            long at=bodyAt+(uint)I(row,24);
            Need(w>0 && h>0 && at<=input.Length-0x7c);
            width=Math.Max(width,x+w);
            height=Math.Max(height,y+h);
            layout[i]=(x,y,(int)at);
        }
        var pixels=new byte[4*PixelCount(width,height)];
        foreach(var tile in layout)
        {
            token.ThrowIfCancellationRequested();
            var header=input.AsSpan(tile.At,0x7c);
            Need(header.StartsWith("PNGFILE2"u8));
            int size=I(header,0x18);
            Need(size>0x7c && size<=input.Length-tile.At);
            var img=WrappedPictures.DecodePngPixels(input.AsSpan(tile.At+0x7c,size-0x7c).ToArray(),token);
            long x=tile.X+(long)I(header,0x6c),y=tile.Y+(long)I(header,0x70);
            Need(x>=0 && y>=0 && x+img.Width<=width && y+img.Height<=height);
            bool alpha=I(header,0x68)!=0;
            for(int row=0;row<img.Height;row++)
            {
                token.ThrowIfCancellationRequested();
                var src=img.Bgra.AsSpan(row*img.Width*4,img.Width*4);
                var dst=pixels.AsSpan(4*((int)(y+row)*width+(int)x),src.Length);
                for(int p=0;p<src.Length;p+=4)
                {
                    dst[p]=src[p+2];dst[p+1]=src[p+1];dst[p+2]=src[p];
                    dst[p+3]=alpha?(byte)Math.Min(255,src[p+3]*255/128):(byte)255;
                }
            }
        }
        return Encode(width,height,pixels,token);
    }
}
