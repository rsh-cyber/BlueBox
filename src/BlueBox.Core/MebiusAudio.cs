namespace BlueBox.Core;

internal static partial class LegacyAudio
{
    internal const string MebiusTag="KOE/MEBIUS";
    private static readonly Lazy<byte[]> MebiusTables=new(()=>{
        using var input=typeof(LegacyAudio).Assembly.GetManifestResourceStream("BlueBox.MebiusTables")
            ??throw new InvalidDataException("缺少 Mebius 音频的格式参数");
        byte[] data=new byte[3*256];input.ReadExactly(data);
        return data;
    });

    private static bool MebiusHeader(ReadOnlySpan<byte> data,string extension,long length)
    {
        if(extension is not (".koe" or ".mse" or ".bgm") || data.Length<36 ||
            !At(data,0,"RIFF"u8) || !At(data,8,"WAVEfmt "u8))return false;
        long fmt=U32(data,16);
        if(fmt<16 || fmt+28>=length || U32(data,4)+8L!=length || U16(data,20)!=1)return false;
        return fmt+28>data.Length || At(data,checked((int)(20+fmt)),"data"u8);
    }

    private static Output MebiusAudio(byte[] input,string extension,CancellationToken token)
    {
        int offset=checked(20+I32(input,16));
        Require(At(input,offset,"data"u8));
        int n=I32(input,offset+4);
        Require(n>0 && offset+8L+n<=input.Length);
        int profile=extension switch{".koe"=>0,".mse"=>1,".bgm"=>2,_=>throw new InvalidDataException("Mebius 音频的扩展名无法用于选择格式参数")};
        var mask=MebiusTables.Value.AsSpan(256*profile,256);
        for(int i=offset+8;i<input.Length;i++)
        {
            if((i&0xffff)==0)token.ThrowIfCancellationRequested();
            input[i]^=mask[(i-offset-8)&255];
        }
        return StandardWave(input,token);
    }
}
