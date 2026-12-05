using System.IO;
using System.Text;
using BlueBox.Core;
using BlueBox.Desktop;

internal static class E5PatchTests
{
    internal static void Run(string root,Action<string,Action> test){
        test("从选游戏文件夹、识别两份 XP3 到自动生成并重新打开 E5 候选",()=>{
            var dir=Path.Combine(root,"语义检索输入");Directory.CreateDirectory(dir);
            string src="[花 vo=a01]「ここから始めましょう。」\n窓の外では一晩中雨が降っていた。\n駅の時計は正午に止まった。\n[花 vo=a02]「それでは、また明日。」\n[花 vo=a03]「それで終わりました。」";
            string patch="[花 vo=a01]「我们从这里开始。」\n窗外的雨下了一整晚。\n车站的时钟在中午停了下来。\n[花 vo=a02]「我们明天再说。」\n[花 vo=a03]「现在已经结束了。」";
            void Pack(string name,string script)=>File.WriteAllBytes(Path.Combine(dir,name),Xp3Tests.Make("scene.ks",
                [..Encoding.UTF8.GetPreamble(),..Encoding.UTF8.GetBytes(script)]));
            Pack("data.xp3",src);Pack("patch.xp3",patch);
            var game=new GameScanner().Scan(dir).Candidates.First(g=>g.CanExtract);
            var project=Task.Run(()=>ProjectWorkflow.ExtractAsync(game,Path.Combine(root,"语义检索输出"),false)).GetAwaiter().GetResult();
            var saved=ProjectRepository.Open(project.Root);
            var hints=saved.Lines.Where(l=>l.PatchSuggestion!=null).ToList();
            if(!hints.Any(l=>l.PatchSuggestion!.Text=="窓の外では一晩中雨が降っていた。") ||
               hints.Any(l=>!l.PatchOnly || l.VoicePaths.Count!=0) ||
               !File.ReadAllText(Path.Combine(saved.Root,"整理结果","汉化版文本","待核对文本.txt")).Contains("E5 候选原句（待核对）") ||
               File.ReadAllText(Path.Combine(saved.Root,"整理结果","汉化版文本","逐句对照.txt")).Contains("E5 候选原句"))
                throw new Exception("默认提取工作流的候选或分类导出不符。");
        });
        test("内置 E5 分词与上游 XLM-R 中日英及全角参考序列一致",()=>{
            using var encoder=new E5Encoder();
            void Check(string text,long[] expected){
                var ids=encoder.Tokens(text);
                if(!ids.SequenceEqual(expected))throw new Exception(text+"："+string.Join(",",ids));
            }
            Check("窗外的雨下了一整晚。",[0,41,1294,12,6,31271,1998,43,9731,1130,25583,13082,13936,30,2]);
            Check("窓の外では一晩中雨が降っていた。",[0,41,1294,12,6,182944,154,1998,3310,684,193603,514,9731,281,16328,55747,30,2]);
            Check("ＡＢＣ　ｶﾞﾗｽ。",[0,41,1294,12,47457,6,10045,246514,8697,3385,30,2]);
            Check("Why did you leave?",[0,41,1294,12,44084,6777,398,31358,32,2]);
        });
        test("E5 离线检索锚点间译文，短句、重复句和无底本不获确认",()=>{
            var report=new PatchSemanticReport();using var matcher=new PatchSemanticMatcher(report,null);
            static List<DialogueLine> Scene(string source,string[] text)=>text.Select((s,i)=>new DialogueLine{
                Id=source+i,SourceScript=source,SourceLine=i+1,Original=s,Kind="narration"}).ToList();
            var original=Scene("base",["はじめ","窓の外では一晩中雨が降っていた。","駅の時計は正午に止まった。","これは同じ文章です。","これは同じ文章です。","はい","おわり"]);
            var patch=Scene("patch",["开始","窗外的雨下了一整晚。","车站的时钟在中午停了下来。","这是一模一样的句子。","这是一模一样的句子。","嗯","结束"]);
            matcher.Suggest(original,patch,[(original[0],patch[0],""),(original[^1],patch[^1],"")],default);
            if(patch[1].PatchSuggestion?.Id!=original[1].Id || patch[2].PatchSuggestion?.Id!=original[2].Id ||
               patch.Skip(3).Any(l=>l.PatchSuggestion!=null) || patch.Any(l=>l.PatchReadings!=null || l.VoicePaths.Count>0))
                throw new Exception(report.State+" / 建议 "+report.Suggestions+" / "+string.Join(",",patch.Select(l=>l.PatchSuggestion?.Id)));
            var empty=Scene("unlinked",["我们在天亮之前出发","这是一模一样的句子。"]);matcher.Suggest(original,empty,[],default);
            if(empty.Any(l=>l.PatchSuggestion!=null))throw new Exception("无底本生成了建议。");
        });
    }
}
