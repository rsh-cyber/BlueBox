using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static BlueBox.Core.RealLiveBinary;
namespace BlueBox.Core;

internal sealed class KineticImageRoles
{
    sealed record Reference(string Script,int At,string Kind,int Slot);
    const RegexOptions Bytes=RegexOptions.Singleline|RegexOptions.CultureInvariant;
    static readonly Regex Assign=new(@"#\x01\x0a\x00\x00\x02\x00\x00\(\$\x12\[\$\xff(?<slot>.{4})\],?""?(?<name>[A-Za-z0-9_]+)""?\)",Bytes);
    static readonly Regex Draw=new(@"#\x01[\x47\x48](?:\xE8\x03|\x14\x05)[\x02\x03]\x00[\x00\x01]\(\$\xff(?<slot>.{4}),?""?(?<name>[A-Za-z0-9_]+)""?(?=[)$,])",Bytes);
    static readonly Regex Animate=new(@"#\x01[\x47\x48]\xeb\x03\x03\x00\x00\(\$\xff(?<slot>.{4}),(?<image>[?]{3}|[A-Za-z0-9_]+),(?<name>[A-Za-z0-9_]+)\)",Bytes);
    static readonly Regex Sequence=new(
        @"#\x01\x0a\x00\x00\x02\x00\x00\(\$\x12\[\$\xff(?<dest>.{4})\],?""(?<prefix>[A-Z][A-Z0-9_]{1,24})""\)\x0a.." +
        @"#\x01\x0a\x11\x00\x03\x00\x01\(\$\x00\[\$\xff(?<counter>.{4})\]\$\x12\[\$\xff(?<scratch>.{4})\]\$\xff(?<digits>.{4})\)\x0a.." +
        @"#\x01\x0a\x02\x00\x02\x00\x00\(\$\x12\[\$\xff\k<dest>\]\$\x12\[\$\xff\k<scratch>\]\)\x0a.." +
        @"#\x01[\x47\x48]\xe8\x03\x02\x00\x00\(\$\xff.{4}\$\x12\[\$\xff\k<dest>\]\)",Bytes);
    static readonly Regex CounterLoop=new(@"\$\x00\[\$\xff(?<cnt>.{4})\]\\\x14\$\xff\x01\x00\x00\x00\x0a..#\x00\x05\x02\x00\x00\x00\x00\(\$\xff(?<max>.{4})\\\x2a\$\x00\[\$\xff\k<cnt>\]\).{4}\x0a..\$\x00\[\$\xff\k<cnt>\]\\\x1e\$\xff\x00\x00\x00\x00",Bytes);
    readonly List<(string Script,int At,string Prefix,int Digits,int Limit)> sequences=[];
    static readonly Regex FromSlot=new(@"#\x01[\x47\x48]\xe8\x03\x03\x00\x01\(\$\xff(?<obj>.{4}),?\$\x12\[\$\xff(?<slot>.{4})\],?\$\xff.{4}\)",Bytes);
    static readonly Regex Part=new(@"^(?<family>[A-Z][A-Z0-9]{0,10})_(?<part>[BAEFHMR])\d{2,3}$",RegexOptions.CultureInvariant);
    readonly Dictionary<string,List<Reference>> refs=new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(string,int),int> consumers=[];
    readonly HashSet<(string,int)> conflicting=[];
    readonly HashSet<(string,string)> actors=[];
    readonly Dictionary<string,string> windows=new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> galleryModules=[];
    readonly bool hasEventGallery;
    readonly Dictionary<string,string> backgrounds=new(StringComparer.OrdinalIgnoreCase);

    internal KineticImageRoles(IEnumerable<AssetRecord> assets,string root,CancellationToken token){
        foreach(var a in assets){
            if(!SafeFiles.Within(a.RawPath,root) || !File.Exists(a.RawPath))continue;
            if(a.State=="Kinetic-配置" && new FileInfo(a.RawPath).Length<=16*1024*1024 && SafeFiles.HashFile(a.RawPath)==a.Sha256){
                foreach(string line in File.ReadLines(a.RawPath,DataJson.Japanese)){
                    var m=Regex.Match(line,@"^\s*#(?<field>WAKU\.\d+\.\d+\.(?:NAME|BACK|BTN))\s*=\s*""(?<name>[A-Za-z0-9_]+)""",RegexOptions.IgnoreCase);
                    if(m.Success)windows.TryAdd(m.Groups["name"].Value,m.Groups["field"].Value);
                }
            }
            if(a.State=="Kinetic-元数据" && a.OriginalName?.EndsWith(".HIK",StringComparison.OrdinalIgnoreCase)==true){
                if(SafeFiles.HashFile(a.RawPath)!=a.Sha256)continue;
                using var doc=JsonDocument.Parse(File.ReadAllBytes(a.RawPath));
                foreach(var image in doc.RootElement.GetProperty("images").EnumerateArray())
                    if(image.GetString() is string name)backgrounds[name]=a.OriginalName;
            }
            if(a.State!="Kinetic 基础场景字节码")continue;
            token.ThrowIfCancellationRequested();
            if(new FileInfo(a.RawPath).Length>33554432 || SafeFiles.HashFile(a.RawPath)!=a.Sha256)continue;
            byte[] b=File.ReadAllBytes(a.RawPath);string s=Encoding.Latin1.GetString(b);
            void Collect(Regex pattern,string kind){
                foreach(Match m in pattern.Matches(s)){
                    foreach(string name in new[]{m.Groups["name"].Value,m.Groups["image"].Value}.Distinct(StringComparer.OrdinalIgnoreCase)){
                        if(name.Length==0 || name=="???")continue;
                        if(!refs.TryGetValue(name,out var hits))refs[name]=hits=[];
                        hits.Add(new(a.Name,m.Index,kind,I(b,m.Groups["slot"].Index)));
                    }
                }
            }
            Collect(Assign,"字符串槽");Collect(Draw,"绘图对象");Collect(Animate,"动画对象");
            foreach(Match m in Sequence.Matches(s)){
                int next=m.Index+m.Length;
                var loop=CounterLoop.Match(s,next,Math.Min(512,s.Length-next));
                int digits=I(b,m.Groups["digits"].Index);
                if(loop.Success && digits is >=1 and <=6 && loop.Groups["cnt"].Value==m.Groups["counter"].Value){
                    int limit=I(b,loop.Groups["max"].Index);
                    if(limit>0)sequences.Add((a.Name,m.Index,m.Groups["prefix"].Value,digits,limit));
                }
            }
            foreach(Match m in FromSlot.Matches(s)){
                int slot=I(b,m.Groups["slot"].Index),obj=I(b,m.Groups["obj"].Index);
                var key=(a.Name,slot);
                if(consumers.TryGetValue(key,out int other) && obj!=other)conflicting.Add(key);
                consumers[key]=obj;
            }
        }
        foreach(var key in conflicting)consumers.Remove(key);
        // Require a family with separate body, face and limb variations routed into adjacent objects.
        var routed=from pair in refs let parts=Part.Match(pair.Key) where parts.Success
                   from hit in pair.Value where hit.Kind=="字符串槽" && consumers.ContainsKey((hit.Script,hit.Slot))
                   group (Part:parts.Groups["part"].Value,Obj:consumers[(hit.Script,hit.Slot)]) by (hit.Script,parts.Groups["family"].Value);
        foreach(var group in routed){
            var parts=group.Select(v=>v.Part).ToHashSet();
            var objects=group.Select(v=>v.Obj).Distinct().Order().ToArray();
            if(parts.Contains("B") && parts.Contains("F") && (parts.Contains("A") || parts.Contains("R")) &&
               objects.Length>=3 && (long)objects[^1]-objects[0]==objects.Length-1)actors.Add(group.Key);
        }
        foreach(var hits in refs.Where(k=>Regex.IsMatch(k.Key,@"(?:^|_)CGM_(?:ARROW|SAM|BTN|SETU)")).Select(k=>k.Value))
            foreach(var hit in hits.Where(r=>r.Kind!="字符串槽"))galleryModules.Add(hit.Script);
        hasEventGallery=refs.Any(pair=>Regex.IsMatch(pair.Key,@"^EV\d") && pair.Value.Any(h=>galleryModules.Contains(h.Script) && h.Kind!="字符串槽"));
    }

    internal (string Category,string Evidence,string Group) Classify(AssetRecord a){
        string name=Path.GetFileNameWithoutExtension(a.OriginalName??"").ToUpperInvariant();
        var hits=refs.GetValueOrDefault(name);
        var ref1=hits?.FirstOrDefault(r=>r.Kind!="字符串槽")??hits?.FirstOrDefault();
        string evidence=ref1==null?"":$"{ref1.Script} @0x{ref1.At:X}，{ref1.Kind} {ref1.Slot}";
        if(windows.TryGetValue(name,out var field))return ("界面","GAMEEXE.INI 的 "+field+" 明确绑定此窗口图像","窗口");
        if(backgrounds.TryGetValue(name,out string? hik))return ("背景",hik+" 的 HIK 帧明确引用此图","场景图层");
        var part=Part.Match(name);
        if(part.Success && a.ImageVariant.StartsWith("G00/2 ")){
            var hit=hits?.FirstOrDefault(r=>r.Kind=="字符串槽" && actors.Contains((r.Script,part.Groups["family"].Value)) && consumers.ContainsKey((r.Script,r.Slot)));
            if(hit!=null)return ("立绘",$"{hit.Script} @0x{hit.At:X}，部件槽 {hit.Slot} 写入绘图对象 {consumers[(hit.Script,hit.Slot)]}，同族身体与表情分层",part.Groups["family"].Value+" 图层");
        }
        if(ref1!=null && Regex.IsMatch(name,@"^BG\d"))return ("背景",evidence+"，场景资源 BG 编号","场景图层");
        if(ref1!=null && Regex.IsMatch(name,@"^EV\d")){
            return hasEventGallery?("CG",evidence+"，事件图 EV 编号与本包鉴赏模块的事件图命名一致","事件图与差分"):("CG候选",evidence+"，事件图命名待鉴赏模块核验","");
        }
        if(ref1!=null && Regex.IsMatch(name,@"^S_(?:CGM|MK|MUM|TT)_"))return ("界面",evidence+"，界面对象与菜单资源名","");
        foreach(var seq in sequences){
            if(name.StartsWith(seq.Prefix,StringComparison.Ordinal) && name.Length==seq.Prefix.Length+seq.Digits &&
               int.TryParse(name.AsSpan(seq.Prefix.Length),System.Globalization.NumberStyles.None,null,out int frame) && frame<seq.Limit)
                return ("演出图像",$"{seq.Script} @0x{seq.At:X}，按 {seq.Digits} 位编号生成图名并绘制，计数上限 {seq.Limit}","连续帧");
            int split=seq.Prefix.IndexOf('_');
            if(split>0 && hits?.Any(h=>h.Kind=="绘图对象" && h.Script==seq.Script)==true &&
               name.StartsWith(seq.Prefix[..(split+1)],StringComparison.Ordinal))return ("演出图像",evidence+"，与同场景连续帧配套","连续帧");
        }
        if(ref1!=null && Regex.IsMatch(name,@"^(?:OP|ED)\d"))return ("演出图像",evidence+"，片头或片尾对象","");
        return ("其他图像",evidence.Length>0?evidence+"，具体用途待验证":"用途待验证","");
    }
}
