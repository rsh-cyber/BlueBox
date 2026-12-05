using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadAdobeComposite(byte[] input,CancellationToken token)
    {
        Need(input.Length>=40 && input.AsSpan().StartsWith("8BPS"u8) && BigWord(input,4)==1);
        int channels=BigWord(input,12),w=BinaryPrimitives.ReadInt32BigEndian(input.AsSpan(18)),
            h=BinaryPrimitives.ReadInt32BigEndian(input.AsSpan(14)),depth=BigWord(input,22),mode=BigWord(input,24);
        int count=PixelCount(w,h);
        Need(w<=30000 && h<=30000 && channels is >=1 and <=56);
        Need((mode==3 && depth==8 && channels>=3) ||
            (mode==1 && channels==1 && depth is 8 or 16) || (mode==0 && channels==1 && depth==1));
        int stride=depth==1?(w+7)/8:w*(depth/8);
        int planeBytes=checked(stride*h),total=checked(planeBytes*channels);
        Need(total<=MaxBytes);

        int start=26;
        for(int i=0;i<3;i++)
        {
            Need(start<=input.Length-4);
            int bytes=BinaryPrimitives.ReadInt32BigEndian(input.AsSpan(start));
            Need(bytes>=0 && bytes<=input.Length-start-4);
            start+=4+bytes;
        }
        Need(start<=input.Length-2);
        int method=BigWord(input,start);start+=2;
        ReadOnlySpan<byte> decoded;
        if(method==0)
        {
            Need(input.Length-start==total);
            decoded=input.AsSpan(start);
        }
        else if(method==1)
        {
            int rows=channels*h,at=start+rows*2;
            Need(at<=input.Length);
            byte[] output=new byte[total];
            for(int i=0;i<rows;i++)
            {
                token.ThrowIfCancellationRequested();
                int size=BigWord(input,start+2*i);
                Need(size>0 && size<=input.Length-at);
                UnpackAdobeRow(input.AsSpan(at,size),output.AsSpan(i*stride,stride));
                at+=size;
            }
            Need(at==input.Length);
            decoded=output;
        }
        else throw new InvalidDataException("PSD 合并图像的 ZIP 压缩待核。");

        if(mode==1 && depth==8)return Gray(w,h,decoded,false,token);
        if(mode!=3)
        {
            byte[] luminance=new byte[count];
            for(int y=0;y<h;y++)
            {
                token.ThrowIfCancellationRequested();
                var row=decoded.Slice(y*stride,stride);
                for(int x=0;x<w;x++)
                {
                    luminance[y*w+x]=depth==1?(byte)((row[x/8]&(128>>(x&7)))==0?0:255):
                        (byte)((BigWord(row,2*x)*255+32767)/65535);
                }
            }
            return Gray(w,h,luminance,false,token);
        }

        byte[] bgra=new byte[count*4];
        for(int i=0,dest=0;i<count;i++,dest+=4)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            bgra[dest]=decoded[2*planeBytes+i];
            bgra[dest+1]=decoded[planeBytes+i];
            bgra[dest+2]=decoded[i];
            bgra[dest+3]=channels==4?decoded[3*planeBytes+i]:(byte)255;
        }
        return Encode(w,h,bgra,token);
    }

    private static void UnpackAdobeRow(ReadOnlySpan<byte> data,Span<byte> output)
    {
        int at=0,dest=0;
        while(at<data.Length)
        {
            int control=(sbyte)data[at++];
            if(control==-128)continue;
            if(control<0)
            {
                int length=1-control;
                Need(at<data.Length && length<=output.Length-dest);
                output.Slice(dest,length).Fill(data[at++]);
                dest+=length;
            }
            else
            {
                int length=control+1;
                Need(length<=data.Length-at && length<=output.Length-dest);
                data.Slice(at,length).CopyTo(output[dest..]);
                at+=length;
                dest+=length;
            }
        }
        Need(dest==output.Length);
    }
}
