namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static byte[] DecodeSecondaryPayload(byte[] packed,Entry entry,CancellationToken token)
    {
        switch(entry.Method)
        {
            case Storage.ButterflyRle:return DecodeButterfly(packed,entry.Expanded,token);
            case Storage.UmeScriptLz:return DecodeUmeScript(packed,entry.Expanded,token);
            case Storage.SohfuLz:return DecodeSohfu(packed,entry.Expanded,token);
            case Storage.SophiaHuffman:return DecodeSophia(packed,entry.Expanded,token);
            case Storage.LoggLz:return DecodeLogg(packed,entry.Expanded,token);
            case Storage.RareLz:return DecodeRare(packed,entry.Expanded,token);
            case Storage.ImpFrame:
                MaskArchiveBytes(packed,entry.Buffer!,0,token);
                var shape=entry.Frame!;
                byte[] raw=LegacyCompression.Lzss(packed,token,shape.ByteCount);
                if(shape.Packing==0)
                    for(int i=3;i<raw.Length;i+=4)raw[i]=255;
                return PgdPng.Encode(new(){Width=shape.Width,Height=shape.Height,Bgra=raw},token);
            default:throw new InvalidDataException("未登记的载荷布局");
        }
    }

    private static byte[] DecodeButterfly(ReadOnlySpan<byte> data,int size,CancellationToken token)
    {
        var output=new byte[size];
        for(int pos=0,write=0;write<size;)
        {
            token.ThrowIfCancellationRequested();
            Check(pos<data.Length);
            int op=data[pos++],count;
            if(op<128)
            {
                Check(pos<data.Length);
                int next=data[pos++];
                if(op==127 && next==255)break;
                count=(op>>2)+2;
                int distance=1024-((op&3)*256+next);
                Check(distance<=write && count<=size-write);
                for(int stop=write+count;write<stop;write++)output[write]=output[write-distance];
            }
            else if(op<160)
            {
                count=(op&31)+1;
                Check(count<=size-write && count<=data.Length-pos);
                data.Slice(pos,count).CopyTo(output.AsSpan(write));
                pos+=count;write+=count;
            }
            else if(op<192)
            {
                count=(op&31)+1;
                Check(count<=data.Length-pos && 2*count<=size-write);
                for(int i=0;i<count;i++)
                {
                    output[write++]=0;
                    output[write++]=data[pos++];
                }
            }
            else
            {
                int value=0;
                if(op<224)
                {
                    Check(pos<data.Length);
                    count=(op&31)+2;
                    value=data[pos++];
                }
                else if(op<255)count=(op&31)+1;
                else
                {
                    Check(pos<data.Length);
                    count=32+data[pos++];
                }
                Check(count<=size-write);
                output.AsSpan(write,count).Fill((byte)value);
                write+=count;
            }
        }
        return output;
    }

    private static byte[] DecodeUmeScript(ReadOnlySpan<byte> data,int length,CancellationToken token)
    {
        byte[] output=new byte[length];
        int pos=0,write=0;
        while(write<length)
        {
            token.ThrowIfCancellationRequested();
            Check(pos<data.Length);
            int flags=data[pos++];
            for(int bit=7;bit>=0 && write<length;bit--)
            {
                Check(pos<data.Length);
                if((flags&(1<<bit))==0)
                {
                    output[write++]=(byte)(data[pos++]^0x42);
                    continue;
                }
                Check(pos<=data.Length-2);
                int lo=data[pos++],hi=data[pos++],distance=(hi<<4)|(lo>>4),count=(lo&15)+3;
                if(distance==0)
                {
                    output.AsSpan(write).Fill(0x42);
                    return output;
                }
                Check(distance<=write && count<=length-write);
                for(int end=write+count;write<end;write++)output[write]=output[write-distance];
            }
        }
        return output;
    }

    private static byte[] DecodeSohfu(ReadOnlySpan<byte> data,int length,CancellationToken token)
    {
        byte[] output=new byte[length],ring=new byte[4096];
        int at=0,write=0;
        while(write<length)
        {
            token.ThrowIfCancellationRequested();
            Check(at<data.Length);
            int flags=data[at++];
            for(int bit=0;bit<8 && write<length;bit++)
            {
                Check(at<data.Length);
                if((flags&(1<<bit))==0)
                {
                    Push(data[at++]);
                    continue;
                }
                Check(at<=data.Length-2);
                int lo=data[at++],hi=data[at++],position=write+(hi<<4)+(lo>>4),count=(lo&15)+3;
                Check(count<=length-write);
                for(int i=0;i<count;i++)Push(ring[position++&4095]);
            }
        }
        return output;

        void Push(byte value)
        {
            ring[write&4095]=value;
            output[write++]=value;
        }
    }

    private static byte[] DecodeSophia(ReadOnlySpan<byte> data,int length,CancellationToken token)
    {
        Check(data.Length>=12 && U32(data[8..])==length);
        int root=Signed(U32(data)),extra=Signed(U32(data[4..]));
        long count=(long)root+extra-255;
        Check(root is >=0 and <512 && count is >0 and <=512 && 12+12*count<=data.Length);
        Span<int> left=stackalloc int[512],right=stackalloc int[512];
        left.Fill(-2);
        right.Fill(-2);
        int at=12;
        for(int i=0;i<count;i++,at+=12)
        {
            int node=Signed(U32(data[at..]));
            int a=unchecked((int)U32(data[(at+4)..])),b=unchecked((int)U32(data[(at+8)..]));
            Check(node is >=0 and <512 && left[node]==-2 && a is >=-1 and <512 && (a==-1 || b is >=0 and <512));
            left[node]=a;right[node]=b;
        }
        Check(left[root]>=0);
        var bits=new BurikoBits(data[at..]);
        var output=new byte[length];
        for(int outAt=0;outAt<length;outAt++)
        {
            if((outAt&0xfff)==0)token.ThrowIfCancellationRequested();
            int node=root,steps=0;
            do
            {
                Check(left[node]>=0 && ++steps<=512);
                node=bits.Take(1)==0?left[node]:right[node];
            }
            while(left[node]!=-1);
            Check(node<256);
            output[outAt]=(byte)node;
        }
        return output;
    }

    private static byte[] DecodeLogg(ReadOnlySpan<byte> packed,int length,CancellationToken token)
    {
        byte[] output=new byte[length];
        var bits=new ArchiveLittleBits(packed);
        for(int write=0;write<length;)
        {
            if((write&0xfff)==0)token.ThrowIfCancellationRequested();
            if(bits.Take(1)==0)
            {
                output[write++]=(byte)bits.Take(8);
                continue;
            }
            int count=2;
            while(count<6 && bits.Take(1)!=0)count++;
            if(count==6)
                count=bits.Take(2) switch {0=>6,1=>7+bits.Take(2),2=>11+bits.Take(4),_=>26+bits.Take(10)};
            int distance=1+(bits.Take(1)==0?bits.Take(8):
                bits.Take(1)==0?256+bits.Take(10):1280+bits.Take(12));
            Check(distance<=write && count<=length-write);
            for(int end=write+count;write<end;write++)output[write]=output[write-distance];
        }
        return output;
    }

    private static byte[] DecodeRare(ReadOnlySpan<byte> packed,int length,CancellationToken token)
    {
        byte[] output=new byte[length],ring=new byte[1024];
        int write=0,head=1;
        var bits=new BurikoBits(packed);
        while(write<length)
        {
            if((write&0xfff)==0)token.ThrowIfCancellationRequested();
            if(bits.Take(1)!=0)
            {
                Push((byte)bits.Take(8));
                continue;
            }
            int offset=bits.Take(10),count=bits.Take(5)+2;
            Check(count<=length-write);
            for(int i=0;i<count;i++)Push(ring[offset++&1023]);
        }
        return output;

        void Push(byte value)
        {
            ring[head++&1023]=value;
            output[write++]=value;
        }
    }
}
