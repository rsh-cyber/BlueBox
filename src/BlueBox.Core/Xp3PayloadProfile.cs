using System.Text.Json;

namespace BlueBox.Core;

internal interface IXp3PayloadProfile
{
    string Label { get; }
    void Transform(byte[] bytes,uint hash,CancellationToken token);
    void Decrypt(byte[] bytes, Xp3EntryContext entry, CancellationToken token) => Transform(bytes, entry.Hash, token);
}

internal sealed class Xp3NekoProfile : IXp3PayloadProfile
{
    public required byte[] Seed { get; init; }
    public required string[] Titles { get; init; }
    public string Label => "XP3 NekoWorks（"+Titles[0]+" 等效配置）";

    public void Transform(byte[] bytes,uint hash,CancellationToken token)
    {
        Span<byte> key=stackalloc byte[31];
        if(Seed.Length!=key.Length)throw new InvalidDataException("NekoWorks 参数长度异常。");
        uint state=(hash&0x7fffffffU)|(hash<<31);
        for(int i=0;i<key.Length;i++){
            key[i]=(byte)(Seed[i]^(byte)state);
            state=((state&0xfffffffeU)<<23)|(state>>8);
        }
        int phase=0;
        for(int i=0;i<bytes.Length;i++){
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            bytes[i]^=key[phase++];
            if(phase==key.Length)phase=0;
        }
    }

    internal static readonly Lazy<IXp3PayloadProfile[]> Profiles=new(()=>{
        using var stream=typeof(Xp3NekoProfile).Assembly.GetManifestResourceStream("BlueBox.Xp3Neko")!;
        var neko=JsonSerializer.Deserialize<Xp3NekoProfile[]>(stream,DataJson.Options)??[];
        return Xp3CxProfile.Catalog.Value.Cast<IXp3PayloadProfile>().Concat(neko).Concat(Xp3ModernProfile.Catalog.Value)
            .Concat(Xp3ClassicProfile.Catalog.Value).ToArray();
    });
}
