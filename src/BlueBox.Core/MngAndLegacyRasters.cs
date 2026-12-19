using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class MngImageFiles
{
    internal static ReadOnlySpan<byte> MngSignature=>[138,77,78,71,13,10,26,10];
    internal static ReadOnlySpan<byte> PngSignature=>[137,80,78,71,13,10,26,10];

    internal sealed record Frame(long Start,long Length);
    private const int ImageHeader=0x49484452;
    private const int ImageEnd=0x49454e44;
    private const int MngHeader=0x4d484452;
    private const int MngEnd=0x4d454e44;

    internal static List<Frame> ReadFrames(Stream stream,CancellationToken token)
    {
        Span<byte> signature=stackalloc byte[8];
        stream.ReadExactly(signature);
        Require(signature.SequenceEqual(MngSignature));
        var frames=new List<Frame>();
        var first=ReadChunk(stream,8);
        Require(first.Type==MngHeader && first.Size==28);
        long start=-1;
        bool ended=false;
        for(long at=first.End;at<stream.Length;)
        {
            token.ThrowIfCancellationRequested();
            var chunk=ReadChunk(stream,at);
            if(chunk.Type==MngEnd)
            {
                Require(chunk.Size==0 && start<0);
                ended=true;
                break;
            }
            if(chunk.Type==ImageHeader)
            {
                Require(start<0 && chunk.Size==13);
                start=at;
            }
            else if(chunk.Type==ImageEnd)
            {
                Require(start>=0 && chunk.Size==0 && frames.Count<200000);
                frames.Add(new(start,chunk.End-start));
                start=-1;
            }
            at=chunk.End;
        }
        Require(ended && frames.Count>0);
        return frames;
    }

    internal static int PngLength(ReadOnlySpan<byte> data)
    {
        Require(data.StartsWith(PngSignature));
        for(int at=8;at<=data.Length-12;)
        {
            uint next=BinaryPrimitives.ReadUInt32BigEndian(data[at..]);
            Require(next<=data.Length-at-12);
            int end=at+12+(int)next;
            if(data.Slice(at+4,4).SequenceEqual("IEND"u8))
            {
                Require(next==0);
                return end;
            }
            at=end;
        }
        throw new InvalidDataException("IMGD 中的 PNG 缺少结束块");
    }

    private static (int Type,uint Size,long End) ReadChunk(Stream stream,long offset)
    {
        Require(offset<=stream.Length-12);
        Span<byte> head=stackalloc byte[8];
        stream.Position=offset;
        stream.ReadExactly(head);
        uint size=BinaryPrimitives.ReadUInt32BigEndian(head);
        Require(size<=stream.Length-offset-12);
        int type=BinaryPrimitives.ReadInt32BigEndian(head[4..]);
        return (type,size,offset+12+size);
    }

    private static void Require(bool condition)
    {
        if(!condition)throw new InvalidDataException("多帧图像的块边界无效");
    }
}

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadFirstMngPicture(byte[] data,CancellationToken token,bool singleRaster=false)
    {
        using var stream=new MemoryStream(data,false);
        var frames=MngImageFiles.ReadFrames(stream,token);
        if(singleRaster && frames.Count!=1)throw MultipleRasters();
        var first=frames[0];
        if(singleRaster && (first.Start!=48 || first.Start+first.Length!=data.Length-12 ||
            !data.AsSpan(16,8).SequenceEqual(data.AsSpan((int)first.Start+8,8))))
            throw new InvalidDataException("单帧 MNG 必须包含一个无附加控制块的全画布 PNG。");
        byte[] png=new byte[checked(8+(int)first.Length)];
        MngImageFiles.PngSignature.CopyTo(png);
        data.AsSpan((int)first.Start,(int)first.Length).CopyTo(png.AsSpan(8));
        return (png,".png");
    }

    private static (byte[] Body,string Ext) ReadImgd(byte[] data)
    {
        Need(data.Length>=28);
        int length=MngImageFiles.PngLength(data.AsSpan(16));
        return (data.AsSpan(16,length).ToArray(),".png");
    }

    private static (byte[] Body,string Ext) ReadDigitalMonkeyPicture(byte[] data,CancellationToken token)
    {
        Need(data.Length>=48 && data[5]==0);
        int version=10*(data[3]-'0')+data[4]-'0',w=I(data,20),h=I(data,24);
        int count=PixelCount(w,h),source=I(data,32),alphaOffset=I(data,36),pairs=I(data,44);
        bool alpha=I(data,40)!=0;
        Need(version is 10 or 20 or 99);
        if(version==99)return Gray(w,h,ExpandPktRuns(data,checked(alphaOffset+8),pairs,count,token),false,token);

        int unit=version==10?1:3;
        int paletteBytes=version==10?768:0;
        Need(source>=48 && source<=data.Length-paletteBytes-count*unit);
        ReadOnlySpan<byte> palette=data.AsSpan(source,paletteBytes);
        ReadOnlySpan<byte> body=data.AsSpan(source+paletteBytes,count*unit);
        byte[]? mask=alpha?ExpandPktRuns(data,alphaOffset,pairs,count,token):null;
        var output=new byte[count*4];
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            var color=version==10?palette.Slice(3*body[i],3):body.Slice(3*i,3);
            color.CopyTo(output.AsSpan(4*i));
            output[4*i+3]=mask?[i]??(byte)255;
        }
        return Encode(w,h,output,token);
    }

    private static byte[] ExpandPktRuns(byte[] bytes,int offset,int pairs,int count,CancellationToken token)
    {
        Need(offset>=48 && pairs>0 && pairs<=(bytes.Length-offset)/2);
        var output=new byte[count];
        int write=0;
        for(int i=0;i<pairs;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int length=bytes[offset++];byte value=bytes[offset++];
            Need(length<=count-write);
            output.AsSpan(write,length).Fill(value);
            write+=length;
        }
        Need(write==count);
        return output;
    }

    private static (byte[] Body,string Ext) ReadCtf(byte[] data,CancellationToken token)
    {
        Need(data.Length>72 && data[32]==24);
        int w=U(data,4),h=U(data,6),volume=I(data,12);
        int count=PixelCount(w,h),r=I(data,16),g=I(data,20),b=I(data,24),a=I(data,28);
        Need(volume is >0 and <=LegacyCompression.MaxOutput && r>=0 && g>=0 && b>=0 && a>=0 &&
            Math.Max(Math.Max(r,g),Math.Max(b,a))<=volume-count);
        byte[] raw=LegacyCompression.Lzss(data.AsSpan(72),token);
        Need(raw.Length>=24 && raw[5]>0);
        var planes=new byte[volume];
        int limit=raw[5],src=24,dst=0;
        while(dst<planes.Length)
        {
            if((dst&0x3ff)==0)token.ThrowIfCancellationRequested();
            Need(src<raw.Length);
            byte value=raw[src++];
            int length=1;
            while(length<limit && src<raw.Length && raw[src]==value)
            {
                src++;length++;
            }
            if(length==limit)
            {
                Need(src<raw.Length);
                int extra=raw[src++];
                if(extra>127)
                {
                    Need(src<raw.Length);
                    extra=128+((extra&127)<<8)+raw[src++];
                }
                length+=extra;
            }
            Need(length<=planes.Length-dst);
            planes.AsSpan(dst,length).Fill(value);
            dst+=length;
        }

        var pixels=new byte[count*4];
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            pixels[4*i]=planes[b+i];pixels[4*i+1]=planes[g+i];pixels[4*i+2]=planes[r+i];
            pixels[4*i+3]=a==0?(byte)255:planes[a+i];
        }
        return Encode(w,h,pixels,token);
    }
}
