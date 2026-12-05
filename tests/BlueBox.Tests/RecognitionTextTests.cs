using System.Text;
using System.IO;
using BlueBox.Core;
using BlueBox.Desktop;
using System.Windows;
using System.Windows.Controls;

internal static class RecognitionTextTests
{
    private static void Check(bool ok,string message){if(!ok)throw new Exception(message);}
    private static void Throws<T>(Action action) where T:Exception {try{action();}catch(T){return;}throw new Exception("Expected "+typeof(T).Name);}
    public static string Root="";
    public static string Unknown="",Cat="",Avg="",Bruns="";
    public static void Run(string root,Action<string,Action> test)
    {
        Root=Path.Combine(root,"新增能力");Directory.CreateDirectory(Root);
        string Folder(string name){var p=Path.Combine(Root,name);Directory.CreateDirectory(p);return p;}
        Unknown=Folder("未知引擎");
        File.WriteAllBytes(Path.Combine(Unknown,"game.exe"),Pe([]));
        File.WriteAllBytes(Path.Combine(Unknown,"data.newformat"),new byte[70000]);
        test("未知引擎保留程序和大型资源候选，不伪装支持",()=>{
            var s=new GameScanner().Scan(Unknown);var c=s.Candidates.Single();
            Check(c.EngineId=="unknown"&&c.Confidence=="unknown"&&!c.CanExtract,"未知候选状态错误");
            Check(Path.GetFileName(c.RecommendedExe)=="game.exe"&&c.ResourceFileExamples.Contains("data.newformat"),"遗漏入口/资源线索");
            Check(c.Evidence.Count>0&&c.Stages.Any(t=>t.Name=="资源提取"&&t.State=="partial"),"缺少依据与范围");
        });
        test("未知引擎从内嵌、zlib 和 ZIP 内容恢复相同 WAV",()=>{
            var folder=Folder("未知压缩资源");
            byte[] wave=DemoData.Tone();
            byte[] blob=new byte[wave.Length+65536];wave.CopyTo(blob,64);
            File.WriteAllBytes(Path.Combine(folder,"data.misc"),blob);
            using(var file=File.Create(Path.Combine(folder,"audio.blob")))
            using(var compressed=new System.IO.Compression.ZLibStream(file,System.IO.Compression.CompressionLevel.Fastest))compressed.Write(wave);
            using(var zip=System.IO.Compression.ZipFile.Open(Path.Combine(folder,"audio.other"),System.IO.Compression.ZipArchiveMode.Create)){
                using var stream=zip.CreateEntry("scene/sample.dat").Open();stream.Write(wave);
            }
            var detected=new GameScanner().Scan(folder).Candidates.Single();
            var session=new ExtractionService().Extract(detected,Path.Combine(Root,"未知试提取输出"));
            Check(detected.CanTrial&&!detected.CanExtract&&session.Assets.Count==3,"试提取没有真实还原三种来源");
            Check(session.Assets.All(a=>File.ReadAllBytes(a.RawPath).SequenceEqual(wave)),"媒体内容不符");
            Check(session.Assets.Any(a=>a.Offset==64),"嵌入资源偏移不符");
        });
        test("未知引擎假 RIFF 和损坏 PNG 不导出",()=>{
            var f=Folder("伪媒体");byte[] blob=new byte[70000];"RIFF"u8.CopyTo(blob);"WAVE"u8.CopyTo(blob.AsSpan(8));
            File.WriteAllBytes(Path.Combine(f,"archive.bin"),blob);
            var result=new ExtractionService().Extract(new GameScanner().Scan(f).Candidates.Single(),Path.Combine(Root,"无命中结果"));
            Check(result.Assets.Count==0&&result.Document.Status.Contains("未提取"),"空结果误报成功");
            File.WriteAllBytes(Path.Combine(f,"archive.bin"),new byte[64].Concat(DemoData.Tone()).ToArray());
            var fallback=new GameScanner().Scan(f).TrialFolder;
            Check(fallback!=null && new ExtractionService().Extract(fallback,Path.Combine(Root,"无入口试提取")).Assets.Count==1,"无入口时未能尝试提取");
        });
        test("无程序的大型未知资源也保留分析入口",()=>{
            var f=Folder("只有资源");File.WriteAllBytes(Path.Combine(f,"anything.xyz"),new byte[70000]);
            var c=new GameScanner().Scan(f).Candidates.Single();Check(c.EntryKind=="resources"&&c.EngineId=="unknown","遗漏资源目录");
        });
        test("安装器不能凭有效 PE 伪装游戏",()=>{
            var f=Folder("安装器");File.WriteAllBytes(Path.Combine(f,"install.exe"),Pe([]));
            File.WriteAllBytes(Path.Combine(f,"setup.dat"),new byte[70000]);File.WriteAllBytes(Path.Combine(f,"pack.dat"),new byte[70000]);
            Check(new GameScanner().Scan(f).Candidates.Count==0,"误识别安装分发");
        });
        Cat=Folder("Cat格式");
        var kif=new byte[100];"KIF\0"u8.CopyTo(kif);BitConverter.GetBytes(1).CopyTo(kif,4);
        BitConverter.GetBytes(80).CopyTo(kif,72);BitConverter.GetBytes(20).CopyTo(kif,76);
        File.WriteAllBytes(Path.Combine(Cat,"archive.unknown"),kif);
        test("CatSystem2 依赖 KIF 内容识别，不依赖扩展名",()=>{
            var c=new GameScanner().Scan(Cat).Candidates.Single();Check(c.EngineId=="catsystem2"&&c.Confidence=="confirmed"&&c.CanExtract,"识别与提取能力混淆");
            Check(c.EstimatedEntries==1&&c.Formats.Single().Name=="KIF","索引统计错误");
        });
        Avg=Folder("AVG格式");var pacl=new byte[100];"PACL"u8.CopyTo(pacl);BitConverter.GetBytes(1).CopyTo(pacl,16);
        BitConverter.GetBytes(64).CopyTo(pacl,48);BitConverter.GetBytes(38).CopyTo(pacl,52);
        File.WriteAllBytes(Path.Combine(Avg,"SEEN.TXT"),pacl);
        test("AVG32 PACL 脚本包与尾部差异分别报告",()=>{
            var c=new GameScanner().Scan(Avg).Candidates.Single();Check(c.EngineId=="avg32"&&c.CanExtract&&c.Warnings.Single().Contains("2 字节"),"丢失边界诊断");
        });
        test("PGD 图像本身不能使 PAC 提取变成可用",()=>{
            var f=Folder("只有PGD");var data=new byte[40];"PGD3"u8.CopyTo(data);File.WriteAllBytes(Path.Combine(f,"image.pgd"),data);
            Check(!new GameScanner().Scan(f).Candidates.Single().CanExtract,"误报封包提取支持");
        });
        test("XP3 使用完整头匹配，短字符串不能确认为引擎",()=>{
            var f=Folder("假XP3");File.WriteAllBytes(Path.Combine(f,"data.xp3"),"XP3 and more"u8.ToArray());
            Check(new GameScanner().Scan(f).Candidates.Count==0,"短标记误识别");
            File.WriteAllBytes(Path.Combine(f,"data.xp3"),[0x58,0x50,0x33,13,10,32,10,26,0x8B,0x67,1]);
            Check(new GameScanner().Scan(f).Candidates.Single().EngineId=="kirikiri","完整头未识别");
        });
        test("PE 附带 VFF 定位内嵌归档",()=>{
            var f=Folder("内嵌VFF");string path=Path.Combine(f,"game.exe");
            var exe=LiveMakerVffTests.WrapPe(LiveMakerVffTests.Volume(("resource.txt",1,"fixture"u8.ToArray())),out int origin);
            File.WriteAllBytes(path,exe);
            var c=new GameScanner().Scan(f).Candidates.Single();
            Check(c.EngineId=="livemaker"&&c.CanExtract&&c.PackageOrigins[path]==origin&&
                c.Evidence.Any(e=>e.Kind=="embedded-header"&&e.Description.Contains(origin.ToString())),"内嵌入口未定位");
        });
        test("程序内普通 vf 和 gal 字符串不能推断 LiveMaker",()=>{
            var f=Folder("假内嵌");File.WriteAllBytes(Path.Combine(f,"game.exe"),Pe("vf file.gal"u8.ToArray()));
            Check(new GameScanner().Scan(f).Candidates.Single().EngineId=="unknown","旧弱特征误判");
        });
        test("合法 bin 子目录继续检索，已知未知游戏并存",()=>{
            var parent=Folder("多游戏");var child=Path.Combine(parent,"bin");Directory.CreateDirectory(child);
            File.WriteAllBytes(Path.Combine(child,"data.int"),kif);
            var other=Path.Combine(parent,"other");Directory.CreateDirectory(other);File.WriteAllBytes(Path.Combine(other,"game.exe"),Pe([]));
            var s=new GameScanner().Scan(parent);Check(s.Candidates.Count==2&&s.Candidates.Any(c=>c.EngineId=="unknown"),"跳过bin或吞掉未知游戏");
        });
        test("目录深度限制和取消可观察",()=>{
            var f=Folder("深层");var cursor=f;for(int i=0;i<12;i++){cursor=Path.Combine(cursor,"d");Directory.CreateDirectory(cursor);}
            File.WriteAllBytes(Path.Combine(cursor,"data.int"),kif);Check(new GameScanner().Scan(f).DepthLimited,"未报告深度上限");
            using var cts=new CancellationTokenSource();cts.Cancel();Throws<OperationCanceledException>(()=>new GameScanner().Scan(f,null,cts.Token));
        });
        const string script="; \"comment\"\n(a3:define-sub sample\n (a3:send-string \"テスト\\\"文\\d\" 1)\n (a3:send-string clear)\n '(a3:send-string \"quoted data\" 2)\n (quote (a3:send-string \"also quoted\" 3))\n (font \"UI\")\n (a3:send-string \"第二行\" 5))";
        test("Bruns 只提取显示命令字符串并保留未验证转义",()=>{
            var r=BrunsScriptReader.Read(DataJson.Japanese.GetBytes(script),"scene/sample.bso");
            Check(r.Fragments.Count==2&&r.Literals.Count==5,"控制标记、注释或引号数据当成台词");
            var l=r.Fragments[0];Check(l.Original=="テスト\"文\\d"&&l.SourceLine==3&&l.SourceScript=="scene/sample.bso","转义或来源错误");
            var bytes=DataJson.Japanese.GetBytes(script);
            Check(bytes.AsSpan(l.ScriptOffset,1)[0]==34&&l.RawText.StartsWith("\""),"字节偏移错误");
            Check(l.DisplaySpeaker=="说话人待解析"&&l.VoicePaths.Count==0&&l.VoiceStatus=="not-parsed","伪造说话人/配音");
        });
        test("Bruns 拒绝截断脚本、非法编码与深度攻击",()=>{
            Throws<InvalidDataException>(()=>BrunsScriptReader.Read(DataJson.Japanese.GetBytes("(a3:send-string \"a\""),"x"));
            Throws<ArgumentException>(()=>BrunsScriptReader.Read([0x81],"x"));
            Throws<InvalidDataException>(()=>BrunsScriptReader.Read(Encoding.ASCII.GetBytes(new string('(',70)+"a"+new string(')',70)),"x"));
            Throws<NotSupportedException>(()=>BrunsScriptReader.Read("plain text"u8.ToArray(),"x"));
        });
        test("Bruns UTF8 BOM 来源偏移和原文保留",()=>{
            var text="(a3:send-string \"中文\" 1)";var bytes=new byte[]{239,187,191}.Concat(Encoding.UTF8.GetBytes(text)).ToArray();
            var line=BrunsScriptReader.Read(bytes,"utf8").Fragments.Single();
            Check(line.Original=="中文"&&line.ScriptOffset==19,"BOM 字节偏移错误");
        });
        Bruns=Folder("Bruns原生项目");var project=MakeProject(Bruns,script);
        test("Bruns 文案输出可重入，原始脚本哈希保持一致",()=>{
            var hash=SafeFiles.HashFile(project.Assets[0].RawPath);var report=ProjectTextService.Run(project);
            Check(report.ParsedScripts==1&&report.DisplayFragments==2&&report.State=="partial","解析报告错误");
            Check(project.Document.TextSupport=="partial"&&project.Document.VoiceSupport=="unavailable","应分别报告文本和配音");
            Check(SafeFiles.HashFile(project.Assets[0].RawPath)==hash,"原始脚本被改变");
            Check(ProjectTextService.Run(project).Errors.Count==0&&project.Lines.Count==2,"重复运行不稳定");
            Check(project.Document.CompletionStages.Single(s=>s.Name=="语音对应").State=="unavailable","资源数冒充语音关联");
        });
        test("文案文件已被用户修改时保留内容并报告",()=>{
            var f=Folder("用户文案保护");var p=MakeProject(f,script);ProjectTextService.Run(p);
            var path=Path.Combine(f,"文本","台词与原语音.jsonl");File.WriteAllText(path,"用户编辑");
            var report=ProjectTextService.Run(p);
            Check(report.Errors.Count>0&&File.ReadAllText(path)=="用户编辑","用户文案被覆盖");
        });
        test("单个脚本损坏不吞掉其他文案，原始脚本改动不静默覆盖",()=>{
            var f=Folder("部分脚本");var p=MakeProject(f,script);
            var bad=Path.Combine(f,"bad.bso");File.WriteAllText(bad,"broken");
            p.Assets.Add(new(){Id="bad",Name="bad.bso",RawPath=bad,Sha256=SafeFiles.HashFile(bad)});
            var report=ProjectTextService.Run(p);Check(report.ParsedScripts==1&&report.FailedScripts==1&&report.DisplayFragments==2,"坏文件阻断全部解析");
            File.AppendAllText(p.Assets[0].RawPath,"changed");Check(ProjectTextService.Run(p).FailedScripts==2,"源脚本变化未报告");
            p.Document.Imported=true;Throws<InvalidOperationException>(()=>ProjectTextService.Run(p));
        });
        test("新解包流程自动接上 Bruns 文案解析",()=>{
            var f=Folder("Bruns流程输入");Directory.CreateDirectory(Path.Combine(f,"scene"));
            var plain=DataJson.Japanese.GetBytes(script);const uint key=0x13579BDF;var encrypted=new byte[plain.Length+8];
            "EENC"u8.CopyTo(encrypted);BitConverter.GetBytes(key^0xDEADBEEF).CopyTo(encrypted,4);
            for(int i=0;i<plain.Length;i++)encrypted[i+8]=(byte)(plain[i]^(byte)(key>>((i&3)*8)));
            File.WriteAllBytes(Path.Combine(f,"scene","test.bso"),encrypted);
            var c=new GameScanner().Scan(f).Candidates.Single();var output=Path.Combine(Root,"Bruns自动输出");
            var p=ProjectWorkflow.ExtractAsync(c,output,false).GetAwaiter().GetResult();
            Check(p.Lines.Count==2&&p.Document.TextSupport=="partial"&&File.Exists(Path.Combine(output,"文本","Bruns_可读文案.txt")),"新流程遗漏文本阶段");
            Check(ProjectRepository.Open(output).Lines.Count==2,"重开丢失文案");
        });
    }
    private static ProjectSession MakeProject(string folder,string script)
    {
        var raw=Path.Combine(folder,"test.bso");File.WriteAllBytes(raw,DataJson.Japanese.GetBytes(script));
        var project=new ProjectSession{Root=folder,Document=new(){Engine="Bruns / EENC · UM3",Status="提取完成，部分能力待支持"},
            Assets=[new(){Id="scene/test.bso",Name="test.bso",Kind="script",RawPath=raw,Sha256=SafeFiles.HashFile(raw)}]};
        DataJson.Save(project.ProjectFile,project.Document);return project;
    }
    private static byte[] Pe(byte[] overlay)
    {
        var data=new byte[512+overlay.Length];"MZ"u8.CopyTo(data);BitConverter.GetBytes(64).CopyTo(data,60);
        "PE\0\0"u8.CopyTo(data.AsSpan(64));BitConverter.GetBytes((ushort)1).CopyTo(data,70);
        BitConverter.GetBytes((uint)256).CopyTo(data,104);BitConverter.GetBytes((uint)256).CopyTo(data,108);
        overlay.CopyTo(data,512);return data;
    }
    public static void RunUi(Action<string,Action> test,Action<Task> pump,Action<MainWindow> idle)
    {
        test("界面未知候选与已知未支持分别显示，识别报告可导出",()=>{
            var w=new MainWindow(true,Path.Combine(Root,"ui-settings.json"));
            try{
                pump(w.ScanFolderAsync(Unknown));
                Check(((TextBlock)w.FindName("DetectionHeading")).Text=="已定位疑似入口，引擎待确认"&& ((Button)w.FindName("ExtractButton")).IsEnabled,"未知误报成功");
                Check(((TextBlock)w.FindName("RecognitionEvidence")).Text.Contains("data.newformat"),"没有证据");
                var path=Path.Combine(Root,"ui-scan.json");w.SaveScanReport(path);Check(DataJson.Load<ScanResult>(path).Candidates.Single().EngineId=="unknown","报告不可用");
                pump(w.ScanFolderAsync(Cat));Check(((TextBlock)w.FindName("DetectionHeading")).Text=="已找到可提取入口","识别被提取能力掩盖");
                pump(w.ScanFolderAsync(Avg));Check(((TextBlock)w.FindName("RecognitionEvidence")).Text.Contains("2 字节"),"警告不可见");
            }finally{w.Close();}
        });
        test("旧 Bruns 项目单独解析文案，完成后不抢回页面",()=>{
            var folder=Path.Combine(Root,"Bruns自动输出");
            var settings=Path.Combine(Root,"真实UIsettings.json");var w=new MainWindow(false,settings);
            try{
                pump(w.OpenProjectAsync(folder));var b=(Button)w.FindName("ParseTextButton");Check(b.IsEnabled&&b.Visibility==Visibility.Visible,"没有补解析按钮");
                b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var library=(Button)w.FindName("NavLibrary");
                library.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(w.CurrentPage==WorkspacePage.Results,"解析期间切出了当前项目");
                idle(w);library.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(w.CurrentPage==WorkspacePage.Library,"解析完成抢回页面");
                var records=((ItemsControl)w.FindName("RecentItems")).Items.Cast<RecentProject>().ToList();
                Check(records.Single().Coverage.Contains("静态片段")&&records.Single().Coverage.Contains("未解析"),"项目卡仍掩盖文本范围/配音");
                pump(w.OpenProjectAsync(folder));
                Check(((TextBlock)w.FindName("CoverageLabel")).Text.Contains("静态片段"),"结果缺少文案状态");
                var categories = (ComboBox)w.FindName("CategoryPicker");
                categories.SelectedItem = "剧情脚本";
                var assets = ((ItemsControl)w.FindName("AssetList")).Items.Cast<AssetRecord>().ToList();
                Check(assets.Count > 0 && assets.All(a => a.BrowseCategory == "剧情脚本"), "资源页类别筛选有误");
                categories.SelectedIndex = 0;
                Check(((ItemsControl)w.FindName("AssetList")).Items.Count == w.CurrentSession!.Assets.Count, "清除类别后没有恢复全部文件");
                w.CurrentSession.Document.Imported=true;w.DisplaySession(w.CurrentSession);
                Check(b.Visibility==Visibility.Collapsed,"导入结果应只读");
            }finally{w.Close();}
            var reopened=new MainWindow(true,settings);
            try{Check(((ItemsControl)reopened.FindName("RecentItems")).Items.Cast<RecentProject>().Single().Coverage.Contains("静态片段"),"重启丢失覆盖范围");}finally{reopened.Close();}
        });
    }
}
