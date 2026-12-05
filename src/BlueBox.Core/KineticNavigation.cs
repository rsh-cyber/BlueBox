using System.Text;
using static BlueBox.Core.RealLiveBinary;

namespace BlueBox.Core;

internal static class KineticNavigation
{
    internal sealed record Anchor(string Script,int Choice,int CaseOffset,int TargetOffset,int Entry,string Title);

    // Only the literal choice -> same register switch -> immediate direct jump layout.
    internal static List<Anchor> Read(string script,byte[] data,byte[] markers)
    {
        var result=new List<Anchor>();
        bool At(int pos,ReadOnlySpan<byte> value)=>pos>=0 && pos<=data.Length-value.Length && data.AsSpan(pos,value.Length).SequenceEqual(value);
        var strict=Encoding.GetEncoding(932,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
        for(int start=0;start<data.Length-9;start++){
            if(!At(start,[35,0,2,0,0]) || !At(start+7,[0,123]))continue;
            int count=U(data,start+5),cur=start+9;
            if(count is <2 or >128)continue;
            var titles=new List<string>(count);
            for(int n=0;n<count && At(cur,[10]) && cur+3<data.Length;n++){
                int begin=cur+3;cur=begin;
                while(cur<data.Length && data[cur]>=32 && cur-begin<512)cur++;
                if(cur==begin || cur>=data.Length || data[cur]!=10)break;
                try{titles.Add(strict.GetString(data,begin,cur-begin));}catch(DecoderFallbackException){break;}
            }
            if(titles.Count!=count || cur+42+12L*count>data.Length || !At(cur+3,[125,36,0,91,36,255]) ||
                !At(cur+13,[93,92,30,36,200,10]) || !At(cur+21,[35,0,5,4,0]) || U(data,cur+26)!=count+1 ||
                !At(cur+28,[0,40]) || !At(cur+30,data.AsSpan(cur+4,10)) || !At(cur+40,[41,123]))continue;
            var anchors=new List<Anchor>();
            int previous=-1,flag=-1;
            for(int n=0;n<count;n++){
                int row=cur+42+12*n;
                if(!At(row,[40,36,255]) || I(data,row+3)!=n || data[row+7]!=41)break;
                int branch=I(data,row+8);
                if(branch<0 || branch>data.Length-30 || !At(branch,[36,6,91,36,255]) ||
                   !At(branch+9,[93,92,30,36,255,1,0,0,0,35,0,5,1,0,0,0,0]))break;
                int reg=I(data,branch+5), target=I(data,branch+26);
                if((n>0 && reg!=flag) || target<=previous || target>data.Length-3 || data[target]!=64)break;
                int marker=U(data,target+1);
                if(marker>=markers.Length/4 || I(markers,4*marker)<1000000)break;
                anchors.Add(new(script,n,branch,target,I(markers,4*marker)-1000000,titles[n]));
                previous=target;flag=reg;
            }
            if(anchors.Count>=2)result.AddRange(anchors);
        }
        return result;
    }

    internal static void Write(ProjectSession project,StreamWriter writer)
    {
        string folder=Path.Combine(project.Root,"整理结果","文案");
        var anchors=DataJson.Load<List<Anchor>>(Path.Combine(project.Root,"诊断","Kinetic章节入口.json"));
        using var graph=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(project.Root,"诊断","场景静态调用.json")));
        var readable=project.Lines.Where(l=>l.IsStoryText).Select(l=>l.SourceScript).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var edges=graph.RootElement.GetProperty("edges").EnumerateArray()
            .Select(e=>(Script:e.GetProperty("script").GetString(),At:e.GetProperty("at").GetInt32(),Target:$"SEEN{e.GetProperty("to").GetInt32():D4}",
                Entry:e.GetProperty("entryPoint").ToString())).Where(e=>readable.Contains(e.Target+".rlbc")).ToLookup(e=>e.Script);
        string Esc(string s)=>System.Net.WebUtility.HtmlEncode(s);
        string Link(string path)=>string.Join("/",Path.GetRelativePath(folder,path).Split(Path.DirectorySeparatorChar).Select(Uri.EscapeDataString));
        writer.WriteLine("<!doctype html><html lang=zh><meta charset=utf-8><title>按章节阅读</title><style>body{max-width:54rem;margin:auto;padding:2rem;font:16px/1.65 system-ui}a{color:#145eaf}article{margin:1em 0;white-space:pre-line}small{color:#516073}summary{cursor:pointer}</style><h1>按章节阅读</h1>");
        writer.WriteLine("<p>章节名称来自脚本菜单。每个入口均已核对分支目标和已读表。章节内按显示顺序排列，其他有正文的场景在调用位置提供入口。分支内的实际播放顺序待验证。</p>");
        foreach(var group in anchors.GroupBy(a=>a.Script)){
            var ordered=group.OrderBy(a=>a.TargetOffset).ToList();
            var rows=project.Lines.Where(l=>l.SourceScript==group.Key).OrderBy(l=>l.ScriptOffset).ToList();
            var calls=edges[group.Key].OrderBy(e=>e.At).ToArray();
            int row=0,call=0;
            for(int i=0;i<ordered.Count;i++){
                var at=ordered[i];int end=i+1<ordered.Count?ordered[i+1].TargetOffset:int.MaxValue;
                writer.WriteLine($"<details><summary>{Esc(at.Title)}</summary><p><small>{Esc(at.Script)} · 入口 {at.Entry} · 0x{at.TargetOffset:X}</small></p>");
                void WriteCalls(int until){
                    while(call<calls.Length && calls[call].At<until){
                        var e=calls[call++];if(e.At<at.TargetOffset)continue;
                        writer.WriteLine($"<p>脚本 0x{e.At:X} 转入 <a href='{e.Target}.txt'>{e.Target}</a>，入口 {Esc(e.Entry)}。该场景单独列出。</p>");
                    }
                }
                while(row<rows.Count && rows[row].ScriptOffset<end){
                    var line=rows[row++];if(line.ScriptOffset<at.TargetOffset)continue;
                    WriteCalls(line.ScriptOffset);
                    writer.Write($"<article><b>{Esc(line.DisplaySpeaker)}</b> {Esc(line.Original)}");
                    if(line.VoicePaths.Count==1 && SafeFiles.Within(line.VoicePaths[0],project.Root))
                        writer.Write($"　<a href='{Esc(Link(line.VoicePaths[0]))}'>{Esc(line.VoiceName)}</a>");
                    writer.WriteLine("</article>");
                }
                WriteCalls(end);
                writer.WriteLine("</details>");
            }
        }
        writer.WriteLine("<p><a href='剧情场景导航.html'>查看主场景与其他场景的调用位置</a></p></html>");
    }

    internal static bool DisplayContinuation(byte[] code,int from,int to,out bool newLine){
        newLine=false;
        if(from<0 || to-from<8 || to>code.Length)return false;
        var gap=code.AsSpan(from,to-from);
        ReadOnlySpan<byte> lineBreak=[35,0,3,205,0,0,0,0], rubyStart=[35,0,3,120,0,0,0,1], rubyEnd=[35,0,3,120,0,1,0,0,40];
        int used;
        if(gap.StartsWith(lineBreak)){newLine=true;used=8;}
        else if(gap.StartsWith(rubyStart))used=8;
        else if(gap.StartsWith(rubyEnd)){
            used=9;
            while(used<gap.Length && gap[used]>=128){
                byte first=gap[used++];
                if(first is >=0xa1 and <=0xdf)continue;
                if(used>=gap.Length || gap[used]<0x40 || gap[used]==0x7f || gap[used]>0xfc)return false;
                used++;
            }
            if(used==9 || used>=gap.Length || gap[used++]!=41)return false;
        }else return false;
        while(used+3<=gap.Length && gap[used]==10)used+=3;
        return used==gap.Length;
    }
}
