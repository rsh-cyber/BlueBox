using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static byte[] RestoreLegacyPack(byte[] bytes,Entry entry,CancellationToken token)
    {
        switch(entry.Method)
        {
            case Storage.AgsProgression:
                return ApplyAgsMask(bytes,entry.Key,(byte)entry.Expanded,token);
            case Storage.FlyingShine2:
                if(entry.Name.EndsWith(".ogg",StringComparison.OrdinalIgnoreCase))
                {
                    if(bytes.AsSpan().StartsWith("OggS"u8) && bytes[26]!=1 && bytes[27]==30 &&
                       bytes.AsSpan(28,7).SequenceEqual("\u0001vorbis"u8))bytes[26]=1;
                    return bytes;
                }
                byte mask=(byte)(bytes[^1]^10);
                if((bytes[^2]^mask)==13)
                    for(int i=0;i<bytes.Length;i++)
                    {
                        if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                        bytes[i]^=mask;
                    }
                return bytes;
            case Storage.UcomPeriodic:
                for(int i=0;i<bytes.Length;i++)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    if(i%5!=0)bytes[i]^=0x45;
                }
                return bytes;
            case Storage.TmrScript:return ReadTmrScript(bytes,token);
            case Storage.UmaWave:
                var format=bytes.AsSpan(0,entry.Expanded);
                var samples=bytes.AsSpan(entry.Expanded);
                return WrapArchiveWave(format,entry.Key==0?samples:LegacyCompression.Lzss(samples,token));
            case Storage.RecFrame:return RestoreRecFrame(bytes,entry.Frame!,token);
            case Storage.LsdExpand:return RestoreLsdRuns(bytes,entry.Expanded,entry.Key,token);
            case Storage.SquadraLz:return RestoreSquadra(bytes,entry.Expanded,token);
            default:throw new InvalidDataException("封包条目缺少读法");
        }
    }

    private static byte[] ApplyAgsMask(byte[] bytes,byte initial,byte step,CancellationToken token)
    {
        byte value=initial;
        for(int i=0;i<bytes.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            bytes[i]^=value;
            value=unchecked((byte)(value+step));
        }
        return bytes;
    }

    private static byte[] ReadTmrScript(byte[] bytes,CancellationToken token)
    {
        Check(bytes.Length>=10);
        int count=Count(U32(bytes));
        int at=4;
        for(int i=0;i<count;i++)
        {
            Check(at<=bytes.Length-6);
            int size=U16(bytes.AsSpan(at))-4;
            Check(size>=0 && size<=bytes.Length-at-6);
            at+=6+size;
        }

        at=4;
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            int n=U16(bytes.AsSpan(at))-4;at+=6;
            for(int j=0;j<n;j++,at++)bytes[at]=SwapNibbles(bytes[at]);
        }
        return bytes;
    }

    private static byte[] WrapArchiveWave(ReadOnlySpan<byte> format,ReadOnlySpan<byte> pcm)
    {
        Check(format.Length>=16 && pcm.Length<=LegacyCompression.MaxOutput);
        int start=28+format.Length;
        byte[] wave=new byte[checked(start+pcm.Length)];
        "RIFF"u8.CopyTo(wave);
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(4),wave.Length-8);
        "WAVEfmt "u8.CopyTo(wave.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(16),format.Length);
        format.CopyTo(wave.AsSpan(20));
        "data"u8.CopyTo(wave.AsSpan(start-8));
        BinaryPrimitives.WriteInt32LittleEndian(wave.AsSpan(start-4),pcm.Length);
        pcm.CopyTo(wave.AsSpan(start));
        return wave;
    }

    private static byte[] RestoreRecFrame(byte[] bytes,FrameGeometry frame,CancellationToken token)
    {
        var bits=new BurikoBits(bytes);
        var pixels=new byte[frame.ByteCount];
        for(int at=0;at<pixels.Length;)
        {
            if((at&0xfff)==0)token.ThrowIfCancellationRequested();
            if(bits.Take(1)==0)
            {
                pixels[at++]=(byte)bits.Take(8);
                continue;
            }
            int distance=bits.Take(8),length=bits.Take(8);
            Check(distance>0 && distance<=at && length>0 && length<=pixels.Length-at);
            for(int i=0;i<length;i++,at++)pixels[at]=pixels[at-distance];
        }
        return PgdPng.Encode(new(){Width=frame.Width,Height=frame.Height,Bgra=pixels},token);
    }

    private static byte[] RestoreLsdRuns(byte[] bytes,int count,byte mode,CancellationToken token)
    {
        if(mode==0)
        {
            Check(bytes.Length>=count);
            return bytes.AsSpan(0,count).ToArray();
        }
        byte[] output=new byte[count];
        int at=0,to=0;
        while(to<count && at<bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            int control=Next(),size,kind;
            if(control>=192)
            {
                kind=control&240;
                if(kind==240)break;
                size=((control&15)<<8)|Next();
            }
            else
            {
                kind=control&192;size=control&63;
            }
            Check(size<=count-to);
            if(kind is 64 or 208)
            {
                Check(at<=bytes.Length-size);
                bytes.AsSpan(at,size).CopyTo(output.AsSpan(to));at+=size;
            }
            else if(kind is 128 or 224)
                output.AsSpan(to,size).Fill((byte)Next());
            to+=size;
        }
        return output;

        int Next()
        {
            Check(at<bytes.Length);
            return bytes[at++];
        }
    }

    private static byte[] RestoreSquadra(byte[] bytes,int length,CancellationToken token)
    {
        byte[] output=new byte[length];
        byte[] history=new byte[4096];
        var stream=new ArchiveLittleBits(bytes);
        int write=0xfc0;
        for(int index=0;index<length;)
        {
            if((index&0xfff)==0)token.ThrowIfCancellationRequested();
            if(stream.Take(1)==0)Emit((byte)stream.Take(8));
            else
            {
                int width=stream.Take(1)==0?4:6;
                int source=stream.Take(12),n=3+stream.Take(width);
                for(int i=0;i<n && index<length;i++)Emit(history[source++&0xfff]);
            }

            void Emit(byte value)
            {
                output[index++]=value;
                history[write++&0xfff]=value;
            }
        }
        return output;
    }

    private static byte SwapNibbles(byte value)=>(byte)((value>>4)|(value<<4));
}
