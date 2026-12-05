using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyAudio
{
    private static readonly ushort[] HcaCrcTable=BuildHcaCrc();
    private sealed record HcaShape(int Channels,int Rate,int SampleBytes);

    internal static void Validate(string path,string name,string reader,CancellationToken token,string? root=null)
    {
        if(reader!="HCA"){Decode(path,name,reader,token,root:root);return;}
        using var file=File.OpenRead(path);
        Require(file.Length is >=8 and <=GameAudioPorts.Limit);
        var raw=new byte[(int)file.Length];
        file.ReadExactly(raw);
        HcaHeader(raw,token);
    }

    private static HcaShape HcaHeader(ReadOnlySpan<byte> h,CancellationToken token)
    {
        Require(h.Length>=42 && At(h,0,"HCA\0"u8) && At(h,8,"fmt\0"u8) &&
            B16(h,4)==0x200 && At(h,24,"comp"u8));
        int start=B16(h,6),channels=h[12],rate=h[13]<<16|h[14]<<8|h[15],blocks=B32(h,16),stride=B16(h,28);
        Require(channels is >=1 and <=8 && rate is >=1000 and <=192000 && blocks>0 && stride>=8 &&
            start>=42 && start+stride*(long)blocks==h.Length && B16(h,20)==0 && B16(h,22)==0);
        long pcmBytes=blocks*1024L*channels*4;
        Require(pcmBytes>0 && pcmBytes<=LegacyCompression.MaxOutput && Crc(h[..start])==0);
        for(int pos=40;pos<start-2;)
        {
            var rest=h.Slice(pos,start-2-pos);
            if(rest.StartsWith("ciph"u8))
            {
                Require(rest.Length>=6 && B16(rest,4)==0);
                pos+=6;
            }
            else if(rest.StartsWith("ath\0"u8) && rest.Length>=6)pos+=6;
            else if(rest.StartsWith("loop"u8) && rest.Length>=16)pos+=16;
            else if(rest.StartsWith("rva\0"u8) && rest.Length>=8 && B32(rest,4)==0x3f800000)pos+=8;
            else if(rest.StartsWith("pad\0"u8))break;
            else throw new InvalidDataException("HCA 的附加区块未通过核验");
        }
        for(int i=0,pos=start;i<blocks;i++,pos+=stride)
        {
            if((i&127)==0)token.ThrowIfCancellationRequested();
            var block=h.Slice(pos,stride);
            Require(block[0]==255 && block[1]==255 && Crc(block)==0);
        }
        return new(channels,rate,(int)pcmBytes);
    }

    private static Output DecodeHca(byte[] data,string path,CancellationToken token)
    {
        var shape=HcaHeader(data,token);
        byte[] wave=KirikiriMedia.DecodePcmWave(path,"hca",shape.Channels,shape.Rate,true,token);
        Require(wave.Length==44+shape.SampleBytes);
        for(int i=44;i<wave.Length;i+=4)
        {
            if((i&0xffff)==44)token.ThrowIfCancellationRequested();
            // The HCA decoder uses the opposite IMDCT polarity to the reference output.
            float value=-BinaryPrimitives.ReadSingleLittleEndian(wave.AsSpan(i));
            Require(float.IsFinite(value));
            BinaryPrimitives.WriteSingleLittleEndian(wave.AsSpan(i),value==0?0:Math.Clamp(value,-1,1));
        }
        return new(wave,".wav");
    }

    private static int Crc(ReadOnlySpan<byte> bytes)
    {
        ushort value=0;
        foreach(byte entry in bytes)value=(ushort)((value<<8)^HcaCrcTable[(value>>8)^entry]);
        return value;
    }

    private static ushort[] BuildHcaCrc()
    {
        var table=new ushort[256];
        for(int i=0;i<table.Length;i++)
        {
            int value=i<<8;
            for(int bit=0;bit<8;bit++)value=((value<<1)^((value&0x8000)!=0?0x8005:0))&0xffff;
            table[i]=(ushort)value;
        }
        return table;
    }
}
