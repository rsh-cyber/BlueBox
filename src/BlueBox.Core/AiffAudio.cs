using System.Buffers.Binary;

namespace BlueBox.Core;

internal static class AiffAudio
{
    internal const string Owner="ArcFormats|GameRes.Formats.AiffAudio";
    internal sealed record Track(int Channels,int Bits,int Rate,long Offset,int Length);
    internal static Track Inspect(FileStream file)
    {
        static void Require(bool ok){if(!ok)throw new InvalidDataException("AIFF 的块、采样率或 PCM 长度无效");}
        Span<byte> h=stackalloc byte[18];file.ReadExactly(h[..12]);
        Require(h[..4].SequenceEqual("FORM"u8) && h[8..12].SequenceEqual("AIFF"u8) &&
                BinaryPrimitives.ReadUInt32BigEndian(h[4..])+8L==file.Length);
        int channels=0,bits=0,rate=0;long frames=-1,pcmAt=-1,pcmSize=0;
        while(file.Position<file.Length)
        {
            file.ReadExactly(h[..8]);uint size=BinaryPrimitives.ReadUInt32BigEndian(h[4..]);
            long start=file.Position,end=start+size+(size&1);Require(end<=file.Length);
            if(h[..4].SequenceEqual("COMM"u8))
            {
                Require(frames<0 && size>=18);file.ReadExactly(h);
                channels=BinaryPrimitives.ReadUInt16BigEndian(h);frames=BinaryPrimitives.ReadUInt32BigEndian(h[2..]);
                bits=BinaryPrimitives.ReadUInt16BigEndian(h[6..]);
                int exponent=BinaryPrimitives.ReadUInt16BigEndian(h[8..])-16383;
                ulong mantissa=BinaryPrimitives.ReadUInt64BigEndian(h[10..]);
                Require(channels is >=1 and <=8 && bits is 16 or 24 or 32 && exponent is >=0 and <=19 && (mantissa>>63)==1);
                int shift=63-exponent;Require((mantissa&((1UL<<shift)-1))==0);
                rate=(int)(mantissa>>shift);Require(rate is >=1 and <=384000);
            }
            else if(h[..4].SequenceEqual("SSND"u8))
            {
                Require(pcmAt<0 && size>=8);file.ReadExactly(h[..8]);
                long skip=BinaryPrimitives.ReadUInt32BigEndian(h);Require(skip<=size-8);
                pcmAt=start+8+skip;pcmSize=size-8-skip;
            }
            file.Position=end;
        }
        Require(frames>0 && pcmAt>=0 && frames*channels*(bits/8)==pcmSize && pcmSize<=128L*1024*1024);
        return new(channels,bits,rate,pcmAt,(int)pcmSize);
    }
    internal static void Convert(AssetRecord asset,string root,CancellationToken token)
    {
        using var file=File.OpenRead(asset.RawPath);
        var t=Inspect(file);file.Position=t.Offset;
        int padding=t.Length&1;
        byte[] wave=new byte[44+t.Length+padding];
        using(var stream=new MemoryStream(wave))
        using(var writer=new BinaryWriter(stream))
        {
            writer.Write("RIFF"u8);writer.Write(wave.Length-8);writer.Write("WAVEfmt "u8);writer.Write(16);
            int width=t.Bits/8,align=t.Channels*width;
            writer.Write((short)1);writer.Write((short)t.Channels);writer.Write(t.Rate);writer.Write(t.Rate*align);
            writer.Write((short)align);writer.Write((short)t.Bits);writer.Write("data"u8);writer.Write(t.Length);
            file.ReadExactly(wave.AsSpan(44,t.Length));
            for(int i=44;i<44+t.Length;i+=width)
            {
                if((i&0xffff)<width)token.ThrowIfCancellationRequested();
                wave.AsSpan(i,width).Reverse();
            }
        }
        string path=SafeFiles.Child(Path.Combine(root,"WAV"),asset.Id+".wav");
        asset.PreviewSha256=SafeFiles.WriteNew(path,wave);asset.PreviewPath=path;asset.PreviewByteLength=wave.Length;
        asset.State="AIFF 已转 WAV";
    }
}
