using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyAudio
{
    private static string? AdditionalCandidate(ReadOnlySpan<byte> h,string ext,long length)
    {
        if(h.Length>=27 && (TinkLayouts.ContainsKey(U32(h,0)) || TinkLayouts.ContainsKey(U32(h,12))))return "OGG/TINK";
        if(At(h,0,"MKVS"u8))return "MV";
        if(At(h,0,"MV2X"u8))return "MV2";
        if(At(h,0,"HCA\0"u8))return "HCA";
        if(At(h,0,"FSB5"u8))return "FSB5";
        if(At(h,0,"RPGMV"u8) && ext is ".rpgmvo" or ".ogg_")return "RPGMVO";
        if(ext is ".adp4" or ".adps" && U32(h,0)>0)return "ADP4";
        if(h.Length>=60 && U32(h,0)==0x81564157 && At(h,56,"RIFF"u8))return "VOC/UK2";
        if(At(h,0,"PAD\0"u8) && At(h,8,"WAVEfmt "u8))return "PAD";
        if(At(h,0,"VWF\x1a"u8))return "VWF";
        if(At(h,0,"WV3.0"u8))return "WV3";
        if(ext==".w" && h.Length>=18 && U32(h,10)+18L==length)return "W/Leaf";
        if(ext==".g" && h.Length>=28 && !At(h,0,"OggS"u8) && !At(h,0,"RIFF"u8) &&
            h[4]==0 && h[5]==2 && U32(h,6)==0 && U32(h,10)==0)return "G/Leaf";
        return null;
    }

    private static Output DecodeAdditional(byte[] src,string reader,string extension,CancellationToken token)
    {
        return reader switch
        {
            "MV" or "MV2"=>CmvsWave(src,reader=="MV2",token),
            "ADP4"=>GameSystemAdp(src,extension==".adps",token),
            "VOC/UK2"=>Uk2Voc(src,token),
            "PAD"=>RioPad(src,token),
            "VWF"=>CadathVwf(src,token),
            "WV3"=>EveWv3(src,token),
            "W/Leaf"=>LeafPcm(src),
            "FSB5"=>Fsb5Audio.Decode(src,token),
            "OGG/TINK"=>Tink(src,token),
            "G/Leaf"=>Ogg(LeafOgg(src,token),token),
            _=>throw new InvalidDataException("未知音频读取器")
        };
    }

    private static readonly int[] WaveSteps=[
        7,8,9,10,11,12,13,14,16,17,19,21,23,25,28,31,34,37,41,45,50,55,60,66,73,80,88,97,107,118,130,143,
        157,173,190,209,230,253,279,307,337,371,408,449,494,544,598,658,724,796,876,963,1060,1166,1282,1411,
        1552,1707,1878,2066,2272,2499,2749,3024,3327,3660,4026,4428,4871,5358,5894,6484,7132,7845,8630,9493,10442,
        11487,12635,13899,15289,16818,18500,20350,22385,24623,27086,29794,32767
    ];
    private static readonly int[] GameAdpAdjust=[-1,-1,-1,-1,2,4,6,8];
    private static readonly int[] CadathAdjust=[-1,-1,-1,0,2,4,6,8];
    private static readonly int[] Uk2Adjust=[-1,-1,-1,-1,1,2,3,4];

    private static int AdpDelta(int nibble,int step)
    {
        int delta=(2*(nibble&7)+1)*step/8;
        return nibble<8?delta:-delta;
    }

    private static short Sample16(int value)=>(short)Math.Clamp(value,short.MinValue,short.MaxValue);

    private static Output LeafPcm(byte[] src)
    {
        int channels=src[0],align=src[1],rate=U16(src,2),bits=U16(src,4),size=I32(src,10);
        Require(channels is >=1 and <=8 && rate>0 && bits is 8 or 16 or 24 or 32 && align==channels*bits/8 &&
            U32(src,6)==align*rate && src.Length-18==size);
        return Pcm(src.AsSpan(18),channels,rate,bits);
    }

    private static Output GameSystemAdp(byte[] src,bool stereo,CancellationToken token)
    {
        int count=I32(src,0),pos=4;
        if(stereo)
        {
            pos=checked(count+8);
            count=I32(src,pos);
            pos+=4;
        }
        Require(count>0 && count<=16*1024*1024);
        byte[] pcm=new byte[count*8];
        int at=0,left=0,right=0,leftStep=0,rightStep=0;
        if(stereo)
        {
            for(int i=0;i<count;i+=2)
            {
                if((i&0x1fff)==0)token.ThrowIfCancellationRequested();
                int lo=Read(),hi=Read();
                Write(Decode(lo&15,ref left,ref leftStep),Decode(hi&15,ref right,ref rightStep));
                Write(Decode(lo>>4,ref left,ref leftStep),Decode(hi>>4,ref right,ref rightStep));
            }
        }
        else
        {
            int key=0,flags=0;
            while(at<pcm.Length)
            {
                token.ThrowIfCancellationRequested();
                if(flags<256)flags=Read()|0x8000;
                int run=Read();
                run=(run>=128?run&127:(run<<8)|Read())+1;
                if((flags&1)!=0)
                {
                    left=leftStep=0;
                    at+=Math.Min(run,(pcm.Length-at)/8)*8;
                }
                else
                {
                    for(int i=0;i<run && at<pcm.Length;i++)
                    {
                        int b=(Read()^key++)&255;
                        int a=Decode(b&15,ref left,ref leftStep);
                        Write(a,a);
                        a=Decode(b>>4,ref left,ref leftStep);
                        Write(a,a);
                    }
                }
                flags>>=1;
            }
        }
        return Pcm(pcm,2,44100,16);

        int Read(){Require(pos<src.Length);return src[pos++];}
        static int Decode(int nibble,ref int history,ref int step)
        {
            history=Sample16(history+AdpDelta(nibble,WaveSteps[step]));
            step=Math.Clamp(step+GameAdpAdjust[nibble&7],0,87);
            return history;
        }
        void Write(int a,int b)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(at),Sample16(a));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(at+2),Sample16(b));
            at+=4;
        }
    }

    private static Output CadathVwf(byte[] src,CancellationToken token)
    {
        Require(src.Length>=35);
        int expanded=I32(src,5),rate=I32(src,13),first=I32(src,19),second=I32(src,23);
        Require(expanded is >=4 and <=LegacyCompression.MaxOutput && expanded%4==0 &&
            first>4 && second>4 && second<=src.Length-35 && first<=src.Length-35-second);
        ReadOnlySpan<byte> secondBase=src.AsSpan(35+first,second);
        uint previous=0x3977141b;
        for(int at=0;at<first;at+=4)
        {
            previous=BitOperations.RotateLeft(previous,3);
            int pos=35+at;
            uint v=U32(src,pos)^previous;
            BinaryPrimitives.WriteUInt32LittleEndian(src.AsSpan(pos),v);
            previous=unchecked(previous+0x3977141bu);
        }
        int count=expanded/2;
        var sign=LegacyCompression.Inflate(src.AsSpan(39,first-4),token,(count+7)/8);
        var nibbles=LegacyCompression.Inflate(secondBase[4..],token,count/2);
        var samples=new byte[expanded];
        int current=(short)U16(src,17),stepIndex=0;
        for(int i=0;i<count;i++)
        {
            if((i&0x7fff)==0)token.ThrowIfCancellationRequested();
            int n=(nibbles[i>>1]>>((i&1)==0?4:0))&15;
            int step=WaveSteps[stepIndex];
            int delta=(step>>3)+((n&4)==0?0:step)+((n&2)==0?0:step>>1)+((n&1)==0?0:step>>2);
            current=Sample16(current+(n<8?delta:-delta));
            stepIndex=Math.Clamp(stepIndex+CadathAdjust[n&7],0,88);
            int result=Math.Max(current,0);
            if((sign[i>>3]&(128>>(i&7)))!=0)result=-result;
            BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(2*i),Sample16(result));
        }
        return Pcm(samples,1,rate,16);
    }

    private static Output Uk2Voc(byte[] src,CancellationToken token)
    {
        int count=I32(src,24),channels=src[8],rate=I32(src,37);
        Require(U16(src,33)==1 && U16(src,35)==channels && U16(src,47)==16 && src[32]==4 &&
            channels is 1 or 2 && count>=channels && count<=LegacyCompression.MaxOutput/2);
        Require(U16(src,45)==channels*2 && count%channels==0 && U32(src,41)==2L*channels*rate);
        int offset=checked(I32(src,4)+I32(src,20));
        Require(offset>=60 && (count-channels+1)/2<=src.Length-offset);
        int[] steps=[src[12],src[16]];
        Require(steps.Take(channels).All(i=>i<=88));
        var pcm=new byte[count*2];
        src.AsSpan(10,2).CopyTo(pcm);
        if(channels==2)src.AsSpan(14,2).CopyTo(pcm.AsSpan(2));
        for(int i=0;i<count-channels;i++)
        {
            if((i&0x7fff)==0)token.ThrowIfCancellationRequested();
            int c=i%channels;
            int data=(src[offset+i/2]>>((i&1)*4))&15;
            short previous=BinaryPrimitives.ReadInt16LittleEndian(pcm.AsSpan(2*i));
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(2*(i+1)),Sample16(previous+AdpDelta(data,WaveSteps[steps[c]])));
            steps[c]=Math.Clamp(steps[c]+Uk2Adjust[data&7],0,88);
        }
        return Pcm(pcm,channels,rate,16);
    }

    private static readonly short[] WvScale=[0,240,128,192,320,460,392,488,0,0,-12,-56,-88,-208,-220,-240];

    private static Output EveWv3(byte[] src,CancellationToken token)
    {
        Require(src.Length>=38);
        int at=I32(src,6),rate=I32(src,14),count=I32(src,26);
        Require(at>=38 && count>0 && count<=LegacyCompression.MaxOutput/280 && 72L*count<=src.Length-at);
        var result=new byte[count*280];
        Span<int> previous=stackalloc int[2],second=stackalloc int[2];
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            for(int c=0;c<2;c++)
            {
                int mode=src[at+c]>>4,shift=src[at+c]&15;
                Require(mode<8);
                for(int j=0;j<70;j++)
                {
                    int sample=(src[at+2+35*c+j/2]>>(4*(j&1)))&15;
                    if(sample>=8)sample-=16;
                    int value=((WvScale[8+mode]*second[c]+WvScale[mode]*previous[c])>>8)+(sample<<shift);
                    second[c]=previous[c];previous[c]=value;
                    BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(i*280+4*j+2*c),unchecked((short)value));
                }
            }
            at+=72;
        }
        return Pcm(result,2,rate,16);
    }

    private static readonly int[] PadFirst=[0,60,115,98,122];
    private static readonly int[] PadPrevious=[0,0,-52,-55,-60];

    private static Output RioPad(byte[] src,CancellationToken token)
    {
        Require(src.Length>=45 && At(src,36,"data"u8));
        int size=I32(src,40),channels=U16(src,22),rate=I32(src,24);
        Require(U16(src,20)==1 && U16(src,34)==16 && channels is 1 or 2 &&
            size is >0 and <=LegacyCompression.MaxOutput && size%(channels*2)==0);
        byte[] result=new byte[size];
        var mostRecent=new double[2];
        var prior=new double[2];
        Span<int> shifts=stackalloc int[2],filters=stackalloc int[2];
        int pos=44,at=0;
        while(pos<src.Length && src[pos]!=255)
        {
            token.ThrowIfCancellationRequested();
            int prefix=channels*2,block=14*channels;
            Require(pos<=src.Length-prefix-block && at<size);
            for(int c=0;c<channels;c++)
            {
                int descriptor=src[pos+2*c+1];
                shifts[c]=descriptor&15;
                filters[c]=descriptor>>4;
                Require(filters[c]<PadFirst.Length);
            }
            pos+=prefix;
            for(int n=0;n<28;n++)
                for(int c=0;c<channels;c++)
                {
                    int x=(src[pos+14*c+n/2]>>(4*(n&1)))&15;
                    if(x>=8)x-=16;
                    int filter=filters[c];
                    double value=((x<<12)>>shifts[c])+(mostRecent[c]*PadFirst[filter]+prior[c]*PadPrevious[filter])/64;
                    prior[c]=mostRecent[c];mostRecent[c]=value;
                    if(at<size){BinaryPrimitives.WriteInt16LittleEndian(result.AsSpan(at),unchecked((short)(value+0.5)));at+=2;}
                }
            pos+=block;
        }
        Require(pos<src.Length && src[pos]==255 && at==size);
        return Pcm(result,channels,rate,16);
    }

    private static byte[] LeafOgg(byte[] source,CancellationToken token)
    {
        int state=0,pos=0;
        using var output=new MemoryStream();
        while(pos<source.Length)
        {
            token.ThrowIfCancellationRequested();
            Require(pos<=source.Length-27 && source[pos+4]==0 && source[pos+5]<=7);
            int segments=source[pos+26],header=27+segments;
            Require(pos<=source.Length-header);
            byte[] lacing=source.AsSpan(pos+27,segments).ToArray();
            int bytes=0;
            foreach(byte segment in lacing)bytes+=segment;
            Require(bytes<=source.Length-pos-header);
            byte[] prefix=source.AsSpan(pos,27).ToArray();
            "OggS"u8.CopyTo(prefix);
            int bodyAt=pos+header,consumed=0;
            using var restored=new MemoryStream();
            while(state<3 && consumed<bytes)
            {
                int id=2*state+1;
                Require(segments>0 && bytes-consumed>=2 && source[bodyAt+consumed]==id);
                int piece=state==2?bytes-consumed:lacing[0];
                int last=state==2?segments-1:0;
                Require(piece>=2 && piece<=bytes-consumed && lacing[last]<=250);
                restored.WriteByte((byte)id);
                restored.Write("vorbis"u8);
                restored.Write(source,bodyAt+consumed+2,piece-2);
                lacing[last]+=5;
                consumed+=piece;state++;
                if(id==1)break;
            }
            restored.Write(source,bodyAt+consumed,bytes-consumed);
            Require(output.Length+header+restored.Length<=GameAudioPorts.Limit);
            byte[] page=[..prefix,..lacing,..restored.ToArray()];
            MappedOggRepair.RefreshChecksum(page);
            output.Write(page);
            pos=bodyAt+bytes;
        }
        Require(state==3);
        return output.ToArray();
    }

    internal static byte[] MasysAdpcm(byte[] data,int channels,int blockBytes,int rate,CancellationToken token)
    {
        int headerBytes=4*channels;
        Require(channels is 1 or 2 && rate is >0 and <=384000 && blockBytes>=headerBytes &&
            data.Length>0 && data.Length%blockBytes==0 && (channels==1 || (blockBytes-headerBytes)%8==0));
        int bytesPerBlock=checked(channels*2+4*(blockBytes-headerBytes));
        int expanded=checked(data.Length/blockBytes*bytesPerBlock);
        Require(expanded<=LegacyCompression.MaxOutput);
        byte[] pcm=new byte[expanded];
        int dest=0;
        for(int start=0;start<data.Length;start+=blockBytes)
        {
            token.ThrowIfCancellationRequested();
            int left=(short)U16(data,start),leftIndex=data[start+2];
            Require(leftIndex<WaveSteps.Length);
            Write((short)left);
            int pos=start+headerBytes,end=start+blockBytes;
            if(channels==1)
            {
                for(;pos<end;pos++)
                {
                    Write(Next(data[pos]&15,ref left,ref leftIndex));
                    Write(Next(data[pos]>>4,ref left,ref leftIndex));
                }
            }
            else
            {
                int right=(short)U16(data,start+4),rightIndex=data[start+6];
                Require(rightIndex<WaveSteps.Length);
                Write((short)right);
                for(;pos<end;pos+=8)
                {
                    uint a=U32(data,pos),b=U32(data,pos+4);
                    for(int i=0;i<8;i++,a>>=4,b>>=4)
                    {
                        Write(Next((int)a&15,ref left,ref leftIndex));
                        Write(Next((int)b&15,ref right,ref rightIndex));
                    }
                }
            }
        }
        return GameAudioPorts.MakeWave(pcm,channels,rate,16);

        void Write(short sample)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(dest),sample);
            dest+=2;
        }
        static short Next(int code,ref int previous,ref int step)
        {
            short sample=Sample16(previous+AdpDelta(code,WaveSteps[step]));
            previous=sample;
            step=Math.Clamp(step+GameAdpAdjust[code&7],0,88);
            return sample;
        }
    }
}
