using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace BlueBox.Core;

public sealed record PatchReading(string Text,string Speaker,string Script,string Location,int Line,string Evidence,PsbTextReference? PsbReference=null)
{
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? NativeRawText { get; init; }
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public string? Language { get; init; }
}

internal static class ChinesePatchText
{
    internal const string YurisMountEvidence = "EVB 默认挂载 · ";
    private static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;
    private static readonly Regex Overlay=new(@"^(?:patch\d*(?:[_-].+)?|chs|cht|chinese(?:[_-]patch)?|cn|zh[_-](?:cn|tw|hans|hant)|(?:汉化|漢化|中文|简中|繁中|简体中文|繁體中文)(?:补丁|補丁)?[0-9]*)$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex PatchLocation=new(@"^(?:patch(?:es|[0-9]*(?:[_-].+)?)|(?:chs|cht|chinese|cn)[_-]?patch|[简繁中日英漢汉体體文化]*(?:补丁|補丁)[0-9]*)$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex EnglishWords=new(@"\b(?:the|you|what|where|have|that|this|would|your|with|should|there|why)\b",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly Regex Kana=new(@"[ぁ-ゖァ-ヺ]");
    private static readonly Regex Chinese=new(@"[这這们們吗嗎么麼说說从從过過还還让讓给給对對没沒应應]|\b(?:哈哈|嗯嗯)|(?:什么|什麼|一个|一個|可是|自己|怎么|怎麼|已经|已經|起来|起來|不是|那是|我的|你的|我们|我們|他的|她的|知道|可以|不能|但是|现在|現在)");
    private static readonly HashSet<string> ScriptRoots=new(StringComparer.OrdinalIgnoreCase)
        {"ProjectDir","scenario","script","scripts","scn","ja","jp","ja-JP","en","en-US","en-GB","english","zh","zh-CN","zh-TW","zh-Hans","zh-Hant","chs","cht"};
    private sealed class Script(AssetRecord asset,List<DialogueLine> rows)
    {
        internal AssetRecord Asset { get; }=asset;
        internal List<DialogueLine> Rows { get; }=rows;
        internal Dictionary<string,DialogueLine> Voices { get; }=UniqueVoices(rows);
        internal PatchDistributionProof? Declaration { get; set; }
        internal bool PatchHint=>Asset.IsLooseScenario || OverlayLayer!=null;
        internal string Key { get; }=LogicalPath(asset.Name);
        private readonly string? namedLayer=Layer(asset);
        internal string? OverlayLayer=>Declaration?.Package??namedLayer;
        internal bool HasParallelText { get; }=rows.Any(HasParallelTranslations);
    }
    internal static bool IsPatchSource(AssetRecord a)=>a.IsLooseScenario || Layer(a)!=null;
    private static bool Xp3Script(AssetRecord asset) => !asset.IsLooseScenario && asset.ParentResource == null &&
        asset.ArchiveLayout != Xp3Archive.VirtualBoxExternalLayout &&
        asset.Package.EndsWith(".xp3", StringComparison.OrdinalIgnoreCase) &&
        asset.Name.EndsWith(".ks", StringComparison.OrdinalIgnoreCase);
    private static bool FlatXp3Patch(AssetRecord asset) => Xp3Script(asset) && asset.Name.IndexOfAny(['/', '\\']) < 0 &&
        Path.GetFileName(asset.Package).StartsWith("patch", StringComparison.OrdinalIgnoreCase) &&
        PatchLocation.IsMatch(Path.GetFileNameWithoutExtension(asset.Package));
    private static string? Layer(AssetRecord a){
            // A virtual container uses its proved mount, independently of its physical name.
            if(a.ArchiveLayout==Xp3Archive.VirtualBoxExternalLayout)return null;
            string package=a.Package.Replace('\\','/');
            var folders=a.Name.Replace('\\','/').Split('/').SkipLast(1).ToArray();
            int directory=Array.FindIndex(folders,PatchLocation.IsMatch);
            if(directory>=0)return package+"/"+string.Join('/',folders.Take(directory+1));
            return PatchLocation.IsMatch(Path.GetFileNameWithoutExtension(package)) ||
                package.Split('/').SkipLast(1).Any(PatchLocation.IsMatch)?package:null;
    }

    private static string LogicalPath(string name){
        var parts=name.Replace('\\','/').Split('/',StringSplitOptions.RemoveEmptyEntries);
        int i=0;
        while(i<parts.Length-1){
            if(Names.Equals(parts[i],"scenario") && i+2<parts.Length && Names.Equals(parts[i+1],"main"))i+=2;
            else if(ScriptRoots.Contains(parts[i]) || Overlay.IsMatch(parts[i]) || PatchLocation.IsMatch(parts[i]))i++;
            else break;
        }
        return string.Join('/',parts.Skip(i));
    }

    private static bool HasParallelTranslations(DialogueLine line)=>line.ScriptVariants is {Count:>0} ||
        line.PatchReadings?.Any(EmbeddedMultilingualText.IsEmbeddedReading)==true;

    internal static bool IsExternalReading(PatchReading reading)=>!EmbeddedMultilingualText.IsEmbeddedReading(reading);

    internal static bool IsExternalPatchOnly(DialogueLine line)=>line.PatchOnly &&
        (line.PsbReference!=null || line.PatchReadings is not {Count:>0} || line.PatchReadings.Any(IsExternalReading));

    internal static bool LooksChinese(List<DialogueLine> rows)=>!rows.Any(HasParallelTranslations) &&
        LooksChinese(rows.Select(l=>l.Original));
    internal static bool LooksChinese(IEnumerable<string> text){
        int count=0,kana=0,zh=0;
        foreach(var line in text){
            if(string.IsNullOrWhiteSpace(line))continue;
            count++;
            if(Kana.IsMatch(line))kana++;
            else if(Chinese.IsMatch(line))zh++;
        }
        return zh>=3 && zh*5>=count && kana*5<count;
    }
    internal static bool Japanese(List<DialogueLine> rows)=>rows.Count>=3 && !rows.Any(HasParallelTranslations) &&
        rows.Count(r=>Kana.IsMatch(r.Original))*3>=rows.Count;

    private static bool English(Script s){
        var dirs=(s.Asset.Package+"/"+s.Asset.Name).Replace('\\','/').Split('/').SkipLast(1);
        if(!dirs.Any(k=>k.Equals("en",StringComparison.OrdinalIgnoreCase) || k.StartsWith("en-",StringComparison.OrdinalIgnoreCase) ||
            k.Equals("english",StringComparison.OrdinalIgnoreCase)) || s.HasParallelText)return false;
        int n=s.Rows.Count(l=>EnglishWords.IsMatch(l.Original) && !Kana.IsMatch(l.Original) && !Chinese.IsMatch(l.Original));
        return n>=3 && n*2>=s.Rows.Count;
    }

    private static bool VerifiedParallelOriginal(Script script)=>script.HasParallelText && script.Rows.Any(line=>
        EmbeddedMultilingualText.CanonicalLanguageBucket(line.OriginalLanguage) is "ja" or "en" &&
        line.PatchReadings?.Any(EmbeddedMultilingualText.IsEmbeddedReading)==true);

    private static bool SameText(Script a,Script b){
        if(a.Rows.Count!=b.Rows.Count)return false;
        return a.Rows.Zip(b.Rows).All(p=>p.First.SourceScope==p.Second.SourceScope && p.First.Kind==p.Second.Kind &&
            p.First.VoiceName==p.Second.VoiceName && p.First.Speaker==p.Second.Speaker && p.First.Original==p.Second.Original &&
            (p.First.ScriptVariants??[]).SequenceEqual(p.Second.ScriptVariants??[]) && p.First.PsbReference==p.Second.PsbReference);
    }

    internal sealed record Candidate(string Script,string Reason,string? Original=null,int? DisplayLines=null,int? SameRecordJapanese=null);
    internal sealed record YurisOverlay(string Script, string Package, int CodePage, string? Original,
        int? OriginalCodePage, string? PairEvidence, string? Failure, IReadOnlySet<int> UnchangedDisplayOffsets);
    internal sealed record Classification(int Paired,int Unpaired,string[] Patches,List<object> EquivalentScripts,List<string> Collapsed,
        List<Candidate> Candidates,List<PatchDistributionProof> Declarations,
        [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] List<KagStructuralAlignment.Interval>? KagIntervals=null);

    private static List<Script> ReadSources(ProjectSession project,List<DialogueLine> rows){
        var groups=rows.Where(l=>l.IsStoryText).ToLookup(l=>l.SourceScript,Names);
        var owners=new Dictionary<string,List<AssetRecord>>(Names);
        foreach(var asset in project.Assets){
            foreach(var key in new[]{asset.Id,asset.Name,asset.Package.Replace('\\','/'),asset.Package.Replace('\\','/')+"/"+asset.Name}.Distinct(Names)){
                if(!groups.Contains(key))continue;
                if(!owners.TryGetValue(key,out var list))owners[key]=list=[];
                list.Add(asset);
            }
        }
        var scripts=new List<Script>();
        foreach(var group in groups){
            if(!owners.TryGetValue(group.Key,out var list))continue;
            var exact=list.Where(a=>Names.Equals(a.Id,group.Key)).ToList();
            var matches=exact.Count>0?exact:list;
            if(matches.Count==1)scripts.Add(new(matches[0],group.ToList()));
        }
        return scripts;
    }

    internal static Classification Apply(ProjectSession project,List<DialogueLine> rows,TextParsingReport report,CancellationToken token,
        KagScript.StructuralSource? kagStructure=null,IReadOnlyList<YurisOverlay>? yuris=null){
        if (yuris != null) return ApplyYuris(rows, yuris, token);
        if (project.Document.Engine == UnityGame.Engine)
        {
            var sources = rows.SelectMany(line => line.PatchReadings ?? []).Select(reading => reading.Script).ToHashSet(Names);
            var packages = project.Assets.Where(asset => sources.Contains(asset.Id)).Select(asset => asset.Package)
                .Distinct(Names).ToArray();
            return new(rows.Count(line => !line.PatchOnly && line.HasPatchText),
                rows.Count(line => line.PatchOnly), packages, [], [], [], []);
        }
        using var matcher=new PatchSemanticMatcher(report.Semantic,report.Progress,report.EnableSemantic);
        var scripts=ReadSources(project,rows);
        var declarations=DeclaredPatchPackages.Find(project,scripts.Select(s=>s.Asset),token);
        foreach(var script in scripts)script.Declaration=declarations.GetValueOrDefault(script.Asset.Package);
        var kagAnchors=new KagPatchAnchors(project,token);
        var originals=scripts.Where(s=>Japanese(s.Rows) || English(s) || VerifiedParallelOriginal(s)).GroupBy(s=>s.Key,Names);
        var copiesBySource=new Dictionary<Script,List<Script>>();
        var baseScripts=new List<Script>();
        foreach(var group in originals){
            var byHash=new Dictionary<string,List<Script>>(Names);
            foreach(var source in group.OrderBy(s=>s.PatchHint)){
                string hash=source.Asset.Sha256;
                if(!byHash.TryGetValue(hash,out var known))byHash[hash]=known=[];
                var canonical=hash.Length==64?known.FirstOrDefault(s=>Names.Equals(s.Asset.EntranceEngine,source.Asset.EntranceEngine) && SameText(s,source)):null;
                if(canonical==null){baseScripts.Add(source);copiesBySource.Add(source,[]);known.Add(source);}
                else copiesBySource[canonical].Add(source);
            }
        }
        var byKey=baseScripts.ToLookup(s=>s.Key,Names);
        var byVoice=baseScripts.SelectMany(s=>s.Voices.Keys.Select(v=>(v,s))).ToLookup(p=>p.v,p=>p.s,Names);
        var removed=new HashSet<DialogueLine>();var matched=new List<Script>();var pairedSource=new Dictionary<Script,Script>();
        var knownPackages=new HashSet<string>(Names);var copies=new List<object>();var candidates=new List<Candidate>();
        var hiddenCopies=new HashSet<Script>();var localized=new HashSet<Script>();
        var translations=scripts.Where(s=>LooksChinese(s.Rows)).ToArray();
        var declaredKag=translations.Where(s=>s.Declaration!=null && s.Asset.Name.EndsWith(".ks",StringComparison.OrdinalIgnoreCase)).ToLookup(s=>s.Key,Names);
        var xp3Scripts=project.Assets.Where(Xp3Script).ToLookup(s=>Path.GetFileName(s.Name.Replace('\\','/')),Names);
        var baseById=baseScripts.ToLookup(s=>s.Asset.Id,Names);
        var kagIntervals=new List<KagStructuralAlignment.Interval>();
        foreach(var patch in translations.OrderByDescending(s=>byKey.Contains(s.Key))){
            token.ThrowIfCancellationRequested();
            // A paired edition requires distinct physical origins. Embedded multilingual slots stay with their parser.
            bool Separate(Script source)=>(patch.Declaration==null ||
                (source.Declaration==null && !Names.Equals(source.Asset.Package,patch.Asset.Package) &&
                 DeclaredPatchPackages.InDocumentScope(source.Asset.Package,patch.Declaration))) &&
                Names.Equals(source.Asset.EntranceEngine,patch.Asset.EntranceEngine) &&
                (!Names.Equals(source.Asset.Package,patch.Asset.Package) || source.PatchHint!=patch.PatchHint || !Names.Equals(source.Asset.Name,patch.Asset.Name));
            var direct=byKey[patch.Key].Where(Separate).ToArray();
            bool rootPatch=kagStructure!=null && project.Document.Engine=="Kirikiri / XP3" && FlatXp3Patch(patch.Asset);
            var physical=rootPatch
                ?xp3Scripts[patch.Asset.Name].Where(a=>Names.Equals(a.EntranceEngine,patch.Asset.EntranceEngine)).ToArray()
                :[];
            var originalsByLeaf=physical.Where(a=>!IsPatchSource(a)).Take(2).ToArray();
            if(rootPatch && patch.Declaration==null){
                var exact=direct.Where(s=>Names.Equals(s.Asset.Name,patch.Asset.Name)).ToArray();
                // Normalized script roots are also used by legacy projects that have no physical inventory.
                if(exact.Length>0 || originalsByLeaf.Length>1 || Path.IsPathFullyQualified(project.Document.SourceRoot))
                    direct=exact;
            }
            Script? source=direct.Length==1?direct[0]:null;
            bool flat=direct.Length==0 && rootPatch;
            if(flat){
                if(!kagStructure!.HasOriginalProvenance(patch.Asset))continue;
                localized.Add(patch);
                if(originalsByLeaf.Length==1 && physical.Count(FlatXp3Patch)==1 &&
                    baseById[originalsByLeaf[0].Id].SingleOrDefault() is {} candidate && Separate(candidate) &&
                    kagStructure.HasOriginalProvenance(candidate.Asset))
                    source=candidate;
                else{
                    string reason=originalsByLeaf.Length>1 || physical.Count(FlatXp3Patch)>1
                        ?"XP3 扁平空间有重名底本或多个补丁"
                        :"XP3 扁平空间没有可核验的同名底本";
                    candidates.Add(new(patch.Asset.Id,reason));
                    continue;
                }
            }
            if(source==null && direct.Length==0){
                var votes=new Dictionary<Script,List<DialogueLine>>();bool reused=false;
                foreach(var row in patch.Rows){
                    if(!patch.Voices.TryGetValue(row.VoiceName,out var verified) || verified!=row)continue;
                    var owners=byVoice[row.VoiceName].Where(o=>Names.Equals(o.Asset.EntranceEngine,patch.Asset.EntranceEngine)).Take(2).ToArray();
                    if(owners.Length>1)reused=true;
                    if(owners.Length!=1 || !Separate(owners[0]))continue;
                    var owner=owners[0];var original=owner.Voices[row.VoiceName];
                    if(original.Kind!=row.Kind)continue;
                    if(!votes.TryGetValue(owner,out var list))votes.Add(owner,list=[]);
                    list.Add(original);
                }
                var contenders=votes.Where(v=>v.Value.Count>=2).ToArray();
                if(contenders.Length==1 && votes.Count==1){
                    var winner=contenders[0];
                    var ordered=winner.Key.Rows.Where(winner.Value.ToHashSet().Contains);
                    if(ordered.SequenceEqual(winner.Value))source=winner.Key;
                }
                if(source==null && (votes.Count>0 || reused || patch.PatchHint))
                    candidates.Add(new(patch.Asset.Id,votes.Count>0 || reused?"跨路径配音线索不足、标识复用、次序冲突或涉及多个原脚本":"有中文补丁来源线索，尚未找到可核对的原文"));
            }
            if(source==null){
                if(direct.Length>1)candidates.Add(new(patch.Asset.Id,"同路径存在多个不同底本"));
                continue;
            }
            if(!patch.PatchHint){
                candidates.Add(new(patch.Asset.Id,"语言版本相符，补丁覆盖来源尚未证实",source.Asset.Id));
                continue;
            }
            var pairs=flat?kagAnchors.AlignFlat(source.Rows,patch.Rows,token):
                patch.Declaration!=null && (patch.Asset.Name.EndsWith(".ks",StringComparison.OrdinalIgnoreCase) || !IsPatchSource(patch.Asset))
                ? (Names.Equals(patch.Key,source.Key) && patch.Asset.Name.EndsWith(".ks",StringComparison.OrdinalIgnoreCase)
                    ? kagAnchors.Align(source.Rows,patch.Rows,patch.Declaration,token) : [])
                : Align(source,patch);
            var structural=kagStructure!=null && (flat || patch.Declaration!=null && Names.Equals(patch.Key,source.Key)) &&
                patch.Asset.Name.EndsWith(".ks",StringComparison.OrdinalIgnoreCase) && source.Asset.Name.EndsWith(".ks",StringComparison.OrdinalIgnoreCase)
                ?KagStructuralAlignment.Align(kagStructure,source.Asset,source.Rows,patch.Asset,patch.Rows,pairs,kagAnchors.HasDecodedAudio,
                    kagIntervals,declaredKag[patch.Key].Count(s=>Names.Equals(s.Asset.EntranceEngine,patch.Asset.EntranceEngine))>1,token)
                :[];
            if(flat && kagStructure!=null)
                KagScript.KagFlatPageAlignment.AddPairs(kagStructure,source.Asset,source.Rows,patch.Asset,patch.Rows,pairs,structural,kagAnchors.HasDecodedAudio,token);
            if((pairs.Count==0 && structural.Count==0) || (!flat && pairs.Count==1 && patch.Declaration==null && byVoice[pairs[0].Item1.VoiceName].Take(2).Count()!=1)){
                candidates.Add(new(patch.Asset.Id,"逐句锚点不足",source.Asset.Id));continue;
            }
            // An alias may be another name for a complete, already verified translation in the same package.
            var equivalent=matched.Where(m=>pairedSource[m]==source && Names.Equals(m.Asset.Package,patch.Asset.Package) && Names.Equals(m.OverlayLayer,patch.OverlayLayer) && m.Rows.Count==patch.Rows.Count &&
                m.Rows.All(removed.Contains) && m.Voices.Count>=2 && SameText(m,patch)).Take(2).ToArray();
            if(equivalent.Length==1){
                removed.UnionWith(patch.Rows);
                copies.Add(new{source=patch.Asset.Id,canonical=equivalent[0].Asset.Id,lines=patch.Rows.Count,proof="整场正文、角色和配音相同"});
                continue;
            }
            if(pairs.Count>0)matcher.Suggest(source.Rows,patch.Rows,pairs,token);
            pairs.AddRange(structural);
            foreach(var (original,translation,proof) in pairs){
                (original.PatchReadings??=[]).Add(Reading(translation,proof));
                removed.Add(translation);
            }
            matched.Add(patch);pairedSource[patch]=source;localized.Add(patch);knownPackages.Add(patch.Asset.Package);
            foreach(var duplicate in copiesBySource[source].Where(hiddenCopies.Add)){
                removed.UnionWith(duplicate.Rows);
                copies.Add(new{source=duplicate.Asset.Id,canonical=source.Asset.Id,lines=duplicate.Rows.Count,proof="原脚本 SHA-256 与完整解析记录相同"});
            }
        }
        // A documented patch can contain unvoiced or entirely new scenes. Keep their Chinese
        // text in the patch view, with no original until a native anchor has been verified.
        foreach(var script in scripts.Where(s=>s.Declaration!=null && LooksChinese(s.Rows) && !s.Rows.All(removed.Contains))){
            if(localized.Add(script) && !candidates.Any(c=>Names.Equals(c.Script,script.Asset.Id)))
                candidates.Add(new(script.Asset.Id,"发行资料确认汉化补丁，未取得可核验的同句锚点"));
        }
        var layers=matched.Select(s=>s.OverlayLayer).OfType<string>().ToHashSet(Names);
        foreach(var script in scripts.Where(s=>!localized.Contains(s) && !s.Rows.All(removed.Contains) &&
            s.OverlayLayer!=null && layers.Contains(s.OverlayLayer) && LooksChinese(s.Rows))){
            var alias=matched.Where(m=>Names.Equals(m.OverlayLayer,script.OverlayLayer) && Names.Equals(m.Asset.EntranceEngine,script.Asset.EntranceEngine) && m.Rows.Count==script.Rows.Count &&
                m.Rows.All(removed.Contains) && m.Voices.Count>=2 && SameText(m,script)).Take(2).ToArray();
            if(alias.Length==1){
                removed.UnionWith(script.Rows);
                copies.Add(new{source=script.Asset.Id,canonical=alias[0].Asset.Id,lines=script.Rows.Count,proof="整场正文、角色和配音相同"});
            }else if(matched.Any(s=>Names.Equals(s.OverlayLayer,script.OverlayLayer) && Names.Equals(s.Asset.EntranceEngine,script.Asset.EntranceEngine))){
                localized.Add(script);
                candidates.Add(new(script.Asset.Id,"属于已核验的汉化覆盖层，本脚本尚无可确认的对应原句"));
            }
        }
        // A loose PSB override takes precedence only when the original reader itself selected that layout.
        foreach(var group in scripts.Where(s=>project.Document.Engine=="Kirikiri / XP3" && s.Asset.Name.EndsWith(".scn",StringComparison.OrdinalIgnoreCase)).GroupBy(s=>PsbScenario.ScenarioPath(s.Asset),Names)){
            var items=group.ToArray();
            if(items.Length==2 && items.Count(s=>s.Asset.IsLooseScenario)==1 && items.All(s=>!s.HasParallelText) &&
                (items.All(s=>!LooksChinese(s.Rows)) || items.All(s=>LooksChinese(s.Rows))))
                removed.UnionWith(items.Single(s=>!s.Asset.IsLooseScenario).Rows);
        }
        foreach(var script in localized){
            foreach(var row in script.Rows.Where(l=>!removed.Contains(l))){
                row.PatchOnly=true;row.PatchReadings=[Reading(row,"尚未定位原句")];
            }
        }
        var referenced=scripts.Where(s=>s.Rows.Any(l=>l.PsbReference!=null)).ToDictionary(s=>s.Asset.Id,Names);
        for(int i=0;i<candidates.Count;i++){
            var item=candidates[i];
            if(!referenced.TryGetValue(item.Script,out var script))continue;
            candidates[i]=item with {DisplayLines=script.Rows.Count,SameRecordJapanese=script.Rows.Count(l=>l.PsbReference!=null),
                Reason=item.Reason+"。部分消息含已核验的同句日文检索或朗读字段，日版显示原稿待核对"};
        }
        rows.RemoveAll(removed.Contains);
        var native=rows.SelectMany(l=>l.PatchReadings??[]).Where(IsExternalReading).Select(x=>x.Script).ToHashSet(Names);
        foreach(var asset in project.Assets.Where(a=>native.Contains(a.Id)))knownPackages.Add(asset.Package);
        return new(rows.Count(l=>!l.PatchOnly && l.PatchReadings?.Any(IsExternalReading)==true),rows.Count(IsExternalPatchOnly),knownPackages.Order(Names).ToArray(),
            copies,scripts.Where(s=>s.Rows.All(l=>removed.Contains(l) || l.PatchOnly)).Select(s=>s.Asset.Id).ToList(),candidates,declarations.Values.OrderBy(p=>p.Package,Names).ToList(),
            kagIntervals.Count>0?kagIntervals:null);
    }
    private static Classification ApplyYuris(List<DialogueLine> rows, IReadOnlyList<YurisOverlay> overlays, CancellationToken token)
    {
        var byScript = rows.ToLookup(line => line.SourceScript, Names);
        var packages = new HashSet<string>(Names);
        var removed = new HashSet<DialogueLine>();
        var collapsed = new List<string>();
        var candidates = new List<Candidate>();
        int paired = 0, pending = 0;
        foreach (var overlay in overlays)
        {
            token.ThrowIfCancellationRequested();
            var allRows = byScript[overlay.Script].ToArray();
            var translation = allRows.Where(line => !overlay.UnchangedDisplayOffsets.Contains(line.ScriptOffset)).ToArray();
            removed.UnionWith(allRows.Where(line => overlay.UnchangedDisplayOffsets.Contains(line.ScriptOffset)));
            if (translation.Length == 0) continue;
            var display = translation.Select(YurisDisplay).ToArray();
            bool chinese = overlay.CodePage == 936 && (LooksChinese(display) ||
                display.Any(text => text.Any(ch => ch is >= '\u3400' and <= '\u9fff')) &&
                display.All(text => !Kana.IsMatch(text) && !text.Any(ch => ch is >= '\uff66' and <= '\uff9f')));
            if (!chinese)
            {
                removed.UnionWith(translation);
                candidates.Add(new(overlay.Script, "EVB 语种无严格 GBK 中文证据，已保留脚本原件", overlay.Original, translation.Length));
                continue;
            }

            packages.Add(overlay.Package);
            collapsed.Add(overlay.Script);
            var original = overlay.Original == null ? [] : byScript[overlay.Original].ToArray();
            if (overlay.PairEvidence is { } evidence && overlay.OriginalCodePage == 932 &&
                original.Length == allRows.Length && original.Zip(allRows).All(pair =>
                    pair.First.ScriptOffset == pair.Second.ScriptOffset && pair.First.SourceLine == pair.Second.SourceLine &&
                    DisplayControls(YurisDisplay(pair.First)).SequenceEqual(DisplayControls(YurisDisplay(pair.Second)))))
            {
                foreach (var (baseLine, patchLine) in original.Zip(allRows))
                {
                    token.ThrowIfCancellationRequested();
                    if (overlay.UnchangedDisplayOffsets.Contains(baseLine.ScriptOffset) || YurisDisplay(baseLine) == YurisDisplay(patchLine)) continue;
                    string readingEvidence = patchLine.Speaker.Length > 0 && patchLine.NativeSectionEvidence is { } speakerEvidence
                        ? evidence + " · " + speakerEvidence : evidence;
                    (baseLine.PatchReadings ??= []).Add(YurisReading(patchLine, readingEvidence));
                    paired++;
                }
                removed.UnionWith(translation);
                continue;
            }

            string reason = overlay.Failure ?? "原版编码证据、显示槽或换行控制不一致";
            candidates.Add(new(overlay.Script, reason, overlay.Original, translation.Length));
            foreach (var line in translation)
            {
                token.ThrowIfCancellationRequested();
                line.PatchOnly = true;
                line.PatchReadings = [YurisReading(line, "YSTB 严格 GBK · " + reason)];
                pending++;
            }
        }
        rows.RemoveAll(removed.Contains);
        return new(paired, pending, packages.Order(Names).ToArray(), [], collapsed, candidates, []);
    }
    private static string YurisDisplay(DialogueLine line) => line.RawText.Length > 0 ? line.RawText : line.Original;
    private static IEnumerable<char> DisplayControls(string text) => text.Where(ch => ch is '\r' or '\n' or '\t');
    private static PatchReading Reading(DialogueLine l,string proof)=>new(l.Original,l.Speaker,l.SourceScript,l.SourceScope,l.SourceLine,proof,l.PsbReference);
    private static PatchReading YurisReading(DialogueLine line, string proof) =>
        Reading(line, proof) with { NativeRawText = line.RawText.Length > 0 ? line.RawText : null };
    private static List<(DialogueLine,DialogueLine,string)> Align(Script source,Script patch){
        var result=new List<(DialogueLine,DialogueLine,string)>();
        var left=source.Voices;var right=patch.Voices;
        var anchors=left.Keys.Intersect(right.Keys,Names).Where(v=>left[v].Kind==right[v].Kind).ToArray();
        bool exact=Names.Equals(source.Key,patch.Key) && anchors.Length>=2 && source.Rows.Count==patch.Rows.Count && source.Rows[0].SourceScope.StartsWith("scenes[",StringComparison.Ordinal) &&
            source.Rows.Select(l=>l.SourceScope).Distinct().Count()==source.Rows.Count &&
            source.Rows.Zip(patch.Rows).All(p=>p.First.SourceScope==p.Second.SourceScope && p.First.Kind==p.Second.Kind && Names.Equals(p.First.VoiceName,p.Second.VoiceName));
        if(exact){
            for(int i=0;i<source.Rows.Count;i++)result.Add((source.Rows[i],patch.Rows[i],"PSB 场景与文本槽一致，整份脚本的角色类型及语音序列相符"));
        }else{
            foreach(string voice in anchors)result.Add((left[voice],right[voice],"同一脚本内唯一的配音标识"));
            // An unvoiced line bracketed by the same two adjacent verified cues in both versions.
            var positions=patch.Rows.Select((line,i)=>(line,i)).ToDictionary(x=>x.line,x=>x.i);
            var fixedLines=result.ToDictionary(p=>p.Item1,p=>positions[p.Item2]);
            for(int i=1;i+1<source.Rows.Count;i++){
                var row=source.Rows[i];
                if(row.VoiceName.Length>0 || !fixedLines.TryGetValue(source.Rows[i-1],out int start) ||
                    !fixedLines.TryGetValue(source.Rows[i+1],out int end) || end!=start+2)continue;
                var middle=patch.Rows[start+1];
                if(middle.VoiceName.Length==0 && row.Kind==middle.Kind &&
                    (row.Speaker.Length==0)==(middle.Speaker.Length==0))result.Add((row,middle,"两侧相邻的唯一配音锚点一致"));
            }
        }
        return result;
    }
    private static Dictionary<string,DialogueLine> UniqueVoices(List<DialogueLine> rows)=>rows.Where(l=>!string.IsNullOrEmpty(l.VoiceName) &&
        l.VoiceName.IndexOfAny(['&','%','*','|'])<0).GroupBy(l=>l.VoiceName,Names).Where(g=>g.Count()==1 && g.First().VoiceStatus is ("script-filename" or "script-path" or "script-equivalent-audio" or "indexed-reference" or "missing-reference")).ToDictionary(g=>g.Key,g=>g.First(),Names);
}
