using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? ClassicContainerImage(ReadOnlySpan<byte> bytes,string extension,long length)
    {
        if(bytes.StartsWith("FWEI"u8))return "FG/FWEI";
        if(bytes.StartsWith("LMG"u8) && bytes[3] is 1 or 2 or 3)return "LMG";
        if(bytes.StartsWith("SWG\0"u8) && length>=48)return "SWG";
        if(extension==".gdt" && bytes.Length>=30 && bytes[8] is 0 or 7 &&
            bytes[16..].StartsWith("BM"u8) && I(bytes,18)==length-16)return "GDT";
        if(TryEgnHeader(bytes,out int at,out _,out _) && bytes.Length>=at+3 &&
            (bytes[at]&0xc0)==0xc0 && bytes[(at+1)..].StartsWith("BM"u8))return "EGN";
        return null;
    }

    internal static (byte[] Body,string Ext) ReadFwei(byte[] input,string directory,string name,CancellationToken token,
        out int x,out int y)
    {
        Need(input.Length>5 && input.AsSpan().StartsWith("FWEI"u8));
        string side=Path.ChangeExtension(Path.Combine(directory,Path.GetFileName(name)),".fge");
        ProjectOrganizer.CheckPath(directory,side);
        if(!File.Exists(side))throw new InvalidDataException("缺少同名 FGE 图像头。");
        using var read=File.OpenRead(side);
        Need(read.Length==0x818);
        byte[] meta=new byte[0x818];
        read.ReadExactly(meta);
        int first=I(meta,0),secondAt=I(meta,0x404),second=I(meta,0x408);
        Need(first is >=0 and <=1024 && second is >=0 and <=1028 && secondAt>=first &&
            secondAt-first<=input.Length-5);
        var restored=new byte[checked(input.Length-5+first+second)];
        var source=input.AsSpan(5);
        int between=secondAt-first;
        meta.AsSpan(4,first).CopyTo(restored);
        source[..between].CopyTo(restored.AsSpan(first));
        meta.AsSpan(0x40c,second).CopyTo(restored.AsSpan(secondAt));
        source[between..].CopyTo(restored.AsSpan(secondAt+second));
        if(I(meta,0x810)!=0)restored=LegacyCompression.Inflate(restored,token);
        Need(restored.Length>=0x1b0 && restored.AsSpan().StartsWith("FWGI"u8));
        x=I(restored,12);
        y=I(restored,16);
        return StandardWrapper(restored,"FG/FWGI",token);
    }

    internal static (byte[] Body,string Ext) ReadGdt(byte[] input,out int x,out int y,out string? baseline)
    {
        Need(input.Length>=70 && input[8] is 0 or 7 && input.AsSpan(16).StartsWith("BM"u8));
        x=(short)U(input,0);
        y=(short)U(input,2);
        baseline=input[8]==7?DataJson.Japanese.GetString(input,9,7).Split('\0')[0].Trim():null;
        return (input[16..],".bmp");
    }

    internal static (byte[] Body,string Ext) ReadLmg(byte[] input,string originalName,CancellationToken token)
    {
        Need(input.Length>=12 && input.AsSpan().StartsWith("LMG"u8));
        int mode=input[3],w=I(input,4),h=I(input,8),count=PixelCount(w,h);
        byte key=0;
        foreach(char c in Path.GetFileName(originalName).ToLowerInvariant())key^=(byte)c;
        var data=input.AsSpan(12);
        for(int i=0;i<data.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            byte next=data[i];
            data[i]^=key;
            key=next;
        }
        if(mode==1)return Raster(w,h,data,3,false,false,token);
        if(mode==3)
        {
            Need(HgJpeg.Dimensions(data)==(w,h));
            return (data.ToArray(),".jpg");
        }
        Need(mode==2);
        var output=new byte[count*4];
        int pos=12,dest=0;
        while(pos<input.Length-1)
        {
            token.ThrowIfCancellationRequested();
            byte alpha=input[pos++];
            int size=LmgLength(input,ref pos,alpha is 0 or 255?2:1,count-dest);
            if(alpha==0){dest+=size;continue;}
            bool variable=alpha!=255;
            for(int i=0;i<size;i++)
            {
                if(variable && i>0)
                {
                    Need(pos<input.Length);
                    alpha=input[pos++];
                }
                Need(pos<=input.Length-3);
                input.AsSpan(pos,3).CopyTo(output.AsSpan(4*dest,3));
                output[4*dest+3]=alpha;
                pos+=3;
                dest++;
            }
        }
        Need(pos==input.Length || input[pos]==0);
        return Encode(w,h,output,token);
    }

    private static int LmgLength(byte[] input,ref int p,int bytes,int maximum)
    {
        int size=0;
        while(true)
        {
            Need(p<=input.Length-bytes);
            int part=bytes==1?input[p]:U(input,p);
            p+=bytes;
            size+=part!=0?part:bytes==1?255:65535;
            Need(size<=maximum);
            if(part!=0)return size;
        }
    }

    private static bool TryEgnHeader(ReadOnlySpan<byte> input,out int start,out int length,out int flag)
    {
        start=length=flag=0;
        if(input.Length<8)return false;
        int code=~I(input,0);
        flag=code&15;
        if((code&0x70)!=0)return false;
        bool compact=(code&128)!=0;
        start=compact?4:8;
        length=compact?BinaryPrimitives.ReverseEndianness(code)&0xffffff:BinaryPrimitives.ReadInt32BigEndian(input[4..]);
        return length is >=54 and <=0xffffff;
    }

    private static (byte[] Body,string Ext) ReadEgn(byte[] input,CancellationToken token)
    {
        Need(TryEgnHeader(input,out int p,out int length,out int flag));
        ReadOnlySpan<byte> shifts=[12,11,10,9,6,5,6,5,8,7,0,0,8,2,0,0];
        ReadOnlySpan<byte> biases=[3,3,3,3,3,3,2,2,4,4,64,16,4,1,0,0];
        int width=shifts[flag],mask=(1<<width)-1,dest=0;
        byte[] bytes=new byte[length];
        while(dest<length)
        {
            token.ThrowIfCancellationRequested();
            Need(p<input.Length);
            int flags=input[p++];
            for(int bit=128;bit!=0 && dest<length;bit>>=1)
            {
                if((flags&bit)!=0)
                {
                    Need(p<input.Length);
                    bytes[dest++]=input[p++];
                    continue;
                }
                Need(p<=input.Length-2);
                int word=BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(p));
                p+=2;
                int remaining=Math.Min(length-dest,Math.Max(1,biases[flag]+(word>>width)));
                int from=dest-(word&mask);
                for(int i=0;i<remaining;i++,dest++,from++)
                    bytes[dest]=from<0?(byte)0:bytes[from];
            }
        }
        Need(LegacyCompression.TpwBitmap(bytes));
        return (bytes,".bmp");
    }

    private static (byte[] Body,string Ext) ReadSwg(byte[] input,CancellationToken token)
    {
        Need(input.Length>=48 && input.AsSpan().StartsWith("SWG\0"u8));
        int width=U(input,32),height=U(input,34),count=PixelCount(width,height);
        int depth=input[40],data=checked(I(input,16)+16);
        int palette=I(input,20),channels=palette!=0?1:depth==2?4:3;
        Need(data>=48 && data<=input.Length);
        if(input[47]==0)
        {
            Need(count*channels<=input.Length-data);
            var bytes=input.AsSpan(data,count*channels);
            if(palette==0)return Raster(width,height,bytes,channels,true,channels==4,token);
            palette=checked(palette+16);
            Need(palette>=48 && palette<=input.Length-1024);
            return FromPalette(width,height,bytes,input.AsSpan(palette,1024),width,token);
        }

        Need(palette==0 && depth is 1 or 2 && data<=input.Length-2);
        int method=BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(data));
        if(method!=1)
        {
            Need(data<=input.Length-6 && input.AsSpan(data,channels).IndexOfAnyExcept((byte)0)<0);
            data+=4;
            method=BinaryPrimitives.ReadUInt16BigEndian(input.AsSpan(data));
        }
        data+=2;
        byte[] decoded=new byte[count*channels];
        if(method==0)
        {
            Need(decoded.Length<=input.Length-data);
            for(int c=0;c<channels;c++)
            {
                token.ThrowIfCancellationRequested();
                for(int i=0;i<count;i++)decoded[channels*i+c]=input[data+c*count+i];
            }
        }
        else
        {
            Need(method==1 && 2*height*channels<=input.Length-data);
            var rowSizes=input.AsSpan(data,2*height*channels);
            data+=rowSizes.Length;
            ReadOnlySpan<byte> order=[2,1,0,3];
            for(int c=0;c<channels;c++)
            {
                for(int row=0;row<height;row++)
                {
                    token.ThrowIfCancellationRequested();
                    int size=BinaryPrimitives.ReadUInt16BigEndian(rowSizes[(2*(c*height+row))..]);
                    Need(size>0 && size<=input.Length-data);
                    DecodeSwgRow(input.AsSpan(data,size),decoded,width,channels,(height-row-1)*width*channels+order[c]);
                    data+=size;
                }
            }
        }
        return Raster(width,height,decoded,channels,true,channels==4,token);
    }

    private static void DecodeSwgRow(ReadOnlySpan<byte> body,byte[] pixels,int width,int channels,int offset)
    {
        int p=0,written=0;
        while(p<body.Length)
        {
            int code=body[p++],count=code>=129?257-code:code+1;
            bool run=code>=129;
            Need(count<=width-written && (run?1:count)<=body.Length-p);
            for(int i=0;i<count;i++)
            {
                pixels[offset+channels*written++]=body[p];
                if(!run)p++;
            }
            if(run)p++;
        }
        Need(written==width);
    }
}
