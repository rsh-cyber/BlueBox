using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static partial class KagScript
{
    private const int MaxScript = 8 * 1024 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);
    private static readonly Regex Attribute = new("""(?:^|\s)([A-Za-z_]\w*)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s\]]+))""",RegexOptions.CultureInvariant);
    private static readonly Regex LegacyLabel = new(@"(?m)^[ \t]*\*[A-Za-z0-9_.-]+(?:\||[ \t]*\r?$)",RegexOptions.CultureInvariant);
    private static readonly Regex LegacyCommand = new(@"(?m)^[ \t]*[\[@](?:if|endif|jump|image|playse|link|return)(?:[ \t\]]|\r?$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private sealed record Token(string Name, string Data);
    private sealed record Script(AssetRecord Asset, string Body, string Encoding);

    internal static byte[] ReadVerified(string root, AssetRecord asset)
    {
        ProjectOrganizer.CheckPath(root, asset.RawPath);
        using var input = File.OpenRead(asset.RawPath);
        if (input.Length > MaxScript) throw new InvalidDataException("脚本超过读取上限。");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("脚本过大、来源异常或提取后已编辑。");
        return bytes;
    }

    internal static string Decode(byte[] bytes, out string format, bool mountedPatch=false, int maxBytes=MaxScript)
    {
        if(bytes.Length>maxBytes)throw new InvalidDataException("KAG 脚本超过读取上限。");
        string body;
        if(KirikiriTextStream.IsEncoded(bytes)){
            body=KirikiriTextStream.Decode(bytes,maxBytes,out int mode);
            format="TextStream "+mode;
        }else if(bytes.AsSpan().StartsWith(new byte[]{255,254})){format="UTF-16LE";body=Utf16.GetString(bytes,2,bytes.Length-2);}
        else if(bytes.AsSpan().StartsWith(new byte[]{254,255})){format="UTF-16BE";body=new UnicodeEncoding(true,false,true).GetString(bytes,2,bytes.Length-2);}
        else if(bytes.AsSpan().StartsWith(new byte[]{239,187,191})){format="UTF-8 BOM";body=Utf8.GetString(bytes,3,bytes.Length-3);}
        else{
            try{body=Utf8.GetString(bytes);format="UTF-8";}
            catch(DecoderFallbackException){
                try{body=DataJson.Japanese.GetString(bytes);format="CP932";}
                catch(DecoderFallbackException) when(mountedPatch){
                    body=DecodeMountedLegacy(bytes);
                    format="GBK（虚拟补丁）";
                }
            }
        }
        body=body.TrimEnd('\0');
        if(format.StartsWith("UTF-16",StringComparison.Ordinal) && body.Contains('\u007f')){
            int count=0;
            for(int i=0;i<body.Length;i++){
                if(body[i]!='\u007f')continue;
                if(++count>8 || i==0 || body[i-1]<'\u0080' || i+1>=body.Length ||
                    !(body[i+1]=='[' || char.IsPunctuation(body[i+1])))throw new InvalidDataException("脚本含未支持的控制记录。");
            }
            body=body.Replace("\u007f","");format+="（正文含 DEL，原件保留）";
        }
        if(body.Any(c=>char.IsControl(c)&&c is not ('\r' or '\n' or '\t')))throw new InvalidDataException("脚本含未支持的二进制记录。");
        return body;
    }

    private static string DecodeMountedLegacy(byte[] bytes){
        string? RoundTrip(int codePage){
            var encoding=Encoding.GetEncoding(codePage,EncoderFallback.ExceptionFallback,DecoderFallback.ExceptionFallback);
            try{
                string text=encoding.GetString(bytes);
                return encoding.GetBytes(text).AsSpan().SequenceEqual(bytes) &&
                    !text.Any(c=>c=='\uFFFD' || char.GetUnicodeCategory(c)==UnicodeCategory.PrivateUse)?text:null;
            }catch(ArgumentException){return null;}
        }
        var zh=RoundTrip(936);
        var big5=RoundTrip(950);
        if(zh==null || big5!=null && big5!=zh || !LegacyLabel.IsMatch(zh) || !LegacyCommand.IsMatch(zh))
            throw new InvalidDataException("虚拟补丁的旧式脚本编码或结构无法唯一核验。");
        return zh;
    }

    private static Token Command(string tag){
        tag=tag.Trim();int at=tag.IndexOfAny([' ','\t']);
        return at<0?new(tag.ToLowerInvariant(),""):new(tag[..at].ToLowerInvariant(),tag[(at+1)..]);
    }
    private static string Value(Token tag,string key){
        // KAG assigns tag attributes in order, so the last assignment wins.
        var value=Attribute.Matches(tag.Data).LastOrDefault(m=>m.Groups[1].Value.Equals(key,StringComparison.OrdinalIgnoreCase));
        if(value==null)return "";
        return value.Groups[2].Success?value.Groups[2].Value:value.Groups[3].Success?value.Groups[3].Value:value.Groups[4].Value;
    }
    private static IEnumerable<Token> Tokens(string line)
    {
        if(line.StartsWith('@')){yield return Command(line[1..]);yield break;}
        var text=new StringBuilder();
        for(int i=0;i<line.Length;i++){
            if(line[i]!='['){text.Append(line[i]);continue;}
            if(i+1<line.Length && line[i+1]=='['){text.Append('[');i++;continue;}
            if(text.Length>0){yield return new("",text.ToString());text.Clear();}
            int end=i+1;char quote='\0';
            for(;end<line.Length;end++){
                char c=line[end];
                if(quote!='\0'){if(c==quote)quote='\0';}
                else if(c is '"' or '\'')quote=c;
                else if(c==']')break;
            }
            if(end==line.Length){yield return new("invalid","");yield break;}
            yield return Command(line[(i+1)..end]);i=end;
        }
        if(text.Length>0)yield return new("",text.ToString());
    }

    private static string AudioCallKind(string storage, bool conditional)
    {
        if (conditional) return "conditional";
        if (storage.IndexOfAny(['&', '%', '*', '|', '[']) >= 0) return "dynamic";
        string path = "/" + storage.Replace('\\', '/');
        if (path.Contains("/voice/", StringComparison.OrdinalIgnoreCase)) return "static-voice";
        if (path.Contains("/se/", StringComparison.OrdinalIgnoreCase) || path.Contains("/sfx/", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("/effect/", StringComparison.OrdinalIgnoreCase)) return "effect";
        return "unclassified";
    }

    private sealed record AudioLocation(int Line, string Kind);
    private sealed class AudioCallAudit
    {
        public Dictionary<string, int> ByKind { get; } = [];
        public List<AudioLocation> Examples { get; } = [];
        public bool Truncated { get; private set; }
        internal void Record(int line, string kind)
        {
            ByKind[kind] = ByKind.GetValueOrDefault(kind) + 1;
            if (Examples.Count < 8) Examples.Add(new(line, kind));
            else Truncated = true;
        }
    }

    // Audit the tags before the binding filter. A dynamic playse may be an effect, and is never a binding.
    internal sealed class AudioCallReader
    {
        private string block = "";
        private int conditionalDepth;
        public int SkippedLongLines { get; private set; }

        internal void Read(ReadOnlySpan<char> source, string script, int number, Action<string, int, string> observe)
        {
            var line = source.Trim();
            if (line.IsEmpty || line[0] is ';' or '*' || line[0] != '@' && !line.Contains('[')) return;
            if (line.Length > 16384) { SkippedLongLines++; return; }
            if (line.IndexOf("playse", StringComparison.OrdinalIgnoreCase) < 0 &&
                line.IndexOf("script", StringComparison.OrdinalIgnoreCase) < 0 &&
                line.IndexOf("macro", StringComparison.OrdinalIgnoreCase) < 0 &&
                line.IndexOf("ignore", StringComparison.OrdinalIgnoreCase) < 0 &&
                line.IndexOf("if", StringComparison.OrdinalIgnoreCase) < 0) return;
            foreach (var tag in Tokens(line.ToString()))
            {
                if (block.Length > 0) { if (tag.Name == block) block = ""; continue; }
                if (tag.Name is "macro" or "iscript" or "ignore")
                {
                    block = tag.Name == "macro" ? "endmacro" : tag.Name == "iscript" ? "endscript" : "endignore";
                    continue;
                }
                if (tag.Name == "if") conditionalDepth++;
                if (tag.Name == "endif" && conditionalDepth > 0) conditionalDepth--;
                if (tag.Name != "playse") continue;
                observe(script, number, AudioCallKind(Value(tag, "storage"), conditionalDepth > 0 || Value(tag, "cond").Length > 0));
            }
        }
    }

    // Record a voice alias only if its readable macro body forwards a literal argument to playse.
    private static Dictionary<string,string> VoiceMacros(IEnumerable<Script> scripts)
    {
        var result=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var s in scripts){
            string macro="",argument="";int plays=0;bool insideCode=false;
            using var reader=new StringReader(s.Body);
            while(reader.ReadLine() is string raw){
                string line=raw.Trim();if(line.StartsWith(';')||line.StartsWith('*'))continue;
                foreach(var t in Tokens(line)){
                    if(t.Name is "iscript" or "ignore"){insideCode=true;continue;}
                    if(t.Name is "endscript" or "endignore"){insideCode=false;continue;}
                    if(insideCode)continue;
                    if(t.Name=="macro"){macro=Value(t,"name");argument="";plays=0;}
                    else if(macro.Length>0 && t.Name=="playse"){
                        string storage=Value(t,"storage");plays++;
                        if(Regex.IsMatch(storage,@"^%[A-Za-z_]\w*$") && Value(t,"cond").Length==0)argument=storage[1..];
                    }else if(t.Name=="endmacro"){
                        if(macro.Contains("voice",StringComparison.OrdinalIgnoreCase) || macro is "vo" or "cv"){
                            string found=plays==1?argument:"";
                            if(result.TryGetValue(macro,out var prior)&&prior!=found)found="";
                            result[macro]=found;
                        }
                        macro="";
                    }
                }
            }
        }
        return result;
    }
    private static string Key(string name)=>name.Replace('\\','/').TrimStart('/');
    private sealed class VoiceIndex(IEnumerable<AssetRecord> assets, string projectRoot, CancellationToken token)
    {
        private readonly ILookup<string,AssetRecord> names=assets.SelectMany(a=>{
            string n=Key(a.Name),stem=Path.ChangeExtension(n,null)!,leaf=Path.GetFileName(n);
            return new[]{n,stem,leaf,Path.GetFileNameWithoutExtension(leaf)}.Distinct(StringComparer.OrdinalIgnoreCase).Select(k=>(k,a));
        }).ToLookup(x=>x.k,x=>x.a,StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string,bool> verifiedAudio = new(StringComparer.OrdinalIgnoreCase);
        private readonly ScriptAudioProof playback = new(projectRoot, token);
        private readonly Dictionary<(string Storage, string? Entrance), AssetRecord[]> exact = [];

        private AssetRecord[] Exact(string storage, string? entrance)
        {
            var key = (Key(storage).ToUpperInvariant(), entrance?.ToUpperInvariant());
            if (!exact.TryGetValue(key, out var matches))
                exact[key] = matches = names[key.Item1].Where(a => KagNames.Equals(a.EntranceEngine, entrance)).ToArray();
            return matches;
        }

        public AssetRecord? Verified(string storage, string? entrance)
        {
            var matches = Exact(storage, entrance);
            if (matches.Length == 0 || matches.Any(a => !KagNames.Equals(a.Sha256, matches[0].Sha256) || !playback.IsVerified(a)))
                return null;
            return matches.MinBy(a => a.Id, StringComparer.Ordinal);
        }

        public bool SameTrack(string left, string right, string? entrance) => KagNames.Equals(Key(left), Key(right)) ||
            Verified(left, entrance) is { } a && Verified(right, entrance) == a;

        public void BindVerified(DialogueLine row, AssetRecord script, string storage, string operation, string evidence, int line, int? channel)
        {
            row.VoiceName = storage;
            row.VoiceEvidence = evidence;
            var matches = Exact(storage, script.EntranceEngine);
            if (Verified(storage, script.EntranceEngine) is not { } verified)
            {
                row.VoiceStatus = matches.Length > 1 ? "ambiguous-reference" : "missing-reference";
                return;
            }
            row.VoiceCall = new(script.Id, operation, storage, Line: line) { Channel = channel };
            row.VoicePaths = [verified.RawPath];
            row.IndexedVoiceEntries = matches.Select(match => match.Id).Order(StringComparer.Ordinal).ToList();
            row.VoiceStatus = matches.Length == 1 ? "script-path" : "script-equivalent-audio";
            row.VoiceEvidence += " · 已核验音轨 " + verified.Id;
        }

        public bool InVoiceBank(string reference){
            var found=names[Key(reference)].Take(2).ToArray();
            if(found.Length!=1)return false;
            var item=found[0];
            return Key(item.Name).Split('/').SkipLast(1).Contains("voice",StringComparer.OrdinalIgnoreCase) ||
                Regex.IsMatch(Path.GetFileNameWithoutExtension(item.Package),@"^(?:voice|vol[0-9]+voice)$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        }
        public void Bind(DialogueLine row,string reference,string root){
            row.VoiceName=reference;
            if(reference.IndexOfAny(['&','%','*','|'])>=0){row.VoiceStatus="dynamic-reference";return;}
            var matches=names[Key(reference)].ToArray();
            if(matches.Length==1 && SafeFiles.Within(matches[0].RawPath,root) && File.Exists(matches[0].RawPath)){
                row.VoicePaths=[matches[0].RawPath];row.VoiceStatus="script-filename";
            }else if(matches.Length>1){
                row.VoiceStatus="ambiguous-reference";
                // A shared filename cannot decide which patch wins. Identical, verified bytes can decide which sound plays.
                string hash=matches[0].Sha256;
                if(hash.Length!=64 || matches.Any(a=>!string.Equals(a.Sha256,hash,StringComparison.OrdinalIgnoreCase)))return;
                foreach(var a in matches){
                    if(!verifiedAudio.TryGetValue(a.RawPath,out bool valid)){
                        try{
                            ProjectOrganizer.CheckPath(root,a.RawPath);
                            valid=SafeFiles.Within(a.RawPath,root) && File.Exists(a.RawPath) && SafeFiles.HashFile(a.RawPath).Equals(hash,StringComparison.OrdinalIgnoreCase);
                        }catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException){valid=false;}
                        verifiedAudio[a.RawPath]=valid;
                    }
                    if(!valid)return;
                }
                row.VoicePaths=[matches.OrderBy(a=>a.Id,StringComparer.Ordinal).First().RawPath];
                row.IndexedVoiceEntries=matches.Select(a=>a.Id).Order(StringComparer.Ordinal).ToList();
                row.VoiceStatus="script-equivalent-audio";row.VoiceEvidence=$"{matches.Length} 个同名来源逐文件 SHA-256 相同";
            }else row.VoiceStatus="missing-reference";
        }
    }
    private static List<DialogueLine> Parse(Script script,Dictionary<string,string> macros,MacroLibrary library,VoiceIndex audio,
        string root,CancellationToken token, AudioCallAudit audioCalls, bool stageAudit = false)
    {
        var output=new List<DialogueLine>();
        using var input=new StringReader(script.Body);
        bool needsDialogueMarker=false;
        bool choice=false;
        int number=0,voiceLine=0,conditionalDepth=0;string block="",voice="",speaker="",evidence="";
        var adjacent = new AdjacentValues();
        var pageBookmarks = KagFlatPageAlignment.AdjacentBookmarks(script.Body, token);
        FlowOutcome? flow = null;
        Replay? replay = null;
        int flowLine = 0, replayLine = 0;
        bool replayConflict = false;
        string? entrance = script.Asset.EntranceEngine;
        void ClearFlow(bool clearAdjacent = true, bool preserveResets = false)
        {
            if (preserveResets) adjacent.PreserveResets();
            else if (clearAdjacent) adjacent.Values.Clear();
            flow = null;
            replay = null;
            replayConflict = false;
        }
        string? label=null;
        var seenLabels=new HashSet<string>(StringComparer.Ordinal);
        var repeatedLabels=new HashSet<string>(StringComparer.Ordinal);
        while(input.ReadLine() is string raw){
            number++;token.ThrowIfCancellationRequested();var line=raw.Trim();
            if(line.Length==0||line.StartsWith(';'))continue;
            if(block.Length==0 && line.StartsWith('*')){
                voice=speaker=evidence="";needsDialogueMarker=false;
                string name=line[1..].Split('|',2)[0].Trim();
                ClearFlow(preserveResets: pageBookmarks.Contains(name));
                label=name.Length is >0 and <=256 && !name.Any(c=>char.IsWhiteSpace(c) || char.IsControl(c) || "&%[]*".Contains(c))?name:null;
                if(label!=null && !seenLabels.Add(label))repeatedLabels.Add(label);
                continue;
            }
            var text=new StringBuilder();
            void Emit(){
                var message=text.ToString().Trim();text.Clear();
                if(message.Length==0 || (message=="\\" && line.EndsWith("]\\",StringComparison.Ordinal)))return;
                if(needsDialogueMarker && !message.StartsWith('「') && !message.StartsWith('『'))voice=speaker=evidence="";
                needsDialogueMarker=false;
                var row=new DialogueLine{Id=script.Asset.Id+"#"+number+"."+output.Count,TextId=output.Count,SourceScript=script.Asset.Id,SourceLine=number,
                    Kind=choice?"choice":"script-text",KagLabel=label,RawText=stageAudit?message:raw,Original=message,Speaker=speaker,VoiceStatus="no-direct-reference"};
                if (flow is { SpeakerSeen: true } && speaker.Length == 0)
                {
                    row.SpeakerBindingStatus = "unresolved";
                    if (flow.Speaker.Type == ValueType.String && flow.Speaker.Text.Trim() is { Length: > 0 and <= 128 } name)
                    {
                        row.Speaker = name;
                        row.SpeakerBindingStatus = "named";
                    }
                    else if (flow.Speaker.IsEmpty) row.SpeakerBindingStatus = "narrator";
                    row.SpeakerEvidence = $"KAG 姓名窗 · [{flow.Macro.Name}] 第 {flowLine} 行 · {flow.Macro.Site}";
                }
                if(voice.Length>0){row.VoiceCall=new(script.Asset.Id,"KAG voice",voice,Line:voiceLine);audio.Bind(row,voice,root);row.VoiceEvidence=row.VoiceEvidence is {Length:>0} proof?evidence+" · "+proof:evidence;}
                else ApplyFlowVoice(row);
                output.Add(row);voice=speaker=evidence="";
                ClearFlow(preserveResets: true);
            }
            void ApplyFlowVoice(DialogueLine row)
            {
                if (replayConflict || flow is { Sounds.Count: > 1 }) return;
                string? macroStorage = flow?.Sounds.Keys.SingleOrDefault();
                if (macroStorage != null && replay is { } witness && !audio.SameTrack(macroStorage, witness.Storage, entrance))
                    return;
                string? storage = replay?.Storage ?? (!((flow?.UnknownSound) ?? true) ? flow?.CertainSound : null);
                if (storage == null) return;
                string operation = replay?.Operation ?? flow!.Sounds[storage];
                string proof = macroStorage == null ? "" :
                    $"[{flow!.Macro.Name}] · {flow.Macro.Site} → {flow.Sounds[macroStorage]}";
                if (replay != null)
                    proof = (proof.Length == 0 ? "" : proof + " · ") + operation + " · 第 " + replayLine + " 行";
                audio.BindVerified(row, script.Asset, storage, "KAG " + operation, proof,
                    flow != null ? flowLine : replayLine, replay?.Channel);
            }
            foreach(var t in Tokens(line)){
                if(block.Length>0){if(t.Name==block)block="";continue;}
                if(t.Name is "macro" or "iscript" or "ignore"){
                    Emit();block=t.Name=="macro"?"endmacro":t.Name=="iscript"?"endscript":"endignore";speaker=voice=evidence="";ClearFlow();continue;
                }
                if(t.Name==""){text.Append(t.Data);continue;}
                if(t.Name=="r"){text.Append('\n');continue;}
                if(stageAudit && t.Name is "link" or "endlink"){
                    Emit();ClearFlow();choice=t.Name=="link";voice=speaker=evidence="";continue;
                }
                if(stageAudit && t.Name is "choice" or "select" or "button" && Value(t,"text") is {Length:>0} caption){
                    Emit();ClearFlow();voice=speaker=evidence="";choice=true;text.Append(caption);Emit();choice=false;continue;
                }
                if(t.Name==">>"){needsDialogueMarker=false;continue;}
                if(t.Name is "<<" or "p" or "pl" or "l" || library.PageEnd(t)!=null){Emit();ClearFlow(preserveResets: true);continue;}
                if(t.Name is "speaker" or "name"){Emit();ClearFlow();needsDialogueMarker=false;string n=Value(t,"name");speaker=n.StartsWith('&')||n.StartsWith('%')?"":n;continue;}
                if(macros.TryGetValue(t.Name,out var arg) && arg.Length>0 &&
                    (!library.Macros.TryGetValue(t.Name,out var active) || active!=null)){
                    Emit();ClearFlow();needsDialogueMarker=false;voiceLine=number;voice=Value(t,arg);evidence=$"KAG {t.Name}.{arg} → playse · 第 {number} 行";
                    if(Value(t,"cond").Length>0)voice="";continue;
                }
                if(t.Data.Contains("vo",StringComparison.OrdinalIgnoreCase) && Value(t,"vo") is {Length:>0} namedVoice &&
                    Regex.IsMatch(t.Name,@"^[\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}々ー]{1,24}$")){
                    Emit();ClearFlow();speaker=t.Name;needsDialogueMarker=true;
                    voiceLine=number;voice=Value(t,"cond").Length==0?namedVoice:"";
                    evidence=$"KAG 角色标签 {t.Name}.vo · 第 {number} 行";
                    continue;
                }
                if(t.Name=="playse" || stageAudit && t.Name=="voice"){
                    Emit();ClearFlow();needsDialogueMarker=false;string n=Value(t,"storage");voice="";
                    bool conditional = Value(t, "cond").Length > 0;
                    audioCalls.Record(number, AudioCallKind(n, conditional || conditionalDepth > 0));
                    if(!conditional && (Regex.IsMatch(Key(n),@"(?:^|/)voice/",RegexOptions.IgnoreCase) || audio.InVoiceBank(n)
                        || stageAudit && (t.Name=="voice" || n.StartsWith('&') || n.StartsWith('%')))){
                        voiceLine=number;voice=n;evidence=$"KAG playse · 第 {number} 行";
                    }
                    continue;
                }
                if (t.Name is "if" or "elsif" or "else" or "endif")
                {
                    if (t.Name == "if") conditionalDepth++;
                    if (t.Name == "endif" && conditionalDepth > 0) conditionalDepth--;
                    Emit();
                    adjacent.ReadBranch(t.Name);
                    ClearFlow(clearAdjacent: false);
                    speaker = voice = evidence = "";
                    needsDialogueMarker = false;
                    continue;
                }
                if (TryReplay(t, out var listening))
                {
                    Emit();
                    replayConflict |= replay is { } previous && !audio.SameTrack(previous.Storage, listening.Storage, entrance);
                    replay = listening;
                    replayLine = number;
                    continue;
                }
                if (t.Name == "eval" && !library.Macros.ContainsKey("eval"))
                {
                    Emit();
                    var values = adjacent.Values;
                    if (TryFlowAssignment(t, out var key, out var expression) && key.StartsWith("tf.", StringComparison.Ordinal))
                    {
                        ClearFlow(clearAdjacent: false);
                        if (values.Count >= 64) values.Clear();
                        values[key] = ExactArgs(t, "exp") ? FlowRead(expression, values) : default;
                        continue;
                    }
                    if (InvalidateWrites(Value(t, "exp"), values, scenario: true))
                    {
                        ClearFlow(clearAdjacent: false);
                        continue;
                    }
                }
                if (library.Macros.ContainsKey(t.Name))
                {
                    Emit();
                    var outcome = library.Analyze(t, adjacent.Values, storage => audio.Verified(storage, entrance) != null);
                    ClearFlow();
                    if (outcome != null)
                    {
                        adjacent.Update(outcome.Values);
                        if (outcome.HasCue) flow = outcome;
                        flowLine = number;
                        voice = speaker = evidence = "";
                        needsDialogueMarker = false;
                        continue;
                    }
                }
                bool displayLayout = t.Name is "hr" or "indent" or "endindent" && ExactArgs(t) && !library.Macros.ContainsKey(t.Name);
                if ((flow != null || replay != null) && displayLayout) continue;
                if(t.Name is "font" or "resetfont" or "ruby" or "style" or "resetstyle" or "nowait" or "endnowait")continue;
                Emit();ClearFlow(preserveResets: displayLayout || StructuralControls.Contains(t.Name) && !library.Macros.ContainsKey(t.Name));
                voice=speaker=evidence="";needsDialogueMarker=false;
            }
            Emit();
        }
        foreach(var row in output)if(row.KagLabel!=null && repeatedLabels.Contains(row.KagLabel))row.KagLabel=null;
        return output;
    }
    internal static void Run(ProjectSession project,TextParsingReport report,IProgress<WorkProgress>? progress,CancellationToken token)
    {
        report.Mode="KAG 静态显示语句、TextStream 与音频引用";
        var scripts=new List<Script>();int total=0;
        foreach(var a in project.Assets.Where(a=>a.Name.EndsWith(".ks",StringComparison.OrdinalIgnoreCase))){
            token.ThrowIfCancellationRequested();report.ScriptFiles++;
            try{
                byte[] bytes=ReadVerified(project.Root,a);
                var decoded=Decode(bytes,out var format,DeclaredPatchPackages.MountedPatchMember(a)!=null);
                if(decoded.Length>48*1024*1024-total)throw new InvalidDataException("本项目脚本文本超过分析预算。");
                scripts.Add(new(a,decoded,format));total+=decoded.Length;
            }catch(Exception e) when(e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException){report.FailedScripts++;report.Errors.Add(a.Id+"："+e.Message);}
        }
        var layout=new LayoutCollector(project);
        foreach(var script in scripts)layout.Inspect(script.Asset,script.Body,token);
        layout.InspectAlbums(scripts,token);
        project.Document.KagLayout=layout.Result;
        var audio=new VoiceIndex(project.Assets.Where(a=>a.Kind=="audio"),project.Root,token);
        var catalog=new MacroFlowCatalog(scripts,token);
        var libraries=new Dictionary<string,MacroLibrary>(KagNames);
        var lines=new List<DialogueLine>();
        foreach(var package in scripts.GroupBy(s=>s.Asset.Package,StringComparer.OrdinalIgnoreCase)){
            var macros=VoiceMacros(package);
            foreach(var script in package){
                var library=catalog.For(script);
                libraries.Add(script.Asset.Id,library);
                var audioCalls = new AudioCallAudit();
                var rows=Parse(script,macros,library,audio,project.Root,token,audioCalls);
                KagTextContent.Classify(script.Asset.Name,script.Body,rows);
                lines.AddRange(rows);report.ParsedScripts++;
                report.Scripts.Add(new{script.Asset.Id,script.Encoding,lines=rows.Count,roles=rows.GroupBy(l=>l.TextFolder).ToDictionary(g=>g.Key,g=>g.Count()),bindings=rows.Count(l=>l.VoicePaths.Count>0),audioCalls});
                progress?.Report(new(){Stage="解析 KAG 剧本",Message=script.Asset.Name,Current=report.ParsedScripts,Total=report.ScriptFiles});
            }
        }
        IndexVoiceCalls(scripts,lines,token);
        IndexDisplayPages(project,scripts,lines,token);
        PsbScenario.Append(project,report,lines,progress,token);
        Dependencies.Audit(project,scripts,lines,token);
        KirikiriSystemLanguageText.Append(project,report,lines,token);
        if(report.ParsedScripts>0){
            try{
                var structure=new StructuralSource(project,scripts.Select(s=>(s.Asset,s.Body)),token,
                    (id,tag)=>libraries[id].PageEnd(new(tag,"")), (id,tag)=>libraries[id].Macros.GetValueOrDefault(tag)?.Digest);
                ScenarioText.SaveParsed(project,lines,report,token,kagStructure:structure);
                PsbStoryMap.ReadRoutes(project,project.Lines);
                project.Document.KagTextRevision=ProjectTextService.KagRevision;
            }catch(IOException e){report.Errors.Add(e.Message);}
        }
        IndexSceneAudio(project,scripts,project.Lines,report,token);
        report.DisplayFragments=project.Lines.Count;report.VoiceBindings=project.Lines.Count(l=>l.VoicePaths.Count>0);
        project.Document.VoiceCandidateCount=project.Lines.Count(l=>l.VoiceCandidatePath.Length>0);
        report.UnresolvedReferences=lines.Count(l=>l.VoiceStatus is "dynamic-reference" or "missing-reference" or "ambiguous-reference" or "effect-candidate");
        report.State=report.DisplayFragments>0?"partial":"unavailable";project.Document.TextSupport=report.State;
        int indexed=project.Lines.Count(l=>l.IsStoryText && l.IndexedVoiceEntries.Count>0);
        int story=project.Lines.Count(l=>l.IsStoryText && !l.PatchOnly),auxiliary=project.Lines.Count(l=>!l.IsStoryText);
        project.Document.VoiceSupport=report.VoiceBindings>0 || indexed>0?"partial":"unavailable";
        bool hasPsb=project.Assets.Any(a=>a.Name.EndsWith(".scn",StringComparison.OrdinalIgnoreCase));
        project.Document.TextStatus=hasPsb?$"{story:N0} 段剧情文案，{indexed:N0} 段已匹配语音条目":$"{story:N0} 段 KAG 剧情文案";
        if(auxiliary>0)project.Document.TextStatus+=$"，另有 {auxiliary:N0} 段辅助文案";
        report.Pending=["各封包保留独立剧本来源。动态表达式、运行时宏及语言补丁的加载顺序需单独核对。"];
    }
}
