namespace BlueBox.Core;

public static partial class PgdDecoder
{
    internal static string? ClassicTag(ReadOnlySpan<byte> header)
    {
        if(header.Length>=40 && header.StartsWith("GE\x1c\0"u8) && header[28..].StartsWith("11_C"u8))
            return "PGD/11_C";
        if(header.StartsWith("GE \0"u8) || header.StartsWith("PGD2"u8) || header.StartsWith("PGD3"u8))return null;
        if(header.Length>=36 && header[24..].StartsWith("00_C"u8))return "PGD/00_C";
        if(header.Length<42)return null;
        var tga=header[24..];
        int w=I32(header,8),h=I32(header,12);
        return I32(header,0) is >=-8192 and <=8192 && I32(header,4) is >=-8192 and <=8192 &&
            w>0 && h>0 && w==U16(tga,12) && h==U16(tga,14) &&
            tga[1]==0 && tga[2] is 2 or 3 or 10 or 11 && tga[16] is 8 or 24 or 32
            ?"PGD/TGA":null;
    }

    internal static PgdRaster DecodeClassic(byte[] file,string tag,CancellationToken token,int maxPixels=MaxPixels)
    {
        bool planes=tag=="PGD/11_C";
        int w=I32(file,planes?12:8),h=I32(file,planes?16:12);
        Dimensions(w,h);
        ClassicCheck((long)w*h<=maxPixels);
        byte[] pixels;
        if(planes)
        {
            int count=w*h;
            byte[] input=ClassicBlocks(file,32,4092,4*count,token);
            ClassicCheck(input.Length==4*count);
            pixels=Interleave(input,count,[0,1,2,3],token);
        }
        else
        {
            byte[] targa=tag=="PGD/TGA"?file[24..]:ClassicBlocks(file,28,3000,4*maxPixels+65544,token);
            ClassicCheck(targa.Length>=18 && U16(targa,12)==w && U16(targa,14)==h);
            var decoded=TargaImage.Decode(targa,token);
            ClassicCheck(decoded.Width==w && decoded.Height==h);
            pixels=decoded.Bgra;
        }
        return new(){Width=w,Height=h,OffsetX=I32(file,planes?4:0),OffsetY=I32(file,planes?8:4),
            Variant=tag,Bgra=pixels};
    }

    private static byte[] Interleave(byte[] src,int count,ReadOnlySpan<int> layout,CancellationToken token)
    {
        var pixels=new byte[4*count];
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            for(int c=0;c<4;c++)pixels[4*i+c]=src[layout[c]*count+i];
        }
        return pixels;
    }

    private static byte[] ClassicBlocks(byte[] input,int start,int lookBehind,int limit,CancellationToken token)
    {
        int size=I32(input,start),stored=I32(input,start+4);
        int src=start+8,dst=0;
        ClassicCheck(size>0 && size<=limit && stored>=0 && (long)src+stored<=input.Length);
        var output=new byte[size];
        while(dst<output.Length)
        {
            token.ThrowIfCancellationRequested();
            int flags=Next();
            for(int bit=0;bit<8 && dst<output.Length;bit++)
            {
                if((flags&(1<<bit))==0)
                {
                    int count=Next();
                    ClassicCheck(count>0 && count<=output.Length-dst && count<=input.Length-src);
                    input.AsSpan(src,count).CopyTo(output.AsSpan(dst));
                    src+=count;dst+=count;
                }
                else
                {
                    ClassicCheck(src<=input.Length-3);
                    int at=U16(input,src)+Math.Max(0,dst-lookBehind),count=input[src+2];src+=3;
                    ClassicCheck(at<dst && count>0 && count<=output.Length-dst);
                    for(int i=0;i<count;i++)output[dst++]=output[at+i];
                }
            }
        }
        return output;

        byte Next(){ClassicCheck(src<input.Length);return input[src++];}
    }

    private static void ClassicCheck(bool condition)
    {
        if(!condition)throw new InvalidDataException("PGD 图像头、颜色平面或回溯窗口未通过验证。");
    }
}
