using System.IO;
using System.Text;
using BlueBox.Core;

internal static class BasicWorkflowTests
{
    internal static void Run(string root, Action<string,Action> test)
    {
        test("KAG 检查同名配音的真实字节，音效与不确定引用单独保留", () => {
            var p = Project(root, "同名配音");
            void Voice(string pack, string name, string bytes) => Add(p,pack,name,"audio",bytes);
            Voice("voice.xp3","same.ogg","same sound");
            Voice("vol1voice.xp3","same.ogg","same sound");
            Voice("voice.xp3","different.ogg","voice one");
            Voice("vol1voice.xp3","different.ogg","voice two");
            Voice("voice.xp3","single.ogg","one voice");
            Voice("se.xp3","bell.ogg","one effect");
            var changed=Add(p,"voice.xp3","edited.ogg","audio","as exported");
            Voice("vol1voice.xp3","edited.ogg","as exported");
            File.WriteAllText(changed.RawPath,"edited after export");
            Add(p,"data.xp3","macro.ks","script","[macro name=voice][playse storage=%file][endmacro]");
            Add(p,"data.xp3","chapter.ks","script",
                "[voice file=same]第一句。[pl]\n[voice file=different]第二句。[pl]\n"+
                "[playse storage=single]第三句。[pl]\n[playse storage=bell]第四句。[pl]\n[voice file=edited]第五句。[pl]");
            ProjectTextService.Run(p);
            var statuses=p.Lines.Select(l=>l.VoiceStatus).ToArray();
            if(!statuses.SequenceEqual(["script-equivalent-audio","ambiguous-reference","script-filename","no-direct-reference","ambiguous-reference"])
                || p.Lines.Count(l=>l.VoicePaths.Count==1)!=2 || p.Lines[0].VoiceEvidence?.Contains("SHA-256")!=true)
                throw new Exception("同名配音、文件修改或音效判定错误 "+string.Join(", ",statuses));
        });
        test("KAG 图鉴、底层和前景引用保留各自来源，重名与动态参数不确认", () => {
            var p=Project(root,"图像用途与层");
            var back=Add(p,"data.xp3","blank.png","image","img");
            var both=Add(p,"data.xp3","multi.png","image","img");
            var cg=Add(p,"data.xp3","event.png","image","img");
            var dynamic=Add(p,"data.xp3","skip.png","image","img");
            var a=Add(p,"data.xp3","v1/twin.png","image","img");
            var b=Add(p,"data.xp3","v2/twin.png","image","img");
            Add(p,"data.xp3","cglist.csv","script","event,other\ntwin,other");
            Add(p,"data.xp3","chapter.ks","script","@image layer=base storage=blank\n@image layer=base storage=multi\n"+
                "@image layer=1 storage=multi\n@image layer=base storage=twin\n@image layer=0 storage=%skip\n正文。[pl]");
            ProjectTextService.Run(p);
            var review=ResourceGroups.Apply(p);
            if(back.BrowseCategory!="背景层候选" || both.BrowseCategory!="多用途图像" || cg.BrowseCategory!="CG" ||
                dynamic.BrowseCategory!="其他图像" || a.BrowseCategory=="CG" || b.BrowseCategory=="CG" ||
                !back.CategoryEvidence.Contains("第 1 行") || review.AmbiguousImageReferences!=1 || review.ImageConflicts!=1 ||
                review.ImagesWithUsage!=3 || review.Mode!="仅规则对照")throw new Exception("图像用途来源复核错误");
        });
        test("KAG 改名图鉴宏能把背景目录内的事件 CG 分开，孤立近似图名维持原类", () => {
            var p=Project(root,"改名图鉴模板");
            var cg=Add(p,"alpha.xp3","bgimage/pr7_play.png","image","event");
            var unused=Add(p,"alpha.xp3","bgimage/pr7_unused.png","image","uncalled");
            var thumb=Add(p,"alpha.xp3","image/t030.png","image","thumbnail");
            var fake=Add(p,"alpha.xp3","bgimage/pr9_side.png","image","unregistered");
            Add(p,"alpha.xp3","setup.ks","script","[eval exp=\"tf.keys[4] = 'pr7'\"]\n[eval exp=\"tf.album_thumbnails[4] = 't030'\"]");
            Add(p,"alpha.xp3","viewer.ks","script","[image storage=\"&sf.gallery_images[tf.slot][tf.page]\" layer=3]\n"+
                "[pimage storage=\"&tf.album_thumbnails[tf.slot]\" layer=base]");
            Add(p,"alpha.xp3","helpers.ks","script","[macro name=paint_scene]\n"+
                "[eval exp=\"tf.idx = tf.keys.find(mp.pic.substring(0,3))\"]\n[if exp=\"tf.idx >= 0\"]\n"+
                "[eval exp=\"sf.gallery_images[tf.idx].add(mp.pic)\"]\n[endif]\n[image storage=%pic layer=base]\n[endmacro]");
            Add(p,"alpha.xp3","story.ks","script","[paint_scene pic=pr7_play]\n[paint_scene pic=pr9_side]\n[paint_scene pic=%which]\n正文。[pl]");
            ProjectTextService.Run(p);ResourceGroups.Apply(p);
            if(cg.BrowseCategory!="CG" || thumb.BrowseCategory!="CG 缩略图" || unused.BrowseCategory!="背景" ||
                fake.BrowseCategory!="背景" || !cg.CategoryEvidence.Contains("helpers.ks") || !cg.CategoryEvidence.Contains("viewer.ks"))
                throw new Exception("图鉴登记、显示或调用未交叉核对");
        });
        test("KAG 直达章节按终点排序，分支和循环独立保留", () => {
            var p=Project(root,"KAG章节");
            Add(p,"data.xp3","second.ks","script","[speaker name=乙]二。[pl]");
            Add(p,"data.xp3","first.ks","script","[speaker name=甲]一。[pl]\n@jump storage=second.ks");
            Add(p,"data.xp3","conditional.ks","script","三。[pl]\n@jump storage=first.ks cond=flag");
            Add(p,"data.xp3","cycle_a.ks","script","四。[pl]\n@jump storage=cycle_b.ks");
            Add(p,"data.xp3","cycle_b.ks","script","五。[pl]\n@jump storage=cycle_a.ks");
            ProjectTextService.Run(p);
            DialogueOrder.Apply(p);
            var sequence=p.Lines.Select(l=>Path.GetFileName(l.SourceScript));
            if(!sequence.SequenceEqual(["first.ks","second.ks","conditional.ks","cycle_a.ks","cycle_b.ks"]) ||
                p.Document.KagLayout!.NextScene.ContainsKey("data.xp3/conditional.ks") ||
                p.Lines[1].DisplaySpeaker!="乙" || p.Lines[1].ScriptSequence!=2)throw new Exception("推断了缺少证据的剧情次序");
        });
        test("未知主包旁改名 NWK 依目录和轨道试读，伪造数据不能通过", () => {
            string src=Path.Combine(root,"改名 NWK");Directory.CreateDirectory(src);
            File.WriteAllBytes(Path.Combine(src,"main.pak"),new byte[80]);
            byte[] pcm=new byte[48];
            BitConverter.GetBytes((short)1).CopyTo(pcm,0);BitConverter.GetBytes((short)16).CopyTo(pcm,2);
            BitConverter.GetBytes(44100).CopyTo(pcm,4);BitConverter.GetBytes(-1).CopyTo(pcm,8);
            BitConverter.GetBytes(4).CopyTo(pcm,20);pcm[44]=77;
            string side=Path.Combine(src,"voices.dat");
            using(var writer=new BinaryWriter(File.Create(side))){
                writer.Write(1);writer.Write(48);writer.Write(16);writer.Write(707);writer.Write(pcm);
            }
            var game=new GameScanner().Scan(src).Candidates.Single(c=>c.CanExtract);
            var p=new ExtractionService().Extract(game,Path.Combine(root,"改名 NWK 结果"));
            ResourceGroups.Apply(p);
            if(p.Assets.Count(a=>a.BrowseCategory=="语音" && File.ReadAllBytes(a.RawPath).AsSpan(44).SequenceEqual(pcm.AsSpan(44)))!=1 ||
                !p.Document.PackageCoverage.Any(row=>row.Format=="NWK" && row.Exported==1) ||
                !p.Document.PackageCoverage.Any(row=>row.Source=="main.pak" && !row.DirectoryReadable))throw new Exception("改名配音或主体覆盖率有误");
            var invalid=File.ReadAllBytes(side);BitConverter.GetBytes(int.MaxValue).CopyTo(invalid,8);
            File.WriteAllBytes(side,invalid);
            if(new GameScanner().Scan(src).Candidates.Any(c=>c.PackageReaders.ContainsKey(side)))
                throw new Exception("接受了越界的语音目录");
        });
    }

    private static ProjectSession Project(string root,string name)
    {
        string folder=Path.Combine(root,name);Directory.CreateDirectory(folder);
        return new ProjectSession{Root=folder,Document=new(){Engine="Kirikiri / XP3"}};
    }

    private static AssetRecord Add(ProjectSession project,string package,string name,string kind,string contents)
    {
        string id=package+"/"+name;
        string path=SafeFiles.Child(project.Root,id);
        var asset=new AssetRecord{Id=id,Package=package,Name=name,Kind=kind,RawPath=path,
            Category=kind switch{"image"=>"其他图像","audio"=>"其他音频",_=>"脚本与文案"},
            Sha256=SafeFiles.WriteNew(path,Encoding.UTF8.GetBytes(contents))};
        project.Assets.Add(asset);
        return asset;
    }
}
