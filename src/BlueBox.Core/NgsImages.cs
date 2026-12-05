using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    internal static (byte[] Body,string Ext) ReadNpfImage(byte[] body,CancellationToken token)
    {
        int size=checked((int)BitOperations.RotateLeft(~unchecked((uint)I(body,4)),16));
        Need(size is >=40 and <=MaxBytes);
        byte[] data=ExpandNpfImage(body.AsSpan(8),size,token);
        int header=I(data,0),w=I(data,4),h=I(data,8),depth=U(data,14);
        int count=PixelCount(w,h);
        Need(header>=40 && header<=data.Length && depth is 8 or 24 or 32);
        if(depth!=8)
        {
            int bytes=depth/8;
            Need(count*bytes<=data.Length-header);
            return Raster(w,h,data.AsSpan(header,count*bytes),bytes,false,false,token);
        }
        int colors=I(data,32);
        if(colors==0)colors=256;
        Need(colors is >=1 and <=256 && count+4*colors<=data.Length-header);
        return FromPalette(w,h,data.AsSpan(header+4*colors,count),data.AsSpan(header,4*colors),w,token,false);
    }

    private static byte[] ExpandNpfImage(ReadOnlySpan<byte> data,int size,CancellationToken token)
    {
        const int first=259,limit=0x88cf;
        var input=new ArchiveLittleBits(data);
        var parents=new ushort[limit];
        var values=new byte[limit];
        var pending=new byte[limit];
        byte[] result=new byte[size];
        int next=first,width=9,at=0;
        int previous=input.Take(width);
        Need(previous<256);
        int lead=previous;
        result[at++]=(byte)lead;
        while(at<size)
        {
            if((at&4095)==0)token.ThrowIfCancellationRequested();
            int code=input.Take(width);
            if(code==257)
            {
                Need(width<16);
                width++;
                continue;
            }
            if(code==258)
            {
                width=9;
                next=first;
                previous=input.Take(width);
                Need(previous<256);
                lead=previous;
                result[at++]=(byte)lead;
                continue;
            }
            Need(code!=256 && code<=next && next<limit);
            int count=0;
            int symbol=code;
            if(code==next)
            {
                pending[count++]=(byte)lead;
                symbol=previous;
            }
            while(symbol>=first)
            {
                Need(symbol<next && count<pending.Length && count<size-at);
                pending[count++]=values[symbol];
                symbol=parents[symbol];
            }
            Need(symbol<256 && count<size-at);
            result[at++]=(byte)symbol;
            for(int i=count-1;i>=0;i--)result[at++]=pending[i];
            parents[next]=(ushort)previous;
            values[next++]=(byte)symbol;
            previous=code;
            lead=symbol;
        }
        return result;
    }
}
