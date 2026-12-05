namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadBlackRainbowBmd(byte[] file,CancellationToken token)
    {
        Need(file.Length>=20 && file.AsSpan().StartsWith("_BMD"u8));
        int packed=I(file,4),w=I(file,8),h=I(file,12),size=4*PixelCount(w,h);
        Need(packed>0 && packed<=file.Length-20);
        byte[] pixels=LegacyCompression.Lzss(file.AsSpan(20,packed),token,size,budget:MaxBytes);
        return Raster(w,h,pixels,4,false,I(file,16)!=0,token);
    }

    private static (byte[] Body,string Ext) ReadGrocerPic(byte[] file,CancellationToken token)
    {
        Need(file.Length>87 && I(file,0)==1 && file.AsSpan(16).StartsWith("Actor98"u8));
        int stride=U(file,83),h=U(file,85),w=stride*8,count=PixelCount(w,h),at=87;
        Need(stride<=80);
        byte[] palette=new byte[64];
        for(int i=0;i<16;i++)
        {
            int input=33+3*i,output=i*4;
            palette[output]=(byte)(file[input+2]*17);
            palette[output+1]=(byte)(file[input]*17);
            palette[output+2]=(byte)(file[input+1]*17);
        }
        int planeRow=4*stride;
        byte[] history=new byte[3*planeRow],pixels=new byte[count];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int plane=0;plane<4;plane++)
            {
                int current=2*planeRow+plane*stride;
                for(int x=0;x<stride;)
                {
                    int code=Take();
                    if(code is <1 or >5)
                    {
                        history[current+x++]=(byte)(code==6?Take():code);
                        continue;
                    }
                    int amount=Take();
                    Need(amount>0 && amount<=stride-x);
                    var to=history.AsSpan(current+x,amount);
                    if(code==1)to.Fill((byte)Take());
                    else
                    {
                        int from=(code==2?plane*stride:2*planeRow+(code-3)*stride)+x;
                        history.AsSpan(from,amount).CopyTo(to);
                    }
                    x+=amount;
                }
            }
            for(int x=0;x<w;x++)
            {
                int atByte=2*planeRow+x/8,bit=7-(x&7),value=0;
                for(int plane=0;plane<4;plane++)value|=((history[atByte+plane*stride]>>bit)&1)<<plane;
                pixels[y*w+x]=(byte)value;
            }
            history.AsSpan(planeRow,2*planeRow).CopyTo(history);
        }
        return FromPalette(w,h,pixels,palette,w,token,false);

        int Take(){Need(at<file.Length);return file[at++];}
    }

    private static bool AdvSysGwdHeader(ReadOnlySpan<byte> file,long length)
    {
        return file.Length>=12 && file[4..].StartsWith("GWD"u8) && file[11] is 8 or 24 &&
            I(file,0)>=8 && I(file,0)<=length-4 && BigWord(file,7)>0 && BigWord(file,9)>0;
    }

    private static (byte[] Body,string Ext) ReadAdvSysGwd(byte[] file,CancellationToken token)
    {
        Need(AdvSysGwdHeader(file,file.Length));
        int w=BigWord(file,7),h=BigWord(file,9),size=PixelCount(w,h),channels=file[11]/8;
        int end=4+I(file,0);
        byte[] color=ExpandGwd(file.AsSpan(12,end-12),w,h,channels,token);
        if(channels==1)return Gray(w,h,color,false,token);
        if(end==file.Length || file[end]!=1)return Raster(w,h,color,3,false,false,token);
        var opacity=file.AsSpan(end+1);
        Need(AdvSysGwdHeader(opacity,opacity.Length) && opacity[11]==8 &&
            BigWord(opacity,7)==w && BigWord(opacity,9)==h);
        byte[] alpha=ExpandGwd(opacity.Slice(12,I(opacity,0)-8),w,h,1,token);
        byte[] result=new byte[4*size];
        for(int i=0;i<size;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            color.AsSpan(3*i,3).CopyTo(result.AsSpan(4*i,3));
            result[4*i+3]=(byte)~alpha[i];
        }
        return Encode(w,h,result,token);
    }

    private static byte[] ExpandGwd(ReadOnlySpan<byte> data,int w,int h,int channels,CancellationToken token)
    {
        var input=new BurikoBits(data);
        var pixels=new byte[w*h*channels];
        for(int row=0;row<h;row++)
        {
            token.ThrowIfCancellationRequested();
            for(int c=0;c<channels;c++)
            {
                int prior=0;
                for(int x=0;x<w;)
                {
                    int width=input.Take(3),digits=1;
                    while(input.Take(1)==0)
                    {
                        digits++;
                        Need(digits<=16);
                    }
                    int count=input.Take(digits)+(1<<digits)-1;
                    Need(count<=w-x);
                    for(int n=0;n<count;n++,x++)
                    {
                        int delta=width==0?0:input.Take(width+1);
                        if(x==0)prior=delta;
                        else
                        {
                            bool flipped=prior>=128;
                            int baseValue=flipped?255-prior:prior;
                            int value=delta>2*baseValue?delta:
                                (delta&1)==0?baseValue-(delta>>1):baseValue+((delta+1)>>1);
                            prior=flipped?255-value:value;
                        }
                        pixels[(row*w+x)*channels+c]=(byte)prior;
                    }
                }
            }
        }
        return pixels;
    }

    internal static (byte[] Body,string Ext) ReadAdv98Gpc(byte[] file,CancellationToken token,out int x,out int y)
    {
        Need(file.Length>=32 && file.AsSpan().StartsWith("PC98)GPCFILE   \0"u8));
        int strideRows=U(file,16),paletteAt=I(file,20),info=I(file,24);
        Need(info>=32 && info<=file.Length-16 && paletteAt>=32 && paletteAt<=file.Length-4);
        int w=U(file,info),h=U(file,info+2),count=PixelCount(w,h),planes=(w+7)/8,wireRow=1+4*planes;
        x=(short)U(file,info+10);y=(short)U(file,info+12);
        Need(strideRows is >0 && strideRows<=h);
        int colors=U(file,paletteAt);
        Need(colors is >0 and <=16 && U(file,paletteAt+2)==2 && colors*2<=file.Length-paletteAt-4);
        byte[] palette=new byte[4*colors];
        for(int i=0;i<colors;i++)
        {
            int value=U(file,paletteAt+4+2*i);
            palette[4*i]=(byte)((value&15)*17);
            palette[4*i+1]=(byte)(((value>>8)&15)*17);
            palette[4*i+2]=(byte)(((value>>4)&15)*17);
        }
        byte[] raw=new byte[checked(h*wireRow)];
        int at=info+16;
        for(int dest=0,flag=0,mask=0;dest<raw.Length;dest+=8)
        {
            if(mask==0)
            {
                token.ThrowIfCancellationRequested();
                flag=Take();mask=128;
            }
            bool present=(flag&mask)!=0;mask>>=1;
            if(!present)continue;
            int values=Take();
            for(int i=0;i<8;i++)
            {
                if((values&(128>>i))==0)continue;
                Need(dest+i<raw.Length);
                raw[dest+i]=(byte)Take();
            }
        }
        byte[] pixels=new byte[count];
        for(int row=0,draw=0,first=0;row<h;row++,draw+=strideRows)
        {
            token.ThrowIfCancellationRequested();
            if(draw>=h)draw=++first;
            int start=row*wireRow,step=raw[start];
            if(step!=0)
            {
                byte value=0;
                for(int group=1;group<=step && group<wireRow;group++)
                {
                    for(int i=group;i<wireRow;i+=step)
                    {
                        value^=raw[start+i];
                        raw[start+i]=value;
                    }
                }
            }
            if(row>0)
                for(int i=1;i<wireRow;i++)raw[start+i]^=raw[start-wireRow+i];
            for(int column=0;column<w;column++)
            {
                int src=start+1+column/8,bit=7-(column&7),color=0;
                for(int p=0;p<4;p++)color|=((raw[src+p*planes]>>bit)&1)<<p;
                pixels[draw*w+column]=(byte)color;
            }
        }
        return FromPalette(w,h,pixels,palette,w,token,false);

        int Take(){Need(at<file.Length);return file[at++];}
    }

    private static (byte[] Body,string Ext) ReadCadathKgf(byte[] file,CancellationToken token)
    {
        Need(file.Length>=28 && file.AsSpan().StartsWith("KGF\0"u8));
        int w=I(file,4),h=I(file,8),depth=I(file,12),mode=I(file,16),pixels=PixelCount(w,h);
        Need(depth is 24 or 32 && mode is >=0 and <=5);
        int channels=depth/8,size=pixels*channels;
        byte[] data;
        if(mode<=1)
        {
            Need(size<=file.Length-28);
            data=file.AsSpan(28,size).ToArray();
        }
        else if(mode==2)
        {
            Need(file.Length>=40);
            int controlBits=I(file,28),controlBytes=I(file,32),dataBytes=I(file,36);
            Need(controlBits>0 && controlBytes>0 && controlBytes<=file.Length-40 &&
                controlBits<=8L*controlBytes && dataBytes>=0 && dataBytes<=file.Length-40-controlBytes);
            int at=40+controlBytes;
            int end=dataBytes==0?file.Length:at+dataBytes;
            data=new byte[size];
            for(int i=0,dest=0;dest<size;i++)
            {
                token.ThrowIfCancellationRequested();
                Need(i<controlBits && at<end);
                byte value=file[at++];
                int run=1;
                if((file[40+(i>>3)]&(1<<(i&7)))!=0)
                {
                    Need(at<end);
                    run=Math.Min(file[at++]+3,size-dest);
                }
                data.AsSpan(dest,run).Fill(value);
                dest+=run;
            }
        }
        else
        {
            Need(file.Length>=40);
            int amount=I(file,36);
            Need(amount>0 && amount<=file.Length-40);
            data=ExpandCadathKgf(file.AsSpan(40,amount),size,mode==5?512:256,token);
        }
        if(mode is 0 or 3)return Raster(w,h,data,channels,false,channels==4,token);
        byte[] interleaved=new byte[size];
        for(int c=0;c<channels;c++)
        {
            token.ThrowIfCancellationRequested();
            for(int i=0;i<pixels;i++)
            {
                int at=i*channels+c;
                byte next=data[c*pixels+i];
                if(mode==5 && i>=w)next^=interleaved[at-w*channels];
                interleaved[at]=next;
            }
        }
        return Raster(w,h,interleaved,channels,false,channels==4,token);
    }

    private static byte[] ExpandCadathKgf(ReadOnlySpan<byte> source,int size,int block,CancellationToken token)
    {
        int inAt=0,controlState=0,pixelState=0;
        byte[] pixels=new byte[size],flags=new byte[block/8];
        for(int written=0;written<size;written+=block)
        {
            token.ThrowIfCancellationRequested();
            int flagBytes=flags.Length/8;
            Need(flagBytes<=source.Length-inAt);
            var flagSymbols=source.Slice(inAt,flagBytes);
            inAt+=flagBytes;
            RestoreKgfFlagGroup(source,ref inAt,flagSymbols,flags,ref controlState);
            var slice=pixels.AsSpan(written,Math.Min(block,size-written));
            RestoreKgfFlagGroup(source,ref inAt,flags,slice,ref pixelState);
        }
        return pixels;
    }

    private static void RestoreKgfFlagGroup(ReadOnlySpan<byte> source,ref int offset,ReadOnlySpan<byte> flags,Span<byte> target,ref int prior)
    {
        for(int i=0;i<target.Length;i++)
        {
            if((flags[i/8]&(1<<(i&7)))==0)
            {
                Need(offset<source.Length);
                prior^=source[offset++];
            }
            target[i]=(byte)prior;
        }
    }
}
