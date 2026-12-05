using System.Text.Json;

namespace BlueBox.Core;

internal interface IXp3PayloadProfile
{
    string Label { get; }
    void Transform(byte[] bytes,uint hash,CancellationToken token);
}

internal enum Xp3ByteXorKind { XorCrypt, HashCrypt, HybridCrypt, FestivalCrypt }

internal sealed class Xp3ByteXorProfile(Xp3ByteXorKind kind,byte key,string title) : IXp3PayloadProfile
{
    internal Xp3ByteXorKind Kind { get; } = kind;
    internal byte Key { get; } = key;
    public string Label => $"XP3 GARbro {Kind}（{title}）";

    public void Transform(byte[] bytes,uint hash,CancellationToken token)
    {
        byte mask=Kind switch {
            Xp3ByteXorKind.XorCrypt=>Key,
            Xp3ByteXorKind.HashCrypt=>(byte)hash,
            Xp3ByteXorKind.HybridCrypt=>(byte)(hash>>5),
            Xp3ByteXorKind.FestivalCrypt=>(byte)~(hash>>7),
            _=>throw new InvalidDataException("未知 XP3 单字节 XOR 原型。")
        };
        for(int i=0;i<bytes.Length;){
            token.ThrowIfCancellationRequested();
            int end=i+Math.Min(64*1024,bytes.Length-i);
            for(;i<end;i++)bytes[i]^=mask;
        }
    }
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
        return Xp3CxProfile.Catalog.Value.Cast<IXp3PayloadProfile>().Concat(neko).ToArray();
    });
}
