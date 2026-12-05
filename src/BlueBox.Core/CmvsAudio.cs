using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyAudio
{
    private const int CmvsBand=320;
    private static readonly Lazy<CmvsCoefficients> CmvsTables=new(ReadCmvsCoefficients);

    private sealed record CmvsCoefficients(int[] Scale1,int[] Scale2,short[] Synthesis,short[] Window1,short[] Window2);

    private static CmvsCoefficients ReadCmvsCoefficients()
    {
        using var input=typeof(LegacyAudio).Assembly.GetManifestResourceStream("BlueBox.CmvsTables")
            ?? throw new InvalidDataException("CMVS 音频的固定系数表缺失");
        using var reader=new BinaryReader(input);
        int[] factor1=new int[1024],factor2=new int[512];
        short[] taps=new short[2048],window1=new short[512],window2=new short[512];
        for(int i=402;i<750;i++)factor1[i]=reader.ReadInt32();
        for(int i=0;i<factor2.Length;i++)factor2[i]=reader.ReadInt32();
        foreach(var target in new[]{taps,window1,window2})
            for(int i=0;i<target.Length;i++)target[i]=reader.ReadInt16();
        return new(factor1,factor2,taps,window1,window2);
    }

    private static Output CmvsWave(byte[] bytes,bool v2,CancellationToken token)
    {
        Require(bytes.Length>=22 && bytes[12]==1 && bytes.Length%4==2);
        int samples=I32(bytes,4),rate=U16(bytes,10),blocks=I32(bytes,14);
        int limit=GameAudioPorts.Limit/2;
        Require(samples is >0 && samples<=limit && rate is >=8000 &&
                blocks>0 && (v2?blocks==(samples+CmvsBand-1)/CmvsBand:blocks<=samples/CmvsBand));
        int shift=v2?6-bytes[13]:1;
        Require(shift>=0);
        var coeff=CmvsTables.Value;
        int[] spectrum=new int[1024],history=new int[1024];
        var output=new byte[2*samples];
        var bits=new CmvsBitReader(bytes.AsSpan(18));
        int phase=0;
        for(int frame=0;frame<blocks;frame++)
        {
            token.ThrowIfCancellationRequested();
            spectrum.AsSpan().Clear();
            int count=bits.Take(10);
            int weight=(v2?coeff.Scale2:coeff.Scale1)[bits.Take(v2?9:10)];
            for(int i=0;i<count;i++)
            {
                int n=bits.Ones();
                if(n==0){i+=bits.Take(3);continue;}
                int sample=bits.Take(n),bias=1<<(n-1);
                if(sample<bias)sample+=1-(bias<<1);
                spectrum[i]=unchecked(weight*sample);
            }
            for(int slot=0;slot<CmvsBand;slot+=32)
            {
                for(int i=0;i<64;i++)
                {
                    int total=0;
                    for(int k=0;k<32;k++)total+=unchecked(coeff.Synthesis[32*i+k]*spectrum[slot+k])>>10;
                    history[phase+i]=total;
                }
                for(int i=0;i<32;i++)
                {
                    int pos=frame*CmvsBand+slot+i;
                    if(pos>=samples)break;
                    int sum=0,cell=phase+i;
                    var window=v2?coeff.Window2:coeff.Window1;
                    for(int k=0;k<16;k++)
                    {
                        int index=v2?32*k+i:16*i+k;
                        int term=unchecked(window[index]*history[cell&1023])>>10;
                        sum+=(k&2)==0?term:-term;
                        cell+=(k&1)==0?96:32;
                    }
                    short raw=(short)Math.Clamp(sum>>shift,-32767,32767);
                    BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(2*pos),raw);
                }
                phase=(phase-64)&1023;
            }
        }
        return Pcm(output,1,rate,16);
    }

    private ref struct CmvsBitReader
    {
        private readonly ReadOnlySpan<byte> bytes;
        internal CmvsBitReader(ReadOnlySpan<byte> bytes)=>this.bytes=bytes;
        private int cursor,remaining;
        private uint word;

        internal int Take(int count)
        {
            int v=0;
            for(int i=0;i<count;i++)
            {
                if(remaining==0)
                {
                    Require(cursor<=bytes.Length-4);
                    word=U32(bytes,cursor);
                    cursor+=4;
                    remaining=32;
                }
                v=(v<<1)|(int)(word&1);
                word>>=1;remaining--;
            }
            return v;
        }

        internal int Ones()
        {
            int n=0;
            while(Take(1)!=0){Require(n<31);n++;}
            return n;
        }
    }
}
