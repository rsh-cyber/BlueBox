namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadRiddleGcp(byte[] b,CancellationToken token)
    {
        int size=I(b,4),stored=I(b,8);
        Need(size is >=54 and <=MaxBytes && stored>0 && stored<=b.Length-12);
        var output=new byte[size];
        var history=new byte[2048];
        int ring=0x7ef,dst=0;
        history.AsSpan(0,ring).Fill(32);
        var bits=new BurikoBits(b.AsSpan(12,stored));
        while(dst<size)
        {
            if((dst&0xffff)==0)token.ThrowIfCancellationRequested();
            if(bits.Take(1)!=0)
            {
                byte value=(byte)bits.Take(8);
                history[ring++&2047]=output[dst++]=value;
                continue;
            }
            int from=bits.Take(11),n=Math.Min(bits.Take(4)+2,size-dst);
            while(n-->0)history[ring++&2047]=output[dst++]=history[from++&2047];
        }
        Need(output.AsSpan().StartsWith("BM"u8));
        int w=I(output,18),h=I(output,22);
        if(w>0 && h>0 && (w&3)!=0 && U(output,28)==24 && size==54+3L*w*h)
            return Raster(w,h,output.AsSpan(54),3,true,false,token);
        return (output,".bmp");
    }

    private static (byte[] Body,string Ext) ReadAcmePmg(byte[] b,CancellationToken token)
    {
        int blocks=I(b,0),w=blocks*4,h=I(b,4),count=PixelCount(w,h);
        byte[] pixels=new byte[count*3];
        var control=new byte[blocks];
        ReadOnlySpan<int> rows=[0,0,0,0,1,1,2,2,2,4,4,4,8,8,8,16];
        ReadOnlySpan<int> columns=[0,2,4,8,0,2,0,2,4,0,2,4,0,2,4,0];
        int at=0,bitPosition=0;
        for(int lane=0;lane<3;lane++)
        {
            Need(at<=b.Length-20 && I(b,at)==blocks);
            int bits=I(b,at+8),codes=I(b,at+12),data=I(b,at+16),head=at+20;
            Need(bits>0 && codes>bits && data>0 && codes<=b.Length-head && data<=b.Length-head-codes);
            int mode=head+bits,words=head+codes,end=words+data;
            bitPosition&=7;
            int dst=0;
            Array.Clear(control);
            for(int y=0;y<h;y++)
            {
                token.ThrowIfCancellationRequested();
                for(int x=0;x<blocks;x++)
                {
                    Need(bitPosition<8L*bits);
                    bool update=(b[head+bitPosition/8]&(128>>(bitPosition&7)))!=0;
                    bitPosition++;
                    if(update)
                    {
                        Need(mode<head+codes);
                        control[x]^=b[mode++];
                    }
                    for(int nibble=4;nibble>=0;nibble-=4)
                    {
                        int cmd=(control[x]>>nibble)&15;
                        int target=dst*3+lane;
                        if(cmd==0)
                        {
                            Need(words<=end-2);
                            pixels[target]=b[words++];
                            pixels[target+3]=b[words++];
                        }
                        else
                        {
                            int distance=rows[cmd]*w+columns[cmd];
                            Need(distance>=2 && distance<=dst);
                            pixels[target]=pixels[target-3*distance];
                            pixels[target+3]=pixels[target+3-3*distance];
                        }
                        dst+=2;
                    }
                }
            }
            at=end;
        }
        return Raster(w,h,pixels,3,false,false,token);
    }
}
