namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadKeroKgd(byte[] input,CancellationToken token)
    {
        Need(input.Length>=24);
        int depth=U(input,6),w=I(input,8),h=I(input,12),count=PixelCount(w,h),alpha=I(input,16);
        Need(depth is 8 or 24 && (alpha==0 || alpha>=count));
        int table=depth==8?1024:0,channels=depth/8;
        Need(24L+alpha+table+(long)channels*count<=input.Length);
        var colors=input.AsSpan(24+alpha,table);
        var plane=input.AsSpan(24+alpha+table,channels*count);
        if(alpha==0)
            return depth==8?FromPalette(w,h,plane,colors,w,token,false):Raster(w,h,plane,3,false,false,token);
        byte[] output=new byte[4*count];
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            var bgr=depth==8?colors.Slice(4*plane[i],3):plane.Slice(3*i,3);
            bgr.CopyTo(output.AsSpan(4*i,3));
            output[4*i+3]=(byte)(255-input[24+i]);
        }
        return Encode(w,h,output,token);
    }

    private static (byte[] Body,string Ext) ReadForestMask(byte[] input,CancellationToken token)
    {
        int count=I(input,4);
        Need(count is >0 and <=200000 && 12L+4*count<=input.Length);
        int start=0;
        for(int i=0;i<count && start==0;i++)start=I(input,12+4*i);
        Need(start>=12+4*count && start<=input.Length-16);
        int w=I(input,start),h=I(input,start+4),pixels=PixelCount(w,h);
        Need(start+16+4L*h<=input.Length);
        byte[] output=new byte[pixels];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            int at=I(input,start+16+4*y),remaining=w,dest=y*w;
            Need(at>=start+16+4L*h && at<input.Length);
            while(remaining>0)
            {
                Need(at<input.Length);
                int skipped=input[at++];
                if(skipped==255)
                {
                    Need(at<=input.Length-2);
                    skipped=U(input,at);at+=2;
                }
                Need(skipped<=remaining);
                remaining-=skipped;
                if(remaining==0)break;
                Need(at<input.Length);
                int length=input[at++];
                if(length==0)
                {
                    Need(at<=input.Length-2);
                    length=U(input,at);at+=2;
                }
                Need(length>0 && length<=remaining && length<=input.Length-at);
                for(int i=0;i<length;i++)
                    output[dest++]=unchecked((byte)(input[at++]+0x57));
                remaining-=length;
            }
        }
        return Gray(w,h,output,false,token);
    }

    internal static (byte[] Body,string Ext) ReadLeafBjr(byte[] input,string filename,CancellationToken token)
    {
        Need(input.Length>=54 && input.AsSpan().StartsWith("BM"u8));
        int w=I(input,18),height=I(input,22),h=Math.Abs(height),depth=U(input,28),start=I(input,10);
        PixelCount(w,h);
        Need(depth is 8 or 24 or 32 && I(input,14)>=40 && start>=14L+I(input,14) && I(input,30)==0);
        int stride=(w*(depth/8)+3)&~3;
        Need(start<=input.Length-(long)stride*h);
        var name=DataJson.Japanese.GetBytes(Path.GetFileName(filename));
        int lineKey=0,even=255,odd=0;
        foreach(byte value in name){lineKey^=value;even+=value;odd-=value;}
        var colors=new byte[stride*h];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            lineKey+=7;
            int from=start+lineKey%h*stride,outAt=y*stride;
            for(int x=0;x<stride;x++)
                colors[outAt+x]=unchecked((byte)((x&1)==0?even-input[from+x]:odd+input[from+x]));
        }
        if(depth!=8)return Raster(w,h,colors,depth/8,height>0,false,token,stride);
        var gray=new byte[w*h];
        for(int y=0;y<h;y++)colors.AsSpan(stride*y,w).CopyTo(gray.AsSpan(w*y,w));
        return Gray(w,h,gray,height>0,token);
    }

    private static (byte[] Body,string Ext) ReadSystem21Bet(byte[] input,bool compressed,CancellationToken token)
    {
        if(compressed)
        {
            Need(input.Length>14 && input.AsSpan().StartsWith(new byte[]{83,90,68,68,0x88,0xf0,0x27,0x33}));
            input=LegacyCompression.Lzss(input.AsSpan(14),token,fill:32,ringStart:0xff0,budget:MaxBytes);
        }
        Need(input.Length>=10);
        int w=I(input,0),h=I(input,4),depth=U(input,8),n=PixelCount(w,h);
        int at=depth==8?1034:10;
        Need(depth is 8 or 24 && (long)at+n*(depth/8)<=input.Length);
        var raw=input.AsSpan(at,n*(depth/8));
        for(int i=0;i<raw.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            raw[i]^=255;
        }
        return depth==8?FromPalette(w,h,raw,input.AsSpan(10,1024),w,token):
            Raster(w,h,raw,3,true,false,token);
    }

    private static byte[] ReadDarkNiteBitmap(byte[] input,CancellationToken token)
    {
        int length=input[2]|input[3]<<8|input[4]<<16;
        Need(length is >=54 and <=MaxBytes);
        var output=new byte[length];
        byte[] ring=new byte[16384];
        ReadOnlySpan<byte> sizes=[3,4,5,6,7,8,9,10,11,12,14,16,24,32,64,128];
        int read=8,write=0;
        while(write<length)
        {
            token.ThrowIfCancellationRequested();
            Need(read<input.Length);
            int control=input[read++];
            for(int bit=7;bit>=0 && write<length;bit--)
            {
                Need(read<input.Length);
                if((control&(1<<bit))==0)Put(input[read++]);
                else
                {
                    Need(read<=input.Length-2);
                    int a=input[read++],b=input[read++];
                    int from=write-(16*b+(a>>4)),count=Math.Min(sizes[a&15],length-write);
                    for(int i=0;i<count;i++)Put(ring[from++&16383]);
                }
            }
        }
        return output;

        void Put(byte value)
        {
            ring[write&16383]=value;
            output[write++]=value;
        }
    }

    private static byte[] ReadTriangleBitmap(byte[] input,CancellationToken token)
    {
        int length=I(input,4)^0x65641538;
        Need(length>=54);
        return ExpandTriangle(input.AsSpan(8),length,token);
    }

    internal static byte[] ExpandTriangle(ReadOnlySpan<byte> input,int length,CancellationToken token)
    {
        Need(length is >0 and <=MaxBytes);
        byte[] output=new byte[length];
        int read=0,write=0,key=127,previous=0;
        uint flags=0;
        while(write<length)
        {
            if((write&0xfff)==0)token.ThrowIfCancellationRequested();
            bool reference=(flags&0x80000000)!=0;
            flags<<=1;
            if(flags==0)
            {
                Need(read<=input.Length-4);
                flags=unchecked((uint)I(input,read));
                reference=(flags&0x80000000)!=0;
                flags<<=1;read+=4;
            }
            if(!reference)
            {
                Need(read<input.Length);
                previous=key;key^=input[read++];
                output[write++]=(byte)key;
                continue;
            }
            Need(read<=input.Length-2);
            int item=unchecked(U(input,read)+(int)flags);
            read+=2;
            int lengthCode=(item>>12)&15;
            if(lengthCode==0)
            {
                Need(read<input.Length);
                lengthCode=(previous+input[read++])&255;
                Need(lengthCode!=0);
                lengthCode+=15;
            }
            int distance=1+(item&4095),amount=Math.Min(lengthCode+2,length-write);
            Need(distance<=write);
            int next=write+amount;
            for(;write<next;write++)output[write]=output[write-distance];
        }
        return output;
    }
}
