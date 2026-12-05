using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal static class AudioProof
{
    private const int PageHeaderBytes = 27;
    private const int MaxPageBytes = PageHeaderBytes + 255 + 255 * 255;

    internal static bool TryReadExactly(Stream stream, Span<byte> bytes) =>
        bytes.Length <= stream.Length - stream.Position && stream.ReadAtLeast(bytes, bytes.Length, false) == bytes.Length;

    internal static bool HasSupportedHeader(Stream stream){
        Span<byte> header=stackalloc byte[42];
        int n=stream.ReadAtLeast(header,header.Length,false);
        if(n<12)return false;
        if(header.StartsWith("OggS"u8)){
            if(n<PageHeaderBytes || header[4]!=0 || (header[5]&2)==0 || header[26]==0)return false;
            stream.Position=PageHeaderBytes;
            Span<byte> sizes=stackalloc byte[255];
            var table=sizes[..header[26]];
            if(!TryReadExactly(stream,table) || table[0]<8 || table[0]>stream.Length-stream.Position ||
               !TryReadExactly(stream,header[..8]))return false;
            return header[..8].SequenceEqual("OpusHead"u8) || (header[0]==1 && header.Slice(1,6).SequenceEqual("vorbis"u8));
        }
        if(header.StartsWith("fLaC"u8))
            return n==42 && (header[4]&127)==0 && header[5]==0 && header[6]==0 && header[7]==34 && stream.Length>42;
        if(!header.StartsWith("RIFF"u8) || !header.Slice(8,4).SequenceEqual("WAVE"u8))return false;
        long length=8L+BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if(length>stream.Length)return false;
        bool format=false;stream.Position=12;
        for(int chunk=0;chunk<128 && stream.Position+8<=length;chunk++){
            if(!TryReadExactly(stream,header[..8]))return false;
            uint size=BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            long next=stream.Position+size;
            if(next>length)return false;
            if(header.StartsWith("fmt "u8) && size>=16){
                if(!TryReadExactly(stream,header[..16]))return false;
                format=BinaryPrimitives.ReadUInt16LittleEndian(header)!=0 && BinaryPrimitives.ReadUInt16LittleEndian(header[2..])>0 &&
                    BinaryPrimitives.ReadUInt32LittleEndian(header[4..])>0;
            }else if(header.StartsWith("data"u8) && size>0 && format)return true;
            stream.Position=next+(size&1);
        }
        return false;
    }
    internal static bool CompletePcm(Stream stream, CancellationToken token)
    {
        Span<byte> info=stackalloc byte[24];stream.Position=0;
        if(!TryReadExactly(stream,info[..12]) || !info.StartsWith("RIFF"u8) || !info.Slice(8,4).SequenceEqual("WAVE"u8) ||
           8L+BinaryPrimitives.ReadUInt32LittleEndian(info[4..])!=stream.Length)return false;
        int align=0;bool samples=false;
        while(stream.Position<stream.Length){
            token.ThrowIfCancellationRequested();
            if(!TryReadExactly(stream,info[..8]))return false;
            uint length=BinaryPrimitives.ReadUInt32LittleEndian(info[4..]);
            long padded=length+(long)(length&1);
            if(padded>stream.Length-stream.Position)return false;
            long end=stream.Position+padded;
            if(info.StartsWith("fmt "u8)){
                if(align!=0 || length<16 || !TryReadExactly(stream,info[..16]))return false;
                int type=BinaryPrimitives.ReadUInt16LittleEndian(info);
                int channels=BinaryPrimitives.ReadUInt16LittleEndian(info[2..]),bits=BinaryPrimitives.ReadUInt16LittleEndian(info[14..]);
                uint rate=BinaryPrimitives.ReadUInt32LittleEndian(info[4..]);
                align=BinaryPrimitives.ReadUInt16LittleEndian(info[12..]);
                if(type is not (1 or 3) || channels==0 || bits is not (8 or 16 or 24 or 32 or 64) || type==3 && bits is not (32 or 64) ||
                   align!=channels*(bits/8) || rate==0 || (long)rate*align!=BinaryPrimitives.ReadUInt32LittleEndian(info[8..]))return false;
            }else if(info.StartsWith("data"u8)){
                if(align==0 || length==0 || length%align!=0)return false;
                samples=true;
            }
            stream.Position=end;
        }
        return samples;
    }

    internal static string? MediaDigest(Stream stream,CancellationToken token)
    {
        stream.Position=0;
        Span<byte> magic=stackalloc byte[4];
        if(!TryReadExactly(stream,magic))return null;
        stream.Position=0;
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] page=ArrayPool<byte>.Shared.Rent(MaxPageBytes);
        try
        {
            if(!magic.SequenceEqual("OggS"u8))
            {
                if(!CompletePcm(stream,token))return null;
                stream.Position=0;int count;
                while((count=stream.Read(page))>0){token.ThrowIfCancellationRequested();hash.AppendData(page,0,count);}
                return Convert.ToHexString(hash.GetHashAndReset());
            }
            bool ended=false;
            uint? serial=null;uint expectedPage=0;
            while(stream.Position<stream.Length)
            {
                token.ThrowIfCancellationRequested();
                if(ended || !TryReadExactly(stream,page.AsSpan(0,PageHeaderBytes)))return null;
                uint streamId=BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(14));
                uint pageNumber=BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(18));
                if((serial!=null && serial!=streamId) || pageNumber!=expectedPage++)return null;
                serial=streamId;
                var lacing=page.AsSpan(PageHeaderBytes,page[26]);
                if(!TryReadExactly(stream,lacing))return null;
                int bodyLength=0;
                foreach(byte segment in lacing)bodyLength+=segment;
                int bodyStart=PageHeaderBytes+lacing.Length, length=bodyStart+bodyLength;
                if(!TryReadExactly(stream,page.AsSpan(bodyStart,bodyLength)) ||
                   !MappedOggRepair.Validate(page.AsSpan(0,length),token))return null;
                ended=(page[5]&4)!=0;
                hash.AppendData(page,0,length);
            }
            return ended?Convert.ToHexString(hash.GetHashAndReset()):null;
        }
        finally { ArrayPool<byte>.Shared.Return(page); }
    }
}
