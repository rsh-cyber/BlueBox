namespace BlueBox.Core;

internal static partial class LegacyPictures
{
    private static byte[] ReadQsoftBpe(byte[] data,CancellationToken token)
    {
        int count=I(data,0);
        Need(count is >=54 and <=MaxBytes);
        var result=new byte[count];
        Span<byte> left=stackalloc byte[256],right=stackalloc byte[256],pending=stackalloc byte[1024];
        int read=4,write=0;
        long work=4L*count+4L*data.Length;
        while(write<count)
        {
            token.ThrowIfCancellationRequested();
            for(int i=0;i<256;i++)left[i]=(byte)i;
            int codeIndex=0;
            while(codeIndex<256)
            {
                Need(read<data.Length);
                int cmd=data[read++];
                if(cmd>=128)
                {
                    codeIndex+=cmd-127;
                    if(codeIndex>=256){Need(codeIndex==256);break;}
                    cmd=0;
                }
                Need(cmd+1<=256-codeIndex);
                int end=codeIndex+cmd+1;
                while(codeIndex<end)
                {
                    Need(read<data.Length);
                    byte symbol=left[codeIndex]=data[read++];
                    if(symbol!=codeIndex){Need(read<data.Length);right[codeIndex]=data[read++];}
                    codeIndex++;
                }
            }
            Need(read<=data.Length-2);
            int size=Be(data,read);
            read+=2;
            Need(size<=data.Length-read);
            int limit=read+size;
            int waiting=0;
            while(read<limit || waiting>0)
            {
                if((work&0x3fff)==0)token.ThrowIfCancellationRequested();
                Need(work-->0);
                byte v=waiting>0?pending[--waiting]:data[read++];
                if(left[v]==v)
                {
                    Need(write<result.Length);
                    result[write++]=v;
                }
                else
                {
                    Need(waiting+2<=pending.Length);
                    pending[waiting++]=right[v];
                    pending[waiting++]=left[v];
                }
            }
        }
        return result;
    }

    private static byte[] ReadLzsBitmap(byte[] b,CancellationToken token)
    {
        Need(b.Length>=28 && b.AsSpan().StartsWith("LZSS"u8));
        if((b[12]&7)==0)return b[28..];
        int size=I(b,8);
        Need(size is >=66 and <=MaxBytes);
        var output=new byte[size];
        int read=16,write=0;
        while(write<size)
        {
            token.ThrowIfCancellationRequested();
            Need(read<b.Length);
            int flags=b[read++];
            for(int i=128;i>0 && write<size;i>>=1)
            {
                Need(read<b.Length);
                if((flags&i)!=0){output[write++]=b[read++];continue;}
                Need(read<=b.Length-2);
                int field=U(b,read),distance=field>>4,length=field&15;
                read+=2;
                if(length==15)
                {
                    Need(read<b.Length);
                    length=b[read++]+(distance==0?31:18);
                }
                else length+=distance==0?16:3;
                length=Math.Min(length,size-write);
                if(distance==0)
                {
                    Need(length<=b.Length-read);
                    b.AsSpan(read,length).CopyTo(output.AsSpan(write));
                    read+=length;
                }
                else
                {
                    Need(distance<=write);
                    for(int j=0;j<length;j++)output[write+j]=output[write+j-distance];
                }
                write+=length;
            }
        }
        return output[12..];
    }
}
