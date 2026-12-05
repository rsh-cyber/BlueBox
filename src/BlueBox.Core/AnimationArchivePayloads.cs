using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static byte[] RestoreAnimationArchiveEntry(byte[] data,Entry e,CancellationToken token)
    {
        switch(e.Method)
        {
            case Storage.Cpz2Payload:
                TransformCpz2(data,U32(e.Buffer!),token);
                return ReadCpzPss(data,token);
            case Storage.PngStamp:
                return [137,80,78,71,13,10,26,10,..data];
            case Storage.BlueGaleFrame:
                return LegacyPictures.RestoreBlueGaleFrame(data,e.Expanded,e.Frame!.Width,e.Frame.Height,token);
            case Storage.MusicaAniFrame:
                return LegacyPictures.RestoreMusicaAni(data,e.Frame!.Width,e.Frame.Height,e.Frame.Depth,token);
            default:throw new InvalidDataException("封包条目缺少解码实现");
        }
    }
}

internal static partial class LegacyPictures
{
    internal static byte[] RestoreBlueGaleFrame(byte[] source,int length,int width,int lines,CancellationToken token)
    {
        Need(length is >=54 and <=MaxBytes);
        var bmp=new byte[length];
        ExpandBlueGale(source,bmp,14,token);
        int dib=I(bmp,14),height=I(bmp,22);
        Need(dib>=40 && dib<=bmp.Length-14 && I(bmp,18)==width &&
             (height==lines || height==-lines));
        bmp[0]=66;bmp[1]=77;
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2),bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10),14+dib);
        return bmp;
    }

    internal static byte[] RestoreMusicaAni(byte[] data,int width,int lines,int depth,CancellationToken token)
    {
        var pixels=data.AsSpan(10);
        return depth switch
        {
            1=>Gray(width,lines,pixels,false,token).Body,
            2=>Rgb16(width,lines,pixels,false,token).Body,
            3 or 4=>Raster(width,lines,pixels,depth,false,depth==4,token).Body,
            _=>throw new InvalidDataException("Musica 动画帧位数无效")
        };
    }
}
