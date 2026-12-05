using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static byte[] RestoreArchiveDirectoryPayload(byte[] data,Entry e,CancellationToken token)
    {
        switch(e.Method)
        {
            case Storage.AstLzss:
                data=LegacyCompression.Lzss(data,token,e.Expanded,0xff);
                for(int i=0;i<data.Length;i++)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    data[i]^=255;
                }
                return data;
            case Storage.AdvScript:
                for(int i=8;i<data.Length;i++)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    data[i]^=255;
                }
                return data;
            case Storage.Abogado:
                var table=AbogadoTables.Value.AsSpan(256*e.Key,256);
                for(int i=0;i<data.Length;i++)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    data[i]=table[data[i]];
                }
                return data;
            case Storage.PajamasScript:
                byte key=0xc5;
                for(int i=0;i<data.Length;i++)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    data[i]^=key;
                    key+=0x5c;
                }
                return data;
            case Storage.EgoScript:return RestoreEgo(data,token);
            case Storage.AaruRle:return RestoreAaru(data,e.Expanded,token);
            case Storage.Sys98Lzss:return RestoreSystem98(data,e.Expanded,token);
            case Storage.GsPayload:
                uint mask=U32(e.Buffer!);
                for(int i=0;i<=data.Length-4;i+=4)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(i),U32(data.AsSpan(i))^mask);
                }
                return data;
            case Storage.LinLzss:return RestoreKaguya(data,e.Expanded,false,token);
            case Storage.UfLzss:return RestoreKaguya(data,e.Expanded,true,token);
            default:throw new InvalidDataException("缺少条目解码实现");
        }
    }

    private static byte[] RestoreEgo(byte[] data,CancellationToken token)
    {
        uint key=U32(data.AsSpan(12)),method=U32(data.AsSpan(8));
        int length=checked((int)U32(data.AsSpan(16)));
        Check(length>=4 && length<=data.Length-20);
        for(int i=0;i<length/4;i++)
        {
            if((i&0xff)==0)
            {
                token.ThrowIfCancellationRequested();
                key=method==2?~key:key==0?1u:0u;
            }
            key=unchecked(key+0x7654321);
            var word=data.AsSpan(20+i*4,4);
            BinaryPrimitives.WriteUInt32LittleEndian(word,U32(word)^key);
        }
        return data;
    }

    private static byte[] RestoreAaru(byte[] data,int chunks,CancellationToken token)
    {
        Check(chunks>=0 && chunks<=data.Length);
        using var output=new MemoryStream();
        int at=0;
        Span<byte> repeat=stackalloc byte[4096];
        for(int i=0;i<chunks;i++)
        {
            token.ThrowIfCancellationRequested();
            Check(at<data.Length);
            int mode=data[at++];
            if(mode<=1)
            {
                Check(mode!=0 || at<data.Length);
                int length=mode==0?data[at++]:256;
                Check(at<=data.Length-length && output.Length+length<=LegacyCompression.MaxOutput);
                output.Write(data.AsSpan(at,length));
                at+=length;
            }
            else
            {
                Check(at<=data.Length-(mode==3?3:1));
                int length=mode==3?U16(data.AsSpan(at)):mode;
                if(mode==3)at+=2;
                repeat.Fill(data[at++]);
                Check(output.Length+length<=LegacyCompression.MaxOutput);
                while(length>0)
                {
                    int n=Math.Min(length,repeat.Length);
                    output.Write(repeat[..n]);
                    length-=n;
                }
            }
        }
        return output.ToArray();
    }

    private static byte[] RestoreSystem98(ReadOnlySpan<byte> data,int length,CancellationToken token)
    {
        Check(length>0 && length<=LegacyCompression.MaxOutput);
        byte[] output=new byte[length],ring=new byte[4096];
        int at=0,dst=0,put=1;
        while(dst<length)
        {
            token.ThrowIfCancellationRequested();
            Check(at<data.Length);
            int flags=data[at++];
            for(int bit=1;bit<=128 && dst<length;bit<<=1)
            {
                Check(at<data.Length);
                if((flags&bit)!=0)Write(data[at++]);
                else
                {
                    Check(at<=data.Length-2);
                    int lo=data[at++],hi=data[at++],pos=(hi<<4)|(lo>>4),n=(lo&15)+3;
                    Check(n<=length-dst);
                    for(int i=0;i<n;i++)Write(ring[(pos+i)&4095]);
                }
            }
        }
        return output;
        void Write(byte value)
        {
            output[dst++]=value;ring[put++&4095]=value;
        }
    }

    private static byte[] RestoreKaguya(ReadOnlySpan<byte> data,int length,bool uf,CancellationToken token,bool stopAtZero=false,int ufOffsetBits=12,int ufRunBias=2)
    {
        Check(length>=0 && length<=LegacyCompression.MaxOutput);
        int mask=uf?(1<<ufOffsetBits)-1:255;
        byte[] output=new byte[length],ring=new byte[mask+1];
        var bits=new BurikoBits(data);
        int at=0,dst=0,put=uf?1:0xef,nibble=-1,flags=0,bit=0;
        while(dst<length)
        {
            if((dst&0xfff)==0)token.ThrowIfCancellationRequested();
            bool literal;
            if(uf)literal=bits.Take(1)!=0;
            else
            {
                bit>>=1;
                if(bit==0)
                {
                    Check(at<data.Length);
                    flags=data[at++];bit=128;
                }
                literal=(flags&bit)!=0;
            }
            if(literal)
            {
                Check(uf || at<data.Length);
                Write(uf?(byte)bits.Take(8):data[at++]);
                continue;
            }
            int source,count;
            if(uf)
            {
                source=bits.Take(ufOffsetBits);
                if(stopAtZero && source==0)break;
                count=bits.Take(4)+ufRunBias;
            }
            else
            {
                Check(at<data.Length);
                source=data[at++];
                if(nibble<0)
                {
                    Check(at<data.Length);
                    int lengths=data[at++];
                    count=(lengths&15)+2;nibble=lengths>>4;
                }
                else
                {
                    count=nibble+2;nibble=-1;
                }
            }
            if(uf)Check(count<=length-dst);
            for(int i=0;i<count && dst<length;i++)Write(ring[(source+i)&mask]);
        }
        return output;
        void Write(byte value)
        {
            output[dst++]=value;ring[put++&mask]=value;
        }
    }

    private static string DecodedMediaName(string name,ReadOnlySpan<byte> bytes)
    {
        if(bytes.StartsWith("RIFF"u8) && bytes.Length>=12 && bytes[8..].StartsWith("WAVE"u8))return Path.ChangeExtension(name,".wav");
        if(bytes.StartsWith("OggS"u8))return Path.ChangeExtension(name,".ogg");
        if(bytes.Length>=4 && bytes[0]==137 && bytes[1..].StartsWith("PNG"u8))return Path.ChangeExtension(name,".png");
        if(bytes.StartsWith("BM"u8))return Path.ChangeExtension(name,".bmp");
        return name;
    }
}
