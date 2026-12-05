namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static (byte[] Body,string Ext) ReadLilimAbm(byte[] bytes,CancellationToken token)
    {
        Need(bytes.Length>=70);
        int w=I(bytes,18),h=I(bytes,22),size=PixelCount(w,h);
        int mode=(short)U(bytes,28);
        var input=bytes.AsSpan();
        int at=mode==1?I(bytes,66):I(bytes,10);
        Need(at>=54 && at<bytes.Length);
        if(mode==1)
        {
            Need(3L*size<=bytes.Length-at);
            return Raster(w,h,input.Slice(at,size*3),3,false,false,token);
        }

        if(mode is 8 or -8)
        {
            Need(at>=54+1024);
            ReadOnlySpan<byte> palette=input.Slice(54,1024);
            if(mode==8)
            {
                Need(size<=input.Length-at);
                return FromPalette(w,h,input.Slice(at,size),palette,w,token,false);
            }
            byte[] indices=new byte[size],alpha=new byte[size];
            ExpandLilimRuns(bytes.AsSpan(at),indices,alpha,token);
            byte[] result=new byte[size*4];
            for(int i=0;i<size;i++)
            {
                if((i&0x3fff)==0)token.ThrowIfCancellationRequested();
                palette.Slice(indices[i]*4,3).CopyTo(result.AsSpan(4*i));
                result[4*i+3]=alpha[i];
            }
            return Encode(w,h,result,token);
        }

        Need(mode is 24 or 32);
        if(mode==24)
        {
            byte[] pixels=new byte[size*3];
            ExpandLilimRuns(bytes.AsSpan(at),pixels,Span<byte>.Empty,token);
            return Raster(w,h,pixels,3,false,false,token);
        }
        return Encode(w,h,ExpandLilimBgra(bytes.AsSpan(at),size,token),token);
    }

    internal static byte[] LilimDelta(byte[] bytes,byte[] original,CancellationToken token)
    {
        byte[] data=original.ToArray();
        ExpandLilimRuns(bytes,data,Span<byte>.Empty,token);
        return data;
    }

    internal static byte[] PackedBgrPng(int width,int height,byte[] pixels,CancellationToken token)=>
        Raster(width,height,pixels,3,false,false,token).Body;

    private static void ExpandLilimRuns(ReadOnlySpan<byte> data,Span<byte> output,Span<byte> opacity,CancellationToken token)
    {
        int read=0,write=0;
        while(write<output.Length)
        {
            token.ThrowIfCancellationRequested();
            int command=Next(data,ref read);
            int length=command is 0 or 255?Next(data,ref read):1;
            Need(length<=output.Length-write);
            if(command!=0)
            {
                Need(length<=data.Length-read);
                data.Slice(read,length).CopyTo(output[write..]);
                if(!opacity.IsEmpty)opacity.Slice(write,length).Fill((byte)command);
                read+=length;
            }
            write+=length;
        }
    }

    private static byte[] ExpandLilimBgra(ReadOnlySpan<byte> data,int pixels,CancellationToken token)
    {
        var output=new byte[pixels*4];
        int read=0,i=0,components=pixels*3;
        while(i<components)
        {
            token.ThrowIfCancellationRequested();
            int command=Next(data,ref read);
            int count=command is 0 or 255?Next(data,ref read):1;
            Need(count<=components-i);
            for(int n=0;n<count;n++,i++)
            {
                if(command==0)continue;
                int current=i/3*4+i%3;
                output[current]=(byte)Next(data,ref read);
                if(i%3==2)output[current+1]=(byte)command;
            }
        }
        return output;
    }

    private static int Next(ReadOnlySpan<byte> data,ref int offset)
    {
        Need(offset<data.Length);
        return data[offset++];
    }
}
