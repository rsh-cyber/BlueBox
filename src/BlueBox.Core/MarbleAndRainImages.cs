namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static bool MarblePrsHeader(ReadOnlySpan<byte> data,long size)=>
        data.Length>=16 && data.StartsWith("YB"u8) && data[3] is 3 or 4 &&
        I(data,4)>0 && I(data,4)<=size-16 && U(data,12)>0 && U(data,14)>0;

    private static (byte[] Body,string Ext) ReadMarblePrs(byte[] input,CancellationToken token)
    {
        int w=U(input,12),h=U(input,14),depth=input[3],size=PixelCount(w,h)*depth;
        int at=16,end=checked(16+I(input,4)),outAt=0,control=0,mask=0;
        Need(end<=input.Length);
        byte[] pixels=new byte[size];
        while(outAt<size)
        {
            if(mask==0)
            {
                token.ThrowIfCancellationRequested();
                control=Take();
                mask=128;
            }
            int code=Take();
            if((control&mask)==0) pixels[outAt++]=(byte)code;
            else if((code&0x80)==0 && (code&3)==3)
            {
                int literal=(code>>2)+9;
                Need(literal<=size-outAt && literal<=end-at);
                input.AsSpan(at,literal).CopyTo(pixels.AsSpan(outAt));
                at+=literal;
                outAt+=literal;
            }
            else
            {
                int count,distance;
                if((code&0x80)==0)
                {
                    count=(code&3)+2;
                    distance=(code>>2)+1;
                }
                else
                {
                    int word=((code&63)<<8)|Take();
                    if((code&0x40)!=0)
                    {
                        int field=Take();
                        count=field switch {0xfe=>1024,0xff=>4096,_=>field+3};
                        distance=word+1;
                    }
                    else
                    {
                        count=(word&15)+3;
                        distance=(word>>4)+1;
                    }
                }
                Need(distance<=outAt);
                count=Math.Min(count,size-outAt);
                for(int i=0;i<count;i++,outAt++)pixels[outAt]=pixels[outAt-distance];
            }
            mask>>=1;
        }
        if((input[2]&128)!=0)
        {
            for(int i=depth;i<pixels.Length;i++)
            {
                if((i&65535)==0)token.ThrowIfCancellationRequested();
                pixels[i]=(byte)(pixels[i]+pixels[i-depth]);
            }
        }
        bool alpha=depth==4;
        if(alpha && pixels[3]!=255)
        {
            alpha=false;
            for(int i=7;i<pixels.Length;i+=4)alpha|=pixels[i]!=pixels[3];
        }
        return Raster(w,h,pixels,depth,false,alpha,token);

        int Take()
        {
            Need(at<end);
            return input[at++];
        }
    }

    internal static bool RainCgdHeader(ReadOnlySpan<byte> input,long length)
    {
        if(input.Length<44)return false;
        int w=I(input,4),h=I(input,8),end=I(input,0),blocks=I(input,32),rgb16=I(input,36),rgb24=I(input,40);
        return w>0 && h>0 && (long)w*h<=MaxPixels && end<=length && rgb16>=44 && rgb24>=rgb16 && end>=rgb24 &&
            (blocks==0 || blocks==44 && w%8==0 && h%8==0);
    }

    internal static (byte[] Body,string Ext) ReadRainCgd(byte[] input,CancellationToken token)
    {
        Need(RainCgdHeader(input,input.Length));
        int w=I(input,4),h=I(input,8),size=PixelCount(w,h),end=I(input,0),stride=w*3;
        int block=I(input,32),start16=I(input,36),start24=I(input,40);
        if(block==0)
        {
            Need(start16==44 && end-start24==3*size);
            return Raster(w,h,input.AsSpan(start24,size*3),3,false,false,token);
        }
        int columns=w/8,rows=h/8;
        Need(start16==44+8*columns*rows);
        var pixels=new byte[3*size];
        int offset=44,src=start24;
        for(int y=0;y<rows;y++)
        {
            token.ThrowIfCancellationRequested();
            int dst=8*y*stride,limit=dst+8*stride;
            int x=0;
            while(x<columns)
            {
                Need(offset<=start16-8);
                int descriptor=I(input,offset),count=descriptor>>8&255,mode=descriptor>>16;
                Need(count>0 && count<=columns-x && mode is >=0 and <=3);
                int rowWidth=mode==0?0:mode==1?24:32;
                int bytes=8*count*rowWidth;
                Need(bytes<=end-src && bytes<=limit-dst);
                input.AsSpan(src,bytes).CopyTo(pixels.AsSpan(dst,bytes));
                src+=bytes;
                dst+=bytes;
                x+=count;
                offset+=8*count;
            }
        }
        Need(src==end && offset==start16);
        return Raster(w,h,pixels,3,false,false,token);
    }
}
