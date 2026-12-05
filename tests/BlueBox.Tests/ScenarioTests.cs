using System.IO;
using System.Text;
using BlueBox.Core;

internal static class ScenarioTests
{
    internal static void Run(string root,Action<string,Action> test)
    {
        test("陌生作品用脚本内容选择编码和布局，同名、缺失语音分别报告",()=>{
            _=DataJson.Japanese;
            var folder=Path.Combine(root,"改名的作品");
            Directory.CreateDirectory(folder);
            var p=new ProjectSession{Root=folder,Document=new(){Engine="AVG32",Title="arbitrary"}};
            void Add(string name,string package,string kind,byte[] bytes){
                string path=SafeFiles.Child(folder,package+"/"+name);Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path,bytes);p.Assets.Add(new(){Name=name,Id=package+"/"+name,Package=package,Kind=kind,RawPath=path,Sha256=SafeFiles.HashFile(path)});
            }
            foreach(var cp in new[]{936,950}){
                bool indexed=cp==936;int marks=indexed?8:0;
                using var s=new MemoryStream();using var w=new BinaryWriter(s);
                var header=new byte[99+4*marks];"TPC32"u8.CopyTo(header);BitConverter.GetBytes(marks).CopyTo(header,24);w.Write(header);
                string[] keys=["0/1111","0/9999","0/2222"];
                for(int i=0;i<3;i++){
                    w.Write((byte)14);w.Write((byte)48);w.Write(Encoding.ASCII.GetBytes(keys[i]));w.Write((byte)0);w.Write((byte)255);
                    if(indexed)w.Write(i);w.Write(Encoding.GetEncoding(cp).GetBytes("【小明】你好。"));w.Write((byte)0);w.Write((byte)1);
                }
                Add("chapter"+cp+".bin","bundle", "other",s.ToArray());
            }
            Add("one.wav","moved/0/1111.wav","audio",[1]);Add("two.wav","moved/0/2222.wav","audio",[2]);Add("alt.ogg","patch/0/2222.ogg","audio",[3]);
            var r=ProjectTextService.Run(p);
            if(r.Errors.Count!=0||r.DisplayFragments!=6||r.VoiceBindings!=2||p.Lines.Any(l=>l.Speaker!="小明"||l.Original!="你好。") ||
               p.Lines.Count(l=>l.VoiceStatus=="missing-reference")!=2||p.Lines.Count(l=>l.VoiceStatus=="ambiguous-reference")!=2)throw new Exception("变体选择或引用消歧错误");
            ResourceGroups.Apply(p);if(p.Assets.Count(a=>a.BrowseCategory=="剧情脚本")!=2||p.Assets.Single(a=>a.Name=="one.wav").BrowseCategory!="语音")throw new Exception("脚本证据未进入分类");
        });
        test("无角色标记的旁白可独立探测，编码证据不足的作品保留待核对",()=>{
            var rootPath=Path.Combine(root,"无姓名和配音的作品");Directory.CreateDirectory(rootPath);
            var session=new ProjectSession{Root=rootPath,Document=new(){Engine="AVG32"}};
            var scene=Path.Combine(rootPath,"first.bin");
            var content=new List<byte>(new byte[99]);
            for(int i=0;i<5;i++)content[i]="TPC32"u8[i];
            for(int i=0;i<4;i++){content.Add(255);content.AddRange(Encoding.GetEncoding(950).GetBytes("今天很好。"));content.Add(0);content.Add(1);}
            File.WriteAllBytes(scene,content.ToArray());session.Assets.Add(new(){Id="first",Name="first.bin",RawPath=scene,Sha256=SafeFiles.HashFile(scene)});
            var r=ProjectTextService.Run(session);
            if(r.DisplayFragments!=4||r.VoiceBindings!=0||session.Lines[0].Original!="今天很好。")throw new Exception("无姓名的旁白没有正确解码");
            var empty=Path.Combine(root,"证据不足");Directory.CreateDirectory(empty);session=new(){Root=empty,Document=new(){Engine="AVG32"}};
            var bytes=content.Take(99).Concat(new byte[]{255,65,66,67,0,1}).ToArray();
            scene=Path.Combine(empty,"other.bin");File.WriteAllBytes(scene,bytes);session.Assets.Add(new(){Id="other",Name="other.bin",RawPath=scene,Sha256=SafeFiles.HashFile(scene)});
            var unresolved=ProjectTextService.Run(session);
            if(unresolved.Errors.Count!=1||unresolved.DisplayFragments!=0||session.Document.TextSupport!="unavailable")throw new Exception("编码证据不足时冒充成功");
        });
        test("Bruns 改名脚本、UTF8 角色标记和直接配音，跨指令不串音",()=>{
            var folder=Path.Combine(root,"另一部Bruns");Directory.CreateDirectory(folder);
            var p=new ProjectSession{Root=folder,Document=new(){Engine="Bruns / EENC"}};
            string audio=Path.Combine(folder,"take_1.ogg");File.WriteAllBytes(audio,[1]);
            p.Assets.Add(new(){Name="take_1.ogg",Id="unknown/take_1.ogg",RawPath=audio,Package="unexpected",Kind="audio"});
            string scenario=Path.Combine(folder,"opening.dat");
            File.WriteAllText(scenario,"(a3:call-user-func 3024 \"take_1.ogg\")\n(a3:send-string \"[$B明$K]こんにちは$N\" 1)\n(a3:call-user-func 3024 \"take_1.ogg\")\n(a3:jump 8)\n(a3:send-string \"次の文\" 2)\n",new UTF8Encoding(true));
            p.Assets.Add(new(){Id="section/opening.dat",Name="opening.dat",RawPath=scenario,Kind="other",Sha256=SafeFiles.HashFile(scenario)});
            var report=ProjectTextService.Run(p);
            if(report.VoiceBindings!=1 || p.Lines.Count!=2 || p.Lines[0].Original!="こんにちは" || p.Lines[0].Speaker!="明" ||
               !p.Lines[0].VoicePaths.SequenceEqual([audio]) || p.Lines[1].VoicePaths.Count!=0)throw new Exception("直接引用、显示文本或控制流边界有误");
        });
        test("熟悉引擎的带密钥 KIF 仍然识别，但不能宣称可提取",()=>{
            var folder=Path.Combine(root,"KIF不同变体");Directory.CreateDirectory(folder);
            var data=new byte[88];"KIF\0"u8.CopyTo(data);BitConverter.GetBytes(1).CopyTo(data,4);"__key__.dat\0"u8.CopyTo(data.AsSpan(8));BitConverter.GetBytes(80).CopyTo(data,72);BitConverter.GetBytes(8).CopyTo(data,76);
            File.WriteAllBytes(Path.Combine(folder,"arbitrary.bin"),data);
            var candidate=new GameScanner().Scan(folder).Candidates.Single();
            if(candidate.EngineId!="catsystem2"||candidate.CanExtract||!candidate.Warnings.Any(w=>w.Contains("密钥")))throw new Exception("把格式识别误报为提取支持");
        });
    }
}