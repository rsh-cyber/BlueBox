using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    internal static byte[] EncodeBgra(int width,int height,byte[] pixels,CancellationToken token)=>
        Raster(width,height,pixels,4,false,true,token).Body;

    internal static bool GrooverPcgHeader(ReadOnlySpan<byte> input,long length)
    {
        if(input.Length<24 || !input.StartsWith("NCMP"u8) && !input.StartsWith("RCB\0"u8))return false;
        int width=I(input,8),height=I(input,12),bytes=I(input,16);
        return width>0 && height>0 && (long)width*height<=MaxPixels && (long)width*height*3==bytes &&
            length>=24 && (input[0]=='N'?bytes<=length-24:I(input,20)>0 && length>=28);
    }

    internal static (byte[] Body,string Ext) ReadGrooverPcg(byte[] input,CancellationToken token)
    {
        Need(GrooverPcgHeader(input,input.Length));
        int width=I(input,8),height=I(input,12),bytes=I(input,16);
        if(input[0]=='N')return Raster(width,height,input.AsSpan(24,bytes),3,false,false,token);
        int records=I(input,20),at=24,dest=0;
        byte[] pixels=new byte[bytes];
        for(int i=0;i<records && dest<bytes;i++)
        {
            token.ThrowIfCancellationRequested();
            Need(at<=input.Length-4);
            int count=input[at+3];
            Need(3*count<=bytes-dest);
            var color=input.AsSpan(at,3);
            for(int n=0;n<count;n++,dest+=3)color.CopyTo(pixels.AsSpan(dest,3));
            at+=4;
        }
        Need(dest==bytes);
        return Raster(width,height,pixels,3,false,false,token);
    }

    internal static byte[] ReadSplushFlkSwg(byte[] input,CancellationToken token)
    {
        Need(input.Length>=48);
        int width=U(input,32),height=U(input,34),count=PixelCount(width,height);
        int at=checked(I(input,16)+16),stride=4*width;
        Need(at>=48 && at<=input.Length-2);
        byte[] pixels=new byte[4*count];
        for(int plane=3;plane>=0;plane--)
        {
            int type=Take();
            if(type==0)
            {
                Need(count<=input.Length-at);
                for(int y=height-1;y>=0;y--)
                {
                    token.ThrowIfCancellationRequested();
                    for(int x=0;x<width;x++)pixels[y*stride+x*4+plane]=input[at++];
                }
                continue;
            }
            Need(type==1 && 2*height<=input.Length-at);
            var lengths=input.AsSpan(at,2*height);
            at+=lengths.Length;
            for(int y=0;y<height;y++)
            {
                token.ThrowIfCancellationRequested();
                int size=BinaryPrimitives.ReadUInt16BigEndian(lengths[(2*y)..]);
                Need(size>0 && size<=input.Length-at);
                DecodeSwgRow(input.AsSpan(at,size),pixels,width,4,y*stride+plane);
                at+=size;
            }
        }
        return EncodeBgra(width,height,pixels,token);

        int Take()
        {
            Need(at<=input.Length-2);
            int value=BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(at));
            at+=2;
            return value;
        }
    }

    internal static byte[] ReadKoeiPalette(byte[] data,int w,int h,CancellationToken token)
    {
        int count=PixelCount(w,h);
        Need(data.Length>=1024+count);
        return FromPalette(w,h,data.AsSpan(1024,count),data.AsSpan(0,1024),w,token).Body;
    }

    internal static byte[] ReadWeaponBgr555(byte[] data,int width,int height,CancellationToken token)
    {
        Need(data.Length==2*PixelCount(width,height));
        for(int i=0;i<data.Length;i+=2)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            int a=data[i],b=data[i+1];
            data[i]=(byte)((a&224)|(b>>2));
            data[i+1]=(byte)((a<<2)|(b&3));
        }
        return Rgb16(width,height,data,false,token,false).Body;
    }
}
