using System.Buffers.Binary;
using static BlueBox.Core.RealLiveBinary;
namespace BlueBox.Core;

internal static class RealLiveNwa
{
    internal static bool AcceptsHeader(byte[] b,long storedSize)
    {
        if(b.Length<44)return false;
        int channels=U(b,0),bits=U(b,2),rate=I(b,4),level=I(b,8),blocks=I(b,16),size=I(b,20);
        if(channels is not (1 or 2) || bits is not (8 or 16) || rate is <4000 or >192000 ||
           size<=0 || size>256*1024*1024 || size%(channels*bits/8)!=0)return false;
        if(level==-1)return size==storedSize-44;
        int samples=I(b,28),blockSize=I(b,32),last=I(b,36);
        if(last==0)last=blockSize;
        return level is >=0 and <=5 && (long)samples*(bits/8)==size && blocks>0 &&
            I(b,24)==storedSize && 44L+4L*blocks<=storedSize && blockSize>0 && last>0 &&
            (blocks-1L)*blockSize+last==samples;
    }

    internal static byte[] Wave(byte[] b,CancellationToken token)
    {
        Require(b.Length>=44,"NWA 头太短");
        int channels=U(b,0),bits=U(b,2),rate=I(b,4),level=I(b,8),blocks=I(b,16),size=I(b,20);
        Require(channels is 1 or 2 && bits is 8 or 16 && rate is >=4000 and <=192000 &&
            size>0 && size<=256*1024*1024 && size%(channels*bits/8)==0,"NWA PCM 参数无效");
        byte[] wave=new byte[44+size+(size&1)];
        using(var writer=new BinaryWriter(new MemoryStream(wave))){
            writer.Write("RIFF"u8);writer.Write(wave.Length-8);writer.Write("WAVEfmt "u8);writer.Write(16);
            writer.Write((ushort)1);writer.Write((ushort)channels);writer.Write(rate);writer.Write(rate*channels*(bits/8));
            writer.Write((ushort)(channels*bits/8));writer.Write((ushort)bits);writer.Write("data"u8);writer.Write(size);
        }
        if(level==-1){
            Require(b.Length-44>=size,"NWA 原始 PCM 截断");
            Buffer.BlockCopy(b,44,wave,44,size);return wave;
        }
        int samples=I(b,28),blockSize=I(b,32),last=I(b,36);
        if(last==0)last=blockSize;
        Require(level is >=0 and <=5 && samples*(long)(bits/8)==size && blocks>0 &&
            I(b,24)==b.Length && 44L+4L*blocks<=b.Length && blockSize>0 && last>0 &&
            (blocks-1L)*blockSize+last==samples,"NWA 分块长度不符");
        int dest=44;var previous=new int[channels];
        for(int k=0;k<blocks;k++){
            token.ThrowIfCancellationRequested();
            int start=I(b,44+4*k),end=k+1==blocks?b.Length:I(b,48+4*k);
            Require(start>=44+4*blocks && end<=b.Length && start<=end-channels*bits/8,"NWA 块越界");
            for(int ch=0;ch<channels;ch++)previous[ch]=bits==8?b[start+ch]:(short)U(b,start+2*ch);
            int cursor=start+channels*bits/8,buffer=0,available=0,repeat=0;
            int Read(int n){
                while(available<n){Require(cursor<end,"NWA 位流截断");buffer|=b[cursor++]<<available;available+=8;}
                int v=buffer&((1<<n)-1);buffer>>=n;available-=n;return v;
            }
            int count=k+1==blocks?last:blockSize;
            for(int j=0;j<count;j++){
                int ch=j%channels;
                if(repeat>0)repeat--;
                else {
                    int ctl=Read(3);
                    if(ctl==7 && Read(1)==1)previous[ch]=0;
                    else if(ctl!=0){
                        int width=ctl==7?8-Math.Max(0,level<3?level:0):level<3?5-level:3+level;
                        int shift=ctl==7?9+(level<3?level:0):level<3?2+ctl+level:1+ctl;
                        int code=Read(width),sign=1<<(width-1),delta=(code&(sign-1))<<shift;
                        previous[ch]=(short)(previous[ch]+((code&sign)==0?delta:-delta));
                    }else if(I(b,12)!=0 && Read(1)==1){repeat=Read(2);if(repeat==3)repeat=Read(8);}
                }
                if(bits==8)wave[dest++]=(byte)previous[ch];
                else {BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(dest,2),(short)previous[ch]);dest+=2;}
            }
        }
        return wave;
    }
}
