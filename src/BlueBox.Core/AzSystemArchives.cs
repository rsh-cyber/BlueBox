using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const uint AzDefaultIndexKey=0xadd1f4aa;
    private const uint AzFixedKey=0xdeee346e;
    private const int AzHeaderSize=0x30;

    private static bool IsAzArchive(string key)=>key is "ARC/AZ" or "ARC/AZ/encrypted" or "ARC/AZ/ISAAC";

    private static bool AzArchiveCandidate(ReadOnlySpan<byte> header,long length,string key)
    {
        if(header.Length<AzHeaderSize || length<=AzHeaderSize)return false;
        if(key=="ARC/AZ")return true;
        if(key=="ARC/AZ/encrypted")return AzRotationIndexKey(header)!=0;
        Span<byte> magic=stackalloc byte[4];
        header[..4].CopyTo(magic);
        MaskAzIsaac(magic,0,unchecked((uint)length),CancellationToken.None);
        return At(magic,"ARC\0"u8);
    }

    private static uint AzRotationIndexKey(ReadOnlySpan<byte> header)=>U32(header) switch {
        0x53ea06eb=>AzDefaultIndexKey,
        0x74f98f2f=>AzFixedKey,
        _=>0
    };

    private static bool AzSystemArchive(string path)=>Path.GetFileName(path).Equals("system.arc",StringComparison.OrdinalIgnoreCase);

    private static string? AzSystemCompanion(string path)
    {
        if(AzSystemArchive(path))return null;
        using var file=File.OpenRead(path);
        Span<byte> stamp=stackalloc byte[4];
        if(file.Read(stamp)!=stamp.Length || AzRotationIndexKey(stamp)!=AzDefaultIndexKey)return null;
        return Path.Combine(Path.GetDirectoryName(path)!,"system.arc");
    }

    private static void ReadAzArchive(DirectoryReader reader,string key)
    {
        if(key=="ARC/AZ")ReadAzPlain(reader);
        else if(key=="ARC/AZ/encrypted")ReadAzRotation(reader);
        else
        {
            var rows=ReadAzEncryptedIndex(reader,unchecked((uint)reader.Length),true);
            foreach(var row in rows)reader.Add(row.Name,row.Offset,row.Length,Storage.AzIsaac);
        }
    }

    private static (int Count,int Length) AzIndexSize(ReadOnlySpan<byte> header,long length)
    {
        Check(U32(header[4..]) is >=1 and <=8);
        int count=Count(U32(header[8..]));
        uint bytes=U32(header[12..]);
        Check(bytes>0 && bytes<=length-AzHeaderSize && bytes<=32*1024*1024);
        return(count,(int)bytes);
    }

    private static void ReadAzPlain(DirectoryReader reader)
    {
        var (count,length)=AzIndexSize(reader.Read(0,AzHeaderSize),reader.Length);
        var index=UnpackAzPlainIndex(reader.Read(AzHeaderSize,length),count,reader.Cancellation);
        for(int i=0;i<count;i++)
        {
            var row=index.AsSpan(i*64,64);
            long offset=AzHeaderSize+(long)length+U32(row),size=U32(row[4..]);
            if(row[16]==0 || offset>reader.Length || size>reader.Length-offset)continue;
            reader.Add(CString(row[16..]),offset,size);
        }
    }

    private static byte[] UnpackAzPlainIndex(ReadOnlySpan<byte> stored,int count,CancellationToken token)
    {
        Check(stored.Length>20 && U32(stored)==CatalogArchives.Crc32(stored[20..],0));
        int controlLength=checked((int)U32(stored[4..]));
        int referencesLength=checked((int)U32(stored[8..]));
        int literalsLength=checked((int)U32(stored[12..]));
        Check(20L+controlLength+referencesLength+literalsLength<=stored.Length);
        var control=stored.Slice(20,controlLength);
        var references=stored.Slice(20+controlLength,referencesLength);
        var literals=stored.Slice(20+controlLength+referencesLength,literalsLength);
        var index=new byte[count*64];
        int copy=0,literal=0,write=0;
        for(int bit=0;write<index.Length;bit++)
        {
            if((bit&0xfff)==0)token.ThrowIfCancellationRequested();
            Check(bit/8<control.Length);
            if((control[bit/8]&(0x80>>(bit%8)))!=0)
            {
                Check(copy<=references.Length-2);
                int command=U16(references[copy..]);
                copy+=2;
                int distance=(command&0x1fff)+1,bytes=(command>>13)+3;
                Check(distance<=write && bytes<=index.Length-write);
                for(int i=0;i<bytes;i++,write++)index[write]=index[write-distance];
            }
            else
            {
                Check(literal<literals.Length);
                int bytes=literals[literal++]+1;
                Check(bytes<=literals.Length-literal && bytes<=index.Length-write);
                literals.Slice(literal,bytes).CopyTo(index.AsSpan(write));
                literal+=bytes;
                write+=bytes;
            }
        }
        return index;
    }

    private sealed record AzMember(string Name,long Offset,uint Length);

    private static AzMember[] ReadAzEncryptedIndex(DirectoryReader reader,uint key,bool isaac)
    {
        var h=reader.Read(0,AzHeaderSize);
        if(isaac)MaskAzIsaac(h,0,key,reader.Cancellation);
        else MaskAzRotation(h,0,key,reader.Cancellation);
        Check(At(h,"ARC\0"u8));
        var (count,length)=AzIndexSize(h,reader.Length);
        byte[] bytes=reader.Read(AzHeaderSize,length);
        var packed=bytes.AsSpan();
        if(isaac)MaskAzIsaac(packed,AzHeaderSize,key,reader.Cancellation);
        else
        {
            MaskAzRotation(packed,AzHeaderSize,key,reader.Cancellation);
            Check(packed.Length>4);
            uint checksum=U32(packed);
            packed=packed[4..];
            Check(checksum==MappedPayload.Adler(packed) || checksum==CatalogArchives.Crc32(packed,0));
        }
        var directory=LegacyCompression.Inflate(packed,reader.Cancellation,count*48).AsSpan();
        var rows=new AzMember[count];
        for(int i=0;i<count;i++)
        {
            if((i&0x3ff)==0)reader.Cancellation.ThrowIfCancellationRequested();
            var row=directory.Slice(i*48,48);
            long offset=AzHeaderSize+(long)length+U32(row);
            uint size=U32(row[4..]);
            Check(offset<=reader.Length && size<=reader.Length-offset);
            rows[i]=new(CatalogArchives.SafeName(CString(row[16..])),offset,size);
        }
        return rows;
    }

    private static void ReadAzRotation(DirectoryReader reader)
    {
        uint indexKey=AzRotationIndexKey(reader.Read(0,4));
        Check(indexKey!=0);
        var rows=ReadAzEncryptedIndex(reader,indexKey,false);
        uint contentKey=indexKey;
        if(indexKey==AzDefaultIndexKey)
        {
            if(AzSystemArchive(reader.PathName))contentKey=ReadAzSystemKey(reader,rows,indexKey);
            else
            {
                string system=Path.Combine(Path.GetDirectoryName(reader.PathName)!,"system.arc");
                ProjectOrganizer.CheckPath(reader.Root,system);
                using var stream=File.OpenRead(system);
                var companion=new DirectoryReader(stream,reader.Cancellation,reader.Root);
                contentKey=ReadAzSystemKey(companion,ReadAzEncryptedIndex(companion,indexKey,false),indexKey);
            }
        }
        var indexMask=new byte[4];
        var contentMask=new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(indexMask,indexKey);
        BinaryPrimitives.WriteUInt32LittleEndian(contentMask,contentKey);
        foreach(var row in rows)
            reader.Add(row.Name,row.Offset,row.Length,Storage.AzRotation,mask:IsAzSysenv(row.Name)?indexMask:contentMask);
    }

    private static bool IsAzSysenv(string name)=>name.Equals("sysenv.tbl",StringComparison.OrdinalIgnoreCase);

    private static uint ReadAzSystemKey(DirectoryReader reader,AzMember[] rows,uint indexKey)
    {
        var control=Array.Find(rows,row=>IsAzSysenv(row.Name));
        if(control==null)return indexKey;
        byte[] body=reader.Read(control.Offset,checked((int)control.Length));
        MaskAzRotation(body,control.Offset,indexKey,reader.Cancellation);
        Check(AzAdlerEnvelope(body));
        return DeriveAzContentKey(LegacyCompression.Inflate(body.AsSpan(4),reader.Cancellation));
    }

    private static bool AzAdlerEnvelope(ReadOnlySpan<byte> data)=>data.Length>4 && U32(data)==MappedPayload.Adler(data[4..]);

    private static uint DeriveAzContentKey(ReadOnlySpan<byte> input)
    {
        Check(input.Length>=16);
        // Only the first five SFMT19937 words are consumed by the archive's key derivation.
        const int groups=156;
        Span<uint> state=stackalloc uint[groups*4];
        state[0]=CatalogArchives.Crc32(input[..16],0);
        for(int i=1;i<state.Length;i++)state[i]=unchecked(1812433253u*(state[i-1]^(state[i-1]>>30))+(uint)i);
        if((BitOperations.PopCount((state[0]&1)^(state[3]&0x13c9e684))&1)==0)state[0]^=1;
        ReadOnlySpan<uint> masks=[0xdfffffef,0xddfecb7f,0xbffaffff,0xbffffff6];
        for(int i=0;i<2;i++)
        {
            UInt128 left=AzSfmtLane(state[(i*4)..])<<8;
            UInt128 right=AzSfmtLane(state[((154+i)*4)..])>>8;
            for(int j=0;j<4;j++)
            {
                int at=i*4+j;
                state[at]^=(uint)((left^right)>>(j*32)) ^ ((state[at+122*4]>>11)&masks[j]) ^
                    (state[((155+i)%groups)*4+j]<<18);
            }
        }
        uint a=state[0],b=(state[1]&0xffff)|(state[2]<<16),c=state[3],d=state[4];
        Span<byte> seed=stackalloc byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(seed,a);
        BinaryPrimitives.WriteUInt32LittleEndian(seed[4..],b);
        BinaryPrimitives.WriteUInt32LittleEndian(seed[8..],c);
        BinaryPrimitives.WriteUInt32LittleEndian(seed[12..],d);
        return a ^ CatalogArchives.Crc32(seed,a) ^ CatalogArchives.Crc32(seed,b&0xffff) ^
            CatalogArchives.Crc32(seed,b>>16) ^ CatalogArchives.Crc32(seed,c) ^ CatalogArchives.Crc32(seed,d);
    }

    private static UInt128 AzSfmtLane(ReadOnlySpan<uint> state)=>
        (UInt128)state[0] | (UInt128)state[1]<<32 | (UInt128)state[2]<<64 | (UInt128)state[3]<<96;

    private static byte[] RestoreAzEncrypted(byte[] data,Entry entry,CancellationToken token)
    {
        bool isaac=entry.Method==Storage.AzIsaac;
        if(isaac)MaskAzIsaac(data,0,(uint)data.Length,token);
        else
        {
            MaskAzRotation(data,entry.Offset,U32(entry.Buffer!),token);
            if(IsAzSysenv(entry.Name))return AzAdlerEnvelope(data)?LegacyCompression.Inflate(data.AsSpan(4),token):data;
        }
        if(data.Length<=20 || !At(data,"ASB\0"u8))return data;
        int size=unchecked((int)U32(data.AsSpan(4)));
        if(size<=4 || size>data.Length-16)return data;
        uint key=U32(data.AsSpan(8))^0x9e370001u;
        for(int i=16;i<=12+size;i+=4)
        {
            if((i&0xffff)==16)token.ThrowIfCancellationRequested();
            var word=data.AsSpan(i);
            BinaryPrimitives.WriteUInt32LittleEndian(word,unchecked(U32(word)-key));
        }
        if(!isaac && !AzAdlerEnvelope(data.AsSpan(16)))return data;
        var plain=LegacyCompression.Inflate(data.AsSpan(isaac?16:20),token);
        Check(plain.Length<=LegacyCompression.MaxOutput-16);
        var script=new byte[16+plain.Length];
        data.AsSpan(0,16).CopyTo(script);
        plain.CopyTo(script,16);
        return script;
    }

    private static void MaskAzRotation(Span<byte> data,long offset,uint key,CancellationToken token)
    {
        ulong state=BitOperations.RotateLeft(key*0x9e370001ul,(int)(offset&63));
        for(int i=0;i<data.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            data[i]^=(byte)state;
            state=BitOperations.RotateLeft(state,1);
        }
    }

    private static void MaskAzIsaac(Span<byte> data,int offset,uint seed,CancellationToken token)
    {
        Span<uint> key=stackalloc uint[256];
        BuildAzIsaacKey(seed,key);
        for(int i=0;i<data.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            int position=(offset+i)&0xffff;
            data[i]^=(byte)BitOperations.RotateLeft(key[position&255]^0x1000193,position>>8);
        }
    }

    private static void BuildAzIsaacKey(uint seed,Span<uint> key)
    {
        Span<uint> words=stackalloc uint[512];
        words[0]=seed^0x9e370001u;
        for(int i=1;i<words.Length;i++)words[i]=unchecked((uint)i-0x61c88647u*(words[i-1]^(words[i-1]>>30)));
        Span<ulong> state=stackalloc ulong[256];
        Span<ulong> lane=stackalloc ulong[8];
        lane.Fill(0x9e3779b97f4a7c13ul);
        for(int i=0;i<4;i++)MixAzIsaac(lane);
        for(int pass=0;pass<2;pass++)
            for(int at=0;at<state.Length;at+=lane.Length)
            {
                for(int j=0;j<lane.Length;j++)
                {
                    int pos=at+j;
                    ulong input=pass==0?words[pos*2]|(ulong)words[pos*2+1]<<32:state[pos];
                    lane[j]=unchecked(lane[j]+input);
                }
                MixAzIsaac(lane);
                lane.CopyTo(state[at..]);
            }

        ulong a=0,b=1;
        for(int i=0;i<state.Length;i++)
        {
            ulong x=state[i];
            ulong mix=(i&3) switch {
                0=>~(a^(a<<21)),1=>a^(a>>5),2=>a^(a<<12),_=>a^(a>>33)
            };
            a=unchecked(mix+state[(i+128)&255]);
            ulong y=unchecked(state[(int)((x>>3)&255)]+a+b);
            state[i]=y;
            b=unchecked(state[(int)((y>>11)&255)]+x);
            key[255-i]=(uint)(b^(b>>32));
        }
    }

    private static void MixAzIsaac(Span<ulong> lane)
    {
        ulong a=lane[0],b=lane[1],c=lane[2],d=lane[3],e=lane[4],f=lane[5],g=lane[6],h=lane[7];
        unchecked
        {
            a-=e; f^=h>>9;  h+=a;
            b-=f; g^=a<<9;  a+=b;
            c-=g; h^=b>>23; b+=c;
            d-=h; a^=c<<15; c+=d;
            e-=a; b^=d>>14; d+=e;
            f-=b; c^=e<<20; e+=f;
            g-=c; d^=f>>17; f+=g;
            h-=d; e^=g<<14; g+=h;
        }
        lane[0]=a;lane[1]=b;lane[2]=c;lane[3]=d;
        lane[4]=e;lane[5]=f;lane[6]=g;lane[7]=h;
    }
}

internal static partial class CatalogArchives
{
    internal static uint Crc32(ReadOnlySpan<byte> bytes,uint seed)
    {
        uint crc=~seed;
        foreach(byte b in bytes)crc=CrcTable[(byte)(crc^b)]^(crc>>8);
        return ~crc;
    }
}
