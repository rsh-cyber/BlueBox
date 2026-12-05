using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class TargaImage
{
    internal const string Owner="GameRes|GameRes.TgaFormat";
    private sealed record Header(int Width,int Height,int Channels,int Type,int Flags,int Start);
    private static Header Parse(ReadOnlySpan<byte> h,long length)
    {
        if(h.Length<18 || h[1]!=0 || (h[17]&0xd0)!=0)throw new InvalidDataException("TGA 颜色表或方向超出已验证布局");
        int type=h[2], channels=h[16]/8, flags=h[17], start=18+h[0];
        int w=BinaryPrimitives.ReadUInt16LittleEndian(h[12..]);
        int height=BinaryPrimitives.ReadUInt16LittleEndian(h[14..]);
        bool gray=type is 3 or 11;
        if(!(gray?h[16]==8:type is 2 or 10 && h[16] is 24 or 32) ||
           w==0 || height==0 || (long)w*height>PgdDecoder.MaxPixels || start>=length ||
           type<8 && (long)start+(long)w*height*channels>length)
            throw new InvalidDataException("TGA 像素格式、长度或尺寸无效");
        return new(w,height,channels,type,flags,start);
    }
    internal static void Inspect(byte[] head,long length)=>Parse(head,length);
    internal static void Convert(AssetRecord asset,string root,CancellationToken token)
    {
        using var file=File.OpenRead(asset.RawPath);
        if(file.Length>128L*1024*1024)throw new InvalidDataException("TGA 超出单项解码预算");
        byte[] input=new byte[(int)file.Length];file.ReadExactly(input);
        var h=Decode(input,token);
        string path=SafeFiles.Child(Path.Combine(root,"PNG"),asset.Id+".png");
        byte[] png=PgdPng.Encode(h,token);
        asset.PreviewSha256=SafeFiles.WriteNew(path,png);asset.PreviewPath=path;asset.PreviewByteLength=png.Length;
        asset.Width=h.Width;asset.Height=h.Height;asset.State="TGA 已转 PNG";
    }

    internal static PgdRaster Decode(byte[] input,CancellationToken token)
    {
        var h=Parse(input,input.Length);
        int count=checked(h.Width*h.Height),at=h.Start,written=0;
        byte[] pixels=new byte[checked(count*4)];
        bool compressed=h.Type>=8;
        while(written<count)
        {
            if((written&0xffff)<128)token.ThrowIfCancellationRequested();
            int run=Math.Min(count-written,4096);bool repeat=false;
            if(compressed)
            {
                if(at==input.Length)throw new InvalidDataException("TGA RLE 数据截断");
                byte packet=input[at++];run=(packet&127)+1;repeat=(packet&128)!=0;
            }
            int stored=repeat?1:run;
            if(run>count-written || input.Length-at<stored*h.Channels)throw new InvalidDataException("TGA 像素包越界");
            for(int j=0;j<run;j++,written++)
            {
                int row=written/h.Width;
                if((h.Flags&32)==0)row=h.Height-1-row;
                int dest=4*(row*h.Width+written%h.Width);
                int src=at+(repeat?0:j*h.Channels);
                pixels[dest]=input[src];pixels[dest+1]=input[src+(h.Channels==1?0:1)];
                pixels[dest+2]=input[src+(h.Channels==1?0:2)];pixels[dest+3]=h.Channels==4?input[src+3]:(byte)255;
            }
            at+=stored*h.Channels;
        }
        return new(){Width=h.Width,Height=h.Height,Bgra=pixels};
    }
}
