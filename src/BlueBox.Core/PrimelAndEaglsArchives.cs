using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private const uint PcfAes=0xa0000;
    private const uint PcfLzss=0x700;

    private readonly record struct PcfMember(string Name,long Offset,uint Stored,uint Expanded,uint Flags,byte[] Seed);

    private static void ReadPcfArchive(DirectoryReader reader)
    {
        var h=reader.Read(0,0x60).AsSpan();
        Check(At(h,"PackCode"u8));
        int count=Count(U32(h[8..]));
        long body=BinaryPrimitives.ReadInt64LittleEndian(h[16..]);
        long relative=BinaryPrimitives.ReadInt64LittleEndian(h[0x28..]);
        uint length=U32(h[0x30..]),flags=U32(h[0x38..]);
        Check(body>0 && body<=reader.Length-0x60 && relative>=0 && relative<body && length>0 && length<=body-relative);
        long dataOffset=reader.Length-body;
        var stored=reader.Read(dataOffset+relative,checked((int)length));
        Check(IsSupportedPcfCipher(flags));
        bool second=false;
        var rows=TryPcfDirectory(stored,count,dataOffset,reader.Length,h.Slice(0x58,8),flags,second,reader.Cancellation);
        if(rows==null && (flags&0xf0000)==PcfAes)
        {
            second=true;
            rows=TryPcfDirectory(stored,count,dataOffset,reader.Length,h.Slice(0x58,8),flags,second,reader.Cancellation);
        }
        if(rows==null)throw new InvalidDataException("PCF 目录或目录密钥无效");
        foreach(var row in rows)
        {
            uint cipher=row.Flags&0xf0000;
            if(!IsSupportedPcfCipher(row.Flags))
                reader.Add(row.Name,row.Offset,row.Stored,Storage.Unsupported);
            else if(cipher!=PcfAes)
                reader.Add(row.Name,row.Offset,Math.Min(row.Stored,row.Expanded));
            else
            {
                Check(row.Expanded<=LegacyCompression.MaxOutput);
                reader.Add(row.Name,row.Offset,row.Stored,Storage.PrimelPcf,expanded:(int)row.Expanded,key:(byte)(second?1:0),
                    bits:unchecked((int)row.Flags),mask:row.Seed);
            }
        }
    }

    private static List<PcfMember>? TryPcfDirectory(byte[] stored,int count,long dataOffset,long fileLength,ReadOnlySpan<byte> seed,
        uint flags,bool second,CancellationToken token)
    {
        try
        {
            var data=TransformPcfMember(stored,seed,flags,second,token);
            Check(data.Length>=count*0x80);
            var rows=new List<PcfMember>(count);
            for(int i=0;i<count;i++)
            {
                if((i&0x3ff)==0)token.ThrowIfCancellationRequested();
                var row=data.AsSpan(i*0x80,0x80);
                var name=CatalogArchives.SafeName(CString(row[..0x50]));
                long offset=BinaryPrimitives.ReadInt64LittleEndian(row[0x50..]);
                uint expanded=U32(row[0x58..]),size=U32(row[0x60..]);
                Check(offset>=0 && offset<=fileLength-dataOffset && size<=fileLength-dataOffset-offset);
                rows.Add(new(name,dataOffset+offset,size,expanded,U32(row[0x68..]),row[0x78..].ToArray()));
            }
            return rows;
        }
        catch(Exception ex) when(ex is InvalidDataException or CryptographicException or OverflowException or System.Text.DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool IsSupportedPcfCipher(uint flags)=>(flags&0xf0000) switch {
        PcfAes=>(flags&255)==0 && (flags&0xf00) is 0 or PcfLzss,
        0x10000 or 0x20000 or 0x30000 or 0x80000=>false,
        _=>true
    };

    private static byte[] RestorePcfMember(byte[] stored,Entry entry,CancellationToken token)
    {
        try
        {
            byte[] decoded=TransformPcfMember(stored,entry.Buffer!,unchecked((uint)entry.Bits),entry.Key!=0,token);
            return decoded.Length>entry.Expanded?decoded[..entry.Expanded]:decoded;
        }
        catch(CryptographicException ex){throw new InvalidDataException("PCF AES 数据无效",ex);}
    }

    private static byte[] TransformPcfMember(byte[] data,ReadOnlySpan<byte> seed,uint flags,bool second,CancellationToken token)
    {
        if((flags&0xf0000)!=PcfAes)return data;
        Check(data.Length>0 && data.Length%16==0);
        byte[] key=PcfKey(seed,second),iv=PcfKey(key,second);
        token.ThrowIfCancellationRequested();
        using var aes=Aes.Create();
        aes.Key=key;
        byte[] plain=aes.DecryptCfb(data,iv,PaddingMode.None,128);
        return (flags&0xf00)==PcfLzss?ExpandPcfLzss(plain,token):plain;
    }

    private static byte[] PcfKey(ReadOnlySpan<byte> seed,bool second)
    {
        byte[] digest=second?SHA256.HashData(seed):PcfModifiedSha256(seed);
        var key=new byte[16];
        for(int i=0;i<16;i++)key[i]=(byte)(digest[i]^digest[i+16]);
        return key;
    }

    private static byte[] ExpandPcfLzss(ReadOnlySpan<byte> data,CancellationToken token)
    {
        Check(data.Length>=6);
        int expected=OutputLength(U32(data)),shift=U16(data[4..]);
        Check(shift<=15);
        int frameSize=2<<shift,mask=frameSize-1;
        byte[] frame=new byte[frameSize],output=new byte[expected];
        int next=6,control=0,flags=0,write=0;
        while(write<expected)
        {
            if((write&0xffff)==0)token.ThrowIfCancellationRequested();
            if(control==0)
            {
                Check(next<data.Length);
                flags=data[next++];
                control=8;
            }
            if((flags&1)!=0)
            {
                Check(next<data.Length);
                frame[write&mask]=output[write]=data[next++];
                write++;
            }
            else
            {
                Check(next<=data.Length-3);
                int distance=U16(data[next..]),count=data[next+2]+4;
                next+=3;
                Check(distance<=frameSize && count<=expected-write);
                for(int i=0;i<count;i++,write++)frame[write&mask]=output[write]=frame[(write-distance)&mask];
            }
            flags>>=1;
            control--;
        }
        return output;
    }

    private static byte[] PcfModifiedSha256(ReadOnlySpan<byte> seed)
    {
        Check(seed.Length<=55);
        ReadOnlySpan<uint> initial=[0x6a09e667,0xbb67ae85,0x3c6ef372,0xa54ff53a,0x510e527f,0x9b05688c,0x1f83d9ab,0x5be0cd19];
        ReadOnlySpan<uint> terms=[
            0x428a2f98,0x71374491,0xb5c0fbcf,0xe9b5dba5,0x3956c25b,0x59f111f1,0x923f82a4,0xab1c5ed5,
            0xd807aa98,0x12835b01,0x243185be,0x550c7dc3,0x72be5d74,0x80deb1fe,0x9bdc06a7,0xc19bf174,
            0xe49b69c1,0xefbe4786,0x0fc19dc6,0x240ca1cc,0x2de92c6f,0x4a7484aa,0x5cb0a9dc,0x76f988da,
            0x983e5152,0xa831c66d,0xb00327c8,0xbf597fc7,0xc6e00bf3,0xd5a79147,0x06ca6351,0x14292967,
            0x27b70a85,0x2e1b2138,0x4d2c6dfc,0x53380d13,0x650a7354,0x766a0abb,0x81c2c92e,0x92722c85,
            0xa2bfe8a1,0xa81a664b,0xc24b8b70,0xc76c51a3,0xd192e819,0xd6990624,0xf40e3585,0x106aa070,
            0x19a4c116,0x1e376c08,0x2748774c,0x34b0bcb5,0x391c0cb3,0x4ed8aa4a,0x5b9cca4f,0x682e6ff3,
            0x748f82ee,0x78a5636f,0x84c87814,0x8cc70208,0x90befffa,0xa4506ceb,0xbef9a3f7,0xc67178f2
        ];
        Span<byte> block=stackalloc byte[64];
        block.Clear();
        seed.CopyTo(block);
        block[seed.Length]=0x80;
        BinaryPrimitives.WriteUInt32BigEndian(block[60..],(uint)seed.Length*8);
        Span<uint> schedule=stackalloc uint[64];
        for(int i=0;i<16;i++)schedule[i]=BinaryPrimitives.ReadUInt32BigEndian(block[(i*4)..]);
        uint a=initial[0],b=initial[1],c=initial[2],d=initial[3],e=initial[4],f=initial[5],g=initial[6],h=initial[7];
        unchecked
        {
            for(int i=16;i<64;i++)
            {
                uint x=schedule[i-15],y=schedule[i-2];
                uint first=BitOperations.RotateLeft(x,7)^BitOperations.RotateLeft(x,18)^(x>>3);
                uint second=BitOperations.RotateLeft(y,17)^BitOperations.RotateLeft(y,19)^(y>>10);
                schedule[i]=schedule[i-16]+first+schedule[i-7]+second;
            }
            // Primel's first scheme uses these rotations in place of standard SHA-256's.
            for(int i=0;i<64;i++)
            {
                uint sumA=BitOperations.RotateLeft(a,2)^BitOperations.RotateLeft(a,13)^BitOperations.RotateRight(a,10);
                uint sumE=BitOperations.RotateLeft(e,6)^BitOperations.RotateLeft(e,11)^BitOperations.RotateRight(e,7);
                uint t1=h+sumE+((e&f)^(~e&g))+terms[i]+schedule[i];
                uint t2=sumA+((a&b)^(b&c)^(c&a));
                (a,b,c,d,e,f,g,h)=(t1+t2,a,b,c,d+t1,e,f,g);
            }
            Span<uint> digest=[a,b,c,d,e,f,g,h];
            var bytes=new byte[32];
            for(int i=0;i<8;i++)BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i*4),initial[i]+digest[i]);
            return bytes;
        }
    }

    private readonly record struct EaglsMember(string Name,long Offset,uint Length);

    private static string? EaglsArchiveIndex(string path)
    {
        string index=Path.ChangeExtension(path,".idx");
        var file=new FileInfo(index);
        return file.Exists && file.Length is >=10000 and <=0xfffff?index:null;
    }

    private static void ReadEaglsArchive(DirectoryReader reader)
    {
        const string indexKey="1qaz2wsx3edc4rfv5tgb6yhn7ujm8ik,9ol.0p;/-@:^[]";
        string index=EaglsArchiveIndex(reader.PathName)??throw new InvalidDataException("EAGLS 的 IDX 目录缺失");
        ProjectOrganizer.CheckPath(reader.Root,index);
        using var input=File.OpenRead(index);
        var tableSource=new DirectoryReader(input,reader.Cancellation,reader.Root);
        byte[] bytes=tableSource.Read(0,(int)tableSource.Length);
        var table=bytes.AsSpan(0,bytes.Length-4);
        uint seed=U32(bytes.AsSpan(table.Length));
        for(int i=0;i<table.Length;i++)
        {
            if((i&0xffff)==0)reader.Cancellation.ThrowIfCancellationRequested();
            table[i]^=(byte)indexKey[EaglsCrt(ref seed)%indexKey.Length];
        }
        bool wide=table.Length/10000>=40;
        int nameWidth=wide?24:20,rowWidth=wide?40:28;
        Check(table.Length>=rowWidth);
        long first=U32(table[nameWidth..]);
        var rows=new List<EaglsMember>();
        for(int at=0;at<table.Length && table[at]!=0;at+=rowWidth)
        {
            Check(at<=table.Length-rowWidth && rows.Count<200000);
            var row=table.Slice(at,rowWidth);
            string name=CatalogArchives.SafeName(CString(row[..nameWidth]));
            long physical=wide?BinaryPrimitives.ReadInt64LittleEndian(row[nameWidth..]):U32(row[nameWidth..]);
            uint length=U32(row[(nameWidth+(wide?8:4))..]);
            Check(physical>=first && physical-first<=reader.Length && length<=reader.Length-(physical-first));
            rows.Add(new(name,physical-first,length));
        }
        Check(rows.Count>0);
        byte cg=Path.GetExtension(rows[0].Name).Equals(".gr",StringComparison.OrdinalIgnoreCase)?ReadEaglsCgScheme(reader,rows[0]):(byte)0;
        foreach(var row in rows)
        {
            bool masked=cg!=0 && Path.GetExtension(row.Name).ToLowerInvariant() is ".gr" or ".dat";
            reader.Add(row.Name,row.Offset,row.Length,masked?Storage.EaglsCg:Storage.Plain,key:cg);
        }
    }

    private static byte ReadEaglsCgScheme(DirectoryReader reader,EaglsMember first)
    {
        Check(first.Length>=4);
        byte[] stamp=reader.Read(first.Offset,4);
        if(At(stamp.AsSpan(1),"BM"u8))return 0;
        uint seed=(uint)reader.Byte(first.Offset+first.Length-1);
        for(byte kind=1;kind<=2;kind++)
        {
            byte[] test=(byte[])stamp.Clone();
            MaskEaglsCg(test,seed,kind,reader.Cancellation);
            if(At(test.AsSpan(1),"BM"u8))return kind;
        }
        throw new InvalidDataException("EAGLS 图像前导掩码无效");
    }

    private static int EaglsCrt(ref uint state)
    {
        state=unchecked(state*214013+2531011);
        return (int)((state>>16)&0x7fff);
    }

    private static byte[] RestoreEaglsCg(byte[] data,Entry entry,CancellationToken token)
    {
        Check(data.Length>0);
        MaskEaglsCg(data.AsSpan(0,Math.Min(data.Length-1,0x174b)),data[^1],entry.Key,token);
        return data;
    }

    private static void MaskEaglsCg(Span<byte> data,uint seed,byte kind,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> key="EAGLS_SYSTEM"u8;
        uint crt=seed;
        long lehmer=seed^123459876u;
        for(int i=0;i<data.Length;i++)
        {
            int value;
            if(kind==1)
            {
                lehmer=lehmer*48271%2147483647;
                value=(int)(lehmer*256/2147483647);
            }
            else value=EaglsCrt(ref crt);
            data[i]^=key[value%key.Length];
        }
    }
}
