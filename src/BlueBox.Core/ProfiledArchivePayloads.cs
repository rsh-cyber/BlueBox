using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static byte[] ProfiledPayload(byte[] input,Entry entry,CancellationToken token)
    {
        switch(entry.Method)
        {
            case Storage.VnDictionary:
                byte[] plain=new byte[entry.Expanded];
                var bits=new BurikoBits(input);
                Span<byte> ring=stackalloc byte[16];ring.Clear();
                for(int i=0;i<plain.Length;i++)
                {
                    if((i&0xfff)==0)token.ThrowIfCancellationRequested();
                    byte value;
                    if(bits.Take(1)==0)value=(byte)bits.Take(8);
                    else
                    {
                        int bitsCount=0;
                        while(bits.Take(1)==0)Check(++bitsCount<=4);
                        int distance=(1<<bitsCount)|(bitsCount==0?0:bits.Take(bitsCount));
                        Check(distance<=16);
                        value=ring[(i-distance)&15];
                    }
                    ring[i&15]=value;plain[i]=value;
                }
                return plain;
            case Storage.PackageWords:
                var key=entry.Buffer!;
                int phase=input.Length/4&7;
                long boundary=Math.Min(input.Length,(entry.Expanded+3L)&~3L);
                for(int i=0;i<boundary;i++)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    int word=(i>>2)&phase;
                    input[i]^=key[4*word+(i&3)];
                }
                return input;
            case Storage.LazyPcm:
                Check(input.Length>=26);
                int length=checked((int)U32(input.AsSpan(22)));
                Check(length>0 && length<=input.Length-26);
                byte[] data=new byte[24+length];
                BinaryPrimitives.WriteInt32LittleEndian(data,16);
                BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(4),length);
                input.AsSpan(4,16).CopyTo(data.AsSpan(8));
                uint mask=0x4b5ab4a5;
                for(int i=0;i<length;i++)
                {
                    if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                    byte raw=(byte)(input[26+i]^mask);
                    data[24+i]=raw;mask=(mask<<9 | mask>>23&0x1f0)^raw;
                }
                return WarRiff(data);
            default:return ActressPayload(input,entry,token);
        }
    }

    private static byte[] ActressPayload(byte[] bytes,Entry entry,CancellationToken token)
    {
        var key=entry.Buffer!;
        bool chained=entry.Method==Storage.ActressChain;
        if(!chained)
        {
            if(entry.Name.EndsWith(".scr",StringComparison.OrdinalIgnoreCase))
            {
                if(bytes.Length==0 || bytes[0]!=(byte)'X')return bytes;
                ApplyMask(1,bytes.Length-1);
                bytes[0]=(byte)'N';
                return bytes;
            }
            if(At(bytes,"PAK "u8))
            {
                Check(bytes.Length>=12);
                int packed=checked((int)U32(bytes.AsSpan(4)));
                Check(packed>0 && packed<=bytes.Length-12);
                return LegacyCompression.Lzss(bytes.AsSpan(12,packed),token);
            }
            if(entry.Name.EndsWith(".wav",StringComparison.OrdinalIgnoreCase) && At(bytes,"RIFF"u8))
                return bytes;
        }
        ApplyMask(0,Math.Min(32,bytes.Length));
        if(!chained || At(bytes,"BM"u8))return bytes;
        Check(bytes.Length>4);
        return LegacyCompression.Lzss(bytes.AsSpan(4),token);

        void ApplyMask(int at,int n)
        {
            for(int i=0;i<n;i++)
            {
                if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                bytes[at+i]^=key[i%key.Length];
            }
        }
    }
}
