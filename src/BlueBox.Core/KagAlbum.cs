using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class KagScript
{
    // Recognize a small declarative subset of the KAG album template without evaluating TJS.
    private static class Album
    {
        private const string Variable=@"(?:tf|sf|f)\.[A-Za-z_]\w*";
        private const string Field=@"[A-Za-z_]\w*";
        private static readonly Regex Assignment=new($@"^({Variable})\[(\d{{1,4}})\]\s*=\s*'([\w./-]{{1,200}})'$",RegexOptions.CultureInvariant);
        private static readonly Regex Lookup=new($@"^({Variable})\s*=\s*({Variable})\.find\(mp\.({Field})\.substring\(0,\s*(\d{{1,2}})\)\)$",RegexOptions.CultureInvariant);
        private static readonly Regex Append=new($@"^({Variable})\[({Variable})\]\.add\(mp\.({Field})\)$",RegexOptions.CultureInvariant);
        private static readonly Regex Viewer=new($@"^&({Variable})\[[\w.+* -]+\](\[[\w.+* -]+\])?$",RegexOptions.CultureInvariant);
        private sealed record Site(string File,int Line)
        {
            public override string ToString()=>$"{File} · 第 {Line} 行";
        }
        private sealed record Mapping(string Index,string Table,string Arg,int Width);
        private sealed record Rule(Mapping Map,string Output,Site Source);
        private sealed record Call(string Macro,Token Tag,Site Source);

        internal static void Inspect(IEnumerable<Script> all,StorageIndex images,KagLayout layout,CancellationToken token)
        {
            foreach(var package in all.GroupBy(s=>s.Asset.Package,StringComparer.OrdinalIgnoreCase)){
                // The two-way check needs an album view and the macro that adds images to its table.
                if(!package.Any(s=>s.Body.Contains(".find(mp.",StringComparison.Ordinal) && s.Body.Contains(".add(mp.",StringComparison.Ordinal)))continue;
                var slots=new Dictionary<(string Table,string Slot),(string Value,Site Source)>();
                var rules=new Dictionary<string,Rule?>(StringComparer.OrdinalIgnoreCase);
                var viewers=new Dictionary<string,Site>();
                var thumbnails=new List<(string Table,Site Source,string File)>();
                var calls=new List<Call>();
                var macroNames=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach(var script in package){
                    string macro="",block="";Mapping? map=null;string output="",imageArg="";int depth=0,guard=0;
                    bool bad=false;int lineNo=0;
                    using var reader=new StringReader(script.Body);
                    while(reader.ReadLine() is string raw){
                        token.ThrowIfCancellationRequested();lineNo++;
                        string line=raw.Trim();
                        if(line.Length==0||line.Length>16384||line.StartsWith(';')||line.StartsWith('*'))continue;
                        foreach(var t in Tokens(line)){
                            if(block.Length>0){if(t.Name==block)block="";continue;}
                            if(t.Name is "iscript" or "ignore"){block=t.Name=="iscript"?"endscript":"endignore";if(macro.Length>0)bad=true;continue;}
                            if(t.Name=="macro"){
                                macro=Value(t,"name");map=null;output=imageArg="";depth=guard=0;bad=!macroNames.Add(macro);
                                if(bad)rules[macro]=null;
                                continue;
                            }
                            var site=new Site(script.Asset.Id,lineNo);
                            if(macro.Length>0){
                                var exp=Value(t,"exp");
                                if(t.Name=="endmacro"){
                                    if(!bad && depth==0 && map!=null && output.Length>0 && imageArg=="%"+map.Arg)
                                        rules[macro]=new(map,output,site);
                                    macro="";continue;
                                }
                                if(t.Name=="if"){
                                    depth++;
                                    if(map!=null && Regex.Replace(exp,@"\s+","")==map.Index+">=0")guard=depth;
                                }else if(t.Name is "else" or "elsif"){if(depth==guard)guard=0;}
                                else if(t.Name=="endif"){if(depth==guard)guard=0;if(--depth<0)bad=true;}
                                else if(t.Name=="image" && Value(t,"cond").Length==0)imageArg=Value(t,"storage");
                                else if(t.Name=="eval" && Value(t,"cond").Length==0){
                                    var lookup=Lookup.Match(exp);
                                    if(lookup.Success){
                                        if(map!=null || depth!=0)bad=true;
                                        map=new(lookup.Groups[1].Value,lookup.Groups[2].Value,lookup.Groups[3].Value,int.Parse(lookup.Groups[4].Value));
                                    }else if(map!=null && guard>0){
                                        var add=Append.Match(exp);
                                        if(add.Success && add.Groups[2].Value==map.Index && add.Groups[3].Value==map.Arg)output=add.Groups[1].Value;
                                    }
                                }
                                continue;
                            }
                            if(t.Name=="eval" && Value(t,"cond").Length==0){
                                var match=Assignment.Match(Value(t,"exp"));
                                if(match.Success){
                                    var key=(match.Groups[1].Value,match.Groups[2].Value);
                                    string value=match.Groups[3].Value;
                                    if(slots.TryGetValue(key,out var previous)&&previous.Value!=value)value="";
                                    slots[key]=(value,site);
                                }
                            }else if(t.Name is "image" or "pimage"){
                                var view=Viewer.Match(Value(t,"storage"));
                                if(!view.Success)continue;
                                string table=view.Groups[1].Value;
                                if(!table.Contains("album",StringComparison.OrdinalIgnoreCase) && !table.Contains("gallery",StringComparison.OrdinalIgnoreCase))continue;
                                if(t.Name=="image" && view.Groups[2].Success)viewers[table]=site;
                                if(t.Name=="pimage" && !view.Groups[2].Success && table.Contains("thumb",StringComparison.OrdinalIgnoreCase))
                                    thumbnails.Add((table,site,script.Asset.Id));
                            }else if(t.Name.Length>0 && t.Data.Contains('=') && Value(t,"cond").Length==0 && calls.Count<200000)
                                calls.Add(new(t.Name,t,site));
                        }
                    }
                }
                var flags=slots.Where(p=>p.Value.Value.Length>0).ToLookup(p=>(p.Key.Table,p.Value.Value),p=>p.Value.Source);
                void Record(string name,string proof,bool thumb){
                    if(!images.Find(name,out var asset))return;
                    if(asset==null){layout.AmbiguousImages++;return;}
                    if(!layout.Images.TryGetValue(asset.Id,out var use))layout.Images[asset.Id]=use=new();
                    if(thumb){if(use.Thumbnail.Length==0)use.Thumbnail=proof;}
                    else if(use.Gallery.Length==0)use.Gallery=proof;
                }
                var confirmedViewScripts=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach(var call in calls){
                    token.ThrowIfCancellationRequested();
                    if(!rules.TryGetValue(call.Macro,out var rule) || rule==null || !viewers.TryGetValue(rule.Output,out var view))continue;
                    string name=Value(call.Tag,rule.Map.Arg);
                    if(rule.Map.Width<1 || rule.Map.Width>name.Length || name.Length>200 || !Regex.IsMatch(name,@"^[\w./-]+$"))continue;
                    var entries=flags[(rule.Map.Table,name[..rule.Map.Width])];
                    if(entries.Count()!=1)continue;
                    confirmedViewScripts.Add(view.File);
                    Record(name,$"{call.Source} · {call.Macro} 的字面图名；图鉴键 {entries.First()}；登记宏 {rule.Source}；显示 {view}",false);
                }
                foreach(var thumb in thumbnails.Where(t=>confirmedViewScripts.Contains(t.File)).DistinctBy(t=>t.Table))
                    foreach(var entry in slots.Where(p=>p.Key.Table==thumb.Table && p.Value.Value.Length>0))
                        Record(entry.Value.Value,$"图鉴缩略图表 {entry.Value.Source}；缩略图显示 {thumb.Source}",true);
            }
        }
    }
}
