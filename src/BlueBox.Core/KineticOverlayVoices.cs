using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using static BlueBox.Core.RealLiveBinary;

namespace BlueBox.Core;

internal static class KineticOverlayVoices
{
    const int Limit=32*1024*1024;
    static readonly Regex Play=new(@"#\x01\x17[\x00\x01\x07\x08\x09]\x00[\x01\x02]\x00[\x00\x01]\(\$\xff(?<id>.{4})(?:,?\$\xff.{4})?\)",RegexOptions.Singleline|RegexOptions.CultureInvariant);

    internal static void Audit(ProjectSession project,CancellationToken token){
        var verified=project.Lines.SelectMany(l=>l.VoicePaths).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pending=new Dictionary<int,List<string>>();
        foreach(var a in project.Assets.Where(a=>a.State=="NWK 音轨已转 WAV" && !verified.Contains(a.RawPath))){
            var m=Regex.Match(a.Name,@"^z(\d{4})#(\d{5})\.wav$",RegexOptions.IgnoreCase);
            if(!m.Success)continue;
            int id=int.Parse(m.Groups[1].Value)*100000+int.Parse(m.Groups[2].Value);
            if(!pending.TryGetValue(id,out var names))pending[id]=names=[];names.Add(a.Id);
        }
        var sources=new List<object>();var issues=new List<string>();var candidates=new HashSet<int>();
        void Inspect(byte[] b,string name){
            if(b.Length<64 || b[0]!=77 || b[1]!=90)return;
            int pe=I(b,60);
            if(pe<64 || pe>b.Length-24 || I(b,pe)!=0x4550)return;
            int count=U(b,pe+6),table=pe+24+U(b,pe+20);
            if(count==0 || count>96 || table>b.Length-count*40)return;
            var sections=new List<object>();
            for(int i=0;i<count;i++){
                int rec=table+40*i;
                string section=Encoding.ASCII.GetString(b,rec,8).TrimEnd('\0');
                if(section is not (".seen" or ".title"))continue;
                int size=I(b,rec+16),offset=I(b,rec+20);
                if(size<1 || offset<table+40*count || offset>b.Length-size){issues.Add(name+" "+section+" 的文件范围无效");continue;}
                string raw=Encoding.Latin1.GetString(b,offset,size);var hits=new List<object>();var ids=new List<int>();int prefixes=0;
                for(int pos=0;(pos=raw.IndexOf("#\x01\x17",pos,StringComparison.Ordinal))>=0;pos+=3)prefixes++;
                foreach(Match m in Play.Matches(raw)){
                    int id=I(b,offset+m.Groups["id"].Index);ids.Add(id);
                    if(pending.ContainsKey(id)){hits.Add(new{id,at=offset+m.Index});candidates.Add(id);}
                }
                sections.Add(new{section,fileOffset=offset,size,voiceModulePrefixes=prefixes,directCalls=ids.Count,distinctIds=ids.Distinct().Count(),pendingIdHits=hits});
            }
            if(sections.Count>0)sources.Add(new{source=name,sha256=Convert.ToHexString(SHA256.HashData(b)),sections});
        }
        string root=project.Document.SourceRoot;
        if(Directory.Exists(root)){
            foreach(var path in Directory.EnumerateFiles(root).Order(StringComparer.OrdinalIgnoreCase)){
                token.ThrowIfCancellationRequested();
                try{
                    var f=new FileInfo(path);if((f.Attributes&FileAttributes.ReparsePoint)!=0)continue;
                    if(f.Extension.Equals(".exe",StringComparison.OrdinalIgnoreCase) && f.Length<=Limit)Inspect(File.ReadAllBytes(path),f.Name);
                    if(!f.Extension.Equals(".zip",StringComparison.OrdinalIgnoreCase) || f.Length>Limit)continue;
                    using var zip=ZipFile.OpenRead(path);
                    foreach(var entry in zip.Entries.Where(x=>x.Name.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) && x.Length is >0 and <=Limit).Take(4)){
                        using var input=entry.Open();byte[] data=new byte[checked((int)entry.Length)];input.ReadExactly(data);
                        if(input.ReadByte()==-1)Inspect(data,f.Name+" / "+entry.FullName);
                    }
                }catch(Exception ex) when(ex is InvalidDataException or IOException or UnauthorizedAccessException){issues.Add(Path.GetFileName(path)+" "+ex.Message);}
            }
        }
        DataJson.Save(Path.Combine(project.Root,"诊断","Kinetic本地化语音复核.json"),new{
            scope="当前安装目录和小型 ZIP 内 PE 的 .seen、.title 段，检查直接播放常量。命中的编号仍需本地化正文和控制流佐证。",
            sources,issues,pendingTracks=pending.Values.Sum(v=>v.Count),tracks=pending.OrderBy(v=>v.Key).Select(v=>new{id=v.Key,v.Value,status=candidates.Contains(v.Key)?"本地化直接编号候选，待核对正文":"待验证"})});
    }
}
