using System.Buffers.Binary;

namespace BlueBox.Core;

public static partial class TlgImage
{
    internal static bool HasSignature(ReadOnlySpan<byte> data) => data.StartsWith("TLG0.0\0sds\x1a"u8) ||
        data.StartsWith("TLG5.0\0raw\x1a"u8) || data.StartsWith("TLG6.0\0raw\x1a"u8);

    internal static void WritePreview(AssetRecord asset,string root,string relative,CancellationToken token)
    {
        if(new FileInfo(asset.RawPath).Length>64*1024*1024)throw new InvalidDataException("TLG 原件超过预览上限。");
        var image=Decode(File.ReadAllBytes(asset.RawPath),token);
        string target=SafeFiles.Child(root,Path.Combine("PNG",Path.ChangeExtension(relative,".png")));
        ProjectOrganizer.CheckPath(root,target);
        var bytes=PgdPng.Encode(image,token);
        asset.PreviewSha256=SafeFiles.WriteNew(target,bytes);asset.PreviewPath=target;asset.PreviewByteLength=bytes.Length;
        asset.Width=image.Width;asset.Height=image.Height;
        asset.State=(image.Variant.Length==0?"TLG5":image.Variant)+" 已转 PNG";asset.MediaInspected=true;
    }

    public static PgdRaster Decode(byte[] data,CancellationToken token=default) => Decode(data,PgdDecoder.MaxPixels,token);

    internal static PgdRaster Decode(byte[] data,int maxPixels,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> raw=data;
        if(raw.StartsWith("TLG0.0\0sds\x1a"u8))
        {
            var container=new Reader(raw[11..]);
            raw=container.Take(container.Number());
            while(container.Remaining>0)
            {
                token.ThrowIfCancellationRequested();
                bool tags=container.Take(4).SequenceEqual("tags"u8);
                var payload=container.Take(container.Number());
                // Some writers count the last textual tag short. Pixel blocks and subsequent chunks remain strictly bounded.
                if(tags && payload.Length>0 && char.IsAsciiDigit((char)payload[0]) && container.Remaining is >0 and <8){
                    var tail=container.Take(container.Remaining);
                    if(tail[^1]!=(byte)',' || tail.IndexOfAnyExceptInRange((byte)0x20,(byte)0x7e)>=0)
                        throw new InvalidDataException("TLG 标签尾部无效。");
                }
            }
        }
        if(raw.StartsWith("TLG6.0\0raw\x1a"u8))return Decode6(raw[11..],maxPixels,token);
        if(!raw.StartsWith("TLG5.0\0raw\x1a"u8))throw new InvalidDataException("未识别的 TLG 原始图像标记。");
        var input=new Reader(raw[11..]);
        int channels=input.Byte(),width=input.Number(),height=input.Number(),blockHeight=input.Number();
        if(channels is not (3 or 4))throw new InvalidDataException($"不支持的 TLG5 通道数 {channels}。");
        if(width is <1 or >32768 || height is <1 or >32768 || (long)width*height>maxPixels || blockHeight<1)
            throw new InvalidDataException("TLG5 图像尺寸或分块高度无效。");
        int blocks=1+(height-1)/blockHeight;
        var lengths=new Reader(input.Take(4*blocks));
        var raster=new PgdRaster{Width=width,Height=height,Bgra=new byte[width*height*4]};
        var planes=new byte[channels][];
        int capacity=Math.Min(blockHeight,height)*width;
        for(int c=0;c<channels;c++)planes[c]=new byte[capacity];
        byte[] dictionary=new byte[4096];
        int cursor=0,row=0;
        while(row<height)
        {
            token.ThrowIfCancellationRequested();
            int rows=Math.Min(blockHeight,height-row);
            int pixels=width*rows;
            var block=new Reader(input.Take(lengths.Number()));
            for(int c=0;c<channels;c++)
            {
                byte mode=block.Byte();
                var encoded=block.Take(block.Number());
                if(mode==1)
                {
                    if(encoded.Length!=pixels)throw new InvalidDataException("TLG5 原始平面长度不符。");
                    encoded.CopyTo(planes[c]);
                }
                else if(mode==0)Expand(encoded,planes[c].AsSpan(0,pixels),dictionary,ref cursor,token);
                else throw new InvalidDataException($"未知 TLG5 平面编码 {mode}。");
            }
            if(block.Remaining!=0)throw new InvalidDataException("TLG5 分块长度与平面边界不符。");
            Compose(planes,raster,row,rows,token);
            row+=rows;
        }
        if(input.Remaining!=0)throw new InvalidDataException("TLG5 原始流含未解析尾部。");
        return raster;
    }

    // Compressed planes share a 4096-byte history. Stored planes leave that history untouched.
    private static void Expand(ReadOnlySpan<byte> encoded,Span<byte> destination,byte[] ring,ref int cursor,
        CancellationToken token,string context="TLG5 压缩平面")
    {
        var input=new Reader(encoded);
        int written=0;
        while(written<destination.Length)
        {
            token.ThrowIfCancellationRequested();
            int flags=input.Byte();
            for(int bit=1;bit<256 && written<destination.Length;bit<<=1)
            {
                if((flags&bit)==0)
                {
                    byte value=input.Byte();
                    destination[written++]=value;ring[cursor]=value;cursor=(cursor+1)&4095;
                    continue;
                }
                int code=BinaryPrimitives.ReadUInt16LittleEndian(input.Take(2));
                int from=code&4095,length=3+(code>>12);
                if(length==18)length+=input.Byte();
                if(length>destination.Length-written)throw new InvalidDataException(context+"回溯超过边界。");
                for(int j=0;j<length;j++)
                {
                    byte value=ring[from];from=(from+1)&4095;
                    destination[written++]=value;ring[cursor]=value;cursor=(cursor+1)&4095;
                }
            }
        }
        if(input.Remaining!=0)throw new InvalidDataException(context+"尾部多出数据。");
    }
    private static void Compose(byte[][] plane,PgdRaster image,int firstRow,int rowCount,CancellationToken token)
    {
        int stride=image.Width*4,index=0;
        var bgra=image.Bgra;
        for(int y=firstRow;y<firstRow+rowCount;y++)
        {
            token.ThrowIfCancellationRequested();
            int b=0,g=0,r=0,a=0;
            for(int x=0;x<image.Width;x++,index++)
            {
                int pos=y*stride+x*4;
                int green=plane[1][index];
                b+=plane[0][index]+green;g+=green;r+=plane[2][index]+green;
                bgra[pos]=(byte)(b+(y==0?0:bgra[pos-stride]));
                bgra[pos+1]=(byte)(g+(y==0?0:bgra[pos-stride+1]));
                bgra[pos+2]=(byte)(r+(y==0?0:bgra[pos-stride+2]));
                if(plane.Length==4)
                {
                    a+=plane[3][index];bgra[pos+3]=(byte)(a+(y==0?0:bgra[pos-stride+3]));
                }
                else bgra[pos+3]=255;
            }
        }
    }

    private ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> remaining=bytes;
        public int Remaining=>remaining.Length;
        public ReadOnlySpan<byte> Take(int count)
        {
            if(count<0||count>remaining.Length)throw new InvalidDataException("TLG 数据长度或边界无效。");
            var value=remaining[..count];remaining=remaining[count..];return value;
        }
        public int Number()=>BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        public byte Byte()=>Take(1)[0];
    }
}
