using System.IO;
using System.IO.Compression;
using BlueBox.Core;

internal static class PsbScenarioTests
{
    // An independent fixture writer emitted a scene, three text rows and two voice objects.
    private const string Version2="eJy9jk1qAkEQhV91t5mF1EaYLFy1CyG68goKkl0I5AozGSfIdND2P8ku4ikEd7mTILhIzmH1DJgTJEV/RVXXo+o9Pg2gUMWdsCfgSzgKJ+Es9AT+YMLfBxnSVBlS4R5pUGRCKwb+4T78S+Jm6WsonxflT4bVaDlf56x58/beYmIEbEiho6rTjM7QsmEoXYtBMVlWjHqQqCCJ1W+pSyEpQxSb66ZqVit3kZLRDUeMqHHbbHd/Drvv7Sf6Npukqc+LDK5I4RcO984ltsizkcfYTT0enJ26WZFAfMq7AJCmJ10=";
    private const string Version3="eJy9jsFOwkAQhv/ZXejBzIWkHDwtBw4aj74AJMabMfEVWkqJ6RrZUgXlhvE18Mw7kZjAc7BTGnkCmew3+Wfnz8w8Pg2hAdw0/BCwCWwDv4Fd4DYgwUtu1L8GGdIEJVLJPtKgyDQHnGE//CRxZfoiclTVPxnex2+zec6aFx+fPSaGYCVJRcdKM67uLBuG0q0YFJNlxbgQixJLrE5S10ZShig2f5OOvVY9i1RotTliRJ3uZf96v/7efa0wsNlrmvq8yOCKFL5yuHcusUWejT2e3dTjwdmpK4sE4c7wDiuWJ6Y=";
    internal static byte[] ScenarioFixture(int version) => Bytes(version switch
    {
        2 => Version2,
        3 => Version3,
        _ => throw new ArgumentOutOfRangeException(nameof(version))
    });

    private static byte[] Bytes(string text){
        using var raw=new MemoryStream(Convert.FromBase64String(text));
        using var zip=new ZLibStream(raw,CompressionMode.Decompress);
        using var output=new MemoryStream();zip.CopyTo(output);return output.ToArray();
    }
    private static AssetRecord Add(ProjectSession project,string id,string name,byte[] data,bool loose=false,string kind="script"){
        string path=SafeFiles.Child(project.Root,id);
        var asset=new AssetRecord{Id=id,Name=name,RawPath=path,Package=id.Split('/')[0],Kind=kind,Sha256=SafeFiles.WriteNew(path,data),IsLooseScenario=loose};
        project.Assets.Add(asset);return asset;
    }
    internal static void Run(string root,Action<string,Action> test){
        test("PSB v2/v3 正文、角色、多轨语音与仅索引资源分开保存",()=>{
            foreach(var (version,sample) in new[]{("v2",Version2),("v3",Version3)}){
                var p=new ProjectSession{Root=Path.Combine(root,"PSB结构"+version),Document=new(){Engine="Kirikiri / XP3"}};
                p.Document.IndexedVoiceNames=["voice.xp3/one.ogg","voice.xp3/two.ogg"];
                var audio=Add(p,"voice.xp3/one.ogg","one.ogg",[1,2],kind:"audio");
                Add(p,"data.xp3/scn/sub/chapter.scn","scn/sub/chapter.scn",Bytes(sample));
                var external=Add(p,"ProjectDir/sub/chapter.scn","sub/chapter.scn",Bytes(sample),true);
                Add(p,"data.xp3/else/chapter.scn","else/chapter.scn",Bytes(sample));
                var report=ProjectTextService.Run(p);
                var rows=p.Lines.Where(l=>l.SourceScript==external.Id).ToList();
                if(report.FailedScripts!=0 || report.ParsedScripts!=2 || p.Lines.Count!=6 || rows.Count!=3 ||
                    rows[0].Original!="A greeting" || rows[0].Speaker!="案内" || rows[0].SourceScope!="scenes[0].texts[0]" ||
                    rows[0].IndexedVoiceEntries.Count!=2 || !rows[0].VoicePaths.SequenceEqual([audio.RawPath]) ||
                    rows[1].VoiceStatus!="missing-reference" || rows[2].VoiceStatus!="no-direct-reference")
                    throw new Exception("PSB 对象读取、覆盖去重或声音标记异常。");
                p.Document.IndexedVoiceNames.Add("patch.xp3/two.ogg");
                ProjectTextService.Run(p);
                if(p.Lines[0].VoiceStatus!="ambiguous-reference" || p.Lines[0].IndexedVoiceEntries.Count!=1)throw new Exception("误配同名语音。");
            }
        });
        test("同条日文检索与朗读分别保留，显示原稿及配音仍须独立验证",()=>{
            var reference=PsbTextContract.Read("中文显示内容","名前の表記","なまえのひょうき","system/KAGEnvPlayer.tjs");
            var row=new DialogueLine{Original="中文显示内容",PsbReference=reference};
            if(reference?.Search!="名前の表記" || reference.Speech!="なまえのひょうき" || !row.HasPatchText ||
                row.PatchExcerpt!=row.Original || row.PatchReadings!=null || row.VoicePaths.Count!=0 ||
                !reference.Caption.Contains("日文朗读稿") || !reference.Caption.Contains("日文检索稿"))
                throw new Exception("同句字段越级，或混合了检索与朗读文本。");
            if(PsbTextContract.Read("这是原句","名字","…","reader")!=null ||
                PsbTextContract.Read("テスト","テスト",null,"reader")!=null)throw new Exception("无语言或版本差异证据仍被采纳。");
            var p=new ProjectSession{Root=Path.Combine(root,"PSB读取器不符")};
            Add(p,"data.xp3/system/KAGEnvPlayer.tjs","system/KAGEnvPlayer.tjs","// unknown reader"u8.ToArray());
            if(PsbTextContract.Readers(p,CancellationToken.None).Count!=0)throw new Exception("仅凭文件名启用了消息字段。");
        });
        test("PSB 压坏外置文件可回退，越界、受保护和截断场景逐项记录",()=>{
            var p=new ProjectSession{Root=Path.Combine(root,"PSB边界"),Document=new(){Engine="Kirikiri / XP3"}};
            var good=Bytes(Version3);Add(p,"x.xp3/scn/ch.scn","scn/ch.scn",good);
            Add(p,"ProjectDir/ch.scn","ch.scn",good[..16],true);
            var protectedHeader=(byte[])good.Clone();protectedHeader[6]=1;Add(p,"x.xp3/a.scn","a.scn",protectedHeader);
            var broken=(byte[])good.Clone();BitConverter.GetBytes(int.MaxValue).CopyTo(broken,36);Add(p,"x.xp3/b.scn","b.scn",broken);
            var report=ProjectTextService.Run(p);
            if(report.ParsedScripts!=1 || report.FailedScripts!=3 || p.Lines.Count!=3 || p.Lines.Any(l=>l.SourceScript!="x.xp3/scn/ch.scn"))
                throw new Exception("PSB 单个损坏文件吞掉了可读场景。");
        });
    }
}
