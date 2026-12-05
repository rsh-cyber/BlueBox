using static BlueBox.Core.RealLiveBinary;
namespace BlueBox.Core;

internal static class KineticAudio
{
    internal static byte[] Vorbis(byte[] bytes,CancellationToken token)
    {
        if(BurikoArchive.VorbisPages(bytes,token))return bytes;
        Require(bytes.Length>=64,"Vorbis 起始页太短");
        var key=new byte[16];var seen=new bool[16];
        void Known(int start,ReadOnlySpan<byte> clear){
            for(int i=0;i<clear.Length;i++){
                int pos=start+i,slot=pos%16;
                byte value=(byte)(bytes[pos]^clear[i]);
                Require(!seen[slot] || key[slot]==value,"Vorbis 已知页字段不符合 16 字节周期");
                key[slot]=value;seen[slot]=true;
            }
        }
        Known(0,"OggS"u8);Known(4,[0,2,0,0,0,0,0,0,0,0]);Known(18,[0,0,0,0]);
        Known(26,[1,30,1]);Known(29,"vorbis"u8);Known(35,[0,0,0,0]);Known(58,"OggS"u8);
        Require(seen.All(v=>v),"Vorbis 掩码覆盖不足");
        byte[] clear=new byte[bytes.Length];
        for(int i=0;i<bytes.Length;i++)clear[i]=(byte)(bytes[i]^key[i%16]);
        Require(BurikoArchive.VorbisPages(clear,token),"Vorbis 页序、终止页或 CRC 不符");
        return clear;
    }
    internal static IEnumerable<(string Name,byte[] Audio)> Bank(byte[] data,string name,CancellationToken token,Action<string,string>? reject){
        Require(data.Length>=4,"OVK 头不完整");
        int n=I(data,0);Require(n is >0 and <=100000 && 4L+16L*n<=data.Length,"OVK 目录越界");
        var slots=new HashSet<int>();var table=new List<(int Slot,int At,int Size)>();int end=4+16*n;
        for(int i=0;i<n;i++){
            int p=4+i*16,size=I(data,p),at=I(data,p+4),slot=I(data,p+8);
            Require(slot>=0 && slots.Add(slot) && size>=58 && at>=end && at<=data.Length-size,"OVK 音轨范围或槽号无效");
            table.Add((slot,at,size));end=at+size;
        }
        foreach(var item in table){
            token.ThrowIfCancellationRequested();
            string track=$"{Path.GetFileNameWithoutExtension(name)}#{item.Slot:D5}.ogg";byte[] audio;
            try{audio=Vorbis(data.AsSpan(item.At,item.Size).ToArray(),token);}
            catch(InvalidDataException ex){reject?.Invoke(track,ex.Message);continue;}
            yield return (track,audio);
        }
    }
}
