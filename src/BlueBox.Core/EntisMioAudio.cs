using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyAudio
{
    private static bool EntisHeader(ReadOnlySpan<byte> data)=>
        data.Length>=33 && At(data,0,"Enti"u8) && U32(data,8)==0x03000100 &&
        At(data,16,"Music Interleaved"u8);

    private static Output EntisAudio(byte[] data,CancellationToken token)
    {
        Require(EntisHeader(data) && data.Length>=80 && At(data,64,"Header  "u8));
        int headerEnd=SectionEnd(64,data.Length),sound=-1;
        for(int p=80;p<headerEnd;)
        {
            int next=SectionEnd(p,headerEnd);
            if(At(data,p,"SoundInf"u8))
            {
                Require(next-p>=56);
                sound=p+16;
                break;
            }
            p=next;
        }
        Require(sound>=0);
        if(U32(data,sound+4)!=0x03020000 || U32(data,sound+8)!=0xfffffffc)
            throw new InvalidDataException("MIO 当前支持 ERINA 无损变换和 Huffman 游程");
        int channels=I32(data,sound+12),rate=I32(data,sound+16),depth=I32(data,sound+36);
        Require(channels is 1 or 2 && rate is >=1000 and <=192000 && depth is 8 or 16);

        int start=headerEnd,streamEnd=0;
        while(start<data.Length)
        {
            int next=SectionEnd(start,data.Length);
            if(At(data,start,"Stream  "u8)){streamEnd=next;break;}
            start=next;
        }
        Require(streamEnd>start+16);
        int unit=depth/8;
        var model=new EntisHuffman();
        using var pcm=new MemoryStream();
        for(int p=start+16;p<streamEnd;)
        {
            token.ThrowIfCancellationRequested();
            int next=SectionEnd(p,streamEnd);
            if(At(data,p,"SoundStm"u8))
            {
                Require(next-p>=24);
                int flags=data[p+17],count=I32(data,p+20);
                long bytes=(long)count*channels*unit;
                Require(count>0 && bytes<=LegacyCompression.MaxOutput-pcm.Length &&
                    (pcm.Length>0 || (flags&1)!=0));
                if((flags&1)!=0)model.Reset();
                byte[] unpacked=new byte[(int)bytes],output=new byte[(int)bytes];
                model.Decode(data.AsSpan(p+24,next-p-24),unpacked,token);
                for(int ch=0;ch<channels;ch++)
                {
                    int index=ch*count*unit;
                    int delta=0,level=0;
                    for(int sample=0;sample<count;sample++)
                    {
                        if((sample&0xffff)==0)token.ThrowIfCancellationRequested();
                        int offset=(sample*channels+ch)*unit;
                        if(depth==8)
                        {
                            level=(level+unpacked[index+sample])&255;
                            output[offset]=(byte)level;
                        }
                        else
                        {
                            int low=unpacked[index+count+sample];
                            int high=unpacked[index+sample]^(low>=128?255:0);
                            delta=(delta+(low|(high<<8)))&0xffff;
                            level=(level+delta)&0xffff;
                            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(offset),(ushort)level);
                        }
                    }
                }
                pcm.Write(output);
            }
            p=next;
        }
        Require(pcm.Length>0 && pcm.TryGetBuffer(out _));
        return Pcm(pcm.GetBuffer().AsSpan(0,(int)pcm.Length),channels,rate,depth);

        int SectionEnd(int start,int bound)
        {
            Require(start>=64 && start<=bound-16);
            long bytes=BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(start+8,8));
            Require(bytes>=0 && bytes<=bound-start-16);
            return start+16+(int)bytes;
        }
    }
}
