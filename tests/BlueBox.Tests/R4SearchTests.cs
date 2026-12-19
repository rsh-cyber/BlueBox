using BlueBox.Core;
using static Task029CliTests;
internal static class R4SearchTests
{
    internal static void Run(string root, Action<string,Action> test)
    {
        test("R4 search / unknown compiled format needs an auxiliary step offline", () =>
        {
            var entries=OfficialTools.Cards.Select(c=>new ToolLibrary.Entry(c,"official",1,false,null)).ToList();
            ToolResults Search(string q,string? stage=null,string? input=null)=>ToolSearch.Rank(
                new(q,Source:"official",Semantic:false,Stage:stage,InputKind:input),entries,default);
            var hits=Search("Unknown TextPack52 编译脚本解码 台词读取");
            Require(hits.Items.Any(c=>c.Id=="probe-script" && c.Applicability=="auxiliary") &&
                hits.Guidance?.Contains("试读")==true,"No auxiliary route for unknown compiled scripts.");
            Require(Search("图像解码和编译剧本").Items.Any(c=>c.Id=="probe-script"),"Mixed intent lost script action");
            Require(Search("核对文字来源","verify","staging").Items[0].Id=="verify-script-map","Missing map check");
            Require(Search("xy9-z-no-format").Total==0,"Unrelated input should not trigger a tool");
        });
    }
}
