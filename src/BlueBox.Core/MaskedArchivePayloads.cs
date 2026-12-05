using System.Buffers.Binary;
using System.Numerics;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static void ReadMaskedPack(DirectoryReader reader,string tag)
    {
        switch(tag)
        {
            case "GXP": AstronautsDirectory(reader);break;
            case "PACKDAT": SystemEpsylon(reader);break;
            case "BIN/RFIL": TechGianDirectory(reader);break;
            case "CPZ1": PurpleCpz1(reader);break;
            default:LoadLegacyResourceDirectory(reader,tag);break;
        }
    }

    private static ReadOnlySpan<byte> GxpKey=>[
        0x40,0x21,0x28,0x38,0xa6,0x6e,0x43,0xa5,0x40,0x21,0x28,0x38,0xa6,0x43,0xa5,0x64,
        0x3e,0x65,0x24,0x20,0x46,0x6e,0x74,
    ];

    private static void AstronautsDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(24));
        long data=Offset64(reader.Read(40,8)),at=48;
        Check(data>=48 && data<reader.Length);
        uint key=0x3b2a2040;
        for(int i=0;i<count;i++)
        {
            int width=checked((int)(reader.Dword(at)^key));
            Check(width is >32 and <=0x1000 && at+width<=data);
            byte[] row=ApplyGxpMask(reader.Read(at,width),reader.Cancellation);
            int chars=checked((int)U32(row.AsSpan(12)));
            Check(chars>0 && 2L*chars<=width-32);
            string name=Unicode.GetString(row,32,2*chars);
            long relative=Offset64(row.AsSpan(24));
            Check(relative>=0);
            reader.Add(name,checked(data+relative),U32(row.AsSpan(4)),Storage.GxpMask);
            at+=width;
        }
    }

    private static byte[] ApplyGxpMask(byte[] data,CancellationToken token)
    {
        var key=GxpKey;
        for(int i=0;i<data.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            data[i]^=unchecked((byte)(i^key[i%key.Length]));
        }
        return data;
    }

    private static void SystemEpsylon(DirectoryReader reader)
    {
        int count=Count(reader.Dword(8));
        long end=16+48L*count;
        Check(end<reader.Length);
        for(long at=16;at<end;at+=48)
        {
            byte[] h=reader.Read(at,48);
            long offset=U32(h.AsSpan(32)),size=U32(h.AsSpan(40));
            Check(offset>=end);
            string name=CString(h.AsSpan(0,32));
            bool script=name.EndsWith(".s",StringComparison.OrdinalIgnoreCase);
            bool words=(U32(h.AsSpan(36))&0x10000)!=0;
            Storage mode=words && size>=4?Storage.PackDatWords:script && size>=4?Storage.Xor:Storage.Plain;
            reader.Add(name,offset,size,mode,key:script?(byte)255:(byte)0);
        }
    }

    private static byte[] RestorePackDat(byte[] bytes,byte script,CancellationToken token)
    {
        uint key=(uint)bytes.Length/4;
        key^=key<<((int)(key&7)+8);
        for(int i=0;i<=bytes.Length-4;i+=4)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            var word=bytes.AsSpan(i,4);
            uint value=U32(word)^key;
            BinaryPrimitives.WriteUInt32LittleEndian(word,value);
            key=BitOperations.RotateLeft(key,(int)(value%24));
        }
        if(script!=0)
            for(int i=0;i<bytes.Length;i++)
            {
                if((i&0xffff)==0)token.ThrowIfCancellationRequested();
                bytes[i]^=script;
            }
        return bytes;
    }

    private static void TechGianDirectory(DirectoryReader reader)
    {
        int count=Count(reader.Dword(8));
        long end=16+64L*count;
        Check(end<reader.Length);
        bool masked=reader.Dword(12)==1234;
        uint state=0;
        for(long at=16;at<end;at+=64)
        {
            byte[] row=reader.Read(at,64);
            if(masked)
                for(int i=0;i<row.Length;i++)
                {
                    state=unchecked(state*214013+2531011);
                    row[i]^=(byte)(state>>16);
                }
            long offset=U32(row.AsSpan(52)),size=U32(row.AsSpan(56));
            long method=U32(row.AsSpan(60));
            Check(offset>=end);
            string name=CString(row.AsSpan(0,48));
            Storage mode=method switch {0=>Storage.Plain,1=>Storage.Xor,2 or 4=>Storage.RfilPrefix,_=>Storage.Unsupported};
            reader.Add(name,offset,size,mode,key:mode==Storage.RfilPrefix?(byte)method:(byte)0x7f);
        }
    }

    private static byte[] RestoreRfilPrefix(byte[] data,byte key)
    {
        int count=key==4?Math.Min(data.Length,1024):(data.Length+99)/100;
        for(int i=0;i<count;i++)data[i]^=0x7f;
        return data;
    }

    private static ReadOnlySpan<byte> Cpz1Key=>[
        0x92,0xcd,0x97,0x90,0x8c,0xd7,0x8c,0xd5,0x8b,0x4b,0x93,0xfa,0x9a,0xd7,0x8c,0xbf,
        0x8c,0xc9,0x8c,0xeb,0x8d,0x69,0x8d,0x8b,0x8c,0xd2,0x8c,0xd6,0x8b,0x6d,0x8c,0xe3,
        0x8c,0xfb,0x8c,0xd0,0x8c,0xc8,0x8c,0xf0,0x8b,0xfe,0x8c,0xaa,0x8c,0xf4,0x8b,0x4b,
        0x9c,0x58,0x8c,0xd3,0x96,0xc8,0x8c,0xcb,0x8c,0xce,0x8c,0xf3,0x8c,0xd6,0x8b,0x52,
    ];

    private static void PurpleCpz1(DirectoryReader reader)
    {
        int count=Count(reader.Dword(4)),size=checked((int)reader.Dword(8));
        long body=16L+size;
        Check(size>=25L*count && body<reader.Length);
        var directory=ApplyCpz1(reader.Read(16,size),reader.Cancellation);
        int at=0;
        for(int i=0;i<count;i++)
        {
            Check(at<=directory.Length-24);
            var row=directory.AsSpan(at);
            int width=checked((int)U32(row));
            Check(width is >=25 and <=2048 && width<=directory.Length-at);
            string name=CString(row[24..width],true);
            reader.Add(name,body+U32(row[8..]),U32(row[4..]),Storage.Cpz1Payload);
            at+=width;
        }
    }

    private static byte[] ApplyCpz1(byte[] data,CancellationToken token)
    {
        var mask=Cpz1Key;
        for(int i=0;i<data.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            data[i]=unchecked((byte)((data[i]^mask[i&63])-108));
        }
        return data;
    }

    private static byte[] RestoreCpz1(byte[] input,CancellationToken token) =>
        ReadCpzPss(ApplyCpz1(input,token),token);

    private static byte[] ReadCpzPss(byte[] bytes,CancellationToken token)
    {
        if(!At(bytes,"PSS0"u8))return bytes;
        Check(bytes.Length>=48);
        int length=OutputLength(U32(bytes.AsSpan(40)));
        byte[] result=new byte[48+length];
        bytes.AsSpan(0,48).CopyTo(result);
        byte[] ring=new byte[2048];
        int read=48,write=48,head=0x7df;
        while(write<result.Length)
        {
            token.ThrowIfCancellationRequested();
            Check(read<bytes.Length);
            int flag=bytes[read++];
            for(int bit=0;bit<8 && write<result.Length;bit++)
            {
                Check(read<bytes.Length);
                if((flag&(1<<bit))!=0)Write(bytes[read++]);
                else
                {
                    Check(read<=bytes.Length-2);
                    int low=bytes[read++],high=bytes[read++];
                    int offset=low|((high&0xe0)<<3),count=2+(high&31);
                    Check(count<=result.Length-write);
                    for(int i=0;i<count;i++)Write(ring[offset++&2047]);
                }
            }
        }
        return result;

        void Write(byte value)
        {
            result[write++]=value;
            ring[head++&2047]=value;
        }
    }

    private static byte[] RestoreSupplementalPayload(byte[] input,Entry entry,CancellationToken token)=>entry.Method switch
    {
        Storage.InvertedZlib=>RestoreInvertedZlib(input,entry.Expanded,token),
        Storage.GxpMask=>ApplyGxpMask(input,token),
        Storage.PackDatWords=>RestorePackDat(input,entry.Key,token),
        Storage.RfilPrefix=>RestoreRfilPrefix(input,entry.Key),
        Storage.Cpz1Payload=>RestoreCpz1(input,token),
        Storage.BmMarker=>RestoreBitmapMarker(input),
        _=>throw new InvalidDataException("此封包缺少载荷实现")
    };

    private static byte[] RestoreInvertedZlib(byte[] bytes,int length,CancellationToken token)
    {
        byte[] result=LegacyCompression.Inflate(bytes,token,length);
        for(int i=0;i<result.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            result[i]^=255;
        }
        return result;
    }

    private static byte[] RestoreBitmapMarker(byte[] bytes)
    {
        "BM"u8.CopyTo(bytes);
        return bytes;
    }
}
