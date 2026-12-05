namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static string? ColorMapCandidate(ReadOnlySpan<byte> input,string extension,long length)
    {
        if(input.StartsWith("PB00"u8))return "PB00";
        if(input.StartsWith("YCG\0"u8))return "YCG";
        if(input.StartsWith("KGD1"u8))return "KGD1";
        if(input.StartsWith("CHD\0"u8))return "CHD";
        if(input.StartsWith("TRIz"u8))return "TRI";
        if(input.StartsWith("RA0\0"u8) || input.StartsWith("RAD\0"u8))return "RAD/RINA";
        if(input.StartsWith("YP"u8) && extension is ".prs" or ".yp")return "PRS/YP";
        if(extension==".bjr" && input.StartsWith("BM"u8))return "BJR";
        if(extension==".bet" && input.StartsWith("SZDD"u8))return "BET/SZDD";
        int first=I(input,0),second=I(input,4),third=I(input,8);
        if(extension==".hmp" && first is >0 and <=32767 && second is >0 and <=32767 &&
            8L+(long)first*second==length)return "HMP";
        if(extension==".dzp" && first is 8 or 24 && second is >0 and <=4096 && third is >0 and <=4096)return "DZP";
        if(extension==".bgd" && 16L+first==length && second>0 && third>0 &&
            3*((long)second*third/2)==first)return "BGD";
        if(extension==".bet" && U(input,8) is 8 or 24 && first>0 && second>0 &&
            (long)first*second<=MaxPixels)return "BET";
        return null;
    }

    private static (byte[] Body,string Ext) ReadColorMap(byte[] input,string tag,CancellationToken token)
    {
        switch(tag)
        {
            case "HMP": return ReadInterheartHmp(input,token);
            case "PB00": return ReadMixwillPb(input,token);
            case "DZP": return ReadForceDzp(input,token);
            case "RAD/RINA": return ReadRinaRad(input,token);
            case "BGD": return ReadGameSystemBg(input,token);
            case "YCG": return ReadYurisYcg(input,token);
            case "KGD1": return ReadKeroKgd(input,token);
            case "CHD": return ReadForestMask(input,token);
            case "BET":case "BET/SZDD":return ReadSystem21Bet(input,tag=="BET/SZDD",token);
            case "PRS/YP":return (ReadDarkNiteBitmap(input,token),".bmp");
            case "TRI":return (ReadTriangleBitmap(input,token),".bmp");
            default: throw new InvalidDataException("未登记的图像布局");
        }
    }

    private static (byte[] Body,string Ext) ReadInterheartHmp(byte[] input,CancellationToken token)
    {
        int w=I(input,0),h=I(input,4),count=PixelCount(w,h);
        Need(input.Length==8+count);
        ReadOnlySpan<int> special=[
            0x000000,0x00007f,0x007f00,0x007f7f,0x7f0000,0x7f007f,0x7f7f00,0x7f7f7f,
            0x0000ff,0x00ff00,0x00ffff,0xff0000,0xff00ff,0xffff00,0xffffff,0xff007f,
            0xff7f7f,0x7f00ff,0xffff7f
        ];
        Span<byte> colors=stackalloc byte[1024];
        for(int i=0;i<256;i++)
        {
            int color=i<special.Length?special[i]:i*0x10101;
            colors[4*i]=(byte)color;
            colors[4*i+1]=(byte)(color>>8);
            colors[4*i+2]=(byte)(color>>16);
        }
        return FromPalette(w,h,input.AsSpan(8),colors,w,token,false);
    }

    private static (byte[] Body,string Ext) ReadMixwillPb(byte[] input,CancellationToken token)
    {
        Need(input.Length>=32);
        int channels=I(input,4),w=I(input,8),h=I(input,12),count=PixelCount(w,h);
        Need(channels is 3 or 4);
        var pixels=new byte[channels*count];
        int read=32;
        for(int plane=0;plane<channels;plane++)
        {
            int length=I(input,16+4*plane);
            Need(length>0 && length<=input.Length-read);
            int finish=read+length,channel=plane<3?2-plane:3,column=0;
            while(read<finish)
            {
                token.ThrowIfCancellationRequested();
                int value=(sbyte)input[read++],size=value>=0?value+1:1-value;
                Need(size<=count-column && (value<0?1:size)<=finish-read);
                if(value<0)
                {
                    byte color=input[read++];
                    for(int x=0;x<size;x++,column++)pixels[channels*column+channel]=color;
                }
                else for(int x=0;x<size;x++,column++)pixels[channels*column+channel]=input[read++];
            }
            Need(column==count);
        }
        return Raster(w,h,pixels,channels,false,channels==4,token);
    }

    private static (byte[] Body,string Ext) ReadForceDzp(byte[] input,CancellationToken token)
    {
        int bits=I(input,0),w=checked(4*I(input,4)),h=checked(4*I(input,8)),count=PixelCount(w,h);
        Need(bits is 8 or 24);
        int channels=bits/8,read=bits==8?1036:12;
        Need(input.Length>read);
        var pixels=new byte[count*channels];
        for(int i=0;i<count;)
        {
            token.ThrowIfCancellationRequested();
            Need(read<=input.Length-channels-1);
            var color=input.AsSpan(read,channels);
            int size=input[read+channels];
            read+=channels+1;
            Need(size<=count-i);
            for(int x=0;x<size;x++,i++)color.CopyTo(pixels.AsSpan(channels*i,channels));
        }
        return bits==8?FromPalette(w,h,pixels,input.AsSpan(12,1024),w,token,false):
            Raster(w,h,pixels,3,false,false,token);
    }

    private static (byte[] Body,string Ext) ReadRinaRad(byte[] input,CancellationToken token)
    {
        const int w=640,h=480,count=w*h;
        bool encoded=input[2]=='0';
        int at=4;
        if(!encoded)
        {
            Need(input.Length==4+3*count || input.Length==4+4*count);
            var bgr=input.AsSpan(4,3*count);
            return input.Length==4+3*count?Raster(w,h,bgr,3,true,false,token):
                JoinColorPlanes(w,h,bgr,input.AsSpan(4+3*count),1,true,token);
        }
        var colors=new byte[count*3];
        for(int i=0;i<count;)
        {
            if((i&0xfff)==0)token.ThrowIfCancellationRequested();
            Need(at<=input.Length-3);
            var pixel=input.AsSpan(at,3);
            at+=3;
            if(pixel[0]!=0 || pixel[1]!=0 || pixel[2]!=0)
                pixel.CopyTo(colors.AsSpan(3*i++,3));
            else
            {
                Need(at<input.Length);
                i+=input[at++];
                Need(i<=count);
            }
        }
        if(at==input.Length)return Raster(w,h,colors,3,true,false,token);
        var mask=new byte[count];
        for(int i=0;i<count;)
        {
            token.ThrowIfCancellationRequested();
            Need(at<=input.Length-2);
            int size=Math.Min(count-i,input[at+1]);
            mask.AsSpan(i,size).Fill(input[at]);
            at+=2;i+=size;
        }
        return JoinColorPlanes(w,h,colors,mask,1,true,token);
    }

    private static (byte[] Body,string Ext) ReadGameSystemBg(byte[] input,CancellationToken token)
    {
        Need(input.Length>=16);
        int w=I(input,4),h=I(input,8),count=PixelCount(w,h);
        Need(input.Length==16+3*(count/2) && I(input,0)==input.Length-16);
        ReadOnlySpan<byte> next=[
            0,0,0,1,1,1,1,1,0,0,0,1,1,1,1,1,
            0,0,1,1,2,2,1,1,0,0,1,1,2,2,1,1,
            1,1,2,2,2,2,1,1,1,1,2,2,2,2,1,1
        ];
        ReadOnlySpan<int> magnitude=[1,2,4,8,16,38,80,170,2,4,6,12,24,48,96,192,5,10,20,30,50,80,130,210];
        Span<int> state=stackalloc int[3]{1,1,1};
        Span<byte> last=stackalloc byte[3];
        last.Clear();
        ReadOnlySpan<int> shift=[0,4,8,16,20,12];
        var output=new byte[3*count];
        for(int i=0;i<count/2;i++)
        {
            if((i&0xfff)==0)token.ThrowIfCancellationRequested();
            int at=16+3*i,code=input[at]|input[at+1]<<8|input[at+2]<<16;
            for(int j=0;j<6;j++)
            {
                int c=j%3,v=(code>>shift[j])&15,k=16*state[c]+v;
                int delta=magnitude[8*state[c]+(v&7)];
                if(v>=8)delta=-delta;
                last[c]=unchecked((byte)(last[c]+delta));
                output[6*i+j]=last[c];
                state[c]=next[k];
            }
        }
        return Raster(w,h,output,3,true,false,token);
    }

    private static (byte[] Body,string Ext) ReadYurisYcg(byte[] input,CancellationToken token)
    {
        Need(input.Length>=56 && I(input,16)==1);
        int w=I(input,4),h=I(input,8),size=4*PixelCount(w,h);
        int first=I(input,32),stored1=I(input,36),second=I(input,48),stored2=I(input,52);
        Need(first>=0 && second>=0 && (long)first+second==size &&
            stored1>=0 && stored2>=0 && 56L+stored1+stored2<=input.Length);
        byte[] result=new byte[size];
        ReadBlock(56,stored1,first,0);
        ReadBlock(56+stored1,stored2,second,first);
        return Encode(w,h,result,token);

        void ReadBlock(int at,int stored,int length,int target)
        {
            if(stored==0)
            {
                Need(length==0);
                return;
            }
            if(length==0)
            {
                using var stream=new MemoryStream(input,at,stored,false);
                using var zip=new System.IO.Compression.ZLibStream(stream,System.IO.Compression.CompressionMode.Decompress);
                Need(zip.ReadByte()==-1);
                return;
            }
            var raw=LegacyCompression.Inflate(input.AsSpan(at,stored),token,length);
            raw.CopyTo(result,target);
        }
    }
}
