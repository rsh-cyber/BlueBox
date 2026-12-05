using BlueBox.Core;
using System.IO;

internal static class StoryViewTests
{
    internal static void Run(string root,Action<string,Action> test){
        test("KAG 同脚本示例与真实介绍分开，分类中保留原句",()=>{
            string name="intro_plugin.ks";
            string body="[iscript]\nvar x=0;\n[endscript]\n[return]\n; 以下、サンプル。実行はされない。\n示例文字。\n*prologue\n先生を紹介しよう。";
            var p=new ProjectSession{Root=Path.Combine(root,"混合脚本分类"),Document=new(){Engine="Kirikiri / XP3"}};
            var path=SafeFiles.Child(p.Root,name);
            p.Assets.Add(new(){Id="data.xp3/"+name,Package="data.xp3",Name=name,Kind="script",RawPath=path,Sha256=SafeFiles.WriteNew(path,System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(body)).ToArray())});
            ProjectTextService.Run(p);ProjectOrganizer.Run(p);
            var plot=p.Lines.Single(l=>l.IsStoryText);
            if(!plot.Original.Contains("紹介") || plot.ScriptSequence!=1 || p.Lines.Single(l=>!l.IsStoryText).TextFolder!="测试文案")throw new Exception("样例段边界或独立编号错误");
            foreach(string folder in new[]{"文案","测试文案"}){
                var text=File.ReadAllText(Path.Combine(p.Root,ProjectOrganizer.Folder,folder,"intro_plugin.txt"));
                if(text.Contains("示例文字")!=(folder=="测试文案") || text.Contains("先生を紹介")!=(folder=="文案"))throw new Exception("同脚本的导出分类混入其他内容");
            }
        });
        test("PSB 选择分支在合流点结束，跨文件同名目标不会误接",()=>{
            PsbStoryMap.Edge Go(string target)=>new("chapter.ks",target,"");
            var nodes=new List<PsbStoryMap.Scene>{
                new("*start","一",[],[new("chapter.ks","*a","坦白"),new("chapter.ks","*b","回避"),new("other.ks","*foreign","其他")]),
                new("*a","一",[Go("*a2")],[]), new("*a2","一",[Go("*join")],[]),new("*b","一",[Go("*join")],[]),
                new("*join","一",[],[]),new("*foreign","外",[],[])};
            var labels=PsbStoryMap.Sections("scn/chapter.ks.scn",nodes);
            if(!labels[1].Contains("坦白") || !labels[2].Contains("坦白") || !labels[3].Contains("回避") || labels[4].Contains("选项") || labels[5].Contains("选项"))throw new Exception("分支标签传播错误");
        });
        test("PSB 路线清单仅接受同包唯一完整映射，正文编号与辅助条目独立",()=>{
            var p=new ProjectSession{Root=Path.Combine(root,"路线目录"),Document=new(){Engine="Kirikiri / XP3"}};
            var path=SafeFiles.Child(p.Root,"list.txt");
            var manifest=new AssetRecord{Id="data.xp3/!scnlist.txt",Package="data.xp3",Name="scenario/!scnlist.txt",RawPath=path,
                Sha256=SafeFiles.WriteNew(path,"groupB:\n\tB.ks\ngroupA:\n\ta.ks"u8.ToArray())};
            p.Assets.Add(manifest);
            p.Lines.Add(new(){SourceScript="first.ks",Kind="test-text"});
            foreach(var k in new[]{"a","b"}){
                string file=k+".ks.scn";string id="data.xp3/scn/"+file;
                p.Assets.Add(new(){Id=id,Package="data.xp3",Name=file});
                p.Lines.Add(new(){SourceScript=id,SourceScope="scenes[1].texts[0]",Original=k});
            }
            PsbStoryMap.ReadRoutes(p,p.Lines);DialogueOrder.Apply(p);
            if(p.Lines[0].Original!="b" || p.Lines[0].StoryRoute!="groupB" || p.Lines[0].ScriptSequence!=1 || p.Lines[1].ScriptSequence!=2)throw new Exception("路线未按来源目录排序");
            File.WriteAllText(path,"groupB:\n\tb.ks");manifest.Sha256=SafeFiles.HashFile(path);
            PsbStoryMap.ReadRoutes(p,p.Lines);
            if(p.Document.ScenarioRoutes.Count!=0)throw new Exception("不完整的路线清单覆盖了原目录");
        });
    }
}
