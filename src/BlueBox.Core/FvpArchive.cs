using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

internal static class FvpArchive
{
    internal const string Engine="Favorite View Point / FVP";
    private sealed record Member(string Name,uint Offset,uint Size);
    private static readonly Encoding Names=Encoding.GetEncoding(932,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
    private static uint U(byte[] b,int i)=>BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(i));
    private static void Require(bool b){if(!b)throw new InvalidDataException("FVP 目录不完整，或名称和条目边界不合法");}
    private static bool Plausible(byte[] head,long length)=>head.Length>=20 && U(head,0) is >0 and <=200000 &&
        U(head,4) is >0 and <=16777216 && U(head,8)<U(head,4) && U(head,12)>=8L+12L*U(head,0)+U(head,4) && U(head,12)<=length && 8L+12L*U(head,0)+U(head,4)<length;
    private static List<Member> Directory(FileStream file,CancellationToken token){
        byte[] h=new byte[20];file.ReadExactly(h);Require(Plausible(h,file.Length));int count=(int)U(h,0);
        file.Position=8;byte[] table=new byte[12*count];file.ReadExactly(table);byte[] names=new byte[U(h,4)];file.ReadExactly(names);
        long payload=file.Position;var result=new List<Member>(count);
        for(int i=0;i<count;i++){
            token.ThrowIfCancellationRequested();int idx=i*12;uint n=U(table,idx),offset=U(table,idx+4),size=U(table,idx+8);
            Require(n<names.Length && (n==0||names[n-1]==0) && offset>=payload && (long)offset+size<=file.Length);
            int end=Array.IndexOf(names,(byte)0,(int)n,Math.Min(1024,names.Length-(int)n));Require(end>(int)n);
            string name=Names.GetString(names,(int)n,end-(int)n).Replace('\\','/');
            Require(!Path.IsPathRooted(name) && name.Split('/').All(p=>p.Length>0 && p!="." && p!=".." && p.IndexOfAny(Path.GetInvalidFileNameChars())<0 && !p.EndsWith('.') && !p.EndsWith(' ')));
            result.Add(new(name,offset,size));
        }
        long previousEnd=0;
        foreach(var span in result.Where(m=>m.Size>0).Select(m=>(m.Offset,m.Size)).Distinct().OrderBy(x=>x.Offset)){
            Require(span.Offset>=previousEnd);previousEnd=(long)span.Offset+span.Size;
        }
        return result;
    }
    internal static bool Inspect(ScanInventory scan,ScanFile file,byte[] head){
        if(file.Extension!=".bin" || !Plausible(head,file.Length))return false;
        try{
            using var stream=File.OpenRead(file.Path);var members=Directory(stream,scan.Token);
            scan.Findings.Add(new(){EngineId="fvp",File=file,Format="BIN/FVP",Role="archive",NativeReadable=true,Strong=true,Entries=members.Count,Description="FVP 名称池、目录及全部载荷边界已核对"});return true;
        }catch(Exception e) when(e is IOException or InvalidDataException or DecoderFallbackException){return false;}
    }
    internal static bool Auxiliary(string path){
        string ext=Path.GetExtension(path).ToLowerInvariant();
        if(ext is not (".hcb" or ".dat"))return false;
        try{
            using var f=File.OpenRead(path);if(f.Length<20 || f.Length>64*1024*1024)return false;
            byte[] h=new byte[18];f.ReadExactly(h);
            if(ext==".dat")return U(h,0)==0 && U(h,8) is >4 and <=67108864 && U(h,12)==f.Length-16 && (h[16]&15)==8 && (h[16]*256+h[17])%31==0;
            long end=U(h,0);if(end<5 || end+13>f.Length)return false;
            f.Position=end;f.ReadExactly(h,0,11);return U(h,0)>=4 && U(h,0)<end && end+13L+h[10]<=f.Length;
        }catch(IOException){return false;}
    }
    internal static IEnumerable<ResourceSlice> Read(string path,CancellationToken token){
        if(!Path.GetExtension(path).Equals(".bin",StringComparison.OrdinalIgnoreCase)){
            yield return new(path,Path.GetFileName(path),0,new FileInfo(path).Length,null,"FVP 附属脚本");yield break;
        }
        using var stream=File.OpenRead(path);var members=Directory(stream,token);
        var head=new byte[16];int index=0;
        foreach(var m in members){
            token.ThrowIfCancellationRequested();stream.Position=m.Offset;int n=(int)Math.Min(m.Size,16);stream.ReadExactly(head,0,n);
            string ext=n>=16 && head.AsSpan(0,4).SequenceEqual("hzc1"u8)&&head.AsSpan(12,4).SequenceEqual("NVSG"u8)?".hzc":
                n>=4 && head.AsSpan(0,4).SequenceEqual("OggS"u8)?".ogg":
                n>=12 && head.AsSpan(0,4).SequenceEqual("RIFF"u8)&&head.AsSpan(8,4).SequenceEqual("WAVE"u8)?".wav":"";
            string name=ext.Length==0?m.Name:Path.ChangeExtension(m.Name,ext);
            yield return new(path,name,m.Offset,m.Size,null,"BIN/FVP"){ArchiveIndex=index++,OriginalName=m.Name};
        }
    }
    internal static (string Kind,string Category) Classify(ResourceSlice s){
        string bank=Path.GetFileNameWithoutExtension(s.Source).ToLowerInvariant(),ext=Path.GetExtension(s.Name).ToLowerInvariant();
        if(s.Decoder=="FVP 附属脚本")return ("script",ext==".hcb"?"剧情脚本":"补丁脚本");
        if(ext==".hzc")return ("image",bank switch{"graph_bg" or "bg"=>"背景","graph_bs" or "stand"=>"立绘","graph_vis" or "graph_vish"=>"CG","graph_sd"=>"SD图像",_=>"其他图像"});
        if(ext is ".ogg" or ".wav")return ("audio",bank switch{"voice" or "vo"=>"语音","bgm" or "music"=>"音乐","se" or "se_env" or "se_sys"=>"音效",_=>"其他音频"});
        return AssetKinds.Classify(s.Name,s.Source);
    }
}