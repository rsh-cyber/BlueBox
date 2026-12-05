namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadMasysAg(byte[] input,CancellationToken token)
    {
        Need(input.Length>=63 && input.AsSpan().StartsWith("AGd\0"u8));
        int width=I(input,4),height=I(input,8),count=PixelCount(width,height);
        var streams=new (int Offset,int Length)[6];
        for(int n=0;n<streams.Length;n++)
        {
            int at=I(input,12+8*n),size=I(input,16+8*n);
            Need(size==0 || size>0 && at>=63 && at<=input.Length && size<=input.Length-at);
            streams[n]=(at,size);
        }
        int[] cursor=new int[5];
        byte[] prior=input.AsSpan(60,3).ToArray();
        int channels=streams[5].Length>0?4:3;
        byte[] output=new byte[count*channels];
        for(int y=0;y<height;y++)
        {
            token.ThrowIfCancellationRequested();
            int row=y*width*channels;
            for(int x=0,dest=row;x<width;x++,dest+=channels)
            {
                for(int channel=0;channel<3;channel++)
                {
                    int value=prior[channel];
                    if(Take(0,1)!=0)value=Take(4,8);
                    else if(Take(2,1)==0)
                    {
                        int delta=Take(3,4)+1;
                        value+=Take(1,1)==0?delta:-delta;
                    }
                    output[dest+channel]=prior[channel]=(byte)value;
                }
            }
            output.AsSpan(row,3).CopyTo(prior);
        }
        if(channels==3)return Raster(width,height,output,3,false,false,token);
        var (pos,length)=streams[5];
        int end=pos+length;
        for(int pixel=0;pixel<count;)
        {
            token.ThrowIfCancellationRequested();
            Need(pos<end);
            int value=input[pos++],repeat=1;
            if(value>=128)
            {
                Need(pos<=end-2);
                value&=127;
                repeat=U(input,pos);
                pos+=2;
            }
            Need(repeat>0 && repeat<=count-pixel);
            byte alpha=(byte)Math.Min(255,255*value/64);
            for(int i=0;i<repeat;i++,pixel++)output[pixel*4+3]=alpha;
        }
        return Encode(width,height,output,token);

        int Take(int stream,int width)
        {
            int bit=cursor[stream];
            var (at,length)=streams[stream];
            Need((bit>>3)<length);
            cursor[stream]+=width;
            return (input[at+(bit>>3)]>>(bit&7))&((1<<width)-1);
        }
    }
}
