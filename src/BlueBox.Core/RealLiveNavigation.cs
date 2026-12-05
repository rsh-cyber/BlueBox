using System.Net;
using System.Text;
using System.Text.Json;
namespace BlueBox.Core;

internal static class RealLiveNavigation
{
    internal static void Write(ProjectSession session,StreamWriter writer)
    {
        string path=Path.Combine(session.Root,"诊断","场景静态调用.json");
        using var input=File.OpenRead(path);using var doc=JsonDocument.Parse(input);
        var root=doc.RootElement;string entry=root.GetProperty("entry").GetString()??"";
        var edges=root.GetProperty("edges").EnumerateArray().Select(x=>(From:x.GetProperty("from").GetInt32(),To:x.GetProperty("to").GetInt32(),Op:x.GetProperty("opcode").GetInt32(),At:x.GetProperty("at").GetInt32())).ToLookup(x=>x.From);
        var scenes=session.Assets.Where(a=>a.Name.EndsWith(".rlbc") && (a.State=="Kinetic 基础场景字节码" || a.Package.Equals("SEEN.TXT",StringComparison.OrdinalIgnoreCase) || !a.Package.Contains('\\'))).Select(a=>int.Parse(a.Name.Substring(4,4))).Distinct().Order().ToList();
        writer.WriteLine("<!doctype html><html lang=zh><meta charset=utf-8><title>剧情场景导航</title><style>body{max-width:62rem;margin:2rem auto;padding:0 1rem;font:16px/1.6 system-ui}a{color:#1957aa}details{margin:.6rem 0}</style><h1>剧情场景导航</h1>");
        if(int.TryParse(entry,out int first))writer.WriteLine($"<p>游戏配置入口 <a href='#s{first}'>SEEN{first:D4}</a></p>");
        writer.WriteLine("<p>场景内按脚本偏移阅读。跳转会切换场景，调用可以返回。同一场景可因选项抵达不同目标，运行时计算的目标待解析。</p>");
        var dialogue=session.Lines.ToLookup(l=>l.SourceScript);
        foreach(int scene in scenes){
            string name=$"SEEN{scene:D4}";int count=dialogue[name+".rlbc"].Count();
            writer.Write($"<section id='s{scene}'><h2>{name}</h2>");
            if(count>0 && !dialogue[name+".rlbc"].All(l=>l.Kind=="test-text"))writer.Write($"<a href='{name}.txt'>按脚本顺序读 {count} 条文本</a> ");
            foreach(var group in edges[scene].GroupBy(e=>(e.To,e.Op)).OrderBy(g=>g.Min(e=>e.At))){
                var firstAt=group.Min(e=>e.At);
                writer.Write($"<details><summary>{(group.Key.Op==11?"跳转":"调用")} <a href='#s{group.Key.To}'>SEEN{group.Key.To:D4}</a> · {group.Count()} 处</summary>首次位于场景偏移 0x{firstAt:X}。所有位置见诊断目录。</details>");
            }
            writer.WriteLine("</section>");
        }
        writer.WriteLine("</html>");
    }
}