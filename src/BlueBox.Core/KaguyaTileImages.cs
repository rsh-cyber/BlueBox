namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? KaguyaPictureCandidate(ReadOnlySpan<byte> header,string ext,long length)
    {
        if(header.StartsWith("AO"u8) && header.Length>=20 && U(header,10) is 24 or 32 &&
            I(header,2)>0 && I(header,6)>0 && (long)I(header,2)*I(header,6)==(length-20)/4 &&
            (length-20)%4==0)return "AO/KAGUYA";
        if(header.StartsWith("\u0004APS3"u8) && I(header,5) is >0 and <=10000)return "APS3";
        if(ext is ".aps" or ".parts" && U(header,0) is >0 and <=1000 && I(header,2) is >0 and <=260)
            return "APS";
        return null;
    }

    private static (byte[] Body,string Ext) KaguyaPicture(byte[] source,string tag,CancellationToken token)
    {
        if(tag=="AO/KAGUYA")
        {
            int width=I(source,2),height=I(source,6),count=PixelCount(width,height);
            Need(source.Length>=20+4*count);
            return Raster(width,height,source.AsSpan(20,4*count),4,true,true,token);
        }

        int at;
        if(tag=="APS3")
        {
            int count=I(source,5);
            Need(count is >0 and <=10000);
            at=9;
            for(int i=0;i<count;i++)
            {
                Need(at<=source.Length-5);
                int name=source[at+4];
                at=checked(at+5+name+28);
                Need(at<=source.Length-4);
            }
            long declared=(uint)I(source,at);at+=4;
            Need(declared<=source.Length-at);
        }
        else
        {
            at=2;
            int names=U(source,0);
            for(int i=0;i<names;i++)SkipName(0);
            Need(at<=source.Length-2);
            int tiles=U(source,at);at+=2;
            Need(tiles is >0 and <=1000);
            for(int i=0;i<tiles;i++)SkipName(68);
        }
        Need(at<=source.Length-6);
        int compression=U(source,at);
        Need(compression is 0 or 1);
        at+=2;
        int stored=I(source,at);
        int length=stored;
        at+=4;
        if(compression==1)
        {
            Need(at<=source.Length-4);
            length=I(source,at);at+=4;
        }
        Need(stored>0 && stored<=source.Length-at && length is >=12 and <=MaxBytes);
        byte[] image=compression==1?LegacyArchives.ExpandKaguyaPicture(source.AsSpan(at,stored),length,token):
            source.AsSpan(at,stored).ToArray();
        Need(image.AsSpan().StartsWith("AP"u8) && U(image,10) is 24 or 32);
        return KaguyaRaster(image,"AP",token);

        void SkipName(int extra)
        {
            token.ThrowIfCancellationRequested();
            Need(at<=source.Length-4);
            int n=I(source,at);
            Need(n is >0 and <=260 && at+4L+n+extra<=source.Length);
            at+=4+n+extra;
        }
    }

    internal static byte[] KaguyaFramePng(int width,int height,int depth,byte[] pixels,CancellationToken token)=>
        (depth==1?Gray(width,height,pixels,true,token):Raster(width,height,pixels,depth,true,depth==4,token)).Body;
}
