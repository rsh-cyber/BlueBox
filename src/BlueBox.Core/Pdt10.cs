namespace BlueBox.Core;

internal static class Pdt10
{
    public static PgdRaster Decode(byte[] file,CancellationToken token)
    {
        if(file.Length<32 || !file.AsSpan().StartsWith("PDT10"u8))throw new InvalidDataException("需要 PDT10 文件头。");
        int width=BitConverter.ToInt32(file,12),height=BitConverter.ToInt32(file,16);
        int mask=BitConverter.ToInt32(file,28);
        if(width<=0||height<=0||(long)width*height>16000000||mask<0||mask>file.Length||mask is >0 and <32)
            throw new InvalidDataException("PDT 尺寸或蒙版偏移无效。");
        var pixels=new byte[width*height*4];
        void Plane(int pos,int limit,bool alpha)
        {
            int written=0,total=width*height;
            byte Read(){if(pos>=limit)throw new InvalidDataException("PDT 像素流截断。");return file[pos++];}
            while(written<total){
                token.ThrowIfCancellationRequested();
                int flags=Read();
                for(int bit=128;bit>0&&written<total;bit>>=1){
                    int dest=written*4;
                    if((flags&bit)!=0){
                        if(alpha)pixels[dest+3]=Read();
                        else {pixels[dest]=Read();pixels[dest+1]=Read();pixels[dest+2]=Read();pixels[dest+3]=255;}
                        written++;continue;
                    }
                    int low=Read(),high=Read(),word=low+256*high;
                    int distance=alpha?high+1:(word>>4)+1;
                    int count=alpha?low+2:(word&15)+1;
                    if(distance>written||count>total-written)throw new InvalidDataException("PDT 回溯范围无效。");
                    for(int i=0;i<count;i++,written++){
                        dest=written*4;int src=(written-distance)*4;
                        if(alpha)pixels[dest+3]=pixels[src+3];else Buffer.BlockCopy(pixels,src,pixels,dest,4);
                    }
                }
            }
        }
        Plane(32,mask==0?file.Length:mask,false);
        if(mask!=0)Plane(mask,file.Length,true);
        return new(){Width=width,Height=height,Bgra=pixels};
    }
}