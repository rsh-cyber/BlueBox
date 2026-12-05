using System.Numerics;
using System.Text;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static readonly Dictionary<string,byte[]> CrzKeys = new(StringComparer.Ordinal)
    {
        // Entries are the two format profiles present in the local reference catalog.
        ["(C)CROWD MissYou"]=Convert.FromBase64String("Af0QJBAZz8/f15t535F2Pf9C2CDfxuQREByk2d/R32D/QYTJ"),
        ["(C)CROWD Lovin you"]=Convert.FromBase64String("Af0QJBAZz8/f1yzy35E6cN9C2CDfxuQREByk2d/R32D/QYTJ"),
    };

    private static string? ConsoleAndVitaminCandidate(ReadOnlySpan<byte> head,string extension)
    {
        if(head.StartsWith("TIM2"u8))return "TIM2";
        if(head.StartsWith("GXT\0"u8) && I(head,4)==0x10000003)return "GXT";
        if(head.StartsWith("SBI\n"u8) && head[4]==1 && head[5]==0)return "SBI";
        if(head.StartsWith("MFC\n"u8) && I(head,4)==0x04010001)return "MFC";
        if(extension==".crz" && head.StartsWith("SZDD"u8))return "CRZ";
        return null;
    }

    private static (byte[] Body,string Ext) ReadTim2(byte[] input,CancellationToken token)
    {
        Need(input.Length>=64 && input.AsSpan().StartsWith("TIM2"u8));
        int width=U(input,36),height=U(input,38),count=PixelCount(width,height);
        int depth=input[35] switch {1=>2,2=>3,3=>4,5=>1,_=>0};
        int start=16+U(input,28);
        Need(depth!=0 && start>=64 && start<=input.Length && depth*count<=input.Length-start);
        var color=input.AsSpan(start,depth*count);
        if(depth==2)return Rgb16(width,height,color,false,token,false);
        var bgra=new byte[4*count];
        if(depth==1)
        {
            int colors=U(input,30),palette=start+count;
            Need(colors is >0 and <=256 && (colors%32)==0 && colors*4<=input.Length-palette);
            ReadOnlySpan<int> slots=[0,2,1,3];
            for(int i=0;i<count;i++)
            {
                if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                int k=color[i];
                Need(k<colors);
                int bank=(k&~31)+8*slots[(k>>3)&3]+(k&7);
                var pixel=bgra.AsSpan(4*i,4);
                ToBgra(input.AsSpan(palette+4*bank,4),pixel,true);
                pixel[3]=(byte)Math.Min(255,2*pixel[3]);
            }
        }
        else
        {
            for(int i=0;i<count;i++)
            {
                if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                var pixel=bgra.AsSpan(4*i,4);
                ToBgra(color.Slice(depth*i,depth),pixel,depth==4);
                if(depth==4)pixel[3]=(byte)Math.Min(255,2*pixel[3]);
            }
        }
        return Encode(width,height,bgra,token);
    }

    private static void ToBgra(ReadOnlySpan<byte> rgb,Span<byte> bgra,bool alpha)
    {
        bgra[0]=rgb[2];bgra[1]=rgb[1];bgra[2]=rgb[0];bgra[3]=alpha?rgb[3]:(byte)255;
    }

    private static (byte[] Body,string Ext) ReadGxt(byte[] input,CancellationToken token)
    {
        Need(input.Length>=64 && I(input,4)==0x10000003 && I(input,48)==0 &&
            I(input,52)==unchecked((int)0x87000000));
        int width=U(input,56),height=U(input,58),count=PixelCount(width,height);
        int columns=width/4,rows=height/4;
        Need((width&3)==0 && (height&3)==0 && BitOperations.IsPow2(columns) && BitOperations.IsPow2(rows));
        int offset=I(input,32),length=I(input,36),blocks=columns*rows;
        Need(offset>=64 && offset<=input.Length && length>=blocks*16 && length<=input.Length-offset);
        int side=Math.Min(columns,rows);
        int shift=2*BitOperations.Log2((uint)side);
        var ordered=new byte[blocks*16];
        for(int i=0;i<blocks;i++)
        {
            if((i&4095)==0)token.ThrowIfCancellationRequested();
            int x=MortonComponent(i>>1)&(side-1),y=MortonComponent(i)&(side-1);
            int square=i>>shift;
            if(columns>rows)x+=square*side;
            else y+=square*side;
            input.AsSpan(offset+16*i,16).CopyTo(ordered.AsSpan(16*(y*columns+x),16));
        }
        var pixels=new byte[4*count];
        DdsBlocks(ordered,width,height,5,pixels,token);
        return Encode(width,height,pixels,token);
    }

    private static int MortonComponent(int value)
    {
        int outValue=0;
        for(int bit=0;value!=0;bit++,value>>=2)outValue|=(value&1)<<bit;
        return outValue;
    }

    private static (byte[] Body,string Ext) ReadVitamin(byte[] input,string tag,CancellationToken token)
    {
        int sbi=0;
        if(tag=="MFC")
        {
            Need(input.Length>=56 && input.AsSpan().StartsWith("MFC\n"u8) && I(input,4)==0x04010001);
            sbi=I(input,12);
            Need(sbi>=24 && sbi<=input.Length-32);
        }
        var picture=ReadSbi(input.AsSpan(sbi),token);
        if(tag=="MFC")
        {
            int count=picture.Width*picture.Height;
            Need((count&1)==0);
            var alpha=ReadVitaminRuns(input.AsSpan(24,sbi-24),count/2,1,token);
            for(int i=0;i<count;i++)
            {
                if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                picture.Bgra[4*i+3]=(byte)(((alpha[i/2]>>(4*(i&1)))&15)*17);
            }
        }
        return (PgdPng.Encode(picture,token),".png");
    }

    private static PgdRaster ReadSbi(ReadOnlySpan<byte> input,CancellationToken token)
    {
        Need(input.Length>=32 && input.StartsWith("SBI\n"u8) && input[4]==1 && input[5]==0);
        int width=U(input,7),height=U(input,9),count=PixelCount(width,height),depth=input[6]/8;
        Need(input[6] is 8 or 16 or 24 or 32);
        bool palette=depth==1 && input[15]==0,compressed=input[16]!=0;
        int start=palette?800:32;
        int tight=width*depth,pitch=(tight+3)&~3;
        int end=compressed?I(input,11):checked(start+pitch*height);
        Need(end>=start && end<=input.Length);
        byte[]? unpacked=compressed?ReadVitaminRuns(input.Slice(start,end-start),count,depth,token):null;
        var source=unpacked!=null?unpacked.AsSpan():input.Slice(start,end-start);
        if(compressed)pitch=tight;
        var output=new byte[count*4];
        for(int y=0;y<height;y++)
        {
            token.ThrowIfCancellationRequested();
            var row=source.Slice((height-1-y)*pitch,tight);
            var pixels=output.AsSpan(y*width*4,width*4);
            for(int x=0;x<width;x++)
            {
                var dest=pixels.Slice(x*4,4);
                int pos=x*depth;
                switch(depth)
                {
                    case 1:
                        byte index=row[pos];
                        if(palette)ToBgra(input.Slice(32+3*index,3),dest,false);
                        else {dest[0]=dest[1]=dest[2]=index;dest[3]=255;}
                        break;
                    case 2:
                        int word=U(row,pos);
                        int b=word&31,g=(word>>5)&63,r=word>>11;
                        dest[0]=(byte)((b<<3)|(b>>2));dest[1]=(byte)((g<<2)|(g>>4));
                        dest[2]=(byte)((r<<3)|(r>>2));dest[3]=255;
                        break;
                    default:
                        row.Slice(pos,3).CopyTo(dest);
                        dest[3]=255;
                        break;
                }
            }
        }
        return new() {Width=width,Height=height,Bgra=output};
    }

    private static byte[] ReadVitaminRuns(ReadOnlySpan<byte> input,int pixels,int depth,CancellationToken token)
    {
        var output=new byte[pixels*depth];
        int p=0,written=0;
        while(p<input.Length)
        {
            token.ThrowIfCancellationRequested();
            int code=input[p++],count=code&127;
            int bytes=count*depth,take=(code&128)!=0?depth:bytes;
            Need(take<=input.Length-p && bytes<=output.Length-written);
            if((code&128)!=0)
            {
                var pixel=input.Slice(p,depth);
                for(int n=0;n<bytes;n+=depth)pixel.CopyTo(output.AsSpan(written+n,depth));
            }
            else input.Slice(p,bytes).CopyTo(output.AsSpan(written,bytes));
            p+=take;
            written+=bytes;
        }
        Need(written==output.Length);
        return output;
    }

    private static (byte[] Body,string Ext) ReadCrowdCrz(byte[] input,CancellationToken token)
    {
        Need(input.Length>14 && input.AsSpan().StartsWith("SZDD"u8));
        var data=LegacyCompression.Lzss(input.AsSpan(14),token,fill:32,ringStart:0xff0);
        int marker=data.AsSpan(0,Math.Min(64,data.Length)).IndexOf((byte)0);
        Need(marker>0);
        string title=Encoding.ASCII.GetString(data,0,marker);
        if(!CrzKeys.TryGetValue(title,out var key))
            throw new InvalidDataException("CRZ 的标题参数未登记。");
        int seed=marker+1,header=seed+16;
        Need(header+36<=data.Length);
        for(int n=0;n<36;n++)data[header+n]^=(byte)(key[n]^data[seed+(n&15)]);
        int width=I(data,header+4),height=I(data,header+16),count=PixelCount(width,height);
        int flags=I(data,header+24);
        long position=seed+52L+flags;
        Need(flags>=0 && position<=data.Length && count*2<=data.Length-position);
        return Rgb16(width,height,data.AsSpan((int)position,count*2),false,token,false);
    }
}
