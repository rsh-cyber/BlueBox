using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class ChinesePatchTests
{
    internal static void Run(string root,Action<string,Action> test){
        test("汉化页可按同句检索稿搜索，文案页保留原有显示顺序",()=>{
            var p=new ProjectSession{Root=Path.Combine(root,"同句日文页面"),Document=new(){Engine="Kirikiri / XP3"}};
            p.Lines=[new(){Id="a",SourceScript="patch.xp3/ch.scn",SourceLine=1,Original="可读的中文第一句",
                PsbReference=new("旅の途中","たびのとちゅう","data.xp3/system/KAGEnvPlayer.tjs")},
                new(){Id="b",SourceScript="patch.xp3/ch.scn",SourceLine=2,Original="只有中文的第二句"}];
            var window=new MainWindow(true,Path.Combine(root,"同句页面设置.json"));
            try{
                window.DisplaySession(p);
                var button=(Button)window.FindName("PatchFilterButton");
                var list=(ListBox)window.FindName("StoryList");var search=(TextBox)window.FindName("SearchBox");
                if(button.Visibility!=Visibility.Visible)throw new Exception("未显示汉化页。");
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));var unfiltered=list.ItemsSource;
                search.Text="旅の途中";
                Task022BrowseTests.WaitFor(() => !ReferenceEquals(list.ItemsSource, unfiltered));
                if(list.Items.Count!=1 || list.Items[0]!=p.Lines[0])throw new Exception("日文检索稿未命中原消息。");
                list.SelectedIndex=0;
                string preview=((TextBox)window.FindName("TextPreview")).Text;
                if(!preview.Contains("可读的中文第一句") || !preview.Contains("日文检索稿") || !preview.Contains("日文朗读稿") ||
                    !((TextBlock)window.FindName("PreviewMeta")).Text.Contains("日版显示原稿待核对"))
                    throw new Exception("预览未区分显示正文、检索稿和朗读稿。");
                search.Text="";
                ((Button)window.FindName("StoryFilterButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if(list.Items.Count!=2 || list.Items[1]!=p.Lines[1])throw new Exception("正文顺序或缺少日文的行丢失。");
            }finally{window.Close();}
        });
        void BrunsCase(string name,string sourceName,string patchPackage,string patchName,bool duplicate,bool expected,
            bool guessed=false,bool reversed=false,bool english=false){
            string dir=Path.Combine(root,"通用补丁文案",name);
            Directory.CreateDirectory(dir);
            var p=new ProjectSession{Root=dir,Document=new(){Engine="Bruns / EENC · UM3",Title=name}};
            void Add(string pkg,string path,string kind,byte[] bytes){
                string dest=SafeFiles.Child(dir,Path.Combine(pkg,path));
                string hash=SafeFiles.WriteNew(dest,bytes);
                p.Assets.Add(new(){Id=pkg+"/"+path,Package=pkg,Name=path,Kind=kind,RawPath=dest,Sha256=hash});
            }
            string[] jp=english?["Where are you?","The street is quiet.","You should come back."]:["そこにいますか。","静かな朝でした。","また会いましたね。"];
            string[] zh=["你在那里吗？","这是安静的早晨。","我们又见面了。"];
            string first=guessed?"K0100010":"v001",last=guessed?"K0100011":"v002";
            foreach(var id in new[]{first,last})Add("audio",id+".ogg","audio",[1]);
            byte[] Body(string[] words,bool swap){
                string cue(string id,int index)=>guessed?(index==0?"(a3:call-user-func 3023 1 10)\n":"")+"(a3:call-user-func 3024 1)":
                    "(a3:call-user-func 3024 \""+id+"\")";
                string show(string word)=>"(a3:send-string \""+word+"\")";
                string data=string.Join("\n",cue(swap?last:first,0),show(words[0]),show(words[1]),cue(swap?first:last,1),show(words[2]));
                return [..Encoding.UTF8.GetPreamble(),..Encoding.UTF8.GetBytes(data)];
            }
            Add("main.pak",sourceName,"script",Body(jp,false));
            if(duplicate)Add("other.pak","unrelated.bin","script",Body(jp,false));
            Add(patchPackage,patchName,"script",Body(zh,reversed));
            var report=ProjectTextService.Run(p);
            if(report.Errors.Count!=0)throw new Exception(string.Join("\n",report.Errors));
            var paired=p.Lines.Where(l=>l.PatchReadings is {Count:>0}).ToArray();
            if(expected){
                if(paired.Length!=3 || p.Lines.Count!=3 || !paired.Select(l=>l.Original).SequenceEqual(jp) ||
                    !paired.Select(l=>l.PatchReadings!.Single().Text).SequenceEqual(zh) ||
                    paired.Any(l=>l.PatchReadings![0].Script!=patchPackage+"/"+patchName))throw new Exception("异名或非 KS 脚本未正确回溯到原文。");
                var second=ProjectTextService.Run(p);
                if(second.Errors.Count>0 || p.Lines.Count!=3 || p.Lines.Any(l=>l.PatchReadings?.Count!=1))throw new Exception("重复解析不一致。");
            }else if(paired.Length!=0 || p.Lines.Count!=(duplicate?9:6))throw new Exception("不确定的语言版本被折叠。");
        }
        test("Bruns 异名二进制脚本按有序唯一配音回溯，补丁目录可代替包名",()=>
            BrunsCase("异名","scenario/chapter-one.bin","汉化补丁/volume17","完全改名.bin",false,true));
        test("Bruns 英文目录和明确英语正文可作为汉化底本",()=>
            BrunsCase("英文","en/chapter-one.bin","patches/pack","完全改名.bin",false,true,english:true));
        test("内置双语且覆盖关系不明时保留独立文本",()=>
            BrunsCase("语言版","ja/day.bin","main.pak","zh-CN/day.bin",false,false));
        test("异名脚本中多个底本复用相同配音时保留全部原句",()=>
            BrunsCase("多底本","a.bin","patch.pak","b.bin",true,false));
        test("异名脚本的配音次序冲突时保留候选",()=>
            BrunsCase("冲突","a.bin","patch.pak","b.bin",false,false,reversed:true));
        test("推测编号的语音不能当作汉化对齐证据",()=>
            BrunsCase("推测配音","a.bin","patch.pak","a.bin",false,false,guessed:true));
        test("汉化对照保留原句、唯一语音、补丁新增句；普通修正补丁沿用文案页",()=>{
            var folder=Path.Combine(root,"补丁文案");
            Directory.CreateDirectory(folder);
            ProjectSession Make(string name,string translation,bool extra=false){
                string dir=Path.Combine(folder,name);Directory.CreateDirectory(dir);
                var p=new ProjectSession{Root=dir,Document=new(){Engine="Kirikiri / XP3",Title=name}};
                void Add(string package,string name,string body){
                    var dest=SafeFiles.Child(dir,package+"/"+name);
                    string hash=SafeFiles.WriteNew(dest,Encoding.UTF8.GetBytes(body));
                    p.Assets.Add(new(){Id=package+"/"+name,Package=package,Name=name,Kind="script",RawPath=dest,Sha256=hash});
                }
                string original="[花 vo=v1]「わたしはここにいます。」\n静かな朝でした。\n[花 vo=v2]「また会えましたね。」";
                Add("data.xp3","scenario/main/a.ks",original);
                Add("patch.xp3","a.ks",original);
                Add("patch2.xp3","a.ks",translation);
                if(extra)Add("patch2.xp3","extra-day.ks","这是补丁的一天。\n我们从这里开始。\n现在已经结束。");
                var report=ProjectTextService.Run(p);
                if(report.Errors.Count!=0)throw new Exception(string.Join("\n",report.Errors));
                return p;
            }
            var translated=Make("汉化","[花 vo=v1]「我在这里。」\n这是安静的早晨。\n[花 vo=v2]「我们又见面了。」\n这是新增的一句。");
            if(translated.Lines.Count!=4 || translated.Lines.Count(l=>l.PatchOnly)!=1 ||
                translated.Lines.Count(l=>!l.PatchOnly && l.PatchReadings?.Count==1)!=3 ||
                translated.Lines.Single(l=>l.Original=="静かな朝でした。").PatchExcerpt!="这是安静的早晨。")
                throw new Exception("新增句或锚点间的旁白未分开。");
            var supplement=Make("独立新增场景","[花 vo=v1]「我在这里。」\n这是安静的早晨。\n[花 vo=v2]「我们又见面了。」",true);
            var extraRows=supplement.Lines.Where(l=>l.SourceScript.EndsWith("extra-day.ks")).ToList();
            if(extraRows.Count!=3 || extraRows.Any(l=>!l.PatchOnly || l.PatchReadings?.Count!=1))
                throw new Exception("已验证的补丁独有场景未保留为原句待核对。");
            var plain=Make("普通修正","[花 vo=v1]「わたしはそこにいます。」\n静かな朝でした。\n[花 vo=v2]「また会えましたね。」");
            if(plain.Lines.Count!=9 || plain.Lines.Any(l=>l.PatchReadings!=null))throw new Exception("普通修正补丁被标成汉化。");
            var window=new MainWindow(true,Path.Combine(folder,"settings.json"));
            T C<T>(string name) where T:FrameworkElement=>(T)window.FindName(name);
            void Click(string name)=>C<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try{
                window.DisplaySession(translated);Click("PatchFilterButton");
                var list=C<ListBox>("StoryList");var search=C<TextBox>("SearchBox");
                var unfiltered=list.ItemsSource;
                search.Text="安静的早晨";
                Task022BrowseTests.WaitFor(() => !ReferenceEquals(list.ItemsSource, unfiltered));
                if(list.Items.Count!=1)throw new Exception("汉化栏搜索未命中。");
                list.SelectedIndex=0;string preview=C<TextBox>("TextPreview").Text;
                if(!preview.Contains("静かな朝") || !preview.Contains("这是安静的早晨"))throw new Exception("未显示双语对照。");
                search.Clear();Click("StoryFilterButton");
                if(list.Items.Count!=3)throw new Exception("补丁独有句混入原文。");
                var added=translated.Lines.Single(l=>l.PatchOnly);
                added.PatchSuggestion=new("test-id","test-script",2,"","候选原句检索测试",0.91);
                window.DisplaySession(translated);Click("PatchFilterButton");
                var only=C<CheckBox>("SuggestionOnlyBox");only.IsChecked=true;
                only.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));unfiltered=list.ItemsSource;
                search.Text="候选原句检索测试";
                Task022BrowseTests.WaitFor(() => !ReferenceEquals(list.ItemsSource, unfiltered));
                if(only.Visibility!=Visibility.Visible || list.Items.Count!=1)throw new Exception("候选原句筛选失败。");
                list.SelectedIndex=0;
                if(!C<TextBox>("TextPreview").Text.Contains("E5 候选原句（待核对）"))throw new Exception("候选缺少待核说明。");
                window.DisplaySession(plain);
                if(only.Visibility!=Visibility.Collapsed)throw new Exception("无补丁项目显示了候选筛选。");
                if(C<Button>("PatchFilterButton").Visibility!=Visibility.Collapsed)throw new Exception("普通补丁残留汉化入口。");
            }finally{window.Close();}
        });
    }
}
