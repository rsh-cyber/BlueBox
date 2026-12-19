using System.IO.Compression;

namespace BlueBox.Core;

internal static partial class LegacyCompression
{
    internal const int MaxOutput = 128 * 1024 * 1024;

    internal static void Zstandard(ReadOnlySpan<byte> source, Span<byte> destination, CancellationToken token)
    {
        if (source.IsEmpty || destination.Length > MaxOutput)
            throw new InvalidDataException("Zstandard 数据长度无效。");
        token.ThrowIfCancellationRequested();
        using var decompressor = new ZstdSharp.Decompressor();
        try
        {
            decompressor.SetParameter(ZstdSharp.Unsafe.ZSTD_dParameter.ZSTD_d_windowLogMax, 27);
            if (decompressor.Unwrap(source, destination) != destination.Length)
                throw new InvalidDataException("Zstandard 解压长度与索引不一致。");
        }
        catch (ZstdSharp.ZstdException error)
        {
            throw new InvalidDataException("Zstandard 压缩数据无效。", error);
        }
        token.ThrowIfCancellationRequested();
    }

    internal static void ApplyCadathWords(Span<byte> segment,CancellationToken token)
    {
        const uint seed=0x3977141b;
        uint key=seed;
        for(int i=0;i<segment.Length;i+=4)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            key=System.Numerics.BitOperations.RotateLeft(key,3);
            for(int j=0;j<Math.Min(4,segment.Length-i);j++)segment[i+j]^=(byte)(key>>(j*8));
            key+=seed;
        }
    }


    internal static byte[] Lzss(ReadOnlySpan<byte> source, CancellationToken token, int? expected = null,
        byte fill = 0, int ringStart = 0xFEE, int budget = MaxOutput, bool positionThenLength = false, int windowSize = 4096,
        bool stopAtExpected = false, ReadOnlySpan<byte> preset = default, bool completeStream = false)
    {
        if (expected is <= 0 || expected > budget || windowSize is <32 or >65536 || !System.Numerics.BitOperations.IsPow2(windowSize) ||
            ringStart<0 || ringStart>=windowSize)
            throw new InvalidDataException("LZSS 展开长度或字典起点不正确");
        byte[] window = new byte[windowSize];
        int windowMask=windowSize-1;
        if (!preset.IsEmpty)
        {
            if (preset.Length != window.Length)
                throw new InvalidDataException("LZSS 预置字典长度与窗口不同。");
            preset.CopyTo(window);
        }
        else if (fill != 0) Array.Fill(window, fill);
        using var output = new MemoryStream(expected ?? Math.Min(source.Length, 65536));
        int input = 0;
        while (input < source.Length && !ReachedExpected())
        {
            token.ThrowIfCancellationRequested();
            int flags = source[input++];
            if (completeStream && input == source.Length) throw new InvalidDataException("LZSS 标志字节没有后续数据。");
            for (int bit = 0; bit < 8 && input < source.Length && !ReachedExpected(); bit++)
            {
                if ((flags & (1 << bit)) != 0)
                {
                    Write(source[input++]);
                    continue;
                }
                if (source.Length - input < 2) throw new InvalidDataException("LZSS 回引被截断");
                int lo = source[input++], hi = source[input++];
                int position = ((positionThenLength ? hi & 15 : hi >> 4) << 8) | lo;
                int length = 3 + (positionThenLength ? hi >> 4 : hi & 15);
                if (completeStream && length > (expected ?? budget) - output.Length)
                    throw new InvalidDataException("LZSS 回引会超过预期长度或输出上限。");
                for (int i = 0; i < length && !ReachedExpected(); i++) Write(window[(position + i) & windowMask]);
            }
        }
        if (completeStream && input != source.Length)
            throw new InvalidDataException("LZSS 达到预期长度后仍有未解压的数据。");
        if (expected.HasValue && output.Length != expected.Value)
            throw new InvalidDataException("LZSS 展开长度与格式字段不符");
        return output.ToArray();

        bool ReachedExpected() => stopAtExpected && expected.HasValue && output.Length == expected.Value;

        void Write(byte value)
        {
            if (output.Length >= (expected ?? budget))
                throw new InvalidDataException("LZSS 输出超过声明长度或处理预算");
            output.WriteByte(value);
            window[ringStart++ & windowMask] = value;
        }
    }

    internal static byte[] Huffman(ReadOnlySpan<byte> data,int length,CancellationToken token)
    {
        if(length<=0 || length>MaxOutput)throw new InvalidDataException("Huffman 输出尺寸无效");
        var bits=new BurikoBits(data);
        var children=new (int Left,int Right)[256];
        int nodes=0;
        int root=Tree(ref bits);
        var output=new byte[length];
        for(int i=0;i<output.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int n=root;
            while(n>=256)
            {
                var branch=children[n-256];
                n=bits.Take(1)==0?branch.Left:branch.Right;
            }
            output[i]=(byte)n;
        }
        return output;
        int Tree(ref BurikoBits input)
        {
            if(input.Take(1)==0)return input.Take(8);
            if(nodes>=children.Length)throw new InvalidDataException("Huffman 树超出范围");
            int id=nodes++;
            children[id]=(Tree(ref input),Tree(ref input));
            return 256+id;
        }
    }

    internal static byte[] Inflate(ReadOnlySpan<byte> source, CancellationToken token, int? expected = null)
    {
        if (expected is <= 0 or > MaxOutput) throw new InvalidDataException("zlib 输出长度超出预算");
        using var input = new MemoryStream(source.ToArray(), false);
        using var zip = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream(expected ?? Math.Min(source.Length, 65536));
        byte[] buffer = new byte[65536];
        int read;
        while ((read = zip.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            if (output.Length + read > (expected ?? MaxOutput)) throw new InvalidDataException("zlib 展开长度超出范围");
            output.Write(buffer, 0, read);
        }
        if (expected.HasValue && output.Length != expected.Value)
            throw new InvalidDataException("zlib 展开长度与声明不符");
        return output.ToArray();
    }

    internal static byte[] ExpandAquarium(ReadOnlySpan<byte> bytes,int size,CancellationToken token)
    {
        Validate(size is >0 and <=MaxOutput);
        int at=0,write=0,end=bytes.Length;
        byte[] raw=new byte[size];
        while(write<size)
        {
            if((write&0xffff)<256)token.ThrowIfCancellationRequested();
            Validate(at<end);
            byte b=bytes[at++];
            if(b!=0){raw[write++]=b;continue;}
            Validate(at<end);
            int n=bytes[at++];
            if(n==0){raw[write++]=0;continue;}
            Validate(at<=end-2 && n<=size-write);
            int distance=System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes[at..]);at+=2;
            Validate(distance>0 && distance<=write);
            for(int i=0;i<n;i++,write++)raw[write]=raw[write-distance];
        }
        return raw;

        static void Validate(bool allowed)
        {
            if(!allowed)throw new InvalidDataException("Aquarium 压缩流的范围不合法。");
        }
    }

    internal static void ApplyAgs32Mask(Span<byte> data,uint key,CancellationToken token)
    {
        for(int offset=0;offset<data.Length;offset+=4)
        {
            if((offset&65535)==0)token.ThrowIfCancellationRequested();
            int block=offset/4;
            uint mask=System.Numerics.BitOperations.RotateLeft(unchecked(key+(uint)(block/31)),block%31);
            for(int i=0,amount=Math.Min(4,data.Length-offset);i<amount;i++)data[offset+i]^=(byte)(mask>>(8*i));
        }
    }

    internal static bool TpwBitmap(ReadOnlySpan<byte> bytes)
    {
        return bytes.Length>=54 && bytes.StartsWith("BM"u8) &&
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes[2..])==bytes.Length &&
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes[14..]) is 40 or 52 or 56 or 108 or 124;
    }

    internal static byte[] Tpw(byte[] src,CancellationToken token,int limit=MaxOutput){
        static void Check(bool ok)
        {
            if(!ok)throw new InvalidDataException("TPW 压缩数据或输出长度无效");
        }
        Check(src.Length>=10);
        int count=BitConverter.ToInt32(src,4);Check(count>0 && count<=limit);
        int stride=BitConverter.ToUInt16(src,8),ip=10,op=0;
        var output=new byte[count];
        int Byte(){Check(ip<src.Length);return src[ip++];}
        int Word()=>Byte()+(Byte()<<8);
        while(op<count){
            token.ThrowIfCancellationRequested();
            int code=Byte();Check(code!=0);
            if(code<64){
                Check(code<=count-op && code<=src.Length-ip);
                src.AsSpan(ip,code).CopyTo(output.AsSpan(op));ip+=code;op+=code;continue;
            }
            if(code>=192){
                int n=Math.Min((code&63)+3,count-op),slot=Byte(),delta=(slot&63)-stride*(1+(slot>>6));
                Check(delta<0 && op+delta>=0);
                for(int i=0;i<n;i++,op++)output[op]=output[op+delta];
                continue;
            }
            int width=code<=111?1:code<=159?2:3;
            int repeat=code is 111 or 159 or 191?Word():code-(width==1?61:width==2?110:158);
            Check(repeat>0);int bytes=Math.Min(repeat*width,count-op);
            int seed=Math.Min(bytes,width);Check(ip+seed<=src.Length);
            for(int j=0;j<bytes;j++)output[op++]=src[ip+j%width];
            ip+=seed;
        }
        return output;
    }

    internal static byte[] Mokopro(ReadOnlySpan<byte> source, CancellationToken token)
    {
        if (source.Length <= 8 || !source.StartsWith("NNNN"u8)) throw new InvalidDataException("Mokopro 容器头无效");
        int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(source[4..]);
        var packed = source[8..].ToArray();
        for (int i = packed.Length - 2; i >= 0; i--)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            packed[i] ^= (byte)(0x23 ^ packed[i+1]);
            packed[i+1] ^= (byte)(1 ^ packed[i]);
        }
        return Lzss(packed, token, length, fill: 0x20);
    }
}
