using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class Hg2Image
{
    internal const string ArchiveKey="CatSystem.HG2";
    internal const string ImageOwner="ArcFormats|GameRes.Formats.CatSystem.Hg2Format";
    internal const string ArchiveOwner="ArcFormats|GameRes.Formats.CatSystem.Hg2Opener";
    private const int Budget=64*1024*1024;
    private const int FrameHeader=0x4c;

    private static int I(ReadOnlySpan<byte> b,int at)=>BinaryPrimitives.ReadInt32LittleEndian(b[at..]);
    private static int U(ReadOnlySpan<byte> b,int at)=>BinaryPrimitives.ReadUInt16LittleEndian(b[at..]);

    private static void Check(bool ok)
    {
        if(!ok)throw new InvalidDataException("HG-2 图幅、分段头或颜色平面未通过核验");
    }

    internal static bool IsImage(ReadOnlySpan<byte> h)=>h.Length>=12 && h.StartsWith("HG-2"u8) &&
        (I(h,8) is 0x10 or 0x20 || I(h,8)==0x25 && h.Length>=80 && I(h,76)==0);

    internal static bool IsFrameSet(ReadOnlySpan<byte> h)=>h.Length>=80 && h.StartsWith("HG-2"u8) &&
        I(h,8)==0x25 && I(h,76)>0;

    internal static (int Width,int Height,int Depth) FrameInfo(ReadOnlySpan<byte> header,long fullSize,int frameHeader)
    {
        Check(header.Length>=36 && fullSize>frameHeader && fullSize<=Budget);
        int w=I(header,0),h=I(header,4),bits=U(header,8);
        Check(w>0 && h>0 && (long)w*h<=16*1024*1024 && bits is 24 or 32);
        int packedPixels=I(header,20),packedFlags=I(header,28);
        Check(packedPixels>=6 && packedFlags>=6 && (long)frameHeader+packedPixels+packedFlags<=fullSize);
        return (w,h,bits/8);
    }

    internal static PgdRaster Decode(byte[] bytes,bool frame,CancellationToken token)
    {
        if(frame)return DecodeRegion(bytes,0,FrameHeader,0,token);
        Check(IsImage(bytes));
        int ver=I(bytes,8);
        int start=ver switch {0x10=>0x30,0x20=>0x50,_=>0x58};
        return DecodeRegion(bytes,12,start-12,ver,token);
    }

    private static PgdRaster DecodeRegion(byte[] bytes,int start,int frameHeader,int version,CancellationToken token)
    {
        var header=bytes.AsSpan(start);
        var (w,h,channels)=FrameInfo(header,header.Length,frameHeader);
        int dataSize=I(header,20),indicesSize=I(header,28),plainData=I(header,24),plainIndices=I(header,32);
        int max=Math.Max(1024,(w*h*channels+3)&~3);
        Check(plainData>=0 && plainData<=max && plainIndices>0 && plainIndices<=max+32);
        int at=start+frameHeader;
        byte[] literals=Hg3Image.InflateExact(bytes,at,dataSize,plainData);
        byte[] commands=Hg3Image.InflateExact(bytes,at+dataSize,indicesSize,plainIndices);
        byte[] pixels=Hg3Image.DecodePlanes(literals,commands,w,h,channels,w*channels,version>0x10,token);
        if(version is 0 or 0x10)
        {
            int depth=U(header,10);
            int maxColor=depth is >0 and <8?(1<<depth)-1:255;
            for(int i=0;i<pixels.Length;i+=4)
            {
                if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                if(maxColor!=255)
                    for(int c=0;c<3;c++)pixels[i+c]=unchecked((byte)(pixels[i+c]*255/maxColor));
                if(channels==4)pixels[i+3]^=255;
            }
        }
        return new(){Width=w,Height=h,OffsetX=version==0x10?0:I(header,52),
            OffsetY=version==0x10?0:I(header,56),Variant="HG-2",Bgra=pixels};
    }

    internal static void PublishFrame(AssetRecord asset,string root,CancellationToken token)
    {
        Check(asset.DecodedSize is >0 and <=Budget);
        var pixels=Decode(File.ReadAllBytes(asset.RawPath),true,token);
        string target=SafeFiles.Child(Path.Combine(root,"图像转换"),asset.Id+".png");
        byte[] png=PgdPng.Encode(pixels,token);
        asset.PreviewSha256=SafeFiles.WriteNew(target,png);
        asset.PreviewByteLength=png.Length;
        asset.PreviewPath=target;
        asset.PayloadReader=ImageOwner;
        asset.Kind="image";
        asset.Category=AssetKinds.Classify(asset.Name+".png",asset.Package).Category;
        asset.State="HG-2 帧已转 PNG";
        asset.Width=pixels.Width;asset.Height=pixels.Height;
        asset.OffsetX=pixels.OffsetX;asset.OffsetY=pixels.OffsetY;
        asset.ImageVariant=pixels.Variant;
    }
}
