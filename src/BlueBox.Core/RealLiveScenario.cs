using System.Text;
using System.Text.RegularExpressions;
using static BlueBox.Core.RealLiveBinary;
namespace BlueBox.Core;

internal static class RealLiveScenario
{
    // Latin-1 maps each byte to one char. All offsets in these patterns are byte offsets.
    const RegexOptions Opt=RegexOptions.Singleline | RegexOptions.CultureInvariant;
    static readonly Regex Voice=new(@"#\x01\x17(?:\x00|\x01|\x07|\x08|\x09)\x00[\x01\x02]\x00[\x00\x01]\(\$\xFF(?<id>.{4})(?:,?\$\xFF.{4})?\)",Opt);
    static readonly Regex Wrapper=new(@"#\x00\x01\x12\x00\x02\x00\x00\(\$\xFF\x80\x25\x00\x00,?\$\xFF\x00\x00\x00\x00,?a\x00\$\xFF(?<id>.{4}),?a\x00\$\xFF.{4}\)",Opt);
    static readonly Regex Graphic=new(@"#\x01\x0A\x00\x00\x02\x00\x00\(\$\x12\[\$\xFF(?<slot>.{4})\],?""?(?<name>[a-zA-Z0-9_]+)""?\)",Opt);
    static readonly Regex Far=new(@"#\x00\x01(?<op>[\x0b\x0c\x12])\x00.{3}\(\$\xFF(?<target>.{4})",Opt);
    static readonly Regex KineticFar=new(@"#\x00\x05(?<op>[\x0b\x0c\x12])\x00.{3}\(\$\xFF(?<target>.{4})",Opt);
    const string Pause="#\x00\x03\x11\x00\x00\x00\x00";
    internal static void Graphics(byte[] b,Dictionary<string,int> roles)
    {
        foreach(Match match in Graphic.Matches(Encoding.Latin1.GetString(b))){
            string name=match.Groups["name"].Value;int slot=I(b,match.Groups["slot"].Index);
            int role=slot==1000?1:slot is >=1001 and <=1003?2:0;
            if(role!=0)roles[name]=roles.GetValueOrDefault(name)|role;
        }
    }
    // A name-only display may be followed by a string assignment and a second display.
    // Transfer the speaker/reference only if the literal is repeated verbatim at that marker.
    static int RepeatedDisplay(byte[] code,int at,byte[] markers){
        ReadOnlySpan<byte> op=[35,1,10,0,0,2,0,0,40,36,18,91,36,255];
        if(!code.AsSpan(at).StartsWith(op) || at+20>code.Length ||
           code[at+18]!=93 || code[at+19]!=44)return -1;
        int literal=at+20, limit=Math.Min(code.Length-5,literal+8192);
        for(int pos=literal;pos<limit;pos++){
            if(code[pos]!=41 || code[pos+1]!=44 || code[pos+2]!=64)continue;
            int length=pos-literal,marker=U(code,pos+3),body=pos+5;
            if(length==0 || length>code.Length-body || marker>=markers.Length/4 || I(markers,4*marker) is <0 or >=1000000)return -1;
            return code.AsSpan(literal,length).SequenceEqual(code.AsSpan(body,length))?pos+2:-1;
        }
        return -1;
    }
    static void WriteNwkCoverage(ProjectSession session,List<DialogueLine> lines){
        var references=lines.SelectMany(l=>l.VoicePaths.Select(p=>(Path:p,Line:l))).ToLookup(r=>r.Path,StringComparer.OrdinalIgnoreCase);
        var entries=session.Assets.Where(a=>a.State=="NWK 音轨已转 WAV").OrderBy(a=>a.Package).ThenBy(a=>a.Name)
            .Select(a=>new{a.Package,a.Name,a.ArchiveIndex,a.Offset,a.Sha256,
                status=references.Contains(a.RawPath)?"脚本直接引用":"待验证",
                lines=references[a.RawPath].Select(r=>new{r.Line.SourceScript,r.Line.ScriptOffset,r.Line.SourceLine,r.Line.VoiceEvidence}).ToList()}).ToList();
        DataJson.Save(Path.Combine(session.Root,"诊断","NWK逐轨对应.json"),new{
            scope="基础 PAK 脚本。按包号、槽号和显示位置核验。同一音轨可以被多个场景引用。",
            tracks=entries.Count,verifiedTracks=entries.Count(e=>e.lines.Count>0),pendingTracks=entries.Count(e=>e.lines.Count==0),entries});
    }
    internal static void Run(ProjectSession session,TextParsingReport report,CancellationToken token)
    {
        bool kinetic=session.Document.Engine==KineticArchive.Engine;
        bool External(AssetRecord a)=>Regex.IsMatch(a.Package,@"^SEEN[0-9]{4}\.TXT$",RegexOptions.IgnoreCase);
        int SceneId(AssetRecord a)=>int.Parse(a.Name.Substring(4,4));
        var scripts=session.Assets.Where(a=>a.Kind=="script" && (kinetic ? a.State=="Kinetic 基础场景字节码" : a.Package.Equals("SEEN.TXT",StringComparison.OrdinalIgnoreCase)||External(a)) && a.Name.EndsWith(".rlbc"))
            .OrderBy(a=>a.Package,StringComparer.OrdinalIgnoreCase).ThenBy(SceneId).ToList();
        if(!kinetic)scripts=scripts.GroupBy(SceneId).Select(g=>g.OrderByDescending(External).First()).OrderBy(SceneId).ToList();
        var marks=session.Assets.Where(a=>a.Name.EndsWith(".kidoku")).ToDictionary(a=>a.Package+"/"+a.Name,StringComparer.OrdinalIgnoreCase);
        var audio=session.Assets.Where(a=>a.Kind=="audio" && a.Category=="语音" && (!kinetic || a.State=="NWK 音轨已转 WAV")).ToLookup(a=>a.Name,StringComparer.OrdinalIgnoreCase);
        var checkedAudio=new Dictionary<string,bool>(StringComparer.OrdinalIgnoreCase);
        bool Verified(AssetRecord a)=>SafeFiles.Within(a.RawPath,session.Root) && File.Exists(a.RawPath) && SafeFiles.HashFile(a.RawPath).Equals(a.Sha256,StringComparison.OrdinalIgnoreCase);
        bool wrapper=!kinetic && scripts.Any(a=>a.Name=="SEEN9600.rlbc" && a.Sha256.Equals("ebec7a24faa512f960f09be0c5fb42ae5fecf765111e40acdd1ffec398518bb3",StringComparison.OrdinalIgnoreCase));
        report.Mode="RealLive 已读标记、显示文本、直接播放及已核实公共场景";
        if(kinetic)report.Mode="Kinetic 基础 PAK / SEEN 已读标记、显示串与 NWK 直接播放引用";
        var lines=new List<DialogueLine>();var graph=new List<object>();
        var unresolved=new List<object>();
        var anchors=new List<KineticNavigation.Anchor>();
        var allIDs=scripts.Select(SceneId).ToHashSet();
        var names=new Dictionary<string,string>();
        var ini=kinetic?session.Assets.FirstOrDefault(a=>a.State=="Kinetic-配置" && Verified(a)):session.Assets.FirstOrDefault(a=>a.Package.Equals("gameexe.ini",StringComparison.OrdinalIgnoreCase));
        if(ini!=null){
            foreach(Match m in Regex.Matches(File.ReadAllText(ini.RawPath,DataJson.Japanese),@"(?im)^#NAME\.([A-Z])\s*=\s*""([^""]+)"""))
                names[m.Groups[1].Value]=m.Groups[2].Value;
        }
        int pauses=0,unread=0,unbound=0;report.ScriptFiles=scripts.Count;
        foreach(var asset in scripts){
            token.ThrowIfCancellationRequested();
            if(kinetic && (!Verified(asset) || !marks.TryGetValue(asset.Package+"/"+Path.ChangeExtension(asset.Name,".kidoku"),out var paired) || !Verified(paired)))throw new IOException("Kinetic 场景文件或已读表与提取记录不符："+asset.Name);
            var b=File.ReadAllBytes(asset.RawPath);string raw=Encoding.Latin1.GetString(b);
            var table=marks.TryGetValue(asset.Package+"/"+Path.ChangeExtension(asset.Name,".kidoku"),out var markerAsset)?File.ReadAllBytes(markerAsset.RawPath):Array.Empty<byte>();
            int jp=raw.Split("\x81\x79").Length-1,cn=raw.Split("\xA1\xBE").Length-1;
            int page=cn>jp && (cn>=2 || wrapper)?936:jp>0?932:wrapper?936:932;
            var encoding=Encoding.GetEncoding(page,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
            var refs=new Dictionary<int,(int Voice,int At,string Type)>();
            void Collect(Regex regex,string type){
                foreach(Match m in regex.Matches(raw)){
                    int end=m.Index+m.Length;
                    while(end+3<=b.Length && b[end]==10)end+=3;
                    refs[end]=(I(b,m.Groups["id"].Index),m.Index,type);
                }
            }
            Collect(Voice,"koePlay");if(wrapper)Collect(Wrapper,"SEEN9600 入口0 → koePlay");
            string scriptName=kinetic && scripts.Count(a=>a.Name==asset.Name)>1?asset.Package.Replace('\\','/')+"/"+asset.Name:asset.Name;
            foreach(Match m in (kinetic?KineticFar:Far).Matches(raw)){
                int target=I(b,m.Groups["target"].Index);
                int end=m.Index+m.Length;
                int? entryPoint=kinetic && end<b.Length && b[end]==41 ? 0 :
                    kinetic && end+7<=b.Length && b[end]==36 && b[end+1]==255 && b[end+6]==41 ? I(b,end+2) : null;
                if(allIDs.Contains(target))graph.Add(new{script=scriptName,from=SceneId(asset),at=m.Index,to=target,entryPoint,opcode=(int)m.Groups["op"].Value[0]});
            }
            var boundOffsets=new HashSet<int>();
            var repeatedSpeakers=new Dictionary<int,string>();
            var sceneAnchors=kinetic?KineticNavigation.Read(scriptName,b,table):[];
            anchors.AddRange(sceneAnchors);
            int previousEnd=-1;
            int first=lines.Count,pauseCount=0,consumed=0,used=0;
            for(int off=0;off+4<b.Length;off++){
                if(b[off]!=(byte)'@')continue;
                int marker=U(b,off+1);
                if(marker>=table.Length/4 || I(table,4*marker) is <0 or >=1000000)continue;
                int pos=off+3,start=pos;bool high=false,quoted=false;
                var bytes=new List<byte>();
                while(pos<b.Length && pos-start<8192){
                    byte c=b[pos];
                    if(c==34){quoted=!quoted;pos++;continue;}
                    if(c>=128){
                        int width=page==932 && c is >=0xa1 and <=0xdf?1:2;
                        if(pos+width>b.Length)break;
                        high=true;bytes.Add(c);if(width==2)bytes.Add(b[pos+1]);pos+=width;continue;
                    }
                    if(c<32 || (!quoted && c is (byte)'#' or (byte)'$' or (byte)'@' or (byte)'!' or (byte)')' or (byte)'('))break;
                    bytes.Add(c);pos++;
                }
                if(pos==start || bytes.Count==0 || quoted || pos>=b.Length || (!high && !raw.AsSpan(pos).StartsWith(Pause)))continue;
                if(b[pos] is not (35 or 10))continue;
                string text;
                try{text=encoding.GetString(bytes.ToArray()).Trim();}catch(DecoderFallbackException){continue;}
                if(text.Length==0 || text.Any(char.IsControl))continue;
                string speaker="";string original=text;
                if(text.StartsWith('【') && text.IndexOf('】') is int cut && cut>1 && cut<65){
                    speaker=text[1..cut];original=text[(cut+1)..];
                    string key=speaker.Normalize(NormalizationForm.FormKC);
                    if(key.Length==2 && key[0]=='*' && names.TryGetValue(key[1..],out var resolved))speaker=resolved;
                }
                if(kinetic && speaker.Length>0 && original.Length==0){
                    int next=RepeatedDisplay(b,pos,table);
                    if(next>=0){
                        repeatedSpeakers[next]=speaker;
                        if(refs.Remove(off,out var namedPlay))refs[next]=(namedPlay.Voice,namedPlay.At,namedPlay.Type+$"，姓名标记 0x{off:X}，赋值串与显示串逐字节一致");
                    }
                    continue;
                }
                if(kinetic && repeatedSpeakers.TryGetValue(off,out var priorSpeaker))speaker=priorSpeaker;
                int line=I(table,4*marker);
                var row=new DialogueLine{Id=$"{scriptName}@{off:X}",SourceScript=scriptName,SourceScope="主脚本",ScriptOffset=off,
                    SourceLine=line,TextId=lines.Count+1,RawText=text,Speaker=speaker,Original=original,Kind=speaker.Length==0?"narration":"dialogue",VoiceStatus="no-direct-reference"};
                if(refs.TryGetValue(off,out var play) && play.Voice>=0){
                    boundOffsets.Add(off);used++;string track=$"z{play.Voice/100000:D4}#{play.Voice%100000:D5}.ogg";
                    if(kinetic)track=Path.ChangeExtension(track,".wav");
                    row.VoiceCall=new(asset.Id,play.Type,track,play.At);row.VoiceName=track;row.VoiceEvidence=$"{play.Type} @0x{play.At:X}，常量 {play.Voice}";
                    var hits=audio[track].Take(2).ToList();
                    if(kinetic && hits.Count==1 && !checkedAudio.ContainsKey(hits[0].RawPath))checkedAudio[hits[0].RawPath]=Verified(hits[0]);
                    if(hits.Count==1 && (!kinetic || checkedAudio[hits[0].RawPath])){row.VoicePaths=[hits[0].RawPath];row.VoiceStatus="script-path";
                        if(kinetic)row.VoiceEvidence+=$"，显示 0x{off:X} → {hits[0].Package} / {hits[0].OriginalName}";}
                    else row.VoiceStatus=hits.Count<=1?"missing-reference":"ambiguous-reference";
                }
                bool endsAtPause=raw.AsSpan(pos).StartsWith(Pause);
                row.SourceScope=(kinetic?"基础 PAK 剧本":External(asset)?"同目录覆盖脚本":"主脚本")+(endsAtPause?" · 直接分页":" · 显示片段");
                if(kinetic && sceneAnchors.LastOrDefault(a=>a.TargetOffset<=off) is {} chapter)row.SourceScope+=" · "+chapter.Title;
                if(kinetic && lines.Count>first && row.Speaker.Length==0 && row.VoiceName.Length==0 &&
                    KineticNavigation.DisplayContinuation(b,previousEnd,off,out bool newLine)){
                    var previous=lines[^1];string separator=newLine?"\n":"";
                    previous.Original+=separator+row.Original;previous.RawText+=separator+row.RawText;
                }else lines.Add(row);
                previousEnd=pos;
                if(endsAtPause)consumed++;
                off=pos-1;
            }
            if(kinetic && lines.Count-first>=8 && lines.Skip(first).All(l=>l.Original=="あいうえお" && l.VoiceName.Length==0))
                foreach(var kana in lines.Skip(first)){kana.Kind="test-text";kana.SourceScope="重复假名显示测试";}
            for(int i=0;(i=raw.IndexOf(Pause,i,StringComparison.Ordinal))>=0;i+=8)pauseCount++;
            foreach(var item in refs.Where(kv=>!boundOffsets.Contains(kv.Key)))
                unresolved.Add(new{scene=asset.Name,offset=item.Value.At,voice=item.Value.Voice,evidence=item.Value.Type,
                    reason=item.Key<b.Length && b[item.Key]=='@'?"相邻标记后的显示表达式未还原":"播放与下一条文本之间有控制指令，未跨分支配对"});
            pauses+=pauseCount;unread+=Math.Max(0,pauseCount-consumed);unbound+=refs.Count-used;
            report.ParsedScripts++;report.Scripts.Add(new{asset.Name,asset.Package,asset.Sha256,codePage=page,lines=lines.Count-first,displayPauses=pauseCount,
                adjacentPauses=consumed,voiceCommands=refs.Count,boundCommands=used});
        }
        ScenarioText.SaveParsed(session,lines,report,token);
        if(kinetic){
            WriteNwkCoverage(session,lines);
            KineticOverlayVoices.Audit(session,token);
            DataJson.Save(Path.Combine(session.Root,"诊断","Kinetic章节入口.json"),anchors);
        }report.DisplayFragments=lines.Count;report.VoiceBindings=lines.Count(l=>l.VoicePaths.Count==1);
        report.UnresolvedReferences=lines.Count(l=>l.VoiceStatus is "missing-reference" or "ambiguous-reference");
        report.State=lines.Count>0?"partial":"unavailable";report.Pending=[$"分页指令 {pauses} 个，其中 {unread} 个未直接跟在可识别的文本后。{unbound} 个静态语音调用未直接绑定。",
            "按场景内字节偏移排列。选择分支、动态跳转和程序生成的文案另计。"];
        if(kinetic){
            report.Pending[0]=$"直接播放与显示的绑定有 {unbound} 处待复核。章节菜单中有 {anchors.Count} 个选项已核至脚本入口。";
        }
        if(kinetic && report.UnresolvedReferences>0)report.Pending.Add($"{report.UnresolvedReferences} 条直接音轨引用缺少唯一、可复核的文件。");
        if(kinetic)report.Pending.Add("基础 PAK 与程序内本地化覆盖分别核验。未找到直接播放指令的 NWK 音轨按轨标为待验证。");
        session.Document.TextSupport=report.State;session.Document.VoiceSupport=report.VoiceBindings>0?"partial":"unavailable";
        session.Document.TextStatus=$"{scripts.Count} 个主场景，{lines.Count:N0} 条静态文本";
        DataJson.Save(Path.Combine(session.Root,"诊断","未绑定语音指令.json"),unresolved);
        var entry=ini==null?"":Regex.Match(File.ReadAllText(ini.RawPath,DataJson.Japanese),@"(?im)^#SEEN_START\s*=\s*(\d+)").Groups[1].Value;
        DataJson.Save(Path.Combine(session.Root,"诊断","场景静态调用.json"),new{entry,edges=graph,order="场景内字节偏移；跨场景为静态跳转或调用，动态目标未展开"});
    }
}