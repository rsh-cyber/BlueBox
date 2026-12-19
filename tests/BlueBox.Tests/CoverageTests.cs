using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Desktop;
using BlueBox.Core;

internal static class CoverageTests
{
    private static byte[] Chunk(string id,byte[] bytes){
        using var buffer=new MemoryStream();
        using var w=new BinaryWriter(buffer);
        w.Write(Encoding.ASCII.GetBytes(id));w.Write((long)bytes.Length);w.Write(bytes);
        return buffer.ToArray();
    }
    private static void Archive(string path,params (string Name,bool Valid)[] files){
        using var index=new MemoryStream();using var data=new MemoryStream();
        foreach(var (name,valid) in files){
            byte[] raw=[1,2,3];long offset=19+data.Position;data.Write(raw);
            using var info=new MemoryStream();
            using(var fields=new BinaryWriter(info,Encoding.Unicode,true)){
                fields.Write(0);fields.Write(3L);fields.Write(3L);fields.Write((ushort)name.Length);fields.Write(Encoding.Unicode.GetBytes(name));
            }
            using var seg=new MemoryStream();
            using(var fields=new BinaryWriter(seg,Encoding.Unicode,true)){
                fields.Write(0);fields.Write(offset);fields.Write(3L);fields.Write(3L);
            }
            using var row=new MemoryStream();
            row.Write(Chunk("info",info.ToArray()));row.Write(Chunk("segm",seg.ToArray()));
            row.Write(Chunk("adlr",BitConverter.GetBytes(valid?0x000d0007u:0u))); // Adler32(01 02 03).
            index.Write(Chunk("File",row.ToArray()));
        }
        using var output=File.Create(path);using var writer=new BinaryWriter(output);
        writer.Write(new byte[]{0x58,0x50,0x33,13,10,32,10,26,139,103,1});
        writer.Write(19L+data.Length);writer.Write(data.ToArray());writer.Write((byte)0);writer.Write(index.Length);writer.Write(index.ToArray());
    }
    internal static void RunUi(string root,Action<string,Action> test,Action<MainWindow> untilIdle)
    {
        test("结果页路线与选项可筛选，补丁待核对段不计入原版剧情",()=>{
            var p=new ProjectSession{Root=root,Document=new(){Engine="Kirikiri / XP3",Title="路线筛选验证",ScenarioRoutes=new(){{"b","共通"},{"a","角色"}}}};
            p.Lines=[new(){Id="a",SourceScript="a",Original="分支",NativeSection="选项「选择」"},new(){Id="b",SourceScript="b",Original="开场"},
                new(){Id="test",SourceScript="menu",Kind="test-text"},new(){Id="c",SourceScript="patch",PatchOnly=true}];
            var w=new MainWindow(true,Path.Combine(root,"路线筛选设置.json"));
            try{
                w.DisplaySession(p);
                ((Button)w.FindName("StoryFilterButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var route=(ComboBox)w.FindName("RoutePicker");route.SelectedItem="角色";
                var line=((ListBox)w.FindName("StoryList")).Items.Cast<DialogueLine>().Single();
                if(route.Visibility!=Visibility.Visible || line.ScriptSequence!=2 || !line.SequenceLabel.Contains("选项「选择」") || !((TextBlock)w.FindName("TextStat")).Text.StartsWith("2 "))throw new Exception("路线与正文计数错误");
            }finally{w.Close();}
        });
        test("旧项目重新整理时重读脚本并刷新分类",()=>{
            var p=new ProjectSession{Root=Path.Combine(root,"旧项目文案升级"),Document=new(){Engine="Kirikiri / XP3",OrganizerRevision=10}};
            var path=SafeFiles.Child(p.Root,"table.ks");
            p.Assets.Add(new(){Name="table.ks",Id="data/table.ks",Package="data",Kind="script",RawPath=path,Sha256=SafeFiles.WriteNew(path,"(const) [\n  void,\n  123\n]"u8.ToArray())});
            p.Lines=[new(){Original="123",SourceScript="data/table.ks"}];
            var w=new MainWindow(true,Path.Combine(root,"旧项目升级设置.json"));
            try{
                w.DisplaySession(p);
                ((Button)w.FindName("OrganizeAgain")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                untilIdle(w);
                if(p.Document.KagTextRevision!=ProjectTextService.KagRevision || p.Lines.Count!=4 || p.Lines.Any(l=>l.IsStoryText) || !File.Exists(Path.Combine(p.Root,ProjectOrganizer.Folder,"脚本资料","table.txt")))throw new Exception("重新整理仍使用旧文案");
            }finally{w.Close();}
        });
        test("角色筛选保留脚本序号，清除筛选恢复全文",()=>{
            var p=new ProjectSession{Root=root,Document=new(){Engine="AVG32",Title="角色顺序验证"}};
            p.Lines=[
                new(){Id="c",SourceScript="SEEN10.TXT",ScriptOffset=2,Original="第三",Speaker="甲"},
                new(){Id="b",SourceScript="SEEN2.TXT",ScriptOffset=20,Original="第二",Speaker="乙"},
                new(){Id="a",SourceScript="SEEN2.TXT",ScriptOffset=2,Original="第一",Speaker="甲"}];
            var window=new MainWindow(true,Path.Combine(root,"角色筛选设置.json"));
            try {
                window.DisplaySession(p);
                ((Button)window.FindName("StoryFilterButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var picker=(ComboBox)window.FindName("SpeakerPicker");
                var list=(ListBox)window.FindName("StoryList");
                picker.SelectedItem="甲";
                if(picker.Visibility!=Visibility.Visible || !list.Items.Cast<DialogueLine>().Select(l=>l.ScriptSequence).SequenceEqual([1,3]))
                    throw new Exception("筛选后顺序或说话人错误");
                picker.SelectedIndex=0;
                if(!list.Items.Cast<DialogueLine>().Select(l=>l.Id).SequenceEqual(["a","b","c"]))throw new Exception("恢复全文失败");
            } finally {window.Close();}
        });
        test("剧情、配音和辅助文案可分别浏览并按来源筛选",()=>{
            var window=new MainWindow(true,Path.Combine(root,"辅助文案筛选设置.json"));
            try{
                var session=new ProjectSession{Root=root,Document=new(){Imported=true},Lines=[
                    new(){Original="本篇",VoicePaths=["main.wav"]},
                    new(){Kind="system-text",Original="界面提示",VoicePaths=["notice.wav"]},
                    new(){Kind="test-text",Original="占位对白",VoiceCandidatePath="test.wav"}]};
                window.DisplaySession(session);
                var list=(ListBox)window.FindName("StoryList");
                var groups=(ComboBox)window.FindName("CategoryPicker");
                void Expect(string value){
                    if(list.Items.Count!=1 || ((DialogueLine)list.Items[0]).Original!=value)throw new Exception("文案筛选错误 "+value);
                }
                ((Button)window.FindName("StoryFilterButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Expect("本篇");
                groups.SelectedItem="有配音的台词";Expect("本篇");
                groups.SelectedItem="界面文案";Expect("界面提示");
                groups.SelectedItem="测试文案";Expect("占位对白");
                if(groups.Items.Contains("候选配音的台词"))throw new Exception("测试配音被计入剧情。");
                session.Lines.RemoveAll(l=>!l.IsStoryText);window.DisplaySession(session);
                if(groups.Items.Contains("界面文案") || groups.Items.Contains("测试文案"))throw new Exception("空分组仍在显示。");
            }finally{window.Close();}
        });
        test("从既有项目复查原游戏并在同一位置补提，原目录丢失或只读时停用入口",()=>{
            string source=Path.Combine(root,"界面补提来源"), output=Path.Combine(root,"界面补提项目");
            Directory.CreateDirectory(source);Directory.CreateDirectory(output);
            Archive(Path.Combine(source,"new.xp3"),("story.dat",true));
            var p=new ProjectSession{Root=output,Document=new(){Engine="Kirikiri / XP3",Title="旧项目",SourceRoot=source,Status="提取完成，部分能力待支持"}};
            DataJson.Save(p.ProjectFile,p.Document);
            var window=new MainWindow(true,Path.Combine(root,"补提按钮设置.json"));
            try{
                window.DisplaySession(p);
                var button=(Button)window.FindName("RecheckButton");
                if(!button.IsEnabled || button.Visibility!=Visibility.Visible)throw new Exception("原生项目未显示复查入口。");
                int confirmations=0;
                window.ConfirmLegacyRecheck=()=>++confirmations==2;
                void ChooseResume(){
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    var menu=button.ContextMenu!;
                    if(!menu.IsOpen)throw new Exception("复查按钮未展开选择菜单。");
                    var resume=menu.Items.OfType<MenuItem>().Single(item=>item.Tag as string=="resume");
                    menu.IsOpen=false;
                    resume.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    untilIdle(window);
                }
                string before=File.ReadAllText(p.ProjectFile);
                ChooseResume();
                if(confirmations!=1 || File.ReadAllText(p.ProjectFile)!=before || ProjectRepository.Open(output).Assets.Count!=0)
                    throw new Exception("旧项目取消补提后内容已改变或未按要求确认。");
                ChooseResume();
                if(confirmations!=2)throw new Exception("旧项目二次补提没有再次确认。");
                var saved=ProjectRepository.Open(output);
                if(saved.Assets.Count!=1 || saved.Document.PackageCoverage.Single().Exported!=1 || window.CurrentSession?.Root!=output)
                    throw new Exception("按钮未在原项目落地复查结果。");
                p.Document.Imported=true;window.DisplaySession(p);
                if(button.IsEnabled||button.Visibility==Visibility.Visible)throw new Exception("只读导入项目允许修改。");
                p.Document.Imported=false;p.Document.SourceRoot=Path.Combine(root,"不存在的来源");window.DisplaySession(p);
                if(button.IsEnabled||button.Visibility==Visibility.Visible)throw new Exception("不存在的输入目录仍可复查。");
            } finally{window.Close();}
        });
    }

    internal static void Run(string root,Action<string,Action> test)
    {
        test("剧情换分类归档未改旧文本，保留编辑与无归属文件，中断后重试不重复生成",()=>{
            string dir=Path.Combine(root,"文案换分类");Directory.CreateDirectory(dir);
            var p=new ProjectSession{Root=dir};
            p.Lines.AddRange([
                new(){Id="001",Original="系统说明",SourceScript="help.ks"},
                new(){Id="002",Original="测试对白",SourceScript="test.ks"}]);
            string result=Path.Combine(dir,ProjectOrganizer.Folder),oldHelp=Path.Combine(result,"文案","help.txt");
            string oldTest=Path.Combine(result,"文案","test.txt"),unowned=Path.Combine(result,"文案","untracked.txt");
            ProjectOrganizer.Run(p);
            string originalHelp=File.ReadAllText(oldHelp);
            File.WriteAllText(oldTest,"手动编辑的旁注");File.WriteAllText(unowned,"未登记的人工文件");
            p.Lines[0].Kind="system-text";p.Lines[1].Kind="test-text";
            var report=ProjectOrganizer.Run(p);
            string hist=Path.Combine(dir,"诊断","整理历史"),helpFile=Path.Combine(result,"界面文案","help.txt");
            if(File.Exists(oldHelp) || File.ReadAllText(Directory.GetFiles(hist,"help.txt",SearchOption.AllDirectories).Single())!=originalHelp ||
               File.ReadAllText(oldTest)!="手动编辑的旁注" || !report.Issues.Any(x=>x.Contains("旧分类文案已被编辑")) ||
               File.ReadAllText(unowned)!="未登记的人工文件")throw new Exception("旧分类文案或用户编辑处理错误。");
            // Publish the text bytes of an interrupted pass without committing its final state.
            string published=File.ReadAllText(helpFile).Replace("系统说明","中间状态");
            File.WriteAllText(helpFile,published);
            DataJson.Save(Path.Combine(result,".generated.pending.json"),new Dictionary<string,string>{
                [Path.GetRelativePath(result,helpFile)]=SafeFiles.HashFile(helpFile)});
            p.Lines[0].Original="最终状态";ProjectOrganizer.Run(p);ProjectOrganizer.Run(p);
            if(!File.ReadAllText(helpFile).Contains("最终状态") || File.ReadAllText(oldTest)!="手动编辑的旁注" ||
               Directory.GetFiles(hist,"*.txt",SearchOption.AllDirectories).Length!=1 ||
               Directory.GetFiles(Path.Combine(result,"界面文案"),"*.txt").Length!=1 ||
               Directory.GetFiles(Path.Combine(result,"测试文案"),"*.txt").Length!=1 ||
               File.Exists(Path.Combine(result,".generated.pending.json")))throw new Exception("重试导致文件重复、误判或编辑丢失。");
        });
        test("Cx 配置可恢复无格式载荷，同时验证前段零修正和后段两个指定位置",()=>{
            // The verified movie supplies the Cx masks for this Adler value. A synthetic
            // buffer with the same Adler exercises the decoder without shipping game data.
            byte[] clear=new byte[65521];Array.Fill(clear,(byte)255,0,247);clear[32506]=22;
            byte[] stored=(byte[])clear.Clone();
            for(int i=0;i<stored.Length;i++)stored[i]^=(byte)(i<1273?1:0x43);
            stored[0x84ea]^=0xf8;stored[0xf843]^=0xea;
            string dir=Path.Combine(root,"Cx 算术向量");Directory.CreateDirectory(dir);
            Xp3MappedTests.WriteMappedPackage(Path.Combine(dir,"data.xp3"),("movie-vector.fixture",clear,stored));
            var game=new GameScanner().Scan(dir).Candidates.Single(c=>c.EngineId=="kirikiri");
            var project=new ExtractionService().Extract(game,Path.Combine(root,"Cx 算术结果"));
            if(!File.ReadAllBytes(project.Assets.Single().RawPath).SequenceEqual(clear))
                throw new Exception("Cx 还原与独立校验的向量不符。");
        });
        test("目录可读而全部主体校验失败仍能启动；启动脚本、临时文件和散装场景不虚增覆盖",()=>{
            var directory=Path.Combine(root,"混合覆盖来源");Directory.CreateDirectory(directory);
            Archive(Path.Combine(directory,"alpha.xp3"),("startup.tjs",true),("actors/body.bin",false));
            Archive(Path.Combine(directory,"beta.xp3"),("a.dat",false));
            File.WriteAllBytes(Path.Combine(directory,"KrkrzTempWorker_a001001122334455.xp3"),[0x58,0x50,0x33,13,10,32,10,26,139,103,1,0,0,0,0,0,0,0,0]);
            var candidate=new GameScanner().Scan(directory).Candidates.Single();
            if(!candidate.CanStart || candidate.CanExtract || candidate.Packages.Count!=2 || candidate.PackageCoverage.Count(p=>p.Temporary)!=1)
                throw new Exception("主体抽验失败、临时文件或完整目录的执行资格错误。");
            var project=new ExtractionService().Extract(candidate,Path.Combine(root,"混合覆盖结果"));
            project.Assets.Add(new(){Name="scene.scn",Package="ProjectDir",Kind="script"});
            PackageCoverage.Complete(candidate,project); ProjectTextService.RefreshStages(project);
            var main=project.Document.PackageCoverage.Where(p=>!p.Temporary).ToList();
            if(main.Sum(p=>p.DirectoryEntries)!=3 || main.Sum(p=>p.Exported)!=1 || main.Sum(p=>p.ExportedContent)!=0 ||
               main.Sum(p=>p.Unexported)!=2 || main.Sum(p=>p.VerifiedContent)!=0 ||
               !project.Document.Status.Contains("主体封包资源未导出") || project.Document.CompletionStages[0].State!="unavailable" ||
               !File.Exists(Path.Combine(project.Root,"诊断","封包覆盖报告.json")))throw new Exception("入口文件或散装来源被算作主体提取成功。");
        });
        test("已读和未读封包分别统计，普通改名包保留覆盖，未识别同后缀单列",()=>{
            var directory=Path.Combine(root,"完整和部分封包");Directory.CreateDirectory(directory);
            Archive(Path.Combine(directory,"good.xp3"),("image.dat",true));Archive(Path.Combine(directory,"missing.xp3"),("unreadable.bin",false));
            File.WriteAllText(Path.Combine(directory,"truncated.xp3"),"damaged");
            var candidate=new GameScanner().Scan(directory).Candidates.Single(g=>g.EngineId=="kirikiri");
            if(!candidate.CanStart || !candidate.CanExtract || candidate.PackageCoverage.Count!=3)throw new Exception("漏记同目录异常封包。");
            var project=new ExtractionService().Extract(candidate,Path.Combine(root,"部分封包结果"));
            ProjectTextService.RefreshStages(project);
            var verified=project.Assets.Select(a=>a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            project.Assets.Add(new(){Id="old",Package="missing.xp3",Name="unreadable.bin"});
            PackageCoverage.Complete(candidate,project,verified);
            if(project.Document.PackageCoverage.Single(p=>p.Source=="missing.xp3") is not {Exported:0,ExistingNotVerified:1})
                throw new Exception("未通过本次校验的旧记录被计入可用。");
            if(project.Document.CompletionStages[0].State!="partial" || !project.Document.Status.Contains("部分提取"))
                throw new Exception("只读出一包仍然显示完整覆盖。");
        });
    }
}
