using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlueBox.Core;

internal static class NnnScenario
{
    private const uint Message=0x22220001,LinePrint=0x22220002,Append=0x22220003,Selection=0x22220006;
    private const uint Voice=0x33330008,StartMessage=0x3333001b;
    private const int MaskSize=65536,TableSize=MaskSize*2;
    private const string MapFile="SystemNNN字表证据.json";
    private static readonly byte[] AsciiTable=Enumerable.Range(0,128).SelectMany(n=>new byte[]{(byte)n,0}).ToArray();
    private static readonly Regex EnglishWords=new(@"\b(?:the|you|what|where|have|that|this|would|your|with|should|there|why)\b",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private sealed record GlyphProof(byte[] Mask,byte[] Table,string MaskPath,string MaskSha256,
        string LibraryPath,string LibrarySha256,string TableSha256);

    internal static bool HasHeader(ReadOnlySpan<byte> data)=>data.Length>=32 &&
        (data.StartsWith(new byte[]{32,0,0,0,1,0,102,102,1,0,85,85}) ||
         data.StartsWith(new byte[]{223,255,255,255,254,255,153,153,254,255,170,170}));

    internal static void ExportGlyphMap(ProjectSession project,CancellationToken token)
    {
        if(ReadGlyphProof(project,token) is {} proof)SaveGlyphProof(project,proof);
    }

    private static string Fingerprint(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    private static void RequireUnchanged(ProjectDocument document,string path,string hash)
    {
        if(document.SourceFingerprints.TryGetValue(path,out var recorded) &&
            !hash.Equals(recorded,StringComparison.OrdinalIgnoreCase))
            throw new IOException("MAI 字表来源已变化，不能沿用旧项目："+Path.GetFileName(path));
    }

    private static void SaveGlyphProof(ProjectSession project,GlyphProof proof)
    {
        var fingerprints=new Dictionary<string,string>(project.Document.SourceFingerprints,StringComparer.OrdinalIgnoreCase)
        {
            [proof.MaskPath]=proof.MaskSha256,
            [proof.LibraryPath]=proof.LibrarySha256
        };
        DataJson.Save(Path.Combine(project.Root,"诊断",MapFile),proof);
        project.Document.SourceFingerprints=fingerprints;
        project.Document.NnnGlyphProofHash=Fingerprint(JsonSerializer.SerializeToUtf8Bytes(proof,DataJson.Options));
    }

    private static GlyphProof? ReadGlyphProof(ProjectSession project,CancellationToken token)
    {
        string game=project.Document.SourceRoot;
        if(!Path.IsPathFullyQualified(game))return null;
        string flags=Path.Combine(game,"mai","word.mai"),lib=Path.Combine(game,"mai.dll");
        byte[] mask,data;
        try
        {
            if(!File.Exists(flags)||!File.Exists(lib) ||
                (File.GetAttributes(flags)|File.GetAttributes(lib)|File.GetAttributes(Path.GetDirectoryName(flags)!)).HasFlag(FileAttributes.ReparsePoint))
                return null;
            if(new FileInfo(flags).Length!=MaskSize || new FileInfo(lib).Length is <TableSize or >32*1024*1024)return null;
            mask=File.ReadAllBytes(flags);data=File.ReadAllBytes(lib);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return null;}
        token.ThrowIfCancellationRequested();
        string maskSha=Fingerprint(mask),libSha=Fingerprint(data);
        RequireUnchanged(project.Document,flags,maskSha);
        RequireUnchanged(project.Document,lib,libSha);
        if(!ValidMask(mask))return null;
        GlyphProof? proof=null;
        for(int offset=0;offset<=data.Length-TableSize;)
        {
            token.ThrowIfCancellationRequested();
            int found=data.AsSpan(offset).IndexOf(AsciiTable);
            if(found<0)break;
            int start=offset+found;
            offset=start+1;
            if(data.Length-start<TableSize)break;
            var table=data.AsSpan(start,TableSize);
            if(BuildGlyphMap(mask,table,token)==null)continue;
            if(proof!=null && !table.SequenceEqual(proof.Table))return null;
            proof??=new(mask,table.ToArray(),flags,maskSha,lib,libSha,Fingerprint(table));
        }
        return proof;
    }

    private static bool ValidMask(byte[] mask)=>mask.Length==MaskSize && !mask.Any(x=>x>1);
    private static bool IsLead(int value)=>value is >=0x81 and <=0x9f or >=0xe0 and <=0xfc;
    private static bool IsTrail(int value)=>value is >=0x40 and <=0xfc and not 0x7f;
    private static bool IsCode(int code)=>code is >=0xa1 and <=0xdf or 0x80 or 0xa0 or 0xfd or 0xfe or 0xff ||
        (IsLead(code>>8) && IsTrail(code&255));

    // The Windows CP932 table defines these duplicate codes. The .NET
    // strict decoder only accepts the canonical code for these characters.
    private static int Cp932AlternateGlyph(int code)=>code switch
    {
        >=0xfa4a and <=0xfa53=>0x2160+code-0xfa4a,
        0xfa54=>0xffe2,0xfa58=>0x3231,0xfa59=>0x2116,0xfa5a=>0x2121,0xfa5b=>0x2235,
        0x8790=>0x2252,0x8791=>0x2261,0x8792=>0x222b,0x8795=>0x221a,
        0x8796=>0x22a5,0x8797=>0x2220,0x879b=>0x2229,0x879c=>0x222a,
        _=>-1
    };

    private static Dictionary<int,int>? BuildGlyphMap(byte[] mask,ReadOnlySpan<byte> table,CancellationToken token)
    {
        if(!ValidMask(mask) || table.Length!=TableSize || !table.StartsWith(AsciiTable))return null;
        var map=new Dictionary<int,int>();
        var unused=new List<int>();
        Span<byte> encoded=stackalloc byte[2];
        Span<char> decoded=stackalloc char[2];
        int nativeCodes=0;
        for(int ch=128;ch<MaskSize;ch++)
        {
            if((ch&4095)==0)token.ThrowIfCancellationRequested();
            int code=BinaryPrimitives.ReadUInt16LittleEndian(table[(ch*2)..]);
            if(code!=0x3f && !IsCode(code))return null;
            bool active=mask[ch]!=0;
            if(active && (char.IsControl((char)ch) || char.IsSurrogate((char)ch) || ch is 0xfffe or 0xffff))return null;
            if(code==0x3f){if(active)unused.Add(ch);continue;}
            int width=code>255?2:1;
            if(width==2)encoded[0]=(byte)(code>>8);
            encoded[width-1]=(byte)code;
            if(Cp932AlternateGlyph(code)!=ch){
                try{
                    if(DataJson.Japanese.GetChars(encoded[..width],decoded)!=1 || decoded[0]!=ch)return null;
                }catch(DecoderFallbackException){return null;}
            }
            nativeCodes++;
            if(active && !map.TryAdd(code,ch))return null;
        }
        if(nativeCodes==0 || map.Count+unused.Count==0)return null;

        // The MAI loader assigns unsupported Unicode characters to the free
        // glyph codes in ascending order after reserving its native CP932 codes.
        int next=0;
        for(int hi=0x81;hi<=0xef && next<unused.Count;hi++)
            if(IsLead(hi))
                for(int lo=0x40;lo<=0xfc && next<unused.Count;lo++)
                    if(IsTrail(lo) && lo!=0x9f && map.TryAdd((hi<<8)|lo,unused[next]))next++;
        return next==unused.Count?map:null;
    }

    private static Dictionary<int,int>? LoadGlyphMap(ProjectSession project,CancellationToken token)
    {
        string path=Path.Combine(project.Root,"诊断",MapFile);
        var fingerprints=project.Document.SourceFingerprints;
        bool Matches(string source,string digest)=>!string.IsNullOrEmpty(source) &&
            fingerprints.TryGetValue(source,out var known) && string.Equals(known,digest,StringComparison.OrdinalIgnoreCase);
        try
        {
            if(project.Document.NnnGlyphProofHash!=null && File.Exists(path) && new FileInfo(path).Length<=512*1024)
            {
                byte[] saved=File.ReadAllBytes(path);
                var proof=Fingerprint(saved)==project.Document.NnnGlyphProofHash?JsonSerializer.Deserialize<GlyphProof>(saved,DataJson.Options):null;
                if(proof is {Mask:not null,Table:not null} && Matches(proof.MaskPath,proof.MaskSha256) &&
                    Matches(proof.LibraryPath,proof.LibrarySha256) && Fingerprint(proof.Mask)==proof.MaskSha256 &&
                    Fingerprint(proof.Table)==proof.TableSha256 && BuildGlyphMap(proof.Mask,proof.Table,token) is {} glyphs)
                    return glyphs;
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException){}
        // Legacy projects stored only the decoded dictionary. Rebuild from
        // the original mask and table when reopening with the installation.
        if(ReadGlyphProof(project,token) is not {} source)return null;
        SaveGlyphProof(project,source);
        return BuildGlyphMap(source.Mask,source.Table,token);
    }

    private sealed class Script
    {
        private readonly byte[] data;
        internal int Words=>data.Length/4;
        internal Script(AssetRecord a,string root){
            if(!SafeFiles.Within(a.RawPath,root) || new FileInfo(a.RawPath).Length is <128 or >64*1024*1024)
                throw new InvalidDataException("SPT 文件大小或来源指纹无效");
            data=File.ReadAllBytes(a.RawPath);
            if(!Convert.ToHexString(SHA256.HashData(data)).Equals(a.Sha256,StringComparison.OrdinalIgnoreCase) ||
                !HasHeader(data) || data.Length%4!=0)throw new InvalidDataException("SPT 文件头、对齐或来源指纹无效");
            if(data[0]==223)for(int i=0;i<data.Length;i++)data[i]^=255;
            for(int n=4;n<=6;n+=2)if((long)Word(n)+Word(n+1)>Words)throw new InvalidDataException("SPT 字符串指针表越界");
        }
        private uint Word(int n){
            if((uint)n>=Words)throw new InvalidDataException("SPT 字偏移越界");
            return BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(n*4));
        }

        internal int SingleSourceLimit(CancellationToken token)
        {
            uint messages=Word(4),otherStrings=Word(6);
            bool messagePool=messages==0,otherPool=otherStrings==0,endsAtPool=false;
            int at=0;
            for(;at<Words;)
            {
                token.ThrowIfCancellationRequested();
                uint size=Word(at);
                if(size<3 || size>Words-at)break;
                endsAtPool=size>=4 && Word(at+1)==0x66660001 && Word(at+2)==0x55550002;
                if(endsAtPool)
                {
                    messagePool|=at+4==Word(5) && messages<=size-4;
                    otherPool|=at+4==Word(7) && otherStrings<=size-4;
                }
                at+=(int)size;
            }
            // Without a stock SPT the old record chain must end at a data
            // pool enclosing the known tables or following them. All remaining
            // bytes must be covered by strings addressed by those tables.
            return at<Words && endsAtPool && messagePool && otherPool && HasAppendedStrings(at,token)?at:Words;
        }

        private bool HasAppendedStrings(int boundary,CancellationToken token)
        {
            var pointers=new List<int>();
            for(int table=4;table<=6;table+=2)
            {
                int count=checked((int)Word(table)),start=checked((int)Word(table+1));
                for(int i=0;i<count;i++)
                {
                    token.ThrowIfCancellationRequested();
                    uint pointer=Word(start+i);
                    if(pointer>=Words)return false;
                    if(pointer>=boundary)pointers.Add((int)pointer);
                }
            }
            pointers.Sort();
            int cursor=boundary*4,previous=-1;
            foreach(int pointer in pointers)
            {
                token.ThrowIfCancellationRequested();
                if(pointer==previous)continue;
                if(pointer*4!=cursor)return false;
                int length=data.AsSpan(cursor,Math.Min(data.Length-cursor,1024*1024)).IndexOf((byte)0);
                if(length<0)return false;
                int terminator=cursor+length;
                cursor=(terminator+4)&~3;
                if(data.AsSpan(terminator,cursor-terminator).IndexOfAnyExcept((byte)0)>=0)return false;
                previous=pointer;
            }
            return cursor==data.Length;
        }

        internal string Text(uint id,int table,Dictionary<int,int>? map=null){
            if(id>=Word(table))throw new InvalidDataException("SPT 消息编号越界");
            uint at=Word(checked((int)(Word(table+1)+id)));
            if(at>=Words)throw new InvalidDataException("SPT 正文地址越界");
            var text=data.AsSpan((int)at*4);int end=text[..Math.Min(text.Length,1024*1024)].IndexOf((byte)0);
            if(end<0)throw new InvalidDataException("SPT 正文缺少结束标记");
            if(map==null)return DataJson.Japanese.GetString(text[..end]);
            var sb=new StringBuilder();
            for(int i=0;i<end;i++){
                int k=text[i];if(k<128){sb.Append((char)k);continue;}
                if(IsLead(k)){
                    if(++i>=end || !IsTrail(text[i]))throw new InvalidDataException("补丁字码截断或尾字节无效");
                    k=k*256+text[i];
                }
                if(!map.TryGetValue(k,out var ch) || ch==0xfffd)throw new InvalidDataException("补丁字码无有效正文字符");
                sb.Append((char)ch);
            }
            return sb.ToString();
        }

        private ReadOnlySpan<byte> Record(int at)=>data.AsSpan(at*4,checked((int)Word(at)*4));
        internal bool SameDisplay(Display first,Script other,Display second)
        {
            if(first.Table!=second.Table || first.Id!=second.Id ||
                !Record(first.At).SequenceEqual(other.Record(second.At)))return false;
            return first.Voice==second.Voice && (first.Voice.Length==0 ||
                (first.VoiceAt==second.VoiceAt && Record(first.VoiceAt).SequenceEqual(other.Record(second.VoiceAt))));
        }

        internal IEnumerable<Display> Displays(int limit,CancellationToken token)
        {
            if(limit>Words)throw new InvalidDataException("SPT 指令区比底本短");
            string voice="";
            int voiceAt=0;
            for(int at=0;at<limit;)
            {
                token.ThrowIfCancellationRequested();
                uint size=Word(at);
                if(size<3 || size>limit-at)throw new InvalidDataException("SPT 指令长度越界");
                uint kind=Word(at+1),op=Word(at+2);
                uint Arg(int i)=>3+i<size?Word(at+3+i):throw new InvalidDataException("SPT 指令参数截断");
                if(kind==0x66660002 || op==StartMessage)voice="";
                if(kind==0x66660007 && op==Voice){
                    uint id=Arg(1);
                    voice=id==uint.MaxValue?"":Text(id,6).Trim();
                    voiceAt=at;
                }else if(kind==0x66660006 && op is Message or LinePrint or Append){
                    yield return new(at,0,Arg(0),4,voice,voiceAt);
                    voice="";
                }else if(kind==0x66660006 && op==Selection){
                    voice="";
                    uint count=Arg(0);
                    if(count>size-4)throw new InvalidDataException("SPT 选项参数越界");
                    for(int j=0;j<count;j++)yield return new(at,j,Arg(j+1),6,"",0);
                }
                at+=(int)size;
            }
        }
    }

    private readonly record struct Display(int At,int Ordinal,uint Id,int Table,string Voice,int VoiceAt)
    {
        internal (int,int) Key=>(At,Ordinal);
    }

    private static string Package(AssetRecord asset)=>asset.Package.Replace('\\','/');
    private static string? SourceKey(AssetRecord asset,string prefix)=>
        Package(asset).StartsWith(prefix,StringComparison.OrdinalIgnoreCase)?Package(asset)[prefix.Length..]:null;
    private static bool ScenarioError(Exception ex)=>ex is InvalidDataException or IOException or ArgumentException or OverflowException or UnauthorizedAccessException;

    internal static void Run(ProjectSession project,TextParsingReport report,CancellationToken token){
        report.Mode="System-NNN SPT 静态正文、追加行、选项及同一消息的语音";
        const string overlay="mai/sc/",stock="spt/";
        var names=StringComparer.OrdinalIgnoreCase;
        var scripts=project.Assets.Where(a=>a.Name.EndsWith(".spt",StringComparison.OrdinalIgnoreCase)).ToList();
        var patches=scripts.Where(a=>SourceKey(a,overlay)!=null).ToLookup(a=>SourceKey(a,overlay),names);
        var originals=scripts.Where(a=>SourceKey(a,overlay)==null).ToList();
        var originalKeys=originals.ToLookup(a=>SourceKey(a,stock),names);
        var voices=project.Assets.Where(a=>a.Category=="语音" && a.Kind=="audio" && SafeFiles.Within(a.RawPath,project.Root) && File.Exists(a.RawPath))
            .ToLookup(a=>Path.GetFileNameWithoutExtension(a.Name),names);
        var speakers=new HashSet<string>(names);
        foreach(var characters in project.Assets.Where(a=>a.Name.Equals("charaname.xtx",StringComparison.OrdinalIgnoreCase))){
            if(new FileInfo(characters.RawPath).Length>1024*1024)continue;
            foreach(string l in File.ReadLines(characters.RawPath,DataJson.Japanese)){
                int i=l.IndexOf(',');if(i>=0)speakers.Add(l[(i+1)..].Trim().Normalize(NormalizationForm.FormKC));
            }
        }
        Dictionary<int,int>? glyphs=null;
        if(patches.Count>0)
        {
            try{glyphs=LoadGlyphMap(project,token);}
            catch(Exception ex) when(ScenarioError(ex) || ex is JsonException){report.Pending.Add("MAI 字表证据读取失败："+ex.Message);}
            if(glyphs==null)report.Pending.Add("MAI 脚本缺少可核验的字表，中文文案待核对。");
        }
        var result=new List<DialogueLine>();
        int english=0,singleChinese=0;
        var orphanPatches=patches.Where(group=>!originalKeys.Contains(group.Key)).SelectMany(group=>group);
        foreach(var a in originals.Concat(orphanPatches)){
            token.ThrowIfCancellationRequested();report.ScriptFiles++;
            try{
                bool isOverlay=SourceKey(a,overlay)!=null;
                if(isOverlay && glyphs==null)continue;
                var script=new Script(a,project.Root);
                int limit=isOverlay?script.SingleSourceLimit(token):script.Words;
                var entries=script.Displays(limit,token)
                    .Select(d=>(Display:d,Text:script.Text(d.Id,d.Table,isOverlay?glyphs:null).Trim()))
                    .Where(pair=>pair.Text.Length>0).ToList();
                var rows=entries.Select((pair,i)=>MakeLine(a,pair.Display,pair.Text,i+1,speakers,voices)).ToList();
                string language=ChinesePatchText.Japanese(rows)?"日语":ChinesePatchText.LooksChinese(rows)?"中文":
                    rows.Count>=3 && rows.Count(l=>EnglishWords.IsMatch(l.Original))*3>=rows.Count?"英语为主":"";
                if(isOverlay && language!="中文"){
                    report.Pending.Add(a.Id+"：孤立 MAI 脚本尚无足够的中文正文证据。");
                    continue;
                }
                if(language=="英语为主")english+=rows.Count;
                if(language=="中文")singleChinese+=rows.Count;
                var key=SourceKey(a,stock);
                if(key!=null && glyphs!=null && patches.Contains(key)){
                    if(originalKeys[key].Count()!=1 || language!="日语")
                        report.Pending.Add(a.Id+"：补丁正文待核对，缺少唯一日语底本。");
                    else
                        foreach(var patch in patches[key].DistinctBy(x=>x.RawPath,names))
                            ApplyOverlay(project,a,script,entries.Select(pair=>pair.Display).Zip(rows).ToList(),patch,glyphs,report,token);
                }
                foreach(var row in rows.Where(l=>l.PatchReadings!=null))
                    if(row.PatchReadings!.Select(reading=>reading.Text).Distinct().Take(2).Count()==1)
                        row.Translation=row.PatchReadings![0].Text;
                result.AddRange(rows);report.ParsedScripts++;
                report.Scripts.Add(new{a.Id,language,lines=rows.Count,translated=rows.Count(l=>l.PatchReadings is {Count:>0}),bindings=rows.Count(l=>l.VoicePaths.Count>0)});
            }catch(Exception ex) when(ScenarioError(ex)){
                report.FailedScripts++;report.Errors.Add(a.Id+"："+ex.Message);
            }
        }
        if(!ScenarioText.SaveNativeParsed(project,result,report,token))return;
        report.DisplayFragments=result.Count;report.VoiceBindings=result.Count(l=>l.VoicePaths.Count>0);
        report.UnresolvedReferences=result.Count(l=>l.VoiceStatus is "missing-reference" or "ambiguous-reference");
        report.State=result.Count>0?"partial":"unavailable";
        project.Document.TextSupport=report.State;project.Document.VoiceSupport=report.VoiceBindings>0?"partial":"unavailable";
        int paired=result.Count(l=>l.PatchReadings is {Count:>0});
        project.Document.TextStatus=$"{result.Count:N0} 段 SPT 静态文案及选项，{paired:N0} 段附补丁文本";
        if(singleChinese>0)project.Document.TextStatus+=$"，{singleChinese:N0} 段单来源中文文案";
        if(english>0)project.Document.TextStatus+=$"，{english:N0} 段来自以英语为主的脚本";
    }

    private static DialogueLine MakeLine(AssetRecord asset,Display display,string text,int line,HashSet<string> speakers,
        ILookup<string,AssetRecord> voices)
    {
        string speaker="",original=text;
        int split=text.IndexOf('\n');
        if(split>0){
            string first=text[..split].Trim(),next=text[(split+1)..].TrimStart();
            if(speakers.Contains(first.Normalize(NormalizationForm.FormKC)) ||
                (first.Length is >0 and <=24 && (next.StartsWith('「')||next.StartsWith('『')||next.StartsWith('"')) &&
                first.All(c=>char.IsLetterOrDigit(c)||c=='・'||c==' '))){
                speaker=first;original=next;
            }
        }
        int offset=display.At*4;
        var row=new DialogueLine{Id=asset.Id+"@"+display.At.ToString("X")+"."+display.Ordinal,ScriptOffset=offset,SourceScope="SPT",
            SourceScript=Package(asset),SourceLine=line,TextId=checked((int)display.Id),Original=original,RawText=text,Speaker=speaker,
            Kind=display.Table==6?"choice":speaker.Length>0?"dialogue":"narration",VoiceStatus="no-direct-reference"};
        if(display.Voice.Length==0)return row;
        int voiceAt=display.VoiceAt*4;
        row.VoiceCall=new(asset.Id,"SPT VOICE",display.Voice,voiceAt);
        row.VoiceName=display.Voice;
        row.VoiceEvidence=$"SPT VOICE @0x{voiceAt:X} → 显示 @0x{offset:X}";
        var matches=voices[display.Voice].Take(2).ToArray();
        if(matches.Length==1){row.VoicePaths=[matches[0].RawPath];row.VoiceStatus="script-filename";}
        else row.VoiceStatus=matches.Length>1?"ambiguous-reference":"missing-reference";
        return row;
    }

    private static void ApplyOverlay(ProjectSession project,AssetRecord original,Script script,List<(Display,DialogueLine)> rows,
        AssetRecord patch,Dictionary<int,int> glyphs,TextParsingReport report,CancellationToken token)
    {
        try{
            if(original.Sha256==patch.Sha256 || ScanInventory.Same(original.RawPath,patch.RawPath))
                throw new InvalidDataException("补丁和底本缺少独立的脚本来源");
            var translated=new Script(patch,project.Root);
            // MAI can append replacement strings beyond the stock command
            // stream. Parse commands only within the independently read base.
            var displays=new Dictionary<(int,int),(Display Display,string Text,int Line)>();
            int line=0;
            foreach(var display in translated.Displays(script.Words,token)){
                string text;
                try{text=translated.Text(display.Id,display.Table,glyphs).Trim();}
                catch(Exception ex) when(ScenarioError(ex)){continue;}
                if(text.Length>0)line++;
                displays.Add(display.Key,(display,text,line));
            }
            if(!ChinesePatchText.LooksChinese(displays.Values.Select(x=>x.Text)))
                throw new InvalidDataException("补丁未取得可验证的中文正文");
            int unmatched=0;
            foreach(var (display,row) in rows){
                if(!displays.TryGetValue(display.Key,out var next) || !script.SameDisplay(display,translated,next.Display)){
                    unmatched++;
                    continue;
                }
                if(next.Text.Length==0)continue;
                string slot=$"SPT @0x{row.ScriptOffset:X} / 表 {display.Table} / 消息 {row.TextId}";
                string proof=display.Voice.Length==0?"SPT 显示指令、操作数、消息表编号一致，补丁字表已核验":
                    "SPT 显示指令、操作数、消息表编号及语音引用一致，补丁字表已核验";
                (row.PatchReadings??=[]).Add(new(next.Text,"",patch.Id,slot,next.Line,proof));
            }
            if(unmatched>0)report.Pending.Add($"{patch.Id}：{unmatched} 处脚本文本未通过指令、语音或字表验证。");
        }catch(Exception ex) when(ScenarioError(ex)){
            report.Pending.Add(patch.Id+"：补丁待核对。"+ex.Message);
        }
    }
}
