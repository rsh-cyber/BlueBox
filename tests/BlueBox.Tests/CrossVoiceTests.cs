using System.IO;
using System.Text;
using System.Text.Json;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class CrossVoiceTests
{
    private static AssetRecord Add(ProjectSession p,string pack,string name,string kind,byte[] bytes,string? entrance=null)
    {
        string path=SafeFiles.Child(p.Root,pack+"/"+name);
        var record=new AssetRecord{Id=pack+"/"+name,Package=pack,Name=name,Kind=kind,Category=kind=="audio"?"语音":"剧情脚本",
            RawPath=path,DecodedSize=bytes.Length,Sha256=SafeFiles.WriteNew(path,bytes),EntranceEngine=entrance};
        p.Assets.Add(record);return record;
    }
    private static AssetRecord Script(ProjectSession p,string pack,string name,string text)=>Add(p,pack,name,"script",Encoding.UTF8.GetBytes(text));
    internal static void Run(string root,Action<string,Action> test)
    {
        ProjectSession Make(string name)=>new(){Root=Path.Combine(root,"逐句跨入口",name),Document=new(){Engine="Kirikiri / XP3",Title="测试"}};
        static void Check(bool ok,string message){if(!ok)throw new InvalidDataException(message);}
        const string story="*scene|章\n[call storage=bridge.ks target=*cue]\n朝になりました。[pl]\n";
        const string valid="*cue\n[playse storage=\"voice/a.wav\"]\n[return]";
        foreach(string variation in new[]{"unique","different","same","overBudget","directory","conditional","flow","dynamic","duplicate","otherEngine","badAudio","editedAudio","indexedOnly","conditionalCaller","duplicateLabel","conditionalLabel","invalidPcm","fakeFlac","absoluteHelper","absoluteCall"})
            test("跨入口逐句调用、来源与试读预算 · "+variation,()=>{
                var p=Make(variation);
                Script(p,"story.xp3","scenario/story.ks",variation=="absoluteCall"?story.Replace("storage=bridge.ks","storage=/bridge.ks"):variation=="conditionalCaller"?story.Replace("[call","[if exp=x]\n[call")+"\n[endif]":story);
                Script(p,"system.xp3","bridge.ks",variation switch{
                    "absoluteHelper"=>valid.Replace("voice/a.wav","/voice/a.wav"),"conditional"=>valid.Replace("storage=","cond=x storage="),
                    "flow"=>valid.Replace("[return]","[jump target=*next]"),"dynamic"=>valid.Replace("voice/a.wav","voice/%name.wav"),
                    "duplicateLabel"=>valid+"\n"+valid,"conditionalLabel"=>valid+"\n[if exp=q]\n"+valid+"\n[endif]",_=>valid});
                if(variation=="duplicate")Script(p,"update.xp3","bridge.ks",valid);
                byte[] wav=DemoData.Tone();
                if(variation=="invalidPcm")wav[32]^=1;
                if(variation=="fakeFlac"){wav=new byte[54];"fLaC"u8.CopyTo(wav);wav[4]=128;wav[7]=34;}
                var first=Add(p,"voice1.xp3",variation=="directory"?"other/a.wav":"voice/a.wav","audio",variation=="badAudio"?"OggSbroken"u8.ToArray():wav,
                    variation=="otherEngine"?"unrelated":null);
                if(variation=="editedAudio")File.WriteAllBytes(first.RawPath,new byte[wav.Length]);
                if(variation=="indexedOnly")p.Document.IndexedVoiceNames.Add("unread.xp3/voice/a.wav");
                if(variation is "different" or "same" or "overBudget"){
                    var bytes=(byte[])wav.Clone();if(variation=="different")bytes[^1]^=1;
                    Add(p,"voice2.xp3","voice/a.wav","audio",bytes);
                    if(variation=="overBudget")Add(p,"voice3.xp3","voice/a.wav","audio",wav);
                }
                var report=ProjectTextService.Run(p);Check(report.Errors.Count==0,string.Join("\n",report.Errors));
                var row=p.Lines.Single(l=>l.Original=="朝になりました。");
                bool accepted=variation is "same" or "unique";Check((row.VoicePaths.Count==1)==accepted,row.VoiceStatus+" "+row.VoiceEvidence);
                if(accepted)Check(row.ScriptCall?.Target=="system.xp3/bridge.ks" && row.ScriptCall?.Line==2 && row.SourceLine==3 &&
                    row.VoiceCall?.Line==2 && row.IndexedVoiceEntries.Count==(variation=="same"?2:1),"缺少脚本或音轨的物理来源");
                var audit=DataJson.Load<JsonElement>(Path.Combine(p.Root,"诊断","逐句语音复核.json"));
                if(variation=="overBudget")Check(audit.GetProperty("probes").GetInt32()==2,"超预算");
                var index=Path.Combine(p.Root,"诊断","逐句语音索引",p.Document.VoiceTraceIndexHash+".jsonl");
                Check(File.Exists(index) && SafeFiles.HashFile(index)==p.Document.VoiceTraceIndexHash,"指纹缺失");
            });
        foreach(string variation in new[]{"layout","renamed","graphicMissing","conditional","audioMacro","changedDefinition","extraCue","dynamic","noEnd","missingVoice","nextPage"})
            test("跨包核对排版宏、整页配音 · "+variation,()=>{
                var p=Make("page-"+variation);const string graph="[graph storage=badge][hlocate ipos=18]";
                string macro=variation=="renamed"?"flower":"sigil";
                string display="前半["+macro+"]後半["+macro+"]末尾[pl]";
                string definition="[macro name="+macro+"]\n"+(variation=="audioMacro"?"[playse storage=other]":graph)+"\n[endmacro]";
                if(variation=="conditional")definition="[if exp=test]\n"+definition+"\n[endif]";
                if(variation=="extraCue")display=display.Replace("後半","[playse storage=voice/b.wav]後半");
                if(variation=="dynamic")display=display.Replace("["+macro+"]","["+macro+" cond=x]");
                if(variation=="noEnd")display=display.Replace("[pl]","");
                if(variation=="nextPage")display=display.Replace("後半","[pl]後半");
                Script(p,"story.xp3","macro.ks",definition);
                Script(p,"patch.xp3","macro2.ks",variation=="changedDefinition"?definition.Replace(graph,"[stopse]"):definition);
                Script(p,"story.xp3","chapter.ks","*episode\n[playse storage=voice/a.wav]\n"+display);
                if(variation!="graphicMissing")Add(p,"image.xp3","pictures/badge.png","image",Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aP1sAAAAASUVORK5CYII="));
                if(variation!="missingVoice")Add(p,"audio.xp3","voice/a.wav","audio",DemoData.Tone());
                var r=ProjectTextService.Run(p);Check(r.Errors.Count==0,string.Join("\n",r.Errors));
                bool safe=variation is "layout" or "renamed";var end=p.Lines.Single(v=>v.Original=="末尾");
                Check((end.VoicePaths.Count==1)==safe,variation+" "+end.VoiceStatus);
                if(safe){
                    Check(end.DisplayPage?.Part==3 && end.DisplayPage.Macros.Length==2 && end.VoiceStatus=="script-page-audio","缺少整页证据");
                    var audit=DataJson.Load<JsonElement>(Path.Combine(p.Root,"诊断","逐句语音复核.json"));
                    Check(audit.GetProperty("probes").GetInt32()==1 && audit.GetProperty("physicalReads").GetInt32()==1,"同页反复试读");
                }
            });
        test("独立入口汇合后按物理路径核实，重开时可播放",()=>{
            var p=Make("merged");p.Document.Engine="容器入口";p.Document.AdditionalEntrances.Add("kirikiri");
            var child=new ProjectSession{Root=GameEntrances.ChildFolder(p.Root,"kirikiri"),Document=new(){Engine="Kirikiri / XP3"}};
            var src=Script(child,"story.xp3","story.ks",story);
            var helper=Script(child,"system.xp3","bridge.ks",valid.Replace("voice/a.wav","music.xp3/voice/a.wav"));
            ProjectTextService.Run(child,buildVoiceIndex:false);
            foreach(var a in new[]{src,helper}){a.EntranceEngine="kirikiri";p.Assets.Add(a);}
            var file=Add(p,"music.xp3","voice/a.wav","audio",DemoData.Tone(),"separate");
            var rep=ProjectTextService.Run(p);
            var row=p.Lines.Single(l=>l.IsStoryText);
            Check(rep.Errors.Count==0 && row.VoicePaths.SequenceEqual([file.RawPath]),"未跨两个独立入口按物理路径取证");
            Check(ProjectRepository.Open(p.Root).Lines.Single().VoicePaths.Count==1,"重开后关联丢失");
        });
    }
}
