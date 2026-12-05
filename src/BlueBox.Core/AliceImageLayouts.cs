namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) AliceJpeg(byte[] data,CancellationToken token)
    {
        Need(data.Length>=36);
        int version=I(data,4),w=I(data,12),h=I(data,16),count=PixelCount(w,h);
        int image=I(data,20),imageSize=I(data,24),alpha=I(data,28),alphaSize=I(data,32);
        Need(version>=0 && (version==0 || data.Length>=40));
        int headers=version==0?36:40;
        byte[] key=Convert.FromHexString("5D91AE874A5641CD83EC4C92B5CB1634");
        byte[] jpg=ReadBlob(image,imageSize);
        Need(HgJpeg.Dimensions(jpg)==(w,h));
        if(alpha==0 || alphaSize==0)return (jpg,".jpg");
        byte[] mask=ReadBlob(alpha,alphaSize);
        int unpacked=version>0?I(data,36):0;
        var opacity=unpacked==0?AliceMask(mask,w,h,token):
            LegacyCompression.Inflate(mask,token,count);
        Need(unpacked==0 || unpacked==count);
        var pixel=HgJpeg.Decode(jpg,w,h);
        for(int i=0;i<opacity.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            pixel[4*i+3]=opacity[i];
        }
        return Encode(w,h,pixel,token);

        byte[] ReadBlob(int pos,int size)
        {
            Need(pos>=headers && size>0 && pos<=data.Length-size);
            var segment=data.AsSpan(pos,size).ToArray();
            for(int i=0;i<Math.Min(segment.Length,key.Length);i++)segment[i]^=key[i];
            return segment;
        }
    }

    private static byte[] AliceMask(byte[] data,int width,int height,CancellationToken token)
    {
        Need(data.Length>=64 && I(data,24)==width && I(data,28)==height);
        int at=I(data,32),pal=I(data,36);
        Need(at>=64 && at<data.Length && pal>=64 && pal<=data.Length-768);
        byte[] index=new byte[width*height];
        int dst=0;
        while(dst<index.Length)
        {
            if((dst&0xffff)<16)token.ThrowIfCancellationRequested();
            int code=Byte();
            if(code<0xf8){index[dst++]=(byte)code;continue;}
            if(code==0xf8){index[dst++]=Byte();continue;}
            Need(code>=0xfc);
            int count=Byte();
            if(code==0xfd)
            {
                int run=count+4;Need(run<=index.Length-dst);
                Array.Fill(index,Byte(),dst,run);dst+=run;
            }
            else if(code==0xfc)
            {
                int run=2*count+6;Need(run<=index.Length-dst);
                byte a=Byte(),b=Byte();
                for(int i=0;i<run;i+=2){index[dst++]=a;index[dst++]=b;}
            }
            else
            {
                int run=count+3,back=code==0xfe?2*width:width;
                Need(back<=dst && run<=index.Length-dst);
                for(int i=0;i<run;i++,dst++)index[dst]=index[dst-back];
            }
        }
        for(int i=0;i<index.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int p=pal+3*index[i];index[i]=(byte)((data[p]+data[p+1]+data[p+2])/3);
        }
        return index;
        byte Byte(){Need(at<data.Length);return data[at++];}
    }

    private static (byte[] Body,string Ext) AliceQuantized(byte[] data,CancellationToken token)
    {
        Need(data.Length>=48);
        int version=I(data,4);Need(version is 0 or 1 or 2);
        int shift=version==0?0:4;
        int w=I(data,16+shift),h=I(data,20+shift),count=PixelCount(w,h);
        int at=version==0?48:I(data,8),rgbSize=I(data,32+shift),alphaSize=I(data,36+shift);
        Need(at>=48 && rgbSize>0 && alphaSize>=0 && at+(long)rgbSize+alphaSize<=data.Length);
        int pitch=(w+1)&~1,rows=(h+1)&~1;
        var planes=LegacyCompression.Inflate(data.AsSpan(at,rgbSize),token,3*pitch*rows);
        var alpha=alphaSize==0?null:LegacyCompression.Inflate(data.AsSpan(at+rgbSize,alphaSize),token,pitch*h);
        var pixels=new byte[4*count];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x++)
            {
                int d=(y*w+x)*4,src=(y&~1)*pitch+2*x+(y&1);
                for(int c=0;c<4;c++)
                {
                    if(c==3 && alpha==null){pixels[d+c]=255;continue;}
                    int v=c==3?alpha![y*pitch+x]:planes[c*pitch*rows+src];
                    if(x==0 && y==0){pixels[d+c]=(byte)v;continue;}
                    int prediction=x==0?pixels[d-4*w+c]:y==0?pixels[d-4+c]:(pixels[d-4+c]+pixels[d-4*w+c])/2;
                    pixels[d+c]=(byte)(prediction-v);
                }
            }
        }
        return Encode(w,h,pixels,token);
    }
}
