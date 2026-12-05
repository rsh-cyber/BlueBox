using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class DeclaredPatchTests
{
    // Exercise the same filter and preview as a user opening a real saved project.
    internal static int AuditView(string projectPath,string verifiedPairs,string output){
        _=DataJson.Japanese;
        var app=new App();app.InitializeComponent();
        var project=ProjectRepository.Open(projectPath);
        var window=new MainWindow(true,Path.Combine(Path.GetDirectoryName(output)!,"核验界面设置.json"));
        try{
            window.DisplaySession(project);
            var button=(Button)window.FindName("PatchFilterButton");
            if(button.Visibility!=Visibility.Visible)throw new InvalidDataException("找不到汉化页签。");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var list=(ListBox)window.FindName("StoryList");
            var visible=list.Items.Cast<DialogueLine>().ToArray();
            var pairs=visible.Where(l=>!l.PatchOnly).SelectMany(l=>(l.PatchReadings??[]).Select(p=>(l.SourceScript,l.SourceLine,p.Script,p.Line))).ToHashSet();
            int correct=0,total=0;
            using var keys=JsonDocument.Parse(File.ReadAllBytes(verifiedPairs));
            foreach(var item in keys.RootElement.EnumerateArray()){
                total++;var a=item[1];var b=item[2];
                if(pairs.Contains((a[0].GetString()!,a[1].GetInt32(),b[0].GetString()!,b[1].GetInt32())))correct++;
            }
            var known=visible.First(l=>!l.PatchOnly && l.PatchReadings?.Count>0);list.SelectedItem=known;
            var preview=((TextBox)window.FindName("TextPreview")).Text;
            bool shown=preview.Contains(known.Original) && preview.Contains(known.PatchReadings![0].Text);
            ((Button)window.FindName("StoryFilterButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            int pendingInOriginals=list.Items.Cast<DialogueLine>().Count(l=>l.PatchOnly);
            DataJson.Save(output,new{total,correct,confirmedVisible=pairs.Count,pendingVisible=visible.Count(l=>l.PatchOnly),pendingInOriginals,previewContainsBoth=shown});
            return total>0 && correct==total && pendingInOriginals==0 && shown?0:1;
        }finally{window.Close();}
    }

    internal static void Run(string root,Action<string,Action> test)
    {
        ProjectSession Make(string name,string evidence,bool duplicate=false,bool badAudio=false){
            string dir=Path.Combine(root,"补丁发行依据",name);
            string install=Path.Combine(dir,"发行文件");
            var project=new ProjectSession{Root=Path.Combine(dir,"输出"),Document=new(){SourceRoot=install,Engine="Kirikiri / XP3"}};
            Directory.CreateDirectory(install);Directory.CreateDirectory(project.Root);
            const string patch="更改内容37.xp3",original="第一卷.xp3";
            File.WriteAllText(Path.Combine(install,original),"输入占位");
            File.WriteAllText(Path.Combine(install,patch),"输入占位");
            foreach(var package in new[]{original,patch}){
                string path=Path.Combine(install,package);
                project.Document.SourceFingerprints[path]=SafeFiles.HashFile(path);
            }
            if(name=="changedPackage")File.AppendAllText(Path.Combine(install,patch),"另一版");
            if(evidence=="list")File.WriteAllText(Path.Combine(install,"安装说明.txt"),"汉化补丁文件清单\n"+patch);
            if(evidence is "cross" or "ambiguous" or "unrelated" or "missing"){
                string launcher=evidence=="unrelated"?"其他.exe":"译本.exe";
                File.WriteAllText(Path.Combine(install,"安装说明.txt"),"汉化启动程序【"+launcher+"】");
                if(evidence!="missing")File.WriteAllText(Path.Combine(install,"译本.exe"),"测试占位");
                File.WriteAllText(Path.Combine(install,"卸载汉化.cmd"),"@echo off\ndel 译本.exe\n"+
                    (evidence=="ambiguous"?"if exist x del ":"del ")+patch);
            }
            void Add(string package,string path,string kind,byte[] data){
                string dest=SafeFiles.Child(project.Root,package+"/"+path);
                var hash=SafeFiles.WriteNew(dest,data);
                project.Assets.Add(new(){Id=package+"/"+path,Package=package,Name=path,RawPath=dest,Kind=kind,Sha256=hash});
            }
            Add(original,"macro.ks","script","[macro name=voice][playse storage=%file][endmacro]"u8.ToArray());
            if(name!="missingMacro")Add(patch,"macros.ks","script","[macro name=voice][playse storage=%file][endmacro]"u8.ToArray());
            foreach(string id in new[]{"v001","v002"})Add(original,"voice/"+id+".wav","audio",badAudio?"OggSbroken00"u8.ToArray():DemoData.Tone());
            string Show(string label,string id,string line)=>"*"+label+"|画面\n[speaker name=花][voice file="+id+"]\n"+line+"[pl]\n";
            var jp=Show("start","v001","わたしはここにいます。")+Show("next","v002","また会えましたね。")+"朝になりました。[pl]\n";
            var zh=Show(duplicate?"start":"next","v002","我们又见面了。")+Show("start","v001","我在这里。")+"这是一个早晨。[pl]\n";
            Add(original,"scenario/part/a.ks","script",Encoding.UTF8.GetBytes(jp));Add(patch,"part/a.ks","script",Encoding.UTF8.GetBytes(zh));
            return project;
        }
        int Paired(ProjectSession p){
            var report=ProjectTextService.Run(p);
            if(report.Errors.Count>0)throw new Exception(string.Join("\n",report.Errors));
            return p.Lines.Count(l=>!l.PatchOnly && l.PatchReadings?.Count==1);
        }
        foreach(string proof in new[]{"list","cross"})
            test("任意补丁名按发行资料辨认，章节换序仍按原句归位 · "+proof,()=>{
                var p=Make(proof,proof);
                if(Paired(p)!=2 || p.Document.PatchDistributions?.Count!=1 ||
                    p.Lines.Single(x=>x.Original=="わたしはここにいます。").PatchExcerpt!="我在这里。" ||
                    p.Lines.Count(x=>x.PatchOnly)!=1)throw new Exception("未证明的旁白或按行序误配。");
                p.Document.SourceRoot=Path.Combine(p.Root,"不在本机");
                if(Paired(p)!=2)throw new Exception("离线重整未复核存档中的发行证据。");
                var saved=p.Document.PatchDistributions!.Single();
                File.WriteAllText(Path.Combine(p.Root,"诊断","补丁发行资料",saved.DocumentHash+".bin"),"指纹已改变");
                if(Paired(p)!=0)throw new Exception("篡改的缓存仍被当成发行证据。");
            });
        foreach(string scenario in new[]{"none","unrelated","ambiguous","missing","duplicate","badAudio","missingMacro","changedPackage"})
            test("补丁确认保留待核 · "+scenario,()=>{
                var p=Make(scenario,scenario is "duplicate" or "badAudio" or "missingMacro" or "changedPackage"?"list":scenario,scenario=="duplicate",scenario=="badAudio");
                if(Paired(p)!=0)throw new Exception("证据不足仍产生按句确认。");
            });
    }
}
