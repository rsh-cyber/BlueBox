using System.Buffers.Binary;
using System.IO.Compression;

namespace BlueBox.Core;

internal sealed class NonColorCatalog
{
    internal sealed record Profile(ulong Key,bool Minato,int Count,int Directory);
    private const int Record=14;
    private readonly byte[] data;
    private readonly int names;
    internal Profile[] Profiles {get;}

    private NonColorCatalog(byte[] data)
    {
        this.data=data;
        if(data.Length<12 || !data.AsSpan().StartsWith("BBNC"u8))
            throw new InvalidDataException("NonColor 内置名表缺少有效文件头。");
        int count=Word(4);
        names=Word(8);
        if(count is <1 or >128 || names<12+count*20 || names>data.Length)
            throw new InvalidDataException("NonColor 内置名表边界不符。");
        Profiles=new Profile[count];
        for(int i=0;i<count;i++)
        {
            int p=12+i*20;
            int amount=Word(p+12),start=Word(p+16);
            if(start<12+count*20 || amount<=0 || amount>(names-start)/Record)
                throw new InvalidDataException("NonColor 内置分组无效。");
            Profiles[i]=new(Quad(p),Word(p+8)==1,amount,start);
        }
    }

    internal static NonColorCatalog Load()
    {
        using var packed=typeof(NonColorCatalog).Assembly.GetManifestResourceStream("BlueBox.NonColorNames")
            ??throw new InvalidDataException("缺少 NonColor 内置名表。");
        using var zip=new GZipStream(packed,CompressionMode.Decompress);
        using var bytes=new MemoryStream();
        zip.CopyTo(bytes);
        return new(bytes.ToArray());
    }

    internal ReadOnlySpan<byte> Lookup(Profile profile,ulong key)
    {
        int lo=0,hi=profile.Count-1;
        while(lo<=hi)
        {
            int next=lo+((hi-lo)>>1),at=profile.Directory+next*Record;
            ulong candidate=Quad(at);
            if(candidate<key){lo=next+1;continue;}
            if(candidate>key){hi=next-1;continue;}
            int start=Word(at+8),size=BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at+12));
            if(start<0 || size>data.Length-names-start)
                throw new InvalidDataException("NonColor 名称超出区段。");
            return data.AsSpan(names+start,size);
        }
        return [];
    }

    private int Word(int at)=>BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at));
    private ulong Quad(int at)=>BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(at));
}
