using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyAudio
{
    private static readonly byte[] AsfHeader=Convert.FromHexString("3026B2758E66CF11A6D900AA0062CE6C");
    private static readonly byte[] AsfAudio=Convert.FromHexString("409E69F84D5BCF11A8FD00805F5C442B");
    private static readonly byte[] AsfStream=Convert.FromHexString("9107DCB7B7A9CF118EE600C00C205365");
    private static readonly byte[] AsfData=Convert.FromHexString("3626B2758E66CF11A6D900AA0062CE6C");

    internal static void ValidateAudioAsf(byte[] bytes,CancellationToken token)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        ValidateAudioAsf(stream, token);
    }

    internal static void ValidateAudioAsf(Stream stream, CancellationToken token)
    {
        stream.Position = 0;
        Span<byte> bytes = stackalloc byte[50];
        Require(stream.Length >= 80 && AudioProof.TryReadExactly(stream, bytes[..30]) && bytes.StartsWith(AsfHeader));
        ulong header = BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(bytes[24..]), tracks = 0;
        Require(count is > 0 and <= 4096 && header <= (ulong)(stream.Length - 50));
        long at = 30;
        for (int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            Require((ulong)at + 24 <= header);
            stream.Position = at;
            Require(AudioProof.TryReadExactly(stream, bytes[..24]));
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]);
            Require(size >= 24 && size <= header - (ulong)at);
            if (bytes.StartsWith(AsfStream))
            {
                Require(size >= 78 && AudioProof.TryReadExactly(stream, bytes[..16]) && bytes.StartsWith(AsfAudio));
                tracks++;
            }
            at += (long)size;
        }
        Require(tracks == 1 && (ulong)at == header);
        stream.Position = at;
        Require(AudioProof.TryReadExactly(stream, bytes) && bytes.StartsWith(AsfData));
        ulong data = BinaryPrimitives.ReadUInt64LittleEndian(bytes[16..]);
        Require(data >= 50 && data <= (ulong)(stream.Length - at) && BinaryPrimitives.ReadUInt64LittleEndian(bytes[40..]) > 0);
    }

    private static Output Creative(byte[] src,CancellationToken token)
    {
        Require(src.Length>=27);
        int position=U16(src,20), channels=0, rate=0, bits=0, codec=-1;
        Require(position>=26 && position<src.Length);
        using var output=new MemoryStream();
        bool ended=false;
        while(position<src.Length)
        {
            token.ThrowIfCancellationRequested();
            int section=src[position++];
            if (section==0){ended=true;break;}
            var length=Slice(src,position,3);
            int size=length[0]|length[1]<<8|length[2]<<16;
            position+=3;
            var block=Slice(src,position,size);position+=size;
            if (section==1)
            {
                Require(size>=2 && block[1]==0);
                Set(1,1000000/(256-block[0]),8,0);
                Write(block[2..]);
            }
            else if (section==2)
            {
                Require(codec>=0);Write(block);
            }
            else if (section==9)
            {
                Require(size>=12);
                Set(block[5]+1,I32(block,0),block[4],U16(block,6));
                Write(block[12..]);
            }
            else
            {
                Require(section is 4 or 5);
            }
        }
        Require(ended && codec>=0);
        return Pcm(output.GetBuffer().AsSpan(0,(int)output.Length),channels,rate,bits);

        void Set(int c,int r,int b,int type)
        {
            Require(type==0 && b==8 || type==4 && b==16);
            Require(codec<0 || (channels,rate,bits,codec)==(c,r,b,type));
            (channels,rate,bits,codec)=(c,r,b,type);
        }
        void Write(ReadOnlySpan<byte> data)
        {
            Require(output.Length+data.Length<=LegacyCompression.MaxOutput);
            output.Write(data);
        }
    }

    private static Output Director(byte[] b,CancellationToken token)
    {
        Require(b.Length>=36 && B16(b,4)==1 && B32(b,10)==14 && b[35]==0x3c);
        var body=b.AsSpan(36);
        if (MpegAudioFrames.Valid(body,token)) return new(body.ToArray(),".mp3");
        Require(b[34]==0 && B32(b,18)==body.Length);
        return Pcm(body,1,B16(b,22),8);
    }

    private static Output WildBug(byte[] b,CancellationToken token)
    {
        Require(b.Length>=16 && b[12]==1 && b[14]>=2 && b[15]>=16);
        int end=16+b[14]*b[15], fmtAt=-1, sizeAt=-1, pcmAt=-1, pcmSize=-1;
        Require(end<=b.Length);
        for(int i=16;i<end;i+=b[15])
        {
            token.ThrowIfCancellationRequested();
            if(b[i] is not (0x20 or 0x21))continue;
            int offset=I32(b,i+4), length=I32(b,i+8), packed=I32(b,i+12);
            Require(b[i+1]==0x80 && offset>=end && (packed==0 || packed==length));
            Slice(b,offset,length);
            if (b[i]==0x20){Require(fmtAt<0);fmtAt=offset;sizeAt=length;}
            else {Require(pcmAt<0);pcmAt=offset;pcmSize=length;}
        }
        Require(sizeAt>=16 && pcmAt>0);
        return FormattedPcm(Slice(b,pcmAt,pcmSize),Slice(b,fmtAt,sizeAt));
    }

    private static Output MsAdpcmWaf(byte[] b,CancellationToken token)
    {
        int channels=U16(b,6), rate=I32(b,8), block=U16(b,16), bits=U16(b,18);
        Require(bits==4);
        return MsAdpcm(Slice(b,56,I32(b,52)),channels,rate,block,U16(b,20),Slice(b,24,28),token);
    }
    private static Output MsAdpcmWst(byte[] b,CancellationToken token) =>
        MsAdpcm(Slice(b,40,b.Length-40),2,44100,2048,2036,Slice(b,12,28),token);

    private static readonly int[] Adaptation=[230,230,230,230,307,409,512,614,768,614,512,409,307,230,230,230];
    private static Output MsAdpcm(ReadOnlySpan<byte> data,int channels,int rate,int blockLength,int frames,ReadOnlySpan<byte> coeff,CancellationToken token)
    {
        Require(channels is 1 or 2 && blockLength>=7*channels &&
            frames==2+(blockLength-7*channels)*2/channels && data.Length%blockLength==0);
        long outputSize=(long)data.Length/blockLength*frames*channels*2;
        Require(outputSize is >0 and <=LegacyCompression.MaxOutput);
        byte[] output=new byte[(int)outputSize];
        int dst=0;
        int[] c1=new int[channels], c2=new int[channels], older=new int[channels], last=new int[channels], step=new int[channels];
        for(int at=0;at<data.Length;at+=blockLength)
        {
            token.ThrowIfCancellationRequested();
            var block=data.Slice(at,blockLength);
            for(int c=0;c<channels;c++)
            {
                int p=block[c];Require(p<7);
                c1[c]=(short)U16(coeff,p*4);c2[c]=(short)U16(coeff,p*4+2);
                step[c]=U16(block,channels+2*c);Require(step[c]>=16);
                last[c]=(short)U16(block,3*channels+2*c);older[c]=(short)U16(block,5*channels+2*c);
                Store(output,dst+c*2,older[c]);Store(output,dst+(channels+c)*2,last[c]);
            }
            dst+=channels*4;
            int n=0;
            foreach (byte v in block[(7*channels)..])
            {
                Emit(v>>4,n++%channels);
                Emit(v&15,n++%channels);
            }
        }
        return Pcm(output,channels,rate,16);

        void Emit(int nibble,int channel)
        {
            int sign=(nibble&7)-(nibble&8);
            long next=((long)last[channel]*c1[channel]+(long)older[channel]*c2[channel])/256 + (long)sign*step[channel];
            older[channel]=last[channel];last[channel]=(int)Math.Clamp(next,short.MinValue,short.MaxValue);
            step[channel]=(int)Math.Clamp((long)Adaptation[nibble]*step[channel]/256,16,int.MaxValue/32);
            Store(output,dst,last[channel]);dst+=2;
        }
    }
    private static void Store(byte[] output,int at,int value) =>
        BinaryPrimitives.WriteInt16LittleEndian(output.AsSpan(at,2),unchecked((short)value));

    private static Output DecodeWa1(byte[] data,CancellationToken token)
    {
        int packed=I32(data,0);
        if (packed>12)
        {
            Require(packed==data.Length-8);
            data=LegacyCompression.Lzss(data.AsSpan(8),token,I32(data,4));
            if (At(data,0,"RIFF"u8)) return StandardWave(data,token);
        }
        Require(I32(data,0)==0 && At(data,4,"RIFF"u8));
        return Ffa(data.AsSpan(4),token,false);
    }
    private static Output DecodeWa2(byte[] data,CancellationToken token) => Ffa(data,token,true);
    private static Output Ffa(ReadOnlySpan<byte> h,CancellationToken token,bool signedDifference)
    {
        Require(h.Length>=45 && At(h,8,"WAVEfmt "u8) && U16(h,20)==1 && U16(h,34)==16 && At(h,36,"data"u8));
        int size=I32(h,40);
        Require(size>0 && size%2==0 && size<=LegacyCompression.MaxOutput && h.Length==44+(size/2+1)/2);
        byte[] output=new byte[size];
        ReadOnlySpan<int> gain=[57,57,57,57,77,102,128,153];
        int sample=0,step=127;
        for (int i=0;i<size/2;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int n=(h[44+i/2]>>((i&1)==0?4:0))&15;
            int diff=(2*(n&7)+1)*step/8;
            if(signedDifference)diff=unchecked((short)diff);
            sample=Math.Clamp(sample+((n&8)==0?diff:-diff),short.MinValue,short.MaxValue);
            step=Math.Clamp(step*gain[n&7]/64,127,0x6000);
            Store(output,2*i,sample);
        }
        return FormattedPcm(output,h[20..36]);
    }
    private static Output BellDa(byte[] b,CancellationToken token)
    {
        int len=I32(b,16), position=checked(20+len);
        Require(len>=16 && At(b,12,"fmt "u8) && At(b,position,"data"u8) &&
            I32(b,position+4)==b.Length-position-8 && U16(b,20)==1 && U16(b,32)==U16(b,22));
        return ExpandSamples(b.AsSpan(position+8),U16(b,22),I32(b,24),v=>unchecked((short)BellSamples[v]),token);
    }
    private static Output DecodeKaas(byte[] b,CancellationToken token) =>
        ExpandSamples(b.AsSpan(16),U16(b,6)+1,I32(b,8),v=>unchecked((short)KaasSamples[v]),token);

    private static Output DecodeWv1(byte[] src,CancellationToken token)
    {
        int channels=U16(src,10), rate=I32(src,14), count=I32(src,38);
        Require(channels is 1 or 2 && count>0 && count<=LegacyCompression.MaxOutput/2 && count%channels==0 &&
            src.Length==48+(count+1)/2);
        int[] index=new int[channels];short[] last=new short[channels];
        byte[] output=new byte[count*2];
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int n=(src[48+i/2]>>((i&1)*4))&15,c=i%channels;
            int step=Wv1Steps[index[c]], magnitude=n&7;
            int delta=step>>3;
            if((magnitude&1)!=0)delta+=step>>2;
            if((magnitude&2)!=0)delta+=step>>1;
            if((magnitude&4)!=0)delta+=step;
            last[c]=unchecked((short)(last[c]+((n&8)==0?delta:-delta)));
            index[c]=Math.Clamp(index[c]+(magnitude<4?-1:2*(magnitude-3)),0,127);
            Store(output,i*2,last[c]*2);
        }
        return Pcm(output,channels,rate,16);
    }

    private static Output DecodeWv5(byte[] src,CancellationToken token)
    {
        int channels=U16(src,4), rate=I32(src,6), frames=I32(src,10), parts=I32(src,14);
        Require(channels is 1 or 2 && frames>0 && frames<=LegacyCompression.MaxOutput/(2*channels) && parts>0 && parts<=src.Length-18);
        byte[] output=new byte[frames*channels*2];int at=18,written=0;
        short[] last=new short[channels];
        int Read(){Require(at<src.Length);return src[at++];}
        for(int i=0;i<parts;i++)
        {
            token.ThrowIfCancellationRequested();
            int mode=Read(), count=mode switch{0=>Read(),1=>256,3=>Read()|(Read()<<8),_=>mode};
            Require(count>0 && count<=frames*channels-written);
            int step=mode>=2?Read():0;
            for(int n=0;n<count;n++)
            {
                int value=mode>=2?step:Read();
                int c=written%channels, delta=Wv5Steps[value&127];
                last[c]=unchecked((short)(last[c]+(value>=128?-delta:delta)));
                Store(output,2*written++,last[c]);
            }
        }
        Require(written==frames*channels && at==src.Length);
        return Pcm(output,channels,rate,16);
    }

    private static readonly int[] IndexDelta=[-1,-1,-1,-1,2,4,6,8];
    private static Output DecodeAdp(byte[] src,bool hypatia,CancellationToken token)
    {
        int channels=U16(src,hypatia?12:4),rate=I32(src,hypatia?8:0);
        int start=hypatia?16:I32(src,192),frames=I32(src,hypatia?4:188);
        Require(channels is 1 or 2 && frames>0 && frames<=LegacyCompression.MaxOutput/(2*channels));
        Require(start>=(hypatia?16:196) && start<=src.Length-(frames*channels+1)/2);
        return DeltaAdp(src.AsSpan(start,(frames*channels+1)/2),channels,rate,frames*channels,hypatia?1:-1,token,hypatia);
    }
    private static Output DecodeCrossNet(byte[] src,CancellationToken token)
    {
        int channels=U16(src,22),rate=I32(src,24),at=checked(20+I32(src,16)), shift=2;
        Require(channels is 1 or 2 && at>=36 && I32(src,4)+8L==src.Length);
        while(at<src.Length)
        {
            var row=Slice(src,at,8);
            int length=I32(row,4);
            var body=Slice(src,at+8,length);
            if(At(row,0,"shft"u8))
            {
                Require(body.Length>=4);
                shift=BinaryPrimitives.ReadInt32LittleEndian(body);if(shift<0)shift=2;
            }
            if(At(row,0,"data"u8))
            {
                Require(shift<=8 && length%channels==0);
                return DeltaAdp(body,channels,rate,length*2,shift,token,true,groupByChannel:true);
            }
            at=checked(at+8+length+(length&1));
        }
        throw new InvalidDataException("CrossNet 音频缺少 data 段");
    }

    private static Output DeltaAdp(ReadOnlySpan<byte> data,int channels,int rate,int count,int shift,CancellationToken token,bool lowFirst,bool groupByChannel=false)
    {
        Require(count>0 && count<=LegacyCompression.MaxOutput/2);
        byte[] dst=new byte[count*2];
        int[] sample=new int[channels],index=new int[channels];
        for(int i=0;i<count;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int input=groupByChannel && channels==2?i/4*2+i%2:i/2;
            int side=groupByChannel && channels==2?i/2&1:i&1;
            int code=(data[input]>>((side==0)==lowFirst?0:4))&15;
            int c=i%channels, n=code&7;
            int delta=(2*n+1)*ImaSteps[index[c]+(shift<0?0:8)];
            delta=shift<0?delta>>3:delta<<shift;
            sample[c]=Math.Clamp(sample[c]+((code&8)==0?delta:-delta),short.MinValue,short.MaxValue);
            index[c]=Math.Clamp(index[c]+IndexDelta[n],0,shift<0?88:48);
            Store(dst,i*2,sample[c]);
        }
        return Pcm(dst,channels,rate,16);
    }

    private static Output DecodeWady(byte[] src,CancellationToken token)
    {
        int length=I32(src,12), channels=U16(src,34);
        Require(src.Length>=48 && length==src.Length-48 && channels is 1 or 2 && length<=LegacyCompression.MaxOutput/2 &&
            length%channels==0 && U16(src,46)==16);
        var dst=new byte[length*2];int[] sample=new int[channels];
        for(int i=0;i<length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int c=i%channels,value=src[48+i];
            sample[c]=value>=128?value<<9:sample[c]+src[5]*unchecked((short)WadyDelta[value]);
            Store(dst,i*2,sample[c]);
        }
        return FormattedPcm(dst,src.AsSpan(32,16));
    }
    private static Output DecodeWape(byte[] src,CancellationToken token)
    {
        int size=I32(src,44);
        Require(At(src,36,"data"u8) && size>0 && size<=LegacyCompression.MaxOutput);
        byte[] dst=new byte[size];
        int bit=48*8,count=0;
        int Bits(int n)
        {
            Require(bit+n<=(long)src.Length*8);
            int value=0;
            for(int i=0;i<n;i++,bit++)value=(value<<1)|((src[bit/8]>>(7-(bit%8)))&1);
            return value;
        }
        ReadOnlySpan<int> small=[-4,-2,2,4],large=[-8,-6,6,8];
        while(count<size)
        {
            if((count&0xffff)==0)token.ThrowIfCancellationRequested();
            if(Bits(1)==0)dst[count++]=(byte)(Bits(7)<<1);
            else
            {
                Require(count>0);
                if(Bits(1)==0){dst[count]=unchecked((byte)(dst[count-1]+small[Bits(2)]));count++;}
                else if(Bits(1)==0){dst[count]=unchecked((byte)(dst[count-1]+large[Bits(2)]));count++;}
                else
                {
                    int run=Bits(5);
                    if(run==31)run+=Bits(8);
                    run++;Require(run<=size-count);
                    dst.AsSpan(count,run).Fill(dst[count-1]);count+=run;
                }
            }
            if(dst[count-1]==254)dst[count-1]=255;
        }
        return FormattedPcm(dst,src.AsSpan(20,16));
    }

    private static Output DecodeAdx(byte[] b,CancellationToken token)
    {
        int size=B16(b,2),channels=Slice(b,7,1)[0],rate=B32(b,8),frames=B32(b,12),cutoff=B16(b,16);
        Require(size>=22 && At(b,size-2,"(c)CRI"u8) && B16(b,18)==0x400 && channels is >=1 and <=8 &&
            rate is >=8000 and <=192000 && cutoff>0 && cutoff<rate/2 && frames>0 && frames<=LegacyCompression.MaxOutput/(2*channels));
        int pos=4+size, blocks=(frames+31)/32;
        Require(pos+(long)blocks*channels*18<=b.Length);
        double y=Math.Sqrt(2)-1,x=Math.Sqrt(2)-Math.Cos(2*Math.PI*cutoff/rate);
        double k=(x-Math.Sqrt((x+y)*(x-y)))/y;
        int a=(int)Math.Floor(k*8192), c=(int)Math.Floor(-k*k*4096);
        int[] old=new int[channels],last=new int[channels];
        byte[] output=new byte[frames*channels*2];
        for(int i=0;i<blocks;i++)
        {
            token.ThrowIfCancellationRequested();
            for(int channel=0;channel<channels;channel++,pos+=18)
            {
                int scale=(short)B16(b,pos)+1;Require(scale>0);
                for(int n=0;n<32;n++)
                {
                    int f=i*32+n;if(f>=frames)break;
                    int value=(b[pos+2+n/2]>>((n&1)==0?4:0))&15;
                    int sample=Math.Clamp((value<8?value:value-16)*scale+
                        ((a*last[channel]+c*old[channel])>>12),short.MinValue,short.MaxValue);
                    old[channel]=last[channel];last[channel]=sample;Store(output,2*(f*channels+channel),sample);
                }
            }
        }
        return Pcm(output,channels,rate,16);
    }

    private static Output DecodeRha(byte[] b,CancellationToken token)
    {
        int schema=B16(b,0),at=schema==0x10b?2:0;
        ReadOnlySpan<int> rates=[44100,48000,32000];
        ReadOnlySpan<int> mpeg1=[0,32,40,48,56,64,80,96,112,128,160,192,224,256,320];
        ReadOnlySpan<int> mpeg2=[0,8,16,24,32,40,48,56,64,80,96,112,128,144,160];
        using var dst=new MemoryStream();Span<byte> hdr=stackalloc byte[4];
        while(at<b.Length)
        {
            token.ThrowIfCancellationRequested();
            uint packed=(uint)B16(b,at);at+=2;
            uint header=0xfffb0000|packed;
            int padding=0;byte fill=0;
            if(schema==0x10b)
            {
                if((packed&0x3000)!=0){padding=U16(b,at);at+=2;fill=(packed&0x1000)!=0?(byte)0:(byte)255;}
                header=((packed&15)<<4)|((packed&0x7f0)<<5)|((packed&0x800)<<8)|0xfff30004;
            }
            int divisor=header>>19==0x1fff?1:2;
            int freq=(int)(header>>10)&3,rate=(int)(header>>12)&15;
            Require(freq<=2 && rate is >0 and <15);
            int len=144000*(divisor==1?mpeg1[rate]:mpeg2[rate])/rates[freq]+(int)((header>>9)&1)-4;
            Require(len>=padding && dst.Length+len+4<=LegacyCompression.MaxOutput);
            BinaryPrimitives.WriteUInt32BigEndian(hdr,header);dst.Write(hdr);
            dst.Write(Slice(b,at,len-padding));at+=len-padding;
            for(int i=0;i<padding;i++)dst.WriteByte(fill);
        }
        return Mpeg(dst.ToArray(),token);
    }

    internal static byte[] Ike(byte[] input,CancellationToken token)
    {
        Require(input.Length>=19 && At(input,2,"ike"u8));
        int size=input[11]+(input[12]<<8)+((input[10]>>2)<<16);
        Require(size>0 && size<=LegacyCompression.MaxOutput);
        byte[] dst=new byte[size];
        int at=13,bits=0,pending=0,position=0;
        int Byte(){Require(at<input.Length);return input[at++];}
        int Bit()
        {
            int value=bits&1;bits>>=1;
            if(--pending==0){bits=Byte()|(Byte()<<8);pending=16;}
            return value;
        }
        pending=1;Bit();
        while(position<size)
        {
            if((position&0xffff)==0)token.ThrowIfCancellationRequested();
            if(Bit()!=0){dst[position++]=(byte)Byte();continue;}
            int offset,count;
            if(Bit()!=0)
            {
                offset=Byte()-256;
                int shift=Bit()==0?256:0;
                if(Bit()==0)
                {
                    offset-=512;
                    if(Bit()==0)
                    {
                        shift=2*shift+(Bit()==0?256:0);offset-=512;
                        if(Bit()==0)
                        {
                            shift=2*shift+(Bit()==0?256:0);offset-=1024;
                            if(Bit()==0){shift=2*shift+(Bit()==0?256:0);offset-=2048;}
                        }
                    }
                }
                offset-=shift;
                count=3;
                while(count<7 && Bit()==0)count++;
                if(count==7)
                {
                    if(Bit()!=0)count+=Bit();
                    else if(Bit()!=0)count=17+Byte();
                    else count=9+4*Bit()+2*Bit()+Bit();
                }
            }
            else
            {
                offset=Byte()-256;
                if(Bit()!=0)
                {
                    offset-=256;
                    if(Bit()==0)offset-=1024;
                    if(Bit()==0)offset-=512;
                    if(Bit()==0)offset-=256;
                }
                else if(offset==-1)
                {
                    Require(Bit()!=0);
                    continue;
                }
                count=2;
            }
            Require(position+offset>=0);
            for (int i=0;i<count && position<size;i++,position++)dst[position]=dst[position+offset];
        }
        return dst;
    }
}
