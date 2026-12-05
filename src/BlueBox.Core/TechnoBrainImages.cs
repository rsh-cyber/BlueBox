namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    internal readonly record struct IpfPrefix(long StartFrame,bool Bitmap,byte[]? Palette);
    internal readonly record struct IpfGeometry(int W,int H,int X,int Y,int Length,bool Packed);

    private static byte[] ReadFrameBytes(Stream input,long offset,int size)
    {
        Need(offset>=0 && size is >=0 and <=MaxBytes && offset<=input.Length-size);
        byte[] data=new byte[size];
        input.Position=offset;
        input.ReadExactly(data);
        return data;
    }

    internal static IpfPrefix ReadIpfPrefix(Stream input,bool animated)
    {
        byte[] head=ReadFrameBytes(input,0,44);
        Need(head.AsSpan().StartsWith("RIFF"u8) &&
            head.AsSpan(8).StartsWith(animated?"IPQ fmt "u8:"IPF fmt "u8));
        int formatSize=I(head,16);
        Need(formatSize>=36 && 20L+formatSize<=input.Length);
        long at=20L+formatSize;
        byte[]? palette=null;
        if(I(head,24)!=0)
        {
            var chunk=ReadFrameBytes(input,at,8);
            int length=I(chunk,4);
            Need(chunk.AsSpan().StartsWith("pal "u8) && length is >=36 and <=804);
            var encoded=ReadFrameBytes(input,at+8,length);
            palette=new byte[1024];
            int index=36;
            for(int color=10;color<256;color++)
            {
                if((encoded[4+color/8]&(128>>(color%8)))==0)continue;
                Need(index<=length-3);
                if(color<=246)
                {
                    palette[4*color]=encoded[index+2];
                    palette[4*color+1]=encoded[index+1];
                    palette[4*color+2]=encoded[index];
                    palette[4*color+3]=255;
                }
                index+=3;
            }
            at+=8+length;
        }
        return new(at,I(head,40)!=0,palette);
    }

    internal static IpfGeometry ReadIpfGeometry(ReadOnlySpan<byte> b,long available)
    {
        Need(b.Length>=32 && b.StartsWith("bmp "u8));
        int length=I(b,4);
        Need(length>=28 && 8L+length<=available);
        int w=U(b,8),h=U(b,10);
        PixelCount(w,h);
        return new(w,h,(short)U(b,16),(short)U(b,18),length-24,(b[26]&1)!=0);
    }

    internal static (byte[] Body,string Ext) ReadIpfChunk(ReadOnlySpan<byte> chunk,byte[]? palette,CancellationToken token)
    {
        var shape=ReadIpfGeometry(chunk,chunk.Length);
        int count=shape.W*shape.H;
        ReadOnlySpan<byte> packed=chunk.Slice(32,shape.Length);
        byte[] pixels;
        if(shape.Packed)pixels=UnpackIpf(packed,count,token);
        else
        {
            Need(packed.Length>=count);
            pixels=packed[..count].ToArray();
        }
        if(palette==null)return Gray(shape.W,shape.H,pixels,false,token);
        byte[] result=new byte[4*count];
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            palette.AsSpan(4*pixels[i],4).CopyTo(result.AsSpan(4*i,4));
        }
        return Encode(shape.W,shape.H,result,token);
    }

    private static byte[] UnpackIpf(ReadOnlySpan<byte> coded,int count,CancellationToken token)
    {
        byte[] data=new byte[count];
        for(int p=0,dst=0;dst<count;)
        {
            if((dst&0x3ff)==0)token.ThrowIfCancellationRequested();
            Need(p<coded.Length);
            int opcode=coded[p++];
            if(opcode==15)break;
            if(opcode is 14 or >=32)
            {
                data[dst++]=(byte)(opcode==14?14:opcode-16);
                continue;
            }
            Need(p<=coded.Length-2);
            int next=coded[p++],extra=coded[p++];
            if(opcode<16)
            {
                int n=(opcode<<8)+next+1;
                Need(n<=count-dst);
                data.AsSpan(dst,n).Fill((byte)extra);
                dst+=n;
            }
            else
            {
                int distance=((opcode-16)<<8)+next+1,length=extra+1;
                Need(distance<=dst && length<=count-dst);
                for(int end=dst+length;dst<end;dst++)data[dst]=data[dst-distance];
            }
        }
        return data;
    }

    private static (byte[] Body,string Ext) ReadIpfPicture(byte[] input,CancellationToken token)
    {
        using var stream=new MemoryStream(input,false);
        var prefix=ReadIpfPrefix(stream,false);
        Need(prefix.Bitmap && prefix.StartFrame<input.Length);
        return ReadIpfChunk(input.AsSpan((int)prefix.StartFrame),prefix.Palette,token);
    }
}

internal static partial class LegacyArchives
{
    private static void TechnoBrainFrames(DirectoryReader reader)
    {
        using var source=File.OpenRead(reader.PathName);
        var header=LegacyPictures.ReadIpfPrefix(source,true);
        long index=header.StartFrame;
        var stem=reader.Read(index,12);
        Check(At(stem,"anim"u8));
        long width=U32(stem.AsSpan(4));
        int count=Count(U32(stem.AsSpan(8)));
        long floor=index+8+width;
        Check(width>=4+4L*count && floor<reader.Length);
        long pos=reader.Dword(index+12);
        for(int i=0;i<count;i++)
        {
            long bound=i==count-1?reader.Length:reader.Dword(index+16+4L*i);
            Check(pos>=floor && bound>=pos+32);
            var info=LegacyPictures.ReadIpfGeometry(reader.Read(pos,32),bound-pos);
            var frame=new FrameGeometry(info.X,info.Y,info.W,info.H,1);
            reader.Add(AssetOrdinal(reader.Stem,i,3),pos,bound-pos,Storage.IpqFrame,mask:header.Palette,frame:frame);
            pos=bound;
        }
    }
}
