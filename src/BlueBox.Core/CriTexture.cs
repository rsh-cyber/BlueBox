using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static bool LooksLikeXtx(ReadOnlySpan<byte> head,string extension,long size)
    {
        if(head.StartsWith("xtx\0"u8))return size>=32;
        if(extension!=".xtx" || head.Length<4)return false;
        int at=I(head,0);
        return at is >=4 and <4096 && at+32L<=size &&
            (at>head.Length-4 || head[at..].StartsWith("xtx\0"u8));
    }

    private static (byte[] Body,string Ext) ReadXtx(byte[] data,CancellationToken token)
    {
        var texture=data.AsSpan();
        Need(texture.Length>=32);
        int start=texture.StartsWith("xtx\0"u8)?0:I(texture,0);
        Need(start is >=0 and <4096 && start<=texture.Length-32);
        var h=texture.Slice(start,32);
        Need(h.StartsWith("xtx\0"u8));
        int format=h[4],width=BigInt(h[16..]),height=BigInt(h[20..]);
        int stride=BigInt(h[8..]),rows=BigInt(h[12..]);
        int displaySize=PixelCount(width,height);
        Need(format<=2 && stride>=width && rows>=height);
        var body=texture[(start+32)..];
        byte[] pixels=new byte[displaySize*4];
        if(format==2)
        {
            Need((stride&3)==0 && (rows&3)==0);
            int columns=(width+3)/4,lines=(height+3)/4;
            stride/=4;
            rows/=4;
            int count=checked(stride*rows);
            Need(count<=body.Length/16);
            byte[] blocks=new byte[checked(16*columns*lines)];
            for(int i=0;i<count;i++)
            {
                if((i&0xfff)==0)token.ThrowIfCancellationRequested();
                var (x,y)=XboxCoordinates(i,stride,16);
                if(x>=columns || y>=lines)continue;
                var output=blocks.AsSpan(16*(y*columns+x),16);
                var block=body.Slice(16*i,16);
                for(int j=0;j<16;j+=2)
                {
                    output[j]=block[j+1];
                    output[j+1]=block[j];
                }
            }
            DdsBlocks(blocks,width,height,5,pixels,token);
        }
        else
        {
            int unit=format==0?4:2,count=checked(stride*rows);
            Need(count<=body.Length/unit);
            for(int i=0;i<count;i++)
            {
                if((i&0xfff)==0)token.ThrowIfCancellationRequested();
                var (x,y)=XboxCoordinates(i,stride,unit);
                if(x>=width || y>=height)continue;
                var output=pixels.AsSpan(4*(y*width+x),4);
                var pixel=body.Slice(i*unit,unit);
                if(format==0)
                {
                    output[0]=pixel[3];
                    output[1]=pixel[2];
                    output[2]=pixel[1];
                    output[3]=pixel[0];
                }
                else Color565(BinaryPrimitives.ReadUInt16BigEndian(pixel),output,false);
            }
        }
        return Encode(width,height,pixels,token);
    }

    private static int BigInt(ReadOnlySpan<byte> source)=>BinaryPrimitives.ReadInt32BigEndian(source);

    private static (int X,int Y) XboxCoordinates(int index,int stride,int unit)
    {
        int shift=BitOperations.TrailingZeroCount((uint)unit);
        int address=index<<shift;
        int bank=(address&63)+((address>>2)&448)+((address>>3)&0x1ffffe00);
        int macro=bank>>(shift+7);
        int tileColumns=(stride+31)/32;
        int tileX=(((address>>6)&255)+((bank>>(shift+5))&254))&3;
        int tileY=((address>>10)&2)+((bank>>(shift+6))&1);
        int oddX=(bank>>1)^((bank^(bank>>1))&15);
        int microX=(oddX&((unit<<3)-1))>>shift;
        int microBase=(bank&((unit<<6)-1)&~31)+((((address&63)+((address>>2)&192))&15)<<1);
        int microY=((bank>>4)&1)+((microBase>>(shift+3))&~1);
        return (32*(macro%tileColumns)+8*tileX+microX,32*(macro/tileColumns)+8*tileY+microY);
    }
}
