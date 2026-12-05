using System.IO;
using BlueBox.Core;

internal static class OrganizerTests
{
    public static void Run(string root,Action<string,Action> test)
    {
        test("AVG32 按实际图层和图鉴用途整理改名的 PDT，证据冲突保留待判",()=>{
            string folder=Path.Combine(root,"图像用途证据");Directory.CreateDirectory(folder);
            var p=new ProjectSession{Root=folder,Document=new(){Engine="AVG32"}};
            AssetRecord Add(string name,byte[] data,string kind){
                string path=Path.Combine(folder,name);File.WriteAllBytes(path,data);
                var a=new AssetRecord{Id=name,Name=name,RawPath=path,Kind=kind,Category="其他图像",Sha256=SafeFiles.HashFile(path)};
                p.Assets.Add(a);return a;
            }
            byte[] Image(bool masked){
                byte[] b=new byte[48];"PDT10"u8.CopyTo(b);
                foreach(var (at,v) in new[]{(8,b.Length),(12,2),(16,2),(28,masked?40:0)})BitConverter.GetBytes(v).CopyTo(b,at);
                return b;
            }
            using var s=new MemoryStream();
            s.Write("TPC32"u8);s.Write(new byte[94]);
            s.Write(new byte[]{11,36,1,18,44,3,2});s.Write("renamed_a\0"u8);
            s.Write(new byte[]{89,1,164,6});s.Write("renamed_b\0"u8);
            s.Write(new byte[]{11,36,1,18,44,3,2});s.Write("conflict\0"u8);
            Add("SEEN010.TXT",s.ToArray(),"script");
            var sprite=Add("renamed_a.pdt",Image(true),"image");
            var cg=Add("renamed_b.pdt",Image(false),"image");
            var unsure=Add("conflict.pdt",Image(false),"image");
            ResourceGroups.Apply(p);
            if(sprite.BrowseCategory!="立绘" || cg.BrowseCategory!="CG" || unsure.BrowseCategory!="其他图像")throw new Exception("没有按指令和蒙版交叉核验");
        });
        test("脚本序号、同句角色筛选和 PSB 场景内的行号重置",()=>{
            var p=new ProjectSession{Document=new(){Engine="AVG32"}};
            DialogueLine Row(string id,string sc,int at,string who)=>new(){Id=id,SourceScript=sc,ScriptOffset=at,Speaker=who,Original="同一句"};
            p.Lines=[Row("c","SEEN10.TXT.pack",7,"乙"),Row("b","SEEN2.TXT.pack",12,"乙"),Row("a","SEEN2.TXT.pack",3,"甲")];
            DialogueOrder.Apply(p);
            if(!p.Lines.Select(l=>l.Id).SequenceEqual(["a","b","c"]) ||
               !p.Lines.Where(l=>l.DisplaySpeaker=="乙").Select(l=>l.ScriptSequence).SequenceEqual([2,3]))throw new Exception("脚本或角色顺序错误");
            p.Document.Engine="Kirikiri / XP3";
            p.Lines=[new(){TextId=1,SourceScope="scenes[1].texts[0]",SourceLine=1,Id="second"},new(){TextId=0,SourceScope="scenes[0].texts[9]",SourceLine=10,Id="first"}];
            DialogueOrder.Apply(p);
            if(p.Lines[0].Id!="first")throw new Exception("PSB 的两段子场景交错");
        });
        test("同目录升级图片输出格式时使用新后缀，并保留上次的原件",()=>{
            string dest=Path.Combine(root,"图片升级转换");Directory.CreateDirectory(dest);
            var project=new ProjectSession{Root=dest,Document=new(){Engine="Kirikiri / XP3"}};
            string raw=Path.Combine(dest,"sprite.tlg");File.WriteAllText(raw,"raw");
            var asset=new AssetRecord{Id="fgimage.xp3/sprite.tlg",Package="fgimage.xp3",Name="sprite.tlg",Kind="image",Category="立绘",RawPath=raw,Sha256=SafeFiles.HashFile(raw)};
            project.Assets.Add(asset);ProjectOrganizer.Run(project);
            asset.PreviewPath=Path.Combine(dest,"sprite.png");File.WriteAllText(asset.PreviewPath,"preview");
            asset.PreviewSha256=SafeFiles.HashFile(asset.PreviewPath);
            var updated=ProjectOrganizer.Run(project);string group=Path.Combine(dest,ProjectOrganizer.Folder,"立绘");
            if(updated.Issues.Count!=0 || File.ReadAllText(Path.Combine(group,"sprite.tlg"))!="raw" ||
                File.ReadAllText(Path.Combine(group,"sprite.png"))!="preview")throw new Exception("旧格式路径影响新预览导出");
        });
        test("补提排序更早的同名来源时既有整理路径和内容保持稳定",()=>{
            string dest=Path.Combine(root,"补提命名稳定性");
            Directory.CreateDirectory(dest);
            var project=new ProjectSession{Root=dest,Document=new(){Engine="Kirikiri / XP3"}};
            string organized=Path.Combine(dest,ProjectOrganizer.Folder);
            void Add(string package,string content){
                const string name="same.bin";
                string relative=package+"/"+name;
                string raw=SafeFiles.Child(dest,"资源/"+relative);
                Directory.CreateDirectory(Path.GetDirectoryName(raw)!);
                File.WriteAllText(raw,content);
                project.Assets.Add(new(){Id=relative,Package=package,Name=name,Kind="other",Category="其他",
                    RawPath=raw,Sha256=SafeFiles.HashFile(raw)});
            }
            Dictionary<string,string> Outputs(){
                var paths=new Dictionary<string,string>();
                foreach(string row in File.ReadLines(Path.Combine(organized,"资源清单.jsonl"))){
                    using var json=System.Text.Json.JsonDocument.Parse(row);
                    var item=json.RootElement;
                    paths.Add(item.GetProperty("id").GetString()!,item.GetProperty("output").GetString()!);
                }
                return paths;
            }
            const string late="z.xp3/same.bin",early="a.xp3/same.bin";
            Add("z.xp3","original bytes");
            var first=ProjectOrganizer.Run(project);
            string original=Outputs()[late],originalPath=Path.Combine(organized,original);
            if(first.Assets!=1||first.Issues.Count!=0||Path.GetFileName(original)!="same.bin"||
               File.ReadAllText(originalPath)!="original bytes")throw new Exception("首次整理缺少既有来源");
            DateTime stamp=File.GetLastWriteTimeUtc(originalPath);
            Add("a.xp3","new distinct bytes");
            var second=ProjectOrganizer.Run(project);
            var paths=Outputs();
            if(second.Assets!=2||second.Issues.Count!=0||paths.Count!=2||paths[late]!=original||paths[early]==original||
                File.ReadAllText(originalPath)!="original bytes"||File.GetLastWriteTimeUtc(originalPath)!=stamp||
                File.ReadAllText(Path.Combine(organized,paths[early]))!="new distinct bytes")
                throw new Exception("补提改变了既有文件或混淆了两个来源");
            var third=ProjectOrganizer.Run(project);
            var again=Outputs();
            if(third.Assets!=2||third.Issues.Count!=0||again.Count!=2||again[early]!=paths[early]||again[late]!=original||
                File.ReadAllText(originalPath)!="original bytes"||File.GetLastWriteTimeUtc(originalPath)!=stamp||
                File.ReadAllText(Path.Combine(organized,again[early]))!="new distinct bytes"||
                Directory.GetFiles(Path.GetDirectoryName(originalPath)!,"*.bin").Length!=2)
                throw new Exception("重复整理产生新路径或文件内容变化");
        });

        test("分类目录使用预览、保留同名文件、分别导出配音候选与确认引用",()=>{
            string dest=Path.Combine(root,"分类验证");Directory.CreateDirectory(dest);
            var p=new ProjectSession{Root=dest,Document=new(){Engine="AVG32"}};
            AssetRecord Asset(string source,string name,string kind,string category){
                string file=SafeFiles.Child(dest,"资源/"+source);Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file,source);var a=new AssetRecord{Id=source,Package=source,RawPath=file,Name=name,Kind=kind,Category=category,Sha256=SafeFiles.HashFile(file)};
                p.Assets.Add(a);return a;
            }
            var voice=Asset("DAT/00/0001.wav","0001.wav","audio","其他音频");
            var second=Asset("DAT/01/0001.wav","0001.wav","audio","其他音频");
            Asset("BGM/Track02.wav","Track02.wav","audio","其他音频");
            var cg=Asset("PDT/CGAY01.pdt","CGAY01.pdt","image","其他图像");
            cg.PreviewPath=Path.Combine(dest,"CGAY01.png");File.WriteAllText(cg.PreviewPath,"decoded");
            var duplicate=Asset("patch/CGAY01.pdt","CGAY01.pdt","image","其他图像");
            duplicate.PreviewPath=Path.Combine(dest,"patch","CGAY01.png");Directory.CreateDirectory(Path.GetDirectoryName(duplicate.PreviewPath)!);
            File.WriteAllText(duplicate.PreviewPath,"patched");
            p.Lines.Add(new(){Id="line1",Original="测试",SourceScript="scene/test.bso",VoicePaths=[voice.RawPath]});
            p.Lines.Add(new(){Id="line2",Original="候选测试",SourceScript="scene/test.bso",VoiceCandidatePath=second.RawPath});
            string organized=Path.Combine(dest,ProjectOrganizer.Folder);
            var report=ProjectOrganizer.Run(p);
            if(report.Assets!=5||report.CandidateVoice!=1||report.ConfirmedVoice!=1||report.Issues.Count!=0)throw new Exception("整理漏项");
            var images=Directory.GetFiles(Path.Combine(organized,"其他图像"),"*.png");
            if(images.Length!=2||!images.Select(File.ReadAllText).ToHashSet().SetEquals(["decoded","patched"]))throw new Exception("同名资源或预览丢失");
            if(!File.Exists(Path.Combine(organized,"语音","01","0001.wav"))||!File.Exists(Path.Combine(organized,"音乐","Track02.wav")))throw new Exception("音频分组错误");
            var readable=File.ReadAllText(Path.Combine(organized,"文案","test.txt"));
            if(!readable.Contains("原语音　语音")||!readable.Contains("候选配音　语音"))throw new Exception("文案漏掉语音对应");
            string modified=Path.Combine(organized,"语音","00","0001.wav");File.WriteAllText(modified,"用户编辑");
            var repeat=ProjectOrganizer.Run(p);
            if(repeat.Issues.Count!=1||File.ReadAllText(modified)!="用户编辑"||File.ReadAllText(voice.RawPath)!="DAT/00/0001.wav")throw new Exception("修改保护失败");
            if(Directory.GetFiles(Path.Combine(organized,"其他图像")).Length!=2)throw new Exception("重复整理增加文件");
        });
    }
}