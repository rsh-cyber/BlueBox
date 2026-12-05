namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static byte DecodeXmgByte(byte value,int i)=>unchecked((byte)((value-7*i)^0xf3));

    private static (byte[] Body,string Ext) ReadZyxXmg(byte[] b,CancellationToken token)
    {
        Need(b.Length>780);
        Span<byte> header=stackalloc byte[12];
        for(int i=0;i<header.Length;i++)header[i]=DecodeXmgByte(b[i],i);
        int w=U(header,4),h=U(header,6);
        Need(w<32768 && h<32768);
        int count=PixelCount(w,h);
        var palette=new byte[768];
        for(int i=0;i<palette.Length;i++)palette[i]=DecodeXmgByte(b[i+12],i+12);
        var plane=ReadIndexedCommands(b,780,count,w,token);
        return IndexedColors(w,h,plane,ReadStillPalette(palette,256,3,true),token);
    }

    private static (byte[] Body,string Ext) ReadGameSystemCgd(byte[] b,CancellationToken token)
    {
        int w=I(b,4),h=I(b,8),count=PixelCount(w,h);
        byte[] pixels=new byte[count*3];
        int read=16,at=0;
        byte blue=0,green=0,red=0;
        while(at<pixels.Length)
        {
            token.ThrowIfCancellationRequested();
            Need(read<b.Length);
            int command=b[read++];
            if(command==255)break;
            if(command>=192)
            {
                int span=3*(command-191);
                Need(span<=pixels.Length-at && span<=b.Length-read);
                b.AsSpan(read,span).CopyTo(pixels.AsSpan(at,span));
                at+=span;read+=span;
                blue=pixels[at-3];green=pixels[at-2];red=pixels[at-1];
                continue;
            }
            int n=command>=128?command-127:1;
            if(command<128)
            {
                Need(read<b.Length);
                int diff=command*256+b[read++];
                blue=unchecked((byte)(blue+SignedBits(diff,5)));
                green=unchecked((byte)(green+SignedBits(diff>>5,5)));
                red=unchecked((byte)(red+SignedBits(diff>>10,5)));
            }
            Need(3*n<=pixels.Length-at);
            while(n-->0)
            {
                pixels[at++]=blue;pixels[at++]=green;pixels[at++]=red;
            }
        }
        return Raster(w,h,pixels,3,true,false,token);
    }

    private static int SignedBits(int value,int bits)
    {
        int half=1<<(bits-1);
        return ((value&(2*half-1))^half)-half;
    }

    private static (byte[] Body,string Ext) ReadRSystemRsg(byte[] b,CancellationToken token)
    {
        int w=U(b,4),h=U(b,6),count=PixelCount(w,h),commands=I(b,8);
        Need(commands>0 && commands<=b.Length-12);
        var output=new byte[count*4];
        int read=12,pixel=0;
        for(int i=0;i<commands;i++)
        {
            token.ThrowIfCancellationRequested();
            Need(read<b.Length);
            int mode=b[read]>>4,n=1+(b[read++]&15),length=4*n;
            Need(n<=count-pixel);
            if(mode==0)
            {
                Need(3*n<=b.Length-read);
                for(int j=0;j<n;j++,read+=3,pixel++)b.AsSpan(read,3).CopyTo(output.AsSpan(4*pixel));
                continue;
            }
            if(mode is 1 or 4)
            {
                int src=4*pixel;
                if(mode==1)
                {
                    Need(read<=b.Length-3);
                    b.AsSpan(read,3).CopyTo(output.AsSpan(src));read+=3;
                }
                else
                {
                    Need(read<=b.Length-2);
                    int delta=U(b,read);
                    read+=2;
                    Need(delta>0 && delta<=pixel);
                    src=4*(pixel-delta);
                }
                for(int dst=4*pixel;dst<4*pixel+length;dst+=4)output.AsSpan(src,3).CopyTo(output.AsSpan(dst));
                pixel+=n;
                continue;
            }
            Need(mode==8 && pixel>0 && 2*n<=b.Length-read);
            for(int j=0;j<n;j++,pixel++,read+=2)
            {
                int diff=U(b,read),at=4*pixel;
                output[at]=unchecked((byte)(output[at-4]+SignedBits(diff>>11,5)));
                output[at+1]=unchecked((byte)(output[at-3]+SignedBits(diff>>6,5)));
                output[at+2]=unchecked((byte)(output[at-2]+SignedBits(diff,6)));
            }
        }
        Need(pixel==count);
        return Raster(w,h,output,4,false,false,token);
    }

    private static byte[] ReadMelodyBitmap(byte[] b,CancellationToken token)
    {
        int size=I(b,8);
        Need(size is >=62 and <=MaxBytes);
        var wire=new ArchiveLittleBits(b.AsSpan(12));
        var memory=new byte[4096];
        var output=new byte[size];
        int at=0,slot=1;
        while(at<size)
        {
            if((at&0x3fff)==0)token.ThrowIfCancellationRequested();
            if(wire.Take(1)!=0)
            {
                output[at++]=memory[slot++&4095]=(byte)wire.Take(8);
                continue;
            }
            int read=wire.Take(12),n=2+wire.Take(4);
            Need(n<=size-at);
            while(n-->0)output[at++]=memory[slot++&4095]=memory[read++&4095];
        }
        int name=output.AsSpan().IndexOf((byte)0);
        Need(name>=0 && name<=size-8);
        int table=(name&~3)+4;
        Need(table<=size-4);
        int count=I(output,table);
        long start=table+4+16L*count;
        Need(count>=0 && start<=size-54 && output.AsSpan((int)start).StartsWith("BM"u8));
        int length=I(output,(int)start+2);
        Need(length>=54 && length<=size-start);
        return output.AsSpan((int)start,length).ToArray();
    }

    private static (byte[] Body,string Ext) ReadBrownieNgc(byte[] b,CancellationToken token)
    {
        int w=I(b,20),h=I(b,24),count=PixelCount(w,h),modeBytes=I(b,28),read=32,stride=w*3;
        Need(modeBytes>=0 && modeBytes<=(stride+7)/8+16);
        byte[] pixels=new byte[3*count];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            Need(read<b.Length);
            int command=b[read++],row=y*stride;
            if(command==0)
            {
                Need(y>0);
                pixels.AsSpan(row-stride,stride).CopyTo(pixels.AsSpan(row));
                continue;
            }
            if(command==2)
            {
                Need(modeBytes>0 && modeBytes<=b.Length-read);
                int flags=read;
                read+=modeBytes;
                for(int i=0;i<Math.Min(stride,8*modeBytes);i++)
                {
                    if((b[flags+i/8]&(128>>(i&7)))!=0)
                    {
                        Need(read<b.Length);
                        pixels[row+i]=b[read++];
                    }
                    else
                    {
                        Need(y>0);
                        pixels[row+i]=pixels[row+i-stride];
                    }
                }
                continue;
            }
            if(command==3)
            {
                for(int lane=0;lane<3;lane++)
                {
                    int x=0;
                    while(x<w || y<h-1)
                    {
                        Need(read<b.Length);
                        int n=b[read++];
                        bool repeat=n!=0;
                        if(!repeat)
                        {
                            Need(read<b.Length);
                            n=b[read++];
                            if(n==0)break;
                        }
                        Need(n<=w-x && (repeat?1:n)<=b.Length-read);
                        byte value=repeat?b[read++]:(byte)0;
                        while(n-->0)pixels[row+(x++)*3+lane]=repeat?value:b[read++];
                    }
                }
                continue;
            }
            Need(stride<=b.Length-read);
            b.AsSpan(read,stride).CopyTo(pixels.AsSpan(row));
            read+=stride;
        }
        return Raster(w,h,pixels,3,true,false,token);
    }

    private static (byte[] Body,string Ext) ReadArtelMrl(byte[] b,CancellationToken token)
    {
        int w=I(b,16),h=I(b,20),count=PixelCount(w,h),depth=U(b,12);
        bool alpha=(b[8]&8)!=0;
        if(depth==3 && alpha)depth=4;
        Need(depth==1 && !alpha || depth==3 && !alpha || depth==4 && alpha);
        int first=depth==1?1048:24;
        Need(first<b.Length);
        var planes=new byte[count*depth];
        byte carry=0;
        int read=first,dst=0;
        while(dst<planes.Length)
        {
            token.ThrowIfCancellationRequested();
            Need(read<b.Length);
            byte sample=(byte)(b[read]^(byte)(8+read-first));
            read++;
            if(sample!=0)
            {
                carry^=sample;
                planes[dst++]=carry;
                continue;
            }
            int n=1,value;
            do
            {
                Need(read<b.Length);
                value=b[read]^(byte)(8+read-first);
                read++;
                n=checked(n+value);
                Need(n<=planes.Length-dst);
            }while(value==255);
            planes.AsSpan(dst,n).Fill(carry);
            dst+=n;
        }
        if(depth==1)
            return IndexedColors(w,h,StripRasterPadding(planes,w,h,w,token,true),ReadStillPalette(b.AsSpan(24,1024),256,4),token);
        var output=new byte[planes.Length];
        for(int lane=0;lane<depth;lane++)
            for(int i=0;i<count;i++)
            {
                if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                output[i*depth+lane]=planes[lane*count+i];
            }
        return Raster(w,h,output,depth,true,alpha,token);
    }
}
