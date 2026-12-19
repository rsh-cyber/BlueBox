using System.Buffers.Binary;
using System.Text;

namespace BlueBox.Core;

// Reads the unencrypted PSB v2/v3 scenario schema. Only the named scene, text and
// voice fields are traversed. Other objects (including executable game commands)
// are left untouched.
internal static partial class PsbScenario
{
    internal const int MaxBytes = 32 * 1024 * 1024;
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private sealed record ScriptResult(List<DialogueLine> Lines, int Scenes, int Skipped, int Version,int VisualEvents=0,bool IsCatalog=false,int VerifiedTextScenes=0,int ChoiceCount=0);

    private static bool AudioName(string name) =>
        Path.GetExtension(name).ToLowerInvariant() is ".ogg" or ".opus" or ".wav" or ".mp3" or ".flac" or ".m4a";

    internal static bool IsScript(AssetRecord asset) => asset.Name.EndsWith(".scn", StringComparison.OrdinalIgnoreCase);

    private sealed class VoiceIndex
    {
        private readonly Dictionary<string,HashSet<string>> byName = new(Comparer);
        private readonly Dictionary<string,string> playable = new(Comparer);

        internal VoiceIndex(ProjectSession project)
        {
            foreach(string id in project.Document.IndexedVoiceNames.Where(AudioName)) Add(id, InternalName(id));
            foreach(var a in project.Assets.Where(a => a.Kind == "audio" && AudioName(a.Name))){
                Add(a.Id, a.Name);
                if(SafeFiles.Within(a.RawPath, project.Root) && File.Exists(a.RawPath)) playable[a.Id] = a.RawPath;
            }
        }
        private static string InternalName(string id){
            string name=id.Replace('\\','/'); int end=name.IndexOf(".xp3/",StringComparison.OrdinalIgnoreCase);
            return end<0?name:name[(end+5)..];
        }
        private void Add(string id,string name){
            name=name.Replace('\\','/'); string stem=Path.ChangeExtension(name,null)!;
            foreach(string alias in new[]{name,stem,Path.GetFileName(name),Path.GetFileNameWithoutExtension(name)}){
                if(!byName.TryGetValue(alias,out var ids))byName[alias]=ids=new(Comparer);
                ids.Add(id);
            }
        }
        internal void Bind(DialogueLine line,List<string> references,int voiceSlot){
            if(references.Count==0)return;
            if(references.Count==1)
                line.VoiceCall=new(line.SourceScript,"PSB voice",references[0],line.ScriptOffset,Field:line.SourceScope+"["+voiceSlot+"].voice");
            line.VoiceName=string.Join("、",references);
            line.VoiceEvidence="PSB "+line.SourceScope+"["+voiceSlot+"] 中的 voice 字段";
            bool missing=false,ambiguous=false;
            foreach(var reference in references){
                if(!byName.TryGetValue(reference.Replace('\\','/'),out var ids)){
                    var parts=reference.Split('|');
                    if(references.Count==1 && parts.Length==2 && parts[0].Length>0 &&
                       parts[1].Length<=96 && System.Text.RegularExpressions.Regex.IsMatch(parts[1],@"^[A-Z]{2,6}(?:_[A-Z]{2,6})*_[\p{L}\p{N}ー][\p{L}\p{N}_ー]{0,63}$") &&
                       byName.TryGetValue(parts[0].Replace('\\','/'),out var candidates) && candidates.Count==1){
                        line.ScriptVoiceCandidateId=candidates.Single();
                        if(playable.TryGetValue(line.ScriptVoiceCandidateId,out var candidate))line.VoiceCandidatePath=candidate;
                        line.VoiceEvidence+="；修饰符前的标识唯一匹配，播放效果待核对";
                        line.VoiceStatus="effect-candidate";return;
                    }
                    missing=true;continue;
                }
                if(ids.Count!=1){ambiguous=true;continue;}
                string id=ids.First();
                if(!line.IndexedVoiceEntries.Contains(id,Comparer))line.IndexedVoiceEntries.Add(id);
                if(playable.TryGetValue(id,out var path) && !line.VoicePaths.Contains(path,Comparer))line.VoicePaths.Add(path);
            }
            line.VoiceStatus=ambiguous?"ambiguous-reference":missing?"missing-reference":
                line.VoicePaths.Count==line.IndexedVoiceEntries.Count?"script-filename":"indexed-reference";
        }
    }

    private static byte[] ScenarioBytes(byte[] bytes,CancellationToken token){
        if(Lz4Frame.HasMarker(bytes))return Lz4Frame.Decode(bytes,MaxBytes,token);
        if(!bytes.AsSpan().StartsWith("mdf\0"u8))return bytes;
        if(bytes.Length<14)throw new InvalidDataException("MDF 包装截断。");
        int length=BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4));
        if(length<40 || length>MaxBytes)throw new InvalidDataException("MDF 场景声明长度越界。");
        byte[] plain=new byte[length];
        using var input=new MemoryStream(bytes,8,bytes.Length-8,false);
        using var zip=new System.IO.Compression.ZLibStream(input,System.IO.Compression.CompressionMode.Decompress);
        for(int at=0;at<length;){
            token.ThrowIfCancellationRequested();
            int n=zip.Read(plain,at,Math.Min(65536,length-at));
            if(n==0)throw new InvalidDataException("MDF 场景截断。");
            at+=n;
        }
        if(zip.ReadByte()!=-1 || BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(bytes.Length-4))!=MappedPayload.Adler(plain))
            throw new InvalidDataException("MDF 场景长度或校验不符。");
        return plain;
    }

    internal static bool IsVerifiedScript(Stream input,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long position=input.Position;
        try{
            if(input.Length is <4 or >MaxBytes)return false;
            input.Position=0;
            Span<byte> header=stackalloc byte[4];
            input.ReadExactly(header);
            if(!header.SequenceEqual("PSB\0"u8) && !header.SequenceEqual("mdf\0"u8) && !Lz4Frame.HasMarker(header))return false;
            byte[] bytes=new byte[(int)input.Length];
            header.CopyTo(bytes);
            for(int at=header.Length;at<bytes.Length;){
                token.ThrowIfCancellationRequested();
                int take=Math.Min(65536,bytes.Length-at);
                input.ReadExactly(bytes.AsSpan(at,take));
                at+=take;
            }
            _=new Reader(ScenarioBytes(bytes,token),token).Read(new(){Name="scene.scn"},null,8*1024*1024,null);
            return true;
        }catch(Exception ex) when(ex is IOException or InvalidDataException or ArgumentException or OverflowException){
            return false;
        }finally{input.Position=position;}
    }

    internal static string ScenarioPath(AssetRecord asset){
        string path=asset.Name.Replace('\\','/');
        if(asset.IsLooseScenario && path.StartsWith("ProjectDir/",StringComparison.OrdinalIgnoreCase))path=path[11..];
        if(path.StartsWith("scn/",StringComparison.OrdinalIgnoreCase))path=path[4..];
        return path;
    }

    internal static void Append(ProjectSession project,TextParsingReport report,List<DialogueLine> output,
        IProgress<WorkProgress>? progress,CancellationToken token)
    {
        var scripts=project.Assets.Where(IsScript).ToList();
        if(scripts.Count==0)return;
        report.Mode="KAG 与 PSB v2/v3 场景、静态正文及配音引用";
        var voices=new VoiceIndex(project);
        var textReaders=PsbTextContract.Readers(project,token);
        int charBudget=64*1024*1024;
        foreach(var group in scripts.GroupBy(ScenarioPath,Comparer)){
            var assets=group.OrderByDescending(a=>a.IsLooseScenario).ToList();
            // Only auto-select a loose override with one unambiguous matching archive path.
            bool pair=assets.Count==2 && assets[0].IsLooseScenario && !assets[1].IsLooseScenario;
            foreach(var a in assets){
                token.ThrowIfCancellationRequested();report.ScriptFiles++;
                try{
                    if(!SafeFiles.Within(a.RawPath,project.Root)||new FileInfo(a.RawPath).Length>MaxBytes||
                        SafeFiles.HashFile(a.RawPath)!=a.Sha256)throw new InvalidDataException("场景超过读取预算、来源异常或已经被修改。");
                    string? textReader=ChinesePatchText.IsPatchSource(a)?textReaders.GetValueOrDefault(PsbTextContract.Scope(a)):null;
                    var parsed=new Reader(ScenarioBytes(File.ReadAllBytes(a.RawPath),token),token).Read(a,voices,Math.Min(charBudget,8*1024*1024),textReader,
                        promoteTranslations:true);
                    if(textReader!=null && !ChinesePatchText.LooksChinese(parsed.Lines))
                        foreach(var line in parsed.Lines)line.PsbReference=null;
                    if(parsed.IsCatalog)project.Document.ScenarioCatalogIds.Add(a.Id);
                    else project.Document.ScenarioCatalogIds.Remove(a.Id);
                    if(parsed.Lines.Count>250000-output.Count)throw new InvalidDataException("正文条目超过项目预算。");
                    charBudget-=parsed.Lines.Sum(l=>l.Original.Length+l.Speaker.Length+l.VoiceName.Length+(l.PsbReference?.Search.Length??0)+(l.PsbReference?.Speech.Length??0)+(l.ScriptVariants?.Sum(v=>v.Text.Length+v.Speaker.Length)??0));
                    output.AddRange(parsed.Lines);report.ParsedScripts++;
                    report.Scripts.Add(new{a.Id,format="PSB v"+parsed.Version,scenes=parsed.Scenes,lines=parsed.Lines.Count,
                        parsed.IsCatalog,parsed.VisualEvents,parsed.VerifiedTextScenes,parsed.ChoiceCount,unsupportedRows=parsed.Skipped,indexed=parsed.Lines.Count(l=>l.IndexedVoiceEntries.Count>0),
                        playable=parsed.Lines.Count(l=>l.VoicePaths.Count>0),
                        alternate=pair && a.IsLooseScenario?assets[1].Id:null});
                    if(parsed.Skipped>0)report.Errors.Add(a.Id+"：有 "+parsed.Skipped+" 条记录结构未支持。");
                    if(pair && a.IsLooseScenario && !ChinesePatchText.LooksChinese(parsed.Lines))break;
                }catch(Exception ex) when(ex is IOException or InvalidDataException or ArgumentException or OverflowException){
                    report.FailedScripts++;report.Errors.Add(a.Id+"："+ex.Message);
                }finally{
                    progress?.Report(new(){Stage="解析 PSB 场景",Message=a.Name,Current=report.ParsedScripts+report.FailedScripts,
                        Total=Math.Max(report.ScriptFiles,report.ParsedScripts+report.FailedScripts)});
                }
            }
        }
    }

    private sealed partial class Reader(byte[] data,CancellationToken token)
    {
        private readonly record struct Table(int Data,int Count,int Width);
        private int objectEnd,stringEnd,stringBase;
        private Table bases,parents,leaves,stringOffsets;
        private readonly Dictionary<int,string> keys=[],strings=[];
        private int operations,decodedChars;
        private static InvalidDataException Bad(string text)=>new("PSB "+text);
        private void Spend(int n){
            if(n<0||n>12_000_000-operations)throw Bad("表项处理超过预算。");
            operations+=n;token.ThrowIfCancellationRequested();
        }
        private int Number(int start,int width,int end){
            if(width is <1 or >8 || start<0 || width>end-start)throw Bad("整数超出当前区段。");
            ulong value=0;for(int i=0;i<width;i++)value|=(ulong)data[start+i]<<(8*i);
            if(value>int.MaxValue)throw Bad("索引数值过大。");return (int)value;
        }
        private int Header(int start)=>Number(start,4,data.Length);
        private Table Array(ref int pos,int end){
            if(pos<0 || pos>=end)throw Bad("缺少数组。");
            int width=data[pos++]-12,count=Number(pos,width,end);pos+=width;
            if(count>1_000_000 || pos>=end)throw Bad("数组长度异常。");
            int element=data[pos++]-12;
            if(element<0 || element>8 || (count>0 && (element==0 || count>(end-pos)/element)))throw Bad("数组元素越过区段边界。");
            var table=new Table(pos,count,element);pos+=count*element;return table;
        }
        private int At(Table table,int index){
            if((uint)index>=(uint)table.Count)throw Bad("数组下标越界。");
            return Number(table.Data+index*table.Width,table.Width,data.Length);
        }
        private string Key(int index){
            if(keys.TryGetValue(index,out var key))return key;
            int node=At(parents,At(leaves,index));var bytes=new List<byte>();
            while(node!=0){
                if(bytes.Count>=512)throw Bad("名称树过深或循环。");
                int parent=At(parents,node),v=node-At(bases,parent);
                if((uint)v>255)throw Bad("名称树分支无效。");
                bytes.Add((byte)v);node=parent;
            }
            Spend(bytes.Count);bytes.Reverse();return keys[index]=Utf8.GetString(bytes.ToArray());
        }
        private int Reference(int start,int delta){
            if(delta<0 || delta>=objectEnd-start)throw Bad("对象偏移越界。");
            return start+delta;
        }
        private int Field(int obj,string name){
            if(data[obj]!=0x21)throw Bad("预期字典对象。");
            int p=obj+1;var ids=Array(ref p,objectEnd);var values=Array(ref p,objectEnd);
            if(ids.Count!=values.Count)throw Bad("字典字段数量不符。");
            Spend(ids.Count);
            int found=-1;
            for(int i=0;i<ids.Count;i++){
                if(Key(At(ids,i))!=name)continue;
                if(found>=0)throw Bad("字典字段重复。");
                found=Reference(p,At(values,i));
            }
            return found;
        }
        private int[] Members(int obj){
            if(data[obj]!=0x20)throw Bad("预期列表对象。");
            int p=obj+1;var children=Array(ref p,objectEnd);Spend(children.Count);
            int[] result=new int[children.Count];
            for(int i=0;i<children.Count;i++)result[i]=Reference(p,At(children,i));
            return result;
        }
        private string? StringAt(int obj){
            int kind=data[obj];
            if(kind is <0x15 or >0x18)return null;
            int index=Number(obj+1,kind-0x14,objectEnd);
            if(strings.TryGetValue(index,out var cached))return cached;
            int offset=At(stringOffsets,index);
            if(offset>=stringEnd-stringBase)throw Bad("字符串偏移越界。");
            int start=stringBase+offset;
            int stop=System.Array.IndexOf(data,(byte)0,start,Math.Min(262145,stringEnd-start));
            if(stop<0 || stop-start>16*1024*1024-decodedChars)throw Bad("字符串超长或缺少终止符。");
            decodedChars+=stop-start;return strings[index]=Utf8.GetString(data,start,stop-start);
        }

        private int ReadTables(int[] pointers,int minimum)
        {
            if(pointers.Any(p=>p<minimum || p>data.Length))throw Bad("表指针越界。");
            int names=pointers[0],p=names;
            int nameEnd=SectionEnd(names,pointers);
            bases=Array(ref p,nameEnd);
            parents=Array(ref p,nameEnd);
            leaves=Array(ref p,nameEnd);
            p=pointers[1];
            stringOffsets=Array(ref p,SectionEnd(p,pointers));
            stringBase=pointers[2];
            stringEnd=SectionEnd(stringBase,pointers);
            int root=pointers[6];
            objectEnd=SectionEnd(root,pointers);
            if(root>=objectEnd)throw Bad("根对象为空。");
            return root;
        }

        private int SectionEnd(int start,int[] pointers) => pointers.Where(p=>p>start).Append(data.Length).Min();

        private string StringField(int obj,string key){
            int at=Field(obj,key);
            return at>=0 && StringAt(at) is {Length:<=512} value?value:"";
        }
        private List<PsbStoryMap.Edge> Links(int scene,string key){
            var links=new List<PsbStoryMap.Edge>();
            int at=Field(scene,key);
            if(at<0 || data[at]!=0x20)return links;
            foreach(int entry in Members(at)){
                if(data[entry]!=0x21)continue;
                links.Add(new(StringField(entry,"storage"),StringField(entry,"target"),key=="selects"?StringField(entry,"text"):""));
            }
            return links;
        }
        private int[]? TextOrder(int scene,int count){
            int at=Field(scene,"lines");
            if(at<0 || data[at]!=0x20 || count==0)return null;
            var order=new List<int>();var used=new HashSet<int>();
            foreach(var op in Members(at)){
                int tag=data[op];
                if(tag is <4 or >12)continue;
                int width=tag-4;
                if(width==0 || width>4 || width>objectEnd-op-1 || (data[op+width]&128)!=0)return null;
                int id=Number(op+1,width,objectEnd)-1;
                if((uint)id>=(uint)count || !used.Add(id))return null;
                order.Add(id);
            }
            return order.Count==count?order.ToArray():null;
        }
        internal ScriptResult Read(AssetRecord asset,VoiceIndex? voices,int charBudget,string? textReader,bool promoteTranslations=false,
            bool stageAudit=false){
            if(data.Length<40 || !data.AsSpan(0,4).SequenceEqual("PSB\0"u8))throw Bad("场景文件头不匹配。");
            int ver=BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4));
            if(ver is not (2 or 3) || data[6]!=0 || data[7]!=0)throw Bad("版本或带保护标志的表尚未支持。");
            int[] pointers=Enumerable.Range(3,7).Select(i=>Header(i*4)).ToArray();
            int root=ReadTables(pointers,ver==2?40:44);
            int sceneList=Field(root,"scenes");
            if(sceneList<0){
                int list=Field(root,"list"),map=Field(root,"map");
                if(list>=0 && data[list]==0x20 && map>=0 && data[map]==0x21)return new([],0,0,ver,IsCatalog:true);
                throw Bad("未找到 scenes 场景列表。");
            }
            var scenes=Members(sceneList);var rows=new List<DialogueLine>();int skipped=0,visualEvents=0;
            List<DialogueLine>? slotted = promoteTranslations ? [] : null;
            int slotCount = 0;
            var nodes=scenes.Select(s=>new PsbStoryMap.Scene(StringField(s,"label"),StringField(s,"title"),Links(s,"nexts"),Links(s,"selects"))).ToList();
            var sections=PsbStoryMap.Sections(asset.Name,nodes,token);
            int verified=0;
            for(int i=0;i<scenes.Length;i++){
                int texts=Field(scenes[i],"texts");if(texts<0 && !stageAudit)continue;
                int[] records=texts<0 ? [] : Members(texts);
                int first=rows.Count;
                var order=TextOrder(scenes[i],records.Length);
                if(order!=null)verified++;
                foreach(int j in order??Enumerable.Range(0,records.Length).ToArray()){
                    if(rows.Count>=100000)throw Bad("场景文本条数超过预算。");
                    int node=records[j];if(data[node]!=0x20){skipped++;continue;}
                    var cells=Members(node);
                    if(cells.Length<3){skipped++;continue;}
                    // The scene can assign a text index to a metadata-only row.
                    if(cells is [var nameCell,var aliasCell,var textCell,var voiceCell,var metadataIndex,var metadata] &&
                       data[nameCell]==1 && data[aliasCell]==1 && data[textCell]==1 && data[voiceCell]==1 &&
                       data[metadataIndex] is >=4 and <=12 && data[metadata]==0x21 &&
                       Field(metadata,"data")>=0 && Field(metadata,"env")>=0)continue;
                    int voiceSlot=3;
                    int rowSlotCount=0;
                    string? original=StringAt(cells[2]);
                    string? slotSpeaker=null;
                    List<ScriptTextVariant>? variants=null;
                    if(original==null){
                        int textSlot=data[cells[1]]==0x20?1:data[cells[2]]==0x20?2:-1;
                        if(textSlot<0){skipped++;continue;}
                        var slots=Members(cells[textSlot]);
                        if(slots.Length is <1 or >32){skipped++;continue;}
                        variants=[];int visualSlots=0;
                        for(int slot=0;slot<slots.Length;slot++){
                            if(data[slots[slot]]!=0x20)continue;
                            var fields=Members(slots[slot]);
                            if(fields.Length==4 && StringAt(fields[1]) is string markup &&
                               markup.StartsWith("%i1&",StringComparison.Ordinal) && StringAt(fields[3]) is ("スタンプ画像" or "添付写真")){
                                visualSlots++;continue;
                            }
                            if(fields.Length is not (2 or 3 or 4 or 5) || StringAt(fields[1]) is not string value)continue;
                            // Four- and five-field language slots include two trailing strings.
                            if(fields.Length>=4 && (StringAt(fields[^2])==null || StringAt(fields[^1])==null))continue;
                            string? who=StringAt(fields[0]);
                            if(fields.Length==4 && who==null && data[fields[0]]!=1)continue;
                            if(slot==0){original=value;slotSpeaker=who;}
                            else variants.Add(new(slot,who??"",value));
                        }
                        if(visualSlots==slots.Length){visualEvents++;continue;}
                        if(original==null){skipped++;continue;}
                        rowSlotCount=slots.Length;
                        voiceSlot=textSlot+1;
                    }
                    if(string.IsNullOrWhiteSpace(original))continue;
                    string speaker=StringAt(cells[0])??"",scope=$"scenes[{i}].texts[{j}]";
                    if(stageAudit && speaker.Length==0 && slotSpeaker!=null)speaker=slotSpeaker;
                    var line=new DialogueLine{Id=asset.Id+"#"+scope,TextId=rows.Count,SourceScript=asset.Id,SourceLine=j+1,
                        SourceScope=scope,ScriptOffset=node,Original=original,ScriptVariants=variants is {Count:>0}?variants:null,Speaker=speaker,Kind=speaker.Length>0?"dialogue":"narration",
                        VoiceStatus="no-direct-reference"};
                    // In this verified scalar layout, slots 7 and 8 are optional read-aloud and search text.
                    if(textReader!=null && variants==null && cells.Length==9 && data[cells[4]] is >=4 and <=12 &&
                        data[cells[5]]==0x21 && data[cells[6]] is 1 or (>=4 and <=12) && data[cells[3]] is 1 or 0x20 or 0x21)
                        line.PsbReference=PsbTextContract.Read(original,StringAt(cells[8]),StringAt(cells[7]),textReader);
                    var refs=new List<string>();
                    if(cells.Length>voiceSlot && data[cells[voiceSlot]] is 0x20 or 0x21){
                        var sounds=data[cells[voiceSlot]]==0x21?new[]{cells[voiceSlot]}:Members(cells[voiceSlot]);
                        if(sounds.Length>256)throw Bad("单句音频引用超过预算。");
                        foreach(var sound in sounds){
                            if(data[sound]!=0x21)continue;
                            int voice=Field(sound,"voice");
                            if(voice>=0 && StringAt(voice) is {Length:>0} id){
                                if(id.Length>2048)throw Bad("语音标识过长。");
                                refs.Add(id);
                            }
                        }
                    }
                    voices?.Bind(line,refs,voiceSlot);
                    if(stageAudit && refs.Count>0){
                        line.VoiceName=string.Join("、",refs);
                        if(refs.Count==1)line.VoiceCall=new(asset.Id,"PSB voice",refs[0],node,Field:scope+"["+voiceSlot+"].voice");
                    }
                    int used=original.Length+speaker.Length+line.VoiceName.Length+(line.PsbReference?.Search.Length??0)+(line.PsbReference?.Speech.Length??0)+(variants?.Sum(v=>v.Text.Length+v.Speaker.Length)??0);
                    if(used>charBudget)throw Bad("场景文本超过解析预算。");
                    charBudget-=used;if(first==rows.Count)line.NativeSection=sections[i].Length==0 && i==0?null:sections[i];rows.Add(line);
                    if (slotted != null && rowSlotCount > 0)
                    {
                        slotCount = slotCount == 0 || slotCount == rowSlotCount ? rowSlotCount : -1;
                        slotted.Add(line);
                    }
                }
                if(stageAudit)AppendChoices(asset,scenes[i],i,rows,ref charBudget);
            }
            if (slotted is { Count: > 0 }) ApplySlotLanguages(asset, slotted, ReadLanguageTable(root, slotCount));
            return new(rows,scenes.Length,skipped,ver,visualEvents,VerifiedTextScenes:verified,ChoiceCount:nodes.Sum(n=>n.Choices.Count));
        }

        private string[]? ReadLanguageTable(int root, int width)
        {
            if (width < 2) return null;
            // A root table has to name each slot in order. Nested language fields can
            // describe other objects, such as individual choice labels.
            try
            {
                int position = Field(root, "languages");
                if (position < 0 || data[position++] != 0x20) return null;
                var table = Array(ref position, objectEnd);
                if (table.Count != width) return null;
                var labels = new string[width];
                var unique = new HashSet<string>(Comparer);
                for (int slot = 0; slot < width; slot++)
                {
                    string? label = StringAt(Reference(position, At(table, slot)));
                    if (!EmbeddedMultilingualText.IsLanguageKey(label) || !unique.Add(label!.Trim().Replace('_', '-')))
                        return null;
                    labels[slot] = label;
                }
                return labels;
            }
            catch (Exception error) when (error is InvalidDataException or DecoderFallbackException)
            {
                return null;
            }
        }

        private void ApplySlotLanguages(AssetRecord asset, List<DialogueLine> rows, string[]? declarations)
        {
            var languages = EmbeddedMultilingualText.VerifySlots(rows, declarations, token);
            if (languages.Count < 2 || !languages.TryGetValue(0, out var original)) return;
            foreach (var line in rows)
            {
                token.ThrowIfCancellationRequested();
                line.OriginalLanguage = original.Language;
                if (original.DeclaredKey is { } sourceKey)
                    line.NativeSectionEvidence = $"{EmbeddedMultilingualText.EmbeddedMultilingualEvidence} · PSB languages[0]={sourceKey}";
                if (line.ScriptVariants == null) continue;
                var readings = new List<PatchReading>();
                foreach (var variant in line.ScriptVariants)
                {
                    if (string.IsNullOrWhiteSpace(variant.Text) || !languages.TryGetValue(variant.Slot, out var language)) continue;
                    string evidence = $"{EmbeddedMultilingualText.EmbeddedMultilingualEvidence} · PSB slot {variant.Slot}（整份脚本核验）";
                    if (language.DeclaredKey is { } key) evidence += $" · languages[{variant.Slot}]={key}";
                    readings.Add(new(variant.Text, variant.Speaker, asset.Id, $"{line.SourceScope}.slots[{variant.Slot}]",
                        line.SourceLine, evidence) { Language = language.Language });
                }
                if (readings.Count == 0) continue;
                line.PatchReadings = readings.OrderBy(reading => EmbeddedMultilingualText.LanguagePriority(reading.Language)).ToList();
                line.Translation = EmbeddedMultilingualText.PreferredChinese(readings) ?? "";
            }
        }
    }
}
