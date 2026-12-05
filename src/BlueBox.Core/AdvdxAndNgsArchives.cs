using System.Buffers.Binary;
using System.Security.Cryptography;

namespace BlueBox.Core;

internal static partial class LegacyArchives
{
    private static readonly byte[][] AdsKeys=
    [
        Convert.FromBase64String("P/vOZzmQSua6A0bysipGnxxo6JN0b4a2F2gAUNHFPWTJLY6WLOSOCXrR/mDuFJqqJVbZOiDj8zFElbVvCvzkFx/3/Zqcu+ligrLSB6Jz25kDLPr8MAeI13i6p+rWHyLlVx/G6yLOTzboyhc3s+8SlMYlPJzTfOFNX7YuTFnwpixS1aYqnUZlDYN2cI/s74Ew9MJLNNP9XEojR1UfNOnZii82xejzHwTs7hOFev1GA/H6hg2ReGfIBx1V/a8CS1324CSVhaBzSo27eoyGdNqGPqSBEH0mGvD3DgvwmwEt9Faz6xeTj2p99MAGFvJKEyDH3nt7nkAiv51TZ4OdpDF0Tw=="),
        Convert.FromBase64String("iLFXzqYfWruqUVXCj6IdceVtGZGIRD4z04CES/DUp2RY22a1gwtGtTlEyvOOgT+zw1s1ndphoJrWbgOX+0x7tabDBHGqPlkSq/9Qj+E3AtL2SwU49E8lnFYmodr+oUIXvedEvb7JiiazWgvn+bVjaRw06MFQl42oeVuEqC924t4XIfMXybqzn8D/GGFgARWJan8DhKH9TQ3lTFKxiHd5ioZLdT6KxH6rnBxA7rH8YouReWPMkjwC+PNahqZ7VIHyXAqqkx0o/AWJtn2NQ3W1jw5skZ5idcqZ5MEzPgbM8T8P3fIsJpzVXAmuuXZJlLWFIjLS5hsvqIeXJlrQmjbtwg==")
    ];

    private static void ReadAdsDirectory(DirectoryReader reader)
    {
        const int headerLength=16,entryLength=36;
        var header=reader.Read(0,headerLength);
        byte[]? key=null;
        foreach(var candidate in AdsKeys)
        {
            var decoded=AdsTransform(header.ToArray(),0,candidate,reader.Cancellation);
            uint version=U32(decoded);
            if(version is not (2 or 4 or 5))continue;
            Check(key==null);
            key=candidate;
            header=decoded;
            break;
        }
        if(key==null)throw new InvalidDataException("ADS 的版本字段与已知参数不符。");
        int count=Count(U32(header.AsSpan(8)));
        long dataAt=U32(header.AsSpan(12));
        Check(dataAt>=headerLength+4L*count && dataAt<reader.Length);
        var table=AdsTransform(reader.Read(headerLength,4*count),headerLength,key,reader.Cancellation);
        for(int row=0;row<count;row++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            uint offset=U32(table.AsSpan(4*row));
            if(offset==uint.MaxValue)continue;
            long at=dataAt+offset;
            var entry=AdsTransform(reader.Read(at,entryLength),at,key,reader.Cancellation);
            string name=entry[0]==0?reader.Stem+"#"+reader.Rows.Count.ToString("D5",
                System.Globalization.CultureInfo.InvariantCulture):CString(entry.AsSpan(0,32));
            reader.Add(name,at+entryLength,U32(entry.AsSpan(32)),Storage.AdsBlock,mask:key);
        }
    }

    private static byte[] AdsTransform(byte[] bytes,long fileOffset,byte[] key,CancellationToken token)
    {
        const int blockLength=1024;
        Span<byte> ordinal=stackalloc byte[8];
        Span<byte> md5=stackalloc byte[16],sha1=stackalloc byte[20],schedule=stackalloc byte[64];
        Span<byte> state=stackalloc byte[256];
        int processed=0;
        while(processed<bytes.Length)
        {
            token.ThrowIfCancellationRequested();
            long offset=fileOffset+processed;
            BinaryPrimitives.WriteInt64LittleEndian(ordinal,unchecked((int)(offset/blockLength)));
            ordinal[4..].Clear();
            MD5.HashData(ordinal,md5);
            SHA1.HashData(ordinal,sha1);
            for(int i=0;i<md5.Length;i++)md5[i]^=sha1[i];
            HMACSHA512.HashData(md5,key,schedule);

            for(int i=0;i<state.Length;i++)state[i]=(byte)i;
            int j=0;
            for(int i=0;i<state.Length;i++)
            {
                j=(j+state[i]+schedule[i&63])&255;
                (state[i],state[j])=(state[j],state[i]);
            }

            int skip=(int)(offset%blockLength);
            int take=Math.Min(bytes.Length-processed,blockLength-skip);
            int x=0,y=0;
            for(int i=-300-skip;i<take;i++)
            {
                x=(x+1)&255;
                y=(y+state[x])&255;
                (state[x],state[y])=(state[y],state[x]);
                if(i>=0)bytes[processed+i]^=state[(state[x]+state[y])&255];
            }
            processed+=take;
        }
        return bytes;
    }

    private static void ReadNpfDirectory(DirectoryReader reader)
    {
        Check(reader.Dword(4)==4 && reader.Dword(8)==1);
        byte variant=1;
        var header=NpfXor(reader.Read(12,20),unchecked((int)0x46415420),variant,reader.Cancellation);
        if(!At(header,"FAT "u8))
        {
            variant=2;
            header=NpfXor(reader.Read(12,20),unchecked((int)0x46415420),variant,reader.Cancellation);
        }
        Check(At(header,"FAT "u8));
        int count=Count(U32(header.AsSpan(8)));
        long namesAt=32+20L*count,smallestOffset=reader.Length;
        var table=NpfXor(reader.Read(32,20*count),count,variant,reader.Cancellation);
        for(int row=0;row<count;row++)
        {
            reader.Cancellation.ThrowIfCancellationRequested();
            var field=table.AsSpan(20*row,20);
            long offset=U32(field[4..]),length=U32(field[16..]);
            int seed=BinaryPrimitives.ReadInt32LittleEndian(field[8..]),nameLength=BinaryPrimitives.ReadInt32LittleEndian(field[12..]);
            Check(nameLength is >0 and <=256);
            string name=Japanese.GetString(NpfXor(reader.Read(namesAt,nameLength),seed,variant,reader.Cancellation));
            namesAt+=nameLength;
            smallestOffset=Math.Min(smallestOffset,offset);
            reader.Add(name,offset,length,Storage.NpfPayload,seed,variant);
        }
        Check(smallestOffset>=namesAt);
    }

    private static int NpfStep(ref int state,int seed,byte variant)
    {
        unchecked
        {
            if(variant==1)
            {
                state^=0x65ac9365;
                state^=(((state>>1)^state)>>3)^(((state<<1)^state)<<3);
            }
            else
                state=state+((seed>>10)^(seed<<14))-0x15633649+((state>>12)^(state<<18));
            return state;
        }
    }

    private static byte[] NpfXor(byte[] data,int seed,byte variant,CancellationToken token)
    {
        int state=variant==1?seed:unchecked(((seed>>12)^(seed<<18))-0x579e2b8d);
        if(variant==1)
            for(int i=0;i<32;i++)NpfStep(ref state,seed,variant);
        for(int i=0;i<data.Length;i++)
        {
            if((i&65535)==0)token.ThrowIfCancellationRequested();
            data[i]^=(byte)NpfStep(ref state,seed,variant);
        }
        return data;
    }
}
