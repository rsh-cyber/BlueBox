using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static byte[] RestoreShs(byte[] source,int size,bool ddp,CancellationToken token)
    {
        byte[] data=ExpandShs(source,size,token);
        if(ddp && data.Length>16 && data.AsSpan().StartsWith("DDSxHXB"u8) &&
            ((data[8]<<16)|(data[9]<<8)|data[10])==data.Length)
        {
            int length=data.Length;
            uint key=unchecked((uint)((((length<<5)^0xa5)*(length+0x6f349))^0x34a9b129));
            for(int i=16;i<data.Length;i++)
            {
                if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                data[i]^=(byte)(key>>(8*(i&3)));
            }
        }
        return data;
    }

    private static byte[] ExpandShs(byte[] source,int length,CancellationToken token)
    {
        Check(length>0 && length<=LegacyCompression.MaxOutput);
        var output=new byte[length];
        int input=0,at=0;
        while(at<length)
        {
            token.ThrowIfCancellationRequested();
            int op=Next();
            if(op<32)
            {
                int count=op switch {29=>30+Next(),30=>286+BigWord(),31=>BigInt(),_=>op+1};
                Check(count>0);
                count=Math.Min(count,length-at);
                Check(count<=source.Length-input);
                source.AsSpan(input,count).CopyTo(output.AsSpan(at));
                at+=count;input+=count;
                continue;
            }
            int delta,run;
            if(op>=128)
            {
                delta=((op&31)<<8)+Next();
                run=(op>>5)&3;
            }
            else if(op<64)
            {
                delta=(op>>2)&7;
                run=op&3;
            }
            else if(op<96)
            {
                delta=Next();
                run=(op&31)+4;
            }
            else
            {
                delta=((op&31)<<8)+Next();
                int control=Next();
                run=control switch {254=>258+BigWord(),255=>BigInt(),_=>control+4};
            }
            int src=at-delta-1;
            Check(src>=0 && run>=0 && run<=int.MaxValue-3);
            run=Math.Min(run+3,length-at);
            for(int i=0;i<run;i++)output[at++]=output[src++];
        }
        return output;
        int Next(){Check(input<source.Length);return source[input++];}
        int BigWord()=>Next()<<8 | Next();
        int BigInt()=>BigWord()<<16 | BigWord();
    }

    private static byte[] DecodeAoi(byte[] bytes,uint at,CancellationToken token)
    {
        const uint initial=0xa3371629;
        for(int i=0;i<bytes.Length;i++,at++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            uint baseline=unchecked(at+initial),state=initial;
            for(int n=0;n<32;n+=4)
                state=unchecked(baseline+System.Numerics.BitOperations.RotateRight(state,(int)((at>>n)&15)+1));
            bytes[i]^=(byte)(state>>(int)(at&15));
        }
        return bytes;
    }

    private static byte[] DecodeAil(byte[] data,int size,CancellationToken token)
    {
        Check(size>0 && size<=LegacyCompression.MaxOutput);
        byte[] output=new byte[size],window=new byte[4096];
        int input=0,at=0,dict=0xfee;
        Array.Fill(window,(byte)0x20,0,dict);
        while(at<size)
        {
            token.ThrowIfCancellationRequested();
            int control=Read();
            for(int i=0;i<8 && at<size;i++)
            {
                if((control&(1<<i))==0){Store((byte)Read());continue;}
                int low=Read(),high=Read();
                int offset=low+((high&240)<<4);
                int count=Math.Min((high&15)+3,size-at);
                for(int n=0;n<count;n++)Store(window[(offset+n)&4095]);
            }
        }
        return output;

        int Read(){Check(input<data.Length);return data[input++];}
        void Store(byte x){window[dict++&4095]=x;output[at++]=x;}
    }
}
