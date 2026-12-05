using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? BitmapWrapperCandidate(ReadOnlySpan<byte> data,string ext,long length)
    {
        if(data.StartsWith("DPNG"u8))return "DPNG";
        if(data.StartsWith("BMP24RLE"u8))return "BMP/RLE";
        if(data.StartsWith("IAR\0SAS5"u8))return "IAR/IMAGE";
        if(data.StartsWith("XL24"u8))return "XL24";
        if(data[0]==0xd4 && data[1]==0x24 || data[0]==0xb2 && data[1]==0x42)return "JMG";
        if(data[0]=='K' && data[1]=='2' && data[3]==0 &&
            data[2] is 1 or 4 or 8 or 15 or 16 or 24 or 32)return "K2";
        if(ext is ".mg1" or ".mg2" && data.StartsWith("BM"u8))return "MG1";
        if(ext==".cwl" && data.StartsWith("SZDD"u8))return "CWL";
        if(ext==".mgr" && U(data,0) is >0 and <256 && length>=16)return "MGR";
        if(I(data,0)==0x323e3ec0 || data[0]==0xb6 && data[1]==0xb6 && data[2]==0x8f)return "UTAGE";
        return null;
    }

    private static (byte[] Body,string Ext) ReadBitmapWrapper(byte[] data,string tag,string extension,CancellationToken token)
    {
        switch(tag)
        {
            case "DPNG": return ReadQlieTiles(data,token);
            case "BMP/RLE": return (ReadCandyBitmap(data,token),".bmp");
            case "MG1": return ReadMermaidBitmap(data,extension==".mg2",token);
            case "K2": return (ReadGsxBitmap(data,token),".bmp");
            case "UTAGE": return ReadUtageImage(data,token);
            case "IAR/IMAGE": return ReadIarPicture(data,token);
            case "MGR": return ReadMgrStill(data,token);
            case "JMG": return (RestoreJamesBitmap(data,token),".bmp");
            case "XL24": return ReadTeriosXl(data,token);
            case "CWL": return ReadCrowdCwl(data,token);
            default: throw new InvalidDataException("未登记的图像布局");
        }
    }

    private static (byte[] Body,string Ext) ReadQlieTiles(byte[] data,CancellationToken token)
    {
        Need(data.Length>20);
        int tiles=I(data,8),w=I(data,12),h=I(data,16);
        Need(tiles is >0 and <=200000 && 20+28L*tiles<=data.Length);
        var output=new byte[4*PixelCount(w,h)];
        int at=20;
        for(int i=0;i<tiles;i++)
        {
            token.ThrowIfCancellationRequested();
            Need(at<=data.Length-28);
            int x=I(data,at),y=I(data,at+4),stored=I(data,at+16);
            at+=28;
            if(stored==0)continue;
            Need(stored>=33 && stored<=data.Length-at);
            byte[] png=data.AsSpan(at,stored).ToArray();
            Need(TrialExtractor.WholeMedia(png)==".png");
            int width=BinaryPrimitives.ReadInt32BigEndian(png[16..]),height=BinaryPrimitives.ReadInt32BigEndian(png[20..]);
            PixelCount(width,height);
            Need(x>=0 && y>=0 && x<=w-width && y<=h-height);
            var colors=HgJpeg.Decode(png,width,height);
            for(int j=0;j<colors.Length;j+=4)
            {
                int a=colors[j+3];
                if(a==255)continue;
                for(int c=0;c<3;c++)
                {
                    int premul=(colors[j+c]*a+127)/255;
                    colors[j+c]=(byte)(a==0?0:Math.Min(255,(premul*255+a/2)/a));
                }
            }
            for(int row=0;row<height;row++)
                colors.AsSpan(4*row*width,4*width).CopyTo(output.AsSpan(4*((y+row)*w+x),4*width));
            at+=stored;
        }
        return Encode(w,h,output,token);
    }

    private static byte[] ReadCandyBitmap(byte[] data,CancellationToken token)
    {
        Need(data.Length>=62 && data.AsSpan(8).StartsWith("BM"u8) && U(data,36)==24);
        int length=I(data,10),head=I(data,18);
        Need(length>=54 && length<=MaxBytes && head>=54 && head<=length && head<=data.Length-8);
        byte[] result=new byte[length];
        data.AsSpan(8,head).CopyTo(result);
        int at=8+head,write=head;
        while(write<=length-3)
        {
            token.ThrowIfCancellationRequested();
            Need(at<=data.Length-3);
            var rgb=data.AsSpan(at,3);
            result[write++]=rgb[2];result[write++]=rgb[1];result[write++]=rgb[0];
            at+=3;
            if(write>length-3 || at>data.Length-3 || !data.AsSpan(at,3).SequenceEqual(rgb))continue;
            Need(at<=data.Length-5);
            int count=U(data,at+3)+1;
            at+=5;
            Need(count<=(length-write)/3);
            for(int end=write+3*count;write<end;)
            {
                result[write++]=rgb[2];result[write++]=rgb[1];result[write++]=rgb[0];
            }
        }
        return result;
    }

    private static (byte[] Body,string Ext) ReadMermaidBitmap(byte[] data,bool mg2,CancellationToken token)
    {
        Need(data.Length>=54 && data.AsSpan().StartsWith("BM"u8));
        int w=I(data,18),h=I(data,22),ch=U(data,28)/8,at=I(data,10),count=PixelCount(w,h);
        Need(U(data,28) is 24 or 32 && at>=54 && at<=data.Length);
        int tiles=mg2?w/32:5,pitch=w*ch;
        Need(tiles>0 && pitch%tiles==0);
        int columns=pitch/tiles,rows=(h+tiles-1)/tiles;
        Need((long)rows*pitch*tiles<=data.Length-at);
        byte[] pixels=new byte[ch*count];
        for(int row=rows-1;row>=0;row--)
        {
            token.ThrowIfCancellationRequested();
            for(int block=tiles-1;block>=0;block--)
                for(int y=0;y<tiles;y++)
                {
                    int destination=((y*rows+row)*pitch+block*columns);
                    if(destination<=pixels.Length-columns)
                        data.AsSpan(at,columns).CopyTo(pixels.AsSpan(destination,columns));
                    at+=columns;
                }
        }
        return Raster(w,h,pixels,ch,false,false,token);
    }

    private static byte[] ReadGsxBitmap(byte[] input,CancellationToken token)
    {
        Need(input.Length>=22);
        int length=I(input,6),at=I(input,18);
        Need(length is >=54 and <=MaxBytes && at>=17 && 6L+at<input.Length);
        var flags=new BurikoBits(input.AsSpan(22,Math.Min(at-16,(length+7)/8)));
        var body=new BurikoBits(input.AsSpan(6+at));
        byte[] pixels=new byte[length];
        for(int write=0;write<length;)
        {
            if((write&4095)==0)token.ThrowIfCancellationRequested();
            if(flags.Take(1)!=0)
            {
                pixels[write++]=(byte)body.Take(8);
                continue;
            }
            bool wide=flags.Take(1)!=0;
            int distance=body.Take(wide?14:9)+1,count=Math.Min(body.Take(wide?4:3)+(wide?3:2),length-write);
            Need(distance<=write);
            for(int end=write+count;write<end;write++)pixels[write]=pixels[write-distance];
        }
        return pixels;
    }

    private static (byte[] Body,string Ext) ReadUtageImage(byte[] bytes,CancellationToken token)
    {
        ReadOnlySpan<byte> key="InputOriginalKey"u8;
        for(int i=0;i<bytes.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int xor=key[i%key.Length];
            if(bytes[i]!=0 && bytes[i]!=xor)bytes[i]^=(byte)xor;
        }
        if(bytes.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10}))return (bytes,".png");
        Need(bytes[0]==255 && bytes[1]==216 && bytes[2]==255);
        return (bytes,".jpg");
    }
}
