using System.Buffers.Binary;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static byte[] RestoreResourceBundle(byte[] data,Entry e,CancellationToken token)
    {
        switch(e.Method)
        {
            case Storage.NekoPack4Payload:return RestoreNekoPack4(data,token);
            case Storage.TriangleBmx:return LegacyPictures.ExpandTriangle(data.AsSpan(8),e.Expanded,token);
            case Storage.CgfPrefix:
                byte[] framed=new byte[12+data.Length-e.Key-8];
                if(e.Key==16)data.AsSpan(0,8).CopyTo(framed);
                data.AsSpan(e.Key+4).CopyTo(framed.AsSpan(8));
                return framed;
            case Storage.LeafADelta:return RestoreLeafADelta(data,e,token);
            case Storage.LeafPackSubtract:
                SubtractRepeating(data,e.Buffer!,token);
                return data;
            case Storage.BlitzBitmap:return LegacyPictures.RestoreBlitzBitmap(data,token);
            case Storage.UnisonLzs:return RestoreUnisonLzs(data,token);
            case Storage.DebonosuDeflate:
                byte[] inflated=SmallDeflate(data,e.Expanded,token);
                Check(inflated.Length==e.Expanded);
                return inflated;
            default:throw new InvalidDataException("条目的压缩方式无效");
        }
    }

    private static byte[] RestoreNekoPack4(byte[] data, CancellationToken token)
    {
        if (data.Length < 8) return data;

        Span<byte> header = stackalloc byte[4];
        uint key = (uint)data.Length / 8 + 0x22;
        for (int i = 0; i < header.Length; i++, key <<= 3)
            header[i] = (byte)(data[i] ^ key);

        uint expanded = U32(data.AsSpan(data.Length - 4));
        if (data.Length >= 12 && expanded <= LegacyCompression.MaxOutput &&
            (header[0] & 15) == 8 && header[0] >> 4 <= 7 && (header[1] & 32) == 0 &&
            BinaryPrimitives.ReadUInt16BigEndian(header) % 31 == 0)
        {
            byte[] packed = data[..^4];
            header.CopyTo(packed);
            try
            {
                byte[] unpacked = LegacyCompression.DecodeStream(packed, "zlib", expanded == 0 ? null : (int)expanded, token);
                if (unpacked.Length == expanded) return unpacked;
            }
            catch (InvalidDataException)
            {
                // The untouched member may be a stored media file.
            }
        }

        if (MappedOggRepair.Validate(data, token) || TrialExtractor.WholeMedia(data, token).Length > 0)
            return data;
        throw new InvalidDataException("NEKOPACK/4 条目未通过 zlib 或明文媒体校验。");
    }

    private static byte[] RestoreLeafADelta(byte[] packed,Entry e,CancellationToken token)
    {
        var data=LegacyCompression.Lzss(packed,token,e.Expanded);
        long width=U32(data),height=U32(data.AsSpan(4));
        if(width==0 || height==0 || width>(data.Length-32)/4/height)return data;
        long area=width*height;
        if(U16(data.AsSpan(16))!=1 || U16(data.AsSpan(18))!=32 || area<=0 || area>(data.Length-32)/4)return data;
        Span<byte> last=stackalloc byte[3];
        last.Clear();
        for(int p=32;p<32+4*area;p+=4)
        {
            if((p&0xffff)==0)token.ThrowIfCancellationRequested();
            int shift=data[p+3]-(e.Key&15);
            for(int lane=0;lane<3;lane++)
                data[p+lane]=last[lane]=unchecked((byte)(last[lane]+data[p+lane]+shift));
            data[p+3]=0;
        }
        return data;
    }

    private static void SubtractRepeating(byte[] bytes,byte[] key,CancellationToken token)
    {
        for(int i=0;i<bytes.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            bytes[i]=unchecked((byte)(bytes[i]-key[i%key.Length]));
        }
    }

    private static byte[] RestoreUnisonLzs(byte[] b,CancellationToken token)
    {
        int count=OutputLength(U32(b.AsSpan(4)));
        long flags=U32(b.AsSpan(12));
        Check(flags>0 && flags<=b.Length-16);
        int read=16+(int)flags,dst=0,slot=1;
        var history=new byte[4096];
        var output=new byte[count];
        for(int at=16;at<16+flags && dst<count;at++)
        {
            token.ThrowIfCancellationRequested();
            int mask=b[at];
            for(int bit=1;bit<256 && dst<count;bit<<=1)
            {
                if((bit&mask)!=0)
                {
                    Check(read<b.Length);
                    output[dst++]=history[slot++&4095]=b[read++];
                    continue;
                }
                Check(read<=b.Length-2);
                int word=U16(b.AsSpan(read)),length=(word>>12)+2,back=word&4095;
                read+=2;
                Check(length<=count-dst);
                while(length-->0)output[dst++]=history[slot++&4095]=history[back++&4095];
            }
        }
        Check(dst==count);
        if(count>=54 && At(output,"BM"u8) && U16(output.AsSpan(28))==32)
        {
            long first=U32(output.AsSpan(10));
            Check(first is >=54 && first<=count && (count-first)%4==0);
            for(int i=(int)first;i<count;i+=4)
            {
                if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                (output[i],output[i+2])=(output[i+2],output[i]);
                output[i+3]^=255;
            }
            if(first==66 && U32(output.AsSpan(54))==255 && U32(output.AsSpan(62))==0xff0000)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(54),0xff0000);
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(62),255);
            }
        }
        return output;
    }
}

internal static partial class LegacyPictures
{
    internal static byte[] RestoreBlitzBitmap(byte[] data,CancellationToken token)
    {
        int w=I(data,18),height=I(data,22),bpp=U(data,28),first=I(data,10);
        Need(height!=int.MinValue && first>=54 && first<=data.Length-2 && bpp is 24 or 32);
        int h=Math.Abs(height),num=PixelCount(w,h),depth=bpp/8;
        try
        {
            var pixels=LegacyCompression.Inflate(data.AsSpan(first),token,num*depth);
            return Raster(w,h,pixels,depth,height>0,depth==4,token).Body;
        }
        catch(InvalidDataException) when(data.Length==I(data,2) && data.Length-first==(long)((w*depth+3)&~3)*h)
        {
            int pitch=(w*depth+3)&~3;
            return Raster(w,h,data.AsSpan(first),depth,height>0,depth==4,token,pitch).Body;
        }
    }
}
